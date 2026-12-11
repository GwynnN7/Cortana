using System.Device.Gpio;
using CortanaKernel.Domain.Fabric;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Infrastructure.Gpio;

/// The relays on the Pi's header
public sealed class GpioDeviceController : IChannelWriter, IDisposable
{
	private static readonly TimeSpan PulseWidth = TimeSpan.FromMilliseconds(100);

	private readonly IReadOnlyDictionary<string, int> _pins;
	private readonly Lock _gate = new();
	private readonly HashSet<int> _open = [];

	private GpioController? _controller;
	private bool _initialised;

	public GpioDeviceController()
	{
		_pins = Declared() ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
	}

	public IReadOnlyList<string> Channels => [.. _pins.Keys];

	private void Initialise()
	{
		if (_initialised) return;
		_initialised = true;
		try
		{
			_controller = new GpioController();
		}
		catch (Exception ex)
		{
			Log.Write("Gpio", $"No controller available, running without hardware: {ex.Message}");
		}
	}

	private static IReadOnlyDictionary<string, int>? Declared()
	{
		string path = CortanaEnvironment.Path_(CortanaFolder.Config, "CortanaKernel/Pins.json");
		Dictionary<string, int>? declared = JsonStore.Read<Dictionary<string, int>>(path);

		if (declared is not { Count: > 0 }) return null;

		Log.Write("Gpio", $"Using the declared pin map: {string.Join(", ", declared.Select(entry => $"{entry.Key}={entry.Value}"))}");
		return new Dictionary<string, int>(declared, StringComparer.OrdinalIgnoreCase);
	}

	public bool Controls(ChannelRef output) =>
		output.Source.Equals(SourceIds.Raspberry, StringComparison.OrdinalIgnoreCase) && _pins.ContainsKey(output.Channel);

	public IReadOnlyList<string> Linked(string channel) =>
		!_pins.TryGetValue(channel, out int pin) ? [channel] : [.. _pins.Where(entry => entry.Value == pin).Select(entry => entry.Key)];

	public ChannelWrite Apply(ChannelRef output, PowerState state, bool pulse, bool waitForConfirmation = true) =>
		new(WriteOutput(output.Channel, state, pulse), Confirmed: true);

	private Result<string> WriteOutput(string channel, PowerState state, bool pulse)
	{
		if (!_pins.TryGetValue(channel, out int pin)) return Result.Fail<string>($"{channel} has no output on this machine");

		if (pulse)
		{
			lock (_gate) return Pulse(value => Write(pin, value), () => Thread.Sleep(PulseWidth));
		}

		return Write(pin, state == PowerState.On ? PinValue.High : PinValue.Low);
	}

	internal static Result<string> Pulse(Func<PinValue, Result<string>> write, Action wait)
	{
		Result<string> raised = write(PinValue.High);
		if (raised.IsOk) wait();
		Result<string> reset = write(PinValue.Low);
		if (!reset.IsOk) return Result.Fail<string>($"Pulse reset failed: {reset.Error}");
		return raised.IsOk ? Result.Ok("pulsed") : raised;
	}

	private Result<string> Write(int pin, PinValue value)
	{
		lock (_gate)
		{
			Initialise();
			if (_controller == null) return Result.Fail<string>("GPIO controller unavailable");

			try
			{
				if (!_open.Contains(pin))
				{
					_controller.OpenPin(pin, PinMode.Output, value);
					_open.Add(pin);
				}
				else _controller.Write(pin, value);
				return Result.Ok("written");
			}
			catch (Exception ex)
			{
				Log.Error("Gpio", $"Writing pin {pin} failed: {ex.Message}");
				return Result.Fail<string>($"The output for pin {pin} did not respond");
			}
		}
	}

	/// Closing a pin releases the line, and a released line stops holding its relay. Shutting the
	/// Kernel down must not switch the house, so the outputs are left exactly as they were written
	public void Dispose()
	{
		lock (_gate)
		{
			_open.Clear();
			_controller = null;
		}
	}
}
