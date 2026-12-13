using Microsoft.Data.Sqlite;

namespace Arkiver;

public sealed record FolderIssue(string Project, string? Phase, string Reason);
public sealed record LedgerCheck(string Status, long? Review = null, long? PendingMoves = null,
    long? IncompleteArchives = null, long? TrackedUploads = null);
public sealed record DiagnosticReport(bool NeedsAttention, DateTimeOffset CheckedUtc, DateTimeOffset? CertificateExpiresUtc,
    long? ProjectFreeBytes, long? LedgerFreeBytes, long MinimumFreeBytes, LedgerCheck Ledger, FolderIssue[] Folders);

// Local console only. No email metadata, account identifiers, paths or exception text.
public static class LocalDiagnostics
{
    public static DiagnosticReport Read(Settings settings, DateTimeOffset? certificateExpiry)
    {
        var now = DateTimeOffset.UtcNow;
        var projectFree = SpaceBudget.Free(settings.ProjectRoot);
        var ledgerFree = SpaceBudget.Free(settings.LedgerDirectory);
        var ledger = InspectLedger(settings.LedgerDirectory);
        var folders = new ProjectCatalog(settings).CheckFolders();
        var minimum = settings.MaxBytes + settings.ReserveBytes;
        var attention = !certificateExpiry.HasValue || certificateExpiry <= now.AddDays(30) ||
            !projectFree.HasValue || projectFree < minimum ||
            !ledgerFree.HasValue || ledgerFree < settings.ReserveBytes ||
            ledger.Status != "ok" || ledger.Review != 0 || ledger.PendingMoves != 0 ||
            ledger.IncompleteArchives != 0 || ledger.TrackedUploads != 0 || folders.Length > 0;
        return new(attention, now, certificateExpiry?.ToUniversalTime(), projectFree, ledgerFree,
            minimum, ledger, folders);
    }

    static LedgerCheck InspectLedger(string directory)
    {
        try
        {
            var path = Path.Combine(directory, "arkiver.sqlite");
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return new("linked");
            Ledger.CheckFiles(directory);
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 3
            }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA quick_check(1)";
            if (cmd.ExecuteScalar() as string != "ok") return new("integrity_error");
            cmd.CommandText = """
                SELECT (SELECT COUNT(*) FROM operations WHERE state='review') +
                    (SELECT COUNT(*) FROM archive_moves WHERE state='review'),
                    (SELECT COUNT(*) FROM archive_moves WHERE state='pending'),
                    (SELECT COUNT(*) FROM operations WHERE state IN ('receiving','pending')),
                    (SELECT COUNT(*) FROM parts)
                """;
            using var row = cmd.ExecuteReader();
            if (!row.Read()) return new("unavailable");
            return new("ok", row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3));
        }
        catch (FileNotFoundException) { return new("missing"); }
        catch (Exception e) when (e is SqliteException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return new("unavailable");
        }
    }
}

public sealed partial class ProjectCatalog
{
    internal FolderIssue[] CheckFolders()
    {
        var assigned = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var grant in settings.Grants)
        {
            foreach (var code in grant.Projects.Concat(grant.PhaseAccess?.Keys.AsEnumerable() ?? []))
            {
                if (!assigned.TryGetValue(code, out var phases)) assigned[code] = phases = [];
                foreach (var phase in Phases.Where(p => grant.Allows(code, p.Id))) phases.Add(phase.Id);
            }
        }
        List<FolderIssue> issues = [];
        try
        {
            var folders = new Dictionary<string, DirectoryInfo?>();
            foreach (var dir in ProjectFolders())
            {
                var code = DirectoryCode(dir.Name);
                if (code != null && assigned.ContainsKey(code) && !folders.TryAdd(code, dir)) folders[code] = null;
            }
            foreach (var (code, phases) in assigned.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (!folders.TryGetValue(code, out var folder)) issues.Add(new(code, null, "missing"));
                else if (folder == null) issues.Add(new(code, null, "ambiguous"));
                else if (!IsDirectory(folder.FullName)) issues.Add(new(code, null, "unavailable"));
                else foreach (var phase in Phases.Where(p => phases.Contains(p.Id)))
                    if (!IsDirectory(Path.Combine(folder.FullName, phase.Name)))
                        issues.Add(new(code, phase.Id, "unavailable"));
            }
        }
        catch (Exception e) when (e is ArchiveProblem or IOException or UnauthorizedAccessException)
        {
            issues.Add(new("*", null, "scan_incomplete"));
        }
        return issues.ToArray();
    }
}
