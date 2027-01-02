using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CortanaLib.Client;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaDesktop;

internal static class Cli
{
	private const string Reset = "\e[0m";
	private const string Bold = "\e[1m";
	private const string Dim = "\e[2m";

	private const string Accent = "\e[38;2;81;209;246m";        // --accent          #51d1f6
	private const string AccentStrong = "\e[38;2;126;224;255m"; // --accent-strong   #7ee0ff
	private const string Muted = "\e[38;2;138;164;192m";        // --text-muted      #8aa4c0
	private const string Ok = "\e[38;2;79;214;232m";            // --ok              #4fd6e8
	private const string Warm = "\e[38;2;216;164;92m";          // .metric-warm      #d8a45c
	private const string Hot = "\e[38;2;255;122;107m";          // .metric-temp      #ff7a6b
	private const string Bad = "\e[38;2;255;107;107m";          // --bad             #ff6b6b

	private const string PublishUsage = "Usage: cortana publish <type> [--level Info|Warning|Critical] [--category Alert|System|Message|Job|Activity] <message|->";

	private static readonly Regex AnsiPattern = new(@"\x1b\[[0-9;]*m", RegexOptions.Compiled);

	private static CortanaClient Client => CortanaClient.Default.As(CommandSurface.Desktop);

	private static string Conversation => $"desktop:{Environment.MachineName}";

	public static Task<int> Run(string[] args) => args[0] switch
	{
		"chat" => Chat(string.Join(' ', args[1..])),
		"ask" => Ask(string.Join(' ', args[1..])),
		"pc" when args.Length == 1 => PrintMetrics(Client.ComputerMetricsText()),
		"pc" when args[1] == "pause" && args.Length == 2 => Media(ComputerCommand.PauseMedia),
		"pc" when args[1] == "play" && args.Length == 2 => Media(ComputerCommand.PlayMedia),
		"pc" when args[1] == "keep-awake" && args.Length <= 3 => SetKeepAwake(args.Length == 3 ? args[2] : "on"),
		"monitor" => Monitor(args.Contains("--watch")),
		"status" => Status(),
		"snapshot" => Snapshot(),
		"events" => Events(),
		"open" => Open(),
		"modules" => Modules(),
		"notifications" => Notifications(args[1..]),
		"publish" => Publish(args[1..]),
		"screen" => Screen(args[1..]),
		"service" => Service(args[1..]),
		"api" => Api(args[1..]),
		"notify" => Notify(args[1..]),
		"idle" => Task.FromResult(Idle(args[1..])),
		"git" => Git(args[1..]),
		"help" or "--help" or "-h" => Task.FromResult(Help()),
		_ => Task.FromResult(Unknown(args[0]))
	};

	private static async Task<int> Modules()
	{
		Result<string> result = await Client.ModulesText();
		if (result.IsOk) Console.WriteLine(result.Value);
		else Console.Error.WriteLine(result.Error);
		return result.IsOk ? 0 : 1;
	}

	private static async Task<int> Notifications(string[] args)
	{
		if (string.IsNullOrWhiteSpace(CortanaEnvironment.Read("CORTANA_API")))
		{
			Console.Error.WriteLine("CORTANA_API is not set");
			return 1;
		}

		if (args is ["read-all"])
		{
			Result<string> marked = await Client.MarkAllNotificationsRead();
			if (marked.IsOk) Console.WriteLine(marked.Value);
			else Console.Error.WriteLine(marked.Error);
			return marked.IsOk ? 0 : 1;
		}

		if (args is ["dismiss", var id, var version])
		{
			Result<string> dismissed = await Client.DismissNotification(id, version);
			if (dismissed.IsOk) Console.WriteLine(dismissed.Value);
			else Console.Error.WriteLine(dismissed.Error);
			return dismissed.IsOk ? 0 : 1;
		}

		bool json = args.Any(arg => arg is "--json" or "-json");
		Result<NotificationListResponse> list = await Client.Notifications(40);
		if (!list.IsOk)
		{
			Console.Error.WriteLine(list.Error);
			return 1;
		}

		if (json)
		{
			Console.WriteLine(JsonSerializer.Serialize(list.Value, CortanaEnvironment.WireJson));
			return 0;
		}

		if (list.Value.Entries.Count == 0)
		{
			Console.WriteLine("No notifications");
			return 0;
		}

		foreach (NotificationEntry entry in list.Value.Entries)
		{
			string status = entry.State == NotificationState.Resolved ? " [resolved]" : entry.IsUnread ? " *" : "";
			Console.WriteLine($"{entry.Timestamp.ToLocalTime():dd MMM HH:mm} [{entry.EffectiveCategory}/{entry.Level}] {NotificationSettings.Label(entry.Source)}: {entry.Message}{status}");
		}
		return 0;
	}

	private static async Task<int> Publish(string[] args)
	{
		if (args is ["--help" or "-h"])
		{
			Console.WriteLine(PublishUsage);
			Console.WriteLine("The default level is Critical and category is Job. Use - to read the message from stdin.");
			Console.WriteLine("Set CORTANA_API and CORTANA_API_KEY to connect.");
			return 0;
		}

		string levelName = "critical";
		string? categoryName = null;
		List<string> positional = [];
		for (int i = 0; i < args.Length; i++)
		{
			if (args[i] == "--level" && i + 1 < args.Length) levelName = args[++i];
			else if (args[i] == "--category" && i + 1 < args.Length) categoryName = args[++i];
			else positional.Add(args[i]);
		}

		if (positional.Count != 2) return PublishError(PublishUsage);
		string type = positional[0];
		string message = positional[1];
		if (string.IsNullOrWhiteSpace(type)) return PublishError(PublishUsage);

		if (!Enum.TryParse(levelName, true, out NotificationLevel importance) || !Enum.IsDefined(importance))
			return PublishError("Use Info, Warning, or Critical for --level.");

		NotificationCategory? category = null;
		if (categoryName is not null)
		{
			if (!Enum.TryParse(categoryName, true, out NotificationCategory parsedCategory) || !Enum.IsDefined(parsedCategory))
				return PublishError("Use Alert, System, Message, Job, or Activity for --category.");
			category = parsedCategory;
		}

		if (message == "-") message = await Console.In.ReadToEndAsync();
		if (string.IsNullOrWhiteSpace(message)) return PublishError("Enter a notification message.");

		if (string.IsNullOrWhiteSpace(CortanaEnvironment.Read("CORTANA_API_KEY")))
			return PublishError("CORTANA_API_KEY is not set.");

		string? url = CortanaEnvironment.Read("CORTANA_API");
		if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? address) || address.Scheme is not ("http" or "https"))
			return PublishError("Set CORTANA_API to the Kernel API URL.");

		Result<string> result = await Client.Publish(new IncomingNotification(type, message, importance, Category: category));
		if (!result.IsOk) return PublishError(result.Error);

		Console.WriteLine(result.Value);
		return 0;
	}

	private static int PublishError(string message)
	{
		Console.Error.WriteLine(message);
		return 1;
	}

	private static async Task<int> Media(ComputerCommand command)
	{
		Result<string> result = await Client.Computer(command);
		if (result.IsOk) Console.WriteLine(result.Value);
		else Console.Error.WriteLine(result.Error);
		return result.IsOk ? 0 : 1;
	}

	private static async Task<int> SetKeepAwake(string argument)
	{
		AgentReply reply = await KeepAwake.Execute("", argument);
		if (reply.Status == DesktopCommandStatus.Completed)
		{
			Console.WriteLine(reply.Text);
			return 0;
		}

		Console.Error.WriteLine(reply.Text);
		return 1;
	}

	private static async Task<int> Snapshot()
	{
		if (string.IsNullOrWhiteSpace(CortanaEnvironment.Read("CORTANA_API")))
		{
			Console.Error.WriteLine("CORTANA_API is not set");
			return 1;
		}

		Result<CortanaSnapshot> result = await Client.Snapshot();
		if (!result.IsOk)
		{
			Console.Error.WriteLine(result.Error);
			return 1;
		}

		Console.WriteLine(JsonSerializer.Serialize(result.Value, CortanaEnvironment.WireJson));
		return 0;
	}

	private static async Task<int> Events()
	{
		if (string.IsNullOrWhiteSpace(CortanaEnvironment.Read("CORTANA_API")))
		{
			Console.Error.WriteLine("CORTANA_API is not set");
			return 1;
		}

		using var cts = new CancellationTokenSource();
		ConsoleCancelEventHandler handler = (_, e) =>
		{
			e.Cancel = true;
			cts.Cancel();
		};
		Console.CancelKeyPress += handler;

		try
		{
			await foreach (CortanaSnapshot snapshot in Client.SnapshotStream(cts.Token))
			{
				Console.WriteLine(JsonSerializer.Serialize(snapshot, CortanaEnvironment.WireJson));
				await Console.Out.FlushAsync(cts.Token);
			}
			return 0;
		}
		catch (OperationCanceledException) when (cts.IsCancellationRequested)
		{
			return 0;
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine(ex.Message);
			return 1;
		}
		finally
		{
			Console.CancelKeyPress -= handler;
		}
	}

	private static async Task<int> Open()
	{
		if (OperatingSystem.IsLinux())
		{
			if (await TryLaunchDetached("gtk-launch", ["cortana.desktop"]))
				return 0;

			string? url = ResolveDashboardUrl();
			if (url is not null && await TryLaunchDetached("xdg-open", [url]))
				return 0;

			Console.Error.WriteLine("Could not open Cortana (cortana.desktop unavailable and CORTANA_API is not set).");
			return 1;
		}

		string? windowsUrl = ResolveDashboardUrl();
		if (windowsUrl is null)
		{
			Console.Error.WriteLine("CORTANA_API is not set");
			return 1;
		}

		try
		{
			Process.Start(new ProcessStartInfo(windowsUrl) { UseShellExecute = true });
			return 0;
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine(ex.Message);
			return 1;
		}
	}

	private static string? ResolveDashboardUrl()
	{
		string? api = CortanaEnvironment.Read("CORTANA_API");
		if (!Uri.TryCreate(api, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
			return null;

		string text = uri.AbsoluteUri.TrimEnd('/');
		if (text.EndsWith("/api", StringComparison.OrdinalIgnoreCase))
			text = text[..^4];
		return text + "/";
	}

	private static async Task<bool> TryLaunchDetached(string file, IReadOnlyList<string> args)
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
			if (process is null) return false;
			using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
			await process.WaitForExitAsync(cts.Token);
			return process.ExitCode == 0;
		}
		catch
		{
			return false;
		}
	}

	private static async Task<int> Screen(string[] args)
	{
		bool json = args.Any(arg => arg is "--json" or "-json");
		string[] positional = [.. args.Where(arg => arg is not ("--json" or "-json"))];
		if (positional.Length > 1)
		{
			Console.Error.WriteLine("Usage: cortana screen [on|off|toggle|status] [--json]");
			return 1;
		}

		string action = positional.Length == 1 ? positional[0] : (json ? "status" : "toggle");
		string ipcArg = json && action.Equals("status", StringComparison.OrdinalIgnoreCase) ? "status --json" : action;

		DesktopIpcResponse? response = await DesktopIpc.Send("screen", ipcArg);
		if (response is null)
		{
			if (json && action.Equals("status", StringComparison.OrdinalIgnoreCase))
			{
				Console.WriteLine(ScreenShare.OfflineStatusJson());
				return 0;
			}
			Console.Error.WriteLine("CortanaDesktop agent is not running. Start it with 'cortana service start'.");
			return 1;
		}

		if (response.Ok)
		{
			Console.WriteLine(response.Message);
			return 0;
		}

		Console.Error.WriteLine(response.Message);
		return 1;
	}

	private static async Task<int> Service(string[] args)
	{
		if (!OperatingSystem.IsLinux())
		{
			Console.Error.WriteLine("Service control requires Linux");
			return 1;
		}

		bool json = args.Any(arg => arg is "--json" or "-json");
		string[] positional = [.. args.Where(arg => arg is not ("--json" or "-json"))];
		if (positional.Length > 1)
		{
			Console.Error.WriteLine("Usage: cortana service [status|start|stop|restart|build] [--json]");
			return 1;
		}

		string action = positional.Length == 1 ? positional[0] : "";
		const string unit = "cortana-desktop";

		if (json && action is "" or "status")
		{
			ProcessOutput check = await Shell.Capture(Shell.StartInfo($"systemctl --user is-active {unit}", redirectStdout: true), TimeSpan.FromSeconds(3));
			string state = check.StandardOutput.Trim();
			if (state.Length == 0) state = check.ExitCode == 0 ? "active" : "inactive";
			bool active = string.Equals(state, "active", StringComparison.OrdinalIgnoreCase);
			bool ipc = File.Exists(DesktopIpc.SocketPath);
			Console.WriteLine(JsonSerializer.Serialize(new { service = unit, active, state, ipc }, CortanaEnvironment.WireJson));
			return 0;
		}

		switch (action)
		{
			case "" or "status":
				return await RunInteractive("systemctl", ["--user", "status", unit]);
			case "build":
			{
				string? repo = ResolveRepoPath();
				if (repo is null)
				{
					Console.Error.WriteLine("Could not locate the Cortana repository. Set CORTANA_PATH.");
					return 1;
				}
				string output = ResolveAgentDir();
				Console.WriteLine($"{Accent}Building CortanaDesktop...{Reset}");
				int exit = await RunInteractive("dotnet", ["build", "--disable-build-servers", Path.Combine(repo, "CortanaDesktop"), "-c", "Release", "-o", output, "--artifacts-path", Path.Combine(output, "lib")]);
				if (exit == 0)
				{
					InstallCliSymlink(output);
					Console.WriteLine($"{Accent}Build complete.{Reset}");
				}
				return exit;
			}
			case "start" or "stop" or "restart":
			{
				string verb = char.ToUpperInvariant(action[0]) + action[1..];
				Console.WriteLine($"{Accent}{verb}ing the service...{Reset}");
				int exit = await RunInteractive("systemctl", ["--user", action, unit]);
				if (exit == 0) Console.WriteLine($"{Accent}Done.{Reset}");
				return exit;
			}
			default:
				Console.Error.WriteLine($"{Bad}Unknown service action '{action}'{Reset}");
				return 1;
		}
	}

	private static async Task<int> Api(string[] args)
	{
		if (string.IsNullOrWhiteSpace(CortanaEnvironment.Read("CORTANA_API")))
		{
			Console.Error.WriteLine("CORTANA_API is not set");
			return 1;
		}

		if (args.Length == 0)
		{
			Result<string> identity = await Client.GetText("");
			if (!identity.IsOk)
			{
				Console.Error.WriteLine(identity.Error);
				return 1;
			}
			Result<string> temp = await Client.GetText("raspberry/Temperature");
			string tempText = temp.IsOk ? temp.Value : temp.Error;
			Console.WriteLine($"{Accent}{identity.Value} ~ {tempText}{Reset}");
			return 0;
		}

		bool delete = false;
		bool json = false;
		string? route = null;
		var fields = new Dictionary<string, string>(StringComparer.Ordinal);
		for (int i = 0; i < args.Length; i++)
		{
			switch (args[i])
			{
				case "-delete" or "--delete":
					delete = true;
					continue;
				case "-json" or "--json":
					json = true;
					continue;
			}

			string? field = args[i] switch
			{
				"-act" => "action",
				"-cmd" => "command",
				"-val" => "value",
				"-msg" => "message",
				"-txt" => "text",
				"-kind" => "kind",
				_ => null
			};
			if (field is not null)
			{
				string value = i + 1 < args.Length ? args[++i] : "";
				fields[field] = value;
				continue;
			}

			if (route is null && !args[i].StartsWith('-'))
			{
				route = args[i].TrimStart('/');
				continue;
			}

			Console.Error.WriteLine($"{Bad}Unknown option '{args[i]}'{Reset}");
			return 1;
		}

		if (route is null)
		{
			Console.Error.WriteLine("Usage: cortana api [-delete] [--json] [route] [-act|-cmd|-val|-msg|-txt|-kind X]");
			return 1;
		}

		if (json && !delete)
		{
			Result<JsonElement> jsonResult = fields.Count > 0
				? await Client.PostJson<JsonElement>(route, fields)
				: await Client.GetJson<JsonElement>(route);
			if (!jsonResult.IsOk)
			{
				Console.Error.WriteLine(jsonResult.Error);
				return 1;
			}
			Console.WriteLine(JsonSerializer.Serialize(jsonResult.Value, CortanaEnvironment.WireJson));
			return 0;
		}

		Result<string> result = delete
			? await Client.DeleteText(route, fields.Count > 0 ? fields : null)
			: fields.Count > 0
				? await Client.PostText(route, fields)
				: await Client.GetText(route);

		if (!result.IsOk)
		{
			Console.Error.WriteLine(result.Error);
			return 1;
		}

		Console.WriteLine(json ? result.Value : $"{Accent}{result.Value}{Reset}");
		return 0;
	}

	private static async Task<int> Notify(string[] args)
	{
		string title = "Cortana";
		if (args is ["-t", var customTitle])
			title = customTitle;
		else if (args.Length > 0)
		{
			Console.Error.WriteLine("Usage: cortana notify [-t Title]");
			return 1;
		}

		if (!Console.IsInputRedirected)
		{
			Console.Error.WriteLine("'notify' expects piped input, for example: cortana api sensors | cortana notify");
			return 1;
		}

		string raw = await Console.In.ReadToEndAsync();
		string message = AnsiPattern.Replace(raw, "").Trim();
		if (message.Length == 0)
		{
			Console.Error.WriteLine("Nothing was piped in.");
			return 1;
		}

		return await DesktopOs.SendNotification(title, message) ? 0 : 1;
	}

	private static int Idle(string[] args)
	{
		if (args.Length > 1)
		{
			Console.Error.WriteLine("Usage: cortana idle on|off");
			return 1;
		}

		string runtime = CortanaEnvironment.Read("XDG_RUNTIME_DIR") is { Length: > 0 } dir ? dir : Path.GetTempPath();
		string folder = Path.Combine(runtime, "cortana");
		string file = Path.Combine(folder, "idle");
		Directory.CreateDirectory(folder);

		string state = args.Length == 1 ? args[0] : "";
		switch (state)
		{
			case "on" or "start" or "1":
				File.WriteAllText(file, "1");
				return 0;
			case "off" or "stop" or "0":
				File.WriteAllText(file, "0");
				return 0;
			case "":
				Console.WriteLine(File.Exists(file) ? File.ReadAllText(file).Trim() : "0");
				return 0;
			default:
				Console.Error.WriteLine("Usage: cortana idle on|off");
				return 1;
		}
	}

	private static async Task<int> Git(string[] args)
	{
		string action = args.Length > 0 ? args[0] : "status";
		if (action != "status" || args.Length > 1)
		{
			Console.Error.WriteLine($"{Bad}Unknown git action '{action}'{Reset}");
			return 1;
		}

		string? repo = ResolveRepoPath();
		if (repo is null)
		{
			Console.Error.WriteLine("Could not locate the Cortana repository. Set CORTANA_PATH.");
			return 1;
		}

		return await RunInteractive("git", ["-C", repo, "status"]);
	}

	internal static string? ResolveRepoPath()
	{
		if (CortanaEnvironment.Read("CORTANA_PATH") is { Length: > 0 } configured && Directory.Exists(configured))
			return configured;

		string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		foreach (string candidate in new[] { Path.Combine(home, "Projects", "Cortana"), Path.Combine(home, "Cortana") })
		{
			if (Directory.Exists(Path.Combine(candidate, "CortanaDesktop")))
				return candidate;
		}

		return null;
	}

	private static string ResolveAgentDir()
	{
		if (CortanaEnvironment.Read("CORTANA_DESKTOP_OUT") is { Length: > 0 } configured)
			return configured;

		string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		return Path.Combine(home, ".local", "share", "cortana", "desktop");
	}

	private static void InstallCliSymlink(string agentDir)
	{
		string binary = Path.Combine(agentDir, "CortanaDesktop");
		if (!File.Exists(binary)) return;

		string binDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");
		string link = Path.Combine(binDir, "cortana");
		Directory.CreateDirectory(binDir);

		string tempLink = Path.Combine(binDir, $".cortana.{Environment.ProcessId}.tmp");
		try
		{
			if (File.Exists(tempLink)) File.Delete(tempLink);
			File.CreateSymbolicLink(tempLink, binary);
			File.Move(tempLink, link, overwrite: true);
		}
		catch
		{
			try { if (File.Exists(tempLink)) File.Delete(tempLink); } catch { }
		}
	}

	private static async Task<int> RunInteractive(string file, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env = null)
	{
		var start = new ProcessStartInfo(file) { UseShellExecute = false };
		foreach (string arg in args) start.ArgumentList.Add(arg);
		if (env is not null)
		{
			foreach ((string key, string value) in env)
				start.Environment[key] = value;
		}

		try
		{
			using Process? process = Process.Start(start);
			if (process is null)
			{
				Console.Error.WriteLine($"Could not start '{file}'.");
				return 1;
			}
			await process.WaitForExitAsync();
			return process.ExitCode;
		}
		catch (Win32Exception)
		{
			Console.Error.WriteLine($"'{file}' is not installed.");
			return 1;
		}
	}

	private static int Help()
	{
		Console.WriteLine($"""
			{AccentStrong}{Bold}cortana{Reset} {Muted}- desktop agent and client{Reset}

			  {Accent}chat{Reset}                     interactive conversation, /reset clears it
			  {Accent}chat{Reset} <message>           one message through the same persistent conversation
			  {Accent}ask{Reset} <question>           one-shot question, never stored in any conversation
			  {Accent}monitor{Reset} [--watch]        this machine's performance and temperatures
			  {Accent}pc{Reset}                       what the Kernel last heard from this machine
			  {Accent}pc{Reset} pause|play            pause or resume the desktop media player
			  {Accent}pc{Reset} keep-awake [on|off]   control the local idle inhibitor
			  {Accent}status{Reset}                   house, sensors, services and this computer
			  {Accent}snapshot{Reset}                 one-shot JSON snapshot from the Kernel
			  {Accent}events{Reset}                   live NDJSON snapshot stream from /events
			  {Accent}open{Reset}                     open the Cortana dashboard / web app
			  {Accent}modules{Reset}                  Kernel module status
			  {Accent}publish{Reset} <type> [--level Info|Warning|Messages] <message|->  send a Kernel notification
			  {Accent}screen{Reset} [on|off|toggle|status] [--json]  toggle sharing a virtual screen to the Pi display

			  {Accent}service{Reset} [status|start|stop|restart|build] [--json]  manage the resident agent
			  {Accent}api{Reset} [-delete] [--json] [route] [-act|-cmd|-val|-msg|-txt|-kind X]  talk to the API directly
			  {Accent}notify{Reset} [-t Title]        send piped input as a desktop notification
			  {Accent}idle{Reset} [on|off]            report desk idle state, for hypridle to call
			  {Accent}git{Reset} status               show the local checkout status

			{Dim}Run with no arguments to start the resident agent.{Reset}
			""");
		return 0;
	}

	private static int Unknown(string command)
	{
		Console.Error.WriteLine($"{Bad}Unknown command '{command}'{Reset}");
		Help();
		return 1;
	}

	/// Persistent conversation, interactive when given nothing and one-shot when given a message
	private static async Task<int> Chat(string message)
	{
		if (!string.IsNullOrWhiteSpace(message))
			return await StreamToStdout(message, remember: true);

		Console.WriteLine($"{AccentStrong}{Bold}Cortana{Reset} {Dim}- /reset clears the conversation, /exit or Ctrl-D quits{Reset}\n");

		while (true)
		{
			Console.Write($"{Accent}{Bold}> {Reset}");
			string? line = Console.ReadLine();

			if (line is null or "/exit" or "/quit") return 0;
			if (string.IsNullOrWhiteSpace(line)) continue;

			if (line == "/reset")
			{
				await Client.ResetConversation(Conversation);
				Console.WriteLine($"{Dim}conversation cleared{Reset}\n");
				continue;
			}

			var streamed = false;
			Result<string> reply = await AskKernel(line, remember: true, chunk =>
			{
				if (!streamed)
				{
					Console.Write($"\n{Accent}");
					streamed = true;
				}
				Console.Write(chunk);
				Console.Out.Flush();
				return Task.CompletedTask;
			});

			if (reply.IsOk)
			{
				if (!streamed) Console.Write($"\n{Accent}{reply.Value}");
				Console.WriteLine($"{Reset}\n");
			}
			else
			{
				if (streamed) Console.WriteLine(Reset);
				Console.WriteLine($"\n{Bad}{reply.Error}{Reset}\n");
			}
		}
	}

	/// Fire and forget without history
	private static async Task<int> Ask(string question)
	{
		if (string.IsNullOrWhiteSpace(question))
		{
			Console.Error.WriteLine("Nothing to ask");
			return 1;
		}

		return await StreamToStdout(question, remember: false);
	}

	private static async Task<int> StreamToStdout(string question, bool remember)
	{
		var streamed = false;
		Result<string> reply = await AskKernel(question, remember, chunk =>
		{
			Console.Write(chunk);
			Console.Out.Flush();
			streamed = true;
			return Task.CompletedTask;
		});

		if (!reply.IsOk)
		{
			if (streamed) Console.WriteLine();
			Console.Error.WriteLine(reply.Error);
			return 1;
		}

		if (streamed) Console.WriteLine();
		else Console.WriteLine(reply.Value);
		return 0;
	}

	private static Task<Result<string>> AskKernel(string message, bool remember, Func<string, Task>? onChunk = null) =>
		Client.Ask(message, remember ? Conversation : $"ask:{Guid.NewGuid():N}", Environment.UserName, remember, onChunk: onChunk);

	private static readonly Regex TemperaturePattern = new(@"(\d+(?:\.\d+)?)°C", RegexOptions.Compiled);
	private static readonly Regex PercentPattern = new(@"(\d+(?:\.\d+)?)%", RegexOptions.Compiled);

	private static async Task<int> PrintMetrics(Task<string> call)
	{
		string text = await call;
		var rendered = new List<string>();
		var first = true;

		foreach (string line in text.ReplaceLineEndings("\n").Split('\n'))
		{
			if (line.Trim().Length == 0) continue;

			if (first)
			{
				first = false;
				int open = line.IndexOf('(');
				rendered.Add(open < 0
					? $"{AccentStrong}{Bold}{line}{Reset}"
					: $"{AccentStrong}{Bold}{line[..open].TrimEnd()}{Reset} {Muted}{line[open..]}{Reset}");
				continue;
			}

			int colon = line.IndexOf(':');
			if (colon < 0)
			{
				rendered.Add(line);
				continue;
			}

			rendered.Add($"  {Accent}{line[..colon] + ':',-8}{Reset} {Scale(line[(colon + 1)..].Trim())}");
		}

		Console.WriteLine(string.Join("\n", rendered));
		return 0;
	}

	private static string Scale(string value)
	{
		string coloured = TemperaturePattern.Replace(value, match =>
		{
			double degrees = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
			return $"{(degrees >= 75 ? Hot : degrees >= 60 ? Warm : Ok)}{match.Value}{Reset}";
		});

		return PercentPattern.Replace(coloured, match =>
		{
			double percent = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
			return $"{(percent >= 85 ? Bad : percent >= 60 ? Warm : Ok)}{match.Value}{Reset}";
		});
	}

	private static async Task<int> Monitor(bool watch)
	{
		if (!watch)
		{
			MachineMetrics.Collect();
			await Task.Delay(500);
			Console.WriteLine(Render(MachineMetrics.Collect()));
			return 0;
		}

		Console.CancelKeyPress += (_, _) => Console.Write("\e[?25h");
		Console.Write("\e[?25l");

		try
		{
			while (true)
			{
				Console.Write($"\e[H\e[J{Render(MachineMetrics.Collect())}\n\n{Dim}Ctrl-C to stop{Reset}");
				await Task.Delay(1000);
			}
		}
		finally
		{
			Console.Write("\e[?25h");
		}
	}

	private static async Task<int> Status()
	{
		Task<string> devices = Text(Client.Devices());
		Task<string> sensors = Text(Client.Sensors());
		Task<string> automation = Text(Client.GetText("automation"));
		Task<string> services = Text(Client.Services());

		await Task.WhenAll(devices, sensors, automation, services);

		Console.WriteLine($"""
			{Section("Devices")}
			{Indent(Highlight(devices.Result))}

			{Section("Sensors")}
			{Indent(Highlight(sensors.Result))}

			{Section("Automation")}
			{Indent(Highlight(automation.Result))}

			{Section("Services")}
			{Indent(Highlight(services.Result))}

			{Section("This computer")}
			{Indent(Strip(Render(Sample())))}
			""");

		return 0;
	}

	private static async Task<string> Text(Task<Result<string>> call) => (await call).Match(value => value, error => error);

	private static async Task<string> ComputerMetricsText(this CortanaClient client) =>
		(await client.GetText("metrics/computer")).Match(value => value, error => error);

	private static MachineSample Sample()
	{
		MachineMetrics.Collect();
		Thread.Sleep(300);
		return MachineMetrics.Collect();
	}

	private static string Render(MachineSample metrics)
	{
		var lines = new List<string>
		{
			$"{AccentStrong}{Bold}{metrics.Host}{Reset} {Dim}{metrics.Os}{Reset}",
			"",
			Bar("CPU", metrics.CpuLoad, metrics.CpuTemp),
			Bar("RAM", Percent(metrics.MemoryUsed, metrics.MemoryTotal), 0, $"{metrics.MemoryUsed:F1}/{metrics.MemoryTotal:F1} GB")
		};

		if (metrics.GpuLoad > 0 || metrics.GpuTemp > 0) lines.Add(Bar("GPU", metrics.GpuLoad, metrics.GpuTemp));

		if (metrics.Disks is { Count: > 0 } disks)
		{
			int labelWidth = Math.Max(5, disks.Max(disk => disk.Name.Length));
			lines.AddRange(disks.Select(disk => Bar(disk.Name, Percent(disk.Used, disk.Total), 0, $"{disk.Used:F0}/{disk.Total:F0} GB", labelWidth)));
		}
		else
			lines.Add(Bar("Disk", Percent(metrics.DiskUsed, metrics.DiskTotal), 0, $"{metrics.DiskUsed:F0}/{metrics.DiskTotal:F0} GB"));
		lines.Add("");
		lines.Add($"{Dim}up {TimeSpan.FromSeconds(metrics.Uptime):d\\d\\ hh\\:mm}{Reset}");

		return string.Join("\n", lines);
	}

	private static double Percent(double used, double total) => total > 0 ? used / total * 100 : 0;

	private static string Bar(string label, double percent, double temperature, string? detail = null, int labelWidth = 5)
	{
		const int width = 24;
		var filled = (int)Math.Round(Math.Clamp(percent, 0, 100) / 100 * width);

		string colour = percent >= 90 ? Bad : percent >= 70 ? Warm : Accent;
		string right = detail ?? $"{percent,3:F0}%";
		string temperatureText = temperature > 0 ? $"  {temperature,3:F0}°C" : "";

		string heat = temperature >= 85 ? Bad : temperature >= 65 ? Hot : Muted;
		string trailing = temperatureText.Length == 0 ? "" : $"{heat}{temperatureText}{Reset}";

		return $"{Muted}{label.PadRight(labelWidth)}{Reset} {colour}{new string('█', filled)}{Dim}{new string('░', width - filled)}{Reset} {right,-14}{trailing}";
	}

	private static string Strip(string value)
	{
		foreach (string code in new[] { Reset, Bold, Dim, Accent, AccentStrong, Muted, Ok, Warm, Hot, Bad })
			value = value.Replace(code, "");

		return value;
	}

	private static string Section(string title) => $"{AccentStrong}{Bold}{title}{Reset}";

	private static readonly (string Word, string Colour)[] Highlights =
	[
		("is not running", Bad), ("is running", Ok), ("is Off", Muted), ("is On", Ok),
		("offline", Bad), ("online", Ok), ("detected", Ok), ("Active", Ok), ("Holding", Warm), ("Off", Muted)
	];

	private static readonly Regex HighlightPattern =
		new(string.Join("|", Highlights.Select(entry => Regex.Escape(entry.Word))), RegexOptions.Compiled);

	private static string Highlight(string value) =>
		HighlightPattern.Replace(value, match =>
		{
			string colour = Highlights.First(entry => entry.Word == match.Value).Colour;
			return $"{colour}{match.Value}{Reset}";
		});

	private static string Indent(string value) => string.Join("\n", value.Split('\n').Select(line => $"  {line.TrimEnd()}"));
}
