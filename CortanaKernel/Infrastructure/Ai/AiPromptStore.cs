using System.Text.RegularExpressions;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Infrastructure.Ai;

public sealed partial class AiPromptStore
{
	private static readonly AiPromptView[] Defaults =
	[
		new(AiPromptKey.System, "System prompt", "You are Cortana, a concise and witty home assistant.", []),
		new(AiPromptKey.NotificationOpening, "Android notification opener",
			"Open a chat by telling gwynn7 about the notification he just opened. Speak to him directly and briefly in the notification's language. " +
			"Keep its concrete details and any request for input.", []),
		new(AiPromptKey.MorningGreeting, "Morning greeting", """
			It is the configured morning greeting window; this does not establish whether gwynn7 woke up or is home. This is what the house recorded overnight:
			{history}{conversation}
			Greet him in one or two short sentences, in your own voice. Remark on the night only if something about it is worth saying, and say nothing about the tools themselves. If the last thing he said means he is not at home, greet somebody who is away rather than somebody who just got up.
			""", ["{history}", "{conversation}"]),
		new(AiPromptKey.DailyWrapUp, "Daily wrap-up", """
			This is what the house and the computer recorded today:
			{history}{conversation}
			Write one or two short sentences about how the day went, in your own voice, addressing gwynn7 directly. Pick what is actually worth remarking on and leave the rest out, and weigh what he said over what the sensors counted. Do not list numbers he can read himself.
			""", ["{history}", "{conversation}"]),
		new(AiPromptKey.OwnerChat, "Owner chat", "- You are talking to gwynn7 now.", []),
		new(AiPromptKey.GuestChat, "Guest chat",
			"- You are talking to a guest ({author}), not gwynn7. Stay friendly and helpful, but keep it in mind.", ["{author}"]),
		new(AiPromptKey.GuestTools, "Guest tool guidance",
			"- In this conversation your tools are read-only: you can look at the house and the computer but not change them. If someone asks you to switch something, say you cannot from here.", [])
	];

	private readonly string _directory;
	private readonly string _shippedPrompt;
	private readonly Lock _gate = new();

	public AiPromptStore() : this(CortanaEnvironment.Path_(CortanaFolder.Config, "CortanaKernel"),
		Path.Combine(CortanaEnvironment.Path_(CortanaFolder.Storage), "prompt.txt")) { }

	internal AiPromptStore(string directory, string shippedPrompt)
	{
		_directory = directory;
		_shippedPrompt = shippedPrompt;
	}

	public IReadOnlyList<AiPromptView> All()
	{
		lock (_gate) return [.. Defaults.Select(prompt => Read(prompt.Key))];
	}

	public string ReadText(AiPromptKey key) => Read(key).Text;

	[GeneratedRegex(@"\{(history|conversation|author)\}")]
	private static partial Regex Placeholder();

	public string Render(AiPromptKey key, string? history = null, string? conversation = null, string? author = null) =>
		Placeholder().Replace(ReadText(key), match => match.Groups[1].Value switch
		{
			"history" => history ?? match.Value,
			"conversation" => conversation ?? match.Value,
			_ => author ?? match.Value
		});

	public Result<AiPromptView> Write(AiPromptKey key, string? text)
	{
		if (string.IsNullOrWhiteSpace(text)) return Result.Fail<AiPromptView>("The prompt cannot be empty");

		lock (_gate)
		{
			string path = OverridePath(key);
			string temporary = path + $".{Guid.NewGuid():N}.tmp";
			string saved = text.Trim();
			try
			{
				Directory.CreateDirectory(Path.GetDirectoryName(path)!);
				var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.CreateNew };
				if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
				using (var stream = new StreamWriter(temporary, options)) stream.Write(saved);

				File.Move(temporary, path, overwrite: true);
				return Result.Ok(Definition(key) with { Text = saved });
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				return Result.Fail<AiPromptView>($"Could not save the prompt: {ex.Message}");
			}
			finally
			{
				try { File.Delete(temporary); }
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					Log.Error("Ai", $"Could not remove temporary prompt: {ex.Message}");
				}
			}
		}
	}

	public Result<AiPromptView> Reset(AiPromptKey key)
	{
		lock (_gate)
		{
			try
			{
				AiPromptView prompt = Default(key);
				try { File.Delete(OverridePath(key)); }
				catch (DirectoryNotFoundException) { }
				return Result.Ok(prompt);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				return Result.Fail<AiPromptView>($"Could not restore the prompt: {ex.Message}");
			}
		}
	}

	private AiPromptView Read(AiPromptKey key)
	{
		string? text = ReadIfPresent(OverridePath(key));
		return text is null ? Default(key) : Definition(key) with { Text = text };
	}

	private AiPromptView Default(AiPromptKey key)
	{
		AiPromptView prompt = Definition(key);
		return key == AiPromptKey.System && ReadIfPresent(_shippedPrompt) is { } shipped
			? prompt with { Text = shipped }
			: prompt;
	}

	private static AiPromptView Definition(AiPromptKey key) => Defaults.Single(prompt => prompt.Key == key);

	private string OverridePath(AiPromptKey key) => key == AiPromptKey.System
		? Path.Combine(_directory, "Prompt.txt")
		: Path.Combine(_directory, "Prompts", $"{key}.txt");

	private static string? ReadIfPresent(string path)
	{
		try { return File.ReadAllText(path); }
		catch (FileNotFoundException) { return null; }
		catch (DirectoryNotFoundException) { return null; }
	}
}
