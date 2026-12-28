using Microsoft.Extensions.Logging.Abstractions;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace Arkiver.Tests;

public sealed class CorrectionTests : Fixture
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    Settings Policy(params string[] phases) => S with {
        Grants = [new(Alice, [Code]), phases.Length == 0
            ? new(Bob, [Code], MoveProjects: [Code])
            : new(Bob, [], new() { [Code] = phases }, [Code])]
    };
    Archive Operator(params string[] phases)
    {
        var s = Policy(phases);
        s.Validate();
        return new(s, new ProjectCatalog(s), Db, NullLogger<Archive>.Instance);
    }
    static MoveRequest To(MovePreview preview, string phase = "design") =>
        new(preview.OperationId, preview.Current.Id, phase, preview.Revision);

    [Fact]
    public void PermissionRequiresTwoExplicitPhasesAndOneProjectGrant()
    {
        Assert.False(S.CanMove(Alice));
        Assert.Throws<InvalidDataException>(() => Policy("sales").Validate());
        Assert.False(new Grant(Bob, [Code], MoveProjects: ["P24_0150"]).Valid());
        Assert.False(new Grant(Bob, [Code], MoveProjects: [Code, Code]).Valid());
        Policy("sales", "design").Validate();
    }

    [Fact]
    public async Task OnlyOperatorWithBothPhasesCanMoveAnotherEmployeesFile()
    {
        var id = (await Save(Mail())).Id;
        Assert.Equal(403, (await Assert.ThrowsAsync<ArchiveProblem>(() => Store.PreviewMove(Alice, id, Ct))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<ArchiveProblem>(() =>
            Operator("design", "purchase").PreviewMove(Bob, id, Ct))).Status);
        var op = Operator("sales", "design");
        var preview = await op.PreviewMove(Bob, id, Ct);
        Assert.Equal("design", Assert.Single(preview.Targets).Id);
        Assert.Equal(404, (await Assert.ThrowsAsync<ArchiveProblem>(() =>
            op.Move(Bob, Guid.NewGuid(), To(preview, "purchase"), Ct))).Status);
        await Assert.ThrowsAsync<ArchiveProblem>(() => op.Status(Bob, id, Ct));
        await Assert.ThrowsAsync<ArchiveProblem>(() => op.Move(Bob, Guid.NewGuid(), To(preview, Phase), Ct));
        var result = await op.Move(Bob, Guid.NewGuid(), To(preview), Ct);
        Assert.Equal("moved", result.State);
        Assert.Equal(result, op.MoveStatus(Bob, result.Id));
        Assert.Throws<ArchiveProblem>(() => op.MoveStatus(Alice, result.Id));
        Assert.Throws<ArchiveProblem>(() => Store.MoveStatus(Bob, result.Id));
        Assert.Throws<ArchiveProblem>(() => Operator("sales", "purchase").MoveStatus(Bob, result.Id));
        Assert.Equal("2-Prosjekteringsfase", (await op.Status(Alice, id, Ct)).PhaseName);
    }

    [Fact]
    public async Task MovePermissionsAreScopedPerProjectEvenForADuplicate()
    {
        var otherCode = "P24_0150";
        var s = S with { Grants = [new(Alice, [Code]), new(Bob, [Code, otherCode], MoveProjects: [otherCode])] };
        s.Validate();
        var op = new Archive(s, new ProjectCatalog(s), Db, NullLogger<Archive>.Instance);
        var first = await Save(Mail());
        var other = await op.Save(Bob, Guid.NewGuid(), Code, Phase, new MemoryStream(Mail()), Ct);
        Assert.True(s.CanMove(Bob));
        Assert.False(other.CanMove);
        Assert.False((await op.Status(Bob, other.Id, Ct)).CanMove);
        Assert.Equal(404, (await Assert.ThrowsAsync<ArchiveProblem>(() => op.PreviewMove(Bob, first.Id, Ct))).Status);
        await Assert.ThrowsAsync<ArchiveProblem>(() => op.Move(Bob, Guid.NewGuid(),
            new(other.Id, Phase, "design", Guid.Empty), Ct));
        Assert.Equal(first.Path, Db.Get(other.Id)!.Relative);
    }

    [Fact]
    public async Task TwoDifferentDestinationsFromOnePreviewCanOnlyCommitOnce()
    {
        var op = Operator();
        var receipt = await Save(Mail());
        var preview = await op.PreviewMove(Bob, receipt.Id, Ct);
        async Task<string> Attempt(string phase)
        {
            try { return (await op.Move(Bob, Guid.NewGuid(), To(preview, phase), Ct)).State; }
            catch (ArchiveProblem p) { return p.Code; }
        }
        var outcomes = await Task.WhenAll(Attempt("design"), Attempt("purchase"));
        Assert.Contains("moved", outcomes);
        Assert.Contains("stale_move", outcomes);
        Assert.Equal(Mail(), File.ReadAllBytes(Assert.Single(Files())));
        Assert.NotEqual(receipt.Path, (await op.Status(Alice, receipt.Id, Ct)).Path);
        Assert.Empty(Db.PendingMoves());
    }

    [Fact]
    public async Task OneRenameUpdatesEveryReceiptHistoryAndDuplicateWithoutChangingBytes()
    {
        var data = Mail();
        var first = await Save(data);
        var other = await Save(data, actor: Bob, phase: "purchase");
        var op = Operator();
        var preview = await op.PreviewMove(Bob, other.Id, Ct);
        var result = await op.Move(Bob, Guid.NewGuid(), To(preview), Ct);
        Assert.Equal("moved", result.State);
        Assert.Equal(Phase, Db.Get(first.Id)!.Requested);
        Assert.Equal("purchase", Db.Get(other.Id)!.Requested);
        var moved = await op.Status(Alice, first.Id, Ct);
        Assert.Equal(moved.Path, (await op.Status(Bob, other.Id, Ct)).Path);
        Assert.Equal(moved.Path, (await Save(data, first.Id)).Path);
        Assert.Equal(moved.Path, (await Save(data, actor: Bob)).Path);
        Assert.Equal(data, File.ReadAllBytes(Assert.Single(Files())));
        Assert.False(File.Exists(Path.Combine(S.ProjectRoot, first.Path)));
        Assert.Equal(Path.GetFileName(first.Path), Path.GetFileName(moved.Path));
        Assert.Equal("design", Assert.Single(Db.RecentUses(Bob)).Phase);
        var history = new ArchiveHistory(Db, Catalog);
        Assert.Empty(history.Read(Alice, new(Phase: Phase), Ct).Items);
        Assert.Equal(first.Id, Assert.Single(history.Read(Alice, new(Phase: "design"), Ct).Items).Id);
        Assert.Equal(2, history.Read(Bob, new(Phase: "design"), Ct).Items.Length);
        Assert.Equal(first.Path, Db.GetMove(result.Id)!.SourcePath);
        Assert.Equal(moved.Path, Db.GetMove(result.Id)!.TargetPath);
    }

    [Fact]
    public async Task SalesOnlyUserLosesAccessToTheirReceiptAfterMove()
    {
        var id = (await Save(Mail(), actor: Bob)).Id;
        var op = Operator();
        await op.Move(Bob, Guid.NewGuid(), To(await op.PreviewMove(Bob, id, Ct)), Ct);
        var limited = Policy("sales");
        var folders = new ProjectCatalog(limited);
        var store = new Archive(limited, folders, Db, NullLogger<Archive>.Instance);
        await Assert.ThrowsAsync<ArchiveProblem>(() => store.Status(Bob, id, Ct));
        Assert.Empty(new ArchiveHistory(Db, folders).Read(Bob, new(), Ct).Items);
        Assert.Empty(folders.Recent(Bob, Db.RecentUses(Bob), TestContext.Current.CancellationToken).Items);
    }

    [Fact]
    public async Task ReturningToOriginalPhaseDoesNotReviveAnOldPreviewOrReplayAMove()
    {
        var op = Operator();
        var id = (await Save(Mail())).Id;
        var old = To(await op.PreviewMove(Bob, id, Ct));
        var key = Guid.NewGuid();
        var results = await Task.WhenAll(op.Move(Bob, key, old, Ct), op.Move(Bob, key, old, Ct));
        Assert.Equal(results[0], results[1]);
        var back = To(await op.PreviewMove(Bob, id, Ct), Phase);
        await op.Move(Bob, Guid.NewGuid(), back, Ct);
        Assert.Equal(results[0], await op.Move(Bob, key, old, Ct));
        Assert.Equal("conflict", (await Assert.ThrowsAsync<ArchiveProblem>(() => op.Move(Bob, key, back, Ct))).Code);
        Assert.Equal("stale_move", (await Assert.ThrowsAsync<ArchiveProblem>(() =>
            op.Move(Bob, Guid.NewGuid(), old, Ct))).Code);
        Assert.Equal(Phase, Db.Get(id)!.Phase);
        Assert.Single(Files());
    }

    [Fact]
    public async Task FoldersWithDifferentWindowsRightsBlockTheMove()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("NTFS rights exist on Windows only.");
            return;
        }
        var op = Operator();
        var id = (await Save(Mail())).Id;
        var request = To(await op.PreviewMove(Bob, id, Ct));
        var folder = new DirectoryInfo(Path.Combine(ProjectDir, "2-Prosjekteringsfase"));
        var rule = new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null), FileSystemRights.Read,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Deny);
        var rights = folder.GetAccessControl(AccessControlSections.Access);
        rights.AddAccessRule(rule);
        folder.SetAccessControl(rights);
        Assert.Equal("acl_mismatch", (await Assert.ThrowsAsync<ArchiveProblem>(() =>
            op.Move(Bob, Guid.NewGuid(), request, Ct))).Code);
        Assert.Equal("1-Salsfase", (await op.Status(Alice, id, Ct)).PhaseName);
        Assert.Empty(folder.GetFiles());
        rights = folder.GetAccessControl(AccessControlSections.Access);
        rights.RemoveAccessRule(rule);
        folder.SetAccessControl(rights);
        // Equal rights again, although only one of the folders has ever been changed.
        var other = new FileInfo(Path.Combine(folder.FullName, "probe.txt"));
        File.WriteAllText(other.FullName, "");
        Assert.Equal(Archive.Rights(new FileInfo(Assert.Single(Files())).GetAccessControl()), Archive.Rights(other.GetAccessControl()));
        other.Delete();
        Assert.Equal("moved", (await op.Move(Bob, Guid.NewGuid(), request, Ct)).State);
    }

    [Theory]
    [InlineData("tamper", "review")]
    [InlineData("occupied", "target_exists")]
    [InlineData("missing-phase", "not_found")]
    public async Task RechecksSourceAndTargetAtCommit(string mode, string expected)
    {
        var op = Operator();
        var first = await Save(Mail());
        var request = To(await op.PreviewMove(Bob, first.Id, Ct));
        var source = Assert.Single(Files());
        var target = Path.Combine(Catalog.Destination(Bob, Code, "design"), Path.GetFileName(source));
        if (mode == "tamper") File.WriteAllText(source, "changed");
        if (mode == "occupied") File.WriteAllText(target, "existing");
        if (mode == "missing-phase") Directory.Delete(Path.GetDirectoryName(target)!);
        Assert.Equal(expected, (await Assert.ThrowsAsync<ArchiveProblem>(() =>
            op.Move(Bob, Guid.NewGuid(), request, Ct))).Code);
        Assert.True(File.Exists(source));
        if (mode == "occupied") Assert.Equal("existing", File.ReadAllText(target));
        Assert.Empty(Db.PendingMoves());
    }

    [Theory]
    [InlineData("source", "aborted")]
    [InlineData("target", "moved")]
    [InlineData("both", "review")]
    [InlineData("neither", "review")]
    [InlineData("wrong-hash", "review")]
    [InlineData("revoked", "review")]
    public async Task RestartOnlyReconcilesOneIntactCopy(string location, string expected)
    {
        var op = Operator();
        var id = (await Save(Mail())).Id;
        var r = Db.Get(id)!;
        var source = Assert.Single(Files());
        var target = Path.Combine(Catalog.Destination(Bob, Code, "design"), Path.GetFileName(source));
        var key = Guid.NewGuid();
        Db.PrepareMove(new(key, id, Bob, Code, r.Digest, Phase, "design", r.Relative,
            Path.GetRelativePath(S.ProjectRoot, target), Guid.Empty, "pending"));
        if (location == "both") File.Copy(source, target);
        if (location == "neither") File.Delete(source);
        if (location is "target" or "wrong-hash" or "revoked") File.Move(source, target);
        if (location == "wrong-hash") File.WriteAllText(target, "changed");
        var files = Files();
        Assert.Equal("review", (await Assert.ThrowsAsync<ArchiveProblem>(() => op.Status(Alice, id, Ct))).Code);
        Assert.Empty(Db.RecentUses(Alice));
        var checker = location == "revoked" ? Store : op;
        await checker.Recover();
        await checker.Recover();
        Assert.Equal(expected, Db.GetMove(key)!.State);
        Assert.Equal(files, Files());
        Assert.Empty(Db.PendingMoves());
        if (expected == "review")
        {
            Assert.Empty(new ArchiveHistory(Db, Catalog).Read(Alice, new(), Ct).Items);
            Assert.Equal("review", (await Assert.ThrowsAsync<ArchiveProblem>(() =>
                op.CheckDuplicate(Alice, Guid.NewGuid(), new(Code, Phase,
                    Convert.ToHexString(SHA256.HashData(Mail())), null), Ct))).Code);
            await Assert.ThrowsAsync<ArchiveProblem>(() => op.PreviewMove(Bob, id, Ct));
        }
        else
        {
            var result = await op.Status(Alice, id, Ct);
            Assert.Equal(expected == "moved" ? "2-Prosjekteringsfase" : "1-Salsfase", result.PhaseName);
        }
    }
}
