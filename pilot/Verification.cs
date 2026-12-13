using System.Security.Cryptography;
using MimeKit;

namespace Arkiver.Pilot;

public sealed record CaseResult(string Id, string Result);
public sealed record FileReport(string Run, CaseResult[] Cases)
{
    public string Scope => "files_only";
    public int Verified => Cases.Count(c => c.Result == "ok");
    public bool AllFilesVerified => Cases.Length == 12 && Verified == 12;
    public bool OutlookAndNetworkVerified => false;
}

public static class Verification
{
    // Read only the three direct phase directories in the named test project.
    // Open only files whose archive name contains a generated marker for this run.
    public static FileReport Read(Series series, string directory)
    {
        var samples = series.Cases();
        var root = LocalFiles.Folder(directory);
        var folder = Path.GetFileName(root);
        if (!folder.StartsWith(series.Project, StringComparison.OrdinalIgnoreCase) ||
            (folder.Length > 8 && !" -_".Contains(folder[8]))) throw new InvalidDataException("project");
        var files = new List<(Phase Phase, string Path)>();
        foreach (var phase in ProjectCatalog.Phases)
        {
            var dir = LocalFiles.Folder(Path.Combine(root, phase.Name));
            foreach (var path in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(path);
                if (!name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase) ||
                    !name.Contains("AT" + series.Run + "-", StringComparison.OrdinalIgnoreCase)) continue;
                files.Add((phase, path));
                if (files.Count > 120) throw new InvalidDataException("too_many_candidates");
            }
        }

        var results = new List<CaseResult>();
        foreach (var sample in samples)
        {
            var hits = files.Where(f => Path.GetFileName(f.Path).Contains(sample.Tag,
                StringComparison.OrdinalIgnoreCase)).ToList();
            string result = hits.Count switch
            {
                0 => "missing",
                > 1 => "multiple",
                _ when hits[0].Phase.Id != sample.Phase.Id => "wrong_phase",
                _ => Inspect(sample, hits[0].Path)
            };
            results.Add(new(sample.Id, result));
        }
        return new(series.Run, results.ToArray());
    }

    static bool Matches(MimePart part, byte[] expected)
    {
        if (part.Content == null) return false;
        using var decoded = new MemoryStream();
        part.Content.DecodeTo(decoded);
        return SHA256.HashData(decoded.ToArray()).AsSpan().SequenceEqual(SHA256.HashData(expected));
    }

    static string Inspect(Sample c, string path)
    {
        try
        {
            using var stream = LocalFiles.Open(path, 8 * 1024 * 1024);
            using var mail = MimeMessage.Load(stream);
            if (mail.Subject?.Contains(c.Tag, StringComparison.Ordinal) != true ||
                !mail.Subject.Contains(c.Subject[(c.Tag.Length + 1)..], StringComparison.Ordinal))
                return "subject";
            var body = (mail.TextBody ?? "") + "\n" + (mail.HtmlBody ?? "");
            if (!body.Contains("Kontroll " + c.Tag, StringComparison.Ordinal) ||
                !body.Contains("Dette er en syntetisk testmelding.", StringComparison.Ordinal) ||
                !body.Contains("https://example.invalid/" + c.Tag, StringComparison.Ordinal)) return "body";
            var parts = mail.BodyParts.OfType<MimePart>().ToArray();
            bool Attachment(string name, byte[] expected)
            {
                var matches = parts.Where(p => p.FileName == name).ToArray();
                return matches.Length == 1 && Matches(matches[0], expected);
            }
            if (!Attachment(c.PdfName, c.Pdf())) return "pdf";
            if (c.ExtraAttachment && !Attachment(c.TextName, c.Note())) return "txt";
            if (c.Inline && !parts.Any(p => p.ContentType.MediaType.Equals("image", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(p.ContentId) &&
                mail.HtmlBody?.Contains("cid:" + p.ContentId, StringComparison.OrdinalIgnoreCase) == true &&
                Matches(p, Sample.Image()))) return "inline_image";
            return "ok";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or
            FormatException or ArgumentException or NotSupportedException)
        {
            return "unreadable";
        }
    }
}
