using CortanaKernel.Domain.Fabric;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Infrastructure.Network;

/// Outputs that live on an announced station, switched over the same socket that carries its readings
public sealed class StationChannelWriter(StationSource stations, Fabric fabric) : IChannelWriter
{
	public bool SupportsPulse(ChannelRef channel) =>
		fabric.Sources.Any(source => source.Id.Equals(channel.Source, StringComparison.OrdinalIgnoreCase)
			&& source.Kind == SourceKind.Station
			&& source.PulseOutputs?.Contains(channel.Channel, StringComparer.OrdinalIgnoreCase) == true);
	public bool SupportsSwitch(ChannelRef channel) =>
		!fabric.Sources.Any(source => source.Id.Equals(channel.Source, StringComparison.OrdinalIgnoreCase)
			&& source.Kind == SourceKind.Station
			&& source.PulseOnlyOutputs?.Contains(channel.Channel, StringComparer.OrdinalIgnoreCase) == true);
	public bool RestoresState => false;

	public bool Controls(ChannelRef channel) =>
		fabric.Sources.Any(entry => entry.Id.Equals(channel.Source, StringComparison.OrdinalIgnoreCase)
			&& entry.Kind == SourceKind.Station && entry.Outputs.Contains(channel.Channel, StringComparer.OrdinalIgnoreCase));

	public IReadOnlyList<string> Linked(string channel) => [channel];

	public ChannelWrite Apply(ChannelRef channel, PowerState state, bool pulse, bool waitForConfirmation = true) =>
		stations.Command(channel.Source, channel.Channel, state, pulse, waitForConfirmation);
}
