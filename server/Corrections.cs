using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Text.Json.Serialization;

namespace Arkiver;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MoveLookup(Guid OperationId);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MoveRequest(Guid OperationId, string From, string To, [property: JsonRequired] Guid Revision);
public sealed record MovePreview(Guid OperationId, string Project, string ProjectName, Phase Current,
    Phase[] Targets, Guid Revision);
public sealed record MoveResult(Guid Id, Guid OperationId, string State, string Project, string From, string To);

public sealed partial class Archive
{
    public Task<MovePreview> PreviewMove(Guid actor, Guid operationId, CancellationToken ct) =>
        Answer(actor, async proof => (await InspectMove(actor, operationId, proof)).Preview, ct);

    // Operators may use a reported receipt ID, but cannot list anyone else's
    // history or retrieve their message, file name or path through this API.
    async Task<(Receipt Receipt, MovePreview Preview)> InspectMove(Guid actor, Guid operationId,
        Proof? proof = null)
    {
        if (!settings.CanMove(actor)) throw new ArchiveProblem(403, "forbidden");
        var r = ledger.Get(operationId);
        if (r == null || !settings.CanMove(actor, r.Project)) throw ArchiveProblem.Missing();
        await Verified(actor, r, proof);
        var original = ledger.Match(r.Project, r.Key, r.Digest);
        if (original is not { State: "ready" } || original.Relative != r.Relative ||
            original.Digest != r.Digest || original.Phase != r.Phase) throw ArchiveProblem.Review();
        var project = catalog.Resolve(actor, r.Project);
        var current = project.Phases.SingleOrDefault(p => p.Id == r.Phase) ?? throw ArchiveProblem.Missing();
        return (r, new(operationId, project.Code, project.Name, current,
            project.Phases.Where(p => p.Id != r.Phase).ToArray(), ledger.LastMove(r.Project, r.Digest)));
    }

    MoveResult VisibleMove(Guid actor, ArchiveMove m)
    {
        if (m.Actor != actor || !settings.CanMove(actor, m.Project) ||
            !settings.Allows(actor, m.Project, m.SourcePhase) || !settings.Allows(actor, m.Project, m.TargetPhase))
            throw ArchiveProblem.Missing();
        return new(m.Id, m.OperationId, m.State, m.Project, m.SourcePhase, m.TargetPhase);
    }

    public MoveResult MoveStatus(Guid actor, Guid id) =>
        VisibleMove(actor, ledger.GetMove(id) ?? throw ArchiveProblem.Missing());

    public async Task<MoveResult> Move(Guid actor, Guid id, MoveRequest request, CancellationToken ct)
    {
        if (id == Guid.Empty || request.OperationId == Guid.Empty || request.From == request.To ||
            string.IsNullOrWhiteSpace(request.From) || string.IsNullOrWhiteSpace(request.To))
            throw new ArchiveProblem(400, "invalid_move");
        await commit.WaitAsync(ct);
        try
        {
            var prior = ledger.GetMove(id);
            if (prior != null)
            {
                var result = VisibleMove(actor, prior);
                if (prior.OperationId != request.OperationId || prior.SourcePhase != request.From ||
                    prior.TargetPhase != request.To || prior.Revision != request.Revision)
                    throw ArchiveProblem.Conflict();
                return result;
            }
            var (r, preview) = await InspectMove(actor, request.OperationId);
            if (request.From != r.Phase || request.Revision != preview.Revision)
                throw new ArchiveProblem(409, "stale_move");
            if (!preview.Targets.Any(p => p.Id == request.To)) throw ArchiveProblem.Missing();

            var source = catalog.CheckedPath(actor, r.Project, r.Phase, r.Relative);
            var folder = catalog.Destination(actor, r.Project, request.To);
            var target = Path.Combine(folder, Path.GetFileName(source));
            if (EntryExists(target)) throw new ArchiveProblem(409, "target_exists");
            CheckMovePermissions(source, folder);
            var move = new ArchiveMove(id, r.Id, actor, r.Project, r.Digest, r.Phase, request.To,
                r.Relative, Path.GetRelativePath(settings.ProjectRoot, target), request.Revision, "pending");
            ct.ThrowIfCancellationRequested();
            // Once the intent is durable, finish independently of the HTTP connection.
            ledger.PrepareMove(move);
            try
            {
                catalog.CheckedPath(actor, r.Project, r.Phase, move.SourcePath);
                catalog.CheckedPath(actor, r.Project, request.To, move.TargetPath);
                if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint)) throw ArchiveProblem.Review();
                await Patiently("move", id, () =>
                {
                    File.Move(source, target, overwrite: false);
                    return Task.CompletedTask;
                }, () => EntryExists(source) && !EntryExists(target));
            }
            catch (Exception e) when (e is ArchiveProblem or IOException or UnauthorizedAccessException)
            {
                log.LogWarning("Rename unconfirmed for move {Id}: {Cause}", id, Fault.Describe(e));
            }
            return VisibleMove(actor, await ReconcileMove(move));
        }
        finally { commit.Release(); }
    }

    static bool EntryExists(string path)
    {
        // File.Exists would also return false on an access error.
        try { File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
    }

    [SupportedOSPlatform("windows")]
    const AccessControlSections CompareRights = AccessControlSections.Owner | AccessControlSections.Group |
        AccessControlSections.Access;

    // Owner, group and every rule in order. Left out is only the mark that says which tool last
    // passed the rules down: it differs between folders whose rights are the same.
    [SupportedOSPlatform("windows")]
    internal static string Rights(FileSystemSecurity security)
    {
        var text = new RawSecurityDescriptor(security.GetSecurityDescriptorSddlForm(CompareRights));
        text.SetFlags(text.ControlFlags & ~(ControlFlags.DiscretionaryAclAutoInherited | ControlFlags.DiscretionaryAclAutoInheritRequired));
        return text.GetSddlForm(CompareRights);
    }

    static void CheckMovePermissions(string source, string folder)
    {
        if (!OperatingSystem.IsWindows()) return;
        // A same-volume NTFS rename can retain the old ACL. Compare it to an
        // empty file created by the same service in the destination phase.
        using var probe = new FileStream(Path.Combine(folder, $".arkiver-acl-{Guid.NewGuid():N}.tmp"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 4096, FileOptions.DeleteOnClose);
        var before = Rights(new FileInfo(source).GetAccessControl(CompareRights));
        var after = Rights(probe.GetAccessControl());
        if (before != after) throw new ArchiveProblem(409, "acl_mismatch");
    }

    async Task<ArchiveMove> ReconcileMove(ArchiveMove move)
    {
        var state = "review";
        try
        {
            var r = ledger.Get(move.OperationId);
            if (r is not { State: "ready" or "duplicate" } || r.Project != move.Project ||
                r.Phase != move.SourcePhase || r.Relative != move.SourcePath || r.Digest != move.Digest ||
                !settings.CanMove(move.Actor, move.Project) || move.SourcePhase == move.TargetPhase ||
                Path.GetFileName(move.SourcePath) != Path.GetFileName(move.TargetPath) ||
                ledger.LastMove(move.Project, move.Digest) != move.Revision) throw ArchiveProblem.Review();
            var source = catalog.CheckedPath(move.Actor, move.Project, move.SourcePhase, move.SourcePath);
            var target = catalog.CheckedPath(move.Actor, move.Project, move.TargetPhase, move.TargetPath);
            var atSource = EntryExists(source);
            if (atSource == EntryExists(target)) throw ArchiveProblem.Review();
            var moved = atSource ? r : r with { Phase = move.TargetPhase, Relative = move.TargetPath };
            await Patiently("check", move.Id, () => CheckFile(move.Actor, moved));
            if (EntryExists(atSource ? target : source)) throw ArchiveProblem.Review();
            state = atSource ? "aborted" : "moved";
        }
        catch (Exception ex) when (ex is ArchiveProblem or IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Manual review required for move {Id}: {Cause}", move.Id, Fault.Describe(ex));
        }
        if (state != move.State) ledger.FinishMove(move, state);
        return move with { State = state };
    }

    // For IT: what the two folders show about a move left for review.
    internal static async Task<string> ExamineMove(ProjectCatalog catalog, ArchiveMove move, long limit)
    {
        string At(string phase, string relative) => catalog.CheckedArchived(new Receipt(
            move.OperationId, move.Actor, move.Project, phase, phase, "", move.Digest, relative, ""));
        var source = At(move.SourcePhase, move.SourcePath);
        var target = At(move.TargetPhase, move.TargetPath);
        var (atSource, atTarget) = (EntryExists(source), EntryExists(target));
        if (atSource == atTarget) return atSource ? "both" : "neither";
        if (!await Intact(atSource ? source : target, move.Digest, limit)) return "changed";
        return atSource ? "source" : "target";
    }
}
