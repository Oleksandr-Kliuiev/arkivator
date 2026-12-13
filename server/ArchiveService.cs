using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Arkiver;

public static class ArchiveService
{
    public static async Task<WebApplication> Create(Settings settings, X509Certificate2 certificate,
        string name = "ArkiverARE")
    {
        var origin = new Uri(settings.Origin);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions {
            ContentRootPath = AppContext.BaseDirectory, WebRootPath = "wwwroot", EnvironmentName = Environments.Production
        });
        builder.Configuration.Sources.Clear();
        builder.Services.AddWindowsService(o => o.ServiceName = name);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(server => {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = settings.MaxBytes;
            server.Limits.MaxConcurrentConnections = 100;
            if (origin.IsLoopback) server.Listen(IPAddress.Loopback, origin.Port, listen => listen.UseHttps(certificate));
            else server.ListenAnyIP(origin.Port, listen => listen.UseHttps(certificate));
        });
        builder.Services.AddArchive(settings);
        builder.Services.AddEntra(settings);
        var app = builder.Build();
        await app.MapArchive();
        return app;
    }
}
