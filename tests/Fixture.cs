global using Xunit;
using Arkiver;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text;

namespace Arkiver.Tests;

public abstract class Fixture : IDisposable
{
    protected readonly Guid Alice = Guid.NewGuid(), Bob = Guid.NewGuid();
    protected readonly Settings S;
    protected readonly Ledger Db;
    protected readonly Archive Store;
    protected readonly ProjectCatalog Catalog;
    protected readonly string Root, ProjectDir;
    protected const string Code = "P22_1087";
    protected const string Phase = "sales";

    protected Fixture()
    {
        Root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"arkiver-{Guid.NewGuid():N}")).FullName;
        var dirs = Directory.CreateDirectory(Path.Combine(Root,"projects")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(Root,"data")).FullName;
        S = new(dirs, data, "https://test.invalid", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            [new(Alice, [Code]), new(Bob, [Code])], 4096);
        S.Validate();
        ProjectDir = Path.Combine(dirs, Code + " Eksempel");
        foreach (var phase in ProjectCatalog.StandardPhases) Directory.CreateDirectory(Path.Combine(ProjectDir, phase.Name));
        Directory.CreateDirectory(Path.Combine(dirs, "P22_10870 Kontroll"));
        Catalog = new(S);
        Db = new(S);
        Store = new(S, Catalog, Db, NullLogger<Archive>.Instance);
    }

    protected static byte[] Mail(string? id = "are@test.invalid", string subject = "P22 1087 Leveranse")
    {
        string[] lines = [
            "From: Ola <ola@test.invalid>", "To: Team <team@test.invalid>",
            "Date: Tue, 24 Nov 2026 07:18:00 +0000",
            "Subject: " + subject, "MIME-Version: 1.0", "Content-Type: multipart/mixed; boundary=ARE",
            "", "--ARE", "Content-Type: text/plain; charset=UTF-8", "", "Hei!", "--ARE",
            "Content-Type: application/octet-stream; name=sample.bin",
            "Content-Disposition: attachment; filename=sample.bin", "Content-Transfer-Encoding: base64",
            "", "AAECA/8=", "--ARE--", ""
        ];
        return Encoding.UTF8.GetBytes((id == null ? "" : $"Message-ID: <{id}>\r\n") + string.Join("\r\n", lines));
    }

    protected Task<Outcome> Save(byte[] body, Guid? id = null, Guid? actor = null, string phase = Phase) =>
        Store.Save(actor ?? Alice, id ?? Guid.NewGuid(), Code, phase, new MemoryStream(body), default);

    protected string[] Files(string pattern = "*.eml") =>
        Directory.GetFiles(S.ProjectRoot, pattern, SearchOption.AllDirectories);
    public void Dispose()
    {
        Db.Dispose();
        Directory.Delete(Root, recursive: true);
        GC.SuppressFinalize(this);
    }
}
