using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Arkiver.Pilot;

public sealed record BackupIssue(string Code, Guid? Id);

public sealed class BackupReport
{
    public string Scope => "offline_copy";
    public DateTimeOffset CheckedUtc { get; } = DateTimeOffset.UtcNow;
    public bool Passed => Completed && Originals > 0 && VerifiedFiles == Originals && IssueCount == 0;
    public bool Completed { get; internal set; }
    public string? LedgerSha256 { get; internal set; }
    public bool? ReferenceMatched { get; internal set; }
    public int Originals { get; internal set; }
    public int Duplicates { get; internal set; }
    public int FailedUploads { get; internal set; }
    public int Moves { get; internal set; }
    public int VerifiedFiles { get; internal set; }
    public int Untracked { get; internal set; }
    public int IssueCount { get; private set; }
    public Dictionary<string, int> Counts { get; } = [];
    public List<BackupIssue> Examples { get; } = [];

    internal void Flag(string code, Guid? id = null)
    {
        Counts[code] = Counts.GetValueOrDefault(code) + 1;
        IssueCount++;
        if (Examples.Count < 50) Examples.Add(new(code, id));
    }
}

public static class BackupAudit
{
    // No Ledger constructor: even opening it for recovery creates files and updates schema.
    public static BackupReport Read(string projects, string ledger, string? expectedSha256 = null)
    {
        var report = new BackupReport();
        try
        {
            var root = LocalFiles.Folder(projects);
            var data = LocalFiles.Folder(ledger);
            if (Inside(root, data) || Inside(data, root)) throw new InvalidDataException();
            using var guard = Guard(Path.Combine(data, "instance.lock"));
            var path = Path.Combine(data, "arkiver.sqlite");
            if (!Standalone(path, report)) return report;

            using var snapshot = LocalFiles.Open(path, long.MaxValue);
            Span<byte> header = stackalloc byte[20];
            if (snapshot.Read(header) != header.Length || !header[..16].SequenceEqual("SQLite format 3\0"u8))
            {
                report.Flag("invalid_database");
                return report;
            }
            // Reject WAL mode even if the sidecars were omitted. SQLite can create -shm on open.
            if (header[18] != 1 || header[19] != 1)
            {
                report.Flag("unsupported_journal");
                return report;
            }
            snapshot.Position = 0;
            report.LedgerSha256 = Convert.ToHexString(SHA256.HashData(snapshot));
            if (expectedSha256 != null)
            {
                report.ReferenceMatched = report.LedgerSha256.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase);
                if (report.ReferenceMatched == false)
                {
                    report.Flag("reference_mismatch");
                    return report;
                }
            }

            using var db = new SqliteConnection(new SqliteConnectionStringBuilder {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
            }.ToString());
            db.Open();
            using var check = db.CreateCommand();
            check.CommandText = """
                PRAGMA query_only=ON;
                PRAGMA trusted_schema=OFF;
                PRAGMA temp_store=MEMORY;
                """;
            check.ExecuteNonQuery();
            check.CommandText = "PRAGMA integrity_check(1)";
            if (!Equals(check.ExecuteScalar(), "ok"))
            {
                report.Flag("invalid_database");
                return report;
            }
            var reader = new BackupLedger(report, Phases(db));
            Scan(root, reader.Phases, reader.Read(db), report);
            using var after = LocalFiles.Open(path, long.MaxValue);
            if (Convert.ToHexString(SHA256.HashData(after)) != report.LedgerSha256 || !Standalone(path, report))
                report.Flag("database_changed");
            else report.Completed = true;
        }
        catch (Exception e) when (e is SqliteException or FormatException or InvalidCastException or InvalidOperationException)
        {
            report.Flag("invalid_database");
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
        {
            report.Flag("unsafe_or_unreadable_copy");
        }
        return report;
    }

    // A ledger from 0.9.0 names its phase folders. An older one only knows the standard three.
    static Phase[] Phases(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='phases'";
        if ((long)cmd.ExecuteScalar()! == 0) return ProjectCatalog.StandardPhases;
        cmd.CommandText = "SELECT id,name FROM phases ORDER BY rowid";
        using var row = cmd.ExecuteReader();
        var phases = new List<Phase>();
        while (row.Read()) phases.Add(new(row.GetString(0), row.GetString(1)));
        return phases.ToArray();
    }

    static bool Inside(string path, string parent) =>
        path.Equals(parent, StringComparison.OrdinalIgnoreCase) || path.StartsWith(
            Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    static FileStream? Guard(string path)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        }
        catch (FileNotFoundException) { return null; }
    }

    static bool Standalone(string path, BackupReport report)
    {
        foreach (var suffix in new[] { "-journal", "-wal", "-shm" })
        {
            try { File.GetAttributes(path + suffix); }
            catch (FileNotFoundException) { continue; }
            report.Flag("journal_present");
            return false;
        }
        return true;
    }

    // Only enumerate the known phase folders. Database paths are lookup keys, never inputs to Open.
    static void Scan(string root, Phase[] phases, Dictionary<string, Receipt> remaining, BackupReport report)
    {
        HashSet<string> seen = [];
        foreach (var project in new DirectoryInfo(root).EnumerateFileSystemInfos())
        {
            var code = ProjectCatalog.DirectoryCode(project.Name);
            if (code == null) continue;
            if (project.Attributes.HasFlag(FileAttributes.ReparsePoint)) { report.Flag("unsafe_entry"); continue; }
            if (project is not DirectoryInfo folder) continue;
            if (!seen.Add(code)) report.Flag("ambiguous_project");
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                var phase = phases.FirstOrDefault(p => p.Name == entry.Name);
                if (phase == null) continue;
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || entry is not DirectoryInfo directory)
                {
                    report.Flag("unsafe_entry");
                    continue;
                }
                foreach (var file in directory.EnumerateFileSystemInfos())
                {
                    if (file.Name.StartsWith(".arkiver-", StringComparison.OrdinalIgnoreCase) &&
                        file.Extension.Equals(".part", StringComparison.OrdinalIgnoreCase)) report.Flag("unfinished_file");
                    if (!file.Extension.Equals(".eml", StringComparison.OrdinalIgnoreCase)) continue;
                    if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file is not FileInfo)
                    {
                        report.Flag("unsafe_entry");
                        continue;
                    }
                    if (!remaining.Remove(BackupLedger.Place(code, phase.Id, file.Name), out var receipt))
                    {
                        report.Untracked++;
                        report.Flag("untracked_eml");
                        continue;
                    }
                    try
                    {
                        using var stream = LocalFiles.Open(file.FullName, 104857600);
                        if (Convert.ToHexString(SHA256.HashData(stream)) != receipt.Digest)
                            report.Flag("hash_mismatch", receipt.Id);
                        else report.VerifiedFiles++;
                    }
                    catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        report.Flag("unreadable_eml", receipt.Id);
                    }
                }
            }
        }
        foreach (var receipt in remaining.Values) report.Flag("missing_eml", receipt.Id);
    }
}
