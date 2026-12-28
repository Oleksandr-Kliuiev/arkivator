using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.Sqlite;

namespace Arkiver;

public record Lookup(string? Number);
public record SearchRequest(string? Query);

public static class Endpoints
{
    public static void AddArchive(this IServiceCollection services, Settings settings)
    {
        settings.Validate();
        services.AddSingleton(settings);
        services.AddSingleton<ProjectCatalog>();
        services.AddSingleton<Ledger>();
        services.AddSingleton<Archive>();
        services.AddSingleton<ArchiveHistory>();
        // Requests of one employee, or of one script with their token, wait for each other
        // once four are in progress. Everyone else is served meanwhile.
        services.AddRateLimiter(limits =>
        {
            limits.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limits.OnRejected = async (rejected, ct) =>
                await rejected.HttpContext.Response.WriteAsJsonAsync(new { code = "busy" }, ct);
            limits.AddPolicy(PerEmployee, context => RateLimitPartition.GetConcurrencyLimiter(
                context.User.FindFirst("oid")?.Value ?? "", _ => new()
                {
                    PermitLimit = 4, QueueLimit = 32, QueueProcessingOrder = QueueProcessingOrder.OldestFirst
                }));
        });
    }

    const string PerEmployee = "employee";
    static readonly object ActorKey = new();
    // Set by the filter on the whole /api group. A route outside it fails instead of guessing.
    static Guid Actor(HttpContext context) => (Guid)context.Items[ActorKey]!;

    // What the page itself loads. Office.js and the Microsoft sign-in window need more hosts,
    // and those are only known from a real Outlook: until IT has seen no reports there, this
    // policy only reports to the browser console. EnforceContentPolicy turns it on.
    const string PagePolicy = "default-src 'none'; script-src 'self' https://officeapis.public.onecdn.static.microsoft; " +
        "style-src 'self'; img-src 'self'; connect-src 'self' https://login.microsoftonline.com; " +
        "frame-src https://login.microsoftonline.com; base-uri 'none'; object-src 'none'; form-action 'none'";
    // Never needed by the panel or by Office.js, so always refused.
    const string BasePolicy = "base-uri 'none'; object-src 'none'; form-action 'self'";

    public static async Task MapArchive(this WebApplication app)
    {
        var s = app.Services.GetRequiredService<Settings>();
        var origin = new Uri(s.Origin);
        await app.Services.GetRequiredService<Archive>().Recover();
        app.Use(async (ctx, next) =>
        {
            var req = ctx.Request;
            var headers = ctx.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.CacheControl = "no-store";
            headers["Referrer-Policy"] = "no-referrer";
            headers.ContentSecurityPolicy = s.EnforceContentPolicy ? PagePolicy : BasePolicy;
            if (!s.EnforceContentPolicy) headers.ContentSecurityPolicyReportOnly = PagePolicy;
            if (!string.Equals(req.Host.Value, origin.Authority, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(req.Scheme, origin.Scheme, StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 400;
                return;
            }
            if (req.Path.StartsWithSegments("/api") && req.Headers.TryGetValue("Origin", out var from) && from != s.Origin)
            {
                ctx.Response.StatusCode = 403;
                return;
            }

            try { await next(); }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
            catch (Exception ex) when (!ctx.Response.HasStarted)
            {
                var (status, code) = ex switch {
                    ArchiveProblem p => (p.Status, p.Code),
                    BadHttpRequestException { StatusCode: 413 } => (413, "too_large"),
                    BadHttpRequestException or System.Text.Json.JsonException => (400, "invalid_request"),
                    IOException or SqliteException or InvalidDataException or UnauthorizedAccessException => (503, "storage"),
                    _ => (500, "unavailable")
                };
                // A mapped path holds at most an operation ID, the one the employee reports to IT.
                if (status >= 500)
                {
                    var path = req.Path.Value ?? "";
                    app.Logger.LogError("Archive request {Trace} {Method} {Path} -> {Status} {Code}: {Error}",
                        ctx.TraceIdentifier, req.Method, path[..Math.Min(path.Length, 80)], status, code, Fault.Describe(ex));
                }
                ctx.Response.StatusCode = status;
                await ctx.Response.WriteAsJsonAsync(new { code });
            }
        });
        // Never expose arbitrary files accidentally placed in the static directory.
        app.UseWhen(ctx => ctx.Request.Path.Value is "/" or "/index.html" or "/help.html" or
            "/panel.css" or "/app.js" or "/icon-16.png" or "/icon-32.png" or "/icon-64.png" or
            "/icon-80.png" or "/icon-128.png", assets =>
        {
            assets.UseDefaultFiles();
            assets.UseStaticFiles();
        });
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();

        app.MapGet("/health", () => Results.Ok(new { status = "up" }));
        app.MapGet("/api/config", () => new { s.ClientId, s.TenantId, s.ApiId, s.MaxBytes });
        if (origin.Scheme == Uri.UriSchemeHttps)
            app.MapGet("/manifest.xml", () => Results.Text(Manifest(s.Origin), "application/xml"));

        var api = app.MapGroup("/api").RequireAuthorization().RequireRateLimiting(PerEmployee);
        // Covers every route of the group, also one added later. A valid token of the tenant
        // is not enough: the employee must be listed in Grants.
        api.AddEndpointFilter(async (context, next) =>
        {
            var ctx = context.HttpContext;
            var actor = Identity.Actor(ctx.User, s);
            if (ctx.Request.Headers.TryGetValue("X-Arkiver-Owner", out var expected) &&
                expected != Identity.OwnerKey(actor, s))
                throw new ArchiveProblem(403, "account_changed");
            ctx.Items[ActorKey] = actor;
            return await next(context);
        });
        api.MapGet("/session", (HttpContext ctx) =>
        {
            var actor = Actor(ctx);
            return new { owner = Identity.OwnerKey(actor, s), canMove = s.CanMove(actor), phases = s.PhaseList };
        });
        api.MapPost("/projects/resolve", async (HttpContext context, ProjectCatalog catalog) =>
        {
            var actor = Actor(context);
            var lookup = await SmallRequest<Lookup>(context);
            return catalog.Resolve(actor, lookup?.Number);
        });
        api.MapPost("/projects/search", async (HttpContext context, ProjectCatalog catalog) =>
        {
            var actor = Actor(context);
            var search = await SmallRequest<SearchRequest>(context);
            return catalog.Search(actor, search?.Query, context.RequestAborted);
        });
        api.MapGet("/projects/recent", (HttpContext context, ProjectCatalog catalog, Ledger ledger) =>
        {
            var actor = Actor(context);
            return catalog.Recent(actor, ledger.RecentUses(actor), context.RequestAborted);
        });
        api.MapPost("/corrections/preview", async (HttpContext ctx, Archive archive) =>
        {
            var actor = Actor(ctx);
            var query = await SmallRequest<MoveLookup>(ctx) ?? throw new ArchiveProblem(400, "invalid_move");
            return await archive.PreviewMove(actor, query.OperationId, ctx.RequestAborted);
        });
        api.MapPost("/corrections/{id:guid}", async (Guid id, HttpContext ctx, Archive archive) =>
        {
            var actor = Actor(ctx);
            var query = await SmallRequest<MoveRequest>(ctx) ?? throw new ArchiveProblem(400, "invalid_move");
            return await archive.Move(actor, id, query, ctx.RequestAborted);
        });
        api.MapGet("/corrections/{id:guid}", (Guid id, HttpContext ctx, Archive archive) =>
            archive.MoveStatus(Actor(ctx), id));
        api.MapPost("/archives/history", async (HttpContext ctx, ArchiveHistory history) =>
        {
            var actor = Actor(ctx);
            var query = await SmallRequest<HistoryFilter>(ctx) ?? throw new ArchiveProblem(400, "invalid_filter");
            return history.Read(actor, query, ctx.RequestAborted);
        });
        api.MapPost("/archives/{id:guid}/check", async (Guid id, HttpContext ctx, Archive archive) =>
        {
            var actor = Actor(ctx);
            var request = await SmallRequest<DuplicateCheck>(ctx) ?? throw new ArchiveProblem(400, "invalid_check");
            var match = await archive.CheckDuplicate(actor, id, request, ctx.RequestAborted);
            if (match != null) return Results.Ok(match);
            return Results.Ok(new { id, state = "upload" });
        });
        api.MapPut("/archives/{id:guid}", async (Guid id, HttpContext ctx, Archive archive) =>
        {
            var actor = Actor(ctx);
            if (!string.Equals(ctx.Request.ContentType, "message/rfc822", StringComparison.OrdinalIgnoreCase))
                throw new ArchiveProblem(415, "invalid_mail");
            if (ctx.Request.ContentLength > s.MaxBytes) throw new ArchiveProblem(413, "too_large");
            return await archive.Save(actor, id, ctx.Request.Headers["X-Project"],
                ctx.Request.Headers["X-Phase"].ToString(), ctx.Request.Body, ctx.RequestAborted, ctx.Request.ContentLength);
        });
        api.MapGet("/archives/{id:guid}", (Guid id, HttpContext ctx, Archive archive) =>
            archive.Status(Actor(ctx), id, ctx.RequestAborted));
    }

    static ValueTask<T?> SmallRequest<T>(HttpContext context)
    {
        var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = 1024;
        if (!context.Request.HasJsonContentType()) throw new ArchiveProblem(415, "invalid_request");
        return context.Request.ReadFromJsonAsync<T>(context.RequestAborted);
    }

    public static string Manifest(string origin)
    {
        using var resource = typeof(Endpoints).Assembly.GetManifestResourceStream("Arkiver.manifest.xml")!;
        using var reader = new StreamReader(resource);
        return reader.ReadToEnd().Replace("__ORIGIN__", System.Security.SecurityElement.Escape(origin));
    }
}
