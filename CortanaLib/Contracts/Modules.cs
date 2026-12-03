namespace CortanaLib.Contracts;

public enum ModuleState { Disabled, Starting, Enabled, Stopping, Failed }

public sealed record ModuleStatus(string Id, string Name, string Purpose, bool ConfiguredEnabled, ModuleState State, string Detail,
	IReadOnlyList<string> UnavailableDependencies);
