using System.Globalization;

namespace CortanaDesktop;

internal readonly record struct ProcessEntry(string Name, double CpuPercent, int RamMb);

internal readonly record struct NetworkRates(double DownBytesPerSec, double UpBytesPerSec);

/// Lightweight /proc reader for top active processes (grouped by app name) and network throughput
internal static class ProcessMonitor
{
	private static readonly Lock Gate = new();
	private static readonly Dictionary<int, (string Name, ulong Jiffies)> PrevProcs = [];
	private static ulong _prevTotalJiffies;
	private static (long Ticks, ulong Rx, ulong Tx) _prevNet;
	private static readonly int PageSizeKb = Math.Max(1, Environment.SystemPageSize / 1024);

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

	public static string FormatTopProcesses(int count = 3)
	{
		IReadOnlyList<ProcessEntry> top = SampleTopProcesses(count);
		if (top.Count == 0) return "";
		return string.Join(";", top.Select(p =>
			$"{Sanitize(p.Name)}|{p.CpuPercent.ToString("0.0", CultureInfo.InvariantCulture)}|{p.RamMb.ToString(CultureInfo.InvariantCulture)}"));
	}

	public static (string Down, string Up)? FormatNetworkRates()
	{
		NetworkRates? rates = SampleNetwork();
		if (rates is not { } r) return null;
		return (FormatRate(r.DownBytesPerSec), FormatRate(r.UpBytesPerSec));
	}

	internal static IReadOnlyList<ProcessEntry> SampleTopProcesses(int count = 3)
	{
		if (!OperatingSystem.IsLinux()) return [];

		try
		{
			ulong totalJiffies = ReadTotalCpuJiffies();
			var current = new Dictionary<int, (string Name, ulong Jiffies, int RamMb)>();

			foreach (string dir in Directory.EnumerateDirectories("/proc"))
			{
				string fileName = Path.GetFileName(dir);
				if (!int.TryParse(fileName, NumberStyles.None, CultureInfo.InvariantCulture, out int pid)) continue;

				if (!TryReadProcess(dir, out string rawName, out ulong procJiffies, out int ramMb)) continue;
				if (ramMb <= 0 && procJiffies == 0) continue;

				string name = FriendlyName(rawName);
				current[pid] = (name, procJiffies, ramMb);
			}

			var grouped = new Dictionary<string, (double Cpu, int Ram)>(StringComparer.OrdinalIgnoreCase);

			lock (Gate)
			{
				ulong totalDelta = totalJiffies > _prevTotalJiffies ? totalJiffies - _prevTotalJiffies : 0;
				bool haveBaseline = _prevTotalJiffies > 0 && totalDelta > 0;

				foreach ((int pid, (string name, ulong jiffies, int ramMb)) in current)
				{
					double cpu = 0;
					if (haveBaseline && PrevProcs.TryGetValue(pid, out var prev) && prev.Name == name && jiffies >= prev.Jiffies)
						cpu = Math.Clamp((jiffies - prev.Jiffies) / (double)totalDelta * 100.0, 0, 100);

					if (grouped.TryGetValue(name, out var agg))
						grouped[name] = (agg.Cpu + cpu, agg.Ram + ramMb);
					else
						grouped[name] = (cpu, ramMb);
				}

				PrevProcs.Clear();
				foreach ((int pid, (string name, ulong jiffies, _)) in current)
					PrevProcs[pid] = (name, jiffies);
				_prevTotalJiffies = totalJiffies;
			}

			return
			[
				.. grouped
					.Select(kv => new ProcessEntry(kv.Key, Math.Round(kv.Value.Cpu, 1), kv.Value.Ram))
					.Where(p => p.RamMb >= 15 || p.CpuPercent >= 0.5)
					// Rank active CPU consumers first, falling back smoothly to RAM usage when idle
					.OrderByDescending(p => p.CpuPercent >= 1.5 ? 1000 + p.CpuPercent * 10 : p.CpuPercent * 25 + p.RamMb / 40.0)
					.ThenByDescending(p => p.RamMb)
					.Take(Math.Clamp(count, 1, 6))
			];
		}
		catch
		{
			return [];
		}
	}

	internal static NetworkRates? SampleNetwork()
	{
		if (!OperatingSystem.IsLinux()) return null;

		try
		{
			ulong rx = 0;
			ulong tx = 0;
			foreach (string line in File.ReadLines("/proc/net/dev").Skip(2))
			{
				int colon = line.IndexOf(':');
				if (colon <= 0) continue;
				string iface = line[..colon].Trim();
				if (iface == "lo" || iface.StartsWith("docker", StringComparison.Ordinal)
					|| iface.StartsWith("veth", StringComparison.Ordinal)
					|| iface.StartsWith("br-", StringComparison.Ordinal))
					continue;

				string[] cols = line[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
				if (cols.Length < 10) continue;
				if (ulong.TryParse(cols[0], NumberStyles.None, CultureInfo.InvariantCulture, out ulong r)) rx += r;
				if (ulong.TryParse(cols[8], NumberStyles.None, CultureInfo.InvariantCulture, out ulong t)) tx += t;
			}

			long nowTicks = Environment.TickCount64;
			lock (Gate)
			{
				var prev = _prevNet;
				_prevNet = (nowTicks, rx, tx);
				if (prev.Ticks == 0 || nowTicks <= prev.Ticks) return new NetworkRates(0, 0);

				double seconds = (nowTicks - prev.Ticks) / 1000.0;
				double down = rx >= prev.Rx ? (rx - prev.Rx) / seconds : 0;
				double up = tx >= prev.Tx ? (tx - prev.Tx) / seconds : 0;
				return new NetworkRates(down, up);
			}
		}
		catch
		{
			return null;
		}
	}

	internal static string FormatRate(double bytesPerSec) => bytesPerSec switch
	{
		>= 1024 * 1024 * 10 => $"{bytesPerSec / (1024 * 1024):0}M/s",
		>= 1024 * 1024 => $"{bytesPerSec / (1024 * 1024):0.0}M/s",
		>= 1024 * 10 => $"{bytesPerSec / 1024:0}K/s",
		>= 1024 => $"{bytesPerSec / 1024:0.0}K/s",
		_ => "0K/s"
	};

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

	private static bool TryReadProcess(string procDir, out string name, out ulong jiffies, out int ramMb)
	{
		name = "";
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
			if (rest.Length < 13) return false;

			if (!ulong.TryParse(rest[11], NumberStyles.None, CultureInfo.InvariantCulture, out ulong utime)) return false;
			if (!ulong.TryParse(rest[12], NumberStyles.None, CultureInfo.InvariantCulture, out ulong stime)) return false;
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
