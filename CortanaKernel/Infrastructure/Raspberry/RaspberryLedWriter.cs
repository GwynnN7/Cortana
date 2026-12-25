using CortanaKernel.Domain.Fabric;
using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Infrastructure.Raspberry;

/// Controls the Raspberry Pi's onboard PWR (red) and ACT (green) LEDs through Linux sysfs
public sealed class RaspberryLedWriter : IChannelWriter
{
	public const string PowerChannel = "pwr_led";
	public const string ActivityChannel = "act_led";

	private sealed record LedSpec(string Channel, string SysfsName, string OnTrigger);

	private static readonly LedSpec[] Specs =
	[
		new(PowerChannel, "PWR", "default-on"),
		new(ActivityChannel, "ACT", "mmc0")
	];

	private readonly string? _root;
	private readonly Dictionary<string, (LedSpec Spec, string Dir)> _leds = new(StringComparer.OrdinalIgnoreCase);

	public RaspberryLedWriter(string? sysfsRoot = null)
	{
		_root = sysfsRoot ?? (OperatingSystem.IsLinux() ? "/sys/class/leds" : null);
		if (_root is null || !Directory.Exists(_root)) return;

		foreach (LedSpec spec in Specs)
		{
			string dir = Path.Combine(_root, spec.SysfsName);
			if (File.Exists(Path.Combine(dir, "brightness")) && File.Exists(Path.Combine(dir, "trigger")))
				_leds[spec.Channel] = (spec, dir);
		}
	}

	public IReadOnlyList<string> Channels => [.. _leds.Keys];

	public bool RestoresState => false;

	public bool Controls(ChannelRef channel) =>
		channel.Source.Equals(SourceIds.Raspberry, StringComparison.OrdinalIgnoreCase)
		&& _leds.ContainsKey(channel.Channel);

	public IReadOnlyList<string> Linked(string channel) => [channel];

	public PowerState? ReadState(string channel)
	{
		if (!_leds.TryGetValue(channel, out var entry)) return null;

		try
		{
			string trigger = File.ReadAllText(Path.Combine(entry.Dir, "trigger"));
			string brightnessText = File.ReadAllText(Path.Combine(entry.Dir, "brightness")).Trim();
			bool hasActiveTrigger = !trigger.Contains("[none]", StringComparison.OrdinalIgnoreCase);
			bool lit = int.TryParse(brightnessText, System.Globalization.CultureInfo.InvariantCulture, out int level) && level > 0;
			return hasActiveTrigger || lit ? PowerState.On : PowerState.Off;
		}
		catch (IOException)
		{
			return null;
		}
		catch (UnauthorizedAccessException)
		{
			return null;
		}
	}

	public ChannelWrite Apply(ChannelRef channel, PowerState state, bool waitForConfirmation = true)
	{
		if (!_leds.TryGetValue(channel.Channel, out var entry))
			return new(Result.Fail<string>($"LED '{channel.Channel}' is not available"));

		string triggerPath = Path.Combine(entry.Dir, "trigger");
		string brightnessPath = Path.Combine(entry.Dir, "brightness");

		try
		{
			if (state == PowerState.Off)
			{
				File.WriteAllText(triggerPath, "none");
				File.WriteAllText(brightnessPath, "0");
				return new(Result.Ok("Off"), Confirmed: true);
			}

			File.WriteAllText(triggerPath, entry.Spec.OnTrigger);
			if (entry.Spec.OnTrigger.Equals("default-on", StringComparison.OrdinalIgnoreCase))
			{
				string maxPath = Path.Combine(entry.Dir, "max_brightness");
				string max = File.Exists(maxPath) ? File.ReadAllText(maxPath).Trim() : "1";
				if (string.IsNullOrWhiteSpace(max) || max == "0") max = "1";
				File.WriteAllText(brightnessPath, max);
			}
			return new(Result.Ok("On"), Confirmed: true);
		}
		catch (UnauthorizedAccessException)
		{
			return new(Result.Fail<string>($"Permission denied writing to /sys/class/leds/{entry.Spec.SysfsName}"));
		}
		catch (Exception ex)
		{
			return new(Result.Fail<string>($"Could not control LED '{channel.Channel}': {ex.Message}"));
		}
	}
}
