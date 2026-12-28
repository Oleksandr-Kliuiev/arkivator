using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Arkiver;

public sealed record BackupResult(string File, string Sha256, long Bytes, long Operations, long Moves, DateTimeOffset TakenUtc);

// Local console only. A consistent copy of the ledger while the service keeps running.
// Take it before copying the project files: every receipt in it then has its file. A mail
// saved after it is reported as untracked by the check of the copy, never as lost.
public static class LocalBackup
{
    // `wait`: seconds to let a write of the service finish before giving up.
    public static BackupResult Write(Settings settings, string directory, int wait = 30)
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

        // Under a name of its own until it is complete and checked.
        Directory.CreateDirectory(directory);
        var copy = Path.Combine(directory, "arkiver.sqlite");
        var unfinished = copy + ".unfinished";
        try
        {
            var (operations, moves) = Copy(source, unfinished, wait);
            File.Move(unfinished, copy);
            using var stream = File.OpenRead(copy);
            return new(copy, Convert.ToHexString(SHA256.HashData(stream)), stream.Length, operations, moves, DateTimeOffset.UtcNow);
        }
        catch
        {
            try
            {
                File.Delete(unfinished);
                Directory.Delete(directory); // Ours and empty. Anything else in it stops this.
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    static (long Operations, long Moves) Copy(string source, string copy, int wait)
    {
        long operations, moves;
        using (var from = Connect(source, SqliteOpenMode.ReadOnly, wait))
        using (var to = Connect(copy, SqliteOpenMode.ReadWriteCreate, wait))
        {
            // The copying itself does not wait for a writer: it fails at once with "database is
            // locked". An ordinary read does wait, and the lock it takes covers the copying.
            using var reading = from.BeginTransaction(deferred: true);
            using (var first = from.CreateCommand())
            {
                first.Transaction = reading;
                first.CommandText = "SELECT COUNT(*) FROM operations";
                first.ExecuteScalar();
            }
            from.BackupDatabase(to);
            reading.Rollback(); // The service may write again while the copy is checked.
            using var check = to.CreateCommand();
            check.CommandText = "PRAGMA integrity_check(1)";
            if (check.ExecuteScalar() as string != "ok") throw new InvalidDataException("The copy is damaged.");
            check.CommandText = "SELECT COUNT(*) FROM operations";
            operations = (long)check.ExecuteScalar()!;
            check.CommandText = "SELECT COUNT(*) FROM archive_moves";
            moves = (long)check.ExecuteScalar()!;
        }
        return (operations, moves);
    }

    static SqliteConnection Connect(string path, SqliteOpenMode mode, int wait)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = wait
        }.ToString());
        db.Open();
        return db;
    }
}
