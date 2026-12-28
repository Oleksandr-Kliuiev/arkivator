using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arkiver;

public sealed record Grant(Guid UserId, string[] Projects,
    Dictionary<string, string[]>? PhaseAccess = null, string[]? MoveProjects = null)
{
    public bool Valid(Phase[]? known = null)
    {
        known ??= ProjectCatalog.StandardPhases;
        if (UserId == Guid.Empty || Projects is null ||
            (Projects.Length == 0 && (PhaseAccess?.Count ?? 0) == 0) ||
            Projects.Distinct().Count() != Projects.Length ||
            Projects.Any(p => p is null || !ProjectCatalog.IsCode(p))) return false;
        if (MoveProjects != null && (MoveProjects.Distinct().Count() != MoveProjects.Length ||
            MoveProjects.Any(code => code == null || !ProjectCatalog.IsCode(code) ||
                (!Projects.Contains(code) && (PhaseAccess == null || !PhaseAccess.TryGetValue(code,out var ids) ||
                    ids is not { Length: >= 2 }))))) return false;
        return PhaseAccess == null || PhaseAccess.All(pair =>
            ProjectCatalog.IsCode(pair.Key) && !Projects.Contains(pair.Key) &&
            pair.Value is { Length: > 0 } && pair.Value.Distinct().Count() == pair.Value.Length &&
            pair.Value.All(id => known.Any(phase => phase.Id == id)));
    }

    public bool Allows(string project, string? phase) =>
        Projects.Contains(project) ||
        (PhaseAccess != null && PhaseAccess.TryGetValue(project, out var phases)
            && phases.Length > 0 && (phase == null || phases.Contains(phase)));
}

public sealed record Settings(
    string ProjectRoot,
    string LedgerDirectory,
    string Origin,
    Guid TenantId,
    Guid ClientId,
    Guid ApiId,
    Grant[] Grants,
    long MaxBytes = 26214400,
    string? CertificateThumbprint = null,
    string? NetworkRoot = null,
    long ReserveBytes = 16777216,
    Phase[]? Phases = null,
    bool EnforceContentPolicy = false)
{
    // Phase folders in the order the panel shows them. The ID is stored in the ledger and
    // in PhaseAccess, so a folder can get another name while its ID stays.
    [JsonIgnore]
    public Phase[] PhaseList => Phases ?? ProjectCatalog.StandardPhases;

    public static Settings Load(string path)
    {
        var publicFolder = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal) || Contains(publicFolder, Path.GetFullPath(path)))
            throw new InvalidDataException("Use a local settings file outside the web root.");
        // The attributes of a missing file read as every flag at once, a link included.
        if (!File.Exists(path)) throw new InvalidDataException("Settings file not found.");
        for (FileSystemInfo? item = new FileInfo(path); item != null;
             item = item is FileInfo file ? file.Directory : ((DirectoryInfo)item).Parent)
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Linked settings files are not supported.");
        var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), new JsonSerializerOptions {
            AllowDuplicateProperties = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true
        }) ?? throw new InvalidDataException("Missing configuration.");
        settings.Validate();
        if (Contains(settings.ProjectRoot, Path.GetFullPath(path)) || Contains(publicFolder, settings.ProjectRoot) ||
            Contains(publicFolder, settings.LedgerDirectory))
            throw new InvalidDataException("Keep settings and ledger files outside public or project directories.");
        if (!Uri.TryCreate(settings.Origin, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.GetLeftPart(UriPartial.Authority) != settings.Origin ||
            uri.UserInfo.Length != 0 || uri.HostNameType != UriHostNameType.Dns ||
            string.IsNullOrWhiteSpace(settings.CertificateThumbprint))
            throw new InvalidDataException("Expected HTTPS origin and a certificate thumbprint.");
        return settings;
    }

    public void Validate()
    {
        if (MaxBytes is < 1024 or > 104857600 || ReserveBytes is < 0 or > 1099511627776 || TenantId == Guid.Empty || ClientId == Guid.Empty ||
            ApiId == Guid.Empty || ClientId == ApiId || Grants.Length == 0 ||
            !ValidPhases(PhaseList) || Grants.Any(g => g == null || !g.Valid(PhaseList)) ||
            Grants.Select(g => g.UserId).Distinct().Count() != Grants.Length)
            throw new InvalidDataException("Check IDs, size limit, phase folders and explicit per-user project grants.");
        if (NetworkRoot != null)
        {
            var segments = NetworkRoot.Split('\\');
            if (segments.Length < 4 || segments[0] != "" || segments[1] != "" ||
                Uri.CheckHostName(segments[2]) is not (UriHostNameType.Dns or UriHostNameType.IPv4) ||
                segments.Skip(2).Any(s => string.IsNullOrWhiteSpace(s) || s != s.Trim() || s.EndsWith('.') ||
                    s.Any(c => char.IsControl(c) || "/:*?\"<>|".Contains(c))))
                throw new InvalidDataException(@"NetworkRoot must be a UNC folder such as \\host\share\projects.");
        }
        foreach (var path in new[] { ProjectRoot, LedgerDirectory })
        {
            if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path) || Path.GetPathRoot(path) == path ||
                Path.GetFullPath(path) != Path.TrimEndingDirectorySeparator(path) ||
                path.StartsWith(@"\\", StringComparison.Ordinal))
                throw new InvalidDataException("Use existing, absolute local directories without trailing separators.");
            for (var node = new DirectoryInfo(path); node != null; node = node.Parent)
                if (node.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Linked directories are not supported.");
        }
        if (Contains(ProjectRoot, LedgerDirectory) || Contains(LedgerDirectory, ProjectRoot))
            throw new InvalidDataException("Project and ledger directories must be separate.");
    }

    // Checked with the Windows rules on every system: the names are folders on NTFS.
    static bool ValidPhases(Phase[] phases) =>
        phases is { Length: > 0 and <= 20 } && phases.All(p => p is { Id: not null, Name: not null } &&
            p.Id.Length is > 0 and <= 32 && p.Id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-') &&
            p.Name.Length is > 0 and <= 100 && p.Name == p.Name.Trim() && !p.Name.EndsWith('.') &&
            !p.Name.Any(c => char.IsControl(c) || "/\\:*?\"<>|".Contains(c)) && p.Name[0] != '.') &&
        phases.Select(p => p.Id).Distinct().Count() == phases.Length &&
        phases.Select(p => p.Name.Normalize()).Distinct(StringComparer.OrdinalIgnoreCase).Count() == phases.Length;

    static bool Contains(string root, string path) =>
        (path + Path.DirectorySeparatorChar).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public bool CanMove(Guid actor, string? project = null) =>
        Grants.Any(g => g.UserId == actor && g.MoveProjects is { Length: > 0 }
            && (project == null || g.MoveProjects.Contains(project)));

    public bool Allows(Guid actor, string project, string? phase = null) =>
        Grants.Any(grant => grant.UserId == actor && grant.Allows(project, phase));
}

public sealed class ArchiveProblem(int status, string code) : Exception(code)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public static ArchiveProblem Missing() => new(404, "not_found");
    public static ArchiveProblem Conflict() => new(409, "conflict");
    public static ArchiveProblem Review() => new(409, "review");
}
