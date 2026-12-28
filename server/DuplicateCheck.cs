namespace Arkiver;

public sealed record DuplicateCheck(string? Project, string? Phase, string? Digest, string? MessageIdHash);

public sealed partial class Archive
{
    static bool Sha256(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    // An exact match can be committed without another EML. A miss is deliberately
    // stateless. The normal upload path parses and hashes its own bytes again.
    public async Task<Outcome?> CheckDuplicate(Guid actor, Guid id, DuplicateCheck check, CancellationToken ct)
    {
        if (id == Guid.Empty || check.Phase == null || !Sha256(check.Digest) ||
            (check.MessageIdHash != null && !Sha256(check.MessageIdHash)))
            throw new ArchiveProblem(400, "invalid_check");

        var code = ProjectCatalog.Normalize(check.Project);
        var digest = check.Digest!.ToUpperInvariant();
        var key = check.MessageIdHash == null ? "sha:" + digest : "id:" + check.MessageIdHash.ToUpperInvariant();
        return await Answer(actor, async proof =>
        {
            catalog.Destination(actor, code, check.Phase);
            var existing = ledger.Get(id);
            if (existing != null)
            {
                if (existing.Actor != actor) throw ArchiveProblem.Missing();
                if (existing.Project != code || existing.Requested != check.Phase) throw ArchiveProblem.Conflict();
                existing = await Settled(existing);
                EnsureComplete(existing);
                if (existing.Digest != digest)
                {
                    // Hashes cannot show whether this is the export that was accepted as a
                    // duplicate of another copy. Ask for the bytes.
                    if (existing.State == "duplicate" && existing.Key == key) return (Outcome?)null;
                    throw ArchiveProblem.Conflict();
                }
                return await Verified(actor, existing, proof);
            }

            // The same Message-ID with other bytes may be another mailbox's copy of the
            // archived message. Only the upload itself can be compared with it.
            var prior = await Original(code, key, digest);
            if (prior == null || prior.Digest != digest) return null;
            return await ConfirmDuplicate(actor, id, check.Phase, prior, insert: true, proof: proof);
        }, ct);
    }

    // `otherExport` is an upload with the Message-ID of `prior` but other bytes.
    async Task<Outcome> ConfirmDuplicate(Guid actor, Guid id, string phase, Receipt prior, bool insert,
        string? otherExport = null, CancellationToken ct = default, Proof? proof = null)
    {
        if (!settings.Allows(actor, prior.Project, prior.Phase)) throw ArchiveProblem.Missing();
        var verified = await Verified(actor, prior, proof);
        if (otherExport != null)
        {
            if (!await SameMessage(actor, prior, otherExport, ct)) throw ArchiveProblem.Conflict();
            log.LogInformation("Archive {Id} is another export of {Prior}", id, prior.Id);
        }
        ledger.Record(prior with { Id = id, Actor = actor, Requested = phase, State = "duplicate" }, insert);
        return verified with { Id = id, State = "duplicate" };
    }

    // Two mailboxes hold one message with different delivery headers. The archived file
    // already is that message when everything else is identical.
    async Task<bool> SameMessage(Guid actor, Receipt archived, string upload, CancellationToken ct)
    {
        var path = catalog.CheckedPath(actor, archived.Project, archived.Phase, archived.Relative);
        await using var stored = File.OpenRead(path);
        await using var received = File.OpenRead(upload);
        var identity = await MessageFile.IdentityAsync(stored, ct);
        return identity != null && identity == await MessageFile.IdentityAsync(received, ct);
    }
}
