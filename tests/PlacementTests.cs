using System.Security.Cryptography;
using System.Text.Json;
using Arkiver.Pilot;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arkiver.Tests;

// Where the files are: phase names from settings, folder spelling, renamed project folders,
// and copies of the ledger taken while the service runs.
public sealed class PlacementTests : Fixture
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    Archive Operator(Settings? from = null)
    {
        var s = (from ?? S) with { Grants = [new(Alice, [Code]), new(Bob, [Code], MoveProjects: [Code])] };
        s.Validate();
        return new(s, new ProjectCatalog(s), Db, NullLogger<Archive>.Instance);
    }

    BackupReport Audit(Settings? from = null)
    {
        var s = from ?? S;
        var folder = Path.Combine(Root, "backup-" + Guid.NewGuid().ToString("N"));
        var taken = LocalBackup.Write(s, folder);
        Assert.Equal(Path.Combine(folder, "arkiver.sqlite"), taken.File);
        return BackupAudit.Read(s.ProjectRoot, folder, taken.Sha256);
    }

    [Fact]
    public async Task RenamedProjectFolderKeepsReceiptsDuplicatesHistoryAndMoves()
    {
        var first = await Save(Mail());
        var other = await Save(Mail(), actor: Bob, phase: "purchase");
        Directory.Move(ProjectDir, Path.Combine(S.ProjectRoot, "P22-1087 Nytt navn"));

        var now = await Store.Status(Alice, first.Id, Ct);
        Assert.Equal(Path.Combine("P22-1087 Nytt navn", "1-Salsfase", Path.GetFileName(first.Path)), now.Path);
        Assert.Equal(@"P22-1087 Nytt navn\1-Salsfase", now.FolderPath);
        Assert.Equal(now, await Save(Mail(), first.Id));
        Assert.Equal("duplicate", (await Save(Mail(), actor: Bob)).State);
        var item = Assert.Single(new ArchiveHistory(Db, Catalog).Read(Alice, new(), Ct).Items);
        Assert.Equal("P22-1087 Nytt navn", item.ProjectName);

        var op = Operator();
        var preview = await op.PreviewMove(Bob, first.Id, Ct);
        Assert.Equal("moved", (await op.Move(Bob, Guid.NewGuid(), new(first.Id, Phase, "design", preview.Revision), Ct)).State);
        Assert.Equal("2-Prosjekteringsfase", (await op.Status(Bob, other.Id, Ct)).PhaseName);
        Assert.Equal(Mail(), File.ReadAllBytes(Assert.Single(Files())));
        var report = Audit();
        Assert.True(report.Passed, JsonSerializer.Serialize(report));
    }

    [Fact]
    public async Task ASecondFolderWithTheSameNumberOrOtherContentNeverPassesForTheArchivedFile()
    {
        var saved = await Save(Mail());
        var copy = Directory.CreateDirectory(Path.Combine(S.ProjectRoot, "P22 1087 Kopi")).FullName;
        Assert.Equal("ambiguous", (await Assert.ThrowsAsync<ArchiveProblem>(() => Store.Status(Alice, saved.Id, Ct))).Code);
        Assert.Equal("ambiguous", (await Assert.ThrowsAsync<ArchiveProblem>(() => Save(Mail("new@test.invalid")))).Code);
        // The other folder alone, with a file of the same name but other bytes.
        Directory.CreateDirectory(Path.Combine(copy, "1-Salsfase"));
        File.WriteAllText(Path.Combine(copy, "1-Salsfase", Path.GetFileName(saved.Path)), "other");
        Directory.Move(ProjectDir, Path.Combine(Root, "away"));
        Assert.Equal("review", (await Assert.ThrowsAsync<ArchiveProblem>(() => Store.Status(Alice, saved.Id, Ct))).Code);
    }

    [Theory]
    [InlineData("P24_0150 Annet/1-Salsfase/")]
    [InlineData("P22_1087 Eksempel/")]
    [InlineData("P22_1087 Eksempel/1-Salsfase/mer/")]
    [InlineData("../P22_1087 Eksempel/")]
    public async Task ARecordThatDoesNotNameItsOwnProjectAndPhaseIsNeverTrusted(string folder)
    {
        // The file is in place with the right content. Only the recorded path is wrong.
        var saved = await Save(Mail());
        var record = Db.Get(saved.Id)!;
        Db.Record(record with { Relative = folder.Replace('/', Path.DirectorySeparatorChar) + Path.GetFileName(saved.Path) }, false);
        Assert.Equal("review", (await Assert.ThrowsAsync<ArchiveProblem>(() => Store.Status(Alice, saved.Id, Ct))).Code);
        Assert.Empty(new ArchiveHistory(Db, Catalog).Read(Alice, new(), Ct).Items);
    }

    [Theory]
    [InlineData("P22_1087 Navn", Code)]
    [InlineData("p22-1087", Code)]
    [InlineData("P22 1087-Navn", Code)]
    [InlineData("P22_10870 Navn", null)]
    [InlineData("P22__1087", null)]
    [InlineData("P221087", null)]
    [InlineData("P22.1087 Navn", null)]
    public void FolderNumberMayUseAnyOfTheThreeSeparators(string name, string? code) =>
        Assert.Equal(code, ProjectCatalog.DirectoryCode(name));

    [Fact]
    public async Task ConfiguredPhasesReplaceTheStandardOnesEverywhere()
    {
        Phase[] phases = [new("tilbud", "0-Tilbud"), new("drift", "9-Drift og vedlikehold")];
        var s = S with {
            Phases = phases, LedgerDirectory = Directory.CreateDirectory(Path.Combine(Root, "own")).FullName,
            Grants = [new(Alice, [Code], MoveProjects: [Code]), new(Bob, [], new() { [Code] = ["drift"] })]
        };
        s.Validate();
        foreach (var phase in phases) Directory.CreateDirectory(Path.Combine(ProjectDir, phase.Name));
        using var ledger = new Ledger(s);
        var catalog = new ProjectCatalog(s);
        var store = new Archive(s, catalog, ledger, NullLogger<Archive>.Instance);
        Assert.Equal(phases, catalog.Resolve(Alice, Code).Phases);
        Assert.Equal("drift", Assert.Single(catalog.Resolve(Bob, Code).Phases).Id);
        await Assert.ThrowsAsync<ArchiveProblem>(() =>
            store.Save(Alice, Guid.NewGuid(), Code, "sales", new MemoryStream(Mail()), Ct));
        var saved = await store.Save(Alice, Guid.NewGuid(), Code, "tilbud", new MemoryStream(Mail()), Ct);
        Assert.Equal("0-Tilbud", saved.PhaseName);
        var preview = await store.PreviewMove(Alice, saved.Id, Ct);
        await store.Move(Alice, Guid.NewGuid(), new(saved.Id, "tilbud", "drift", preview.Revision), Ct);
        var history = new ArchiveHistory(ledger, catalog);
        Assert.Equal("9-Drift og vedlikehold", Assert.Single(history.Read(Alice, new(Phase: "drift"), Ct).Items).PhaseName);
        Assert.Throws<ArchiveProblem>(() => history.Read(Alice, new(Phase: "sales"), Ct));
        // A copy names its own phases: the check has no settings file.
        var report = Audit(s);
        Assert.True(report.Passed, JsonSerializer.Serialize(report));

        // A phase that is no longer configured hides its receipts. It never breaks the service.
        ledger.Dispose();
        var fewer = s with { Phases = [phases[0]], Grants = [new(Alice, [Code])] };
        using var reopened = new Ledger(fewer);
        var later = new Archive(fewer, new ProjectCatalog(fewer), reopened, NullLogger<Archive>.Instance);
        Assert.Equal("not_found", (await Assert.ThrowsAsync<ArchiveProblem>(() => later.Status(Alice, saved.Id, Ct))).Code);
        Assert.Empty(new ArchiveHistory(reopened, new ProjectCatalog(fewer)).Read(Alice, new(), Ct).Items);
    }

    [Fact]
    public void UnsafePhaseSettingsAreRefused()
    {
        Phase ok = new("a", "A");
        foreach (var phases in new Phase[][] {
            [], [ok, ok], [ok, new("b", "a")], [new("A", "x")], [new("", "x")], [new("a", "")], [new("a", "..")],
            [new("a", "x/y")], [new("a", @"x\y")], [new("a", " x")], [new("a", "x.")], [new("a", "x:y")], [new("a", ".x")] })
            Assert.Throws<InvalidDataException>(() => (S with { Phases = phases }).Validate());
        (S with { Phases = [ok, new("b-2", "Ærlig ø")] }).Validate();
        Assert.Throws<InvalidDataException>(() =>
            (S with { Phases = [ok], Grants = [new(Alice, [], new() { [Code] = ["sales"] })] }).Validate());
    }

    [Fact]
    public async Task BackupWaitsForAWriteInProgressAndAFailedOneLeavesNothingBehind()
    {
        await Save(Mail());
        SqliteConnection Writer()
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder {
                DataSource = Path.Combine(S.LedgerDirectory, "arkiver.sqlite"), Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "BEGIN EXCLUSIVE";
            cmd.ExecuteNonQuery();
            return db;
        }
        var folder = Path.Combine(Root, "waiting");
        var busy = Writer();
        var copy = Task.Run(() => LocalBackup.Write(S, folder), Ct);
        await Task.Delay(700, Ct);
        Assert.False(copy.IsCompleted);
        busy.Dispose();
        Assert.Equal(1, (await copy).Operations);
        Assert.True(BackupAudit.Read(S.ProjectRoot, folder).Passed);

        // A copy that could not be made must not look like one, nor block the next attempt.
        folder = Path.Combine(Root, "refused");
        using (Writer())
            Assert.Throws<SqliteException>(() => LocalBackup.Write(S, folder, wait: 1));
        Assert.False(Directory.Exists(folder));
        LocalBackup.Write(S, folder);
    }

    [Fact]
    public async Task BackupIsConsistentWhileTheServiceOwnsTheLedger()
    {
        var saved = await Save(Mail());
        var folder = Path.Combine(Root, "backup");
        var writes = Task.Run(async () =>
        {
            for (var n = 0; n < 20; n++) await Save(Mail($"n{n}@test.invalid"));
        }, Ct);
        var taken = LocalBackup.Write(S, folder);
        await writes;
        Assert.True(taken.Operations >= 1);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(taken.File))), taken.Sha256);
        Assert.Equal(["arkiver.sqlite"], Directory.GetFiles(folder).Select(Path.GetFileName));
        // Files saved after the copy are the only possible difference.
        var late = BackupAudit.Read(S.ProjectRoot, folder, taken.Sha256);
        Assert.All(late.Counts.Keys, code => Assert.Contains(code, new[] { "untracked_eml", "unresolved_operation",
            "unfinished_part", "missing_confirmation", "invalid_path", "invalid_digest" }));
        Assert.True(Audit().Passed);
        Assert.Equal("ready", (await Store.Status(Alice, saved.Id, Ct)).State);

        foreach (var wrong in new[] { folder, "relative", Path.Combine(S.ProjectRoot, "b"), Path.Combine(S.LedgerDirectory, "b"),
            Path.Combine(Root, "none", "b"), @"\\server\share\b" })
            Assert.Throws<InvalidDataException>(() => LocalBackup.Write(S, wrong));
        Assert.False(Directory.Exists(Path.Combine(S.ProjectRoot, "b")));
    }
}
