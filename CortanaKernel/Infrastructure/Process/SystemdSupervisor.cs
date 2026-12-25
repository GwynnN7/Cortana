using System.Diagnostics;
using CortanaKernel.Domain.Services;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Infrastructure.Process;

/// systemd user units
public sealed class SystemdSupervisor : IServiceSupervisor
{
	private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

	private static string Unit(ServiceId service) => $"cortana-{service.ToString().ToLowerInvariant()}";

	public async Task<Result<string>> Control(ServiceId service, ServiceAction action, CancellationToken token = default)
	{
		string unit = Unit(service);
		string verb = action.ToString().ToLowerInvariant();
		string progress = Gerund(action);

		// The update pulls and restarts through the control script, in its own unit so restarting the Kernel does not end it
		if (action == ServiceAction.Update)
		{
			string script = ControlScript();
			if (!File.Exists(script)) return Result.Fail<string>(Log.Write("Services", "The Cortana control script was not found"));

			Shell.StartDetached($"systemd-run --user --collect --quiet bash '{script}' update {service.ToString().ToLowerInvariant()}", TimeSpan.FromSeconds(1));
			return Result.Ok(Log.Write("Services", $"{unit} {progress}"));
		}

		// Stopping or restarting the Kernel or the Web UI that initiated the request must wait long enough for the reply to flush
		if (service == ServiceId.Kernel || (service == ServiceId.Web && action is ServiceAction.Stop or ServiceAction.Restart))
		{
			Shell.StartDetached($"systemctl --user --no-block {verb} {unit}", TimeSpan.FromSeconds(1));
			return Result.Ok(Log.Write("Services", $"{unit} {progress}"));
		}

		// Units run `dotnet publish` in ExecStartPre, which takes longer than an HTTP timeout on the Pi.
		// `--no-block` validates the unit and enqueues the systemd job immediately without blocking on ExecStartPre.
		int exit = await Run(verb, unit, token, noBlock: true);
		return exit == 0
			? Result.Ok(Log.Write("Services", $"{unit} {progress}"))
			: Result.Fail<string>(Log.Write("Services", $"Could not {verb} {unit}"));
	}

	private static string Gerund(ServiceAction action) => action switch
	{
		ServiceAction.Start => "starting",
		ServiceAction.Stop => "stopping",
		ServiceAction.Restart => "restarting",
		ServiceAction.Update => "updating",
		_ => $"{action.ToString().ToLowerInvariant()}ing"
	};

	private static string ControlScript()
	{
		string repo = Environment.GetEnvironmentVariable("CORTANA_REPO") is { Length: > 0 } configured
			? configured
			: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Cortana");

		return Path.Combine(repo, "CortanaKernel", "Scripts", "cortana");
	}

	public async Task<bool> IsRunning(ServiceId service, CancellationToken token = default) =>
		await Run("is-active", Unit(service), token) == 0;

	public async Task<Result<string>> Journal(ServiceId service, int lines, CancellationToken token = default)
	{
		int wanted = Math.Clamp(lines, 10, 500);

		try
		{
			string output = await Shell.Run(
				$"journalctl --user -u {Unit(service)} -n {wanted} --no-pager --reverse --output=short-iso", TimeSpan.FromSeconds(20));

			return Result.Ok(string.IsNullOrWhiteSpace(output) ? "No journal entries" : output.TrimEnd());
		}
		catch (Exception ex)
		{
			return Result.Fail<string>($"Could not read the journal: {ex.Message}");
		}
	}

	private static async Task<int> Run(string action, string unit, CancellationToken token, bool noBlock = false)
	{
		using var process = new System.Diagnostics.Process();
		process.StartInfo = new ProcessStartInfo
		{
			FileName = "systemctl",
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true
		};
		process.StartInfo.ArgumentList.Add("--user");
		if (noBlock) process.StartInfo.ArgumentList.Add("--no-block");
		process.StartInfo.ArgumentList.Add(action);
		process.StartInfo.ArgumentList.Add(unit);

		process.Start();

		using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
		cts.CancelAfter(Timeout);

		Task<string> stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
		Task<string> stderr = process.StandardError.ReadToEndAsync(cts.Token);

		try
		{
			await process.WaitForExitAsync(cts.Token);
			string error = (await stderr).Trim();
			_ = await stdout;
			if (process.ExitCode != 0 && error.Length > 0 && action != "is-active")
				Log.Error("Services", $"systemctl {action} {unit}: {error}");
			return process.ExitCode;
		}
		catch (OperationCanceledException)
		{
			try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
			Log.Error("Services", $"systemctl {action} {unit} timed out");
			return -1;
		}
	}
}
