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
        await commit.WaitAsync(ct);
        try
        {
            catalog.Destination(actor, code, check.Phase);
            var existing = ledger.Get(id);
            if (existing != null)
            {
                if (existing.Actor != actor) throw ArchiveProblem.Missing();
                if (existing.Project != code || existing.Requested != check.Phase) throw ArchiveProblem.Conflict();
                EnsureComplete(existing);
                if (existing.Digest != digest) throw ArchiveProblem.Conflict();
                return await Verified(actor, existing);
            }

            var prior = ledger.Match(code, key, digest);
            if (prior == null) return null;
            return await ConfirmDuplicate(actor, id, check.Phase, digest, prior, insert: true);
        }
        finally { commit.Release(); }
    }

    async Task<Outcome> ConfirmDuplicate(Guid actor, Guid id, string phase, string digest, Receipt prior, bool insert)
    {
        if (!settings.Allows(actor, prior.Project, prior.Phase)) throw ArchiveProblem.Missing();
        if (prior.Digest != digest) throw ArchiveProblem.Conflict();
        var verified = await Verified(actor, prior);
        ledger.Record(prior with { Id = id, Actor = actor, Requested = phase, State = "duplicate" }, insert);
        return verified with { Id = id, State = "duplicate" };
    }
}
