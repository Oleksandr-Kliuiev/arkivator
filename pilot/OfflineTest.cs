using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arkiver.Pilot;

public sealed record Check(string Name, bool Passed);
public sealed record OfflineReport(string Version, string Platform, string Process, DateTimeOffset CheckedUtc,
    string Storage, Check[] Checks, string? Failure)
{
    public string Scope => "isolated_storage";
    public bool Passed => Failure == null && Checks.Length > 0 && Checks.All(c => c.Passed);
    public bool ServiceAccountAndOutlookVerified => false;
}

public static class OfflineTest
{
    public static async Task<OfflineReport> Run(CancellationToken ct)
    {
        var checks = new List<Check>();
        string? root = null, failure = null;
        var storage = "unknown";
        var stage = "temp_directory";
        var version = typeof(Archive).Assembly.GetName().Version!.ToString(3);
        void Require(bool condition)
        {
            if (!condition) throw new InvalidDataException(stage);
        }
        void Next(string name)
        {
            checks.Add(new(stage, true));
            stage = name;
        }

        try
        {
            root = LocalFiles.Scratch();
            storage = new DriveInfo(Path.GetPathRoot(root)!).DriveFormat;
            if (OperatingSystem.IsWindows()) Require(string.Equals(storage, "NTFS", StringComparison.OrdinalIgnoreCase));
            var series = Series.Create("P22_1087");
            var samples = series.Cases();
            var actor = Guid.NewGuid();
            var restricted = Guid.NewGuid();
            var projects = Directory.CreateDirectory(Path.Combine(root, "projects")).FullName;
            var ledger = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var project = Path.Combine(projects, series.Project + " Test");
            foreach (var p in ProjectCatalog.StandardPhases) Directory.CreateDirectory(Path.Combine(project, p.Name));
            Directory.CreateDirectory(Path.Combine(projects, series.Project + "0 Kontroll"));
            var settings = new Settings(projects, ledger, "https://test.invalid", Guid.NewGuid(),
                Guid.NewGuid(), Guid.NewGuid(), [
                    new(actor, [series.Project], MoveProjects: [series.Project]),
                    new(restricted, [], new() { [series.Project] = ["sales"] })
                ]);
            settings.Validate();
            Next("phase_permissions");
            var catalog = new ProjectCatalog(settings);
            Require(catalog.Resolve(actor, series.Project).Phases.Length == 3);
            Require(catalog.Resolve(restricted, series.Project).Phases is [{ Id: "sales" }]);
            var data = samples[0].Message();
            Guid initial = Guid.Empty, duplicateId = Guid.NewGuid();
            Outcome original;
            using (var db = new Ledger(settings))
            {
                var archive = new Archive(settings, catalog, db, NullLogger<Archive>.Instance);
                await archive.Recover();
                try
                {
                    await archive.Save(restricted, Guid.NewGuid(), series.Project, "design", new MemoryStream(data), ct);
                    throw new InvalidDataException(stage);
                }
                catch (ArchiveProblem p) when (p.Status == 404) { }

                Next("archive_12_eml");
                foreach (var c in samples)
                {
                    var bytes = c == samples[0] ? data : c.Message();
                    var result = await archive.Save(actor, Guid.NewGuid(), series.Project, c.Phase.Id,
                        new MemoryStream(bytes), ct);
                    if (initial == Guid.Empty) initial = result.Id;
                    Require(result.State == "ready" && result.PhaseName == c.Phase.Name);
                    Require(File.ReadAllBytes(Path.Combine(projects, result.Path)).AsSpan().SequenceEqual(bytes));
                }
                Next("attachments_and_inline_images");
                Require(Verification.Read(series, project).AllFilesVerified);

                Next("duplicate_and_replay");
                original = await archive.Status(actor, initial);
                var duplicate = await archive.Save(actor, duplicateId, series.Project, "purchase", new MemoryStream(data), ct);
                Require(duplicate.State == "duplicate" && duplicate.Path == original.Path);
                Require(duplicate == await archive.Save(actor, duplicateId, series.Project, "purchase", new MemoryStream(data), ct));
                Require(Directory.GetFiles(project, "*.eml", SearchOption.AllDirectories).Length == 12);

                Next("move_and_receipts");
                var before = await archive.PreviewMove(actor, duplicateId, ct);
                var moveId = Guid.NewGuid();
                var request = new MoveRequest(duplicateId, before.Current.Id, "design", before.Revision);
                var moved = await archive.Move(actor, moveId, request, ct);
                Require(moved.State == "moved" && moved == await archive.Move(actor, moveId, request, ct));
                Require((await archive.Status(actor, initial)).Path == (await archive.Status(actor, duplicateId)).Path);
                Require(!File.Exists(Path.Combine(projects, original.Path)));
                var after = await archive.PreviewMove(actor, initial, ct);
                Require(after.Current.Id == "design");
                var back = await archive.Move(actor, Guid.NewGuid(),
                    new(initial, "design", before.Current.Id, after.Revision), ct);
                Require(back.State == "moved" && (await archive.Status(actor, initial)).Path == original.Path);
            }

            Next("reopen_sqlite_and_verify");
            using (var reopened = new Ledger(settings))
            {
                var archive = new Archive(settings, catalog, reopened, NullLogger<Archive>.Instance);
                await archive.Recover();
                Require(original == await archive.Status(actor, initial));
                Require((await archive.Status(actor, duplicateId)).Path == original.Path);
                Require(Verification.Read(series, project).AllFilesVerified);
                Require(!reopened.Unfinished().Any() && !reopened.PendingMoves().Any());
                Require(!Directory.EnumerateFiles(project, "*.part", SearchOption.AllDirectories).Any());
                Require(!Directory.EnumerateFiles(project, "*.tmp", SearchOption.AllDirectories).Any());
                var diagnostics = LocalDiagnostics.Read(settings, null);
                Require(diagnostics.Ledger.Status == "ok" && diagnostics.Ledger.Review == 0 && diagnostics.Folders.Length == 0);

                Next("changed_file_rejected");
                File.WriteAllText(Path.Combine(projects, original.Path), "Test");
                try
                {
                    await archive.Status(actor, initial);
                    throw new InvalidDataException(stage);
                }
                catch (ArchiveProblem p) when (p.Code == "review") { }
            }
            checks.Add(new(stage, true));
        }
        catch (Exception ex)
        {
            checks.Add(new(stage, false));
            failure = ex is ArchiveProblem p ? p.Code : ex.GetType().Name;
        }
        finally
        {
            if (root != null)
            {
                try
                {
                    Directory.Delete(root, recursive: true);
                    checks.Add(new("cleanup", true));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    checks.Add(new("cleanup", false));
                    failure ??= "cleanup";
                }
            }
        }
        return new(version, OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Other",
            RuntimeInformation.ProcessArchitecture.ToString(), DateTimeOffset.UtcNow, storage, checks.ToArray(), failure);
    }
}
