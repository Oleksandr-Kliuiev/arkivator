using Arkiver;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using System.Text.Encodings.Web;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions {
    ContentRootPath = Directory.GetCurrentDirectory(), WebRootPath = "wwwroot",
    EnvironmentName = Environments.Production
});
var port = args switch
{
    [] => 5176,
    ["--port", var value] when int.TryParse(value, out var p) && p is >= 1024 and <= 65535 => p,
    _ => throw new ArgumentException("Expected --port followed by an unprivileged loopback port.")
};
var url = $"http://127.0.0.1:{port}";
var root = Path.Combine(Directory.GetCurrentDirectory(), "..", ".local", "demo");
var projects = Directory.CreateDirectory(Path.Combine(root, "projects")).FullName;
var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
foreach (var project in new[] { "P22_1087 Fjordtunet", "P24_0150 Solbakken" })
    foreach (var phase in ProjectCatalog.StandardPhases)
        Directory.CreateDirectory(Path.Combine(projects, project, phase.Name));
var settings = new Settings(projects, data, url,
    Guid.Parse("18bdb7c7-ee43-4134-98a9-d9d44c22c08d"), Guid.Parse("c7b686b6-556e-4bf6-9812-5595fd263456"),
    Guid.Parse("821433d5-5208-4be7-b3f7-2ee770cbc182"),
    [new Grant(Guid.Parse("1e61fdf0-63ce-47af-8502-d83f53daf5a5"), ["P22_1087", "P24_0150"], MoveProjects: ["P22_1087", "P24_0150"]),
     new Grant(Guid.Parse("40904002-1ce5-48a3-bcca-5b32fe1650e4"), [], new() { ["P22_1087"] = ["sales"] })]);
builder.WebHost.UseUrls(url);
builder.Services.AddArchive(settings);
builder.Services.AddAuthentication("Fixture").AddScheme<AuthenticationSchemeOptions, FixtureHandler>("Fixture", _ => { });
builder.Services.AddAuthorization();
var app = builder.Build();
if (!File.Exists(Path.Combine(app.Environment.WebRootPath, "index.html")))
    throw new InvalidOperationException("Build the add-in first.");
await app.MapArchive();
Console.WriteLine($"Demo only: {url} → {projects}");
await app.RunAsync();

// Compiled only into the loopback fixture host. No external account, tokens or mailboxes.
sealed class FixtureHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, Settings s) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var actor = Request.Headers.Authorization.ToString() switch {
            "Fixture local-only" => s.Grants[0].UserId,
            "Fixture local-sales" => s.Grants[1].UserId,
            _ => Guid.Empty
        };
        if (actor == Guid.Empty)
            return Task.FromResult(AuthenticateResult.NoResult());
        var user = new ClaimsIdentity([
            new Claim("tid", s.TenantId.ToString()), new Claim("oid", actor.ToString()),
            new Claim("azp", s.ClientId.ToString()), new Claim("scp", "Archive.Write")
        ], Scheme.Name);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(user), Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
