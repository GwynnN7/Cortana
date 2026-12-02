using CortanaLib.Runtime;

namespace CortanaDesktop;

internal static class Caelestia
{
	public static Task<ProcessOutput> Call(string command, TimeSpan timeout, CancellationToken token = default) =>
		Shell.Capture(Shell.StartInfo($"caelestia shell {command}", redirectStdout: true), timeout, token);
}
