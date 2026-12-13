using Microsoft.Data.Sqlite;

namespace Arkiver;

// Exception messages carry full paths, and archived file names hold the sender and
// subject. Log only what cannot contain mail data: types, numeric codes and our own
// method name.
public static class Fault
{
    public static string Describe(Exception error)
    {
        var parts = new List<string>();
        for (var e = error; e != null && parts.Count < 3; e = e.InnerException)
        {
            var text = e.GetType().Name;
            if (e is ArchiveProblem problem) text += $" {problem.Status} {problem.Code}";
            else if (e is SqliteException sqlite) text += $" sqlite {sqlite.SqliteErrorCode}/{sqlite.SqliteExtendedErrorCode}";
            else if (e.HResult != 0) text += $" 0x{e.HResult:X8}";
            parts.Add(text);
        }
        var where = Origin(error);
        return string.Join(" <- ", parts) + (where == null ? "" : " at " + where);
    }

    // "   at Arkiver.Archive.Save(Guid actor, ...) in /build/path/Archive.cs:line 63"
    // becomes "Archive.Save". Arguments and the build machine's path are dropped.
    static string? Origin(Exception error)
    {
        const string marker = "at Arkiver.";
        foreach (var line in (error.StackTrace ?? "").Split('\n'))
        {
            var start = line.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0) continue;
            var name = line[(start + marker.Length)..];
            var end = name.IndexOfAny(['(', ' ', '\r']);
            if (end >= 0) name = name[..end];
            // "Archive.<>c__DisplayClass7_0.<Save>b__0" is a lambda inside Archive.Save.
            var generated = name.IndexOf(".<", StringComparison.Ordinal);
            if (generated < 0) return name;
            var member = name.LastIndexOf('<') + 1;
            var close = name.IndexOf('>', member);
            return name[..generated] + (close > member ? "." + name[member..close] : "");
        }
        return null;
    }
}
