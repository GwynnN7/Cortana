using System.Buffers.Text;
using System.Globalization;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text;
using CortanaLib.Contracts;
using CortanaLib.Runtime;

namespace CortanaDesktop;

internal readonly record struct ProcessEntry(
	string Name,
	double CpuPercent,
	double GpuPercent,
	int RamMb,
	int VramMb,
	int Count,
	string RawName,
	int PrimaryPid);

/// Lightweight /proc reader for top active processes (grouped by app name), full process listing, PID matching, and live process inspection.
internal static class ProcessMonitor
{
	private sealed record ProcRaw(
		int Pid,
		string Name,
		string RawName,
		char State,
		int ParentPid,
		int Nice,
		int Threads,
		ulong StartTime,
		ulong CpuJiffies,
		ulong GpuNs,
		int RamMb,
		int VramMb,
		long RssPages = 0,
		bool IsKernelThread = false);

	private sealed record InspectBaseline(
		ulong TotalJiffies,
		ulong ScanUptimeTicks,
		long TickMs,
		Dictionary<int, (ulong StartTime, ulong CpuJiffies, ulong GpuNs)> Pids);

	private readonly record struct PssCacheEntry(
		ulong StartTime,
		long RssPages,
		int ValueMb,
		long LastRefreshTickMs,
		bool Unreadable);

	private readonly record struct DrmFdCacheEntry(
		ulong StartTime,
		int[]? DrmFds,
		long LastScanTickMs,
		bool Unreadable);

	private static readonly Lock Gate = new();
	private static readonly Lock ScanGate = new();
	private static readonly Dictionary<int, (string Name, ulong StartTime, ulong CpuJiffies, ulong GpuNs)> PrevProcs = [];
	private static readonly Dictionary<int, (double Cpu, double Gpu, int RamMb, int VramMb, string Name)> LastByPid = [];
	private static readonly Dictionary<string, ProcessEntry> LastByGroup = new(StringComparer.OrdinalIgnoreCase);
	private static readonly Dictionary<string, InspectBaseline> InspectBaselines = new(StringComparer.OrdinalIgnoreCase);
	private static readonly Dictionary<int, PssCacheEntry> PssCache = [];
	private static readonly Dictionary<int, DrmFdCacheEntry> DrmFdCache = [];
	private static readonly Lazy<Dictionary<int, string>> PasswdUsers = new(LoadPasswdUsers);
	private static ulong _prevTotalJiffies;
	private static ulong _prevScanStartUptimeTicks;
	private static long _prevTickMs;
	private static readonly int PageSizeKb = Math.Max(1, Environment.SystemPageSize / 1024);
	private static readonly long FourMbPages = Math.Max(1, 4096L / PageSizeKb);
	private const double ClockTicksPerSecond = 100.0;
	private const long PssRefreshIntervalMs = 30_000;
	private const long DrmRescanIntervalMs = 20_000;
	private const int MaxStalePssRefreshesPerTick = 16;
	private const int MaxStaleDrmRescansPerTick = 24;
	private const int ScratchBufferSize = 8192;
	private const int MaxCmdlineBytes = 4096;

	private static readonly EnumerationOptions ProcEnumOptions = new()
	{
		IgnoreInaccessible = true,
		ReturnSpecialDirectories = false
	};

	private static readonly int OpenReadOnlyFlags =
		RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64 or Architecture.Arm or Architecture.RiscV64
			? 0x80000 // O_RDONLY | O_CLOEXEC on standard Linux architectures
			: 0;      // O_RDONLY

	private const int ErrnoPerm = 1;
	private const int ErrnoAccess = 13;

	[ThreadStatic]
	private static byte[]? _scratch;

	private static byte[] Scratch => _scratch ??= new byte[ScratchBufferSize];

	[DllImport("libc", EntryPoint = "open", SetLastError = true)]
	private static extern int NativeOpen(ref byte pathname, int flags);

	[DllImport("libc", EntryPoint = "read", SetLastError = false)]
	private static extern nint NativeRead(int fd, ref byte buf, nuint count);

	[DllImport("libc", EntryPoint = "close", SetLastError = false)]
	private static extern int NativeClose(int fd);

	[DllImport("libc", EntryPoint = "readlinkat", SetLastError = false)]
	private static extern nint NativeReadLinkAt(int dirfd, ref byte pathname, ref byte buf, nuint bufsiz);

	private static readonly Dictionary<string, string> FriendlyNames = new(StringComparer.OrdinalIgnoreCase)
	{
		["zen-bin"] = "Zen",
		["firefox-bin"] = "Firefox",
		["chrome"] = "Chrome",
		["chromium"] = "Chromium",
		["code"] = "VS Code",
		["electron"] = "Electron",
		["vesktop"] = "Discord",
		["equibop"] = "Discord",
		["Discord"] = "Discord",
		["telegram-deskto"] = "Telegram",
		["Telegram"] = "Telegram",
		["spotify"] = "Spotify",
		["tidal-hifi"] = "TIDAL",
		["steamwebhelper"] = "Steam",
		["steam"] = "Steam",
		["gamescope"] = "Gamescope",
		["obsidian"] = "Obsidian",
		["jetbrains-rider"] = "Rider",
		["CortanaDesktop"] = "Cortana",
		["Isolated Web Co"] = "Zen",
		["WebExtensions"] = "Zen",
		["Privileged Cont"] = "Zen",
		["RDD Process"] = "Zen",
		["Utility Process"] = "Zen",
		["Socket Process"] = "Zen"
	};

	public static string FormatTopProcesses(int count = 30)
	{
		IReadOnlyList<ProcessEntry> top = SampleTopProcesses(count);
		if (top.Count == 0) return "";
		return string.Join(";", top.Select(p =>
			$"{Sanitize(p.Name)}|{p.CpuPercent.ToString("0.0", CultureInfo.InvariantCulture)}|{p.GpuPercent.ToString("0.0", CultureInfo.InvariantCulture)}|{p.RamMb.ToString(CultureInfo.InvariantCulture)}|{p.VramMb.ToString(CultureInfo.InvariantCulture)}|{p.Count.ToString(CultureInfo.InvariantCulture)}|{Sanitize(p.RawName)}|{p.PrimaryPid.ToString(CultureInfo.InvariantCulture)}"));
	}

	/// Human- and LLM-readable process list with PID, name, CPU%, GPU%, RAM, and VRAM.
	public static string FormatProcessList(string filter)
	{
		if (!OperatingSystem.IsLinux()) return "";
		string needle = filter.Trim();

		// Ensure we have recent metrics when called on demand
		long ageMs;
		lock (Gate) ageMs = _prevTickMs > 0 ? Environment.TickCount64 - _prevTickMs : long.MaxValue;
		if (ageMs > 2500) SampleTopProcesses(35);

		if (needle.Length == 0)
		{
			IReadOnlyList<ProcessEntry> top;
			lock (Gate)
			{
				top =
				[
					.. LastByGroup.Values
						.OrderByDescending(CombinedScore)
						.ThenByDescending(p => p.RamMb)
						.Take(35)
				];
			}
			if (top.Count == 0) return "No active processes";
			return string.Join('\n', top.Select(p =>
			{
				string raw = p.RawName.Equals(p.Name, StringComparison.OrdinalIgnoreCase) ? "" : $" ({p.RawName})";
				string cnt = p.Count > 1 ? $" [{p.Count} procs]" : "";
				string gpu = p.GpuPercent >= 0.1 || p.VramMb > 0 ? $" | GPU {p.GpuPercent:0.0}% | VRAM {FormatMb(p.VramMb)}" : "";
				return $"PID {p.PrimaryPid} | {p.Name}{raw}{cnt} | CPU {p.CpuPercent:0.0}%{gpu} | RAM {FormatMb(p.RamMb)}";
			}));
		}

		// Filtered search: match across friendly name, comm, executable basename, and cmdline
		byte[] buffer = Scratch;
		var matches = new List<(int Pid, string Name, string RawName, double Cpu, double Gpu, int RamMb, int VramMb, string Cmd)>();
		foreach (int pid in EnumeratePids())
		{
			if (!TryReadProcessStat(pid, buffer, out ProcRaw raw)) continue;

			string dir = $"/proc/{pid}";
			string exe = ReadSymlink(Path.Combine(dir, "exe"));
			string exeBase = exe.Length > 0 ? Path.GetFileName(exe) : "";
			string cmd = ReadCmdline(pid, buffer);

			bool hit = raw.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)
				|| raw.RawName.Contains(needle, StringComparison.OrdinalIgnoreCase)
				|| exeBase.Contains(needle, StringComparison.OrdinalIgnoreCase)
				|| cmd.Contains(needle, StringComparison.OrdinalIgnoreCase);
			if (!hit) continue;

			double cpu = 0, gpu = 0;
			int ramMb = 0, vramMb = 0;
			bool hasCached = false;
			lock (Gate)
			{
				if (LastByPid.TryGetValue(pid, out var cached))
				{
					cpu = cached.Cpu;
					gpu = cached.Gpu;
					ramMb = cached.RamMb;
					vramMb = cached.VramMb;
					hasCached = true;
				}
			}
			if (!hasCached && !raw.IsKernelThread)
				ramMb = ReadProcessRamMbFresh(pid, raw.RssPages, buffer);
			if (vramMb == 0 && !raw.IsKernelThread)
				(_, vramMb) = ReadProcessGpuFresh(pid, buffer);

			matches.Add((pid, raw.Name, raw.RawName, Math.Round(cpu, 1), Math.Round(gpu, 1), ramMb, vramMb, cmd));
		}

		if (matches.Count == 0) return $"No running processes matching '{needle}'";
		return string.Join('\n', matches
			.OrderByDescending(m => m.Cpu + m.Gpu)
			.ThenByDescending(m => m.RamMb)
			.ThenBy(m => m.Pid)
			.Take(50)
			.Select(m =>
			{
				string gpu = m.Gpu >= 0.1 || m.VramMb > 0 ? $" | GPU {m.Gpu:0.0}% | VRAM {FormatMb(m.VramMb)}" : "";
				string cmdPart = m.Cmd.Length > 0 ? $" | {Truncate(m.Cmd, 90)}" : "";
				return $"PID {m.Pid} | {m.RawName} | CPU {m.Cpu:0.0}%{gpu} | RAM {FormatMb(m.RamMb)}{cmdPart}";
			}));
	}

	/// Find running PIDs matching a name (friendly name, comm, executable basename, or cmdline argv0 basename).
	public static (string Label, List<int> RootPids, List<int> AllPids) FindMatchingPids(string query)
	{
		if (!OperatingSystem.IsLinux()) return (query, [], []);
		string needle = query.Trim();
		if (needle.Length == 0) return (query, [], []);

		byte[] buffer = Scratch;
		var all = new List<(ProcRaw Proc, string ExeBase, string Arg0Base)>();
		foreach (int pid in EnumeratePids())
		{
			if (!TryReadProcessStat(pid, buffer, out ProcRaw proc)) continue;

			string dir = $"/proc/{pid}";
			string exe = ReadSymlink(Path.Combine(dir, "exe"));
			string exeBase = exe.Length > 0 ? Path.GetFileName(exe) : "";
			string cmd = ReadCmdline(pid, buffer);
			string arg0 = cmd.Length > 0 ? cmd.Split(' ', 2)[0] : "";
			string arg0Base = arg0.Length > 0 ? Path.GetFileName(arg0) : "";
			all.Add((proc, exeBase, arg0Base));
		}

		// 1) Exact match on friendly name, comm, exe basename, or arg0 basename
		List<(ProcRaw Proc, string ExeBase, string Arg0Base)> matched =
		[
			.. all.Where(x =>
				x.Proc.Name.Equals(needle, StringComparison.OrdinalIgnoreCase)
				|| x.Proc.RawName.Equals(needle, StringComparison.OrdinalIgnoreCase)
				|| (x.ExeBase.Length > 0 && x.ExeBase.Equals(needle, StringComparison.OrdinalIgnoreCase))
				|| (x.Arg0Base.Length > 0 && x.Arg0Base.Equals(needle, StringComparison.OrdinalIgnoreCase)))
		];

		// 2) BestMatch fallback across all candidate names (handles prefix, substring, and typos)
		if (matched.Count == 0)
		{
			string[] candidates =
			[
				.. all.SelectMany(x => new[] { x.Proc.Name, x.Proc.RawName, x.ExeBase, x.Arg0Base })
					.Where(s => s.Length > 0)
					.Distinct(StringComparer.OrdinalIgnoreCase)
			];
			string? best = DesktopOs.BestMatch(needle, candidates);
			if (best is not null)
			{
				matched =
				[
					.. all.Where(x =>
						x.Proc.Name.Equals(best, StringComparison.OrdinalIgnoreCase)
						|| x.Proc.RawName.Equals(best, StringComparison.OrdinalIgnoreCase)
						|| x.ExeBase.Equals(best, StringComparison.OrdinalIgnoreCase)
						|| x.Arg0Base.Equals(best, StringComparison.OrdinalIgnoreCase))
				];
			}
		}

		if (matched.Count == 0) return (needle, [], []);

		HashSet<int> pidSet = [.. matched.Select(x => x.Proc.Pid)];
		List<int> roots = [.. matched.Where(x => !pidSet.Contains(x.Proc.ParentPid)).Select(x => x.Proc.Pid)];
		if (roots.Count == 0) roots = [.. matched.Select(x => x.Proc.Pid)];

		string label = matched.First().Proc.Name;
		return (label, roots, [.. matched.Select(x => x.Proc.Pid)]);
	}

	/// Inspect one running process (by PID or name) with live CPU/GPU/RAM/VRAM and full /proc metadata.
	public static ProcessDetails? InspectProcess(string query)
	{
		if (!OperatingSystem.IsLinux()) return null;
		string trimmed = query.Trim();
		if (trimmed.Length == 0) return null;

		byte[] buffer = Scratch;
		bool pidQuery = false;
		int pid = 0;
		if (trimmed.StartsWith("pid:", StringComparison.OrdinalIgnoreCase))
		{
			pidQuery = int.TryParse(trimmed[4..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out pid);
		}
		else if (int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out pid))
		{
			pidQuery = true;
		}

		if (!pidQuery)
		{
			(_, List<int> roots, List<int> allMatched) = FindMatchingPids(trimmed);
			if (allMatched.Count == 0) return null;
			// Prefer the primary root PID (or highest RAM among roots)
			pid = roots.OrderByDescending(p => TryReadProcessStat(p, buffer, out var r) ? r.RssPages : 0).First();
		}

		string procDir = $"/proc/{pid}";
		if (!TryReadProcessStat(pid, buffer, out ProcRaw primary))
		{
			return pidQuery
				? new ProcessDetails(pid, $"PID {pid}", "", "Exited", "", "", 0, 0, 0, 0, 0, "", "", "", 0, 0, 0, 0, 0, Alive: false)
				: null;
		}

		// Gather all PIDs belonging to this app group so CPU/GPU/RAM/VRAM match the tracked app live
		ulong scanUptimeTicks = ReadUptimeTicks();
		ulong totalJiffies = ReadTotalCpuJiffies();
		long nowTickMs = Environment.TickCount64;
		double gpuPowerFactor = MachineMetrics.GpuPowerFactor();

		var groupProcs = new List<ProcRaw>();
		foreach (int otherPid in EnumeratePids())
		{
			if (otherPid == pid)
			{
				int ramMb = primary.IsKernelThread ? 0 : ReadProcessRamMbFresh(pid, primary.RssPages, buffer);
				(ulong gNs, int vMb) = primary.IsKernelThread ? (0UL, 0) : ReadProcessGpuFresh(pid, buffer);
				groupProcs.Add(primary with { RamMb = ramMb, GpuNs = gNs, VramMb = vMb });
				continue;
			}
			if (!TryReadProcessStat(otherPid, buffer, out ProcRaw other)) continue;
			if (!other.Name.Equals(primary.Name, StringComparison.OrdinalIgnoreCase)) continue;
			int oRamMb = other.IsKernelThread ? 0 : ReadProcessRamMbFresh(otherPid, other.RssPages, buffer);
			(ulong ogNs, int ovMb) = other.IsKernelThread ? (0UL, 0) : ReadProcessGpuFresh(otherPid, buffer);
			groupProcs.Add(other with { RamMb = oRamMb, GpuNs = ogNs, VramMb = ovMb });
		}

		if (groupProcs.Count == 0)
		{
			int ramMb = primary.IsKernelThread ? 0 : ReadProcessRamMbFresh(pid, primary.RssPages, buffer);
			(ulong gNs, int vMb) = primary.IsKernelThread ? (0UL, 0) : ReadProcessGpuFresh(pid, buffer);
			groupProcs.Add(primary with { RamMb = ramMb, GpuNs = gNs, VramMb = vMb });
		}

		string baselineKey = $"{pid}:{primary.Name}";
		double cpuPct = 0;
		double gpuPct = 0;
		int totalRam = 0;
		int totalVram = 0;

		lock (Gate)
		{
			InspectBaselines.TryGetValue(baselineKey, out InspectBaseline? prev);
			bool haveOwnBaseline = prev is not null && totalJiffies > prev.TotalJiffies && nowTickMs > prev.TickMs;

			if (haveOwnBaseline)
			{
				ulong totalDelta = totalJiffies - prev!.TotalJiffies;
				double elapsedNs = (nowTickMs - prev.TickMs) * 1_000_000.0;
				foreach (ProcRaw p in groupProcs)
				{
					if (prev.Pids.TryGetValue(p.Pid, out var pp) && pp.StartTime == p.StartTime)
					{
						if (p.CpuJiffies >= pp.CpuJiffies)
							cpuPct += Math.Clamp((p.CpuJiffies - pp.CpuJiffies) / (double)totalDelta * 100.0, 0, 100);
						if (elapsedNs > 0 && p.GpuNs >= pp.GpuNs && pp.GpuNs > 0)
							gpuPct += Math.Clamp((p.GpuNs - pp.GpuNs) / elapsedNs * 100.0 * gpuPowerFactor, 0, 100);
					}
					else if (prev.ScanUptimeTicks > 0 && p.StartTime + 10 >= prev.ScanUptimeTicks)
					{
						if (p.CpuJiffies > 0)
							cpuPct += Math.Clamp(p.CpuJiffies / (double)totalDelta * 100.0, 0, 100);
						if (elapsedNs > 0 && p.GpuNs > 0)
							gpuPct += Math.Clamp(p.GpuNs / elapsedNs * 100.0 * gpuPowerFactor, 0, 100);
					}
					totalRam += p.RamMb;
					totalVram += p.VramMb;
				}
			}
			else
			{
				foreach (ProcRaw p in groupProcs)
				{
					totalRam += p.RamMb;
					totalVram += p.VramMb;
				}
				// Use the latest background sample on the very first inspect call so CPU/GPU aren't 0.0%
				if (LastByGroup.TryGetValue(primary.Name, out ProcessEntry cachedGroup))
				{
					cpuPct = cachedGroup.CpuPercent;
					gpuPct = cachedGroup.GpuPercent;
				}
				else if (LastByPid.TryGetValue(pid, out var cachedPid))
				{
					cpuPct = cachedPid.Cpu;
					gpuPct = cachedPid.Gpu;
				}
			}

			// Keep baseline dictionary bounded
			if (InspectBaselines.Count > 16) InspectBaselines.Clear();
			InspectBaselines[baselineKey] = new InspectBaseline(
				totalJiffies,
				scanUptimeTicks,
				nowTickMs,
				groupProcs.ToDictionary(p => p.Pid, p => (p.StartTime, p.CpuJiffies, p.GpuNs)));
		}

		long uptimeSeconds = scanUptimeTicks >= primary.StartTime
			? (long)((scanUptimeTicks - primary.StartTime) / ClockTicksPerSecond)
			: 0;
		string user = ReadProcessUser(procDir);
		string parentName = primary.ParentPid > 0 ? ReadComm(primary.ParentPid) : "";
		int openFds = CountOpenFds(procDir);
		string executable = ReadSymlink(Path.Combine(procDir, "exe"));
		string workingDir = ReadSymlink(Path.Combine(procDir, "cwd"));
		string command = Truncate(ReadCmdline(pid, buffer), 420);

		return new ProcessDetails(
			Pid: primary.Pid,
			Name: primary.Name,
			RawName: primary.RawName,
			State: DescribeState(primary.State),
			User: user,
			ParentName: parentName,
			ParentPid: primary.ParentPid,
			UptimeSeconds: Math.Max(0, uptimeSeconds),
			Threads: primary.Threads,
			Nice: primary.Nice,
			OpenFds: openFds,
			Executable: executable,
			WorkingDir: workingDir,
			Command: command,
			CpuPercent: Math.Round(Math.Min(100, cpuPct), 1),
			GpuPercent: Math.Round(Math.Min(100, gpuPct), 1),
			RamMb: totalRam,
			VramMb: totalVram,
			GroupCount: groupProcs.Count,
			Alive: true);
	}

	internal static IReadOnlyList<ProcessEntry> SampleTopProcesses(int count = 30)
	{
		if (!OperatingSystem.IsLinux()) return [];

		lock (ScanGate)
		{
			try
			{
				byte[] buffer = Scratch;
				ulong scanStartUptimeTicks = ReadUptimeTicks();
				ulong totalJiffies = ReadTotalCpuJiffies();
				long nowTickMs = Environment.TickCount64;
				double gpuPowerFactor = MachineMetrics.GpuPowerFactor();
				var current = new Dictionary<int, ProcRaw>(256);
				int stalePssBudget = MaxStalePssRefreshesPerTick;
				int staleDrmBudget = MaxStaleDrmRescansPerTick;

				foreach (int pid in EnumeratePids())
				{
					if (!TryReadProcessStat(pid, buffer, out ProcRaw proc)) continue;

					bool pssAccessDenied = false;
					int ramMb = proc.IsKernelThread
						? 0
						: ReadProcessRamMbCached(pid, proc.StartTime, proc.RssPages, nowTickMs, buffer, ref stalePssBudget, out pssAccessDenied);

					if (ramMb <= 0 && proc.CpuJiffies == 0) continue;

					(ulong gpuNs, int vramMb) = proc.IsKernelThread || pssAccessDenied
						? (0UL, 0)
						: ReadProcessGpuCached(pid, proc.StartTime, nowTickMs, buffer, ref staleDrmBudget);

					current[pid] = proc with { RamMb = ramMb, GpuNs = gpuNs, VramMb = vramMb };
				}

				PruneCaches(current);

				// Precompute PID sets per group so we can pick each group's root/main PID reliably
				var groupPidSets = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
				foreach (ProcRaw p in current.Values)
				{
					if (!groupPidSets.TryGetValue(p.Name, out HashSet<int>? set))
					{
						set = [];
						groupPidSets[p.Name] = set;
					}
					set.Add(p.Pid);
				}

				var grouped = new Dictionary<string, (double Cpu, double Gpu, int Ram, int Vram, int Count, string PrimaryRaw, int PrimaryRam, int PrimaryPid, bool PrimaryIsRoot)>(StringComparer.OrdinalIgnoreCase);

				lock (Gate)
				{
					ulong totalDelta = totalJiffies > _prevTotalJiffies ? totalJiffies - _prevTotalJiffies : 0;
					long elapsedMs = _prevTickMs > 0 && nowTickMs > _prevTickMs ? nowTickMs - _prevTickMs : 0;
					bool haveCpuBaseline = _prevTotalJiffies > 0 && totalDelta > 0;
					double elapsedNs = elapsedMs * 1_000_000.0;

					LastByPid.Clear();

					foreach ((int pid, ProcRaw proc) in current)
					{
						double cpu = 0;
						double gpu = 0;
						if (PrevProcs.TryGetValue(pid, out var prev) && prev.StartTime == proc.StartTime && prev.Name == proc.Name)
						{
							if (haveCpuBaseline && proc.CpuJiffies >= prev.CpuJiffies)
								cpu = Math.Clamp((proc.CpuJiffies - prev.CpuJiffies) / (double)totalDelta * 100.0, 0, 100);
							if (elapsedNs > 0 && proc.GpuNs >= prev.GpuNs && prev.GpuNs > 0)
								gpu = Math.Clamp((proc.GpuNs - prev.GpuNs) / elapsedNs * 100.0 * gpuPowerFactor, 0, 100);
						}
						else if (haveCpuBaseline && _prevScanStartUptimeTicks > 0 && proc.StartTime + 10 >= _prevScanStartUptimeTicks)
						{
							// Short-lived process (e.g. cc1plus/clang++) spawned during this sample window
							if (proc.CpuJiffies > 0)
								cpu = Math.Clamp(proc.CpuJiffies / (double)totalDelta * 100.0, 0, 100);
							if (elapsedNs > 0 && proc.GpuNs > 0)
								gpu = Math.Clamp(proc.GpuNs / elapsedNs * 100.0 * gpuPowerFactor, 0, 100);
						}

						LastByPid[pid] = (cpu, gpu, proc.RamMb, proc.VramMb, proc.Name);
						bool isRoot = !groupPidSets[proc.Name].Contains(proc.ParentPid);

						if (grouped.TryGetValue(proc.Name, out var agg))
						{
							bool prefer = PreferPrimary(proc.RawName, agg.PrimaryRaw, isRoot, agg.PrimaryIsRoot, proc.RamMb, agg.PrimaryRam);
							grouped[proc.Name] = (
								Math.Min(100, agg.Cpu + cpu),
								Math.Min(100, agg.Gpu + gpu),
								agg.Ram + proc.RamMb,
								agg.Vram + proc.VramMb,
								agg.Count + 1,
								prefer ? proc.RawName : agg.PrimaryRaw,
								prefer ? proc.RamMb : agg.PrimaryRam,
								prefer ? pid : agg.PrimaryPid,
								prefer ? isRoot : agg.PrimaryIsRoot);
						}
						else
						{
							grouped[proc.Name] = (cpu, gpu, proc.RamMb, proc.VramMb, 1, proc.RawName, proc.RamMb, pid, isRoot);
						}
					}

					PrevProcs.Clear();
					foreach ((int pid, ProcRaw proc) in current)
						PrevProcs[pid] = (proc.Name, proc.StartTime, proc.CpuJiffies, proc.GpuNs);
					_prevTotalJiffies = totalJiffies;
					_prevScanStartUptimeTicks = scanStartUptimeTicks;
					_prevTickMs = nowTickMs;

					LastByGroup.Clear();
					foreach (var kv in grouped)
					{
						LastByGroup[kv.Key] = new ProcessEntry(
							kv.Key,
							Math.Round(kv.Value.Cpu, 1),
							Math.Round(kv.Value.Gpu, 1),
							kv.Value.Ram,
							kv.Value.Vram,
							kv.Value.Count,
							kv.Value.PrimaryRaw,
							kv.Value.PrimaryPid);
					}
				}

				int limit = Math.Clamp(count, 1, 40);
				List<ProcessEntry> all;
				lock (Gate)
				{
					all =
					[
						.. LastByGroup.Values
							.Where(p => p.RamMb >= 10 || p.VramMb >= 32 || p.CpuPercent >= 0.3 || p.GpuPercent >= 0.3)
					];
				}

				var selected = new Dictionary<string, ProcessEntry>(StringComparer.OrdinalIgnoreCase);
				void TryInclude(IEnumerable<ProcessEntry> source, int take)
				{
					foreach (ProcessEntry p in source.Take(take))
					{
						if (selected.Count >= limit) break;
						selected.TryAdd(p.Name, p);
					}
				}

				TryInclude(all.Where(p => p.CpuPercent >= 0.3).OrderByDescending(p => p.CpuPercent), 5);
				TryInclude(all.Where(p => p.GpuPercent >= 0.3).OrderByDescending(p => p.GpuPercent), 4);
				TryInclude(all.Where(p => p.VramMb >= 32).OrderByDescending(p => p.VramMb), 5);
				TryInclude(all.OrderByDescending(p => p.RamMb), 5);
				TryInclude(all.OrderByDescending(CombinedScore), limit);

				return
				[
					.. selected.Values
						.OrderByDescending(CombinedScore)
						.ThenByDescending(p => p.RamMb)
				];
			}
			catch
			{
				return [];
			}
		}
	}

	private static void PruneCaches(Dictionary<int, ProcRaw> alive)
	{
		if (PssCache.Count > alive.Count + 64)
		{
			List<int> dead = [.. PssCache.Keys.Where(pid => !alive.ContainsKey(pid))];
			foreach (int pid in dead) PssCache.Remove(pid);
		}
		if (DrmFdCache.Count > alive.Count + 64)
		{
			List<int> dead = [.. DrmFdCache.Keys.Where(pid => !alive.ContainsKey(pid))];
			foreach (int pid in dead) DrmFdCache.Remove(pid);
		}
	}

	private static bool PreferPrimary(
		string candidateRaw, string existingRaw,
		bool candidateRoot, bool existingRoot,
		int candidateRam, int existingRam)
	{
		bool candidateHelper = IsHelperProcess(candidateRaw);
		bool existingHelper = IsHelperProcess(existingRaw);
		if (candidateHelper != existingHelper) return !candidateHelper;
		if (candidateRoot != existingRoot) return candidateRoot;
		return candidateRam > existingRam;
	}

	private static bool IsHelperProcess(string raw) =>
		raw.StartsWith("Isolated Web", StringComparison.OrdinalIgnoreCase)
		|| raw.StartsWith("Web Content", StringComparison.OrdinalIgnoreCase)
		|| raw.StartsWith("WebExtensions", StringComparison.OrdinalIgnoreCase)
		|| raw.StartsWith("Privileged", StringComparison.OrdinalIgnoreCase)
		|| raw.StartsWith("RDD ", StringComparison.OrdinalIgnoreCase)
		|| raw.StartsWith("Utility ", StringComparison.OrdinalIgnoreCase)
		|| raw.StartsWith("Socket ", StringComparison.OrdinalIgnoreCase);

	private static double CombinedScore(ProcessEntry p) =>
		p.CpuPercent * 1.4 + p.GpuPercent * 1.4 + p.RamMb / 180.0 + p.VramMb / 180.0;

	private static (ulong GpuNs, int VramMb) ReadProcessGpuCached(
		int pid, ulong startTime, long nowTickMs, byte[] buffer, ref int staleRescanBudget)
	{
		bool haveCache = DrmFdCache.TryGetValue(pid, out DrmFdCacheEntry cached)
			&& cached.StartTime == startTime && startTime != 0;

		if (haveCache)
		{
			if (cached.Unreadable) return (0, 0);

			bool dueRescan = nowTickMs - cached.LastScanTickMs >= DrmRescanIntervalMs && staleRescanBudget > 0;
			if (dueRescan)
			{
				staleRescanBudget--;
				int[]? rescanned = DiscoverDrmFds(pid, out bool denied);
				cached = new DrmFdCacheEntry(startTime, rescanned, nowTickMs, denied);
				DrmFdCache[pid] = cached;
				if (denied || rescanned is not { Length: > 0 }) return (0, 0);
				return ReadDrmFdInfos(pid, rescanned, buffer, out _);
			}

			if (cached.DrmFds is not { Length: > 0 }) return (0, 0);

			(ulong gpuNs, int vramMb) = ReadDrmFdInfos(pid, cached.DrmFds, buffer, out bool invalidated);
			if (!invalidated) return (gpuNs, vramMb);

			// One of the cached DRM FDs closed or was reused; rescan immediately.
			int[]? refreshed = DiscoverDrmFds(pid, out bool accessDenied);
			DrmFdCache[pid] = new DrmFdCacheEntry(startTime, refreshed, nowTickMs, accessDenied);
			if (accessDenied || refreshed is not { Length: > 0 }) return (0, 0);
			return ReadDrmFdInfos(pid, refreshed, buffer, out _);
		}

		int[]? discovered = DiscoverDrmFds(pid, out bool unreadable);
		DrmFdCache[pid] = new DrmFdCacheEntry(startTime, discovered, nowTickMs, unreadable);
		if (unreadable || discovered is not { Length: > 0 }) return (0, 0);
		return ReadDrmFdInfos(pid, discovered, buffer, out _);
	}

	private static (ulong GpuNs, int VramMb) ReadProcessGpuFresh(int pid, byte[] buffer)
	{
		int[]? drmFds = DiscoverDrmFds(pid, out bool denied);
		if (denied || drmFds is not { Length: > 0 }) return (0, 0);
		return ReadDrmFdInfos(pid, drmFds, buffer, out _);
	}

	/// Pre-filters /proc/<pid>/fd/* symlinks with directory-relative readlinkat so only DRM device FDs (/dev/dri/*) ever open fdinfo.
	private static int[]? DiscoverDrmFds(int pid, out bool accessDenied)
	{
		accessDenied = false;
		Span<byte> dirPath = stackalloc byte[48];
		if (!TryFormatProcPath(dirPath, pid, "/fd"u8)) return null;

		int dirFd = NativeOpen(ref MemoryMarshal.GetReference(dirPath), OpenReadOnlyFlags);
		if (dirFd < 0)
		{
			int err = Marshal.GetLastPInvokeError();
			accessDenied = err is ErrnoAccess or ErrnoPerm;
			return null;
		}

		List<int>? found = null;
		try
		{
			var fds = new FileSystemEnumerable<int>(
				$"/proc/{pid}/fd",
				static (ref FileSystemEntry entry) =>
				{
					int.TryParse(entry.FileName, NumberStyles.None, CultureInfo.InvariantCulture, out int fd);
					return fd;
				},
				ProcEnumOptions)
			{
				ShouldIncludePredicate = (ref FileSystemEntry entry) =>
				{
					if (entry.FileName.Length == 0 || !char.IsAsciiDigit(entry.FileName[0])) return false;
					if (!int.TryParse(entry.FileName, NumberStyles.None, CultureInfo.InvariantCulture, out int fd)) return false;
					return IsDrmFdAt(dirFd, fd);
				}
			};

			foreach (int fd in fds)
			{
				found ??= [];
				found.Add(fd);
			}
		}
		catch
		{
			return null;
		}
		finally
		{
			NativeClose(dirFd);
		}

		return found?.ToArray();
	}

	private static bool IsDrmFdAt(int dirFd, int fd)
	{
		Span<byte> name = stackalloc byte[16];
		if (!Utf8Formatter.TryFormat(fd, name, out int written) || written >= name.Length) return false;
		name[written] = 0;

		Span<byte> target = stackalloc byte[64];
		nint len = NativeReadLinkAt(dirFd, ref MemoryMarshal.GetReference(name), ref MemoryMarshal.GetReference(target), (nuint)target.Length);
		return len >= 9 && target[..9].SequenceEqual("/dev/dri/"u8);
	}

	private static (ulong GpuNs, int VramMb) ReadDrmFdInfos(int pid, int[] drmFds, byte[] buffer, out bool anyInvalid)
	{
		anyInvalid = false;
		HashSet<ulong>? seenNumericClients = null;
		HashSet<string>? seenTextClients = null;
		ulong totalNs = 0;
		long totalVramKb = 0;
		Span<byte> path = stackalloc byte[64];

		foreach (int fd in drmFds)
		{
			if (!TryFormatProcFdPath(path, pid, "/fdinfo/"u8, fd)
				|| !TryReadSmallFile(path, buffer, out int bytesRead, out _))
			{
				anyInvalid = true;
				continue;
			}

			ReadOnlySpan<byte> data = buffer.AsSpan(0, bytesRead);
			if (!ParseDrmFdInfo(data, out bool hasClientId, out ulong numericClientId, out ReadOnlySpan<byte> textClientId,
				out ulong fileNs, out long fileVramKb))
			{
				anyInvalid = true;
				continue;
			}

			if (fileNs == 0 && fileVramKb == 0) continue;
			if (hasClientId)
			{
				if (textClientId.IsEmpty)
				{
					seenNumericClients ??= [];
					if (!seenNumericClients.Add(numericClientId)) continue;
				}
				else
				{
					seenTextClients ??= [];
					if (!seenTextClients.Add(Encoding.UTF8.GetString(textClientId))) continue;
				}
			}

			totalNs += fileNs;
			totalVramKb += fileVramKb;
		}

		return (totalNs, (int)(totalVramKb / 1024));
	}

	internal static bool ParseDrmFdInfo(
		ReadOnlySpan<byte> data,
		out bool hasClientId,
		out ulong numericClientId,
		out ReadOnlySpan<byte> textClientId,
		out ulong fileNs,
		out long fileVramKb)
	{
		hasClientId = false;
		numericClientId = 0;
		textClientId = ReadOnlySpan<byte>.Empty;
		fileNs = 0;
		fileVramKb = 0;

		bool hasResident = false;
		long residentVramKb = 0;
		long memoryVramKb = 0;
		long sharedVramKb = 0;

		ReadOnlySpan<byte> remaining = data;
		while (!remaining.IsEmpty)
		{
			int nl = remaining.IndexOf((byte)'\n');
			ReadOnlySpan<byte> line = nl >= 0 ? remaining[..nl] : remaining;
			remaining = nl >= 0 ? remaining[(nl + 1)..] : ReadOnlySpan<byte>.Empty;

			if (!line.StartsWith("drm-"u8)) continue;

			if (line.StartsWith("drm-client-id:"u8))
			{
				hasClientId = true;
				ReadOnlySpan<byte> val = TrimAscii(line[14..]);
				if (Utf8Parser.TryParse(val, out ulong parsedId, out int consumed) && consumed == val.Length)
					numericClientId = parsedId;
				else if (!val.IsEmpty)
					textClientId = val;
			}
			else if (line.StartsWith("drm-engine-gfx:"u8))
			{
				if (TryParseLeadingUlong(line[15..], out ulong ns)) fileNs += ns;
			}
			else if (line.StartsWith("drm-engine-compute:"u8))
			{
				if (TryParseLeadingUlong(line[19..], out ulong ns)) fileNs += ns;
			}
			else if (line.StartsWith("drm-resident-vram:"u8))
			{
				hasResident = true;
				residentVramKb += ParseDrmMemKb(line[18..]);
			}
			else if (line.StartsWith("drm-shared-vram:"u8))
			{
				sharedVramKb += ParseDrmMemKb(line[16..]);
			}
			else if (line.StartsWith("drm-memory-vram:"u8))
			{
				memoryVramKb += ParseDrmMemKb(line[16..]);
			}
		}

		if (!hasClientId) return false;
		fileVramKb = Math.Max(0, (hasResident ? residentVramKb : memoryVramKb) - sharedVramKb);
		return true;
	}

	private static long ParseDrmMemKb(ReadOnlySpan<byte> value)
	{
		ReadOnlySpan<byte> trimmed = TrimAscii(value);
		if (!Utf8Parser.TryParse(trimmed, out long amount, out int consumed) || amount <= 0) return 0;

		ReadOnlySpan<byte> unit = TrimAscii(trimmed[consumed..]);
		if (unit.Length >= 2)
		{
			byte c0 = (byte)(unit[0] | 0x20);
			byte c1 = (byte)(unit[1] | 0x20);
			if (c0 == (byte)'m' && c1 == (byte)'i') return amount * 1024;
			if (c0 == (byte)'g' && c1 == (byte)'i') return amount * 1024 * 1024;
			if (c0 == (byte)'k' && c1 == (byte)'i') return amount;
		}
		return amount / 1024;
	}

	/// Gates /proc/<pid>/smaps_rollup directly from /proc/<pid>/stat's rss field so steady-state ticks never touch statm.
	private static int ReadProcessRamMbCached(
		int pid, ulong startTime, long rssPages, long nowTickMs, byte[] buffer, ref int stalePssBudget, out bool pssAccessDenied)
	{
		pssAccessDenied = false;
		if (rssPages <= 0) return 0;

		int rssMb = (int)(rssPages * PageSizeKb / 1024);

		// Tiny processes (< 4 MB RSS) do not justify a kernel page-table walk in smaps_rollup.
		if (rssMb < 4) return rssMb;

		if (PssCache.TryGetValue(pid, out PssCacheEntry cached) && cached.StartTime == startTime && startTime != 0)
		{
			long dRss = Math.Abs(rssPages - cached.RssPages);
			bool changed = dRss >= FourMbPages || dRss * 20 >= cached.RssPages;
			int cachedRssMb = (int)(cached.RssPages * PageSizeKb / 1024);

			if (cached.Unreadable)
			{
				pssAccessDenied = true;
				if (!changed)
					return Math.Clamp(cached.ValueMb + (rssMb - cachedRssMb), 0, rssMb);

				int refreshedFallback = ReadStatmFallbackMb(pid, rssPages, buffer);
				PssCache[pid] = new PssCacheEntry(startTime, rssPages, refreshedFallback, nowTickMs, Unreadable: true);
				return refreshedFallback;
			}

			bool stale = nowTickMs - cached.LastRefreshTickMs >= PssRefreshIntervalMs;
			if (!changed && (!stale || stalePssBudget <= 0))
				return Math.Clamp(cached.ValueMb + (rssMb - cachedRssMb), 0, rssMb);

			if (!changed && stale) stalePssBudget--;
		}

		if (TryReadSmapsRollupPssMb(pid, buffer, out int pssMb, out bool accessDenied))
		{
			PssCache[pid] = new PssCacheEntry(startTime, rssPages, pssMb, nowTickMs, Unreadable: false);
			return pssMb;
		}

		int fallbackMb = ReadStatmFallbackMb(pid, rssPages, buffer);
		if (accessDenied)
		{
			pssAccessDenied = true;
			PssCache[pid] = new PssCacheEntry(startTime, rssPages, fallbackMb, nowTickMs, Unreadable: true);
		}
		return fallbackMb;
	}

	private static int ReadProcessRamMbFresh(int pid, long rssPages, byte[] buffer)
	{
		if (rssPages <= 0) return 0;
		if (TryReadSmapsRollupPssMb(pid, buffer, out int pssMb, out _))
			return pssMb;
		return ReadStatmFallbackMb(pid, rssPages, buffer);
	}

	private static int ReadStatmFallbackMb(int pid, long fallbackRssPages, byte[] buffer)
	{
		Span<byte> path = stackalloc byte[48];
		if (TryFormatProcPath(path, pid, "/statm"u8) && TryReadSmallFile(path, buffer, out int bytesRead, out _))
		{
			ReadOnlySpan<byte> cursor = buffer.AsSpan(0, bytesRead);
			if (TryNextToken(ref cursor, out _)
				&& TryNextToken(ref cursor, out ReadOnlySpan<byte> rssTok)
				&& Utf8Parser.TryParse(rssTok, out long rssPages, out _)
				&& rssPages > 0)
			{
				if (TryNextToken(ref cursor, out ReadOnlySpan<byte> sharedTok)
					&& Utf8Parser.TryParse(sharedTok, out long sharedPages, out _)
					&& rssPages > sharedPages)
					return (int)((rssPages - sharedPages) * PageSizeKb / 1024);
				return (int)(rssPages * PageSizeKb / 1024);
			}
		}

		return (int)(fallbackRssPages * PageSizeKb / 1024);
	}

	private static bool TryReadSmapsRollupPssMb(int pid, byte[] buffer, out int pssMb, out bool accessDenied)
	{
		pssMb = 0;
		accessDenied = false;
		Span<byte> path = stackalloc byte[56];
		if (!TryFormatProcPath(path, pid, "/smaps_rollup"u8)) return false;
		if (!TryReadSmallFile(path, buffer, out int bytesRead, out accessDenied)) return false;

		ReadOnlySpan<byte> remaining = buffer.AsSpan(0, bytesRead);
		while (!remaining.IsEmpty)
		{
			int nl = remaining.IndexOf((byte)'\n');
			ReadOnlySpan<byte> line = nl >= 0 ? remaining[..nl] : remaining;
			remaining = nl >= 0 ? remaining[(nl + 1)..] : ReadOnlySpan<byte>.Empty;

			if (!line.StartsWith("Pss:"u8)) continue;
			if (TryParseLeadingLong(line[4..], out long pssKb))
			{
				pssMb = (int)(pssKb / 1024);
				return true;
			}
			break;
		}

		return false;
	}

	private static ulong ReadTotalCpuJiffies()
	{
		byte[] buffer = Scratch;
		if (TryReadSmallFile("/proc/stat\0"u8, buffer, out int bytesRead, out _))
		{
			ReadOnlySpan<byte> data = buffer.AsSpan(0, bytesRead);
			int nl = data.IndexOf((byte)'\n');
			ReadOnlySpan<byte> cursor = nl >= 0 ? data[..nl] : data;
			TryNextToken(ref cursor, out _); // skip "cpu"
			ulong sum = 0;
			while (TryNextToken(ref cursor, out ReadOnlySpan<byte> tok))
			{
				if (Utf8Parser.TryParse(tok, out ulong value, out _)) sum += value;
			}
			return sum;
		}

		string[] fields = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries);
		ulong fallback = 0;
		for (int i = 1; i < fields.Length; i++)
		{
			if (ulong.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out ulong value))
				fallback += value;
		}
		return fallback;
	}

	private static ulong ReadUptimeTicks()
	{
		try
		{
			byte[] buffer = Scratch;
			if (TryReadSmallFile("/proc/uptime\0"u8, buffer, out int bytesRead, out _))
			{
				ReadOnlySpan<byte> data = buffer.AsSpan(0, bytesRead);
				if (Utf8Parser.TryParse(data, out double seconds, out _) && seconds > 0)
					return (ulong)(seconds * ClockTicksPerSecond);
			}
		}
		catch
		{
		}
		return 0;
	}

	private static bool TryReadProcessStat(int pid, byte[] buffer, out ProcRaw proc)
	{
		proc = null!;
		Span<byte> path = stackalloc byte[48];
		if (!TryFormatProcPath(path, pid, "/stat"u8) || !TryReadSmallFile(path, buffer, out int bytesRead, out _))
			return false;

		ReadOnlySpan<byte> span = buffer.AsSpan(0, bytesRead);
		int open = span.IndexOf((byte)'(');
		int close = span.LastIndexOf((byte)')');
		if (open < 0 || close <= open || close + 2 >= span.Length) return false;

		ReadOnlySpan<byte> rawNameBytes = TrimAscii(span[(open + 1)..close]);
		if (rawNameBytes.IsEmpty) return false;

		ReadOnlySpan<byte> cursor = span[(close + 2)..];
		char state = '?';
		int ppid = 0;
		ulong utime = 0;
		ulong stime = 0;
		int nice = 0;
		int threads = 1;
		ulong startTime = 0;
		ulong vsize = 0;
		long rssPages = 0;

		for (int idx = 0; idx <= 21; idx++)
		{
			if (!TryNextToken(ref cursor, out ReadOnlySpan<byte> tok)) return false;
			switch (idx)
			{
				case 0:
					state = (char)tok[0];
					break;
				case 1:
					Utf8Parser.TryParse(tok, out ppid, out _);
					break;
				case 11:
					if (!Utf8Parser.TryParse(tok, out utime, out _)) return false;
					break;
				case 12:
					if (!Utf8Parser.TryParse(tok, out stime, out _)) return false;
					break;
				case 16:
					Utf8Parser.TryParse(tok, out nice, out _);
					break;
				case 17:
					Utf8Parser.TryParse(tok, out threads, out _);
					break;
				case 19:
					Utf8Parser.TryParse(tok, out startTime, out _);
					break;
				case 20:
					Utf8Parser.TryParse(tok, out vsize, out _);
					break;
				case 21:
					Utf8Parser.TryParse(tok, out rssPages, out _);
					break;
			}
		}

		string rawName = Encoding.UTF8.GetString(rawNameBytes);
		proc = new ProcRaw(
			pid,
			FriendlyName(rawName),
			rawName,
			state,
			ppid,
			nice,
			Math.Max(1, threads),
			startTime,
			utime + stime,
			0,
			0,
			0,
			RssPages: rssPages,
			IsKernelThread: vsize == 0);
		return true;
	}

	private static IEnumerable<int> EnumeratePids() =>
		new FileSystemEnumerable<int>(
			"/proc",
			static (ref FileSystemEntry entry) =>
			{
				int.TryParse(entry.FileName, NumberStyles.None, CultureInfo.InvariantCulture, out int pid);
				return pid;
			},
			ProcEnumOptions)
		{
			ShouldIncludePredicate = static (ref FileSystemEntry entry) =>
				entry.IsDirectory
				&& entry.FileName.Length > 0
				&& char.IsAsciiDigit(entry.FileName[0])
				&& int.TryParse(entry.FileName, NumberStyles.None, CultureInfo.InvariantCulture, out _)
		};

	/// Single-read() procfs reader: all targeted procfs records fit in one 8 KiB chunk, avoiding a trailing EOF read().
	private static bool TryReadSmallFile(ReadOnlySpan<byte> nullTerminatedPath, byte[] buffer, out int bytesRead, out bool accessDenied, int maxBytes = 0)
	{
		bytesRead = 0;
		accessDenied = false;
		int fd = NativeOpen(ref MemoryMarshal.GetReference(nullTerminatedPath), OpenReadOnlyFlags);
		if (fd < 0)
		{
			int err = Marshal.GetLastPInvokeError();
			accessDenied = err is ErrnoAccess or ErrnoPerm;
			return false;
		}

		try
		{
			int limit = maxBytes > 0 ? Math.Min(maxBytes, buffer.Length) : buffer.Length;
			nint read = NativeRead(fd, ref buffer[0], (nuint)limit);
			if (read <= 0) return false;
			bytesRead = (int)read;
			return true;
		}
		finally
		{
			NativeClose(fd);
		}
	}

	private static bool TryFormatProcPath(Span<byte> dest, int pid, ReadOnlySpan<byte> suffix)
	{
		ReadOnlySpan<byte> prefix = "/proc/"u8;
		if (dest.Length < prefix.Length + 12 + suffix.Length + 1) return false;
		prefix.CopyTo(dest);
		int pos = prefix.Length;
		if (!Utf8Formatter.TryFormat(pid, dest[pos..], out int written)) return false;
		pos += written;
		suffix.CopyTo(dest[pos..]);
		pos += suffix.Length;
		dest[pos] = 0;
		return true;
	}

	private static bool TryFormatProcFdPath(Span<byte> dest, int pid, ReadOnlySpan<byte> middle, int fd)
	{
		ReadOnlySpan<byte> prefix = "/proc/"u8;
		if (dest.Length < prefix.Length + 12 + middle.Length + 12 + 1) return false;
		prefix.CopyTo(dest);
		int pos = prefix.Length;
		if (!Utf8Formatter.TryFormat(pid, dest[pos..], out int w1)) return false;
		pos += w1;
		middle.CopyTo(dest[pos..]);
		pos += middle.Length;
		if (!Utf8Formatter.TryFormat(fd, dest[pos..], out int w2)) return false;
		pos += w2;
		dest[pos] = 0;
		return true;
	}

	private static bool TryNextToken(ref ReadOnlySpan<byte> cursor, out ReadOnlySpan<byte> token)
	{
		int i = 0;
		while (i < cursor.Length && (cursor[i] == (byte)' ' || cursor[i] == (byte)'\t' || cursor[i] == (byte)'\r' || cursor[i] == (byte)'\n'))
			i++;
		if (i >= cursor.Length)
		{
			cursor = ReadOnlySpan<byte>.Empty;
			token = ReadOnlySpan<byte>.Empty;
			return false;
		}
		int start = i;
		while (i < cursor.Length && cursor[i] != (byte)' ' && cursor[i] != (byte)'\t' && cursor[i] != (byte)'\r' && cursor[i] != (byte)'\n')
			i++;
		token = cursor[start..i];
		cursor = cursor[i..];
		return true;
	}

	private static ReadOnlySpan<byte> TrimAscii(ReadOnlySpan<byte> span)
	{
		int start = 0;
		while (start < span.Length && (span[start] == (byte)' ' || span[start] == (byte)'\t' || span[start] == (byte)'\r' || span[start] == (byte)'\n'))
			start++;
		int end = span.Length - 1;
		while (end >= start && (span[end] == (byte)' ' || span[end] == (byte)'\t' || span[end] == (byte)'\r' || span[end] == (byte)'\n'))
			end--;
		return span[start..(end + 1)];
	}

	private static bool TryParseLeadingUlong(ReadOnlySpan<byte> span, out ulong value)
	{
		ReadOnlySpan<byte> trimmed = TrimAscii(span);
		return Utf8Parser.TryParse(trimmed, out value, out _);
	}

	private static bool TryParseLeadingLong(ReadOnlySpan<byte> span, out long value)
	{
		ReadOnlySpan<byte> trimmed = TrimAscii(span);
		return Utf8Parser.TryParse(trimmed, out value, out _);
	}

	private static string ReadComm(int pid)
	{
		try { return File.ReadAllText($"/proc/{pid}/comm").Trim(); }
		catch { return ""; }
	}

	private static string ReadProcessUser(string procDir)
	{
		try
		{
			foreach (string line in File.ReadLines(Path.Combine(procDir, "status")))
			{
				if (!line.StartsWith("Uid:", StringComparison.Ordinal)) continue;
				string[] tokens = line[4..].Split('\t', ' ', StringSplitOptions.RemoveEmptyEntries);
				if (tokens.Length > 0 && int.TryParse(tokens[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int uid))
					return PasswdUsers.Value.TryGetValue(uid, out string? name) ? name : uid.ToString(CultureInfo.InvariantCulture);
				break;
			}
		}
		catch
		{
		}
		return "";
	}

	private static Dictionary<int, string> LoadPasswdUsers()
	{
		var map = new Dictionary<int, string>();
		try
		{
			foreach (string line in File.ReadLines("/etc/passwd"))
			{
				string[] parts = line.Split(':');
				if (parts.Length >= 3 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int uid))
					map.TryAdd(uid, parts[0]);
			}
		}
		catch
		{
		}
		return map;
	}

	private static int CountOpenFds(string procDir)
	{
		try { return Directory.EnumerateFileSystemEntries(Path.Combine(procDir, "fd")).Count(); }
		catch { return -1; }
	}

	private static string ReadSymlink(string path)
	{
		try
		{
			FileSystemInfo? target = File.ResolveLinkTarget(path, returnFinalTarget: false);
			string result = target?.FullName ?? "";
			const string deleted = " (deleted)";
			return result.EndsWith(deleted, StringComparison.Ordinal) ? result[..^deleted.Length] : result;
		}
		catch
		{
			return "";
		}
	}

	private static string ReadCmdline(int pid, byte[] buffer)
	{
		Span<byte> path = stackalloc byte[48];
		if (!TryFormatProcPath(path, pid, "/cmdline"u8) || !TryReadSmallFile(path, buffer, out int bytesRead, out _, MaxCmdlineBytes))
			return "";

		ReadOnlySpan<byte> data = buffer.AsSpan(0, bytesRead);
		var sb = new StringBuilder(Math.Min(bytesRead, 256));
		int i = 0;
		while (i < data.Length)
		{
			while (i < data.Length && data[i] == 0) i++;
			if (i >= data.Length) break;
			int start = i;
			while (i < data.Length && data[i] != 0) i++;
			if (sb.Length > 0) sb.Append(' ');
			sb.Append(Encoding.UTF8.GetString(data[start..i]));
		}
		return sb.ToString();
	}

	private static string DescribeState(char state) => state switch
	{
		'R' => "Running",
		'S' => "Sleeping",
		'D' => "Disk sleep",
		'Z' => "Zombie",
		'T' => "Stopped",
		't' => "Tracing",
		'I' => "Idle",
		_ => state.ToString()
	};

	private static string FormatMb(int mb) =>
		mb >= 1024 ? $"{(mb / 1024.0).ToString("0.0", CultureInfo.InvariantCulture)} GB" : $"{mb} MB";

	private static string Truncate(string text, int max) =>
		text.Length <= max ? text : text[..(max - 1)] + "…";

	private static string FriendlyName(string raw)
	{
		if (FriendlyNames.TryGetValue(raw, out string? mapped)) return mapped;
		if (raw.StartsWith("Web Content", StringComparison.OrdinalIgnoreCase)) return "Zen";
		if (raw.StartsWith("MainThread", StringComparison.OrdinalIgnoreCase)) return "App";
		if (raw.Length > 1 && char.IsLower(raw[0]))
			return char.ToUpperInvariant(raw[0]) + raw[1..];
		return raw;
	}

	private static string Sanitize(string name) =>
		name.Replace('|', ' ').Replace(';', ' ').Trim();
}
