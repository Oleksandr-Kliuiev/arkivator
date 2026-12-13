using Arkiver;
using System.Security.Cryptography.X509Certificates;

if (args.Length != 2 || args[0] is not ("--config" or "--check" or "--diagnose" or "--validate-settings") || !Path.IsPathFullyQualified(args[1]))
    throw new InvalidOperationException("Usage: Arkiver --config|--check|--diagnose|--validate-settings <absolute JSON file>");
static X509Certificate2? Certificate(Settings settings)
{
    var host = new Uri(settings.Origin).Host;
    using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
    store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
    return store.Certificates.Find(X509FindType.FindByThumbprint, settings.CertificateThumbprint!, validOnly: true)
        .OfType<X509Certificate2>().SingleOrDefault(c => c.HasPrivateKey && c.MatchesHostname(host));
}

if (args[0] is "--diagnose" or "--validate-settings")
{
    try
    {
        var config = Settings.Load(args[1]);
        if (args[0] == "--validate-settings")
        {
            // Validate the staged file before it is published. No store, service or database creation.
            Ledger.CheckFiles(config.LedgerDirectory);
            var issues = new ProjectCatalog(config).CheckFolders();
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new {
                Valid = issues.Length == 0, Users = config.Grants.Length, Folders = issues,
                CertificateVerified = false, NtfsVerified = false
            }));
            Environment.ExitCode = issues.Length == 0 ? 0 : 2;
            return;
        }
        DateTimeOffset? expiry = null;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var selected = Certificate(config);
                expiry = selected?.NotAfter.ToUniversalTime();
            }
            catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or
                InvalidOperationException or UnauthorizedAccessException or ArgumentException)
            {
                // Still report storage problems when the certificate cannot be selected.
            }
        }
        var report = LocalDiagnostics.Read(config, expiry);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report));
        Environment.ExitCode = report.NeedsAttention ? 2 : 0;
    }
    catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or
        ArgumentException or System.Text.Json.JsonException)
    {
        Console.Error.WriteLine("Cannot read configuration or validate local directories.");
        Environment.ExitCode = 1;
    }
    return;
}

var settings = Settings.Load(args[1]);
using var cert = Certificate(settings)
    ?? throw new InvalidOperationException("No matching trusted TLS certificate with private key.");

if (args[0] == "--check")
{
    if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot", "app.js")))
        throw new InvalidDataException("Missing add-in bundle.");
    Console.WriteLine("Configuration and certificate OK.");
    return;
}

await using var app = await ArchiveService.Create(settings, cert);
await app.RunAsync();
