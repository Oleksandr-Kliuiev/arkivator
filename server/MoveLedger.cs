using Microsoft.Data.Sqlite;

namespace Arkiver;

public sealed record ArchiveMove(Guid Id, Guid OperationId, Guid Actor, string Project, string Digest,
    string SourcePhase, string TargetPhase, string SourcePath, string TargetPath, Guid Revision, string State);

public sealed partial class Ledger
{
    List<ArchiveMove> Moves(string where, params (string, object)[] args)
    {
        using var db = Open();
        return Moves(db, where, args);
    }

    static List<ArchiveMove> Moves(SqliteConnection db, string where, params (string, object)[] args)
    {
        using var cmd = Sql(db, """
            SELECT id,operation,actor,project,digest,source_phase,target_phase,source_path,target_path,revision,state
            FROM archive_moves WHERE
            """ + " " + where, args);
        using var row = cmd.ExecuteReader();
        List<ArchiveMove> moves = [];
        while (row.Read())
            moves.Add(new(Guid.Parse(row.GetString(0)), Guid.Parse(row.GetString(1)), Guid.Parse(row.GetString(2)),
                row.GetString(3), row.GetString(4), row.GetString(5), row.GetString(6), row.GetString(7),
                row.GetString(8), Guid.Parse(row.GetString(9)), row.GetString(10)));
        return moves;
    }

    public ArchiveMove? GetMove(Guid id) => Moves("id=@id", ("id", id)).SingleOrDefault();
    public List<ArchiveMove> PendingMoves() => Moves("state='pending'");
    internal List<ArchiveMove> MovesInReview() => Moves("state='review' ORDER BY rowid");

    public bool MoveBlocked(string project, string digest) =>
        Moves("project=@project AND digest=@digest AND state IN ('pending','review')",
            ("project", project), ("digest", digest)).Count != 0;

    // Each successful rename advances the file revision, even on a return to the first phase.
    public Guid LastMove(string project, string digest) =>
        Moves("project=@project AND digest=@digest AND state='moved' ORDER BY rowid DESC LIMIT 1",
            ("project", project), ("digest", digest)).SingleOrDefault()?.Id ?? Guid.Empty;

    public void PrepareMove(ArchiveMove move) => RecordMove(move, "pending");
    internal void FinishMove(ArchiveMove move, string state) => RecordMove(move, state);

    void RecordMove(ArchiveMove m, string state)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = Sql(db, state == "pending" ? """
            INSERT INTO archive_moves(id,operation,actor,project,digest,source_phase,target_phase,
                source_path,target_path,revision,state)
            VALUES (@id,@operation,@actor,@project,@digest,@source,@target,@old,@new,@revision,@state)
            """ : """
            UPDATE archive_moves SET state=@state,finished=CURRENT_TIMESTAMP
            WHERE id=@id AND operation=@operation AND state IN ('pending','review')
            """, ("id", m.Id), ("operation", m.OperationId), ("actor", m.Actor), ("project", m.Project),
            ("digest", m.Digest), ("source", m.SourcePhase), ("target", m.TargetPhase), ("old", m.SourcePath),
            ("new", m.TargetPath), ("revision", m.Revision), ("state", state));
        cmd.Transaction = tx;
        if (cmd.ExecuteNonQuery() != 1) throw ArchiveProblem.Review();

        if (state == "moved")
        {
            // Preserve each selected phase and the original audit event. All receipts
            // for this exact file, including other employees' duplicates, follow it.
            cmd.CommandText = """
                UPDATE operations SET phase=@target,relative=@new
                WHERE project=@project AND digest=@digest AND phase=@source AND relative=@old
                    AND state IN ('ready','duplicate')
                """;
            if (cmd.ExecuteNonQuery() == 0) throw ArchiveProblem.Review();
        }
        cmd.CommandText = """
            INSERT INTO audit(operation,actor,project,phase,outcome)
            VALUES (@operation,@actor,@project,@phase,@outcome)
            """;
        cmd.Parameters.AddWithValue("@phase", state == "moved" ? m.TargetPhase : m.SourcePhase);
        cmd.Parameters.AddWithValue("@outcome", state == "moved" ? state : "move_" + state);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }
}
