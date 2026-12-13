using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Arkiver.Tests;

public sealed class ApiTests : Fixture
{
    [Fact]
    public async Task SignedJwtAndRequests()
    {
        var ct = TestContext.Current.CancellationToken;
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test" };
        var issuer = $"https://login.microsoftonline.com/{S.TenantId}/v2.0";
        var metadata = new OpenIdConnectConfiguration { Issuer = issuer };
        metadata.SigningKeys.Add(key);
        string Token(string? audience = null, string? tenant = null, string? scope = null, Guid? oid = null,
            string? client = null, bool expired = false, string? authority = null, SecurityKey? signer = null)
        {
            Claim[] claims = [new("tid",tenant ?? S.TenantId.ToString()),new("oid",(oid ?? Alice).ToString()),
                new("azp",client ?? S.ClientId.ToString()),new("scp",scope ?? "Archive.Write")];
            var jwt = new JwtSecurityToken(authority ?? issuer, audience ?? S.ApiId.ToString(), claims,
                DateTime.UtcNow.AddHours(-1),DateTime.UtcNow.AddMinutes(expired ? -5 : 10),
                new SigningCredentials(signer ?? key,SecurityAlgorithms.RsaSha256));
            return new JwtSecurityTokenHandler().WriteToken(jwt);
        }

        var settings = S with { Origin = "http://localhost",
            Grants = [new(Alice, [Code]), new(Bob, [Code], MoveProjects: [Code])], LedgerDirectory = Directory.CreateDirectory(
            Path.Combine(Root,"http-ledger")).FullName };
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddArchive(settings);
        builder.Services.AddEntra(settings);
        // Keep issuer, key, lifetime, audience and claim checks. No calls to an external tenant.
        builder.Services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
            o.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata));
        await using var app = builder.Build();
        await app.MapArchive();
        await app.StartAsync(ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Host = "localhost";
        void Use(string bearer) => http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",bearer);
        async Task<HttpStatusCode> Resolve()
        {
            using var response = await http.PostAsJsonAsync("/api/projects/resolve", new { number = Code }, ct);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.Unauthorized,await Resolve());
        const string previewUrl = "/api/corrections/preview";
        var moveUrl = "/api/corrections/" + Guid.NewGuid();
        using var anonymousPreview = await http.PostAsJsonAsync(previewUrl,new {},ct);
        using var anonymousMove = await http.PostAsJsonAsync(moveUrl,new {},ct);
        using var anonymousStatus = await http.GetAsync(moveUrl,ct);
        Assert.Equal(HttpStatusCode.Unauthorized,anonymousPreview.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,anonymousMove.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,anonymousStatus.StatusCode);
        const string historyUrl = "/api/archives/history";
        string checkUrl = "/api/archives/" + Guid.NewGuid() + "/check";
        using var blockedHistory = await http.PostAsJsonAsync(historyUrl,new {},ct);
        using var blockedCheck = await http.PostAsJsonAsync(checkUrl,new {},ct);
        Assert.Equal(HttpStatusCode.Unauthorized,blockedHistory.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,blockedCheck.StatusCode);
        using var blockedSearch = await http.PostAsJsonAsync("/api/projects/search", new { query = "Eksempel" }, ct);
        using var blockedRecent = await http.GetAsync("/api/projects/recent",ct);
        Assert.Equal(HttpStatusCode.Unauthorized,blockedSearch.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,blockedRecent.StatusCode);
        using var other = RSA.Create(2048);
        foreach (var invalid in new[] { Token(audience:"wrong"),Token(expired:true), Token(authority:"https://invalid.local"),
            Token(signer:new RsaSecurityKey(other) {KeyId="test"}) })
        {
            Use(invalid);
            Assert.Equal(HttpStatusCode.Unauthorized,await Resolve());
        }
        foreach (var denied in new[] { Token(scope:"User.Read"), Token(client:Guid.NewGuid().ToString()),
            Token(tenant:Guid.NewGuid().ToString()), Token(oid:Guid.NewGuid()) })
        {
            Use(denied);
            Assert.Equal(HttpStatusCode.Forbidden,await Resolve());
        }
        Use(Token());
        var session = await http.GetFromJsonAsync<Dictionary<string,System.Text.Json.JsonElement>>("/api/session",ct);
        Assert.Equal(Identity.OwnerKey(Alice,S),session!["owner"].GetString());
        Assert.False(session["canMove"].GetBoolean());
        http.DefaultRequestHeaders.Add("X-Arkiver-Owner",Identity.OwnerKey(Bob,S));
        Assert.Equal(HttpStatusCode.Forbidden,await Resolve());
        http.DefaultRequestHeaders.Remove("X-Arkiver-Owner");
        http.DefaultRequestHeaders.Add("X-Arkiver-Owner",session["owner"].GetString());
        Assert.Equal(HttpStatusCode.OK,await Resolve());
        using var search = await http.PostAsJsonAsync("/api/projects/search", new { query = "Eksem" },ct);
        var hits = await search.Content.ReadFromJsonAsync<ProjectList>(ct);
        Assert.Equal(Code,Assert.Single(hits!.Items).Code);
        Assert.Equal("no-store",search.Headers.CacheControl!.ToString());
        using var badSearch = await http.PostAsJsonAsync("/api/projects/search", new { query = "x" },ct);
        Assert.Equal(HttpStatusCode.BadRequest,badSearch.StatusCode);
        http.DefaultRequestHeaders.Add("Origin", "https://other.invalid");
        Assert.Equal(HttpStatusCode.Forbidden,await Resolve());
        http.DefaultRequestHeaders.Remove("Origin");
        var request = "/api/archives/" + Guid.NewGuid();
        var query = new DuplicateCheck(Code,Phase,Convert.ToHexString(SHA256.HashData(Mail())),null);
        using var firstCheck = await http.PostAsJsonAsync(request+"/check",query,ct);
        Assert.Equal(HttpStatusCode.OK,firstCheck.StatusCode);
        Assert.Contains("\"state\":\"upload\"",await firstCheck.Content.ReadAsStringAsync(ct));
        using var content = new ByteArrayContent(Mail());
        content.Headers.ContentType = new MediaTypeHeaderValue("message/rfc822");
        content.Headers.Add("X-Project",Code);
        content.Headers.Add("X-Phase", Phase);
        using var saved = await http.PutAsync(request,content,ct);
        Assert.Equal(HttpStatusCode.OK,saved.StatusCode);
        var receipt = await saved.Content.ReadFromJsonAsync<Outcome>(ct);
        Assert.Equal(receipt, await http.GetFromJsonAsync<Outcome>(request,ct));
        Assert.False(receipt!.CanMove);
        var lookup = new MoveLookup(receipt.Id);
        using var deniedMove = await http.PostAsJsonAsync(previewUrl,lookup,ct);
        Assert.Equal(HttpStatusCode.Forbidden,deniedMove.StatusCode);
        async Task<ProjectHit[]> Recent() => (await http.GetFromJsonAsync<ProjectList>("/api/projects/recent",ct))!.Items;
        Assert.Equal(Code,Assert.Single(await Recent()).Code);
        http.DefaultRequestHeaders.Remove("X-Arkiver-Owner");
        Use(Token(oid:Bob));
        Assert.Empty(await Recent());
        using var mine = await http.PostAsJsonAsync(historyUrl,new { actor=Alice },ct);
        Assert.Empty((await mine.Content.ReadFromJsonAsync<HistoryPage>(ct))!.Items);
        using var duplicate = await http.PostAsJsonAsync(checkUrl,query,ct);
        var repeated = await duplicate.Content.ReadFromJsonAsync<Outcome>(ct);
        Assert.Equal("duplicate",repeated!.State);
        Assert.True(repeated.CanMove);
        Assert.Equal(receipt!.Path,repeated.Path);
        using var updated = await http.PostAsJsonAsync(historyUrl,new { phase=Phase },ct);
        Assert.Equal("no-store",updated.Headers.CacheControl!.ToString());
        var entry = Assert.Single((await updated.Content.ReadFromJsonAsync<HistoryPage>(ct))!.Items);
        Assert.Equal(repeated.Id,entry.Id);
        var body = await updated.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain(query.Digest!,body);
        Assert.DoesNotContain(Alice.ToString(),body);
        Assert.DoesNotContain("folderPath",body);
        using var deniedStatus = await http.GetAsync(request,ct);
        Assert.Equal(HttpStatusCode.NotFound,deniedStatus.StatusCode);
        using var preview = await http.PostAsJsonAsync(previewUrl,lookup,ct);
        var previewText = await preview.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain(".eml", previewText);
        Assert.DoesNotContain(Alice.ToString(), previewText);
        Assert.DoesNotContain(query.Digest!, previewText);
        var change = await preview.Content.ReadFromJsonAsync<MovePreview>(ct);
        using var unexpectedPath = await http.PostAsJsonAsync(moveUrl,
            new { operationId = receipt.Id, from=Phase, to="design", revision=change!.Revision, path="other" },ct);
        Assert.Equal(HttpStatusCode.BadRequest,unexpectedPath.StatusCode);
        using var incomplete = await http.PostAsJsonAsync(moveUrl,
            new { operationId = receipt.Id, from=Phase, to="design" },ct);
        Assert.Equal(HttpStatusCode.BadRequest,incomplete.StatusCode);
        using var moved = await http.PostAsJsonAsync(moveUrl,new MoveRequest(receipt.Id,Phase,"design",change.Revision),ct);
        Assert.Equal("moved",(await moved.Content.ReadFromJsonAsync<MoveResult>(ct))!.State);
        Assert.Equal("moved",(await http.GetFromJsonAsync<MoveResult>(moveUrl,ct))!.State);
        Use(Token());
        Assert.Equal("2-Prosjekteringsfase",(await http.GetFromJsonAsync<Outcome>(request,ct))!.PhaseName);
        using var hidden = await http.GetAsync(moveUrl,ct);
        Assert.Equal(HttpStatusCode.NotFound,hidden.StatusCode);
        Assert.Equal(Mail(),File.ReadAllBytes(Assert.Single(Files())));
        await app.StopAsync(ct);
    }

    [Fact]
    public async Task PublicAssetsNeverServeConfiguration()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateDirectory(Path.Combine(Root, "wwwroot")).FullName;
        File.WriteAllText(Path.Combine(root, "index.html"), "Arkiver");
        File.WriteAllText(Path.Combine(root, "accident.json"), "{}");
        var s = S with { Origin = "http://localhost", LedgerDirectory = Directory.CreateDirectory(
            Path.Combine(Root, "asset-ledger")).FullName };
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Root, WebRootPath = root });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddArchive(s);
        builder.Services.AddEntra(s);
        await using var app = builder.Build();
        await app.MapArchive();
        await app.StartAsync(token);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Host = "localhost";
        Assert.Equal("Arkiver", await http.GetStringAsync("/",token));
        using var blocked = await http.GetAsync("/accident.json",token);
        Assert.Equal(HttpStatusCode.NotFound,blocked.StatusCode);
        http.DefaultRequestHeaders.Host = "other.invalid";
        using var wrongHost = await http.GetAsync("/",token);
        Assert.Equal(HttpStatusCode.BadRequest,wrongHost.StatusCode);
        await app.StopAsync(token);
    }

    [Fact]
    public void ManifestUsesOnlyReadItemAndKnownOrigin()
    {
        var xml = XDocument.Parse(Endpoints.Manifest(S.Origin));
        var elements = xml.Descendants().ToList();
        Assert.Equal("ReadItem",elements.Single(e => e.Name.LocalName == "Permissions").Value);
        Assert.Contains(elements,e => e.Attribute("MinVersion")?.Value == "1.14");
        var urls = elements.Select(e => e.Attribute("DefaultValue")?.Value)
            .Where(v => Uri.TryCreate(v,UriKind.Absolute,out _)).ToList();
        Assert.True(urls.Count >= 7);
        Assert.All(urls,u => Assert.StartsWith(S.Origin + "/",u));
        Assert.DoesNotContain("__ORIGIN__",xml.ToString());
        XNamespace v10 = "http://schemas.microsoft.com/office/mailappversionoverrides";
        XNamespace v11 = v10.NamespaceName + "/1.1";
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        var fallback = xml.Root!.Element(v10 + "VersionOverrides")!;
        var pin = fallback.Elements().Last();
        Assert.Equal(v11 + "VersionOverrides", pin.Name);
        Assert.Equal("VersionOverridesV1_1",pin.Attribute(xsi+"type")!.Value);
        Assert.Empty(xml.Descendants(v10 + "SupportsPinning"));
        var action = Assert.Single(pin.Descendants(v11+"Action"));
        Assert.Equal("ShowTaskpane",action.Attribute(xsi+"type")!.Value);
        Assert.Equal("true",action.Element(v11+"SupportsPinning")!.Value);
        Assert.Equal("Panel.Url",action.Element(v11+"SourceLocation")!.Attribute("resid")!.Value);
        Assert.Single(pin.Elements(v11+"Resources"));
    }

    [Fact]
    public void StartupFailsClosedOnBadSettings()
    {
        Assert.Throws<InvalidDataException>(() => (S with { Grants = [] }).Validate());
        Assert.Throws<InvalidDataException>(() => (S with { LedgerDirectory = ProjectDir }).Validate());
        Assert.Throws<InvalidDataException>(() => (S with { ClientId = S.ApiId }).Validate());
        Assert.Throws<InvalidDataException>(() => (S with { Grants = [new(Alice,["*"])] }).Validate());
        Assert.Throws<IOException>(() => new Ledger(S));
    }
}
