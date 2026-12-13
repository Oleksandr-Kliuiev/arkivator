using System.Text.Json;

namespace Arkiver.Tests;

public sealed class DiagnosticsTests : Fixture
{
    [Fact]
    public async Task LocalReportOmitsIdentitiesAndFileDataAndRespectsLimitedAssignments()
    {
        await Save(Mail());
        var expiry = DateTimeOffset.UtcNow.AddDays(65);
        Assert.False(LocalDiagnostics.Read(S, expiry).NeedsAttention);
        Assert.True(LocalDiagnostics.Read(S, null).NeedsAttention);
        Assert.True(LocalDiagnostics.Read(S, expiry.AddDays(-50)).NeedsAttention);
        Directory.Delete(Catalog.Destination(Bob, Code, "design"));
        var report = LocalDiagnostics.Read(S, expiry);
        Assert.True(report.NeedsAttention);
        Assert.Equal(new FolderIssue(Code, "design", "unavailable"), Assert.Single(report.Folders));
        Assert.Equal("ok", report.Ledger.Status);
        var json = JsonSerializer.Serialize(report);
        foreach (var secret in new[] { Alice.ToString(), Root, "Eksempel", "Leveranse", ".eml", "test.invalid" })
            Assert.DoesNotContain(secret, json);
        var limited = S with { Grants = [new(Alice, [], new() { [Code] = [Phase] })] };
        Assert.Empty(LocalDiagnostics.Read(limited, expiry).Folders);
        Directory.CreateDirectory(Path.Combine(S.ProjectRoot, Code + " Copy"));
        Assert.Equal("ambiguous", Assert.Single(LocalDiagnostics.Read(S, expiry).Folders).Reason);
    }

    [Fact]
    public void MissingLedgerIsNeverCreatedOrRepaired()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Root, "empty")).FullName;
        var settings = S with { LedgerDirectory = dir };
        var report = LocalDiagnostics.Read(settings, DateTimeOffset.UtcNow.AddDays(50));
        Assert.True(report.NeedsAttention);
        Assert.Equal("missing", report.Ledger.Status);
        Assert.Empty(Directory.EnumerateFileSystemEntries(dir));
        File.WriteAllText(Path.Combine(dir, "arkiver.sqlite"), "not sqlite");
        Assert.Equal("unavailable", LocalDiagnostics.Read(settings, null).Ledger.Status);
    }

    [Fact]
    public async Task UnfinishedMovesAndReviewsRequireAttention()
    {
        var r = Db.Get((await Save(Mail())).Id)!;
        Db.PrepareMove(new(Guid.NewGuid(), r.Id, Alice, Code, r.Digest, Phase, "design", r.Relative,
            "invalid", Guid.Empty, "pending"));
        var report = LocalDiagnostics.Read(S, DateTimeOffset.UtcNow.AddDays(80));
        Assert.True(report.NeedsAttention);
        Assert.Equal(1, report.Ledger.PendingMoves);
        await Store.Recover();
        Assert.Equal(1, LocalDiagnostics.Read(S, null).Ledger.Review);
    }
}
