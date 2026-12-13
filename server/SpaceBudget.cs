namespace Arkiver;

// Admission control only. A different process can still consume the volume during a write.
// Keep normal I/O error handling and recovery even when the initial estimate fits.
internal sealed class SpaceBudget(Settings settings)
{
    readonly Lock gate = new();
    long outstanding;

    internal static long? Free(string directory)
    {
        try
        {
            var volume = OperatingSystem.IsWindows() ? Path.GetPathRoot(directory)! : directory;
            return new DriveInfo(volume).AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public IDisposable Reserve(string directory, long? length)
    {
        var bytes = length ?? settings.MaxBytes;
        if (bytes < 0 || bytes > settings.MaxBytes) throw new ArchiveProblem(413, "too_large");
        lock (gate)
        {
            var files = Free(directory);
            var data = Free(settings.LedgerDirectory);
            if (files == null || data == null) throw new ArchiveProblem(503, "storage");
            if (files < settings.ReserveBytes + outstanding + bytes || data < settings.ReserveBytes)
                throw new ArchiveProblem(507, "storage_low");
            outstanding += bytes;
            return new Lease(this, bytes);
        }
    }

    sealed class Lease(SpaceBudget budget, long bytes) : IDisposable
    {
        bool released;
        public void Dispose()
        {
            lock (budget.gate)
            {
                if (released) return;
                budget.outstanding -= bytes;
                released = true;
            }
        }
    }
}
