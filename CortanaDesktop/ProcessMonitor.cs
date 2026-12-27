using System.Globalization;
using CortanaLib.Runtime;

namespace CortanaDesktop;

internal readonly record struct ProcessEntry(
	string Name,
	double CpuPercent,
	double GpuPercent,
	int RamMb,
	int VramMb,
	int Count,
	string RawName);

/// Lightweight /proc reader for top active processes (grouped by app name) with CPU%, effective GPU%, RAM, and VRAM
internal static class ProcessMonitor
{
	private static readonly Lock Gate = new();
	private static readonly Dictionary<int, (string Name, ulong StartTime, ulong CpuJiffies, ulong GpuNs)> PrevProcs = [];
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

	public static string FormatTopProcesses(int count = 10)
	{
		IReadOnlyList<ProcessEntry> top = SampleTopProcesses(count);
		if (top.Count == 0) return "";
		return string.Join(";", top.Select(p =>
			$"{Sanitize(p.Name)}|{p.CpuPercent.ToString("0.0", CultureInfo.InvariantCulture)}|{p.GpuPercent.ToString("0.0", CultureInfo.InvariantCulture)}|{p.RamMb.ToString(CultureInfo.InvariantCulture)}|{p.VramMb.ToString(CultureInfo.InvariantCulture)}|{p.Count.ToString(CultureInfo.InvariantCulture)}|{Sanitize(p.RawName)}"));
	}

	internal static IReadOnlyList<ProcessEntry> SampleTopProcesses(int count = 10)
	{
		if (!OperatingSystem.IsLinux()) return [];

		try
		{
			ulong scanStartUptimeTicks = ReadUptimeTicks();
			ulong totalJiffies = ReadTotalCpuJiffies();
			long nowTickMs = Environment.TickCount64;
			double gpuPowerFactor = MachineMetrics.GpuPowerFactor();
			var current = new Dictionary<int, (string Name, string RawName, ulong StartTime, ulong CpuJiffies, ulong GpuNs, int RamMb, int VramMb)>();

			foreach (string dir in Directory.EnumerateDirectories("/proc"))
			{
				string fileName = Path.GetFileName(dir);
				if (!int.TryParse(fileName, NumberStyles.None, CultureInfo.InvariantCulture, out int pid)) continue;

				if (!TryReadProcess(dir, out string rawName, out ulong startTime, out ulong procJiffies, out int ramMb)) continue;
				if (ramMb <= 0 && procJiffies == 0) continue;

				(ulong gpuNs, int vramMb) = ReadProcessGpu(dir);
				string name = FriendlyName(rawName);
				current[pid] = (name, rawName, startTime, procJiffies, gpuNs, ramMb, vramMb);
			}

			var grouped = new Dictionary<string, (double Cpu, double Gpu, int Ram, int Vram, int Count, string PrimaryRaw, int PrimaryRam)>(StringComparer.OrdinalIgnoreCase);

			lock (Gate)
			{
				ulong totalDelta = totalJiffies > _prevTotalJiffies ? totalJiffies - _prevTotalJiffies : 0;
				long elapsedMs = _prevTickMs > 0 && nowTickMs > _prevTickMs ? nowTickMs - _prevTickMs : 0;
				bool haveCpuBaseline = _prevTotalJiffies > 0 && totalDelta > 0;
				double elapsedNs = elapsedMs * 1_000_000.0;

				foreach ((int pid, (string name, string rawName, ulong startTime, ulong jiffies, ulong gpuNs, int ramMb, int vramMb)) in current)
				{
					double cpu = 0;
					double gpu = 0;
					if (PrevProcs.TryGetValue(pid, out var prev) && prev.StartTime == startTime && prev.Name == name)
					{
						if (haveCpuBaseline && jiffies >= prev.CpuJiffies)
							cpu = Math.Clamp((jiffies - prev.CpuJiffies) / (double)totalDelta * 100.0, 0, 100);
						if (elapsedNs > 0 && gpuNs >= prev.GpuNs && prev.GpuNs > 0)
							gpu = Math.Clamp((gpuNs - prev.GpuNs) / elapsedNs * 100.0 * gpuPowerFactor, 0, 100);
					}
					else if (haveCpuBaseline && _prevScanStartUptimeTicks > 0 && startTime + 10 >= _prevScanStartUptimeTicks)
					{
						// Short-lived process (e.g. cc1plus/clang++) spawned during this sample window: all of its CPU/GPU time belongs to this interval
						if (jiffies > 0)
							cpu = Math.Clamp(jiffies / (double)totalDelta * 100.0, 0, 100);
						if (elapsedNs > 0 && gpuNs > 0)
							gpu = Math.Clamp(gpuNs / elapsedNs * 100.0 * gpuPowerFactor, 0, 100);
					}

					if (grouped.TryGetValue(name, out var agg))
					{
						bool preferRaw = PreferMainBinary(rawName, agg.PrimaryRaw, ramMb, agg.PrimaryRam);
						grouped[name] = (
							Math.Min(100, agg.Cpu + cpu),
							Math.Min(100, agg.Gpu + gpu),
							agg.Ram + ramMb,
							agg.Vram + vramMb,
							agg.Count + 1,
							preferRaw ? rawName : agg.PrimaryRaw,
							preferRaw ? ramMb : agg.PrimaryRam);
					}
					else
					{
						grouped[name] = (cpu, gpu, ramMb, vramMb, 1, rawName, ramMb);
					}
				}

				PrevProcs.Clear();
				foreach ((int pid, (string name, _, ulong startTime, ulong jiffies, ulong gpuNs, _, _)) in current)
					PrevProcs[pid] = (name, startTime, jiffies, gpuNs);
				_prevTotalJiffies = totalJiffies;
				_prevScanStartUptimeTicks = scanStartUptimeTicks;
				_prevTickMs = nowTickMs;
			}

			int limit = Math.Clamp(count, 1, 15);
			List<ProcessEntry> all =
			[
				.. grouped
					.Select(kv => new ProcessEntry(
						kv.Key,
						Math.Round(kv.Value.Cpu, 1),
						Math.Round(kv.Value.Gpu, 1),
						kv.Value.Ram,
						kv.Value.Vram,
						kv.Value.Count,
						kv.Value.PrimaryRaw))
					.Where(p => p.RamMb >= 15 || p.VramMb >= 32 || p.CpuPercent >= 0.4 || p.GpuPercent >= 0.4)
			];

			var selected = new Dictionary<string, ProcessEntry>(StringComparer.OrdinalIgnoreCase);
			void TryInclude(IEnumerable<ProcessEntry> source, int take)
			{
				foreach (ProcessEntry p in source.Take(take))
				{
					if (selected.Count >= limit) break;
					selected.TryAdd(p.Name, p);
				}
			}

			TryInclude(all.Where(p => p.CpuPercent >= 0.4).OrderByDescending(p => p.CpuPercent), 3);
			TryInclude(all.Where(p => p.GpuPercent >= 0.4).OrderByDescending(p => p.GpuPercent), 2);
			TryInclude(all.Where(p => p.VramMb >= 64).OrderByDescending(p => p.VramMb), 3);
			TryInclude(all.OrderByDescending(p => p.RamMb), 3);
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

	private static bool PreferMainBinary(string candidate, string existing, int candidateRam, int existingRam)
	{
		bool candidateHelper = IsHelperProcess(candidate);
		bool existingHelper = IsHelperProcess(existing);
		if (candidateHelper != existingHelper) return !candidateHelper;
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
				long fileVramKb = 0;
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
					else if (line.StartsWith("drm-memory-vram:", StringComparison.Ordinal))
					{
						int colon = line.IndexOf(':');
						string[] tokens = line[(colon + 1)..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
						if (tokens.Length >= 1 && long.TryParse(tokens[0], NumberStyles.None, CultureInfo.InvariantCulture, out long val))
						{
							string unit = tokens.Length >= 2 ? tokens[1] : "KiB";
							fileVramKb += unit.StartsWith("Mi", StringComparison.OrdinalIgnoreCase) ? val * 1024
								: unit.StartsWith("Gi", StringComparison.OrdinalIgnoreCase) ? val * 1024 * 1024
								: unit.StartsWith("Ki", StringComparison.OrdinalIgnoreCase) ? val
								: val / 1024;
						}
					}
				}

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

	private static bool TryReadProcess(string procDir, out string name, out ulong startTime, out ulong jiffies, out int ramMb)
	{
		name = "";
		startTime = 0;
		jiffies = 0;
		ramMb = 0;

		try
		{
			string stat = File.ReadAllText(Path.Combine(procDir, "stat"));
			int open = stat.IndexOf('(');
			int close = stat.LastIndexOf(')');
			if (open < 0 || close <= open) return false;

			name = stat[(open + 1)..close].Trim();
			if (name.Length == 0) return false;

			string[] rest = stat[(close + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
			if (rest.Length < 20) return false;

			if (!ulong.TryParse(rest[11], NumberStyles.None, CultureInfo.InvariantCulture, out ulong utime)) return false;
			if (!ulong.TryParse(rest[12], NumberStyles.None, CultureInfo.InvariantCulture, out ulong stime)) return false;
			ulong.TryParse(rest[19], NumberStyles.None, CultureInfo.InvariantCulture, out startTime);
			jiffies = utime + stime;

			string[] statm = File.ReadAllText(Path.Combine(procDir, "statm")).Split(' ', StringSplitOptions.RemoveEmptyEntries);
			if (statm.Length >= 2 && long.TryParse(statm[1], NumberStyles.None, CultureInfo.InvariantCulture, out long rssPages))
				ramMb = (int)(rssPages * PageSizeKb / 1024);

			return true;
		}
		catch
		{
			return false;
		}
	}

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
