using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaDesktop;

/// Keeps one socket to the Kernel open, answers commands and pushes this machine's metrics
internal static class Agent
{
	private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(4);
	private static readonly TimeSpan Reconnect = TimeSpan.FromSeconds(2);
	private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan FactsInterval = TimeSpan.FromSeconds(30);
	private static readonly TimeSpan AudioFallbackPollInterval = TimeSpan.FromSeconds(15);
	private static readonly TimeSpan AudioSafetyRefreshInterval = TimeSpan.FromSeconds(60);

	private static readonly Lock Gate = new();
	private static volatile int _metricsIntervalMs = 5000;
	private static CancellationTokenSource _metricsWake = new();
	private static JsonSocket? _socket;
	private static bool _typedFacts;
	private static AudioSnapshot? _lastAudio;
	private static bool? _lastKeepAwake;

	public static async Task<int> Run()
	{
		int port = int.Parse(CortanaEnvironment.Require("CORTANA_TCP_PORT"));
		if (!byte.TryParse(CortanaEnvironment.Read("CORTANA_KERNEL_OCTET", "117"),
			NumberStyles.None, CultureInfo.InvariantCulture, out byte octet) || octet is 0 or 255)
			throw new CortanaException("CORTANA_KERNEL_OCTET must be a number from 1 to 254");

		AppDomain.CurrentDomain.ProcessExit += (_, _) => ScreenShare.CleanupLocal();
		_ = DesktopIpc.Run(HandleIpc);
		_ = DesktopTray.Run(() => { lock (Gate) return _socket is not null; });
		_ = Task.Run(KeepAliveLoop);
		_ = Task.Run(MetricsLoop);
		_ = Task.Run(() => AudioControl.Local.Watch(OnAudioChangedAsync));
		Activity.Start(Report);

		while (true)
		{
			if (DesktopGateway.Find() is { } gateway)
			{
				byte[] address = gateway.GetAddressBytes();
				address[3] = octet;
				if (await Connect(new IPEndPoint(new IPAddress(address), port))) await ReadLoop();
			}
			else Log.Write("Agent", "No IPv4 default gateway yet, retrying");
			await Task.Delay(Reconnect);
		}
	}

	private static Task<DesktopIpcResponse> HandleIpc(DesktopIpcRequest request) => request.Command.ToLowerInvariant() switch
	{
		"screen" => ScreenShare.Execute(request.Argument),
		_ => Task.FromResult(new DesktopIpcResponse(false, $"Unknown IPC command '{request.Command}'"))
	};

	private static async Task<bool> Connect(IPEndPoint endpoint)
	{
		try
		{
			var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { SendTimeout = 2000 };
			var peer = new JsonSocket(socket);
			try
			{
				MachineSample sample = MachineMetrics.Collect();
				(double UsedGb, double TotalGb)? vram = MachineMetrics.Vram();
				SourceHello hello = await Hello(sample, vram);
				using var deadline = new CancellationTokenSource(ConnectTimeout);
				await socket.ConnectAsync(endpoint, deadline.Token);
				peer.Send(JsonSerializer.Serialize(hello, CortanaEnvironment.WireJson));
				peer.Send(JsonSerializer.Serialize(new SourceReading(Wire.Reading, Readings(sample, vram)), CortanaEnvironment.WireJson));
			}
			catch
			{
				peer.Close();
				throw;
			}

			lock (Gate)
			{
				_socket = peer;
				_typedFacts = false;
			}
			DesktopTray.NotifyConnectionChanged();
			Log.Write("Agent", $"Connected to the Kernel at {endpoint}");
			_ = DesktopOs.Execute(ComputerCommand.Notify, "Cortana connected");
			Activity.Resend(Report);
			return true;
		}
		catch (Exception ex)
		{
			Log.Write("Agent", $"Could not connect to the Kernel at {endpoint}: {ex.Message}");
			return false;
		}
	}

	private static async Task ReadLoop()
	{
		JsonSocket? peer;
		lock (Gate) peer = _socket;
		if (peer is null) return;

		try
		{
			while (await peer.Read(65536) is { } frame)
				Handle(peer, frame);
		}
		catch (Exception ex)
		{
			Log.Write("Agent", $"The connection dropped: {ex.Message}");
		}
		finally
		{
			Disconnect(peer);
			_ = DesktopOs.Execute(ComputerCommand.Notify, "Cortana disconnected");
		}
	}

	private static void Handle(JsonSocket peer, string line)
	{
		if (!line.StartsWith('{')) return;

		AgentCommand? command;
		try
		{
			using JsonDocument document = JsonDocument.Parse(line);
			JsonElement root = document.RootElement;
			if (root.TryGetProperty("type", out JsonElement type) && type.ValueKind == JsonValueKind.String
				&& type.GetString() == Wire.Welcome)
			{
				bool typedFacts = root.Deserialize<SourceWelcome>(CortanaEnvironment.WireJson) is { Accepted: true, TypedFacts: true };
				lock (Gate)
				{
					if (ReferenceEquals(_socket, peer)) _typedFacts = typedFacts;
				}
				return;
			}

			command = root.Deserialize<AgentCommand>(CortanaEnvironment.WireJson);
		}
		catch (JsonException ex)
		{
			Log.Write("Agent", $"Dropping a malformed command: {ex.Message}");
			return;
		}

		if (command is not { Id: not null, Argument: not null }
			|| !Enum.TryParse(command.Command, true, out ComputerCommand parsed) || !Enum.IsDefined(parsed)) return;

		_ = Task.Run(async () =>
		{
			AgentReply reply = parsed switch
			{
				ComputerCommand.Remind => await DesktopReminder.Local.Show(command),
				ComputerCommand.KeepAwake => await KeepAwake.Execute(command.Id, command.Argument),
				ComputerCommand.SetPollInterval => SetPollInterval(command.Id, command.Argument),
				_ when MediaControl.Handles(parsed) => await DesktopOs.ExecuteMedia(command.Id, parsed),
				_ when AudioControl.Handles(parsed) => await DesktopOs.ExecuteAudio(command.Id, parsed, command.Argument),
				_ => new AgentReply(Wire.Reply, command.Id, await DesktopOs.Execute(parsed, command.Argument))
			};
			Send(JsonSerializer.Serialize(reply, CortanaEnvironment.WireJson), peer);
			if (parsed == ComputerCommand.KeepAwake || AudioControl.Handles(parsed))
				await PushControlFactsAsync(peer);
		});
	}

	private static async Task<SourceHello> Hello(MachineSample sample, (double UsedGb, double TotalGb)? vram)
	{
		Task<IReadOnlyList<string>> media = MediaControl.Local.Capabilities();
		Task<IReadOnlyList<string>> audio = AudioControl.Local.Capabilities();
		Task<bool> reminders = DesktopReminder.Local.Available();
		Task<bool> keepAwake = KeepAwake.Available();
		Task<bool> lockScreen = DesktopOs.CanLockScreen();
		Task<AudioSnapshot?> audioState = AudioControl.Local.ReadSnapshot();
		Task<bool?> keepAwakeState = KeepAwake.IsEnabled();

		IReadOnlyList<string> capabilities = [.. await media, .. await audio, nameof(ComputerCommand.ListProcesses), nameof(ComputerCommand.InspectProcess), nameof(ComputerCommand.SetPollInterval)];
		if (await reminders) capabilities = [.. capabilities, nameof(ComputerCommand.Remind)];
		if (await keepAwake) capabilities = [.. capabilities, nameof(ComputerCommand.KeepAwake)];
		if (await lockScreen) capabilities = [.. capabilities, nameof(ComputerCommand.LockScreen)];

		_lastAudio = await audioState;
		_lastKeepAwake = await keepAwakeState;

		List<string> inputs = ["cpu", "cpu_temp", "cpu_power", "gpu", "gpu_temp", "gpu_power", "ram", "disk", "at_desk", "locked", "gaming", "fullscreen", SensorIds.DesktopConnected];
		if (vram is { TotalGb: > 0 }) inputs.Add("vram");

		return new SourceHello(Wire.Hello, Wire.Magic, Wire.Version, SourceIds.Computer, SourceKind.Computer,
			[DeviceIds.Computer], inputs,
			Facts(sample, _lastAudio, _lastKeepAwake, ProcessMonitor.FormatTopProcesses(), MachineMetrics.NetworkRates(), vram), capabilities);
	}

	/// The slow things that describe this machine rather than measure it
	private static Dictionary<string, string> Facts(
		MachineSample sample,
		AudioSnapshot? audio,
		bool? keepAwake,
		string? topProcs = null,
		(string Down, string Up)? net = null,
		(double UsedGb, double TotalGb)? vram = null)
	{
		var facts = new Dictionary<string, string>(
		[
			new("name", sample.Host),
			new("os", sample.Os),
			new("memory", $"{sample.MemoryUsed:F1}/{sample.MemoryTotal:F1} GB"),
			.. MachineMetrics.DiskFacts(sample),
			new("uptime", Units.Elapsed(TimeSpan.FromSeconds(sample.Uptime)))
		]);
		if (keepAwake is { } awake) facts["keep_awake"] = awake ? "on" : "off";
		if (audio is { } a)
		{
			facts["volume"] = a.Volume.ToString(CultureInfo.InvariantCulture);
			facts["muted"] = a.Muted ? "true" : "false";
			facts["mic_muted"] = a.MicMuted ? "true" : "false";
		}
		if (!string.IsNullOrEmpty(topProcs)) facts["top_procs"] = topProcs;
		if (net is { } n)
		{
			facts["net_down"] = n.Down;
			facts["net_up"] = n.Up;
		}
		if (vram is { TotalGb: > 0 } v)
		{
			facts["vram"] = $"{v.UsedGb:F1}/{v.TotalGb:F1} GB";
			facts["vram_pct"] = Math.Clamp(Math.Round(v.UsedGb / v.TotalGb * 100, 1), 0, 100).ToString("0.0", CultureInfo.InvariantCulture);
		}
		return facts;
	}

	private static Task OnAudioChangedAsync(AudioSnapshot snapshot)
	{
		JsonSocket? peer;
		lock (Gate)
		{
			if (_lastAudio == snapshot) return Task.CompletedTask;
			_lastAudio = snapshot;
			peer = _typedFacts ? _socket : null;
		}
		if (peer is null) return Task.CompletedTask;

		var values = new Dictionary<string, string>
		{
			["volume"] = snapshot.Volume.ToString(CultureInfo.InvariantCulture),
			["muted"] = snapshot.Muted ? "true" : "false",
			["mic_muted"] = snapshot.MicMuted ? "true" : "false"
		};
		Send(JsonSerializer.Serialize(new SourceDescription(Wire.Facts, values), CortanaEnvironment.WireJson), peer);
		return Task.CompletedTask;
	}

	private static async Task PushControlFactsAsync(JsonSocket peer)
	{
		bool typedFacts;
		lock (Gate) typedFacts = _typedFacts && ReferenceEquals(_socket, peer);
		if (!typedFacts) return;

		try
		{
			AudioSnapshot? audio = await AudioControl.Local.ReadSnapshot();
			bool? keepAwake = await KeepAwake.IsEnabled();
			lock (Gate)
			{
				_lastAudio = audio;
				_lastKeepAwake = keepAwake;
			}

			var values = new Dictionary<string, string>();
			if (keepAwake is { } awake) values["keep_awake"] = awake ? "on" : "off";
			if (audio is { } a)
			{
				values["volume"] = a.Volume.ToString(CultureInfo.InvariantCulture);
				values["muted"] = a.Muted ? "true" : "false";
				values["mic_muted"] = a.MicMuted ? "true" : "false";
			}
			if (values.Count > 0)
				Send(JsonSerializer.Serialize(new SourceDescription(Wire.Facts, values), CortanaEnvironment.WireJson), peer);
		}
		catch (Exception ex)
		{
			Log.Write("Agent", $"Could not push control facts: {ex.Message}");
		}
	}

	private static Dictionary<string, double> Readings(MachineSample sample, (double UsedGb, double TotalGb)? vram)
	{
		var readings = new Dictionary<string, double>
		{
			[SensorIds.DesktopConnected] = 1,
			["cpu"] = Math.Round(sample.CpuLoad, 1),
			["cpu_temp"] = Math.Round(sample.CpuTemp, 1),
			["cpu_power"] = Math.Round(sample.CpuPower, 1),
			["gpu"] = Math.Round(sample.GpuLoad, 1),
			["gpu_temp"] = Math.Round(sample.GpuTemp, 1),
			["gpu_power"] = Math.Round(sample.GpuPower, 1),
			["ram"] = sample.MemoryTotal > 0 ? Math.Round(sample.MemoryUsed / sample.MemoryTotal * 100, 1) : 0,
			["disk"] = sample.DiskTotal > 0 ? Math.Round(sample.DiskUsed / sample.DiskTotal * 100, 1) : 0
		};
		if (vram is { TotalGb: > 0 } v)
			readings["vram"] = Math.Clamp(Math.Round(v.UsedGb / v.TotalGb * 100, 1), 0, 100);
		return readings;
	}

	private static void Report(DesktopActivity activity)
	{
		Send(JsonSerializer.Serialize(new AgentActivity(Wire.Activity, activity), CortanaEnvironment.WireJson));

		var readings = new Dictionary<string, double>
		{
			["locked"] = activity.Locked ? 1 : 0,
			["gaming"] = activity.Gaming ? 1 : 0,
			["fullscreen"] = activity.Fullscreen ? 1 : 0
		};
		if (activity.IdleSeconds >= 0)
			readings["at_desk"] = activity.IdleSeconds == 0 ? 1 : 0;
		Send(JsonSerializer.Serialize(new SourceReading(Wire.Reading, readings), CortanaEnvironment.WireJson));
	}

	private static async Task KeepAliveLoop()
	{
		string ping = JsonSerializer.Serialize(new { Type = Wire.Ping }, CortanaEnvironment.WireJson);

		while (true)
		{
			await Task.Delay(KeepAlive);
			Send(ping);
		}
	}

	private static AgentReply SetPollInterval(string id, string argument)
	{
		if (!int.TryParse(argument.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int seconds) || seconds < 1 || seconds > 60)
			return new AgentReply(Wire.Reply, id, "Polling interval must be between 1 and 60 seconds");

		_metricsIntervalMs = seconds * 1000;
		CancellationTokenSource previous;
		lock (Gate)
		{
			previous = _metricsWake;
			_metricsWake = new CancellationTokenSource();
		}
		try { previous.Cancel(); } catch { }
		previous.Dispose();
		Log.Write("Agent", $"Metrics polling interval set to {seconds}s");
		return new AgentReply(Wire.Reply, id, $"Polling interval set to {seconds}s");
	}

	private static async Task MetricsLoop()
	{
		MachineMetrics.Collect(includeDisks: false);
		DateTimeOffset lastFullFacts = DateTimeOffset.UtcNow;
		DateTimeOffset lastAudioPoll = DateTimeOffset.UtcNow;

		while (true)
		{
			CancellationToken wakeToken;
			lock (Gate) wakeToken = _metricsWake.Token;
			try { await Task.Delay(_metricsIntervalMs, wakeToken); }
			catch (OperationCanceledException) { }

			try
			{
				JsonSocket? peer;
				bool typedFacts;
				lock (Gate)
				{
					peer = _socket;
					typedFacts = _typedFacts;
				}
				if (peer is null) continue;

				DateTimeOffset now = DateTimeOffset.UtcNow;
				bool dueFullFacts = now - lastFullFacts >= FactsInterval;
				MachineSample sample = MachineMetrics.Collect(includeDisks: dueFullFacts);

				(double UsedGb, double TotalGb)? vram = MachineMetrics.Vram();
				Send(JsonSerializer.Serialize(new SourceReading(Wire.Reading, Readings(sample, vram)), CortanaEnvironment.WireJson), peer);
				// Old Kernels read v1 facts as doubles. Initial hello facts still work there.
				if (typedFacts)
				{
					AudioSnapshot? audio;
					bool? keepAwake;
					lock (Gate)
					{
						audio = _lastAudio;
						keepAwake = _lastKeepAwake;
					}

					TimeSpan audioRefresh = AudioControl.Local.Watching ? AudioSafetyRefreshInterval : AudioFallbackPollInterval;
					if (now - lastAudioPoll >= audioRefresh)
					{
						lastAudioPoll = now;
						audio = await AudioControl.Local.ReadSnapshot();
						lock (Gate) _lastAudio = audio;
					}

					if (dueFullFacts)
					{
						keepAwake = await KeepAwake.IsEnabled();
						lock (Gate) _lastKeepAwake = keepAwake;
					}

					string topProcs = ProcessMonitor.FormatTopProcesses();
					(string Down, string Up)? net = MachineMetrics.NetworkRates();

					if (dueFullFacts)
					{
						lastFullFacts = now;
						Send(JsonSerializer.Serialize(new SourceDescription(Wire.Facts, Facts(sample, audio, keepAwake, topProcs, net, vram)), CortanaEnvironment.WireJson), peer);
					}
					else
					{
						var liveFacts = new Dictionary<string, string>();
						if (keepAwake is { } awake) liveFacts["keep_awake"] = awake ? "on" : "off";
						if (audio is { } a)
						{
							liveFacts["volume"] = a.Volume.ToString(CultureInfo.InvariantCulture);
							liveFacts["muted"] = a.Muted ? "true" : "false";
							liveFacts["mic_muted"] = a.MicMuted ? "true" : "false";
						}
						if (!string.IsNullOrEmpty(topProcs)) liveFacts["top_procs"] = topProcs;
						if (net is { } n)
						{
							liveFacts["net_down"] = n.Down;
							liveFacts["net_up"] = n.Up;
						}
						if (vram is { TotalGb: > 0 } v)
						{
							liveFacts["vram"] = $"{v.UsedGb:F1}/{v.TotalGb:F1} GB";
							liveFacts["vram_pct"] = Math.Clamp(Math.Round(v.UsedGb / v.TotalGb * 100, 1), 0, 100).ToString("0.0", CultureInfo.InvariantCulture);
						}
						if (liveFacts.Count > 0)
							Send(JsonSerializer.Serialize(new SourceDescription(Wire.Facts, liveFacts), CortanaEnvironment.WireJson), peer);
					}
				}
			}
			catch (Exception ex)
			{
				Log.Write("Agent", $"Could not push metrics: {ex.Message}");
			}
		}
	}

	private static void Send(string message, JsonSocket? peer = null)
	{
		lock (Gate) peer ??= _socket;
		if (peer is null) return;

		try
		{
			peer.Send(message);
		}
		catch
		{
			Disconnect(peer);
		}
	}

	private static void Disconnect(JsonSocket peer)
	{
		bool cleared = false;
		lock (Gate)
		{
			if (ReferenceEquals(_socket, peer))
			{
				_socket = null;
				cleared = true;
			}
		}
		peer.Close();
		if (cleared) DesktopTray.NotifyConnectionChanged();
	}
}
