namespace Arkiver.Pilot;

internal static class LocalFiles
{
    // Pilot commands never use a service configuration, UNC share or linked parent.
    public static string Local(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("path");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidDataException("local");
        if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(full)!).DriveType != DriveType.Fixed)
            throw new InvalidDataException("fixed_disk");
        return full;
    }

    public static string Folder(string path)
    {
        var full = Local(path);
        for (var dir = new DirectoryInfo(full); dir != null; dir = dir.Parent)
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("directory");
        return full;
    }

    public static FileStream Open(string path, long limit)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new InvalidDataException("regular_file");
        var stream = File.OpenRead(path);
        if (stream.CanSeek && stream.Length is > 0 && stream.Length <= limit) return stream;
        stream.Dispose();
        throw new InvalidDataException("file_size");
    }

    public static string Scratch()
    {
        // macOS reports /var/folders via TMPDIR, where /var itself is a system link.
        var temp = Path.GetTempPath();
        if (OperatingSystem.IsMacOS() && temp.StartsWith("/var/", StringComparison.Ordinal) &&
            Directory.ResolveLinkTarget("/var", true)?.FullName == "/private/var")
            temp = "/private" + temp;
        return NewFolder(Folder(temp));
    }

    public static string NewFolder(string parent)
    {
        var root = Path.Combine(parent, "Arkiver-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(root) || File.Exists(root)) throw new IOException("exists");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(root);
        else Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return Folder(root);
    }
}
