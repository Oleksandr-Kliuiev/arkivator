using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Arkiver.Pilot;

public static class Kit
{
    public static void Write(string destination, Series series)
    {
        var samples = series.Cases();
        var final = LocalFiles.Local(destination);
        var parent = LocalFiles.Folder(Path.GetDirectoryName(final) ?? throw new InvalidDataException("parent"));
        if (Directory.Exists(final) || File.Exists(final)) throw new IOException("exists");
        var stage = LocalFiles.NewFolder(parent);
        try
        {
            // Publish all twelve cases together. Never merge with a previous run.
            WriteNew(stage, "series.json", JsonSerializer.SerializeToUtf8Bytes(series));
            var hashes = new StringBuilder();
            var journal = new StringBuilder("ID;Klient;Nett;Mappe;Fase;Testkode;Bygg;Operasjons-ID;Resultat;Avviks-ID\r\n");
            foreach (var sample in samples)
            {
                var dir = Directory.CreateDirectory(Path.Combine(stage, sample.Id)).FullName;
                void Part(string name, byte[] bytes)
                {
                    WriteNew(dir, name, bytes);
                    hashes.Append(Convert.ToHexString(SHA256.HashData(bytes)))
                        .Append("  ").Append(sample.Id).Append('/').Append(name).Append('\n');
                }
                Part("Eksempel.eml", sample.Message());
                Part(sample.PdfName, sample.Pdf());
                if (sample.ExtraAttachment) Part(sample.TextName, sample.Note());
                if (sample.Inline) Part(sample.ImageName, Sample.Image());
                Part("Emne.txt", Encoding.UTF8.GetBytes(sample.Subject));
                Part("Tekst.txt", Encoding.UTF8.GetBytes(sample.Text));
                journal.AppendJoin(';', sample.Id, sample.Client, sample.Network, sample.Folder, sample.Phase.Name,
                    sample.Tag, "", "", "Ikke testet", "").Append("\r\n");
            }
            WriteNew(stage, "SHA256SUMS", Encoding.ASCII.GetBytes(hashes.ToString()));
            WriteNew(stage, "Resultater.csv", Encoding.UTF8.GetBytes("\uFEFF" + journal));
            WriteNew(stage, "Start.html", Encoding.UTF8.GetBytes(Guide.Render(series, samples)));
            Directory.Move(stage, final);
        }
        catch
        {
            Directory.Delete(stage, recursive: true);
            throw;
        }
    }

    static void WriteNew(string directory, string name, byte[] bytes)
    {
        using var file = new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes);
    }
}
