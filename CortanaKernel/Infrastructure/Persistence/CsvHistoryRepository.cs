using System.Globalization;
using System.Text;
using CortanaKernel.Domain.History;
using CortanaLib.Contracts;
using CortanaLib.Runtime;

namespace CortanaKernel.Infrastructure.Persistence;

/// One CSV per day. Small, greppable and fast enough for a few months of samples
public sealed class CsvHistoryRepository : IHistoryRepository
{
	private readonly string _folder;
	private readonly TimeZoneInfo _zone;
	private readonly Action<string, string, bool> _replace;

	public CsvHistoryRepository(TimeProvider clock) : this(KernelFiles.Path("History"), clock.LocalTimeZone, File.Move) { }

	internal CsvHistoryRepository(string folder, TimeZoneInfo zone, Action<string, string, bool>? replace = null)
	{
		_folder = folder;
		_zone = zone;
		_replace = replace ?? File.Move;
	}

	private readonly Lock _gate = new();

	/// Whatever the files hold, so a metric survives the sensor that produced it being unregistered
	public IReadOnlyList<string> Metrics
	{
		get
		{
			lock (_gate)
			{
				var known = new List<string>();

				foreach (string file in Files())
					foreach (string column in Columns(file))
						if (!known.Contains(column, StringComparer.OrdinalIgnoreCase)) known.Add(column);

				return known;
			}
		}
	}

	public void Append(HistorySample sample)
	{
		string path = PathFor(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(sample.At, _zone).Date));
		string[] wanted = [.. sample.Values.Keys];

		lock (_gate)
		{
			Directory.CreateDirectory(_folder);

			string[] columns = File.Exists(path) ? Columns(path) : [];
			string[] missing = [.. wanted.Where(column => !columns.Contains(column, StringComparer.OrdinalIgnoreCase))];

			if (missing.Length > 0 || !File.Exists(path))
			{
				columns = [.. columns, .. missing];
				Widen(path, columns);
			}

			using var writer = new StreamWriter(path, append: true, Encoding.UTF8);
			writer.WriteLine(string.Join(",", new[] { sample.At.ToString("O", CultureInfo.InvariantCulture) }
				.Concat(columns.Select(column => sample.Values.GetValueOrDefault(column) is { } value
					? Math.Round(value, 1).ToString(CultureInfo.InvariantCulture)
					: ""))));
		}
	}

	/// A day already on disk keeps its rows, they just gain empty cells for the new columns
	private void Widen(string path, string[] columns)
	{
		string temporary = path + $".{Guid.NewGuid():N}.tmp";
		try
		{
			using (var writer = new StreamWriter(temporary, append: false, Encoding.UTF8))
			{
				writer.WriteLine("timestamp," + string.Join(",", columns));
				if (File.Exists(path))
				{
					foreach (string line in File.ReadLines(path).Skip(1))
					{
						if (line.Length == 0) continue;
						int commas = line.Count(character => character == ',');
						writer.WriteLine(line + new string(',', Math.Max(0, columns.Length - commas)));
					}
				}
			}

			_replace(temporary, path, true);
		}
		finally
		{
			File.Delete(temporary);
		}
	}

	private IEnumerable<string> Files() =>
		Directory.Exists(_folder) ? Directory.EnumerateFiles(_folder, "*.csv").OrderByDescending(file => file) : [];

	private static string[] Columns(string path)
	{
		try
		{
			using var reader = new StreamReader(path, Encoding.UTF8);
			return reader.ReadLine() is { } header ? [.. header.TrimStart('\ufeff').Split(',').Skip(1)] : [];
		}
		catch (IOException)
		{
			return [];
		}
	}

	public IReadOnlyList<HistoryPoint> Read(string metric, DateTimeOffset from, DateTimeOffset to)
	{
		var points = new List<HistoryPoint>();
		string wanted = metric.Trim();
		DateOnly first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(from, _zone).Date);
		DateOnly last = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(to, _zone).Date);
		for (DateOnly day = first; day <= last; day = day.AddDays(1))
			foreach (HistorySample sample in ReadDay(day))
				if (sample.At >= from && sample.At <= to && sample.Values.GetValueOrDefault(wanted) is { } value)
					points.Add(new HistoryPoint(sample.At, value, sample.TimeUncertain));

		return points;
	}

	public IReadOnlyList<HistorySample> ReadDay(DateOnly day)
	{
		string path = PathFor(day);
		var rows = new List<HistorySample>();
		lock (_gate)
		{
			if (!File.Exists(path)) return rows;

			try
			{
				using var reader = new StreamReader(path, Encoding.UTF8);
				string[] columns = reader.ReadLine()?.Split(',') ?? [];
				while (reader.ReadLine() is { } line)
				{
					string[] cells = line.Split(',');
					if (!Timestamp(cells[0], out DateTimeOffset at, out bool uncertain)) continue;

					var values = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
					for (int index = 1; index < Math.Min(columns.Length, cells.Length); index++)
						if (double.TryParse(cells[index], NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value))
							values[columns[index]] = value;

					rows.Add(new HistorySample(at, values, uncertain));
				}
			}
			catch (IOException ex)
			{
				Log.Error("History", $"Could not read '{day}': {ex.Message}");
			}
		}

		return rows;
	}

	private bool Timestamp(string text, out DateTimeOffset at, out bool uncertain)
	{
		uncertain = false;
		if (DateTime.TryParseExact(text, "s", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime wall))
		{
			uncertain = _zone.IsAmbiguousTime(wall) || _zone.IsInvalidTime(wall);
			TimeSpan offset = _zone.IsAmbiguousTime(wall) ? _zone.GetAmbiguousTimeOffsets(wall).Max() : _zone.GetUtcOffset(wall);
			at = new DateTimeOffset(wall, offset);
			return true;
		}

		return DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out at);
	}

	public void Prune(int retentionDays)
	{
		try
		{
			if (!Directory.Exists(_folder)) return;

			DateOnly cutoff = DateOnly.FromDateTime(DateTime.Now).AddDays(-Math.Clamp(retentionDays, 1, 3650));

			foreach (string file in Directory.EnumerateFiles(_folder, "*.csv"))
			{
				if (!DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd", out DateOnly day)) continue;
				if (day < cutoff) File.Delete(file);
			}
		}
		catch (Exception ex)
		{
			Log.Error("History", $"Could not prune: {ex.Message}");
		}
	}

	public long DiskUsage()
	{
		try
		{
			return Directory.Exists(_folder) ? Directory.EnumerateFiles(_folder, "*.csv").Sum(file => new FileInfo(file).Length) : 0;
		}
		catch (Exception)
		{
			return 0;
		}
	}

	private string PathFor(DateOnly day) => Path.Combine(_folder, $"{day:yyyy-MM-dd}.csv");
}
