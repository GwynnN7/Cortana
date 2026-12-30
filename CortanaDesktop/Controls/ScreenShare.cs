using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CortanaLib.Runtime;

namespace CortanaDesktop;

/// Shares a virtual Wayland output to the Raspberry Pi display via wayvnc and systemd services.
internal static class ScreenShare
{
	private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);
	private static readonly SemaphoreSlim Gate = new(1, 1);

	private static Process? _wayvnc;
	private static bool _createdHyprlandOutput;
	private static string? _activeOutput;

	public static async Task<DesktopIpcResponse> Execute(string argument)
	{
		if (!OperatingSystem.IsLinux())
			return new DesktopIpcResponse(false, "Screen sharing requires Linux");

		string action = string.IsNullOrWhiteSpace(argument) ? "toggle" : argument.Trim().ToLowerInvariant();
		bool json = action is "status --json" or "--json";
		if (json) action = "status";
		if (action is not ("on" or "off" or "toggle" or "status"))
			return new DesktopIpcResponse(false, "Usage: cortana screen [on|off|toggle|status] [--json]");

		if (!await Gate.WaitAsync(TimeSpan.FromSeconds(2)))
			return new DesktopIpcResponse(false, "Another screen sharing command is already running");

		try
		{
			ScreenConfig config = ScreenConfig.Read();
			if (config.Error is not null)
				return new DesktopIpcResponse(false, config.Error);

			if (action == "status")
				return await Status(config, json);

			bool active = await IsActive(config.Output);
			if (action == "toggle") action = active ? "off" : "on";

			return action == "on" ? await Enable(config) : await Disable(config);
		}
		finally
		{
			Gate.Release();
		}
	}

	/// Best-effort local cleanup when the resident agent shuts down.
	public static void CleanupLocal()
	{
		StopWayvnc();
		if (_createdHyprlandOutput && _activeOutput is { Length: > 0 } output)
		{
			_createdHyprlandOutput = false;
			_activeOutput = null;
			try { RunHyprctl(["output", "remove", output], TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(); }
			catch { }
		}
	}

	public static string OfflineStatusJson()
	{
		ScreenConfig config = ScreenConfig.Read();
		string host = ResolvePiHost() ?? "unresolved";
		return JsonSerializer.Serialize(new
		{
			active = false,
			agentRunning = false,
			output = config.Output,
			bind = config.Bind,
			port = config.Port,
			host
		}, CortanaEnvironment.WireJson);
	}

	private static async Task<DesktopIpcResponse> Status(ScreenConfig config, bool json)
	{
		string host = ResolvePiHost() ?? "unresolved";
		bool active = await IsActive(config.Output);
		if (json)
		{
			string payload = JsonSerializer.Serialize(new
			{
				active,
				agentRunning = true,
				output = config.Output,
				bind = config.Bind,
				port = config.Port,
				host
			}, CortanaEnvironment.WireJson);
			return new DesktopIpcResponse(true, payload);
		}
		return active
			? new DesktopIpcResponse(true, $"Screen sharing is on ({config.Output} on {config.Bind}:{config.Port} -> {host})")
			: new DesktopIpcResponse(true, $"Screen sharing is off ({config.Output} -> {host})");
	}

	private static async Task<DesktopIpcResponse> Enable(ScreenConfig config)
	{
		string? piHost = ResolvePiHost();
		if (piHost is null)
			return new DesktopIpcResponse(false, "Could not resolve Pi host. Set CORTANA_PI_HOST or CORTANA_KERNEL_OCTET.");

		if (WayvncAlive() && (FindHyprlandInstance() is null || await HasHyprlandOutput(config.Output)))
			return new DesktopIpcResponse(true, $"Screen sharing is already enabled ({config.Output} -> {piHost}:{config.Port})");

		StopWayvnc();

		bool createdOutput = false;
		if (FindHyprlandInstance() is not null && !await HasHyprlandOutput(config.Output))
		{
			CommandResult create = await RunHyprctl(["output", "create", "headless", config.Output], CommandTimeout);
			if (create.ExitCode != 0)
				return new DesktopIpcResponse(false, FormatFailure($"Failed to create headless output '{config.Output}'", create));

			createdOutput = true;
			bool appeared = false;
			for (int i = 0; i < 20; i++)
			{
				if (await HasHyprlandOutput(config.Output))
				{
					appeared = true;
					break;
				}
				await Task.Delay(100);
			}

			if (!appeared)
				return new DesktopIpcResponse(false, $"Timed out waiting for headless output '{config.Output}'");

			// Let Hyprland apply the monitor rule from the user's config before wayvnc binds to it.
			await Task.Delay(300);
		}

		(Process? process, StringBuilder log, string? startError) = StartWayvnc(config);
		if (process is null)
		{
			if (createdOutput) await RemoveHyprlandOutput(config.Output);
			return new DesktopIpcResponse(false, startError ?? "Failed to start wayvnc");
		}

		_wayvnc = process;
		_createdHyprlandOutput |= createdOutput;
		_activeOutput = config.Output;

		bool listening = await WaitForPort(config.Bind, config.Port, process, TimeSpan.FromSeconds(3));
		if (!listening)
		{
			string details;
			lock (log) details = log.ToString().Trim();
			StopWayvnc();
			if (createdOutput)
			{
				await RemoveHyprlandOutput(config.Output);
				_createdHyprlandOutput = false;
			}
			_activeOutput = null;
			return new DesktopIpcResponse(false, details.Length > 0
				? $"wayvnc failed to listen on port {config.Port}:\n{details}"
				: $"wayvnc failed to listen on port {config.Port}");
		}

		string remote = $"sudo systemctl stop {config.KioskService} && sudo systemctl stop {config.VncService} && sleep 0.5 && sudo systemctl start {config.VncService}";
		CommandResult ssh = await RunSsh(piHost, remote);
		if (ssh.ExitCode != 0)
		{
			StopWayvnc();
			if (createdOutput)
			{
				await RemoveHyprlandOutput(config.Output);
				_createdHyprlandOutput = false;
			}
			_activeOutput = null;
			return new DesktopIpcResponse(false, FormatFailure($"Failed to start {config.VncService} on {piHost}", ssh));
		}

		return new DesktopIpcResponse(true, $"Screen sharing enabled ({config.Output} -> {piHost}:{config.Port})");
	}

	private static async Task<DesktopIpcResponse> Disable(ScreenConfig config)
	{
		string? piHost = ResolvePiHost();
		CommandResult? ssh = null;
		if (piHost is not null)
		{
			string remote = $"sudo systemctl stop {config.VncService} && sleep 0.5 && sudo systemctl start {config.KioskService}";
			ssh = await RunSsh(piHost, remote);
		}

		StopWayvnc();

		if (await HasHyprlandOutput(config.Output))
			await RemoveHyprlandOutput(config.Output);

		_createdHyprlandOutput = false;
		_activeOutput = null;

		if (piHost is null)
			return new DesktopIpcResponse(false, "Stopped local VNC, but could not resolve Pi host to restore kiosk");

		if (ssh is { ExitCode: not 0 })
			return new DesktopIpcResponse(false, FormatFailure($"Stopped local VNC, but failed to restore {config.KioskService} on {piHost}", ssh.Value));

		return new DesktopIpcResponse(true, "Screen sharing disabled");
	}

	private static async Task<bool> IsActive(string output)
	{
		if (WayvncAlive()) return true;
		return await HasHyprlandOutput(output);
	}

	private static bool WayvncAlive()
	{
		if (_wayvnc is null) return false;
		try
		{
			if (!_wayvnc.HasExited) return true;
		}
		catch { }
		_wayvnc.Dispose();
		_wayvnc = null;
		return false;
	}

	private static (Process? Process, StringBuilder Log, string? Error) StartWayvnc(ScreenConfig config)
	{
		var log = new StringBuilder();
		var start = new ProcessStartInfo("wayvnc")
		{
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		};
		if (FindWaylandDisplay() is { Length: > 0 } waylandDisplay)
			start.Environment["WAYLAND_DISPLAY"] = waylandDisplay;
		start.ArgumentList.Add("-v");
		start.ArgumentList.Add("--render-cursor");
		start.ArgumentList.Add("-o");
		start.ArgumentList.Add(config.Output);
		start.ArgumentList.Add(config.Bind);
		start.ArgumentList.Add(config.Port.ToString(CultureInfo.InvariantCulture));

		try
		{
			Process? process = Process.Start(start);
			if (process is null) return (null, log, "Could not start wayvnc");

			process.OutputDataReceived += (_, e) => { if (e.Data is not null) AppendBounded(log, e.Data); };
			process.ErrorDataReceived += (_, e) => { if (e.Data is not null) AppendBounded(log, e.Data); };
			process.BeginOutputReadLine();
			process.BeginErrorReadLine();
			return (process, log, null);
		}
		catch (Win32Exception)
		{
			return (null, log, "wayvnc is not installed");
		}
		catch (Exception ex)
		{
			return (null, log, $"Could not start wayvnc: {ex.Message}");
		}
	}

	private static void StopWayvnc()
	{
		Process? process = _wayvnc;
		_wayvnc = null;
		if (process is null) return;

		try
		{
			if (!process.HasExited)
			{
				process.Kill(entireProcessTree: true);
				process.WaitForExit(2000);
			}
		}
		catch { }
		finally
		{
			process.Dispose();
		}
	}

	private static async Task<bool> WaitForPort(string bind, int port, Process process, TimeSpan timeout)
	{
		string probeHost = bind is "0.0.0.0" or "::" or "*" ? "127.0.0.1" : bind;
		DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;

		while (DateTimeOffset.UtcNow < deadline)
		{
			if (process.HasExited) return false;

			try
			{
				using var tcp = new TcpClient();
				using var attempt = new CancellationTokenSource(200);
				await tcp.ConnectAsync(probeHost, port, attempt.Token);
				await Task.Delay(50);
				return !process.HasExited;
			}
			catch { }

			await Task.Delay(100);
		}

		return false;
	}

	internal static string? ResolvePiHost()
	{
		string? explicitHost = CortanaEnvironment.Read("CORTANA_PI_HOST");
		if (!string.IsNullOrWhiteSpace(explicitHost))
			return explicitHost.Trim();

		string user = CortanaEnvironment.Read("CORTANA_PI_USER", "cortana").Trim();
		if (user.Length == 0) user = "cortana";

		if (byte.TryParse(CortanaEnvironment.Read("CORTANA_KERNEL_OCTET", "117"),
				NumberStyles.None, CultureInfo.InvariantCulture, out byte octet)
			&& octet is > 0 and < 255
			&& DesktopGateway.Find() is { } gateway)
		{
			byte[] bytes = gateway.GetAddressBytes();
			if (bytes.Length == 4)
			{
				bytes[3] = octet;
				return $"{user}@{new IPAddress(bytes)}";
			}
		}

		string? api = CortanaEnvironment.Read("CORTANA_API");
		if (Uri.TryCreate(api, UriKind.Absolute, out Uri? uri) && !string.IsNullOrWhiteSpace(uri.Host))
			return $"{user}@{uri.Host}";

		return null;
	}

	private static string? FindWaylandDisplay()
	{
		string? runtime = CortanaEnvironment.Read("XDG_RUNTIME_DIR");
		if (string.IsNullOrWhiteSpace(runtime) || !Directory.Exists(runtime)) return null;

		string? display = CortanaEnvironment.Read("WAYLAND_DISPLAY");
		if (!string.IsNullOrWhiteSpace(display) && File.Exists(Path.Combine(runtime, display)))
			return display;

		return Directory.EnumerateFiles(runtime, "wayland-*")
			.Where(path => !path.EndsWith(".lock", StringComparison.Ordinal))
			.OrderByDescending(File.GetLastWriteTimeUtc)
			.Select(Path.GetFileName)
			.FirstOrDefault();
	}

	private static string? FindHyprlandInstance()
	{
		string? runtime = CortanaEnvironment.Read("XDG_RUNTIME_DIR");
		if (string.IsNullOrWhiteSpace(runtime)) return null;

		string? signature = CortanaEnvironment.Read("HYPRLAND_INSTANCE_SIGNATURE");
		if (!string.IsNullOrWhiteSpace(signature))
		{
			string named = Path.Combine(runtime, "hypr", signature, ".socket.sock");
			if (File.Exists(named)) return signature;
		}

		string root = Path.Combine(runtime, "hypr");
		if (!Directory.Exists(root)) return null;

		string? socket = Directory.EnumerateDirectories(root)
			.Select(dir => Path.Combine(dir, ".socket.sock"))
			.Where(File.Exists)
			.OrderByDescending(File.GetLastWriteTimeUtc)
			.FirstOrDefault();

		return socket is null ? null : Path.GetFileName(Path.GetDirectoryName(socket));
	}

	private static async Task<bool> HasHyprlandOutput(string output)
	{
		if (FindHyprlandInstance() is null) return false;
		CommandResult result = await RunHyprctl(["-j", "monitors"], TimeSpan.FromSeconds(3));
		if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Output)) return false;

		try
		{
			using JsonDocument document = JsonDocument.Parse(result.Output);
			if (document.RootElement.ValueKind != JsonValueKind.Array) return false;
			foreach (JsonElement monitor in document.RootElement.EnumerateArray())
			{
				if (monitor.TryGetProperty("name", out JsonElement name)
					&& name.ValueKind == JsonValueKind.String
					&& string.Equals(name.GetString(), output, StringComparison.Ordinal))
					return true;
			}
		}
		catch (JsonException) { }

		return false;
	}

	private static Task<CommandResult> RemoveHyprlandOutput(string output) =>
		RunHyprctl(["output", "remove", output], CommandTimeout);

	private static Task<CommandResult> RunHyprctl(IReadOnlyList<string> args, TimeSpan timeout)
	{
		var all = new List<string>(args.Count + 2);
		if (FindHyprlandInstance() is { Length: > 0 } instance)
		{
			all.Add("-i");
			all.Add(instance);
		}
		all.AddRange(args);
		return RunProcess("hyprctl", all, timeout);
	}

	private static Task<CommandResult> RunSsh(string piHost, string remoteCommand) =>
		RunProcess("ssh", ["-o", "BatchMode=yes", "-o", "ConnectTimeout=5", piHost, remoteCommand], CommandTimeout);

	private static async Task<CommandResult> RunProcess(string file, IReadOnlyList<string> args, TimeSpan timeout)
	{
		var start = new ProcessStartInfo(file)
		{
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		};
		foreach (string arg in args) start.ArgumentList.Add(arg);

		try
		{
			using Process? process = Process.Start(start);
			if (process is null) return new CommandResult(-1, "", $"Could not start {file}");

			Task<string> stdout = process.StandardOutput.ReadToEndAsync();
			Task<string> stderr = process.StandardError.ReadToEndAsync();
			using var cts = new CancellationTokenSource(timeout);
			try
			{
				await process.WaitForExitAsync(cts.Token);
			}
			catch (OperationCanceledException)
			{
				try { process.Kill(entireProcessTree: true); } catch { }
				return new CommandResult(-1, "", $"{file} timed out");
			}

			return new CommandResult(process.ExitCode, (await stdout).Trim(), (await stderr).Trim());
		}
		catch (Win32Exception)
		{
			return new CommandResult(-1, "", $"{file} is not installed");
		}
		catch (Exception ex)
		{
			return new CommandResult(-1, "", ex.Message);
		}
	}

	private static void AppendBounded(StringBuilder builder, string line)
	{
		lock (builder)
		{
			if (builder.Length > 4096) return;
			if (builder.Length > 0) builder.AppendLine();
			builder.Append(line);
		}
	}

	private static string FormatFailure(string prefix, CommandResult result)
	{
		string detail = result.Error.Length > 0 ? result.Error : result.Output;
		return detail.Length > 0 ? $"{prefix}: {detail}" : prefix;
	}

	private readonly record struct CommandResult(int ExitCode, string Output, string Error);

	private sealed record ScreenConfig(
		string Output,
		string Bind,
		int Port,
		string KioskService,
		string VncService,
		string? Error = null)
	{
		public static ScreenConfig Read()
		{
			string output = CortanaEnvironment.Read("CORTANA_SCREEN_OUTPUT", "CORTANA").Trim();
			string bind = CortanaEnvironment.Read("CORTANA_SCREEN_BIND", "0.0.0.0").Trim();
			string portText = CortanaEnvironment.Read("CORTANA_SCREEN_PORT", "5900").Trim();
			string kiosk = CortanaEnvironment.Read("CORTANA_KIOSK_SERVICE", "cage@tty1.service").Trim();
			string vnc = CortanaEnvironment.Read("CORTANA_VNC_SERVICE", "vnc-monitor@tty1.service").Trim();

			if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
				return new ScreenConfig(output, bind, 5900, kiosk, vnc, "CORTANA_SCREEN_PORT must be between 1 and 65535");

			return new ScreenConfig(output, bind, port, kiosk, vnc);
		}
	}
}
