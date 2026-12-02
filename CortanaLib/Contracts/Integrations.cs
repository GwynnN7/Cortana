using CortanaLib.Primitives;

namespace CortanaLib.Contracts;

public sealed record BotHeartbeat(bool Connected, DateTimeOffset? LastSuccess, int RecentFailures);

public sealed record BotHealth(string Bot, bool ProcessRunning, bool? Connected, DateTimeOffset? LastSuccess, int RecentFailures);

public sealed record CommandUsage(CommandSurface Surface, long Succeeded, long Failed);

public sealed record IntegrationStatus(IReadOnlyList<BotHealth> Bots, IReadOnlyList<CommandUsage> Commands);
