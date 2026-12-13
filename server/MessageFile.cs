using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;

namespace Arkiver;

public record MessageFile(string Key, string Digest, string Name)
{
    internal static readonly TimeZoneInfo Oslo = TimeZoneInfo.FindSystemTimeZoneById(
        OperatingSystem.IsWindows() ? "W. Europe Standard Time" : "Europe/Oslo");
    static readonly Regex Unsafe = new(@"[\p{C}<>:""/\\|?*\s]+", RegexOptions.CultureInvariant);

    static string Clean(string? value, int limit)
    {
        var clean = Unsafe.Replace(value ?? "", "_").Trim('_', '.', ' ');
        if (clean.Length == 0) return "Ukjent";
        return string.Concat(clean.EnumerateRunes().Take(limit).Select(r => r.ToString())).TrimEnd('.');
    }

    public static async Task<string> CopyAsync(Stream input, Stream output, long limit, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long bytes = 0;
            int size;
            while ((size = await input.ReadAsync(buffer, ct)) > 0)
            {
                bytes += size;
                if (bytes > limit) throw new ArchiveProblem(413, "too_large");
                hash.AppendData(buffer, 0, size);
                await output.WriteAsync(buffer.AsMemory(0, size), ct);
            }
            if (bytes == 0) throw new ArchiveProblem(422, "invalid_mail");
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    public static async Task<MessageFile> ReadAsync(Stream source, string digest, Guid id, CancellationToken ct)
    {
        source.Position = 0;
        try
        {
            // Only inspect headers. Never render, unpack or reserialize the MIME body.
            using var mail = await MimeMessage.LoadAsync(source, MimeContentStorage.Source, ct);
            var sender = mail.From.Mailboxes.FirstOrDefault();
            if (sender is null || string.IsNullOrWhiteSpace(sender.Address) || mail.Body == null ||
                mail.Date == DateTimeOffset.MinValue ||
                mail.Headers.Count(h => h.Id == HeaderId.MessageId) > 1)
                throw new ArchiveProblem(422, "invalid_mail");
            var messageId = mail.MessageId;
            var key = string.IsNullOrWhiteSpace(messageId)
                ? "sha:" + digest
                : "id:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(messageId)));
            var time = TimeZoneInfo.ConvertTime(mail.Date, Oslo).ToString("yyyy-MM-dd_HHmm", CultureInfo.InvariantCulture);
            var from = Clean(string.IsNullOrWhiteSpace(sender.Name) ? sender.Address : sender.Name, 25);
            var subject = Clean(mail.Subject, 55);
            return new(key, digest, $"{time}_{from}_{subject}_{id.ToString("N")[..10]}.eml");
        }
        catch (Exception e) when (e is FormatException or ArgumentException)
        {
            throw new ArchiveProblem(422, "invalid_mail");
        }
    }
}
