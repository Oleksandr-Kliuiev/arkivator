using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MimeKit;

namespace Arkiver.Pilot;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Series(string Run, string Project)
{
    public static Series Create(string project) =>
        new(Convert.ToHexString(RandomNumberGenerator.GetBytes(5)), ProjectCatalog.Normalize(project));

    public void Validate()
    {
        if (Run is not { Length: 10 } || !Run.All(char.IsAsciiHexDigitUpper) ||
            Project == null || !ProjectCatalog.IsCode(Project)) throw new InvalidDataException("series");
    }

    public static Series Read(string directory)
    {
        var file = Path.Combine(LocalFiles.Folder(directory), "series.json");
        using var input = LocalFiles.Open(file, 512);
        var series = JsonSerializer.Deserialize<Series>(input) ?? throw new InvalidDataException("series");
        series.Validate();
        return series;
    }

    public Sample[] Cases()
    {
        Validate();
        List<Sample> cases = [];
        foreach (var client in new[] { "Nye Outlook", "Klassisk Outlook", "Outlook på nett" })
        foreach (var network in new[] { "Kontor", "VPN" })
        foreach (var folder in new[] { "Innboks", "Sendt" })
        {
            int i = cases.Count;
            var code = (i % 3) switch
            {
                0 => Project.Replace('_', ' '),
                1 => "SV: " + Project.ToLowerInvariant().Replace('_', '-'),
                _ => "VS: " + Project
            };
            var number = (i + 1).ToString("00", CultureInfo.InvariantCulture);
            var tag = $"AT{Run}-{number}";
            cases.Add(new("T" + number, tag, client, network, folder, ProjectCatalog.StandardPhases[i % 3],
                $"{tag} {code} Prøve av arkivering", i % 4 is 1 or 2, i % 4 >= 2));
        }
        return cases.ToArray();
    }
}

public sealed record Sample(string Id, string Tag, string Client, string Network, string Folder, Phase Phase,
    string Subject, bool ExtraAttachment, bool Inline)
{
    public string Text => $"Kontroll {Tag}\r\nDette er en syntetisk testmelding.\r\nhttps://example.invalid/{Tag}";
    public string PdfName => Tag + ".pdf";
    public string TextName => Tag + ".txt";
    public string ImageName => Tag + ".png";
    public byte[] Note() => Encoding.UTF8.GetBytes($"Vedlegg {Tag}\r\nKontroll av æ, ø og å.\r\n");

    // The same small application icon as the Outlook ribbon. No remote image loads.
    public static byte[] Image() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAIAAAAlC+aJAAAAdklEQVR4nO3TsRGAMBAEMTJqJKH/LqAGAs/aWD9bwCn447yvpTvyBQD1AoB6AUC9AKBeAFAvGAV4JjuA+gDqA6hvP8AqAdTtAZjtcQEAZgR8fT4AgL8BRhwAAAAAAAAAAAAAAAAAQA2YOYA6gDqAOoA6gLrlAS9tgIPJbVa5WwAAAABJRU5ErkJggg==");

    // A tiny reproducible single-page PDF fixture. Only the generated hex tag varies.
    public byte[] Pdf()
    {
        if (Tag.Length != 15 || !Tag.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            throw new InvalidDataException("tag");
        var content = "0.03 0.37 0.35 rg 0 730 595 112 re f\n" +
            "1 1 1 rg BT /F 24 Tf 44 777 Td (ARE   /   Arkiver) Tj ET\n" +
            "0.09 0.19 0.21 rg BT /F 20 Tf 44 665 Td (Kontroll av vedlegg) Tj " +
            $"/F 15 Tf 0 -50 Td (Test-ID   {Tag}) Tj " +
            "/F 12 Tf 0 -35 Td (Dette er en testfil uten kundedata.) Tj ET\n";
        string[] objects = [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            $"<< /Length {content.Length} >>\nstream\n{content}endstream"
        ];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var table = new StringBuilder("xref\n0 6\n0000000000 65535 f \n");
        for (int i = 0; i < objects.Length; i++)
        {
            table.Append(pdf.Length.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var offset = pdf.Length;
        pdf.Append(table).Append($"trailer\n<< /Root 1 0 R /Size 6 >>\nstartxref\n{offset}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    public byte[] Message()
    {
        using var mail = new MimeMessage
        {
            Subject = Subject, MessageId = Tag + "@example.invalid",
            Date = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero)
        };
        mail.From.Add(new MailboxAddress("Pilot", "sender@example.invalid"));
        mail.To.Add(new MailboxAddress("Test", "recipient@example.invalid"));
        var body = new BodyBuilder { TextBody = Text };
        body.Attachments.Add(PdfName, Pdf(), new ContentType("application", "pdf"));
        if (ExtraAttachment)
        {
            // Keep the original CRLF bytes even when a mail transport rewraps MIME boundaries.
            var note = (MimePart)body.Attachments.Add(TextName, Note(), new ContentType("text", "plain"));
            note.ContentTransferEncoding = ContentEncoding.Base64;
        }
        if (Inline)
        {
            var image = body.LinkedResources.Add(ImageName, Image(), new ContentType("image", "png"));
            image.ContentId = Tag + ".png@example.invalid";
            body.HtmlBody = "<p>" + Text.Replace("\r\n", "<br>") + "</p><img alt=\"Arkiver\" src=\"cid:" + image.ContentId + "\">";
        }
        mail.Body = body.ToMessageBody();
        using var output = new MemoryStream();
        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        mail.WriteTo(format, output);
        return output.ToArray();
    }
}
