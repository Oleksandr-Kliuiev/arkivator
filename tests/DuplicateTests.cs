using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arkiver.Tests;

public sealed class DuplicateTests : Fixture
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    static DuplicateCheck Check(byte[] mail, string? messageId = "are@test.invalid", string phase = Phase) =>
        new(Code,phase,Hash(mail),messageId == null ? null : Hash(Encoding.UTF8.GetBytes(messageId)));

    [Fact]
    public async Task MissDoesNotCreateAnOperationAndUploadStillChecksTheRealBytes()
    {
        var id = Guid.NewGuid();
        Assert.Null(await Store.CheckDuplicate(Alice,id,Check(Mail()),Ct));
        Assert.Null(Db.Get(id));
        Assert.Empty(Files("*"));
        var mail = Mail("new@test.invalid");
        var saved = await Save(mail,id);
        Assert.Equal("ready",saved.State);
        Assert.Equal(Hash(mail),Db.Get(id)!.Digest);
        Assert.Equal(saved,await Store.CheckDuplicate(Alice,id,Check(mail,"new@test.invalid"),Ct));
        var mismatch = await Assert.ThrowsAsync<ArchiveProblem>(() =>
            Store.CheckDuplicate(Alice,id,Check(Mail()),Ct));
        Assert.Equal("conflict",mismatch.Code);
    }

    [Fact]
    public async Task ExactCopyCreatesOneOwnReceiptWithoutASecondFileOrUpload()
    {
        var original = await Save(Mail(),phase:"design");
        var id = Guid.NewGuid();
        var check = Check(Mail());
        var result = await Store.CheckDuplicate(Bob,id,check,Ct);
        Assert.Equal("duplicate",result!.State);
        Assert.Equal(original.Path,result.Path);
        Assert.Equal("2-Prosjekteringsfase",result.PhaseName);
        Assert.Equal(result,await Store.Status(Bob,id));
        Assert.Equal(result,await Store.CheckDuplicate(Bob,id,check,Ct));
        Assert.Equal("not_found",(await Assert.ThrowsAsync<ArchiveProblem>(() =>
            Store.CheckDuplicate(Alice,id,check,Ct))).Code);
        Assert.Single(Files());
        Assert.Empty(Db.Unfinished());
        Assert.Single(new ArchiveHistory(Db,Catalog).Read(Bob,new(),Ct).Items);
    }

    [Fact]
    public async Task ConflictOnIdenticalMessageIdWithDifferentBytes()
    {
        await Save(Mail());
        var id = Guid.NewGuid();
        var issue = await Assert.ThrowsAsync<ArchiveProblem>(() =>
            Store.CheckDuplicate(Alice,id,Check(Mail(subject:"Different")),Ct));
        Assert.Equal("conflict",issue.Code);
        Assert.Null(Db.Get(id));
        Assert.Equal(Mail(),File.ReadAllBytes(Assert.Single(Files())));
    }

    [Fact]
    public async Task NoMessageIdStillMatchesByDigestWithinOneProjectOnly()
    {
        var bytes = Mail(null);
        await Save(bytes);
        var result = await Store.CheckDuplicate(Alice,Guid.NewGuid(),Check(bytes,null),Ct);
        Assert.Equal("duplicate",result!.State);
        Assert.Null(await Store.CheckDuplicate(Alice,Guid.NewGuid(),Check(Mail(null,"Other"),null),Ct));
        var extra = "P24_0150";
        Directory.CreateDirectory(Path.Combine(S.ProjectRoot,extra,"1-Salsfase"));
        var config = S with { Grants=[new(Alice,[Code,extra])] };
        var archive = new Archive(config,new ProjectCatalog(config),Db,NullLogger<Archive>.Instance);
        Assert.Null(await archive.CheckDuplicate(Alice,Guid.NewGuid(),Check(bytes,null) with { Project=extra },Ct));
    }

    [Fact]
    public async Task MustSeeBothRequestedAndOriginalPhase()
    {
        await Save(Mail(),phase:"design");
        var config = S with { Grants=[new(Bob,[],new() { [Code]=[Phase] })] };
        var restricted = new Archive(config,new ProjectCatalog(config),Db,NullLogger<Archive>.Instance);
        foreach (var requested in new[] { "design", Phase })
        {
            var id = Guid.NewGuid();
            var issue = await Assert.ThrowsAsync<ArchiveProblem>(() =>
                restricted.CheckDuplicate(Bob,id,Check(Mail(),phase:requested),Ct));
            Assert.Equal("not_found",issue.Code);
            Assert.Null(Db.Get(id));
        }
    }

    [Fact]
    public async Task CorruptOrMissingOriginalNeverReturnsSuccess()
    {
        await Save(Mail());
        var path = Assert.Single(Files());
        foreach (var remove in new[] { false,true })
        {
            if (remove) File.Delete(path);
            else File.WriteAllBytes(path,Mail(subject:"altered"));
            var issue = await Assert.ThrowsAsync<ArchiveProblem>(() =>
                Store.CheckDuplicate(Alice,Guid.NewGuid(),Check(Mail()),Ct));
            Assert.Equal("review",issue.Code);
        }
    }

    [Fact]
    public async Task RejectMalformedHashesAndProtectInProgressUuid()
    {
        var valid = Check(Mail());
        foreach (var check in new[] { valid with { Digest=null }, valid with { Digest=new string('X',64) },
            valid with { MessageIdHash="plain" }, valid with { Phase=null } })
        {
            var issue = await Assert.ThrowsAsync<ArchiveProblem>(() =>
                Store.CheckDuplicate(Alice,Guid.NewGuid(),check,Ct));
            Assert.Equal(400,issue.Status);
        }
        var id = Guid.NewGuid();
        Db.Record(new(id,Alice,Code,Phase,Phase,"","","","receiving"),true);
        Assert.Equal("receiving",(await Assert.ThrowsAsync<ArchiveProblem>(() =>
            Store.CheckDuplicate(Alice,id,valid,Ct))).Code);
    }
}
