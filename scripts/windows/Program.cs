using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;
using Arkiver;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// Standalone integration test, compiled only by scripts/build-windows-lab.py.
// No token issuer, synthetic sign-in endpoint, certificate installation or external listener.
if (!OperatingSystem.IsWindows() || args.Length != 1) return 1;
var root = Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!.FullName;
var service = Path.GetFileName(root);
var test = args[0];
if (!System.Text.RegularExpressions.Regex.IsMatch(service, @"^ArkiverLab-[a-f0-9]{12}$") ||
    test is not ("seed" or "upgrade" or "restart" or "rollback" or "restore")) return 1;
var output = Path.Combine(root, "results", test + ".json");
var stage = "identity";
var version = typeof(Archive).Assembly.GetName().Version!.ToString(3);
void Check(bool ok)
{
    if (!ok) throw new InvalidOperationException(stage);
}
void Report(bool passed, string? error = null)
{
    using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
    JsonSerializer.Serialize(file, new { passed, stage, version, error });
}
try
{
    using var account = WindowsIdentity.GetCurrent();
    Check(string.Equals(account.Name, @"NT SERVICE\" + service, StringComparison.OrdinalIgnoreCase));
    stage = "configuration";
    var cfg = Settings.Load(Path.Combine(root, "settings.json"));
    Check(new Uri(cfg.Origin).Host == "localhost" && new Uri(cfg.Origin).IsLoopback);
    Check(cfg.ProjectRoot == Path.Combine(root, "projects") && cfg.LedgerDirectory == Path.Combine(root, "data"));

    using var rsa = RSA.Create(2048);
    var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    var names = new SubjectAlternativeNameBuilder();
    names.AddDnsName("localhost");
    request.CertificateExtensions.Add(names.Build());
    using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
    using var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null,
        // Schannel needs a temporary key container on Windows 10. Do not install
        // the certificate, persist its key, or change the trust store.
        X509KeyStorageFlags.DefaultKeySet);
    stage = "service_start";
    await using var app = await ArchiveService.Create(cfg, cert, service);
    await app.StartAsync();
    try
    {
        stage = "tls_loopback";
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        handler.ConnectCallback = async (_, ct) => {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, new Uri(cfg.Origin).Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, current, _, _) =>
            current != null && current.GetCertHashString(HashAlgorithmName.SHA256) == cert.GetCertHashString(HashAlgorithmName.SHA256);
        using var http = new HttpClient(handler) { BaseAddress = new Uri(cfg.Origin), Timeout = TimeSpan.FromSeconds(8) };
        Check((await http.GetStringAsync("/health")).Contains("\"up\""));
        stage = "unauthenticated_denied";
        using var anonymous = await http.GetAsync("/api/session");
        Check(anonymous.StatusCode == HttpStatusCode.Unauthorized);
        stage = "service_account_io";
        var archive = app.Services.GetRequiredService<Archive>();
        var id = Guid.Parse("a00d2ae5-c278-41e0-8671-89cd656f7001");
        var actor = cfg.Grants[0].UserId;
        var data = File.ReadAllBytes(Path.Combine(root, "sample.eml"));
        const string project = "P22_1087";
        if (test == "seed")
        {
            var saved = await archive.Save(actor, id, project, "sales", new MemoryStream(data), default);
            Check(saved.State == "ready");
        }
        stage = "verify_original";
        var original = await archive.Status(actor, id);
        Check(original.State == "ready" && original.PhaseName == "1-Salsfase");
        Check(File.ReadAllBytes(Path.Combine(cfg.ProjectRoot, original.Path)).SequenceEqual(data));
        if (test == "upgrade")
        {
            stage = "ntfs_denied";
            try
            {
                await archive.Save(actor, Guid.NewGuid(), project, "purchase", new MemoryStream(data), default);
                throw new InvalidOperationException(stage);
            }
            catch (UnauthorizedAccessException) { }
            stage = "different_acl";
            var preview = await archive.PreviewMove(actor, id, default);
            try
            {
                await archive.Move(actor, Guid.NewGuid(), new(id, "sales", "design", preview.Revision), default);
                throw new InvalidOperationException(stage);
            }
            catch (ArchiveProblem e) when (e.Code == "acl_mismatch") { }
        }
        if (test == "restart")
        {
            stage = "matched_acl";
            var from = await archive.PreviewMove(actor, id, default);
            await archive.Move(actor, Guid.NewGuid(), new(id, "sales", "design", from.Revision), default);
            var after = await archive.PreviewMove(actor, id, default);
            Check(after.Current.Id == "design");
            await archive.Move(actor, Guid.NewGuid(), new(id, "design", "sales", after.Revision), default);
        }
        if (test != "seed")
        {
            stage = "deduplication";
            var copy = await archive.Save(actor, Guid.NewGuid(), project, "sales", new MemoryStream(data), default);
            Check(copy.State == "duplicate" && copy.Path == original.Path);
        }
        Check(Directory.GetFiles(cfg.ProjectRoot, "*.eml", SearchOption.AllDirectories).Length == 1);
        Check(Directory.GetFiles(cfg.ProjectRoot, "*.part", SearchOption.AllDirectories).Length == 0);
        stage = "complete";
        Report(true);
    }
    catch (Exception e)
    {
        Report(false, e.GetType().Name + "/" + e.GetBaseException().GetType().Name + " " + e.GetBaseException().HResult);
    }
    await app.WaitForShutdownAsync();
    return 0;
}
catch (Exception e)
{
    if (!File.Exists(output)) Report(false, e.GetType().Name + "/" + e.GetBaseException().GetType().Name + " " + e.GetBaseException().HResult);
    return 1;
}
