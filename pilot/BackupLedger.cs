using Microsoft.Data.Sqlite;

namespace Arkiver.Pilot;

// Replay confirmation and move events in commit order. The current phase on a receipt
// can legitimately differ from its initial confirmation, including for another user's duplicate.
internal sealed class BackupLedger(BackupReport report)
{
    readonly Dictionary<Guid, Receipt> receipts = [];
    readonly Dictionary<(string Project, string Digest), Receipt> files = [];
    readonly HashSet<Guid> confirmed = [];
    readonly HashSet<Guid> receiving = [], pendingUpload = [], reviewed = [];
    readonly Dictionary<Guid, (string Phase, Guid Revision)> location = [];
    readonly Queue<ArchiveMove> planned = [];
    readonly Dictionary<Guid, ArchiveMove> moving = [];

    public Dictionary<string, Receipt> Read(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id FROM parts";
        using (var row = cmd.ExecuteReader())
            while (row.Read()) report.Flag("unfinished_part", Id(row, 0));

        cmd.CommandText = """
            SELECT id, actor, project, requested, phase, mail_key, digest, relative, state FROM operations
            """;
        using (var row = cmd.ExecuteReader())
            while (row.Read())
                Add(new(Id(row, 0), Id(row, 1), row.GetString(2), row.GetString(3), row.GetString(4),
                    row.GetString(5), row.GetString(6), Relative(row, 7), row.GetString(8)));

        cmd.CommandText = """
            SELECT id, operation, actor, project, digest, source_phase, target_phase, source_path, target_path,
                   revision, state, finished FROM archive_moves ORDER BY rowid
            """;
        using (var row = cmd.ExecuteReader())
            while (row.Read())
            {
                var move = new ArchiveMove(Id(row, 0), Id(row, 1), Id(row, 2), row.GetString(3), row.GetString(4),
                    row.GetString(5), row.GetString(6), Relative(row, 7), Relative(row, 8), Id(row, 9), row.GetString(10));
                if (move.State is not ("moved" or "aborted") || row.IsDBNull(11)) report.Flag("unresolved_move", move.Id);
                if (move.State == "moved") report.Moves++;
                planned.Enqueue(move);
            }

        cmd.CommandText = "SELECT operation, actor, project, phase, outcome FROM audit ORDER BY rowid";
        using (var row = cmd.ExecuteReader())
            while (row.Read())
                if (!Event(Id(row, 0), Id(row, 1), row.GetString(2), row.GetString(3), row.GetString(4)))
                    report.Flag("invalid_event", Id(row, 0));

        foreach (var move in planned.Concat(moving.Values)) report.Flag("missing_move_event", move.Id);
        var paths = new Dictionary<string, Receipt>(StringComparer.Ordinal);
        foreach (var r in receipts.Values)
        {
            if (!confirmed.Contains(r.Id)) report.Flag("missing_confirmation", r.Id);
            if (r.State == "failed") continue;
            if (!files.TryGetValue((r.Project, r.Digest), out var source) || source.Key != r.Key ||
                source.Phase != r.Phase || source.Relative != r.Relative)
                report.Flag("inconsistent_receipt", r.Id);
            if (r.State != "ready") continue;
            if (!location.TryGetValue(r.Id, out var last) || last.Phase != r.Phase) report.Flag("wrong_phase", r.Id);
            if (!paths.TryAdd(r.Relative, r)) report.Flag("path_collision", r.Id);
        }
        if (report.Originals == 0) report.Flag("empty_archive");
        return paths;
    }

    static Guid Id(SqliteDataReader row, int i) => Guid.ParseExact(row.GetString(i), "D");
    static string Relative(SqliteDataReader row, int i) => row.GetString(i).Replace('\\', '/');
    static string? Folder(string phase) => ProjectCatalog.Phases.FirstOrDefault(p => p.Id == phase)?.Name;
    static bool Hash(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitUpper);

    void Add(Receipt r)
    {
        if (!receipts.TryAdd(r.Id, r) || r.Id == Guid.Empty || r.Actor == Guid.Empty ||
            !ProjectCatalog.IsCode(r.Project) || Folder(r.Requested) == null || Folder(r.Phase) == null)
            report.Flag("invalid_operation", r.Id);
        switch (r.State)
        {
            case "failed":
                report.FailedUploads++;
                if (r.Digest != "" || r.Key != "" || r.Relative != "" || r.Phase != r.Requested)
                    report.Flag("inconsistent_receipt", r.Id);
                return;
            case "duplicate":
                report.Duplicates++;
                return;
            case "ready":
                report.Originals++;
                if (!files.TryAdd((r.Project, r.Digest), r)) report.Flag("duplicate_original", r.Id);
                break;
            default:
                report.Flag("unresolved_operation", r.Id);
                return;
        }

        if (!Hash(r.Digest) || !(r.Key == "sha:" + r.Digest ||
            (r.Key.StartsWith("id:", StringComparison.Ordinal) && Hash(r.Key[3..]))))
            report.Flag("invalid_digest", r.Id);
        var path = r.Relative.Split('/');
        if (path.Length != 3 || ProjectCatalog.DirectoryCode(path[0]) != r.Project || Folder(r.Phase) != path[1] ||
            !path[2].EndsWith("_" + r.Id.ToString("N")[..10] + ".eml", StringComparison.Ordinal))
            report.Flag("invalid_path", r.Id);
    }

    bool Event(Guid id, Guid actor, string project, string phase, string outcome)
    {
        if (!receipts.TryGetValue(id, out var r) || project != r.Project || Folder(phase) == null) return false;
        if (outcome is "receiving" or "pending" or "review" or "failed" or "released")
        {
            if (actor != r.Actor || phase != r.Requested || confirmed.Contains(id)) return false;
            if (outcome == "receiving") return receiving.Add(id);
            if (!receiving.Contains(id)) return false;
            if (outcome == "pending") return pendingUpload.Add(id);
            // A reserved name may wait for review before the folder settles it either way.
            if (outcome == "review") return pendingUpload.Contains(id) && reviewed.Add(id);
            // Only IT gives a name up, and only one that waited for review. A name that was
            // never created ends as a failed upload: its file must not exist, and a file
            // left on a released name is reported as untracked by the folder scan.
            if (outcome == "released" && !reviewed.Contains(id)) return false;
            return r.State == "failed" && confirmed.Add(id);
        }
        if (!files.TryGetValue((project, r.Digest), out var file)) return false;
        if (outcome == "ready")
            return r.State == outcome && r.Actor == actor && phase == r.Requested && pendingUpload.Contains(id)
                && confirmed.Add(id) && location.TryAdd(id, (phase, Guid.Empty));
        if (!location.TryGetValue(file.Id, out var current)) return false;
        if (outcome == "duplicate")
            return r.State == outcome && r.Actor == actor && phase == current.Phase && !pendingUpload.Contains(id)
                && confirmed.Add(id);
        if (!confirmed.Contains(id) || actor == Guid.Empty) return false;
        if (outcome == "move_pending")
        {
            if (!planned.TryDequeue(out var move)) return false;
            var path = file.Relative.Split('/');
            return move.OperationId == id && move.Actor == actor && move.Project == project && move.Digest == file.Digest
                && move.Id != Guid.Empty && move.Revision == current.Revision && move.SourcePhase == current.Phase
                && move.SourcePhase == phase && phase != move.TargetPhase && Folder(move.TargetPhase) != null
                && path.Length == 3 && move.SourcePath == $"{path[0]}/{Folder(phase)}/{path[2]}"
                && move.TargetPath == $"{path[0]}/{Folder(move.TargetPhase)}/{path[2]}"
                && moving.TryAdd(file.Id, move);
        }
        if (!moving.Remove(file.Id, out var pending) || pending.OperationId != id || pending.Actor != actor) return false;
        if (outcome == "move_aborted") return pending.State == "aborted" && current.Phase == phase;
        if (outcome != "moved" || pending.State != "moved" || pending.TargetPhase != phase) return false;
        location[file.Id] = (phase, pending.Id);
        return true;
    }
}
