using System.Buffers.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using CortanaLib.Contracts;

namespace CortanaLib.Runtime;

/// Reads CPU/RAM/GPU/disk/uptime straight from /proc and /sys. Works on both the Pi and the desktop
public static partial class MachineMetrics
{
	private static readonly string[] CpuHwmon = ["k10temp", "coretemp", "zenpower", "cpu_thermal", "acpitz"];
	private static readonly string[] GpuHwmon = ["amdgpu", "nouveau", "i915"];
	private static readonly string CachedOsName = ReadOperatingSystemName();
	private const long SysfsCacheTtlMs = 5 * 60 * 1000;
	private const int ScratchSize = 8192;

	private static readonly int OpenReadOnlyFlags =
		RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64 or Architecture.Arm or Architecture.RiscV64
			? 0x80000 // O_RDONLY | O_CLOEXEC on standard Linux architectures
			: 0;

	[ThreadStatic]
	private static byte[]? _scratch;
	private static byte[] Scratch => _scratch ??= new byte[ScratchSize];

	[DllImport("libc", EntryPoint = "open", SetLastError = false)]
	private static extern int NativeOpen(ref byte pathname, int flags);

	[DllImport("libc", EntryPoint = "read", SetLastError = false)]
	private static extern nint NativeRead(int fd, ref byte buf, nuint count);

	[DllImport("libc", EntryPoint = "close", SetLastError = false)]
	private static extern int NativeClose(int fd);

	private sealed record DrmCardPaths(
		byte[]? GpuBusyPath,
		byte[]? VramTotalPath,
		byte[]? VramUsedPath,
		byte[]? PowerAveragePath,
		byte[]? PowerCapPath);

	private sealed record SysfsPaths(
		long DiscoveredTickMs,
		byte[][][] CpuTempGroups,
		byte[][][] GpuTempGroups,
		byte[][] CpuPowerFiles,
		byte[][] AmdEnergyInputFiles,
		(byte[] EnergyPath, byte[]? MaxRangePath)[] RaplPackages,
		DrmCardPaths[] DrmCards);

	private static (ulong Idle, ulong Total) _previous;
	private static (long Ticks, double Microjoules) _energy;
	private static readonly Lock NetGate = new();
	private static (long Ticks, ulong Rx, ulong Tx) _prevNet;
	private static readonly Lock SysfsGate = new();
	private static SysfsPaths? _sysfs;
	private static (long Ticks, double Factor) _lastGpuPowerFactor;

	private static byte[] NullTerminatedUtf8(string path)
	{
		int count = Encoding.UTF8.GetByteCount(path);
		byte[] bytes = new byte[count + 1];
		Encoding.UTF8.GetBytes(path, bytes);
		return bytes;
	}

	private static bool TryReadOnce(ReadOnlySpan<byte> nullTerminatedPath, byte[] buffer, out int bytesRead)
	{
		bytesRead = 0;
		if (!OperatingSystem.IsLinux()) return false;
		int fd = NativeOpen(ref MemoryMarshal.GetReference(nullTerminatedPath), OpenReadOnlyFlags);
		if (fd < 0) return false;
		try
		{
			nint n = NativeRead(fd, ref buffer[0], (nuint)buffer.Length);
			if (n <= 0) return false;
			bytesRead = (int)n;
			return true;
		}
		finally
		{
			NativeClose(fd);
		}
	}

	private static SysfsPaths GetSysfs()
	{
		long now = Environment.TickCount64;
		SysfsPaths? current = _sysfs;
		if (current is not null && now - current.DiscoveredTickMs < SysfsCacheTtlMs)
			return current;

		lock (SysfsGate)
		{
			current = _sysfs;
			if (current is not null && now - current.DiscoveredTickMs < SysfsCacheTtlMs)
				return current;

			current = DiscoverSysfs(now);
			_sysfs = current;
			return current;
		}
	}

	private static SysfsPaths DiscoverSysfs(long now)
	{
		var cpuTemps = new List<byte[][]>();
		var gpuTemps = new List<byte[][]>();
		var cpuPowers = new List<byte[]>();
		var amdEnergy = new List<byte[]>();
		var rapl = new List<(byte[] EnergyPath, byte[]? MaxRangePath)>();
		var drmCards = new List<DrmCardPaths>();

		if (OperatingSystem.IsLinux())
		{
			try
			{
				if (Directory.Exists("/sys/class/hwmon"))
				{
					foreach (string directory in Directory.EnumerateDirectories("/sys/class/hwmon"))
					{
						string namePath = Path.Combine(directory, "name");
						if (!File.Exists(namePath)) continue;
						string driver;
						try { driver = File.ReadAllText(namePath).Trim(); }
						catch (IOException) { continue; }

						if (CpuHwmon.Contains(driver))
						{
							byte[][] files = [.. Directory.EnumerateFiles(directory, "temp*_input").Select(NullTerminatedUtf8)];
							if (files.Length > 0) cpuTemps.Add(files);
							string pInput = Path.Combine(directory, "power1_input");
							string pAvg = Path.Combine(directory, "power1_average");
							if (File.Exists(pInput)) cpuPowers.Add(NullTerminatedUtf8(pInput));
							else if (File.Exists(pAvg)) cpuPowers.Add(NullTerminatedUtf8(pAvg));
						}

						if (GpuHwmon.Contains(driver))
						{
							byte[][] files = [.. Directory.EnumerateFiles(directory, "temp*_input").Select(NullTerminatedUtf8)];
							if (files.Length > 0) gpuTemps.Add(files);
						}

						if (driver == "amd_energy")
						{
							foreach (string file in Directory.EnumerateFiles(directory, "energy*_label"))
							{
								try
								{
									if (!File.ReadAllText(file).Trim().StartsWith("Esocket", StringComparison.Ordinal)) continue;
									string input = file.Replace("_label", "_input", StringComparison.Ordinal);
									if (File.Exists(input)) amdEnergy.Add(NullTerminatedUtf8(input));
								}
								catch (IOException) { }
							}
						}
					}
				}
			}
			catch (Exception) { }

			try
			{
				if (Directory.Exists("/sys/class/powercap"))
				{
					foreach (string zone in Directory.EnumerateDirectories("/sys/class/powercap", "intel-rapl:?"))
					{
						string name = Path.Combine(zone, "name");
						if (!File.Exists(name)) continue;
						try
						{
							if (!File.ReadAllText(name).Trim().StartsWith("package", StringComparison.Ordinal)) continue;
						}
						catch (IOException) { continue; }

						string energy = Path.Combine(zone, "energy_uj");
						if (!File.Exists(energy)) continue;
						string maxRange = Path.Combine(zone, "max_energy_range_uj");
						rapl.Add((NullTerminatedUtf8(energy), File.Exists(maxRange) ? NullTerminatedUtf8(maxRange) : null));
					}
				}
			}
			catch (Exception) { }

			try
			{
				if (Directory.Exists("/sys/class/drm"))
				{
					foreach (string card in Directory.EnumerateDirectories("/sys/class/drm", "card?"))
					{
						string device = Path.Combine(card, "device");
						string busyPath = Path.Combine(device, "gpu_busy_percent");
						string vramTotal = Path.Combine(device, "mem_info_vram_total");
						string vramUsed = Path.Combine(device, "mem_info_vram_used");

						byte[]? powerAvg = null;
						byte[]? powerCap = null;
						string hwmon = Path.Combine(device, "hwmon");
						if (Directory.Exists(hwmon))
						{
							string sensors = Directory.EnumerateDirectories(hwmon, "hwmon*").FirstOrDefault() ?? "";
							if (sensors.Length > 0)
							{
								string avg = Path.Combine(sensors, "power1_average");
								string cap = Path.Combine(sensors, "power1_cap");
								if (File.Exists(avg)) powerAvg = NullTerminatedUtf8(avg);
								if (File.Exists(cap)) powerCap = NullTerminatedUtf8(cap);
							}
						}

						bool hasBusy = File.Exists(busyPath);
						bool hasVram = File.Exists(vramTotal);
						if (hasBusy || hasVram || powerAvg is not null)
						{
							drmCards.Add(new DrmCardPaths(
								hasBusy ? NullTerminatedUtf8(busyPath) : null,
								hasVram ? NullTerminatedUtf8(vramTotal) : null,
								hasVram && File.Exists(vramUsed) ? NullTerminatedUtf8(vramUsed) : null,
								powerAvg,
								powerCap));
						}
					}
				}
			}
			catch (Exception) { }
		}

		return new SysfsPaths(
			now,
			[.. cpuTemps],
			[.. gpuTemps],
			[.. cpuPowers],
			[.. amdEnergy],
			[.. rapl],
			[.. drmCards]);
	}

	public static (double UsedGb, double TotalGb)? Vram()
	{
		if (!OperatingSystem.IsLinux()) return null;

		try
		{
			byte[] buffer = Scratch;
			double usedBytes = 0;
			double totalBytes = 0;

			foreach (DrmCardPaths card in GetSysfs().DrmCards)
			{
				if (card.VramTotalPath is null) continue;
				if (ReadNumber(card.VramTotalPath, buffer) is not { } total || total <= 0) continue;
				double used = card.VramUsedPath is not null ? ReadNumber(card.VramUsedPath, buffer) ?? 0 : 0;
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
			byte[] buffer = Scratch;
			if (!TryReadOnce("/proc/net/dev\0"u8, buffer, out int bytesRead)) return null;

			ulong rx = 0;
			ulong tx = 0;
			ReadOnlySpan<byte> remaining = buffer.AsSpan(0, bytesRead);
			int lineNo = 0;
			while (!remaining.IsEmpty)
			{
				int nl = remaining.IndexOf((byte)'\n');
				ReadOnlySpan<byte> line = nl >= 0 ? remaining[..nl] : remaining;
				remaining = nl >= 0 ? remaining[(nl + 1)..] : ReadOnlySpan<byte>.Empty;
				if (lineNo++ < 2) continue;

				int colon = line.IndexOf((byte)':');
				if (colon <= 0) continue;
				ReadOnlySpan<byte> iface = TrimAscii(line[..colon]);
				if (iface.SequenceEqual("lo"u8)
					|| iface.StartsWith("docker"u8)
					|| iface.StartsWith("veth"u8)
					|| iface.StartsWith("br-"u8))
					continue;

				ReadOnlySpan<byte> cursor = line[(colon + 1)..];
				for (int col = 0; col <= 8; col++)
				{
					if (!TryNextToken(ref cursor, out ReadOnlySpan<byte> tok)) break;
					if (col == 0 && Utf8Parser.TryParse(tok, out ulong r, out _)) rx += r;
					else if (col == 8 && Utf8Parser.TryParse(tok, out ulong t, out _)) tx += t;
				}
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

	public static MachineSample Collect() => Collect(includeDisks: true);

	public static MachineSample Collect(bool includeDisks)
	{
		byte[] buffer = Scratch;
		SysfsPaths sysfs = GetSysfs();
		(double used, double total) memory = Memory(buffer);
		(double used, double total) disk = Disk();
		(double gpuBusy, double gpuWatts) = ReadGpuBusyAndWatts(sysfs, buffer);

		return new MachineSample(
			Environment.MachineName,
			CachedOsName,
			CpuLoad(buffer),
			Temperature(sysfs.CpuTempGroups, buffer),
			memory.used,
			memory.total,
			gpuBusy,
			Temperature(sysfs.GpuTempGroups, buffer),
			disk.used,
			disk.total,
			Uptime(buffer),
			gpuWatts,
			CpuWatts(sysfs, buffer),
			includeDisks ? Disks() : null);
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

	private static string ReadOperatingSystemName()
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

	private static double CpuLoad(byte[] buffer)
	{
		try
		{
			if (!TryReadOnce("/proc/stat\0"u8, buffer, out int bytesRead)) return 0;
			ReadOnlySpan<byte> data = buffer.AsSpan(0, bytesRead);
			int nl = data.IndexOf((byte)'\n');
			ReadOnlySpan<byte> cursor = nl >= 0 ? data[..nl] : data;
			if (!TryNextToken(ref cursor, out _)) return 0; // skip "cpu"

			ulong total = 0;
			ulong idle = 0;
			int idx = 0;
			while (TryNextToken(ref cursor, out ReadOnlySpan<byte> tok))
			{
				idx++;
				if (!Utf8Parser.TryParse(tok, out ulong value, out _)) continue;
				total += value;
				if (idx is 4 or 5) idle += value;
			}
			if (idx < 4) return 0;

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

	private static (double Used, double Total) Memory(byte[] buffer)
	{
		try
		{
			if (!TryReadOnce("/proc/meminfo\0"u8, buffer, out int bytesRead)) return (0, 0);

			double total = 0;
			double available = 0;
			bool hasTotal = false;
			bool hasAvailable = false;

			ReadOnlySpan<byte> remaining = buffer.AsSpan(0, bytesRead);
			while (!remaining.IsEmpty)
			{
				int nl = remaining.IndexOf((byte)'\n');
				ReadOnlySpan<byte> line = nl >= 0 ? remaining[..nl] : remaining;
				remaining = nl >= 0 ? remaining[(nl + 1)..] : ReadOnlySpan<byte>.Empty;

				if (!hasTotal && line.StartsWith("MemTotal:"u8))
				{
					total = ParseMeminfoGb(line[9..]);
					hasTotal = true;
				}
				else if (!hasAvailable && line.StartsWith("MemAvailable:"u8))
				{
					available = ParseMeminfoGb(line[13..]);
					hasAvailable = true;
				}

				if (hasTotal && hasAvailable) break;
			}

			return (Math.Max(0, total - available), total);
		}
		catch (Exception)
		{
			return (0, 0);
		}
	}

	private static double ParseMeminfoGb(ReadOnlySpan<byte> value)
	{
		ReadOnlySpan<byte> trimmed = TrimAscii(value);
		return Utf8Parser.TryParse(trimmed, out double kilobytes, out _)
			? kilobytes / 1024 / 1024
			: 0;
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

	[GeneratedRegex(@"\\(?:x([0-9a-fA-F]{2})|([0-7]{3}))")]
	private static partial Regex EscapePattern();

	/// Mount tables write a space as \040, udev writes it as \x20
	private static string Unescape(string value) =>
		value.IndexOf('\\') < 0
			? value
			: EscapePattern().Replace(value, match => match.Groups[1].Success
				? ((char)Convert.ToInt32(match.Groups[1].Value, 16)).ToString()
				: ((char)Convert.ToInt32(match.Groups[2].Value, 8)).ToString());

	private static long Uptime(byte[] buffer)
	{
		try
		{
			if (TryReadOnce("/proc/uptime\0"u8, buffer, out int bytesRead)
				&& Utf8Parser.TryParse(buffer.AsSpan(0, bytesRead), out double seconds, out _))
				return (long)seconds;
		}
		catch (Exception) { }
		return 0;
	}

	private static double Temperature(byte[][][] groups, byte[] buffer)
	{
		foreach (byte[][] files in groups)
		{
			double reading = HighestTemperature(files, buffer);
			if (reading > 0) return reading;
		}
		return 0;
	}

	private static double HighestTemperature(byte[][] tempFiles, byte[] buffer)
	{
		double highest = 0;

		foreach (byte[] file in tempFiles)
		{
			if (ReadNumber(file, buffer) is { } milli)
				highest = Math.Max(highest, milli / 1000);
		}

		return highest;
	}

	/// Package power. Sensors that report watts directly are used as is; energy counters (RAPL on Intel
	/// and AMD, amd_energy) are differenced between samples. RAPL's energy_uj is root-only on recent
	/// kernels, so without access (or a driver) this reads 0 and the sensor stays quiet
	private static double CpuWatts(SysfsPaths sysfs, byte[] buffer)
	{
		try
		{
			foreach (byte[] file in sysfs.CpuPowerFiles)
				if (ReadNumber(file, buffer) is { } microwatts and > 0)
					return Math.Round(microwatts / 1_000_000, 1);

			if (CpuEnergy(sysfs, buffer) is not { } energy) return 0;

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

	private static (double Microjoules, double Range)? CpuEnergy(SysfsPaths sysfs, byte[] buffer)
	{
		double total = 0;
		double range = 0;
		var found = false;

		foreach (byte[] file in sysfs.AmdEnergyInputFiles)
		{
			if (ReadNumber(file, buffer) is not { } value) continue;
			total += value;
			found = true;
		}

		if (found) return (total, range);

		foreach ((byte[] energyPath, byte[]? maxRangePath) in sysfs.RaplPackages)
		{
			if (ReadNumber(energyPath, buffer) is not { } energy) continue;
			total += energy;
			if (maxRangePath is not null) range += ReadNumber(maxRangePath, buffer) ?? 0;
			found = true;
		}

		return found ? (total, range) : null;
	}

	/// Effective load power ratio (drawn / cap, clamped 0..1) matching nvtop #422 so GPU sensor and per-process GPU% agree
	public static double GpuPowerFactor()
	{
		if (!OperatingSystem.IsLinux()) return 1.0;

		long now = Environment.TickCount64;
		var cached = _lastGpuPowerFactor;
		if (cached.Ticks > 0 && now - cached.Ticks < 500)
			return cached.Factor;

		try
		{
			byte[] buffer = Scratch;
			foreach (DrmCardPaths card in GetSysfs().DrmCards)
			{
				if (card.PowerAveragePath is not null &&
					card.PowerCapPath is not null &&
					ReadNumber(card.PowerAveragePath, buffer) is { } drawn &&
					ReadNumber(card.PowerCapPath, buffer) is { } budget &&
					budget > 0)
				{
					double factor = Math.Clamp(drawn / budget, 0, 1);
					_lastGpuPowerFactor = (now, factor);
					return factor;
				}
			}
		}
		catch (Exception) { }

		return 1.0;
	}

	private static (double Busy, double Watts) ReadGpuBusyAndWatts(SysfsPaths sysfs, byte[] buffer)
	{
		double sum = 0;
		var count = 0;
		double? firstWatts = null;
		double? firstFactor = null;

		try
		{
			foreach (DrmCardPaths card in sysfs.DrmCards)
			{
				double? drawn = card.PowerAveragePath is not null ? ReadNumber(card.PowerAveragePath, buffer) : null;
				if (firstWatts is null && drawn is { } microwatts)
					firstWatts = Math.Round(microwatts / 1_000_000, 1);

				double? factor = null;
				if (drawn is { } d && card.PowerCapPath is not null && ReadNumber(card.PowerCapPath, buffer) is { } budget && budget > 0)
				{
					factor = Math.Clamp(d / budget, 0, 1);
					firstFactor ??= factor;
				}

				if (card.GpuBusyPath is null || ReadNumber(card.GpuBusyPath, buffer) is not { } busy) continue;

				double effective = factor is { } f ? Math.Min(busy * f, 100) : busy;
				sum += effective;
				count++;
			}
		}
		catch (Exception) { }

		if (firstFactor is { } pf)
			_lastGpuPowerFactor = (Environment.TickCount64, pf);

		return (count > 0 ? sum / count : 0, firstWatts ?? 0);
	}

	private static double? ReadNumber(byte[] nullTerminatedPath, byte[] buffer)
	{
		if (!TryReadOnce(nullTerminatedPath, buffer, out int bytesRead)) return null;
		ReadOnlySpan<byte> trimmed = TrimAscii(buffer.AsSpan(0, bytesRead));
		return Utf8Parser.TryParse(trimmed, out double value, out _) ? value : null;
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
}
