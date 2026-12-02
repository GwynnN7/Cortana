using System.Diagnostics;
using CortanaLib.Runtime;

namespace CortanaDesktop;

internal static class DesktopTray
{
	internal static string PortraitPath => Path.Combine(AppContext.BaseDirectory, "Storage", "cortana.png");

	public static async Task Run(Func<bool> connected)
	{
		if (!OperatingSystem.IsLinux() || Dashboard() is not { } dashboard) return;

		var start = new ProcessStartInfo("/usr/bin/python3")
		{
			UseShellExecute = false,
			RedirectStandardInput = true
		};
		start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Storage", "cortana-tray.py"));
		start.ArgumentList.Add(dashboard.AbsoluteUri);
		start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Storage", "cortana_round.png"));

		try
		{
			using Process? tray = Process.Start(start);
			if (tray is null) return;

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
			if (tray.ExitCode != 0) Log.Write("Tray", "Tray helper exited. Check Python 3 and PyGObject.");
		}
		catch (Exception ex)
		{
			Log.Write("Tray", ex.Message);
		}
	}

	internal static Uri? Dashboard()
	{
		string? configured = CortanaEnvironment.Read("CORTANA_DASHBOARD_URL");
		if (configured is not null) return HttpUri(configured);
		if (HttpUri(CortanaEnvironment.Read("CORTANA_API")) is not { } api) return null;

		var path = api.AbsolutePath.TrimEnd('/');
		if (path.EndsWith("/api", StringComparison.Ordinal))
			return new UriBuilder(api) { Path = path[..^3], Query = "", Fragment = "" }.Uri;

		return int.TryParse(CortanaEnvironment.Read("CORTANA_WEB_PORT", "5118"), out int port) && port is > 0 and <= 65535
			? new UriBuilder(api) { Port = port, Path = "/", Query = "", Fragment = "" }.Uri
			: null;
	}

	private static Uri? HttpUri(string? address) =>
		Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 ? uri : null;
}
