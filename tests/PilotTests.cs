using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arkiver.Tests;

public sealed class PilotTests : Fixture
{
    Archive Open(Settings settings) => new(settings, new ProjectCatalog(settings), Db, NullLogger<Archive>.Instance);

    private Settings Restricted() => S with {
        Grants = [
            new(Alice, [Code]),
            new(Bob, [], new() { [Code] = ["sales"] })
        ]
    };

    [Fact]
    public async Task VerifyAccessAtLookupAndWriteAndAfterRevocation()
    {
        var settings = Restricted();
        settings.Validate();
        var catalog = new ProjectCatalog(settings);
        var service = Open(settings);
        Assert.Equal(3,catalog.Resolve(Alice, Code).Phases.Length);
        Assert.Equal("sales", Assert.Single(catalog.Resolve(Bob,Code).Phases).Id);
        var ct = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<ArchiveProblem>(() => service.Save(Bob,Guid.NewGuid(),Code,"design",
            new MemoryStream(Mail()),ct));
        var saved = await service.Save(Bob,Guid.NewGuid(),Code,Phase,new MemoryStream(Mail()),ct);
        Assert.Equal("1-Salsfase",saved.PhaseName);
        var changed = settings with {
            Grants = [new(Bob, [], new() { [Code] = ["design"] })]
        };
        var restricted = Open(changed);
        await Assert.ThrowsAsync<ArchiveProblem>(() => restricted.Status(Bob, saved.Id, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArchiveProblem>(() => restricted.Save(Bob, Guid.NewGuid(),Code,Phase,
            new MemoryStream(Mail("other@example.invalid")),ct));
        Assert.Single(Files());
    }

    [Fact]
    public async Task HiddenOriginalPhaseNeverLeaksInDuplicate()
    {
        await Save(Mail(),phase:"purchase");
        var id = Guid.NewGuid();
        var service = Open(Restricted());
        var error = await Assert.ThrowsAsync<ArchiveProblem>(() => service.Save(Bob,id,Code,Phase,
            new MemoryStream(Mail()),TestContext.Current.CancellationToken));
        Assert.Equal("not_found",error.Code);
        Assert.Equal("",Db.Get(id)!.Relative);
        Assert.Single(Files());
    }

    [Fact]
    public async Task NetworkPathsReferToTheFirstCopy()
    {
        var initial = await Save(Mail(),phase:"design");
        Assert.False(initial.IsNetworkPath);
        Assert.Equal(@"P22_1087 Eksempel\2-Prosjekteringsfase",initial.FolderPath);
        var settings = S with { NetworkRoot = @"\\test.internal\ARKIV\Prosjekt" };
        settings.Validate();
        var archive = Open(settings);
        var duplicate = await archive.Save(Bob,Guid.NewGuid(),Code,"purchase",new MemoryStream(Mail()),
            TestContext.Current.CancellationToken);
        Assert.Equal("duplicate",duplicate.State);
        Assert.True(duplicate.IsNetworkPath);
        Assert.Equal(@"\\test.internal\ARKIV\Prosjekt\P22_1087 Eksempel\2-Prosjekteringsfase",duplicate.FolderPath);
        Assert.Equal("2-Prosjekteringsfase",duplicate.PhaseName);
        Assert.Equal(duplicate, await archive.Status(Bob, duplicate.Id, TestContext.Current.CancellationToken));
        Assert.Single(Files());
    }

    [Theory]
    [InlineData(@"C:\local")]
    [InlineData(@"\\server")]
    [InlineData(@"\\server\folder\..\etc")]
    [InlineData(@"\\?\share")]
    [InlineData(@"https://example.org/share")]
    [InlineData(@"\\server\folder\")]
    public void RejectInvalidNetworkRoot(string value)
    {
        Assert.Throws<InvalidDataException>(() => (S with { NetworkRoot = value }).Validate());
    }

    [Fact]
    public void AccessRulesAreExplicitAndBackwardCompatible()
    {
        var file = Path.Combine(Root,"settings.json");
        var current = Restricted() with { CertificateThumbprint = "test" };
        File.WriteAllText(file,JsonSerializer.Serialize(current));
        var restored = Settings.Load(file);
        Assert.True(restored.Allows(Alice,Code,"purchase"));
        Assert.False(restored.Allows(Bob,Code,"purchase"));
        foreach (Grant rule in new Grant[] {
            new(Bob, [Code], new() { [Code] = [Phase] }),
            new(Bob, [], new() { [Code] = [] }),
            new(Bob, [], new() { [Code] = ["unknown"] }),
            new(Bob, [], new() { ["*"] = [Phase] })
        }) Assert.Throws<InvalidDataException>(() => (S with { Grants = [rule] }).Validate());
    }

    [Fact]
    public async Task VisibleBeforeFirstByteAndNotSharedWithAnotherActor()
    {
        var id = Guid.NewGuid();
        await using var stalled = new GatedStream(Mail());
        var sending = Store.Save(Alice,id,Code,Phase,stalled,TestContext.Current.CancellationToken);
        await stalled.Started.Task.WaitAsync(TimeSpan.FromSeconds(10),TestContext.Current.CancellationToken);
        try
        {
            Assert.Equal("receiving",Db.Get(id)?.State);
            Assert.Equal("receiving",(await Assert.ThrowsAsync<ArchiveProblem>(() => Store.Status(Alice, id, TestContext.Current.CancellationToken))).Code);
            Assert.Equal("not_found",(await Assert.ThrowsAsync<ArchiveProblem>(() => Store.Status(Bob, id, TestContext.Current.CancellationToken))).Code);
            Assert.Equal("receiving",(await Assert.ThrowsAsync<ArchiveProblem>(() => Save(Mail(),id))).Code);
            var other = await Save(Mail("another@example.invalid"));
            Assert.Equal(other,await Store.Status(Alice, other.Id, TestContext.Current.CancellationToken));
        }
        finally { stalled.Resume.TrySetResult(); }
        var done = await sending;
        Assert.Equal(done,await Store.Status(Alice, id, TestContext.Current.CancellationToken));
        Assert.Equal(2,Files().Length);
        Assert.Empty(Files("*.part"));
    }

    [Fact]
    public async Task AbortedUploadIsDistinctFromUnknownAndDoesNotBlockANewAttempt()
    {
        var id = Guid.NewGuid();
        await using var stream = new GatedStream(Mail());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var saving = Store.Save(Alice,id,Code,Phase,stream,timeout.Token);
        await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(10),TestContext.Current.CancellationToken);
        timeout.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => saving);
        Assert.Equal("failed",(await Assert.ThrowsAsync<ArchiveProblem>(() => Store.Status(Alice, id, TestContext.Current.CancellationToken))).Code);
        Assert.Equal("not_found",(await Assert.ThrowsAsync<ArchiveProblem>(() => Store.Status(Alice,Guid.NewGuid(), TestContext.Current.CancellationToken))).Code);
        Assert.Empty(Files("*"));
        Assert.Equal("ready",(await Save(Mail())).State);
    }

    [Fact]
    public async Task StartupCleansOnlyOwnedPartEvenAfterGrantRemoval()
    {
        var id = Guid.NewGuid();
        var partId = Guid.NewGuid();
        var directory = Catalog.Destination(Alice,Code,Phase);
        var name = Path.Combine(directory,$".arkiver-{partId:N}.part");
        File.WriteAllText(name,"partial");
        File.WriteAllText(Path.Combine(directory,"other.part"),"unrelated");
        Db.Record(new(id,Alice,Code,Phase,Phase,"","","","receiving"),true);
        Db.Track(new(partId,Alice,Code,Phase,Path.GetRelativePath(S.ProjectRoot,name)));
        await Open(S with { Grants = [new(Bob,[Code])] }).Recover();
        Assert.Equal("failed",Db.Get(id)!.State);
        Assert.False(File.Exists(name));
        Assert.Equal("unrelated",File.ReadAllText(Assert.Single(Files("*.part"))));
    }

    [Fact]
    public async Task OfflineBackupRestoresBothArchiveAndDuplicateIndex()
    {
        var saved = await Save(Mail());
        var original = Assert.Single(Files());
        Db.Dispose();
        var restore = S with {
            ProjectRoot = Directory.CreateDirectory(Path.Combine(Root,"restored-projects")).FullName,
            LedgerDirectory = Directory.CreateDirectory(Path.Combine(Root,"restored-db")).FullName
        };
        var target = Path.Combine(restore.ProjectRoot,saved.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(original,target);
        File.Copy(Path.Combine(S.LedgerDirectory,"arkiver.sqlite"), Path.Combine(restore.LedgerDirectory,"arkiver.sqlite"));
        restore.Validate();
        using var restored = new Ledger(restore);
        var archive = new Archive(restore,new ProjectCatalog(restore),restored,NullLogger<Archive>.Instance);
        await archive.Recover();
        Assert.Equal(saved,await archive.Status(Alice, saved.Id, TestContext.Current.CancellationToken));
        Assert.Equal(SHA256.HashData(Mail()),SHA256.HashData(File.ReadAllBytes(target)));
        var replay = await archive.Save(Alice,Guid.NewGuid(),Code,Phase,new MemoryStream(Mail()),TestContext.Current.CancellationToken);
        Assert.Equal("duplicate",replay.State);
        Assert.Single(Directory.GetFiles(restore.ProjectRoot,"*.eml",SearchOption.AllDirectories));
    }

    sealed class GatedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            Started.TrySetResult();
            await Resume.Task.WaitAsync(ct);
            return await base.ReadAsync(buffer,ct);
        }
    }
}
