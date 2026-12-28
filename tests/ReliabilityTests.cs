using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arkiver.Tests;

public sealed class ReliabilityTests : Fixture
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TooLittleSpaceLeavesNoReceiptOrPartAndExistingReceiptStillWorks()
    {
        var saved = await Save(Mail());
        var limited = S with { ReserveBytes = 1099511627776 };
        var service = new Archive(limited, new ProjectCatalog(limited), Db, NullLogger<Archive>.Instance);
        // Simulate an unusable threshold even on test volumes larger than a terabyte.
        if (new DriveInfo(Path.GetPathRoot(Root)!).AvailableFreeSpace >= limited.ReserveBytes)
        {
            limited = limited with { ReserveBytes = long.MaxValue / 2 };
            service = new Archive(limited, new ProjectCatalog(limited), Db, NullLogger<Archive>.Instance);
        }
        var id = Guid.NewGuid();
        var bytes = Mail("two@test.invalid");
        var trouble = await Assert.ThrowsAsync<ArchiveProblem>(() =>
            service.Save(Alice, id, Code, Phase, new MemoryStream(bytes), Ct, bytes.Length));
        Assert.Equal(507, trouble.Status);
        Assert.Equal("storage_low", trouble.Code);
        Assert.Null(Db.Get(id));
        Assert.Empty(Db.Unfinished());
        Assert.Empty(Files("*.part"));
        Assert.Equal(saved, await service.Status(Alice, saved.Id, Ct));
        Assert.True(LocalDiagnostics.Read(limited, DateTimeOffset.UtcNow.AddYears(1)).NeedsAttention);
        Assert.Equal("ready", (await Save(bytes, id)).State);
    }

    [Fact]
    public async Task DeclaredSizeAndUnknownLengthAreBothBounded()
    {
        var id = Guid.NewGuid();
        var problem = await Assert.ThrowsAsync<ArchiveProblem>(() =>
            Store.Save(Alice, id, Code, Phase, Stream.Null, Ct, S.MaxBytes + 1));
        Assert.Equal(413, problem.Status);
        Assert.Null(Db.Get(id));
        var exceeded = await Assert.ThrowsAsync<ArchiveProblem>(() => Save(new byte[S.MaxBytes + 1], id));
        Assert.Equal("too_large", exceeded.Code);
        Assert.Equal("failed", Db.Get(id)!.State);
        Assert.Empty(Db.Unfinished());
        Assert.Empty(Files("*"));
    }

    [Fact]
    public async Task ReservationIsVisibleBeforeReadingAndIsRemovedOnFailure()
    {
        var id = Guid.NewGuid();
        var stream = new HeldUpload();
        var uploading = Store.Save(Alice, id, Code, Phase, stream, Ct);
        await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        try
        {
            var part = Assert.Single(Db.Unfinished());
            Assert.Equal(Alice, part.Actor);
            Assert.True(File.Exists(Path.Combine(S.ProjectRoot, part.Relative)));
            Assert.Equal("receiving", Db.Get(id)!.State);
            Assert.Equal("receiving", (await Assert.ThrowsAsync<ArchiveProblem>(() => Store.Status(Alice, id, Ct))).Code);
        }
        finally { stream.Resume.TrySetResult(); }
        await Assert.ThrowsAsync<IOException>(() => uploading);
        Assert.Empty(Db.Unfinished());
        Assert.Empty(Files("*"));
        Assert.Equal("failed", Db.Get(id)!.State);
    }

    sealed class HeldUpload : MemoryStream
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken);
            throw new IOException("simulated write interruption");
        }
    }

    [Theory]
    [InlineData("arkiver.sqlite")]
    [InlineData("arkiver.sqlite-journal")]
    [InlineData("arkiver.sqlite-wal")]
    [InlineData("arkiver.sqlite-shm")]
    [InlineData("instance.lock")]
    public void LinkedStorageFilesAreRefusedBeforeOpening(string filename)
    {
        var path = Directory.CreateDirectory(Path.Combine(Root, "isolated")).FullName;
        var external = Path.Combine(Root, "untouched");
        File.WriteAllText(external, "preserve");
        File.CreateSymbolicLink(Path.Combine(path, filename), external);
        var settings = S with { LedgerDirectory = path };
        Assert.Throws<InvalidDataException>(() => new Ledger(settings));
        Assert.Equal("preserve", File.ReadAllText(external));
        Assert.Single(Directory.GetFileSystemEntries(path));
    }

    [Fact]
    public void UnexpectedSidecarLinkWhileRunningBlocksFurtherUse()
    {
        var external = Path.Combine(Root, "untouched");
        File.WriteAllText(external, "preserve");
        var sidecar = Path.Combine(S.LedgerDirectory, "arkiver.sqlite-journal");
        File.CreateSymbolicLink(sidecar, external);
        Assert.Throws<InvalidDataException>(() => Db.Get(Guid.NewGuid()));
        Assert.Equal("preserve", File.ReadAllText(external));
        File.Delete(sidecar);
        Assert.Empty(Db.Unfinished());
    }

    [Fact]
    public void DuplicateConfigFieldsAndPublicOrLinkedSettingsAreRejected()
    {
        var body = JsonSerializer.Serialize(S with { CertificateThumbprint = "placeholder" });
        var file = Path.Combine(Root, "options.json");
        File.WriteAllText(file, body[..^1] + ", \"ReserveBytes\":0}");
        Assert.Throws<JsonException>(() => Settings.Load(file));
        File.WriteAllText(file, body);
        Assert.Equal(16777216, Settings.Load(file).ReserveBytes);
        var shared = Path.Combine(S.ProjectRoot, "options.json");
        File.Copy(file, shared);
        Assert.Throws<InvalidDataException>(() => Settings.Load(shared));
        var link = Path.Combine(Root, "linked.json");
        File.CreateSymbolicLink(link, file);
        Assert.Equal("Linked settings files are not supported.",
            Assert.Throws<InvalidDataException>(() => Settings.Load(link)).Message);
        // A wrong path is the usual first mistake and must not read as a link problem.
        Assert.Equal("Settings file not found.",
            Assert.Throws<InvalidDataException>(() => Settings.Load(Path.Combine(Root, "absent.json"))).Message);
    }

    [Fact]
    public void ReserveLimitsAndDefaultOnEarlierFile()
    {
        Assert.Throws<InvalidDataException>(() => (S with { ReserveBytes = -1 }).Validate());
        Assert.Throws<InvalidDataException>(() => (S with { ReserveBytes = long.MaxValue }).Validate());
        var file = Path.Combine(Root, "earlier.json");
        var previous = new { S.ProjectRoot, S.LedgerDirectory, S.Origin, S.TenantId, S.ClientId,
            S.ApiId, S.Grants, S.MaxBytes, CertificateThumbprint = "placeholder" };
        File.WriteAllText(file, JsonSerializer.Serialize(previous));
        Assert.Equal(16 * 1024 * 1024, Settings.Load(file).ReserveBytes);
    }
}
