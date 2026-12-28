using Microsoft.Data.Sqlite;

namespace Arkiver;

public sealed record Receipt(Guid Id, Guid Actor, string Project, string Requested, string Phase,
    string Key, string Digest, string Relative, string State);
public sealed record ProjectUse(string Code, string Phase);
public sealed record Part(Guid Id, Guid Actor, string Project, string Phase, string Relative);

public sealed partial class Ledger : IDisposable
{
    private readonly FileStream exclusive;
    private readonly string connectionString;
    private readonly string directory;

    public Ledger(Settings settings)
    {
        var dir = directory = settings.LedgerDirectory;
        CheckFiles(dir);
        exclusive = new FileStream(Path.Combine(dir, "instance.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        connectionString = new SqliteConnectionStringBuilder {
            DataSource = Path.Combine(dir, "arkiver.sqlite"), Pooling = false, DefaultTimeout = 5
        }.ToString();
        try
        {
            using var db = Open();
            Upgrade(db);
            Remember(db, settings.PhaseList);
        }
        catch
        {
            exclusive.Dispose();
            throw;
        }
    }

    // One entry per schema version. PRAGMA user_version counts the entries a ledger has been
    // through. Never edit an entry that has shipped: add the next one. The first also fits
    // ledgers from before 0.9.0, which hold these tables and the number zero.
    static readonly string[] Schema = [
        """
            CREATE TABLE IF NOT EXISTS operations(
                id TEXT PRIMARY KEY, actor TEXT NOT NULL, project TEXT NOT NULL,
                requested TEXT NOT NULL, phase TEXT NOT NULL, mail_key TEXT NOT NULL,
                digest TEXT NOT NULL, relative TEXT NOT NULL, state TEXT NOT NULL,
                created TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
            CREATE UNIQUE INDEX IF NOT EXISTS mail_in_project ON operations(project,mail_key)
                WHERE state IN ('pending','ready','review');
            CREATE INDEX IF NOT EXISTS byte_match ON operations(project,digest);
            CREATE TABLE IF NOT EXISTS archive_moves(
                id TEXT PRIMARY KEY, operation TEXT NOT NULL, actor TEXT NOT NULL, project TEXT NOT NULL,
                digest TEXT NOT NULL, source_phase TEXT NOT NULL, target_phase TEXT NOT NULL,
                source_path TEXT NOT NULL, target_path TEXT NOT NULL, revision TEXT NOT NULL, state TEXT NOT NULL,
                created TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, finished TEXT);
            CREATE UNIQUE INDEX IF NOT EXISTS active_move ON archive_moves(project,digest)
                WHERE state IN ('pending','review');
            CREATE INDEX IF NOT EXISTS moved_file ON archive_moves(project,digest) WHERE state='moved';
            CREATE TABLE IF NOT EXISTS parts(
                id TEXT PRIMARY KEY, actor TEXT NOT NULL, project TEXT NOT NULL,
                phase TEXT NOT NULL, relative TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS audit(
                at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, operation TEXT NOT NULL,
                actor TEXT NOT NULL, project TEXT NOT NULL, phase TEXT NOT NULL, outcome TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS confirmed_by_actor ON audit(actor)
                WHERE outcome IN ('ready','duplicate');
            CREATE INDEX IF NOT EXISTS confirmed_operation ON audit(actor,operation)
                WHERE outcome IN ('ready','duplicate');
            CREATE INDEX IF NOT EXISTS recent_projects ON audit(actor,project,phase)
                WHERE outcome IN ('ready','duplicate');
        """,
        // A copy of the ledger is checked without the settings file, so it names its own folders.
        """
            CREATE TABLE phases(id TEXT PRIMARY KEY, name TEXT NOT NULL);
        """
    ];

    static void Upgrade(SqliteConnection db)
    {
        using var ask = db.CreateCommand();
        ask.CommandText = "PRAGMA user_version";
        var version = Convert.ToInt32(ask.ExecuteScalar());
        // Changing a newer ledger could damage what this version does not know about.
        if (version > Schema.Length)
            throw new InvalidDataException("The ledger belongs to a newer version of Arkiver.");
        for (; version < Schema.Length; version++)
        {
            using var tx = db.BeginTransaction();
            using var step = db.CreateCommand();
            step.Transaction = tx;
            step.CommandText = Schema[version] + $"PRAGMA user_version={version + 1};";
            step.ExecuteNonQuery();
            tx.Commit();
        }
    }

    // A phase that is no longer configured stays listed: older receipts still refer to it.
    static void Remember(SqliteConnection db, Phase[] phases)
    {
        foreach (var phase in phases)
        {
            using var cmd = Sql(db, """
                INSERT INTO phases(id,name) VALUES(@id,@name)
                ON CONFLICT(id) DO UPDATE SET name=excluded.name WHERE name<>excluded.name
                """, ("id", phase.Id), ("name", phase.Name));
            cmd.ExecuteNonQuery();
        }
    }

    internal static void CheckFiles(string directory)
    {
        foreach (var name in new[] { "instance.lock", "arkiver.sqlite", "arkiver.sqlite-wal",
                                     "arkiver.sqlite-shm", "arkiver.sqlite-journal" })
        {
            try
            {
                var attributes = File.GetAttributes(Path.Combine(directory, name));
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
                    throw new InvalidDataException("Expected local regular ledger files.");
            }
            catch (FileNotFoundException) { }
        }
    }

    SqliteConnection Open()
    {
        CheckFiles(directory);
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }

    static SqliteCommand Sql(SqliteConnection db, string query, params (string, object)[] args)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = query;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue("@" + name, value.ToString());
        return cmd;
    }

    private List<Receipt> Find(string filter, params (string, object)[] args)
    {
        using var db = Open();
        return Find(db, filter, args);
    }

    static List<Receipt> Find(SqliteConnection db, string filter, params (string, object)[] args)
    {
        using var cmd = Sql(db, "SELECT id,actor,project,requested,phase,mail_key,digest,relative,state FROM operations WHERE " + filter, args);
        using var row = cmd.ExecuteReader();
        var result = new List<Receipt>();
        while (row.Read())
            result.Add(new(Guid.Parse(row.GetString(0)), Guid.Parse(row.GetString(1)), row.GetString(2),
                row.GetString(3), row.GetString(4), row.GetString(5), row.GetString(6), row.GetString(7), row.GetString(8)));
        return result;
    }

    public Receipt? Get(Guid id) => Find("id=@id", ("id", id)).SingleOrDefault();

    public Receipt? Match(string project, string key, string digest) =>
        Find("project=@project AND (mail_key=@key OR digest=@digest) AND state IN ('pending','ready','review') LIMIT 1",
            ("project", project), ("key", key), ("digest", digest)).SingleOrDefault();

    public List<Receipt> Pending() => Find("state='pending'");
    public List<Receipt> Receiving() => Find("state='receiving'");
    public List<Receipt> InReview() => Find("state='review'");

    // Order by confirmation, including a duplicate verified in its original phase.
    // Apply the five-project limit only after the catalog has rechecked access.
    public List<ProjectUse> RecentUses(Guid actor)
    {
        using var db = Open();
        using var cmd = Sql(db, """
            SELECT o.project,o.phase FROM audit a JOIN operations o ON o.id=a.operation
                AND o.actor=a.actor AND o.state=a.outcome AND a.project=o.project
            WHERE a.actor=@actor AND a.outcome IN ('ready','duplicate')
                AND NOT EXISTS (SELECT 1 FROM archive_moves m WHERE m.project=o.project AND m.digest=o.digest
                    AND m.state IN ('pending','review'))
            GROUP BY o.project,o.phase ORDER BY MAX(a.rowid) DESC
            """, ("actor", actor));
        using var rows = cmd.ExecuteReader();
        var uses = new List<ProjectUse>();
        while (rows.Read()) uses.Add(new(rows.GetString(0), rows.GetString(1)));
        return uses;
    }

    public void Record(Receipt r, bool insert) => Record(r, insert, null, null);

    // The recovery marker and receipt transition commit together. Keep the pending
    // transaction separate from the rename and the subsequent hash confirmation.
    internal void Reserve(Receipt r, Part part) => Record(r, true, part, null);
    internal void Confirm(Receipt r, Guid partId) => Record(r, false, null, partId);

    // IT gave up a reserved name from the local console. The receipt ends like a failed
    // upload, and the trail keeps who decided: the service never writes this outcome.
    internal void Release(Receipt r) => Record(r, false, null, null, "released");

    void Record(Receipt r, bool insert, Part? track, Guid? finished, string? outcome = null)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = Sql(db, insert ? """
            INSERT INTO operations (id,actor,project,requested,phase,mail_key,digest,relative,state)
            VALUES (@id,@actor,@project,@requested,@phase,@key,@digest,@path,@state)
            """ : """
            UPDATE operations SET state=@state, phase=@phase, mail_key=@key, digest=@digest, relative=@path
            WHERE id=@id AND actor=@actor AND project=@project AND requested=@requested
            """,
            ("id", r.Id), ("actor", r.Actor), ("project", r.Project), ("requested", r.Requested),
            ("phase", r.Phase), ("key", r.Key), ("digest", r.Digest), ("path", r.Relative), ("state", r.State));
        cmd.Transaction = tx;
        if (cmd.ExecuteNonQuery() != 1) throw ArchiveProblem.Review();
        using var audit = Sql(db, """
            INSERT INTO audit(operation,actor,project,phase,outcome) VALUES(@id,@actor,@project,@phase,@state)
            """, ("id", r.Id), ("actor", r.Actor), ("project", r.Project), ("phase", r.Phase),
            ("state", outcome ?? r.State));
        audit.Transaction = tx;
        audit.ExecuteNonQuery();
        if (track != null) AddPart(db, tx, track);
        if (finished is Guid partId)
        {
            using var remove = Sql(db, "DELETE FROM parts WHERE id=@partId", ("partId", partId));
            remove.Transaction = tx;
            if (remove.ExecuteNonQuery() != 1) throw ArchiveProblem.Review();
        }
        tx.Commit();
    }

    public void Track(Part part)
    {
        using var db = Open();
        AddPart(db, null, part);
    }

    static void AddPart(SqliteConnection db, SqliteTransaction? tx, Part part)
    {
        using var cmd = Sql(db, "INSERT INTO parts VALUES(@id,@actor,@project,@phase,@path)",
            ("id", part.Id), ("actor", part.Actor), ("project", part.Project), ("phase", part.Phase), ("path", part.Relative));
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
    }

    public List<Part> Unfinished()
    {
        using var db = Open();
        using var cmd = Sql(db, "SELECT id,actor,project,phase,relative FROM parts");
        using var row = cmd.ExecuteReader();
        var parts = new List<Part>();
        while (row.Read())
            parts.Add(new(Guid.Parse(row.GetString(0)), Guid.Parse(row.GetString(1)),
                row.GetString(2), row.GetString(3), row.GetString(4)));
        return parts;
    }

    public void Forget(Guid id)
    {
        using var db = Open();
        using var cmd = Sql(db, "DELETE FROM parts WHERE id=@id", ("id", id));
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => exclusive.Dispose();
}
