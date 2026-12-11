using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Domain.Fabric;

public readonly record struct ChannelWrite(Result<string> Result, bool Confirmed = false,
	Task<Result<string>>? Receipt = null, Func<bool>? IsCurrent = null);

/// Writes to the outputs announced by a hardware source
public interface IChannelWriter
{
	bool Controls(ChannelRef channel);

	/// Channels on this source driven by the same physical output
	IReadOnlyList<string> Linked(string channel);

	bool SupportsPulse(ChannelRef channel) => true;
	bool SupportsSwitch(ChannelRef channel) => true;
	bool RestoresState => true;

	ChannelWrite Apply(ChannelRef channel, PowerState state, bool pulse, bool waitForConfirmation = true);
}

/// The desktop computer
public interface IComputerEndpoint
{
	bool Connected { get; }

	Task<Result<string>> Send(ComputerCommand command, string argument, CancellationToken token = default);
}
