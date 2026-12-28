using System.Globalization;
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
		int VramMb);

	private sealed record InspectBaseline(
		ulong TotalJiffies,
		ulong ScanUptimeTicks,
		long TickMs,
		Dictionary<int, (ulong StartTime, ulong CpuJiffies, ulong GpuNs)> Pids);

	private static readonly Lock Gate = new();
	private static readonly Dictionary<int, (string Name, ulong StartTime, ulong CpuJiffies, ulong GpuNs)> PrevProcs = [];
	private static readonly Dictionary<int, (double Cpu, double Gpu, int RamMb, int VramMb, string Name)> LastByPid = [];
	private static readonly Dictionary<string, ProcessEntry> LastByGroup = new(StringComparer.OrdinalIgnoreCase);
	private static readonly Dictionary<string, InspectBaseline> InspectBaselines = new(StringComparer.OrdinalIgnoreCase);
	private static readonly Lazy<Dictionary<int, string>> PasswdUsers = new(LoadPasswdUsers);
	private static ulong _prevTotalJiffies;
	private static ulong _prevScanStartUptimeTicks;
	private static long _prevTickMs;
	private static readonly int PageSizeKb = Math.Max(1, Environment.SystemPageSize / 1024);
	private const double ClockTicksPerSecond = 100.0;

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
		var matches = new List<(int Pid, string Name, string RawName, double Cpu, double Gpu, int RamMb, int VramMb, string Cmd)>();
		foreach (string dir in Directory.EnumerateDirectories("/proc"))
		{
			string fileName = Path.GetFileName(dir);
			if (!int.TryParse(fileName, NumberStyles.None, CultureInfo.InvariantCulture, out int pid)) continue;
			if (!TryReadProcess(dir, out ProcRaw raw)) continue;

			string exe = ReadSymlink(Path.Combine(dir, "exe"));
			string exeBase = exe.Length > 0 ? Path.GetFileName(exe) : "";
			string cmd = ReadCmdline(dir);

			bool hit = raw.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)
				|| raw.RawName.Contains(needle, StringComparison.OrdinalIgnoreCase)
				|| exeBase.Contains(needle, StringComparison.OrdinalIgnoreCase)
				|| cmd.Contains(needle, StringComparison.OrdinalIgnoreCase);
			if (!hit) continue;

			double cpu = 0, gpu = 0;
			int vramMb = 0;
			lock (Gate)
			{
				if (LastByPid.TryGetValue(pid, out var cached))
				{
					cpu = cached.Cpu;
					gpu = cached.Gpu;
					vramMb = cached.VramMb;
				}
			}
			if (vramMb == 0)
				(_, vramMb) = ReadProcessGpu(dir);

			matches.Add((pid, raw.Name, raw.RawName, Math.Round(cpu, 1), Math.Round(gpu, 1), raw.RamMb, vramMb, cmd));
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

		var all = new List<(ProcRaw Proc, string ExeBase, string Arg0Base)>();
		foreach (string dir in Directory.EnumerateDirectories("/proc"))
		{
			string fileName = Path.GetFileName(dir);
			if (!int.TryParse(fileName, NumberStyles.None, CultureInfo.InvariantCulture, out _)) continue;
			if (!TryReadProcess(dir, out ProcRaw proc)) continue;

			string exe = ReadSymlink(Path.Combine(dir, "exe"));
			string exeBase = exe.Length > 0 ? Path.GetFileName(exe) : "";
			string cmd = ReadCmdline(dir);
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
			pid = roots.OrderByDescending(p => TryReadProcess($"/proc/{p}", out var r) ? r.RamMb : 0).First();
		}

		string procDir = $"/proc/{pid}";
		if (!Directory.Exists(procDir) || !TryReadProcess(procDir, out ProcRaw primary))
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
		foreach (string dir in Directory.EnumerateDirectories("/proc"))
		{
			string fileName = Path.GetFileName(dir);
			if (!int.TryParse(fileName, NumberStyles.None, CultureInfo.InvariantCulture, out int otherPid)) continue;
			if (otherPid == pid)
			{
				(ulong gNs, int vMb) = ReadProcessGpu(dir);
				groupProcs.Add(primary with { GpuNs = gNs, VramMb = vMb });
				continue;
			}
			if (!TryReadProcess(dir, out ProcRaw other)) continue;
			if (!other.Name.Equals(primary.Name, StringComparison.OrdinalIgnoreCase)) continue;
			(ulong ogNs, int ovMb) = ReadProcessGpu(dir);
			groupProcs.Add(other with { GpuNs = ogNs, VramMb = ovMb });
		}

		if (groupProcs.Count == 0)
		{
			(ulong gNs, int vMb) = ReadProcessGpu(procDir);
			groupProcs.Add(primary with { GpuNs = gNs, VramMb = vMb });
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
		string command = Truncate(ReadCmdline(procDir), 420);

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

		try
		{
			ulong scanStartUptimeTicks = ReadUptimeTicks();
			ulong totalJiffies = ReadTotalCpuJiffies();
			long nowTickMs = Environment.TickCount64;
			double gpuPowerFactor = MachineMetrics.GpuPowerFactor();
			var current = new Dictionary<int, ProcRaw>();

			foreach (string dir in Directory.EnumerateDirectories("/proc"))
			{
				string fileName = Path.GetFileName(dir);
				if (!int.TryParse(fileName, NumberStyles.None, CultureInfo.InvariantCulture, out int pid)) continue;

				if (!TryReadProcess(dir, out ProcRaw proc)) continue;
				if (proc.RamMb <= 0 && proc.CpuJiffies == 0) continue;

				(ulong gpuNs, int vramMb) = ReadProcessGpu(dir);
				current[pid] = proc with { GpuNs = gpuNs, VramMb = vramMb };
			}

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

	private static (ulong GpuNs, int VramMb) ReadProcessGpu(string procDir)
	{
		string fdinfoDir = Path.Combine(procDir, "fdinfo");
		if (!Directory.Exists(fdinfoDir)) return (0, 0);

		try
		{
			HashSet<string>? seenClients = null;
			ulong totalNs = 0;
			long totalVramKb = 0;

			foreach (string file in Directory.EnumerateFiles(fdinfoDir))
			{
				string text;
				try { text = File.ReadAllText(file); }
				catch { continue; }

				if (!text.Contains("drm-client-id:", StringComparison.Ordinal)) continue;

				string? clientId = null;
				ulong fileNs = 0;
				bool hasResident = false;
				long residentVramKb = 0;
				long memoryVramKb = 0;
				long sharedVramKb = 0;
				foreach (string line in text.Split('\n'))
				{
					if (line.StartsWith("drm-client-id:", StringComparison.Ordinal))
						clientId = line[14..].Trim();
					else if (line.StartsWith("drm-engine-gfx:", StringComparison.Ordinal)
						|| line.StartsWith("drm-engine-compute:", StringComparison.Ordinal))
					{
						int colon = line.IndexOf(':');
						string token = line[(colon + 1)..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
						if (ulong.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out ulong ns))
							fileNs += ns;
					}
					else if (line.StartsWith("drm-resident-vram:", StringComparison.Ordinal))
					{
						hasResident = true;
						residentVramKb += ParseDrmMemKb(line);
					}
					else if (line.StartsWith("drm-shared-vram:", StringComparison.Ordinal))
					{
						sharedVramKb += ParseDrmMemKb(line);
					}
					else if (line.StartsWith("drm-memory-vram:", StringComparison.Ordinal))
					{
						memoryVramKb += ParseDrmMemKb(line);
					}
				}

				long fileVramKb = Math.Max(0, (hasResident ? residentVramKb : memoryVramKb) - sharedVramKb);
				if (fileNs == 0 && fileVramKb == 0) continue;
				if (clientId is { Length: > 0 })
				{
					seenClients ??= [];
					if (!seenClients.Add(clientId)) continue;
				}
				totalNs += fileNs;
				totalVramKb += fileVramKb;
			}

			return (totalNs, (int)(totalVramKb / 1024));
		}
		catch
		{
			return (0, 0);
		}
	}

	private static long ParseDrmMemKb(string line)
	{
		int colon = line.IndexOf(':');
		if (colon < 0) return 0;
		string[] tokens = line[(colon + 1)..].Trim().Split(' ', '\t', StringSplitOptions.RemoveEmptyEntries);
		if (tokens.Length == 0 || !long.TryParse(tokens[0], NumberStyles.None, CultureInfo.InvariantCulture, out long val) || val <= 0)
			return 0;
		string unit = tokens.Length >= 2 ? tokens[1] : "B";
		return unit.StartsWith("Mi", StringComparison.OrdinalIgnoreCase) ? val * 1024
			: unit.StartsWith("Gi", StringComparison.OrdinalIgnoreCase) ? val * 1024 * 1024
			: unit.StartsWith("Ki", StringComparison.OrdinalIgnoreCase) ? val
			: val / 1024;
	}

	private static int ReadProcessRamMb(string procDir)
	{
		string[] statm = File.ReadAllText(Path.Combine(procDir, "statm")).Split(' ', StringSplitOptions.RemoveEmptyEntries);
		if (statm.Length < 2 || !long.TryParse(statm[1], NumberStyles.None, CultureInfo.InvariantCulture, out long rssPages) || rssPages <= 0)
			return 0;

		// Prefer PSS from /proc/<pid>/smaps_rollup (divides shared pages proportionally across processes)
		try
		{
			foreach (string line in File.ReadLines(Path.Combine(procDir, "smaps_rollup")))
			{
				if (!line.StartsWith("Pss:", StringComparison.Ordinal)) continue;
				string[] tokens = line[4..].Split(' ', '\t', StringSplitOptions.RemoveEmptyEntries);
				if (tokens.Length > 0 && long.TryParse(tokens[0], NumberStyles.None, CultureInfo.InvariantCulture, out long pssKb))
					return (int)(pssKb / 1024);
				break;
			}
		}
		catch
		{
			// EACCES on root/other-user processes: fall back cleanly to statm (RSS - shared, or RSS)
		}

		if (statm.Length >= 3 && long.TryParse(statm[2], NumberStyles.None, CultureInfo.InvariantCulture, out long sharedPages) && rssPages > sharedPages)
			return (int)((rssPages - sharedPages) * PageSizeKb / 1024);
		return (int)(rssPages * PageSizeKb / 1024);
	}

	private static ulong ReadTotalCpuJiffies()
	{
		string[] fields = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries);
		ulong sum = 0;
		for (int i = 1; i < fields.Length; i++)
		{
			if (ulong.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out ulong value))
				sum += value;
		}
		return sum;
	}

	private static ulong ReadUptimeTicks()
	{
		try
		{
			string text = File.ReadAllText("/proc/uptime");
			int space = text.IndexOf(' ');
			string token = space > 0 ? text[..space] : text.Trim();
			if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds > 0)
				return (ulong)(seconds * ClockTicksPerSecond);
		}
		catch
		{
		}
		return 0;
	}

	private static bool TryReadProcess(string procDir, out ProcRaw proc)
	{
		proc = null!;
		try
		{
			string pidText = Path.GetFileName(procDir);
			if (!int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out int pid)) return false;

			string stat = File.ReadAllText(Path.Combine(procDir, "stat"));
			int open = stat.IndexOf('(');
			int close = stat.LastIndexOf(')');
			if (open < 0 || close <= open) return false;

			string rawName = stat[(open + 1)..close].Trim();
			if (rawName.Length == 0) return false;

			string[] rest = stat[(close + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
			if (rest.Length < 20) return false;

			char state = rest[0].Length > 0 ? rest[0][0] : '?';
			int.TryParse(rest[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ppid);
			if (!ulong.TryParse(rest[11], NumberStyles.None, CultureInfo.InvariantCulture, out ulong utime)) return false;
			if (!ulong.TryParse(rest[12], NumberStyles.None, CultureInfo.InvariantCulture, out ulong stime)) return false;
			int.TryParse(rest[16], NumberStyles.Integer, CultureInfo.InvariantCulture, out int nice);
			int.TryParse(rest[17], NumberStyles.Integer, CultureInfo.InvariantCulture, out int threads);
			ulong.TryParse(rest[19], NumberStyles.None, CultureInfo.InvariantCulture, out ulong startTime);

			int ramMb = ReadProcessRamMb(procDir);

			proc = new ProcRaw(pid, FriendlyName(rawName), rawName, state, ppid, nice, Math.Max(1, threads), startTime, utime + stime, 0, ramMb, 0);
			return true;
		}
		catch
		{
			return false;
		}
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

	private static string ReadCmdline(string procDir)
	{
		try
		{
			byte[] bytes = File.ReadAllBytes(Path.Combine(procDir, "cmdline"));
			if (bytes.Length == 0) return "";
			string[] parts = System.Text.Encoding.UTF8.GetString(bytes)
				.Split('\0', StringSplitOptions.RemoveEmptyEntries);
			return string.Join(' ', parts);
		}
		catch
		{
			return "";
		}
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
