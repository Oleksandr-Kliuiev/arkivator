using System.Text.Json;
using Arkiver.Pilot;

var json = new JsonSerializerOptions { WriteIndented = true };
try
{
    switch (args)
    {
        case ["--self-test"]:
            var report = await OfflineTest.Run(CancellationToken.None);
            Console.WriteLine(JsonSerializer.Serialize(report, json));
            return report.Passed ? 0 : 2;
        case ["--create", var directory, var code]:
            var run = Series.Create(code);
            Kit.Write(directory, run);
            Console.WriteLine(JsonSerializer.Serialize(new { run.Run, run.Project, Cases = run.Cases().Length }, json));
            return 0;
        case ["--check", var source, var project]:
            var result = Verification.Read(Series.Read(source), project);
            Console.WriteLine(JsonSerializer.Serialize(result, json));
            return result.AllFilesVerified ? 0 : 2;
        case ["--audit-copy", var projects, var ledger, .. var reference] when reference.Length <= 1:
            var audit = BackupAudit.Read(projects, ledger, reference.SingleOrDefault());
            Console.WriteLine(JsonSerializer.Serialize(audit, json));
            return audit.Passed ? 0 : 2;
        default:
            Console.Error.WriteLine("Arkiver.Pilot --self-test | --create <new folder> <project code> | --check <case folder> <test project folder> | --audit-copy <projects> <ledger> [ledger SHA256]");
            return 1;
    }
}
catch (Exception ex)
{
    // Never echo user paths, file names, message text or exception details.
    Console.Error.WriteLine("Pilot check failed. Verify local folders, test series and access. " + ex.GetType().Name);
    return 1;
}
