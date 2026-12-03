using CortanaLib.Runtime;

namespace CortanaDesktop;

internal static class Caelestia
{
	public static async Task<ProcessOutput> Call(string command, TimeSpan timeout, CancellationToken token = default)
	{
		// A user service can run without the display environment inherited by the shell.
		ProcessOutput result = await Shell.Capture(
			Shell.StartInfo($"qs -c caelestia ipc --any-display call {command}", redirectStdout: true), timeout, token);
		if (result.ExitCode == 0 || result.TimedOut) return result;
		return await Shell.Capture(Shell.StartInfo($"caelestia shell {command}", redirectStdout: true), timeout, token);
	}
}
