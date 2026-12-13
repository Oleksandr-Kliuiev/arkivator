namespace Arkiver;

public sealed record ProjectHit(string Code, string Name);
public sealed record ProjectList(ProjectHit[] Items, bool HasMore = false);

public sealed partial class ProjectCatalog
{
    // A second directory with the same code makes the whole project ambiguous,
    // even if only one of its names would match the search term.
    internal Dictionary<string, DirectoryInfo?> Candidates(Guid actor, CancellationToken ct)
    {
        var grant = settings.Grants.FirstOrDefault(g => g.UserId == actor);
        var folders = new Dictionary<string, DirectoryInfo?>(StringComparer.Ordinal);
        if (grant == null) return folders;
        var allowed = grant.Projects.ToHashSet(StringComparer.Ordinal);
        if (grant.PhaseAccess != null) allowed.UnionWith(grant.PhaseAccess.Keys);
        foreach (var folder in ProjectFolders())
        {
            ct.ThrowIfCancellationRequested();
            var code = DirectoryCode(folder.Name);
            if (code != null && allowed.Contains(code) && !folders.TryAdd(code, folder))
                folders[code] = null;
        }
        return folders;
    }

    internal static Func<string, string, bool> SearchTerm(string? query)
    {
        if (query is not { Length: <= 64 } || query.Any(char.IsControl))
            throw new ArchiveProblem(400, "invalid_search");
        var term = query.Trim().Normalize();
        if (term.Count(char.IsLetterOrDigit) < 2)
            throw new ArchiveProblem(400, "invalid_search");
        var digits = term.Replace("_", "").Replace(" ", "").Replace("-", "");
        var isNumber = digits.All(char.IsAsciiDigit) ||
            ((digits.StartsWith('p') || digits.StartsWith('P')) && digits.Skip(1).All(char.IsAsciiDigit));
        return (code, name) =>
            (isNumber && code.Replace("_", "").Contains(digits, StringComparison.OrdinalIgnoreCase)) ||
            name[8..].Normalize().Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    public ProjectList Search(Guid actor, string? query, CancellationToken ct = default)
    {
        const int limit = 10;
        var matches = SearchTerm(query);
        var hits = new List<ProjectHit>();
        foreach (var (code, folder) in Candidates(actor, ct).OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (folder == null || !matches(code,folder.Name)) continue;
            if (!IsDirectory(folder.FullName) || !Phases.Any(p => Available(actor, code, folder, p))) continue;
            if (hits.Count == limit) return new(hits.ToArray(), true);
            hits.Add(new(code, folder.Name));
        }
        return new(hits.ToArray());
    }

    public ProjectList Recent(Guid actor, IReadOnlyList<ProjectUse> uses, CancellationToken ct = default)
    {
        if (uses.Count == 0) return new([]);
        var folders = Candidates(actor, ct);
        var hits = new List<ProjectHit>();
        foreach (var use in uses)
        {
            ct.ThrowIfCancellationRequested();
            if (!folders.TryGetValue(use.Code, out var folder) || folder == null) continue;
            var phase = Phases.SingleOrDefault(p => p.Id == use.Phase);
            if (phase == null || !IsDirectory(folder.FullName) || !Available(actor, use.Code, folder, phase))
                continue;
            hits.Add(new(use.Code, folder.Name));
            folders.Remove(use.Code);
            if (hits.Count == 5) break;
        }
        return new(hits.ToArray());
    }
}
