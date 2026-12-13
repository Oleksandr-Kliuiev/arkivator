using Microsoft.Data.Sqlite;

namespace Arkiver.Tests;

public sealed class HistoryTests : Fixture
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    ArchiveHistory History => new(Db,Catalog);

    [Fact]
    public async Task OnlyOwnConfirmedRowsWithEffectivePhaseAndProjectFilter()
    {
        var saved = await Save(Mail(),phase:"design");
        var other = await Save(Mail(),actor:Bob);
        foreach (var state in new[] { "failed","review","receiving","pending" })
        {
            var id = Guid.NewGuid();
            Db.Record(new(id,Alice,Code,Phase,Phase,id.ToString(),"","",state),true);
        }
        var alice = Assert.Single(History.Read(Alice,new(Project:"eksEM"),Ct).Items);
        Assert.Equal(saved.Id,alice.Id);
        Assert.Equal(Path.GetFileName(saved.Path),alice.FileName);
        var bob = Assert.Single(History.Read(Bob,new(Project:"22-10",Phase:"design"),Ct).Items);
        Assert.Equal(other.Id,bob.Id);
        Assert.Equal("duplicate",bob.State);
        Assert.Equal("2-Prosjekteringsfase",bob.PhaseName);
        Assert.Empty(History.Read(Bob,new(Phase:Phase),Ct).Items);
        Assert.Empty(History.Read(Alice,new(Project:"Fjord"),Ct).Items);
        Assert.Empty(History.Read(Alice,new(Before:other.Id),Ct).Items);
    }

    [Fact]
    public async Task PaginationIsStableAcrossNewWritesAndSkipsInaccessibleBatches()
    {
        var first = await Save(Mail());
        for (var n=0; n<11; n++) await Save(Mail());
        for (var n=0; n<51; n++)
        {
            var id = Guid.NewGuid();
            Db.Record(new(id,Alice,"P26_8888",Phase,Phase,"","","hidden.eml","duplicate"),true);
        }
        var page = History.Read(Alice,new(),Ct);
        Assert.Equal(10,page.Items.Length);
        Assert.Equal(page.Items[^1].Id,page.Next);
        await Save(Mail());
        var more = History.Read(Alice,new(Before:page.Next),Ct);
        Assert.Equal(2,more.Items.Length);
        Assert.Null(more.Next);
        Assert.Equal(first.Id,more.Items[^1].Id);
        Assert.Empty(more.Items.Select(i=>i.Id).Intersect(page.Items.Select(i=>i.Id)));
    }

    [Fact]
    public async Task RevocationMissingFileAndAmbiguousFolderHideHistory()
    {
        await Save(Mail());
        var cfg = S with { Grants=[new(Alice,[],new() { [Code]=["design"] })] };
        Assert.Empty(new ArchiveHistory(Db,new ProjectCatalog(cfg)).Read(Alice,new(),Ct).Items);
        var extra = Directory.CreateDirectory(Path.Combine(S.ProjectRoot,Code+" Other"));
        Assert.Empty(History.Read(Alice,new(),Ct).Items);
        extra.Delete();
        Assert.Single(History.Read(Alice,new(),Ct).Items);
        File.Delete(Assert.Single(Files()));
        Assert.Empty(History.Read(Alice,new(),Ct).Items);
    }

    [Theory]
    [InlineData("2026-03-29","2026-03-28 22:59:59","2026-03-28 23:00:00","2026-03-29 21:59:59","2026-03-29 22:00:00")]
    [InlineData("2026-10-25","2026-10-24 21:59:59","2026-10-24 22:00:00","2026-10-25 22:59:59","2026-10-25 23:00:00")]
    public async Task FiltersConfirmationDateInOslo(string date, string prior, string start, string last, string after)
    {
        var mail = await Save(Mail());
        using var db = new SqliteConnection($"Data Source={Path.Combine(S.LedgerDirectory,"arkiver.sqlite")};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE audit SET at=@at WHERE outcome='ready'";
        foreach (var time in new[] { prior,start,last,after })
        {
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("@at",time);
            Assert.Equal(1,cmd.ExecuteNonQuery());
            var page = History.Read(Alice,new(Date:date),Ct);
            if (time==prior || time==after) Assert.Empty(page.Items);
            else
            {
                var hit = Assert.Single(page.Items);
                Assert.Equal(mail.Id,hit.Id);
                Assert.Equal(date,hit.ArchivedAt.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture));
            }
        }
    }

    [Fact]
    public void InvalidFiltersCannotBroadenHistory()
    {
        foreach (var filter in new HistoryFilter[] { new(Date:"2026-02-29"),new(Phase:"*"),
            new(Project:"*"),new(Before:Guid.Empty),new(Project:new string('x',65)) })
            Assert.Equal(400,Assert.Throws<ArchiveProblem>(() => History.Read(Alice,filter,Ct)).Status);
    }
}
