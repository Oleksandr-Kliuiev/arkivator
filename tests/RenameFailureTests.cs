using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Arkiver.Pilot;
using Microsoft.Extensions.Logging;

namespace Arkiver.Tests;

// A rename that fails must never leave the message locked out of its project.
public sealed class RenameFailureTests : Fixture
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    string Folder => Path.Combine(ProjectDir, "1-Salsfase");

    // A folder without write access refuses the rename. On Windows the same refusal comes from
    // the right to delete, on the file and through its folder: a rename needs one of them.
    static void Allow(string folder, bool writing)
    {
        if (OperatingSystem.IsWindows())
        {
            Refuse(new DirectoryInfo(folder), FileSystemRights.DeleteSubdirectoriesAndFiles, !writing);
            foreach (var part in new DirectoryInfo(folder).GetFiles("*.part")) Refuse(part, FileSystemRights.Delete, !writing);
            return;
        }
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute |
            (writing ? UnixFileMode.UserWrite : UnixFileMode.None));
    }

    [SupportedOSPlatform("windows")]
    static void Refuse(FileSystemInfo item, FileSystemRights right, bool refuse)
    {
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, right, AccessControlType.Deny);
        void Change(FileSystemSecurity rules)
        {
            if (refuse) rules.AddAccessRule(rule);
            else rules.RemoveAccessRule(rule);
        }
        if (item is DirectoryInfo folder)
        {
            var rules = folder.GetAccessControl(AccessControlSections.Access);
            Change(rules);
            folder.SetAccessControl(rules);
        }
        else if (item is FileInfo file)
        {
            var rules = file.GetAccessControl(AccessControlSections.Access);
            Change(rules);
            file.SetAccessControl(rules);
        }
    }

    sealed class Captured(Action<string> seen) : ILogger<Archive>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> format) => seen(format(state, error));
    }

    // The part file is created before the first read. Only then is the folder closed,
    // so the upload itself succeeds and the rename is the step that fails.
    sealed class ClosesFolder(byte[] mail, string folder) : MemoryStream(mail)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            Allow(folder, false);
            return base.ReadAsync(buffer, ct);
        }
    }

    BackupReport Audit()
    {
        var copy = Path.Combine(Root, "copy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(copy);
        File.Copy(Path.Combine(S.LedgerDirectory, "arkiver.sqlite"), Path.Combine(copy, "arkiver.sqlite"));
        return BackupAudit.Read(S.ProjectRoot, copy);
    }

    List<string> Outcomes(Guid id)
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder {
            DataSource = Path.Combine(S.LedgerDirectory, "arkiver.sqlite"), Pooling = false,
            Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT outcome FROM audit WHERE operation=@id ORDER BY rowid";
        cmd.Parameters.AddWithValue("@id", id.ToString());
        using var row = cmd.ExecuteReader();
        var outcomes = new List<string>();
        while (row.Read()) outcomes.Add(row.GetString(0));
        return outcomes;
    }

    [Fact]
    public async Task ShortLockOnTheNewFileIsRetriedAndTheMailIsArchived()
    {
        var messages = new List<string>();
        var store = new Archive(S, Catalog, Db, new Captured(text =>
        {
            messages.Add(text);
            if (text.StartsWith("Retrying rename", StringComparison.Ordinal)) Allow(Folder, true);
        }));
        var id = Guid.NewGuid();
        var saved = await store.Save(Alice, id, Code, Phase, new ClosesFolder(Mail(), Folder), Ct);
        Assert.Equal("ready", saved.State);
        Assert.Single(messages, m => m.StartsWith("Retrying rename", StringComparison.Ordinal));
        Assert.Equal(Mail(), File.ReadAllBytes(Assert.Single(Files())));
        Assert.Empty(Files("*.part"));
        Assert.Empty(Db.Unfinished());
        Assert.Equal(saved, await store.Status(Alice, id, Ct));
        Assert.True(Audit().Passed);
    }

    [Fact]
    public async Task RenameThatNeverSucceedsIsAFailedUploadAndBlocksNobody()
    {
        var messages = new List<string>();
        var store = new Archive(S, Catalog, Db, new Captured(messages.Add));
        var id = Guid.NewGuid();
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                store.Save(Alice, id, Code, Phase, new ClosesFolder(Mail(), Folder), Ct));
        }
        finally { Allow(Folder, true); }

        // Nothing was archived, so nothing is reserved: no key, digest or file name.
        Assert.Equal(new Receipt(id, Alice, Code, Phase, Phase, "", "", "", "failed"), Db.Get(id));
        Assert.Equal(["receiving", "pending", "failed"], Outcomes(id));
        Assert.Empty(Files());
        Assert.Equal(4, messages.Count(m => m.StartsWith("Retrying rename", StringComparison.Ordinal)));
        var settled = Assert.Single(messages, m => m.Contains("settled as failed", StringComparison.Ordinal));
        Assert.Contains("UnauthorizedAccessException", settled);
        Assert.DoesNotContain("Ola", string.Join('\n', messages));
        Assert.DoesNotContain(Root, string.Join('\n', messages));
        Assert.Equal("failed", (await Assert.ThrowsAsync<ArchiveProblem>(() => store.Status(Alice, id, Ct))).Code);
        Assert.Equal("failed", (await Assert.ThrowsAsync<ArchiveProblem>(() => Save(Mail(), id))).Code);

        // The same employee, a colleague and a restart all see an ordinary archive again.
        var again = await Save(Mail());
        Assert.Equal("ready", again.State);
        Assert.Equal("duplicate", (await Save(Mail(), actor: Bob)).State);
        // The closed folder also kept the part file. Startup removes it.
        Assert.Single(Files("*.part"));
        await store.Recover();
        Assert.Empty(Files("*.part"));
        Assert.Empty(Db.Unfinished());
        Assert.Equal(again, await store.Status(Alice, again.Id, Ct));
        var audit = Audit();
        Assert.True(audit.Passed, System.Text.Json.JsonSerializer.Serialize(audit));
        Assert.Equal(1, audit.FailedUploads);
    }

    // The ledger exactly as a stop leaves it after the name is reserved and before the rename.
    Receipt Reserved(Guid id, byte[] mail, string messageId = "are@test.invalid")
    {
        var relative = Path.GetRelativePath(S.ProjectRoot,
            Path.Combine(Folder, $"2026-11-24_0818_Ola_P22_1087_Leveranse_{id.ToString("N")[..10]}.eml"));
        var receipt = new Receipt(id, Alice, Code, Phase, Phase,
            "id:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(messageId))),
            Convert.ToHexString(SHA256.HashData(mail)), relative, "pending");
        Db.Record(receipt with { Key = "", Digest = "", Relative = "", State = "receiving" }, true);
        Db.Record(receipt, false);
        return receipt;
    }

    [Fact]
    public async Task StopBetweenReservationAndRenameIsAFailedUploadAfterRestart()
    {
        var id = Guid.NewGuid();
        var part = Guid.NewGuid();
        var temp = Path.Combine(Folder, $".arkiver-{part:N}.part");
        File.WriteAllBytes(temp, Mail());
        Db.Track(new(part, Alice, Code, Phase, Path.GetRelativePath(S.ProjectRoot, temp)));
        Reserved(id, Mail());

        await Store.Recover();
        Assert.Equal(new Receipt(id, Alice, Code, Phase, Phase, "", "", "", "failed"), Db.Get(id));
        Assert.Empty(Files("*"));
        Assert.Empty(Db.Unfinished());
        Assert.Equal("ready", (await Save(Mail())).State);
        Assert.True(Audit().Passed);
    }

    [Fact]
    public async Task ReviewSettlesWithoutItOnceTheFolderGivesAnAnswer()
    {
        // A file that cannot be confirmed still needs a person.
        var saved = await Save(Mail());
        var path = Assert.Single(Files());
        var record = Db.Get(saved.Id)!;
        File.WriteAllText(path, "changed");
        Db.Record(record with { State = "pending" }, false);
        await Store.Recover();
        Assert.Equal("review", Db.Get(saved.Id)!.State);
        Assert.Equal("review", (await Assert.ThrowsAsync<ArchiveProblem>(() => Store.Status(Alice, saved.Id, Ct))).Code);
        Assert.Equal(["receiving", "pending", "ready", "pending", "review"], Outcomes(saved.Id));

        // Readable again with the recorded digest: the next status check confirms it.
        File.WriteAllBytes(path, Mail());
        Assert.Equal(saved, await Store.Status(Alice, saved.Id, Ct));
        Assert.Equal("ready", Db.Get(saved.Id)!.State);
        Assert.Equal("duplicate", (await Save(Mail(), actor: Bob)).State);

        // Gone from the reserved name: a colleague's upload archives the message anew.
        var id = Guid.NewGuid();
        var other = Mail("other@test.invalid");
        var lost = Reserved(id, other, "other@test.invalid");
        Db.Record(lost with { State = "review" }, false);
        Assert.NotNull(Db.Match(Code, lost.Key, lost.Digest));
        var copy = await Save(other, actor: Bob);
        Assert.Equal("ready", copy.State);
        Assert.Equal("failed", Db.Get(id)!.State);
        Assert.Equal("failed", (await Assert.ThrowsAsync<ArchiveProblem>(() => Store.Status(Alice, id, Ct))).Code);
        Assert.Equal(2, Files().Length);
    }

    [Fact]
    public async Task ReviewIsRecheckedAtStartupAndDoesNotDependOnTheEmployeeStillHavingAccess()
    {
        var id = Guid.NewGuid();
        var receipt = Reserved(id, Mail());
        Db.Record(receipt with { State = "review" }, false);
        File.WriteAllBytes(Path.Combine(S.ProjectRoot, receipt.Relative), Mail());
        var without = S with { Grants = [new(Bob, [Code])] };
        var restarted = new Archive(without, new ProjectCatalog(without), Db, Microsoft.Extensions.Logging.Abstractions.NullLogger<Archive>.Instance);
        await restarted.Recover();
        Assert.Equal("ready", Db.Get(id)!.State);
        Assert.Equal("not_found", (await Assert.ThrowsAsync<ArchiveProblem>(() => restarted.Status(Alice, id, Ct))).Code);
    }

    [Fact]
    public async Task ConsoleListsWhatWaitsAndReleasesAChangedFileWithoutTouchingIt()
    {
        var id = Guid.NewGuid();
        var record = Reserved(id, Mail());
        var path = Path.Combine(S.ProjectRoot, record.Relative);
        File.WriteAllText(path, "changed by hand");
        await Store.Recover();
        Assert.Equal("review", Db.Get(id)!.State);

        // The listing needs no lock: the fixture's ledger stands in for the running service.
        var open = await LocalReview.Read(S);
        Assert.Empty(open.Moves);
        var elsewhere = S with { LedgerDirectory = Directory.CreateDirectory(Path.Combine(Root, "empty")).FullName };
        await Assert.ThrowsAsync<InvalidDataException>(() => LocalReview.Read(elsewhere));
        await Assert.ThrowsAsync<InvalidDataException>(() => LocalReview.Release(elsewhere, id));
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere.LedgerDirectory));
        Assert.Equal(new ReviewItem(id, Code, Phase, "changed", record.Relative), Assert.Single(open.Operations));
        await Assert.ThrowsAsync<IOException>(() => LocalReview.Release(S, id));
        Assert.Equal("review", (await Assert.ThrowsAsync<ArchiveProblem>(() => Save(Mail(), actor: Bob))).Code);

        var failed = new Receipt(id, Alice, Code, Phase, Phase, "", "", "", "failed");
        Assert.Equal((failed, true), await Store.Release(id));
        Assert.Equal(failed, Db.Get(id));
        Assert.Equal(["receiving", "pending", "review", "released"], Outcomes(id));
        Assert.Equal("changed by hand", File.ReadAllText(path));
        Assert.Empty((await LocalReview.Read(S)).Operations);
        // Nothing left to release, and no other state is ever touched.
        Assert.Equal((failed, false), await Store.Release(id));
        await Assert.ThrowsAsync<ArchiveProblem>(() => Store.Release(Guid.NewGuid()));

        var again = await Save(Mail(), actor: Bob);
        Assert.Equal("ready", again.State);
        Assert.NotEqual(record.Relative, again.Path);
        Assert.Equal((Db.Get(again.Id)!, false), await Store.Release(again.Id));
        // The backup check accepts the trail and points at the file IT still has to remove.
        Assert.Equal(["untracked_eml"], Audit().Counts.Keys);
        File.Delete(path);
        Assert.True(Audit().Passed);
    }

    [Fact]
    public async Task ConsoleTellsAFolderProblemFromAFileProblem()
    {
        var id = Guid.NewGuid();
        var receipt = Reserved(id, Mail());
        Db.Record(receipt with { State = "review" }, false);
        Assert.Equal("absent", Assert.Single((await LocalReview.Read(S)).Operations).Finding);
        File.WriteAllBytes(Path.Combine(S.ProjectRoot, receipt.Relative), Mail());
        Assert.Equal("intact", Assert.Single((await LocalReview.Read(S)).Operations).Finding);
        var away = Path.Combine(Root, "elsewhere");
        Directory.Move(ProjectDir, away);
        Assert.Equal("folder", Assert.Single((await LocalReview.Read(S)).Operations).Finding);
        // A project folder that is not there is no evidence that the file is gone.
        await Store.Recover();
        Assert.Equal("review", Db.Get(id)!.State);
        // Under another name it is the same project, and the file settles the operation.
        Directory.Move(away, ProjectDir + " AS");
        await Store.Recover();
        Assert.Equal("ready", Db.Get(id)!.State);
    }

    [Fact]
    public void LoggedCauseNamesNoFileOrPerson()
    {
        Exception thrown;
        try { throw new IOException("C:\\Prosjekter\\P22_1087\\2026_Ola_Hemmelig.eml is in use", unchecked((int)0x80070020)); }
        catch (IOException e) { thrown = e; }
        var text = Fault.Describe(new InvalidOperationException("Ola", thrown));
        Assert.Equal("InvalidOperationException 0x80131509 <- IOException 0x80070020", text);
        Assert.Contains("ArchiveProblem 409 review", Fault.Describe(ArchiveProblem.Review()));
        Assert.EndsWith(" at Tests.RenameFailureTests.LoggedCauseNamesNoFileOrPerson", Fault.Describe(thrown));
        // A lambda or iterator is reported as the method that contains it.
        try { new[] { 1 }.Select<int, int>(_ => throw new IOException("inner")).ToArray(); }
        catch (IOException e) { thrown = e; }
        Assert.EndsWith(" at Tests.RenameFailureTests.LoggedCauseNamesNoFileOrPerson", Fault.Describe(thrown));
    }
}
