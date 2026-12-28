using System.Text.RegularExpressions;

namespace Arkiver;

public record Phase(string Id, string Name);
public record Project(string Code, string Name, Phase[] Phases);

public sealed partial class ProjectCatalog(Settings settings)
{
    // The folders ARE confirmed. Settings may name others, see Settings.PhaseList.
    public static readonly Phase[] StandardPhases = [
        new("sales", "1-Salsfase"),
        new("design", "2-Prosjekteringsfase"),
        new("purchase", "3-Prosjektinnkjøp")
    ];
    Phase[] Phases => settings.PhaseList;

    [GeneratedRegex(@"\AP([0-9]{2})[ _-]+([0-9]{4})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();
    public static bool IsCode(string value) => value.Length == 8 && value[0] == 'P' && value[3] == '_' && CodePattern().IsMatch(value);

    public static string Normalize(string? input)
    {
        if (input is not { Length: > 0 and <= 32 }) throw new ArchiveProblem(400, "invalid_number");
        var match = CodePattern().Match(input.Trim());
        if (!match.Success) throw new ArchiveProblem(400, "invalid_number");
        return $"P{match.Groups[1].Value}_{match.Groups[2].Value}";
    }

    internal bool IsPhase(string id) => Phases.Any(p => p.Id == id);

    static bool IsDirectory(string path)
    {
        if (!Directory.Exists(path)) return false;
        var attrs = File.GetAttributes(path);
        return attrs.HasFlag(FileAttributes.Directory) && !attrs.HasFlag(FileAttributes.ReparsePoint);
    }

    public static string? DirectoryCode(string name)
    {
        // "P22_1087 Navn", "P22-1087 Navn" and "P22 1087" are one project. Two such
        // folders side by side make the number ambiguous, and nothing is saved.
        if (name.Length < 8 || !" -_".Contains(name[3]) || (name.Length > 8 && !" -_".Contains(name[8]))) return null;
        var code = $"{name[..3]}_{name[4..8]}".ToUpperInvariant();
        return IsCode(code) ? code : null;
    }

    IEnumerable<DirectoryInfo> ProjectFolders()
    {
        if (!IsDirectory(settings.ProjectRoot)) throw new ArchiveProblem(503, "unavailable");
        return new DirectoryInfo(settings.ProjectRoot).EnumerateDirectories();
    }

    bool Available(Guid actor, string code, DirectoryInfo folder, Phase phase) =>
        settings.Allows(actor, code, phase.Id) && IsDirectory(Path.Combine(folder.FullName, phase.Name));

    public Project Resolve(Guid actor, string? number)
    {
        var code = Normalize(number);
        if (!settings.Allows(actor, code)) throw ArchiveProblem.Missing();
        var candidates = ProjectFolders().Where(d => DirectoryCode(d.Name) == code).Take(2).ToArray();
        if (candidates.Length == 0) throw ArchiveProblem.Missing();
        if (candidates.Length != 1) throw new ArchiveProblem(409, "ambiguous");
        var folder = candidates[0];
        if (!IsDirectory(folder.FullName)) throw ArchiveProblem.Missing();
        var available = Phases.Where(p => Available(actor, code, folder, p)).ToArray();
        return new Project(code, folder.Name, available);
    }

    public string Destination(Guid actor, string project, string phase)
    {
        var result = Resolve(actor, project);
        var target = result.Phases.SingleOrDefault(p => p.Id == phase) ?? throw ArchiveProblem.Missing();
        return Path.Combine(settings.ProjectRoot, result.Name, target.Name);
    }

    // A user may lose access before restart. Only the service may clean its previously
    // tracked, exact part file; never make this maintenance path available over the API.
    public string CheckedTemporary(Part part)
    {
        var name = RecordedName(part.Relative, part.Project);
        if (name != $".arkiver-{part.Id:N}.part") throw ArchiveProblem.Review();
        return Path.Combine(CurrentFolder(part.Project, part.Phase), name);
    }

    // Reconciling a reserved name must not depend on the employee still having access
    // or on the project resolving for them: only the recorded folder says what became
    // of the file. The result settles a ledger state and is never returned to a client.
    internal string CheckedArchived(Receipt receipt)
    {
        var name = RecordedName(receipt.Relative, receipt.Project);
        if (!name.EndsWith(".eml", StringComparison.Ordinal)) throw ArchiveProblem.Review();
        return Path.Combine(CurrentFolder(receipt.Project, receipt.Phase), name);
    }

    // The ledger keeps the path as it was when the file was saved. A project folder may be
    // renamed later ("P22_1087 Fjord" to "P22_1087 Fjordtunet"). Its number identifies it, as
    // for every new save, so only the file name is taken from the record, and only from a
    // record of this very project. What the file holds is always checked by its digest.
    static string RecordedName(string relative, string project)
    {
        var path = relative.Split(Path.DirectorySeparatorChar);
        if (path.Length != 3 || DirectoryCode(path[0]) != project || path[1].Length == 0 ||
            string.IsNullOrWhiteSpace(path[2]) || path[2] is "." or ".." ||
            path[2].IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw ArchiveProblem.Review();
        return path[2];
    }

    // The one folder with this number, without asking who is allowed to see it.
    string CurrentFolder(string project, string phaseId)
    {
        var phase = Phases.SingleOrDefault(p => p.Id == phaseId);
        if (phase == null || !IsDirectory(settings.ProjectRoot)) throw ArchiveProblem.Review();
        var matches = ProjectFolders().Where(d => DirectoryCode(d.Name) == project).Take(2).ToArray();
        if (matches.Length != 1 || !IsDirectory(matches[0].FullName)) throw ArchiveProblem.Review();
        var folder = Path.Combine(matches[0].FullName, phase.Name);
        return IsDirectory(folder) ? folder : throw ArchiveProblem.Review();
    }

    // Never use a path from the request or ledger directly to read files.
    public string CheckedPath(Guid actor, string project, string phase, string relative)
    {
        return Path.Combine(Destination(actor, project, phase), RecordedName(relative, project));
    }
}
