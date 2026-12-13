using System.Net;
using System.Text;

namespace Arkiver.Pilot;

internal static class Guide
{
    static string Html(string text) => WebUtility.HtmlEncode(text);

    public static string Render(Series series, Sample[] samples)
    {
        var rows = new StringBuilder();
        foreach (var c in samples)
        {
            var files = $"""<a href="{c.Id}/{c.PdfName}">PDF</a>""";
            if (c.ExtraAttachment) files += $"""<a href="{c.Id}/{c.TextName}">TXT</a>""";
            var inline = c.Inline ? $"""<a href="{c.Id}/{c.ImageName}">Sett inn bilde</a>""" : "—";
            rows.AppendLine($"""
                <tr>
                  <th scope="row">{c.Id}</th>
                  <td><strong>{Html(c.Client)}</strong><br>{c.Network} · {c.Folder}</td>
                  <td><span>{Html(c.Subject)}</span><br><a href="{c.Id}/Tekst.txt">Meldingstekst</a></td>
                  <td>{files}</td><td>{inline}</td><td>{Html(c.Phase.Name)}</td>
                </tr>
                """);
        }
        return $$"""
            <!doctype html>
            <html lang="nb">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">
              <title>Arkiver · Prøveserie {{series.Run}}</title>
              <style>
                * { box-sizing:border-box }
                body { font:15px/1.5 "Segoe UI",system-ui,sans-serif; color:#183035; margin:0; background:#f2f6f6 }
                main { max-width:1210px; margin:auto; padding:30px 24px }
                header { padding:26px 30px; background:#074e4b; color:white; border-radius:15px }
                header b { letter-spacing:.1em; font-size:12px; color:#a9ece1 }
                h1 { margin:5px 0; font-size:clamp(24px,3vw,33px); letter-spacing:-.02em }
                h2 { font-size:19px; margin:24px 0 8px }
                header p { margin:0; color:#daefec }
                a { color:#075e59; font-weight:600; display:inline-block; margin-right:9px; text-underline-offset:3px }
                ol { padding-left:24px; max-width:98ch }
                li { margin-bottom:5px }
                section { overflow-x:auto; border-radius:12px; background:white; border:1px solid #cfdddd }
                table { width:100%; border-collapse:collapse; font-size:14px; text-align:left }
                td,th { padding:13px 12px; border-bottom:1px solid #dfebeb; vertical-align:top }
                thead { background:#dcece9; color:#114741 }
                tbody tr:nth-child(4n+1) { border-top:2px solid #92b9b1 }
                tbody tr:hover { background:#f1faf7 }
                td span { font:13px ui-monospace,monospace; user-select:all; overflow-wrap:anywhere }
                td:nth-child(2),td:last-child { white-space:nowrap }
                aside { border-left:4px solid #cd8b1e; padding:11px 16px; background:#fff7e8; margin-top:16px }
                @media(max-width:770px) {
                  main { padding:14px } header { padding:20px }
                  table,tbody,tr,td,th { display:block } thead { display:none }
                  tbody { padding:0 14px } tr { padding:10px 0 }
                  td,th { border:0; padding:3px } th { color:#075e59 }
                  td:nth-child(4)::before { content:"Vedlegg  " } td:nth-child(5)::before { content:"I teksten  " }
                  td:last-child::before { content:"Fase  " }
                }
                @media print {
                  @page { size:A4 landscape; margin:10mm }
                  main,header { padding:0 } body,header,header b,header p { color:black; background:white; font-size:11px }
                  h1 { font-size:20px } h2 { font-size:14px; margin:9px 0 } td,th { padding:5px }
                  table,td span { font-size:10px } tr { break-inside:avoid } section { overflow:visible }
                }
              </style>
            </head>
            <body><main>
              <header><b>ARE &nbsp; / &nbsp; ARKIVER &nbsp; / &nbsp; PILOT</b>
                <h1>Tolv prøver i Outlook</h1>
                <p>Prosjekt {{series.Project}} · Prøveserie {{series.Run}} · Tre klienter · Kontor og VPN</p>
              </header>
              <h2>Forbered én melding per rad</h2>
              <ol>
                <li>Bruk bare avtalte testkontoer og en separat testmappe. Før byggnummer og resultat i en kopi av
                    <a href="Resultater.csv">Resultater.csv</a></li>
                <li>Lag en ny melding med emne og tekst fra raden. Legg ved PDF og eventuell TXT-fil.
                    Bruk «Sett inn bilde» i meldingsteksten når raden har en PNG-fil. Behold testkoden i emnet.</li>
                <li>For innboksen bruker du meldingen mottatt fra den andre testkontoen. For sendt bruker du din egen sendte melding.
                    Velg riktig klient og nett, åpne Arkiver og kontroller prosjekt og fase.</li>
                <li>Åpne den lagrede filen. Kontroller mottakere, tekst, vedlegg, eventuelt bilde og lenke. Noter operasjons-ID.
                    Bekreft at originalen fortsatt ligger i Outlook. Gjenta for alle radene.</li>
              </ol>
              <aside>Ingen meldinger sendes fra dette settet. Eksempel.eml er en lokal referanse.
                En lokalt åpnet fil dokumenterer ikke en test i innboksen eller i Sendte elementer.</aside>
              <h2>Testoversikt</h2>
              <section aria-label="Prøvemeldinger">
                <table>
                  <thead><tr><th>ID</th><th>Klient og mappe</th><th>Emne og tekst</th><th>Vedlegg</th><th>I teksten</th><th>Arkiver i</th></tr></thead>
                  <tbody>{{rows}}</tbody>
                </table>
              </section>
              <p>Hver mappe T01–T12 inneholder også Emne.txt. Bruk <a href="SHA256SUMS">kontrollsummene</a> for å sjekke originalfilene.
                 Ikke registrer emner, adresser, innhold eller tilgangstoken i resultatlisten.</p>
            </main></body></html>
            """;
    }
}
