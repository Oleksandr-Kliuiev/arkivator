using System.Text.Json;
using Arkiver.Pilot;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arkiver.Tests;

// Upgrades of the ledger, moves that waited for IT, and answers that do not hold up a save.
public sealed class LedgerVersionTests : Fixture
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    object? Run(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = Path.Combine(S.LedgerDirectory, "arkiver.sqlite"), Pooling = false
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    [Fact]
    public async Task LedgerOfAnEarlierVersionIsUpgradedAndKeepsItsReceipts()
    {
        var saved = await Save(Mail());
        Db.Dispose();
        // Versions up to 0.8.1 wrote no number and had no table of phases.
        Run("DROP TABLE phases; PRAGMA user_version=0;");
        using (var upgraded = new Ledger(S))
        {
            var store = new Archive(S, Catalog, upgraded, NullLogger<Archive>.Instance);
            await store.Recover();
            Assert.Equal(saved, await store.Status(Alice, saved.Id, Ct));
        }
        Assert.Equal(2L, Run("PRAGMA user_version"));
        Assert.Equal(3L, Run("SELECT COUNT(*) FROM phases"));
        new Ledger(S).Dispose(); // A second start changes nothing.
        Assert.Equal(2L, Run("PRAGMA user_version"));
    }

    [Fact]
    public void LedgerOfANewerVersionIsRefusedUnchangedAndTheLockIsReleased()
    {
        Db.Dispose();
        Run("PRAGMA user_version=99");
        var before = File.ReadAllBytes(Path.Combine(S.LedgerDirectory, "arkiver.sqlite"));
        for (var attempt = 0; attempt < 2; attempt++)
            Assert.Contains("newer version", Assert.Throws<InvalidDataException>(() => new Ledger(S)).Message);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(S.LedgerDirectory, "arkiver.sqlite")));
    }

    [Theory]
    [InlineData("source", "aborted", "1-Salsfase")]
    [InlineData("target", "moved", "2-Prosjekteringsfase")]
    public async Task MoveLeftForReviewIsSettledAtTheNextStartOnceTheFileIsInOnePlace(string kept, string state, string phase)
    {
        var s = S with { Grants = [new(Alice, [Code]), new(Bob, [Code], MoveProjects: [Code])] };
        var op = new Archive(s, new ProjectCatalog(s), Db, NullLogger<Archive>.Instance);
        var id = (await Save(Mail())).Id;
        var r = Db.Get(id)!;
        var source = Assert.Single(Files());
        var target = Path.Combine(Catalog.Destination(Bob, Code, "design"), Path.GetFileName(source));
        var key = Guid.NewGuid();
        Db.PrepareMove(new(key, id, Bob, Code, r.Digest, Phase, "design", r.Relative,
            Path.GetRelativePath(S.ProjectRoot, target), Guid.Empty, "pending"));
        async Task<string> Finding() => Assert.Single((await LocalReview.Read(s)).Moves).Finding;

        File.Copy(source, target);
        await op.Recover();
        await op.Recover();
        Assert.Equal("review", Db.GetMove(key)!.State);
        Assert.Equal("both", await Finding());
        File.Delete(kept == "source" ? target : source);
        var one = Assert.Single(Files());
        Assert.Equal(kept, await Finding());
        File.Move(one, one + ".away");
        Assert.Equal("neither", await Finding());
        File.WriteAllText(one, "changed");
        Assert.Equal("changed", await Finding());
        await op.Recover();
        Assert.Equal("review", Db.GetMove(key)!.State);

        File.Move(one + ".away", one, overwrite: true);
        await op.Recover();
        Assert.Equal(state, Db.GetMove(key)!.State);
        Assert.Equal(phase, (await op.Status(Alice, id, Ct)).PhaseName);
        Assert.Empty((await LocalReview.Read(s)).Moves);
        var folder = Path.Combine(Root, "backup");
        LocalBackup.Write(s, folder);
        var report = BackupAudit.Read(S.ProjectRoot, folder);
        Assert.True(report.Passed, JsonSerializer.Serialize(report));
    }

    [Fact]
    public async Task ReadingAnArchivedFileDoesNotHoldUpAnotherSave()
    {
        var saved = await Save(Mail());
        var reading = new TaskCompletionSource();
        var go = new TaskCompletionSource();
        var reads = 0;
        Store.BeforeRead = async () => { reads++; reading.TrySetResult(); await go.Task; };
        var status = Store.Status(Alice, saved.Id, Ct);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Save(Mail("second@test.invalid")).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.False(status.IsCompleted);
        go.SetResult();
        Assert.Equal(saved, await status);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task AnswerFollowsAFileThatWasMovedWhileItWasRead()
    {
        var s = S with { Grants = [new(Alice, [Code]), new(Bob, [Code], MoveProjects: [Code])] };
        var catalog = new ProjectCatalog(s);
        var reader = new Archive(s, catalog, Db, NullLogger<Archive>.Instance);
        var saved = await Save(Mail());
        var reads = 0;
        reader.BeforeRead = async () =>
        {
            if (reads++ > 0) return;
            // The service has one Archive. Its lock is free here, so the move runs in between.
            reader.BeforeRead = () => { reads++; return Task.CompletedTask; };
            var preview = await reader.PreviewMove(Bob, saved.Id, Ct);
            await reader.Move(Bob, Guid.NewGuid(), new(saved.Id, Phase, "design", preview.Revision), Ct);
        };
        var now = await reader.Status(Alice, saved.Id, Ct);
        Assert.Equal("2-Prosjekteringsfase", now.PhaseName);
        Assert.True(File.Exists(Path.Combine(S.ProjectRoot, now.Path)));
        // A file that is really gone is still reported, not retried for ever.
        File.Delete(Path.Combine(S.ProjectRoot, now.Path));
        Assert.Equal("review", (await Assert.ThrowsAsync<ArchiveProblem>(() => reader.Status(Alice, saved.Id, Ct))).Code);
    }

    [Fact]
    public async Task AbandonedStatusRequestStopsWaiting()
    {
        var saved = await Save(Mail());
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store.Status(Alice, saved.Id, cancel.Token));
    }
}
