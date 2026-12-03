using System.Diagnostics;
using CortanaLib.Client;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaDesktop;

internal static class DesktopTray
{
	internal static string PortraitPath => Path.Combine(AppContext.BaseDirectory, "Storage", "cortana_round.png");

	public static async Task Run(Func<bool> connected)
	{
		if (!OperatingSystem.IsLinux()) return;

		var start = new ProcessStartInfo("/usr/bin/python3")
		{
			UseShellExecute = false,
			RedirectStandardInput = true,
			RedirectStandardOutput = true
		};
		start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Storage", "cortana-tray.py"));
		start.ArgumentList.Add(PortraitPath);

		try
		{
			using Process? tray = Process.Start(start);
			if (tray is null) return;

			Task commands = ReadCommands(tray.StandardOutput);
			bool? previous = null;
			while (!tray.HasExited)
			{
				bool online = connected();
				if (online != previous)
				{
					await tray.StandardInput.WriteLineAsync(online ? "online" : "offline");
					previous = online;
				}
				await Task.Delay(TimeSpan.FromSeconds(1));
			}
			await commands;
			if (tray.ExitCode != 0) Log.Write("Tray", "Tray helper exited. Check Python 3 and PyGObject.");
		}
		catch (Exception ex)
		{
			Log.Write("Tray", ex.Message);
		}
	}

	private static async Task ReadCommands(StreamReader output)
	{
		while (await output.ReadLineAsync() is { } command)
		{
			if (command is not ("lamp" or "sleep" or "shutdown")) continue;

			string? error = null;
			try
			{
				CortanaClient client = CortanaClient.Default.As(CommandSurface.Desktop);
				Result<string> result = command switch
				{
					"lamp" => await client.SwitchDevice(DeviceIds.Lamp, SwitchAction.Toggle),
					"sleep" => await client.Computer(ComputerCommand.Suspend),
					"shutdown" => await client.Computer(ComputerCommand.Shutdown),
					_ => throw new InvalidOperationException("Unknown tray command")
				};
				if (!result.IsOk) error = result.Error;
			}
			catch (Exception ex)
			{
				Log.Write("Tray", ex.Message);
				error = "The Kernel is unavailable";
			}

			if (error is not null)
				await DesktopOs.Execute(ComputerCommand.Notify, error);
		}
	}
}
