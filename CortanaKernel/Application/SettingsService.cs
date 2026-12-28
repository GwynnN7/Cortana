using CortanaKernel.Domain.Common;
using CortanaKernel.Domain.Fabric;
using CortanaKernel.Domain.Settings;
using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Application;

public sealed class SettingsService
{
	private readonly SettingsStore _store;
	private readonly IEventBus _bus;
	private readonly IComputerEndpoint? _computer;
	private readonly IDisposable? _connectionSub;

	public SettingsService(SettingsStore store, IEventBus bus, IComputerEndpoint? computer = null)
	{
		_store = store;
		_bus = bus;
		_computer = computer;
		_store.Changed += (key, value) =>
		{
			_bus.Publish(new SettingChanged(key, value, DateTimeOffset.Now));
			if (key == SettingKey.ComputerPollSeconds && _computer is { Connected: true })
				_ = _computer.Send(ComputerCommand.SetPollInterval, value);
		};
		if (_computer is not null)
		{
			_connectionSub = _bus.Subscribe<ComputerConnectionChanged>(fact =>
			{
				if (fact.Connected)
					_ = _computer.Send(ComputerCommand.SetPollInterval, _store.Read(SettingKey.ComputerPollSeconds));
			});
		}
	}

	public IReadOnlyList<SettingView> All() => [.. _store.All().Where(view => IsAvailable(view.Setting))];

	public bool IsAvailable(SettingKey key) => !ModuleIds.FormerSwitches.ContainsKey(key);

	public SettingView Read(SettingKey key) => _store.View(key);

	public Result<string> Write(SettingKey key, string value) => ModuleIds.FormerSwitches.TryGetValue(key, out string? module)
		? Result.Fail<string>($"Use the '{module}' module control")
		: _store.Write(key, value);
}
