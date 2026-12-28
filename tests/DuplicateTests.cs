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
        Assert.Equal(result,await Store.Status(Bob, id, Ct));
        Assert.Equal(result,await Store.CheckDuplicate(Bob,id,check,Ct));
        Assert.Equal("not_found",(await Assert.ThrowsAsync<ArchiveProblem>(() =>
            Store.CheckDuplicate(Alice,id,check,Ct))).Code);
        Assert.Single(Files());
        Assert.Empty(Db.Unfinished());
        Assert.Single(new ArchiveHistory(Db,Catalog).Read(Bob,new(),Ct).Items);
    }

    [Fact]
    public async Task SameMessageIdWithOtherContentIsDecidedByTheUploadAndStaysAConflict()
    {
        await Save(Mail());
        var id = Guid.NewGuid();
        // Hashes alone cannot tell another mailbox's copy from another message.
        Assert.Null(await Store.CheckDuplicate(Alice,id,Check(Mail(subject:"Different")),Ct));
        Assert.Null(Db.Get(id));
        foreach (var other in new[] { Mail(subject:"Different"), Edited("Hei!","Hallo"),
            Edited("24 Nov 2026 07:18","24 Nov 2026 07:19"), Edited("Ola <ola@","Kari <kari@"),
            Edited("boundary=ARE","boundary=\"ARE\""), Edited("\r\nSubject:","\r\nSubject\t:") })
        {
            var issue = await Assert.ThrowsAsync<ArchiveProblem>(() => Save(other,actor:Bob));
            Assert.Equal("conflict",issue.Code);
        }
        Assert.Equal(Mail(),File.ReadAllBytes(Assert.Single(Files())));
        Assert.Empty(Files("*.part"));
    }

    static byte[] Edited(string from, string to)
    {
        var text = Encoding.UTF8.GetString(Mail());
        Assert.Contains(from,text);
        return Encoding.UTF8.GetBytes(text.Replace(from,to));
    }

    // What a second mailbox adds to its own copy of one message.
    static byte[] Delivered(byte[] mail, string hop = "mx2") => Encoding.UTF8.GetBytes(
        $"Received: from {hop}.test.invalid by mailbox.test.invalid;\r\n Tue, 24 Nov 2026 07:18:02 +0000\r\n" +
        "Authentication-Results: spf=pass smtp.mailfrom=test.invalid\r\n" +
        "X-MS-Exchange-Organization-Network-Message-Id: 3f0c\r\n" + Encoding.UTF8.GetString(mail)
            .Replace("Subject: P22 1087 Leveranse","SUBJECT:  P22 1087\r\n\tLeveranse"));

    [Fact]
    public async Task AnotherMailboxCopyOfAnArchivedMessageIsADuplicateNotAConflict()
    {
        var original = await Save(Mail(),phase:"design");
        var copy = Delivered(Mail());
        Assert.NotEqual(Hash(Mail()),Hash(copy));
        var id = Guid.NewGuid();
        // No operation before the bytes arrive, then one receipt for the file that exists.
        Assert.Null(await Store.CheckDuplicate(Bob,id,Check(copy),Ct));
        Assert.Null(Db.Get(id));
        var result = await Save(copy,id,Bob);
        Assert.Equal("duplicate",result.State);
        Assert.Equal(original.Path,result.Path);
        Assert.Equal("2-Prosjekteringsfase",result.PhaseName);
        Assert.Equal(Hash(Mail()),Db.Get(id)!.Digest);
        Assert.Equal(Mail(),File.ReadAllBytes(Assert.Single(Files())));
        Assert.Empty(Files("*.part"));
        Assert.Empty(Db.Unfinished());
        Assert.Equal(result,await Store.Status(Bob, id, Ct));
        Assert.Single(new ArchiveHistory(Db,Catalog).Read(Bob,new(),Ct).Items);

        // The same request again, and its early check, lead back to the same receipt.
        Assert.Null(await Store.CheckDuplicate(Bob,id,Check(copy),Ct));
        Assert.Equal(result,await Save(copy,id,Bob));
        Assert.Equal(result,await Save(Delivered(Mail(),"mx3"),id,Bob));
        Assert.Equal("conflict",(await Assert.ThrowsAsync<ArchiveProblem>(() => Save(Edited("Hei!","Hallo"),id,Bob))).Code);
        Assert.Equal("conflict",(await Assert.ThrowsAsync<ArchiveProblem>(() =>
            Store.CheckDuplicate(Bob,id,Check(Mail("new@test.invalid"),"new@test.invalid"),Ct))).Code);
        // The original request never accepts other bytes under its own ID.
        Assert.Equal("conflict",(await Assert.ThrowsAsync<ArchiveProblem>(() => Save(copy,original.Id))).Code);
        Assert.Single(Files());
    }

    [Fact]
    public async Task AnotherCopyNeedsTheSameAccessAndAnIntactOriginal()
    {
        await Save(Mail(),phase:"design");
        var copy = Delivered(Mail());
        var config = S with { Grants=[new(Bob,[],new() { [Code]=[Phase] })] };
        var restricted = new Archive(config,new ProjectCatalog(config),Db,NullLogger<Archive>.Instance);
        var id = Guid.NewGuid();
        Assert.Equal("not_found",(await Assert.ThrowsAsync<ArchiveProblem>(() =>
            restricted.Save(Bob,id,Code,Phase,new MemoryStream(copy),Ct))).Code);
        Assert.Equal("failed",Db.Get(id)!.State);
        File.WriteAllBytes(Assert.Single(Files()),copy);
        Assert.Equal("review",(await Assert.ThrowsAsync<ArchiveProblem>(() => Save(copy,actor:Bob))).Code);
        Assert.Empty(Files("*.part"));
    }

    [Fact]
    public async Task IdentityCoversTheBodyAndNamingHeadersAndRefusesUnclearHeaderBlocks()
    {
        static async Task<string?> Identity(string text) =>
            await MessageFile.IdentityAsync(new MemoryStream(Encoding.Latin1.GetBytes(text)),Ct);
        const string head = "Message-ID: <a@b>\r\nDate: Tue, 24 Nov 2026 07:18:00 +0000\r\nFrom: a@b\r\nSubject: One\r\n";
        var identity = await Identity(head + "\r\nBody\r\n");
        Assert.Equal(64,identity!.Length);
        Assert.Equal(identity,await Identity("Received: x\r\n" + head + "X-Other: y\r\n\r\nBody\r\n"));
        Assert.Equal(identity,await Identity(head.Replace("Subject: One","subject:\tOne  ") + "\r\nBody\r\n"));
        Assert.Equal(identity,await Identity(head.Replace("\r\n","\n") + "\nBody\r\n"));
        Assert.Equal(await Identity(Encoding.UTF8.GetString(Mail())),await Identity(Encoding.UTF8.GetString(Delivered(Mail()))));
        foreach (var other in new[] { head + "\r\nBody\n", head + "\r\nbody\r\n", head + "\r\n\r\nBody\r\n",
            head.Replace("One","Two") + "\r\nBody\r\n", head + "Subject: One\r\n\r\nBody\r\n",
            head + "Content-Type: text/html\r\n\r\nBody\r\n", head + "Content-Transfer-Encoding: base64\r\n\r\nBody\r\n",
            head + "MIME-Version: 1.0\r\n\r\nBody\r\n", head.Replace("a@b>","a@c>") + "\r\nBody\r\n" })
            Assert.NotEqual(identity,await Identity(other));
        foreach (var unclear in new[] { head + "Body without an empty line", " folded first\r\n" + head + "\r\nBody",
            head + "No colon here\r\n\r\nBody", head + "Bad name: x\r\n\r\nBody", head + " \t\r\n\r\nBody",
            head + "Message-ID: <c@d>\r\n\r\nBody", head.Replace("Message-ID: <a@b>\r\n","") + "\r\nBody",
            "\r\n" + head + "\r\nBody", head + "X-Long: " + new string('x',300000) + "\r\n\r\nBody" })
            Assert.Null(await Identity(unclear));
        // A long body is read to its last byte.
        var large = head + "\r\n" + new string('x',700000);
        Assert.NotEqual(await Identity(large + "a"),await Identity(large + "b"));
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
