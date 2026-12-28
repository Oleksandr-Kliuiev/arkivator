using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Arkiver;

public sealed record BackupResult(string File, string Sha256, long Bytes, long Operations, long Moves, DateTimeOffset TakenUtc);

// Local console only. A consistent copy of the ledger while the service keeps running.
// Take it before copying the project files: every receipt in it then has its file. A mail
// saved after it is reported as untracked by the check of the copy, never as lost.
public static class LocalBackup
{
    public static BackupResult Write(Settings settings, string directory)
    {
        if (!Path.IsPathFullyQualified(directory) || directory.StartsWith(@"\\", StringComparison.Ordinal) ||
            Path.Exists(directory) || !Directory.Exists(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(directory))))
            throw new InvalidDataException("Give a new local folder in an existing one.");
        foreach (var taken in new[] { settings.ProjectRoot, settings.LedgerDirectory, Path.Combine(AppContext.BaseDirectory, "wwwroot") })
            if ((Path.GetFullPath(directory) + Path.DirectorySeparatorChar)
                .StartsWith(taken + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Keep backups outside the projects, the ledger and the web root.");
        Ledger.CheckFiles(settings.LedgerDirectory);
        var source = Path.Combine(settings.LedgerDirectory, "arkiver.sqlite");
        if (!File.Exists(source)) throw new InvalidDataException("No ledger in the ledger directory.");

        Directory.CreateDirectory(directory);
        var copy = Path.Combine(directory, "arkiver.sqlite");
        long operations, moves;
        using (var from = Connect(source, SqliteOpenMode.ReadOnly))
        using (var to = Connect(copy, SqliteOpenMode.ReadWriteCreate))
        {
            from.BackupDatabase(to);
            using var check = to.CreateCommand();
            check.CommandText = "PRAGMA integrity_check(1)";
            if (check.ExecuteScalar() as string != "ok") throw new InvalidDataException("The copy is damaged.");
            check.CommandText = "SELECT COUNT(*) FROM operations";
            operations = (long)check.ExecuteScalar()!;
            check.CommandText = "SELECT COUNT(*) FROM archive_moves";
            moves = (long)check.ExecuteScalar()!;
        }
        using var stream = File.OpenRead(copy);
        return new(copy, Convert.ToHexString(SHA256.HashData(stream)), stream.Length, operations, moves, DateTimeOffset.UtcNow);
    }

    static SqliteConnection Connect(string path, SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 5
        }.ToString());
        db.Open();
        return db;
    }
}
