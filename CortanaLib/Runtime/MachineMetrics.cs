using System.Globalization;
using System.Text.RegularExpressions;
using CortanaLib.Contracts;

namespace CortanaLib.Runtime;

/// Reads CPU/RAM/GPU/disk/uptime straight from /proc and /sys. Works on both the Pi and the desktop
public static class MachineMetrics
{
	private static readonly string[] CpuHwmon = ["k10temp", "coretemp", "zenpower", "cpu_thermal", "acpitz"];
	private static readonly string[] GpuHwmon = ["amdgpu", "nouveau", "i915"];

	private static (ulong Idle, ulong Total) _previous;
	private static (long Ticks, double Microjoules) _energy;
	private static readonly Lock NetGate = new();
	private static (long Ticks, ulong Rx, ulong Tx) _prevNet;

	public static (double UsedGb, double TotalGb)? Vram()
	{
		if (!OperatingSystem.IsLinux()) return null;

		try
		{
			double usedBytes = 0;
			double totalBytes = 0;

			foreach (string card in Directory.EnumerateDirectories("/sys/class/drm", "card?"))
			{
				string device = Path.Combine(card, "device");
				if (ReadNumber(Path.Combine(device, "mem_info_vram_total")) is not { } total || total <= 0) continue;
				double used = ReadNumber(Path.Combine(device, "mem_info_vram_used")) ?? 0;
				totalBytes += total;
				usedBytes += Math.Clamp(used, 0, total);
			}

			if (totalBytes <= 0) return null;
			const double gb = 1024d * 1024 * 1024;
			return (usedBytes / gb, totalBytes / gb);
		}
		catch
		{
			return null;
		}
	}

	public static (string Down, string Up)? NetworkRates()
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
			lock (NetGate)
			{
				var prev = _prevNet;
				_prevNet = (nowTicks, rx, tx);
				if (prev.Ticks == 0 || nowTicks <= prev.Ticks) return ("0K/s", "0K/s");

				double seconds = (nowTicks - prev.Ticks) / 1000.0;
				double down = rx >= prev.Rx ? (rx - prev.Rx) / seconds : 0;
				double up = tx >= prev.Tx ? (tx - prev.Tx) / seconds : 0;
				return (FormatRate(down), FormatRate(up));
			}
		}
		catch
		{
			return null;
		}
	}

	public static string FormatRate(double bytesPerSec) => bytesPerSec switch
	{
		>= 1024 * 1024 * 10 => $"{bytesPerSec / (1024 * 1024):0}M/s",
		>= 1024 * 1024 => $"{bytesPerSec / (1024 * 1024):0.0}M/s",
		>= 1024 * 10 => $"{bytesPerSec / 1024:0}K/s",
		>= 1024 => $"{bytesPerSec / 1024:0.0}K/s",
		_ => "0K/s"
	};

	public static MachineSample Collect()
	{
		(double used, double total) memory = Memory();
		(double used, double total) disk = Disk();

		return new MachineSample(
			Environment.MachineName,
			OperatingSystemName(),
			CpuLoad(),
			Temperature(CpuHwmon),
			memory.used,
			memory.total,
			GpuBusy(),
			Temperature(GpuHwmon),
			disk.used,
			disk.total,
			Uptime(),
			GpuWatts(),
			CpuWatts(),
			Disks());
	}

	public static string Render(MachineSample sample)
	{
		var lines = new List<string>
		{
			$"{sample.Host} ({sample.Os})",
			$"CPU: {sample.CpuLoad:F0}%{(sample.CpuTemp > 0 ? $" - {sample.CpuTemp:F0}°C" : "")}{(sample.CpuPower > 0 ? $" - {sample.CpuPower:F0}W" : "")}",
			$"RAM: {sample.MemoryUsed:F1}/{sample.MemoryTotal:F1} GB"
		};

		if (sample.GpuTemp > 0 || sample.GpuLoad > 0)
			lines.Add($"GPU: {sample.GpuLoad:F0}%{(sample.GpuTemp > 0 ? $" - {sample.GpuTemp:F0}°C" : "")}{(sample.GpuPower > 0 ? $" - {sample.GpuPower:F0}W" : "")}");

		if (sample.Disks is { Count: > 0 } disks)
			lines.AddRange(disks.Select(disk => $"Disk {disk.Name}: {disk.Used:F0}/{disk.Total:F0} GB"));
		else
			lines.Add($"Disk: {sample.DiskUsed:F0}/{sample.DiskTotal:F0} GB");
		lines.Add($"Uptime: {Units.Elapsed(TimeSpan.FromSeconds(sample.Uptime))}");

		return string.Join("\n", lines);
	}

	private static string OperatingSystemName()
	{
		try
		{
			foreach (string line in File.ReadLines("/etc/os-release"))
				if (line.StartsWith("PRETTY_NAME=", StringComparison.Ordinal))
					return line[12..].Trim('"');
		}
		catch (IOException) { }

		return Environment.OSVersion.Platform.ToString();
	}

	private static double CpuLoad()
	{
		try
		{
			string[] fields = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries);
			ulong[] values = fields.Skip(1).Select(field => ulong.Parse(field, CultureInfo.InvariantCulture)).ToArray();

			ulong idle = values[3] + (values.Length > 4 ? values[4] : 0);
			ulong total = values.Aggregate(0UL, (sum, value) => sum + value);

			(ulong idle, ulong total) previous = _previous;
			_previous = (idle, total);

			if (previous.total == 0 || total <= previous.total) return 0;

			double busy = total - previous.total - (double)(idle - previous.idle);
			return Math.Clamp(busy / (total - previous.total) * 100, 0, 100);
		}
		catch (Exception)
		{
			return 0;
		}
	}

	private static (double Used, double Total) Memory()
	{
		try
		{
			var values = new Dictionary<string, double>();
			foreach (string line in File.ReadLines("/proc/meminfo"))
			{
				string[] parts = line.Split(':', 2);
				if (parts.Length != 2) continue;

				string number = parts[1].Trim().Split(' ')[0];
				if (double.TryParse(number, CultureInfo.InvariantCulture, out double kilobytes))
					values[parts[0]] = kilobytes / 1024 / 1024;
			}

			double total = values.GetValueOrDefault("MemTotal");
			double available = values.GetValueOrDefault("MemAvailable");
			return (Math.Max(0, total - available), total);
		}
		catch (Exception)
		{
			return (0, 0);
		}
	}

	private static (double Used, double Total) Disk()
	{
		try
		{
			var root = new DriveInfo("/");
			double total = root.TotalSize / 1024d / 1024 / 1024;
			return (total - root.AvailableFreeSpace / 1024d / 1024 / 1024, total);
		}
		catch (Exception)
		{
			return (0, 0);
		}
	}

	/// Every disk as a fact. A key per disk, so the slow facts a source describes itself with stay flat
	public static IEnumerable<KeyValuePair<string, string>> DiskFacts(MachineSample sample) =>
		sample.Disks is { Count: > 0 } disks
			? disks.Select(disk => new KeyValuePair<string, string>(DiskFactPrefix + disk.Name,
				$"{disk.Used:F0}/{disk.Total:F0} GB"))
			: [new("disk", $"{sample.DiskUsed:F0}/{sample.DiskTotal:F0} GB")];

	public const string DiskFactPrefix = "disk:";

	private static readonly string[] IgnoredFilesystems = ["squashfs", "erofs", "iso9660", "udf", "overlay", "tmpfs", "ramfs"];
	private static readonly string[] IgnoredMounts = ["/boot", "/efi", "/snap", "/var/lib/snapd", "/var/lib/flatpak", "/var/lib/docker", "/run", "/sys", "/proc"];

	/// Mounted block-device filesystems. A device mounted more than once (btrfs subvolumes, bind mounts)
	/// counts once, under its shortest mount point
	private static List<DiskVolume> Disks()
	{
		var volumes = new List<DiskVolume>();

		try
		{
			Dictionary<string, string> labels = DiskLabels();
			var chosen = new Dictionary<string, (string Device, string Mount)>();

			foreach (string line in File.ReadLines("/proc/self/mounts"))
			{
				string[] fields = line.Split(' ');
				if (fields.Length < 3 || !fields[0].StartsWith("/dev/", StringComparison.Ordinal)) continue;
				if (fields[0].StartsWith("/dev/loop", StringComparison.Ordinal) || fields[0].StartsWith("/dev/zram", StringComparison.Ordinal) ||
					fields[0].StartsWith("/dev/ram", StringComparison.Ordinal)) continue;
				if (IgnoredFilesystems.Contains(fields[2])) continue;

				string mount = Unescape(fields[1]);
				if (IgnoredMounts.Any(ignored => mount == ignored || mount.StartsWith(ignored + "/", StringComparison.Ordinal))) continue;

				string device = Resolve(fields[0]);
				if (!chosen.TryGetValue(device, out (string Device, string Mount) known) || mount.Length < known.Mount.Length)
					chosen[device] = (fields[0], mount);
			}

			foreach ((string device, (string original, string mount)) in chosen)
			{
				DriveInfo drive;
				try
				{
					drive = new DriveInfo(mount);
					if (drive.TotalSize <= 0) continue;
				}
				catch (Exception)
				{
					continue;
				}

				string name = labels.TryGetValue(device, out string? label) ? label : Path.GetFileName(original);
				double total = drive.TotalSize / 1024d / 1024 / 1024;
				volumes.Add(new DiskVolume(name, mount, total - drive.AvailableFreeSpace / 1024d / 1024 / 1024, total));
			}
		}
		catch (Exception) { }

		// Keep names unique, they become fact keys
		return [.. volumes
			.OrderBy(volume => volume.Mount == "/" ? "" : volume.Mount, StringComparer.Ordinal)
			.GroupBy(volume => volume.Name)
			.SelectMany(group => group.Count() == 1
				? group
				: group.Select(volume => volume with { Name = $"{volume.Name} ({volume.Mount})" }))];
	}

	/// Filesystem labels keyed by the device they point to
	private static Dictionary<string, string> DiskLabels()
	{
		var labels = new Dictionary<string, string>();

		try
		{
			if (!Directory.Exists("/dev/disk/by-label")) return labels;

			foreach (string link in Directory.EnumerateFileSystemEntries("/dev/disk/by-label"))
				labels[Resolve(link)] = Unescape(Path.GetFileName(link));
		}
		catch (Exception) { }

		return labels;
	}

	private static string Resolve(string path)
	{
		try
		{
			return File.ResolveLinkTarget(path, true)?.FullName ?? path;
		}
		catch (IOException)
		{
			return path;
		}
	}

	/// Mount tables write a space as \040, udev writes it as \x20
	private static string Unescape(string value) =>
		Regex.Replace(value, @"\\(?:x([0-9a-fA-F]{2})|([0-7]{3}))", match => match.Groups[1].Success
			? ((char)Convert.ToInt32(match.Groups[1].Value, 16)).ToString()
			: ((char)Convert.ToInt32(match.Groups[2].Value, 8)).ToString());

	private static long Uptime()
	{
		try
		{
			return (long)double.Parse(File.ReadAllText("/proc/uptime").Split(' ')[0], CultureInfo.InvariantCulture);
		}
		catch (Exception)
		{
			return 0;
		}
	}

	private static double Temperature(IEnumerable<string> drivers)
	{
		string[] wanted = drivers as string[] ?? drivers.ToArray();

		try
		{
			foreach (string directory in Directory.EnumerateDirectories("/sys/class/hwmon"))
			{
				string namePath = Path.Combine(directory, "name");
				if (!File.Exists(namePath)) continue;
				if (!wanted.Contains(File.ReadAllText(namePath).Trim())) continue;

				double reading = HighestTemperature(directory);
				if (reading > 0) return reading;
			}
		}
		catch (Exception) { }

		return 0;
	}

	private static double HighestTemperature(string directory)
	{
		double highest = 0;

		foreach (string file in Directory.EnumerateFiles(directory, "temp*_input"))
		{
			try
			{
				if (double.TryParse(File.ReadAllText(file).Trim(), CultureInfo.InvariantCulture, out double milli))
					highest = Math.Max(highest, milli / 1000);
			}
			catch (IOException) { }
		}

		return highest;
	}

	/// Package power. Sensors that report watts directly are used as is; energy counters (RAPL on Intel
	/// and AMD, amd_energy) are differenced between samples. RAPL's energy_uj is root-only on recent
	/// kernels, so without access (or a driver) this reads 0 and the sensor stays quiet
	private static double CpuWatts()
	{
		try
		{
			foreach (string directory in HwmonDirectories(CpuHwmon))
				if ((ReadNumber(Path.Combine(directory, "power1_input")) ?? ReadNumber(Path.Combine(directory, "power1_average"))) is { } microwatts and > 0)
					return Math.Round(microwatts / 1_000_000, 1);

			if (CpuEnergy() is not { } energy) return 0;

			(long Ticks, double Microjoules) previous = _energy;
			_energy = (Environment.TickCount64, energy.Microjoules);
			if (previous.Ticks == 0 || _energy.Ticks <= previous.Ticks) return 0;

			double delta = energy.Microjoules - previous.Microjoules;
			if (delta < 0) delta += energy.Range;
			if (delta < 0 || (energy.Range > 0 && delta > energy.Range)) return 0;

			return Math.Round(delta / 1000 / (_energy.Ticks - previous.Ticks), 1);
		}
		catch (Exception)
		{
			return 0;
		}
	}

	private static (double Microjoules, double Range)? CpuEnergy()
	{
		double total = 0;
		double range = 0;
		var found = false;

		foreach (string directory in HwmonDirectories(["amd_energy"]))
			foreach (string file in Directory.EnumerateFiles(directory, "energy*_label"))
			{
				if (!File.ReadAllText(file).Trim().StartsWith("Esocket", StringComparison.Ordinal)) continue;
				if (ReadNumber(file.Replace("_label", "_input", StringComparison.Ordinal)) is not { } value) continue;

				total += value;
				found = true;
			}

		if (found) return (total, range);

		if (!Directory.Exists("/sys/class/powercap")) return null;

		foreach (string zone in Directory.EnumerateDirectories("/sys/class/powercap", "intel-rapl:?"))
		{
			string name = Path.Combine(zone, "name");
			if (!File.Exists(name) || !File.ReadAllText(name).Trim().StartsWith("package", StringComparison.Ordinal)) continue;
			if (ReadNumber(Path.Combine(zone, "energy_uj")) is not { } energy) continue;

			total += energy;
			range += ReadNumber(Path.Combine(zone, "max_energy_range_uj")) ?? 0;
			found = true;
		}

		return found ? (total, range) : null;
	}

	private static IEnumerable<string> HwmonDirectories(string[] drivers)
	{
		if (!Directory.Exists("/sys/class/hwmon")) yield break;

		foreach (string directory in Directory.EnumerateDirectories("/sys/class/hwmon"))
		{
			string name = Path.Combine(directory, "name");
			if (File.Exists(name) && drivers.Contains(File.ReadAllText(name).Trim())) yield return directory;
		}
	}

	private static double GpuWatts()
	{
		try
		{
			foreach (string card in Directory.EnumerateDirectories("/sys/class/drm", "card?"))
			{
				string hwmon = Path.Combine(card, "device", "hwmon");
				if (!Directory.Exists(hwmon)) continue;

				string sensors = Directory.EnumerateDirectories(hwmon, "hwmon*").FirstOrDefault() ?? "";
				if (sensors.Length > 0 && ReadNumber(Path.Combine(sensors, "power1_average")) is { } microwatts)
					return Math.Round(microwatts / 1_000_000, 1);
			}
		}
		catch (Exception) { }

		return 0;
	}

	/// Effective load power ratio (drawn / cap, clamped 0..1) matching nvtop #422 so GPU sensor and per-process GPU% agree
	public static double GpuPowerFactor()
	{
		if (!OperatingSystem.IsLinux()) return 1.0;

		try
		{
			foreach (string card in Directory.EnumerateDirectories("/sys/class/drm", "card?"))
			{
				string hwmon = Path.Combine(card, "device", "hwmon");
				if (!Directory.Exists(hwmon)) continue;

				string sensors = Directory.EnumerateDirectories(hwmon, "hwmon*").FirstOrDefault() ?? "";
				if (sensors.Length > 0 &&
					ReadNumber(Path.Combine(sensors, "power1_average")) is { } drawn &&
					ReadNumber(Path.Combine(sensors, "power1_cap")) is { } budget &&
					budget > 0)
					return Math.Clamp(drawn / budget, 0, 1);
			}
		}
		catch (Exception) { }

		return 1.0;
	}

	private static double GpuBusy()
	{
		double sum = 0;
		var count = 0;

		try
		{
			foreach (string card in Directory.EnumerateDirectories("/sys/class/drm", "card?"))
			{
				string device = Path.Combine(card, "device");
				if (ReadNumber(Path.Combine(device, "gpu_busy_percent")) is not { } busy) continue;

				double effective = busy;
				string hwmon = Path.Combine(device, "hwmon");
				string sensors = Directory.Exists(hwmon)
					? Directory.EnumerateDirectories(hwmon, "hwmon*").FirstOrDefault() ?? ""
					: "";

				if (sensors.Length > 0 &&
					ReadNumber(Path.Combine(sensors, "power1_average")) is { } drawn &&
					ReadNumber(Path.Combine(sensors, "power1_cap")) is { } budget &&
					budget > 0)
					effective = Math.Min(busy * (drawn / budget), 100);

				sum += effective;
				count++;
			}
		}
		catch (Exception) { }

		return count > 0 ? sum / count : 0;
	}

	private static double? ReadNumber(string path)
	{
		try
		{
			return File.Exists(path) && double.TryParse(File.ReadAllText(path).Trim(), CultureInfo.InvariantCulture, out double value)
				? value
				: null;
		}
		catch (IOException)
		{
			return null;
		}
	}
}
