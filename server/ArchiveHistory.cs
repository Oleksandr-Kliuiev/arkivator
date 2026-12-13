using System.Globalization;

namespace Arkiver;

public sealed record HistoryFilter(string? Project = null, string? Phase = null, string? Date = null, Guid? Before = null);
public sealed record HistoryItem(Guid Id, string State, DateTimeOffset ArchivedAt, string Project,
    string ProjectName, string Phase, string PhaseName, string FileName);
public sealed record HistoryPage(HistoryItem[] Items, Guid? Next);
internal sealed record HistoryRow(Guid Id, string State, DateTimeOffset At, string Code, string Phase, string Relative);

public sealed class ArchiveHistory(Ledger ledger, ProjectCatalog catalog)
{
    const int PageSize = 10;
    const int BatchSize = 50;

    public HistoryPage Read(Guid actor, HistoryFilter filter, CancellationToken ct)
    {
        if (filter.Before == Guid.Empty || (filter.Phase is { Length: > 0 } &&
            !ProjectCatalog.Phases.Any(p => p.Id == filter.Phase)))
            throw new ArchiveProblem(400, "invalid_filter");
        var matches = string.IsNullOrWhiteSpace(filter.Project) ? null : ProjectCatalog.SearchTerm(filter.Project);
        var (from, until) = DateBounds(filter.Date);
        var before = filter.Before;
        var items = new List<HistoryItem>();
        Dictionary<string, DirectoryInfo?>? folders = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var rows = ledger.HistoryBatch(actor, filter.Phase, from, until, before, BatchSize);
            if (rows.Count == 0) break;
            // Release the SQLite reader before touching the project tree.
            folders ??= catalog.Candidates(actor, ct);
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                if (!folders.TryGetValue(row.Code, out var folder) || folder == null ||
                    (matches != null && !matches(row.Code, folder.Name))) continue;
                var item = catalog.HistoryItem(actor, row, folder);
                if (item == null) continue;
                if (items.Count == PageSize) return new(items.ToArray(), items[^1].Id);
                items.Add(item);
            }
            if (rows.Count < BatchSize) break;
            before = rows[^1].Id;
        }
        return new(items.ToArray(), null);
    }

    // Convert both local midnights separately, including 23- and 25-hour days.
    static (string From, string Until) DateBounds(string? date)
    {
        if (string.IsNullOrEmpty(date)) return ("", "9999-12-31 23:59:59");
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
                out var local) || local.Year is < 1900 or > 9998)
            throw new ArchiveProblem(400, "invalid_filter");
        static string Utc(DateTime day) => TimeZoneInfo.ConvertTimeToUtc(day, MessageFile.Oslo)
            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        return (Utc(local), Utc(local.AddDays(1)));
    }
}

public sealed partial class ProjectCatalog
{
    // A history row is a past event. Only opening the receipt verifies the full
    // file digest, so browsing a page never reads ten large message bodies.
    internal HistoryItem? HistoryItem(Guid actor, HistoryRow row, DirectoryInfo folder)
    {
        var phase = Phases.SingleOrDefault(p => p.Id == row.Phase);
        try
        {
            if (phase == null || !IsDirectory(folder.FullName) || !Available(actor, row.Code, folder, phase))
                return null;
            var path = CheckedRelative(Path.Combine(folder.FullName, phase.Name), row.Relative);
            if (!path.EndsWith(".eml", StringComparison.Ordinal) || !File.Exists(path) ||
                File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return null;
            return new(row.Id, row.State, TimeZoneInfo.ConvertTime(row.At, MessageFile.Oslo),
                row.Code, folder.Name, row.Phase, phase.Name, Path.GetFileName(path));
        }
        catch (Exception e) when (e is ArchiveProblem or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

public sealed partial class Ledger
{
    internal List<HistoryRow> HistoryBatch(Guid actor, string? phase, string from, string until, Guid? before, int size)
    {
        using var db = Open();
        // The client receives an operation UUID, never a global sequence number.
        using var cmd = Sql(db, """
            SELECT a.operation,a.outcome,a.at,a.project,o.phase,o.relative
            FROM audit a JOIN operations o ON o.id=a.operation AND o.actor=a.actor
                AND o.project=a.project AND o.state=a.outcome
            WHERE a.actor=@actor AND a.outcome IN ('ready','duplicate')
            AND (@phase='' OR o.phase=@phase) AND a.at>=@from AND a.at<@until
            AND NOT EXISTS (SELECT 1 FROM archive_moves m WHERE m.project=o.project AND m.digest=o.digest
                AND m.state IN ('pending','review'))
            AND a.rowid < CASE WHEN @before='' THEN 9223372036854775807 ELSE (
                SELECT MAX(rowid) FROM audit WHERE actor=@actor AND operation=@before
                    AND outcome IN ('ready','duplicate')) END
            ORDER BY a.rowid DESC LIMIT @size
            """, ("actor", actor), ("phase", phase ?? ""), ("from", from), ("until", until),
            ("before", before?.ToString() ?? ""), ("size", size));
        using var reader = cmd.ExecuteReader();
        List<HistoryRow> rows = [];
        while (reader.Read())
        {
            var utc = DateTimeOffset.ParseExact(reader.GetString(2), "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            rows.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), utc, reader.GetString(3),
                reader.GetString(4), reader.GetString(5)));
        }
        return rows;
    }
}
