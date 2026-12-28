using MimeKit;

namespace Arkiver.Tests;

public sealed class ArchiveTests : Fixture
{
    [Theory]
    [InlineData("P22 1087")]
    [InlineData("p22-1087")]
    [InlineData("P22_1087")]
    [InlineData(" p22 - 1087 ")]
    public void ExactProject(string input)
    {
        var p = Catalog.Resolve(Alice, input);
        Assert.Equal(Code, p.Code);
        Assert.Equal("P22_1087 Eksempel", p.Name);
        Assert.Equal(3, p.Phases.Length);
    }

    [Fact]
    public void MissingAmbiguousAndDenied()
    {
        Assert.Throws<ArchiveProblem>(() => Catalog.Resolve(Alice, "P22_10870"));
        Assert.Throws<ArchiveProblem>(() => Catalog.Resolve(Alice, "../P22_1087"));
        Assert.Throws<ArchiveProblem>(() => Catalog.Destination(Alice, Code, "../"));
        Assert.Equal(404, Assert.Throws<ArchiveProblem>(() => Catalog.Resolve(Guid.NewGuid(),Code)).Status);
        Assert.Equal(404, Assert.Throws<ArchiveProblem>(() => Catalog.Resolve(Alice,"P22_1088")).Status);
        Directory.Delete(Path.Combine(ProjectDir, "1-Salsfase"));
        Assert.Equal(2, Catalog.Resolve(Alice, Code).Phases.Length);
        Assert.Throws<ArchiveProblem>(() => Catalog.Destination(Alice, Code, Phase));
        Directory.CreateDirectory(Path.Combine(S.ProjectRoot, "P22_1087 Extra"));
        Assert.Equal("ambiguous", Assert.Throws<ArchiveProblem>(() => Catalog.Resolve(Alice, Code)).Code);
    }

    [Fact]
    public void LinkedPhaseIsDenied()
    {
        var link = Path.Combine(ProjectDir,"1-Salsfase");
        Directory.Delete(link);
        Directory.CreateSymbolicLink(link,S.LedgerDirectory);
        Assert.Throws<ArchiveProblem>(() => Catalog.Destination(Alice,Code,Phase));
        Directory.Delete(link);
    }

    [Theory]
    [InlineData("sales")]
    [InlineData("design")]
    [InlineData("purchase")]
    public async Task PreservesMimeAndAttachment(string phase)
    {
        var original = Mail();
        var result = await Save(original, phase: phase);
        var path = Assert.Single(Files());
        Assert.Equal(Catalog.Destination(Alice,Code,phase),Path.GetDirectoryName(path));
        Assert.Equal("ready",result.State);
        Assert.Contains("2026-11-24_0818_Ola",result.Path);
        Assert.Equal(original, File.ReadAllBytes(path));
        using var parsed = MimeMessage.Load(path,TestContext.Current.CancellationToken);
        var attachment = Assert.IsType<MimePart>(Assert.Single(parsed.Attachments));
        using var content = new MemoryStream();
        await attachment.Content!.DecodeToAsync(content,TestContext.Current.CancellationToken);
        Assert.Equal(new byte[] { 0,1,2,3,255 },content.ToArray());
        Assert.Empty(Files("*.part"));
    }

    [Fact]
    public async Task SameMinuteAndUnsafeNames()
    {
        var subject = "æøå /:</\\>?*\"|" + new string('A',200);
        await Save(Mail("1@are",subject));
        await Save(Mail("2@are",subject));
        Assert.Equal(2, Files().Length);
        Assert.All(Files(), f => {
            Assert.True(Path.GetFileName(f).Length < 150);
            Assert.DoesNotContain(':',Path.GetFileName(f));
        });
    }

    [Fact]
    public async Task ConcurrentEmployeesAndDifferentPhases()
    {
        var results = await Task.WhenAll(Enumerable.Range(0,8)
            .Select(i => Save(Mail(), actor: i%2 == 0 ? Alice : Bob, phase: i%2 == 0 ? Phase : "purchase")));
        Assert.Single(Files());
        Assert.Single(results,r => r.State == "ready");
        Assert.Single(results.Select(r => r.Path).Distinct());
        Assert.Empty(Files("*.part"));
        foreach (var r in results) Assert.NotNull(Db.Get(r.Id));
    }

    [Fact]
    public async Task StableRequestAndPrivateStatus()
    {
        var id = Guid.NewGuid();
        var saved = await Save(Mail(),id);
        Assert.Equal(saved,await Save(Mail(),id));
        Assert.Equal(saved,await Store.Status(Alice, id, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArchiveProblem>(() => Store.Status(Bob, id, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArchiveProblem>(() => Save(Mail(),id,Bob));
        await Assert.ThrowsAsync<ArchiveProblem>(() => Save(Mail(),id,phase:"design"));
        await Assert.ThrowsAsync<ArchiveProblem>(() => Save(Mail("new@are"),id));
        Assert.Single(Files());
    }

    [Fact]
    public async Task IdConflictAndFallbackHash()
    {
        await Save(Mail());
        var ex = await Assert.ThrowsAsync<ArchiveProblem>(() => Save(Mail(subject:"changed")));
        Assert.Equal("conflict",ex.Code);
        await Save(Mail(null));
        Assert.Equal("duplicate",(await Save(Mail(null))).State);
        Assert.Equal(2,Files().Length);
    }

    [Theory]
    [InlineData(0,422)]
    [InlineData(50,422)]
    [InlineData(4100,413)]
    public async Task NoPartialOnInvalidMail(int bytes,int status)
    {
        var e = await Assert.ThrowsAsync<ArchiveProblem>(() => Save(new byte[bytes]));
        Assert.Equal(status, e.Status);
        Assert.Empty(Files("*"));
        Assert.Empty(Db.Unfinished());
    }

    [Fact]
    public async Task InterruptedUpload()
    {
        await Assert.ThrowsAsync<IOException>(() => Store.Save(Alice,Guid.NewGuid(),Code,Phase,new Interrupted(),TestContext.Current.CancellationToken));
        Assert.Empty(Files("*"));
        Assert.Empty(Db.Unfinished());
    }

    [Fact]
    public async Task RecoverBetweenRenameAndCommit()
    {
        var result = await Save(Mail());
        var record = Db.Get(result.Id)!;
        Db.Record(record with {State = "pending"},false);
        await Store.Recover();
        Assert.Equal(result,await Store.Status(Alice, result.Id, TestContext.Current.CancellationToken));
        File.WriteAllText(Assert.Single(Files()),"changed");
        Db.Record(record with {State = "pending"},false);
        await Store.Recover();
        Assert.Equal("review",Db.Get(result.Id)!.State);
        await Assert.ThrowsAsync<ArchiveProblem>(() => Store.Status(Alice, result.Id, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArchiveProblem>(() => Save(Mail()));
        Assert.Equal("changed",File.ReadAllText(Assert.Single(Files())));
    }

    [Fact]
    public async Task CleanOnlyOwnTrackedFile()
    {
        var id = Guid.NewGuid();
        var folder = Catalog.Destination(Alice,Code,Phase);
        var own = Path.Combine(folder,$".arkiver-{id:N}.part");
        File.WriteAllText(own,"partial");
        File.WriteAllText(Path.Combine(folder,"other.part"),"unrelated");
        Db.Track(new(id,Alice,Code,Phase,Path.GetRelativePath(S.ProjectRoot,own)));
        await Store.Recover();
        Assert.False(File.Exists(own));
        Assert.Single(Files("*.part"));
    }

    sealed class Interrupted() : MemoryStream(Mail())
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Position > 0 ? ValueTask.FromException<int>(new IOException("connection lost")) : base.ReadAsync(buffer[..10],ct);
    }
}
