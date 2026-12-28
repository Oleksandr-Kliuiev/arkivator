using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arkiver;

public sealed record ReviewItem(Guid Id, string Project, string Phase, string Finding, string File);
public sealed record ReviewMove(Guid Id, Guid OperationId, string Project, string From, string To, string Finding);
public sealed record ReviewReport(ReviewItem[] Operations, ReviewMove[] Moves);
public sealed record ReleaseResult(Guid Id, string State, bool Released);

// Local console only. Unlike --diagnose, the listing names archived files, and a file
// name holds the sender and subject: the output stays with IT.
public static class LocalReview
{
    // Takes no instance lock and creates nothing, so IT can look while the service runs.
    public static async Task<ReviewReport> Read(Settings settings)
    {
        RequireLedger(settings);
        var (operations, moves) = Ledger.Unresolved(settings.LedgerDirectory);
        var catalog = new ProjectCatalog(settings);
        var items = new List<ReviewItem>();
        foreach (var receipt in operations)
        {
            var finding = await Look(() => Archive.Examine(catalog, receipt, settings.MaxBytes));
            items.Add(new(receipt.Id, receipt.Project, receipt.Phase, finding, receipt.Relative));
        }
        var moved = new List<ReviewMove>();
        foreach (var m in moves)
            moved.Add(new(m.Id, m.OperationId, m.Project, m.SourcePhase, m.TargetPhase,
                await Look(() => Archive.ExamineMove(catalog, m, settings.MaxBytes))));
        return new(items.ToArray(), moved.ToArray());
    }

    static async Task<string> Look(Func<Task<string>> examine)
    {
        try { return await examine(); }
        catch (ArchiveProblem) { return "folder"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "unreadable"; }
    }

    // The ledger has one owner. Opening it fails while the service holds the instance lock.
    public static async Task<ReleaseResult> Release(Settings settings, Guid id)
    {
        RequireLedger(settings);
        using var ledger = new Ledger(settings);
        var archive = new Archive(settings, new ProjectCatalog(settings), ledger, NullLogger<Archive>.Instance);
        try
        {
            var (receipt, released) = await archive.Release(id);
            return new(id, receipt.State, released);
        }
        catch (ArchiveProblem e) when (e.Code == "not_found") { return new(id, "unknown", false); }
    }

    // Opening a ledger creates one. A console command must never do that in a wrong folder.
    static void RequireLedger(Settings settings)
    {
        Ledger.CheckFiles(settings.LedgerDirectory);
        if (!File.Exists(Path.Combine(settings.LedgerDirectory, "arkiver.sqlite")))
            throw new InvalidDataException("No ledger in the ledger directory.");
    }
}

public sealed partial class Ledger
{
    internal static (List<Receipt> Operations, List<ArchiveMove> Moves) Unresolved(string directory)
    {
        CheckFiles(directory);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = Path.Combine(directory, "arkiver.sqlite"), Mode = SqliteOpenMode.ReadOnly,
            Pooling = false, DefaultTimeout = 3
        }.ToString());
        db.Open();
        return (Find(db, "state='review' ORDER BY created,id"), Moves(db, "state='review' ORDER BY rowid"));
    }
}
