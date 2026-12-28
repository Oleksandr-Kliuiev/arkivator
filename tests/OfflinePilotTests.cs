using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arkiver.Pilot;
using MimeKit;

namespace Arkiver.Tests;

public sealed class OfflinePilotTests : Fixture
{
    readonly Series run = Series.Create(Code);

    [Fact]
    public void TwelveIndependentCasesCoverClientsNetworksDirectionsAndPhases()
    {
        var all = run.Cases();
        Assert.Equal(12, all.Length);
        Assert.Equal(12, all.DistinctBy(c => (c.Client, c.Network, c.Folder)).Count());
        Assert.Equal(12, all.DistinctBy(c => c.Tag).Count());
        Assert.Equal(3, all.DistinctBy(c => c.Client).Count());
        Assert.Equal(6, all.Count(c => c.Network == "VPN"));
        Assert.Equal(6, all.Count(c => c.Folder == "Innboks"));
        foreach (var p in ProjectCatalog.StandardPhases) Assert.Equal(4, all.Count(c => c.Phase == p));
        Assert.NotEqual(run.Run, Series.Create(Code).Run);
        Assert.Equal("P24_0150", Series.Create("p24-0150").Project);
        Assert.Throws<ArchiveProblem>(() => Series.Create("P22_10870"));
        Assert.Throws<InvalidDataException>(() => new Series("01234../89", Code).Cases());
    }

    [Fact]
    public void KitIsNewOnlyAndJournalStartsUnverified()
    {
        var output = Path.Combine(Root, "Cases");
        Kit.Write(output, run);
        Assert.Equal(run, Series.Read(output));
        var journal = File.ReadAllLines(Path.Combine(output, "Resultater.csv"));
        Assert.Equal(13, journal.Length);
        Assert.All(journal.Skip(1), row => Assert.EndsWith(";Ikke testet;", row));
        var html = File.ReadAllText(Path.Combine(output, "Start.html"));
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("href=\"https", html);
        foreach (var sample in run.Cases())
        {
            Assert.Contains(sample.Tag, html);
            var source = Path.Combine(output, sample.Id);
            using var msg = MimeMessage.Load(Path.Combine(source, "Eksempel.eml"), TestContext.Current.CancellationToken);
            Assert.Equal(sample.Subject, msg.Subject);
            Assert.EndsWith("@example.invalid", msg.MessageId);
            Assert.Contains(sample.Tag, msg.TextBody);
            Assert.Equal(sample.ExtraAttachment ? 2 : 1, msg.Attachments.Count());
        }
        foreach (var line in File.ReadAllLines(Path.Combine(output, "SHA256SUMS")))
        {
            var parts = line.Split("  ");
            var file = File.ReadAllBytes(Path.Combine(output, parts[1]));
            Assert.Equal(parts[0], Convert.ToHexString(SHA256.HashData(file)));
        }
        File.WriteAllText(Path.Combine(output, "Resultater.csv"), "existing");
        Assert.Throws<IOException>(() => Kit.Write(output, Series.Create(Code)));
        Assert.Equal("existing", File.ReadAllText(Path.Combine(output, "Resultater.csv")));
    }

    [Fact]
    public async Task SelfTestUsesPrivateStorageAndLeavesTheArchiveAlone()
    {
        var report = await OfflineTest.Run(TestContext.Current.CancellationToken);
        Assert.True(report.Passed, report.Failure);
        Assert.Equal(9, report.Checks.Length);
        Assert.True(report.Checks.Last() is { Name: "cleanup", Passed: true });
        Assert.False(report.ServiceAccountAndOutlookVerified);
        Assert.Empty(Files());
        Assert.Empty(Db.RecentUses(Alice));
        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain(".eml", json);
        Assert.DoesNotContain(Path.GetTempPath(), json);
    }

    async Task<string> SaveCase(Sample sample)
    {
        var result = await Save(sample.Message(), phase: sample.Phase.Id);
        return Path.Combine(S.ProjectRoot, result.Path);
    }

    [Fact]
    public async Task OnlyMatchingSeriesCountsAndResultsAreReadOnly()
    {
        foreach (var c in run.Cases()) await SaveCase(c);
        var other = await Save(Mail());
        var files = Files().ToDictionary(x => x, x => File.GetLastWriteTimeUtc(x));
        var result = Verification.Read(run, ProjectDir);
        Assert.True(result.AllFilesVerified);
        Assert.False(result.OutlookAndNetworkVerified);
        Assert.Equal(12, result.Verified);
        var text = JsonSerializer.Serialize(result);
        foreach (var value in new[] { Root, other.Path, Code, Alice.ToString(), "example.invalid", ".eml" })
            Assert.DoesNotContain(value, text);
        Assert.Equal(0, Verification.Read(Series.Create(Code), ProjectDir).Verified);
        Assert.Equal(files, Files().ToDictionary(x => x, x => File.GetLastWriteTimeUtc(x)));
        Assert.Throws<InvalidDataException>(() => Verification.Read(run, Path.Combine(S.ProjectRoot, Code + "0 Kontroll")));
    }

    [Fact]
    public async Task ReportIdentifiesMissingExtraWrongPhaseAndLinkedFiles()
    {
        var samples = run.Cases();
        var original = await SaveCase(samples[0]);
        File.Copy(original, original + ".eml");
        var moved = await SaveCase(samples[1]);
        File.Move(moved, Path.Combine(Catalog.Destination(Alice, Code, Phase), Path.GetFileName(moved)));
        var link = await SaveCase(samples[2]);
        File.Delete(link);
        File.CreateSymbolicLink(link, original);
        var result = Verification.Read(run, ProjectDir);
        Assert.Equal("multiple", result.Cases[0].Result);
        Assert.Equal("wrong_phase", result.Cases[1].Result);
        Assert.Equal("unreadable", result.Cases[2].Result);
        Assert.Equal("missing", result.Cases[3].Result);
        Assert.False(result.AllFilesVerified);
    }

    [Theory]
    [InlineData("pdf")]
    [InlineData("txt")]
    [InlineData("inline_image")]
    [InlineData("subject")]
    [InlineData("body")]
    public async Task ReplacedOrIncompleteContentNeverPasses(string changed)
    {
        var c = run.Cases().First(x => x.Inline && x.ExtraAttachment);
        var path = await SaveCase(c);
        using var message = MimeMessage.Load(new MemoryStream(File.ReadAllBytes(path)), TestContext.Current.CancellationToken);
        if (changed == "subject") message.Subject = "different";
        else if (changed == "body") message.Body = new TextPart("plain") { Text = "different" };
        else
        {
            var part = message.BodyParts.OfType<MimePart>().Single(p => p.FileName == (changed switch
            {
                "pdf" => c.PdfName,
                "txt" => c.TextName,
                _ => c.ImageName
            }));
            part.Content = new MimeContent(new MemoryStream(Encoding.ASCII.GetBytes("different")));
        }
        message.WriteTo(path, TestContext.Current.CancellationToken);
        var result = Verification.Read(run, ProjectDir);
        Assert.Equal(changed, result.Cases.Single(r => r.Id == c.Id).Result);
        Assert.False(result.AllFilesVerified);
    }
}
