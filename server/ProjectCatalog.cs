using System.Text.RegularExpressions;

namespace Arkiver;

public record Phase(string Id, string Name);
public record Project(string Code, string Name, Phase[] Phases);

public sealed partial class ProjectCatalog(Settings settings)
{
    public static readonly Phase[] Phases = [
        new("sales", "1-Salsfase"),
        new("design", "2-Prosjekteringsfase"),
        new("purchase", "3-Prosjektinnkjøp")
    ];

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

    static bool IsDirectory(string path)
    {
        if (!Directory.Exists(path)) return false;
        var attrs = File.GetAttributes(path);
        return attrs.HasFlag(FileAttributes.Directory) && !attrs.HasFlag(FileAttributes.ReparsePoint);
    }

    public static string? DirectoryCode(string name)
    {
        if (name.Length < 8 || (name.Length > 8 && !" -_".Contains(name[8]))) return null;
        var code = name[..8].ToUpperInvariant();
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
        var candidates = ProjectFolders().Where(d => d.Name.StartsWith(code, StringComparison.OrdinalIgnoreCase)
            && DirectoryCode(d.Name) == code).Take(2).ToArray();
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
        var path = part.Relative.Split(Path.DirectorySeparatorChar);
        var phase = Phases.SingleOrDefault(p => p.Id == part.Phase);
        if (path.Length != 3 || phase == null || phase.Name != path[1] ||
            path[2] != $".arkiver-{part.Id:N}.part" || !IsCode(part.Project) ||
            !path[0].StartsWith(part.Project, StringComparison.OrdinalIgnoreCase) ||
            (path[0].Length > part.Project.Length && !" -_".Contains(path[0][part.Project.Length])) ||
            path[0].IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw ArchiveProblem.Review();
        var projectDir = Path.Combine(settings.ProjectRoot, path[0]);
        var folder = Path.Combine(projectDir, phase.Name);
        if (!IsDirectory(settings.ProjectRoot) || !IsDirectory(projectDir) || !IsDirectory(folder))
            throw ArchiveProblem.Review();
        return Path.Combine(folder, path[2]);
    }

    // Reconciling a reserved name must not depend on the employee still having access
    // or on the project resolving for them: only the recorded folder says what became
    // of the file. The result settles a ledger state and is never returned to a client.
    internal string CheckedArchived(Receipt receipt)
    {
        var path = receipt.Relative.Split(Path.DirectorySeparatorChar);
        var phase = Phases.SingleOrDefault(p => p.Id == receipt.Phase);
        if (path.Length != 3 || phase == null || phase.Name != path[1] ||
            DirectoryCode(path[0]) != receipt.Project || !path[2].EndsWith(".eml", StringComparison.Ordinal) ||
            path[0].IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            path[2].IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw ArchiveProblem.Review();
        var projectDir = Path.Combine(settings.ProjectRoot, path[0]);
        var folder = Path.Combine(projectDir, phase.Name);
        if (!IsDirectory(settings.ProjectRoot) || !IsDirectory(projectDir) || !IsDirectory(folder))
            throw ArchiveProblem.Review();
        return Path.Combine(folder, path[2]);
    }

    // Never use a path from the request or ledger directly to read files.
    public string CheckedPath(Guid actor, string project, string phase, string relative)
    {
        return CheckedRelative(Destination(actor, project, phase), relative);
    }

    string CheckedRelative(string directory, string relative)
    {
        var name = Path.GetFileName(relative);
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw ArchiveProblem.Review();
        var file = Path.Combine(directory, name);
        if (Path.GetRelativePath(settings.ProjectRoot, file) != relative)
            throw ArchiveProblem.Review();
        return file;
    }
}
