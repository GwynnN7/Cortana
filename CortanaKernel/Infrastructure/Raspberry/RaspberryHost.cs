using System.Net.NetworkInformation;
using System.Net.Sockets;
using CortanaKernel.Domain.Services;
using CortanaLib.Primitives;
using CortanaLib.Runtime;
using Iot.Device.CpuTemperature;

namespace CortanaKernel.Infrastructure.Raspberry;

/// The Raspberry Pi itself
public sealed class RaspberryHost : IHostMachine
{
	private static readonly TimeSpan PublicIpCache = TimeSpan.FromMinutes(10);
	private static readonly TimeSpan PublicIpRetry = TimeSpan.FromSeconds(30);

	private readonly Lock _ipGate = new();
	private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };

	private string? _publicIp;
	private DateTimeOffset _nextPublicIpRefresh;
	private Task<string>? _publicIpRefresh;

	private readonly Lock _networkGate = new();
	private string? _profileGateway;
	private NetworkProfile? _profile;

	public Location Location
	{
		get
		{
			string gateway = Gateway;
			lock (_networkGate)
			{
				if (_profile is null || _profileGateway != gateway)
				{
					_profile = NetworkProfile.Select(gateway);
					_profileGateway = gateway;
				}
				return _profile.Location;
			}
		}
	}

	public string Gateway => ResolveGateway();

	public double CpuTemperature
	{
		get
		{
			try
			{
				using var reader = new CpuTemperature();
				return reader.IsAvailable ? reader.Temperature.DegreesCelsius : 0;
			}
			catch (Exception)
			{
				return 0;
			}
		}
	}

	public int? DisplayBrightness => ReadBacklight() is { } backlight
		? Math.Clamp((int)Math.Round(backlight.Current * 100.0 / backlight.Max), 0, 100)
		: null;

	public string CachedPublicIpAddress
	{
		get
		{
			lock (_ipGate)
			{
				_ = RefreshPublicIpIfDue();
				return _publicIp ?? "Unavailable";
			}
		}
	}

	public Task<string> PublicIpAddress(CancellationToken token = default)
	{
		lock (_ipGate) return RefreshPublicIpIfDue().WaitAsync(token);
	}

	private Task<string> RefreshPublicIpIfDue()
	{
		if (_publicIpRefresh is { IsCompleted: false }) return _publicIpRefresh;
		if (DateTimeOffset.UtcNow < _nextPublicIpRefresh) return Task.FromResult(_publicIp ?? "Unavailable");
		return _publicIpRefresh = FetchPublicIp();
	}

	private async Task<string> FetchPublicIp()
	{
		try
		{
			string ip = (await _http.GetStringAsync("https://api.ipify.org")).Trim();
			lock (_ipGate)
			{
				_publicIp = ip;
				_nextPublicIpRefresh = DateTimeOffset.UtcNow + PublicIpCache;
				return ip;
			}
		}
		catch (Exception ex)
		{
			Log.Write("Raspberry", $"Could not resolve the public IP: {ex.Message}");
			lock (_ipGate)
			{
				_nextPublicIpRefresh = DateTimeOffset.UtcNow + PublicIpRetry;
				return _publicIp ?? "Unavailable";
			}
		}
	}

	public Result<string> PowerOff()
	{
		Shell.StartDetached($"{Sudo()} shutdown now", TimeSpan.FromSeconds(1));
		return Result.Ok("Shutting down");
	}

	public Result<string> Reboot()
	{
		Shell.StartDetached($"{Sudo()} reboot", TimeSpan.FromSeconds(1));
		return Result.Ok("Rebooting");
	}

	public Result<string> SetDisplayBrightness(string level)
	{
		if (ReadBacklight() is not { } backlight) return Result.Fail<string>("No display backlight available");

		string input = level.Trim().TrimEnd('%');
		if (input.Length == 0) return Result.Fail<string>("Specify a brightness percentage (0-100) or delta (+15 / -15)");

		bool relative = input[0] is '+' or '-';
		if (!int.TryParse(input, System.Globalization.CultureInfo.InvariantCulture, out int parsed))
			return Result.Fail<string>($"Invalid brightness '{level}'");

		int currentPercent = Math.Clamp((int)Math.Round(backlight.Current * 100.0 / backlight.Max), 0, 100);
		int targetPercent = Math.Clamp(relative ? currentPercent + parsed : parsed, 0, 100);
		int raw = targetPercent == 0 ? 0 : Math.Clamp((int)Math.Round(targetPercent / 100.0 * backlight.Max), 1, backlight.Max);

		try
		{
			File.WriteAllText(backlight.BrightnessPath, raw.ToString(System.Globalization.CultureInfo.InvariantCulture));
			return Result.Ok($"Brightness {targetPercent}%");
		}
		catch (Exception ex)
		{
			return Result.Fail<string>($"Could not set brightness: {ex.Message}");
		}
	}

	private static (string BrightnessPath, int Current, int Max)? ReadBacklight()
	{
		if (!OperatingSystem.IsLinux()) return null;
		const string root = "/sys/class/backlight";
		if (!Directory.Exists(root)) return null;

		foreach (string device in Directory.EnumerateDirectories(root))
		{
			string brightnessPath = Path.Combine(device, "brightness");
			string maxPath = Path.Combine(device, "max_brightness");
			if (!File.Exists(brightnessPath) || !File.Exists(maxPath)) continue;

			try
			{
				if (int.TryParse(File.ReadAllText(brightnessPath).Trim(), System.Globalization.CultureInfo.InvariantCulture, out int current)
					&& int.TryParse(File.ReadAllText(maxPath).Trim(), System.Globalization.CultureInfo.InvariantCulture, out int max)
					&& max > 0)
				{
					return (brightnessPath, current, max);
				}
			}
			catch (IOException)
			{
			}
			catch (UnauthorizedAccessException)
			{
			}
		}

		return null;
	}

	public async Task<Result<string>> RunShellCommand(string command, CancellationToken token = default)
	{
		if (string.IsNullOrWhiteSpace(command)) return Result.Fail<string>("Empty command");

		try
		{
			return Result.Ok(await Shell.Run(command, TimeSpan.FromSeconds(20)));
		}
		catch (Exception ex)
		{
			return Result.Fail<string>($"The command failed: {ex.Message}");
		}
	}

	public Result<string> WakeComputer(string macAddress, string? networkInterface = null)
	{
		if (string.IsNullOrWhiteSpace(macAddress)) return Result.Fail<string>("Enter a MAC address");

		string normalizedMac;
		try
		{
			byte[] mac = [.. macAddress.Trim().Split(':', '-').Select(part => Convert.ToByte(part, 16))];
			if (mac.Length != 6) return Result.Fail<string>($"'{macAddress}' is not a MAC address");
			normalizedMac = string.Join(':', mac.Select(b => $"{b:X2}"));
		}
		catch (Exception)
		{
			return Result.Fail<string>($"'{macAddress}' is not a MAC address");
		}

		// Use Layer 2 etherwake on the direct Ethernet interface (UDP broadcast routes out Wi-Fi)
		string iface = string.IsNullOrWhiteSpace(networkInterface) ? ResolveEthernetInterface() : networkInterface.Trim();
		if (iface.Length == 0 || !char.IsAsciiLetterOrDigit(iface[0])
			|| iface.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-' or '_'))
			|| !NetworkInterface.GetAllNetworkInterfaces().Any(adapter => adapter.Name == iface && adapter.OperationalStatus == OperationalStatus.Up))
			return Result.Fail<string>("Choose an active network interface on the Pi");
		try
		{
			using var process = new System.Diagnostics.Process
			{
				StartInfo = Shell.StartInfo($"{Sudo()} etherwake -b -i {iface} {normalizedMac}", redirectStdout: true)
			};
			process.Start();
			process.StandardInput.Close();

			Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
			Task<string> stderrTask = process.StandardError.ReadToEndAsync();

			if (!process.WaitForExit(5000))
			{
				try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
				return Result.Fail<string>($"etherwake timed out on {iface}");
			}

			string error = stderrTask.GetAwaiter().GetResult().Trim();
			string output = stdoutTask.GetAwaiter().GetResult().Trim();
			if (process.ExitCode != 0)
			{
				string details = string.IsNullOrEmpty(error) ? output : error;
				Log.Write("Raspberry", $"etherwake failed on {iface} (exit {process.ExitCode}): {details}");
				return Result.Fail<string>(string.IsNullOrEmpty(details)
					? $"etherwake failed on {iface} (exit {process.ExitCode})"
					: $"etherwake failed on {iface}: {details}");
			}

			return Result.Ok($"Wake packet sent via {iface}");
		}
		catch (Exception ex)
		{
			Log.Write("Raspberry", $"etherwake failed on {iface}: {ex.Message}");
			return Result.Fail<string>($"etherwake failed: {ex.Message}");
		}
	}

	private static string ResolveEthernetInterface()
	{
		NetworkInterface[] ethernet =
		[
			.. NetworkInterface.GetAllNetworkInterfaces()
				.Where(adapter =>
					adapter.NetworkInterfaceType == NetworkInterfaceType.Ethernet &&
					!adapter.Name.StartsWith("docker", StringComparison.OrdinalIgnoreCase) &&
					!adapter.Name.StartsWith("veth", StringComparison.OrdinalIgnoreCase) &&
					!adapter.Name.StartsWith("br-", StringComparison.OrdinalIgnoreCase))
		];

		NetworkInterface? chosen = ethernet.FirstOrDefault(adapter => adapter.OperationalStatus == OperationalStatus.Up)
			?? ethernet.FirstOrDefault();

		return chosen?.Name ?? "";
	}


	private static string ResolveGateway()
	{
		if (OperatingSystem.IsLinux())
		{
			try { return LinuxDefaultGateway.Read()?.ToString() ?? "0.0.0.0"; }
			catch (IOException ex)
			{
				Log.Write("Network", $"Could not read the default route: {ex.Message}");
				return "0.0.0.0";
			}
		}

		IEnumerable<string> gateways =
			from adapter in NetworkInterface.GetAllNetworkInterfaces()
			where adapter.OperationalStatus == OperationalStatus.Up
			from gateway in adapter.GetIPProperties().GatewayAddresses
			where gateway.Address.AddressFamily == AddressFamily.InterNetwork
			select gateway.Address.ToString();

		return gateways.FirstOrDefault() ?? "0.0.0.0";
	}

	/// Prefer a passwordless sudoers rule, with the password variable as a fallback
	private static string Sudo()
	{
		string? password = CortanaEnvironment.Read("CORTANA_PASSWORD");
		return string.IsNullOrEmpty(password) ? "sudo -n" : $"echo {password} | sudo -S";
	}
}
