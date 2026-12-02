using CortanaLib.Primitives;

namespace CortanaKernel.Domain.Fabric;

/// Whatever can write to a source's outputs. One per kind of hardware, picked by source
public interface IChannelWriter
{
	bool Handles(string source);

	bool Controls(string channel);

	/// Channels driven by the same physical output
	IReadOnlyList<string> Linked(string channel);

	Result<string> Apply(string channel, PowerState state, bool pulse);
}

/// The desktop computer
public interface IComputerEndpoint
{
	bool Connected { get; }

	Result<string> WakeOnLan();

	Task<Result<string>> Send(ComputerCommand command, string argument, CancellationToken token = default);

	/// Requests shutdown and waits for the same agent to disconnect for the full grace period.
	Task<long> ShutDownAndWaitForDisconnect(TimeSpan grace, CancellationToken token = default);

	/// Starts the cutoff only if no desktop connection has appeared since this shutdown request.
	bool TryCutAfterDisconnect(long generation, Action cut);
}
