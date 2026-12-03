using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Domain.Notes;

public interface INoteRepository
{
	IReadOnlyList<Note> Load();
	bool Save(IReadOnlyList<Note> notes);
}

/// Things to act on later, written down by gwynn7 or by Cortana on his behalf
public sealed class NoteStore(INoteRepository repository)
{
	private const int Capacity = 500;

	private List<Note> _notes = [.. repository.Load().Select(note => note with { Kind = Category(note.Kind) })];
	private readonly Lock _gate = new();

	public IReadOnlyList<Note> All()
	{
		lock (_gate) return [.. _notes.OrderBy(note => note.Done).ThenByDescending(note => note.CreatedAt)];
	}

	public IReadOnlyList<Note> Open()
	{
		lock (_gate) return [.. _notes.Where(note => !note.Done).OrderByDescending(note => note.CreatedAt)];
	}

	public Result<Note> Write(string text, NoteKind kind, string source)
	{
		string trimmed = (text ?? "").ReplaceLineEndings(" ").Trim();

		if (trimmed.Length == 0) return Result.Fail<Note>("Nothing to write down");
		if (trimmed.Length > 500) return Result.Fail<Note>("That is too long for a note");

		lock (_gate)
		{
			if (_notes.FirstOrDefault(note => !note.Done && string.Equals(note.Text, trimmed, StringComparison.OrdinalIgnoreCase)) is { } existing)
				return Result.Fail<Note>($"Already written down on {existing.CreatedAt:dd MMM}");

			var note = new Note(Guid.NewGuid().ToString("N")[..8], trimmed, Category(kind), source, DateTimeOffset.Now);
			List<Note> next = [.. _notes, note];

			while (next.Count > Capacity)
				next.Remove(next.Where(entry => entry.Done).OrderBy(entry => entry.DoneAt).FirstOrDefault() ?? next[0]);

			return Commit(next) ? Result.Ok(note) : Result.Fail<Note>("Could not save the note");
		}
	}

	public Result<Note> Settle(string id, bool done)
	{
		lock (_gate)
		{
			int index = _notes.FindIndex(note => note.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
			if (index < 0) return Result.Fail<Note>($"No note with id '{id}'");

			Note settled = _notes[index] with { Done = done, DoneAt = done ? DateTimeOffset.Now : null };
			var next = new List<Note>(_notes) { [index] = settled };
			return Commit(next) ? Result.Ok(settled) : Result.Fail<Note>("Could not save the note");
		}
	}

	public Result<string> Drop(string id)
	{
		lock (_gate)
		{
			List<Note> next = [.. _notes.Where(note => !note.Id.Equals(id, StringComparison.OrdinalIgnoreCase))];
			if (next.Count == _notes.Count) return Result.Fail<string>($"No note with id '{id}'");
			return Commit(next) ? Result.Ok("Dropped") : Result.Fail<string>("Could not save notes");
		}
	}

	public Result<string> Clear()
	{
		lock (_gate)
		{
			List<Note> next = [.. _notes.Where(note => !note.Done)];
			int removed = _notes.Count - next.Count;
			if (removed > 0 && !Commit(next)) return Result.Fail<string>("Could not save notes");
			return Result.Ok($"{removed} finished note(s) cleared");
		}
	}

	private bool Commit(List<Note> next)
	{
		if (!repository.Save(next)) return false;
		_notes = next;
		return true;
	}

	private static NoteKind Category(NoteKind kind) =>
		kind is NoteKind.Feature or NoteKind.Cortana ? NoteKind.Cortana : NoteKind.Personal;
}
