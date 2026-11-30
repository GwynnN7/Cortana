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

	private readonly SemaphoreSlim _ipGate = new(1, 1);
	private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };

	private string? _publicIp;
	private DateTime _publicIpAt = DateTime.MinValue;

	public RaspberryHost()
	{
		Gateway = ResolveGateway();
		Profile = NetworkProfile.Select(Gateway);
	}

	public NetworkProfile Profile { get; }

	public Location Location => Profile.Location;

	public string Gateway { get; }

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

	public async Task<string> PublicIpAddress(CancellationToken token = default)
	{
		if (_publicIp != null && DateTime.UtcNow - _publicIpAt < PublicIpCache) return _publicIp;

		await _ipGate.WaitAsync(token);
		try
		{
			if (_publicIp != null && DateTime.UtcNow - _publicIpAt < PublicIpCache) return _publicIp;

			_publicIp = (await _http.GetStringAsync("https://api.ipify.org", token)).Trim();
			_publicIpAt = DateTime.UtcNow;
			return _publicIp;
		}
		catch (Exception ex)
		{
			Log.Write("Raspberry", $"Could not resolve the public IP: {ex.Message}");
			return _publicIp ?? "Unavailable";
		}
		finally
		{
			_ipGate.Release();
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

	public Result<string> WakeComputer(string macAddress)
	{
		if (string.IsNullOrWhiteSpace(macAddress)) return Result.Fail<string>("No desktop MAC address is configured");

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
		string iface = ResolveEthernetInterface();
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

		return chosen?.Name ?? "eth0";
	}

	public static bool Ping(string address)
	{
		if (string.IsNullOrWhiteSpace(address)) return false;

		try
		{
			using var ping = new Ping();
			return ping.Send(address, 2000).Status == IPStatus.Success;
		}
		catch (Exception)
		{
			return false;
		}
	}

	private static string ResolveGateway()
	{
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
