using System.Runtime.ExceptionServices;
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
                    // Another export accepted as a duplicate keeps the digest of the archived file.
                    var otherBytes = replay.Digest != mail.Digest;
                    if (replay.Actor != actor || replay.Project != code || replay.Requested != phase ||
                        replay.Key != mail.Key || (otherBytes && replay.State != "duplicate"))
                        throw ArchiveProblem.Conflict();
                    var known = await Verified(actor, replay);
                    if (otherBytes && !await SameMessage(actor, replay, temp, ct)) throw ArchiveProblem.Conflict();
                    return known;
                }
                var prior = await Original(code, mail.Key, mail.Digest);
                if (prior != null)
                {
                    return await ConfirmDuplicate(actor, id, phase, prior, insert: false,
                        prior.Digest == mail.Digest ? null : temp, ct);
                }
                var final = Path.Combine(directory, mail.Name);
                var entry = new Receipt(id, actor, code, phase, phase, mail.Key, mail.Digest,
                    Path.GetRelativePath(settings.ProjectRoot, final), "pending");
                ledger.Record(entry, false);
                try
                {
                    catalog.CheckedPath(actor, code, phase, entry.Relative);
                    await Patiently("rename", id, () =>
                    {
                        File.Move(temp, final, overwrite: false);
                        return Task.CompletedTask;
                    }, () => EntryExists(temp) && !EntryExists(final));
                    await Patiently("check", id, () => CheckFile(actor, entry));
                    ledger.Confirm(entry with { State = "ready" }, part.Id);
                    partHandled = true;
                    return Confirmed(actor, entry with { State = "ready" });
                }
                catch (Exception e)
                {
                    // This request still fails. A status check returns what the folder showed.
                    await Reconcile(entry, e);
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
            // A reserved final filename was reconciled above. Here only an unfinished
            // upload (no rename attempted) is marked as failed.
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
                EnsureComplete(await Settled(existing));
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

    public Task<Outcome> Status(Guid actor, Guid id, CancellationToken ct = default) =>
        Answer(actor, async proof =>
        {
            var receipt = ledger.Get(id);
            if (receipt == null || receipt.Actor != actor) throw ArchiveProblem.Missing();
            return await Verified(actor, await Settled(receipt), proof);
        }, ct);

    // An answer about an archived file rests on its digest. Reading a large file under the
    // commit lock would hold up everyone else's save, so it is read outside, and the answer
    // is decided again under the lock. It stands only if it rests on the same ledger row.
    sealed class Proof
    {
        public Receipt? Checked;
        public ExceptionDispatchInfo? Failure;
        public bool Locked; // The row kept changing: read the file under the lock after all.
    }

    sealed class Unproven(Receipt receipt) : Exception
    {
        public Receipt Receipt { get; } = receipt;
    }

    // Tests pause a reader here to show that others can still save.
    internal Func<Task>? BeforeRead;

    async Task<T> Answer<T>(Guid actor, Func<Proof, Task<T>> decide, CancellationToken ct)
    {
        var proof = new Proof();
        for (var attempt = 1; ; attempt++)
        {
            Receipt wanted;
            await commit.WaitAsync(ct);
            try { return await decide(proof); }
            catch (Unproven missing) { wanted = missing.Receipt; }
            finally { commit.Release(); }

            if (BeforeRead != null) await BeforeRead();
            proof.Checked = wanted;
            proof.Failure = null;
            proof.Locked = attempt == 3;
            try { await CheckFile(actor, wanted); }
            catch (Exception e) when (e is ArchiveProblem or IOException or UnauthorizedAccessException)
            {
                // A move may have renamed the file meanwhile. Then the row differs as well.
                proof.Failure = ExceptionDispatchInfo.Capture(e);
            }
        }
    }

    async Task<Outcome> Verified(Guid actor, Receipt receipt, Proof? proof = null)
    {
        if (!settings.Allows(actor, receipt.Project, receipt.Phase)) throw ArchiveProblem.Missing();
        EnsureComplete(receipt);
        if (ledger.MoveBlocked(receipt.Project, receipt.Digest)) throw ArchiveProblem.Review();
        if (proof != null && proof.Checked == receipt) proof.Failure?.Throw();
        else if (proof is { Locked: false }) throw new Unproven(receipt);
        else await CheckFile(actor, receipt);
        return Confirmed(actor, receipt);
    }

    Outcome Confirmed(Guid actor, Receipt receipt)
    {
        // Where the file is now: the project folder may have another name than when it was
        // saved. Never return the server's local drive.
        var file = catalog.CheckedPath(actor, receipt.Project, receipt.Phase, receipt.Relative);
        var relative = Path.GetRelativePath(settings.ProjectRoot, file);
        var folder = Path.GetDirectoryName(relative)!.Replace('/', '\\');
        var phase = Path.GetFileName(Path.GetDirectoryName(file))!;
        var network = settings.NetworkRoot;
        return new(receipt.Id, receipt.State, relative,
            network == null ? folder : network + "\\" + folder, phase, network != null,
            settings.CanMove(actor, receipt.Project));
    }

    async Task CheckFile(Guid actor, Receipt r)
    {
        var path = catalog.CheckedPath(actor, r.Project, r.Phase, r.Relative);
        if (!path.EndsWith(".eml", StringComparison.Ordinal) || !File.Exists(path) ||
            !await Intact(path, r.Digest, settings.MaxBytes))
            throw ArchiveProblem.Review();
    }

    static async Task<bool> Intact(string path, string digest, long limit)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return false;
        // Read outside the commit lock at times: a move must still be able to rename the file.
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return stream.Length <= limit && Convert.ToHexString(await SHA256.HashDataAsync(stream)) == digest;
    }

    // What the folder shows on a reserved name. "absent": never created. "intact": a file
    // with the recorded digest. "changed": other content. Shared with the console listing.
    internal static async Task<string> Examine(ProjectCatalog catalog, Receipt receipt, long limit)
    {
        var path = catalog.CheckedArchived(receipt);
        if (!EntryExists(path)) return "absent";
        return await Intact(path, receipt.Digest, limit) ? "intact" : "changed";
    }

    // Antivirus and indexers open a new file for a moment. Retry sharing and access
    // errors for about a second before deciding. The commit lock is held meanwhile.
    static readonly int[] Pauses = [50, 150, 300, 500];

    async Task Patiently(string step, Guid id, Func<Task> action, Func<bool>? worthIt = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await action();
                return;
            }
            catch (Exception e) when (attempt < Pauses.Length && Transient(e) && (worthIt == null || Holds(worthIt)))
            {
                log.LogWarning("Retrying {Step} for {Id}: {Cause}", step, id, Fault.Describe(e));
                await Task.Delay(Pauses[attempt]);
            }
        }
    }

    static bool Transient(Exception e) => e is IOException or UnauthorizedAccessException &&
        e is not (FileNotFoundException or DirectoryNotFoundException or PathTooLongException or DriveNotFoundException);

    static bool Holds(Func<bool> condition)
    {
        try { return condition(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public async Task Recover()
    {
        // Moves left for review are looked at again: IT may have put the file right.
        foreach (var move in ledger.PendingMoves().Concat(ledger.MovesInReview())) await ReconcileMove(move);
        foreach (var receipt in ledger.Receiving())
            ledger.Record(receipt with { State = "failed" }, false);
        foreach (var receipt in ledger.Pending().Concat(ledger.InReview())) await Reconcile(receipt);
        foreach (var part in ledger.Unfinished()) Cleanup(part);
    }

    // Once a name is reserved, only the folder can say what became of it. A name that was
    // never created is a failed upload and may be sent again. A file with the recorded
    // digest is archived. Anything else on that name needs a person.
    async Task<Receipt> Reconcile(Receipt receipt, Exception? cause = null)
    {
        var (state, finding) = ("review", "unverified");
        try
        {
            await Patiently("check", receipt.Id, async () =>
                finding = await Examine(catalog, receipt, settings.MaxBytes));
            state = finding switch { "absent" => "failed", "intact" => "ready", _ => "review" };
        }
        catch (Exception e) when (e is ArchiveProblem or IOException or UnauthorizedAccessException)
        {
            finding = Fault.Describe(e);
        }
        if (state == receipt.State && cause == null) return receipt;
        // A failed upload names no file, whichever step it stopped at.
        var settled = state == "failed"
            ? receipt with { Phase = receipt.Requested, Key = "", Digest = "", Relative = "", State = state }
            : receipt with { State = state };
        if (state != receipt.State) ledger.Record(settled, false);
        var reason = cause == null ? "rechecked" : Fault.Describe(cause);
        if (state == "review")
            log.LogWarning("Manual review required for {Id} ({Finding}): {Cause}", receipt.Id, finding, reason);
        else
            log.LogWarning("Archive {Id} settled as {State} ({Finding}): {Cause}", receipt.Id, state, finding, reason);
        return settled;
    }

    // An operation left for review is looked at again whenever it is used: the file may
    // have become readable, or its name may turn out never to have been created.
    async Task<Receipt> Settled(Receipt receipt) =>
        receipt.State == "review" ? await Reconcile(receipt) : receipt;

    // An original that was never created or was released no longer blocks a new upload.
    async Task<Receipt?> Original(string code, string key, string digest)
    {
        var prior = ledger.Match(code, key, digest);
        if (prior == null) return null;
        prior = await Settled(prior);
        return prior.State == "failed" ? null : prior;
    }

    // Local console only, while the service is stopped. Give up a reserved name so the
    // message can be archived again. A file on that name is left untouched for IT.
    public async Task<(Receipt Receipt, bool Released)> Release(Guid id)
    {
        var receipt = await Settled(ledger.Get(id) ?? throw ArchiveProblem.Missing());
        if (receipt.State != "review") return (receipt, false);
        var released = receipt with { Phase = receipt.Requested, Key = "", Digest = "", Relative = "", State = "failed" };
        ledger.Release(released);
        return (released, true);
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
            log.LogWarning("Could not clean temporary upload {PartId}: {Cause}", part.Id, Fault.Describe(ex));
        }
    }
}
