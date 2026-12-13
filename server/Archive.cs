using System.Security.Cryptography;

namespace Arkiver;

public sealed record Outcome(Guid Id, string State, string Path, string FolderPath, string PhaseName, bool IsNetworkPath,
    bool CanMove = false);

public sealed partial class Archive(Settings settings, ProjectCatalog catalog, Ledger ledger, ILogger<Archive> log)
{
    // Uploads run concurrently. A single owner of the ledger serializes the final rename.
    private readonly SemaphoreSlim commit = new(1, 1);
    readonly SpaceBudget space = new(settings);

    public async Task<Outcome> Save(Guid actor, Guid id, string? number, string phase, Stream data, CancellationToken ct, long? size = null)
    {
        if (id == Guid.Empty) throw new ArchiveProblem(400, "invalid_id");
        var code = ProjectCatalog.Normalize(number);
        var directory = catalog.Destination(actor, code, phase);
        var partId = Guid.NewGuid();
        var temp = Path.Combine(directory, $".arkiver-{partId:N}.part");
        var part = new Part(partId, actor, code, phase, Path.GetRelativePath(settings.ProjectRoot, temp));
        using var capacity = space.Reserve(directory, size);
        var created = false;
        var partHandled = false;
        var attempt = await Begin(actor, id, code, phase, part, ct);
        try
        {
            MessageFile mail;
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 65536, FileOptions.Asynchronous))
            {
                created = true;
                var digest = await MessageFile.CopyAsync(data, file, settings.MaxBytes, ct);
                file.Flush(flushToDisk: true);
                mail = await MessageFile.ReadAsync(file, digest, id, ct);
            }
            await commit.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                catalog.CheckedPath(actor, code, phase, part.Relative);
                var replay = ledger.Get(id);
                if (attempt == null)
                {
                    if (replay == null) throw ArchiveProblem.Review();
                    if (replay.Actor != actor || replay.Project != code || replay.Requested != phase ||
                        replay.Key != mail.Key || replay.Digest != mail.Digest)
                        throw ArchiveProblem.Conflict();
                    return await Verified(actor, replay);
                }
                var prior = ledger.Match(code, mail.Key, mail.Digest);
                if (prior != null)
                {
                    return await ConfirmDuplicate(actor, id, phase, mail.Digest, prior, insert: false);
                }
                var final = Path.Combine(directory, mail.Name);
                var entry = new Receipt(id, actor, code, phase, phase, mail.Key, mail.Digest,
                    Path.GetRelativePath(settings.ProjectRoot, final), "pending");
                ledger.Record(entry, false);
                try
                {
                    catalog.CheckedPath(actor, code, phase, entry.Relative);
                    File.Move(temp, final, overwrite: false);
                    await CheckFile(actor, entry);
                    ledger.Confirm(entry with { State = "ready" }, part.Id);
                    partHandled = true;
                    return Confirmed(actor, entry with { State = "ready" });
                }
                catch
                {
                    await RecoverOne(entry);
                    throw;
                }
            }
            finally { commit.Release(); }
        }
        catch
        {
            // A full volume may not even have room for SQLite's rollback journal.
            // Release the partial upload first so the failure can be recorded now.
            if (created && !partHandled)
            {
                Cleanup(part);
                partHandled = true;
            }
            // A reserved final filename must be reconciled separately. Only an unfinished
            // upload (no rename attempted) is safe to mark as failed.
            if (attempt != null && ledger.Get(id)?.State == "receiving")
                ledger.Record(attempt with { State = "failed" }, false);
            throw;
        }
        finally
        {
            if (!partHandled)
            {
                if (created) Cleanup(part);
                else ledger.Forget(part.Id); // CreateNew failed. Never delete an existing file.
            }
        }
    }

    // Reserve the user-visible operation before consuming the first byte. File upload
    // does not hold the commit lock, so status checks remain possible during transfer.
    async Task<Receipt?> Begin(Guid actor, Guid id, string code, string phase, Part part, CancellationToken ct)
    {
        await commit.WaitAsync(ct);
        try
        {
            var existing = ledger.Get(id);
            if (existing != null)
            {
                if (existing.Actor != actor) throw ArchiveProblem.Missing();
                if (existing.Project != code || existing.Requested != phase) throw ArchiveProblem.Conflict();
                EnsureComplete(existing);
                ledger.Track(part);
                return null; // Existing success. Verify the bytes on a replay.
            }
            var attempt = new Receipt(id, actor, code, phase, phase, "", "", "", "receiving");
            ledger.Reserve(attempt, part);
            return attempt;
        }
        finally { commit.Release(); }
    }

    static void EnsureComplete(Receipt receipt)
    {
        // Non-2xx responses prevent old panels from showing an unconfirmed save as successful.
        if (receipt.State is "receiving" or "failed") throw new ArchiveProblem(409, receipt.State);
        if (receipt.State is not ("ready" or "duplicate")) throw ArchiveProblem.Review();
    }

    public async Task<Outcome> Status(Guid actor, Guid id)
    {
        await commit.WaitAsync();
        try
        {
            var receipt = ledger.Get(id);
            if (receipt == null || receipt.Actor != actor) throw ArchiveProblem.Missing();
            return await Verified(actor, receipt);
        }
        finally { commit.Release(); }
    }

    async Task<Outcome> Verified(Guid actor, Receipt receipt)
    {
        if (!settings.Allows(actor, receipt.Project, receipt.Phase)) throw ArchiveProblem.Missing();
        EnsureComplete(receipt);
        if (ledger.MoveBlocked(receipt.Project, receipt.Digest)) throw ArchiveProblem.Review();
        await CheckFile(actor, receipt);
        return Confirmed(actor, receipt);
    }

    Outcome Confirmed(Guid actor, Receipt receipt)
    {
        // Relative was re-resolved and checked. Never return the server's local drive.
        var folder = Path.GetDirectoryName(receipt.Relative)!.Replace('/', '\\');
        var phase = ProjectCatalog.Phases.Single(p => p.Id == receipt.Phase).Name;
        var network = settings.NetworkRoot;
        return new(receipt.Id, receipt.State, receipt.Relative,
            network == null ? folder : network + "\\" + folder, phase, network != null,
            settings.CanMove(actor, receipt.Project));
    }

    async Task CheckFile(Guid actor, Receipt r)
    {
        var path = catalog.CheckedPath(actor, r.Project, r.Phase, r.Relative);
        if (!path.EndsWith(".eml", StringComparison.Ordinal) || !File.Exists(path) ||
            File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw ArchiveProblem.Review();
        await using var stream = File.OpenRead(path);
        if (stream.Length > settings.MaxBytes ||
            Convert.ToHexString(await SHA256.HashDataAsync(stream)) != r.Digest)
            throw ArchiveProblem.Review();
    }

    public async Task Recover()
    {
        foreach (var move in ledger.PendingMoves()) await ReconcileMove(move);
        foreach (var receipt in ledger.Receiving())
            ledger.Record(receipt with { State = "failed" }, false);
        foreach (var receipt in ledger.Pending()) await RecoverOne(receipt);
        foreach (var part in ledger.Unfinished()) Cleanup(part);
    }

    async Task RecoverOne(Receipt receipt)
    {
        var state = "ready";
        try { await CheckFile(receipt.Actor, receipt); }
        catch (Exception ex) when (ex is ArchiveProblem or IOException or UnauthorizedAccessException)
        {
            state = "review";
            log.LogWarning("Manual review required for {Id}", receipt.Id);
        }
        ledger.Record(receipt with { State = state }, false);
    }

    void Cleanup(Part part)
    {
        try
        {
            var temp = catalog.CheckedTemporary(part);
            if (Path.GetFileName(temp) != $".arkiver-{part.Id:N}.part") throw ArchiveProblem.Review();
            if (File.Exists(temp))
            {
                if (File.GetAttributes(temp).HasFlag(FileAttributes.ReparsePoint)) throw ArchiveProblem.Review();
                File.Delete(temp);
            }
            ledger.Forget(part.Id);
        }
        catch (Exception ex) when (ex is ArchiveProblem or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            log.LogWarning("Could not clean temporary upload {PartId}", part.Id);
        }
    }
}
