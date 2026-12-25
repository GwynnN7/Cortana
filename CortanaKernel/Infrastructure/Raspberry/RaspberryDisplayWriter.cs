using System.Globalization;
using CortanaKernel.Domain.Fabric;
using CortanaKernel.Domain.Services;
using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Infrastructure.Raspberry;

/// Binary On/Off Fabric output backed by the Pi's display backlight, remembering the last visible brightness
public sealed class RaspberryDisplayWriter(IHostMachine host) : IChannelWriter, IBacklightMemory
{
	public const string Channel = "display";
	private const int DefaultVisibleBrightness = 80;

	private readonly Lock _gate = new();
	private int _lastVisible = DefaultVisibleBrightness;

	public bool Available => host.DisplayBrightness is not null;

	public bool RestoresState => false;

	public void Remember(int? brightness)
	{
		if (brightness is > 0 and <= 100)
			lock (_gate) _lastVisible = brightness.Value;
	}

	public bool Controls(ChannelRef channel) =>
		channel.Source.Equals(SourceIds.Raspberry, StringComparison.OrdinalIgnoreCase)
		&& channel.Channel.Equals(Channel, StringComparison.OrdinalIgnoreCase);

	public IReadOnlyList<string> Linked(string channel) => [channel];

	public ChannelWrite Apply(ChannelRef channel, PowerState state, bool waitForConfirmation = true)
	{
		if (host.DisplayBrightness is not { } current)
			return new(Result.Fail<string>("No display backlight available"));

		int restore;
		lock (_gate)
		{
			if (current > 0) _lastVisible = current;
			restore = _lastVisible;
		}

		if (state == PowerState.Off)
		{
			if (current == 0) return new(Result.Ok("Brightness 0%"), Confirmed: true);
			Result<string> off = host.SetDisplayBrightness("0");
			return new(off, Confirmed: off.IsOk);
		}

		if (current > 0) return new(Result.Ok($"Brightness {current}%"), Confirmed: true);
		Result<string> on = host.SetDisplayBrightness(restore.ToString(CultureInfo.InvariantCulture));
		return new(on, Confirmed: on.IsOk);
	}
}
