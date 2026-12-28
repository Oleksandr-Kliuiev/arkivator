using System.Security.Cryptography;
using System.Text.Json;
using Arkiver.Pilot;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arkiver.Tests;

public sealed class BackupAuditTests : Fixture
{
    string Data => Path.Combine(Root, "copy");
    string Database => Path.Combine(Data, "arkiver.sqlite");
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    BackupReport Read(string? reference = null) => BackupAudit.Read(S.ProjectRoot, Data, reference);

    void Snapshot()
    {
        Directory.CreateDirectory(Data);
        File.Copy(Path.Combine(S.LedgerDirectory, "arkiver.sqlite"), Database);
    }

    void Mutate(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = Database, Pooling = false
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    async Task Move(Guid id, string phase)
    {
        var s = S with { Grants = [new(Bob, [Code], MoveProjects: [Code])] };
        var service = new Archive(s, new ProjectCatalog(s), Db, NullLogger<Archive>.Instance);
        var preview = await service.PreviewMove(Bob, id, Ct);
        await service.Move(Bob, Guid.NewGuid(), new(id, preview.Current.Id, phase, preview.Revision), Ct);
    }

    [Fact]
    public async Task WholeCopyIncludesMovesAndDuplicatesAndIsNotModified()
    {
        var first = await Save(Mail());
        var duplicate = await Save(Mail(), actor: Bob, phase: "purchase");
        await Move(duplicate.Id, "design");
        await Save(Mail(), phase: "design");
        await Move(first.Id, Phase);
        await Save(Mail(null), phase: "purchase");
        await Assert.ThrowsAsync<ArchiveProblem>(() => Save([1]));
        Snapshot();
        var contents = File.ReadAllBytes(Database);
        var reference = Convert.ToHexString(SHA256.HashData(contents));
        var before = File.GetLastWriteTimeUtc(Database);
        var report = Read(reference.ToLowerInvariant());
        Assert.True(report.Passed, JsonSerializer.Serialize(report));
        Assert.True(report.ReferenceMatched);
        Assert.Equal(2, report.Originals);
        Assert.Equal(2, report.Duplicates);
        Assert.Equal(2, report.Moves);
        Assert.Equal(2, report.VerifiedFiles);
        Assert.Equal(1, report.FailedUploads);
        Assert.Equal(contents, File.ReadAllBytes(Database));
        Assert.Equal(before, File.GetLastWriteTimeUtc(Database));
        Assert.Single(Directory.GetFileSystemEntries(Data));
        Assert.True(Read().Passed);
        Assert.Null(Read().ReferenceMatched);
        var mismatch = Read(new string('f', 64));
        Assert.False(mismatch.Passed);
        Assert.False(mismatch.ReferenceMatched);
        Assert.False(mismatch.Completed);
    }

    [Fact]
    public async Task ReportsAllFileProblemsWithoutExposingMailOrUserData()
    {
        await Save(Mail());
        await Save(Mail("b@test.invalid"));
        await Save(Mail("c@test.invalid"));
        Snapshot();
        var files = Files();
        File.AppendAllText(files[0], "tamper");
        File.Delete(files[1]);
        File.WriteAllText(Path.Combine(ProjectDir, "1-Salsfase", "outside.eml"), "outside");
        File.WriteAllText(Path.Combine(ProjectDir, "1-Salsfase", ".arkiver-x.part"), "partial");
        var report = Read();
        Assert.False(report.Passed);
        Assert.True(report.Completed);
        Assert.Equal(1, report.VerifiedFiles);
        Assert.Equal(1, report.Untracked);
        Assert.Equal(1, report.Counts["hash_mismatch"]);
        Assert.Equal(1, report.Counts["missing_eml"]);
        Assert.Equal(1, report.Counts["unfinished_file"]);
        var json = JsonSerializer.Serialize(report);
        foreach (var item in new[] { Root, Code, Alice.ToString(), "Leveranse", "Ola", "outside", "test.invalid" })
            Assert.DoesNotContain(item, json);
    }

    [Theory]
    [InlineData("UPDATE operations SET relative='../other.eml' WHERE state='ready'", "invalid_path")]
    [InlineData("UPDATE operations SET phase='sales' WHERE state='duplicate'", "inconsistent_receipt")]
    [InlineData("UPDATE operations SET state='review' WHERE state='ready'", "unresolved_operation")]
    [InlineData("UPDATE operations SET state='receiving' WHERE state='duplicate'", "unresolved_operation")]
    [InlineData("DELETE FROM audit WHERE outcome='pending'", "invalid_event")]
    [InlineData("DELETE FROM audit WHERE outcome='receiving'", "invalid_event")]
    [InlineData("DELETE FROM audit WHERE outcome='duplicate'", "missing_confirmation")]
    [InlineData("UPDATE audit SET actor=operation WHERE outcome='ready'", "invalid_event")]
    [InlineData("UPDATE archive_moves SET revision=id", "invalid_event")]
    [InlineData("UPDATE archive_moves SET source_path='other'", "invalid_event")]
    [InlineData("UPDATE archive_moves SET state='pending'", "unresolved_move")]
    [InlineData("DELETE FROM archive_moves", "invalid_event")]
    [InlineData("DROP TABLE audit", "invalid_database")]
    [InlineData("INSERT INTO parts SELECT id,actor,project,phase,relative FROM operations", "unfinished_part")]
    public async Task DetectsDisagreementsEvenWhenBytesAreIntact(string sql, string expected)
    {
        var receipt = await Save(Mail());
        await Save(Mail(), actor: Bob);
        await Move(receipt.Id, "design");
        Snapshot();
        Assert.True(Read().Passed);
        Mutate(sql);
        var report = Read();
        Assert.False(report.Passed);
        Assert.Contains(expected, report.Counts.Keys);
    }

    [Fact]
    public async Task RefusesActiveDatabaseOverlappingRootsAndJournalFiles()
    {
        await Save(Mail());
        Assert.False(BackupAudit.Read(S.ProjectRoot, S.LedgerDirectory).Passed);
        Snapshot();
        Assert.False(BackupAudit.Read(Root, Data).Passed);
        File.WriteAllText(Database + "-wal", "pending");
        Assert.Contains("journal_present", Read().Counts.Keys);
        Assert.Equal("pending", File.ReadAllText(Database + "-wal"));
        Assert.Equal(2, Directory.GetFiles(Data).Length);
    }

    [Fact]
    public async Task WindowsSeparatorsAreComparedWithoutResolvingPathsFromSqlite()
    {
        await Save(Mail());
        Snapshot();
        Mutate(@"UPDATE operations SET relative=replace(relative, '/', '\')");
        Assert.True(Read().Passed);
        Directory.CreateDirectory(Path.Combine(S.ProjectRoot, Code + " Other"));
        Assert.Contains("ambiguous_project", Read().Counts.Keys);
    }

    [Fact]
    public async Task NeverFollowsLinkedMailOrPhaseDirectories()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating links can require extra privileges.");
        await Save(Mail());
        Snapshot();
        var path = Assert.Single(Files());
        var outside = Path.Combine(Root, "elsewhere.eml");
        File.Move(path, outside);
        File.CreateSymbolicLink(path, outside);
        var report = Read();
        Assert.False(report.Passed);
        Assert.Equal(0, report.VerifiedFiles);
        Assert.Contains("unsafe_entry", report.Counts.Keys);
        File.Delete(path);
        var phase = Path.GetDirectoryName(path)!;
        Directory.Move(phase, phase + "-other");
        Directory.CreateSymbolicLink(phase, phase + "-other");
        Assert.Contains("unsafe_entry", Read().Counts.Keys);
    }

    [Fact]
    public async Task MissingDatabaseAndWalHeaderAreRefusedWithoutCreatingFiles()
    {
        await Save(Mail());
        Directory.CreateDirectory(Data);
        Assert.False(Read().Passed);
        Assert.Empty(Directory.GetFileSystemEntries(Data));
        Snapshot();
        var header = File.ReadAllBytes(Database);
        header[18] = header[19] = 2;
        File.WriteAllBytes(Database, header);
        Assert.Contains("unsupported_journal", Read().Counts.Keys);
        Assert.Single(Directory.GetFileSystemEntries(Data));
        Assert.Equal(header, File.ReadAllBytes(Database));
    }

    [Fact]
    public async Task ManualMailIsReportedWithoutOpeningOrRenamingIt()
    {
        await Save(Mail());
        Snapshot();
        var path = Path.Combine(ProjectDir, "3-Prosjektinnkjøp", "Manuell.EML");
        File.WriteAllText(path, "manual");
        using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var report = Read();
        Assert.False(report.Passed);
        Assert.True(report.Completed);
        Assert.Equal(1, report.VerifiedFiles);
        Assert.Equal(1, report.Counts["untracked_eml"]);
        Assert.Equal(1, report.IssueCount);
    }

    [Fact]
    public void EmptyOrDamagedDatabaseCannotPassAndOutputIsBounded()
    {
        Snapshot();
        var empty = Read();
        Assert.False(empty.Passed);
        Assert.Contains("empty_archive", empty.Counts.Keys);
        for (var i = 0; i < 60; i++) File.WriteAllText(Path.Combine(ProjectDir, "1-Salsfase", i + ".eml"), "x");
        var many = Read();
        Assert.Equal(50, many.Examples.Count);
        Assert.Equal(60, many.Untracked);
        File.WriteAllText(Database, "broken");
        Assert.Contains("invalid_database", Read().Counts.Keys);
        Assert.Equal("broken", File.ReadAllText(Database));
    }
}
