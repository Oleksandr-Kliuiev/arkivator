namespace Arkiver.Tests;

public sealed class ProjectSuggestionsTests : Fixture
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    string Add(string name, string phase = "1-Salsfase") =>
        Directory.CreateDirectory(Path.Combine(S.ProjectRoot, name, phase)).FullName;

    ProjectCatalog For(params string[] codes) =>
        new(S with { Grants = [new(Alice, codes)] });

    void Record(string code, string state = "ready", string phase = Phase, Guid? actor = null)
    {
        var id = Guid.NewGuid();
        Db.Record(new(id, actor ?? Alice, code, phase, phase, id.ToString(), "digest", "file.eml", state), true);
    }

    [Fact]
    public void PartialNumbersAndNorwegianNamesAreLiteral()
    {
        Add("p24_0150 Sørfjorden Ås");
        Add("P24_01501 Sørfjorden Kontroll");
        var projects = For("P24_0150",Code);
        foreach (var text in new[] { " P24-01 ", "24 01", "0150", "p240", "FJORD", "sør", "A\u030As" })
            Assert.Equal("P24_0150", Assert.Single(projects.Search(Alice, text, Ct).Items).Code);
        Assert.Empty(projects.Search(Alice, "P24_01501", Ct).Items);
        Assert.Empty(projects.Search(Alice, "Fjord*", Ct).Items);
        Assert.Empty(projects.Search(Alice, "../Eksempel", Ct).Items);
        Assert.Throws<ArchiveProblem>(() => projects.Resolve(Alice,"Fjord"));
    }

    [Fact]
    public void InvalidSearchDoesNotListDirectories()
    {
        foreach (var text in new[] { null," ","E","--", " \nEk",new string('E',65) })
            Assert.Equal("invalid_search", Assert.Throws<ArchiveProblem>(() => Catalog.Search(Alice, text, Ct)).Code);
    }

    [Fact]
    public void AmbiguousProjectsAreExcludedBeforeMatchingEitherName()
    {
        Record(Code);
        Add("P22_1087 Duplicate");
        Assert.Empty(Catalog.Search(Alice, "Eksem", Ct).Items);
        Assert.Empty(Catalog.Search(Alice, "Duplicate", Ct).Items);
        Assert.Empty(Catalog.Recent(Alice, Db.RecentUses(Alice), Ct).Items);
    }

    [Fact]
    public void MatchesRequireCurrentAccessToAnExistingUnlinkedPhase()
    {
        var folder = Add("P24_0150 Fjord");
        Record("P24_0150");
        var recent = Db.RecentUses(Alice);
        var restricted = new ProjectCatalog(S with { Grants = [
            new(Alice,[],new() { ["P24_0150"] = ["design"] })] });
        foreach (var catalog in new[] { Catalog, restricted })
        {
            Assert.Empty(catalog.Search(Alice, "Fjord", Ct).Items);
            Assert.Empty(catalog.Recent(Alice, recent, Ct).Items);
        }
        var allowed = For("P24_0150");
        Assert.Single(allowed.Search(Alice, "Fjord", Ct).Items);
        Directory.Delete(folder);
        Directory.CreateSymbolicLink(folder,S.LedgerDirectory);
        try
        {
            Assert.Empty(allowed.Search(Alice, "Fjord", Ct).Items);
            Assert.Empty(allowed.Recent(Alice, recent, Ct).Items);
        }
        finally { Directory.Delete(folder); }
    }

    [Fact]
    public void SearchLimitAndMoreFlagCountOnlyVisibleProjects()
    {
        var codes = Enumerable.Range(0,12).Select(n => $"P25_{n:D4}").ToArray();
        foreach (var code in codes.Reverse()) Add(code+" Fjord");
        var first = For(codes[..10]).Search(Alice, "Fjord", Ct);
        Assert.Equal(codes[..10],first.Items.Select(p => p.Code).ToArray());
        Assert.False(first.HasMore);
        var more = For(codes).Search(Alice, "Fjord", Ct);
        Assert.True(more.HasMore);
        Assert.Equal(first.Items,more.Items);
    }

    [Fact]
    public void RecentUsesFiveDistinctAllowedProjectsInConfirmationOrder()
    {
        var codes = Enumerable.Range(0,8).Select(n => $"P26_{n:D4}").ToArray();
        foreach (var code in codes)
        {
            Add(code + " Nord");
            Record(code);
        }
        Record(codes[1],"duplicate");
        Record(codes[2],"failed");
        Record(codes[2],"receiving");
        Record(codes[2],"review");
        Record(codes[0],actor:Bob);
        var visible = For(codes[..7]);
        var recent = visible.Recent(Alice, Db.RecentUses(Alice), Ct);
        Assert.Equal(new[]{codes[1],codes[6],codes[5],codes[4],codes[3]},recent.Items.Select(p=>p.Code).ToArray());
        Assert.Equal(codes[0],Assert.Single(Db.RecentUses(Bob)).Code);
        Assert.Empty(Db.RecentUses(Guid.NewGuid()));
    }

    [Fact]
    public async Task RevokingJustThePreviouslyUsedPhaseHidesItFromRecents()
    {
        await Save(Mail());
        var designOnly = new ProjectCatalog(S with { Grants = [
            new(Alice,[],new() { [Code] = ["design"] })] });
        Assert.Single(designOnly.Search(Alice, "Eksem", Ct).Items);
        Assert.Empty(designOnly.Recent(Alice, Db.RecentUses(Alice), Ct).Items);
        await Save(Mail("second@example.invalid"),phase:"design");
        Assert.Single(designOnly.Recent(Alice, Db.RecentUses(Alice), Ct).Items);
        var current = For("P24_0150");
        Assert.Empty(current.Recent(Alice, Db.RecentUses(Alice), Ct).Items);
        Assert.Empty(current.Search(Alice, "Eksem", Ct).Items);
    }
}
