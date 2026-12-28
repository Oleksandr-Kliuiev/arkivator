# Arkiver 0.9.1 · verktøy for prøvekjøring

Verktøyet kjører lokalt uten installasjon av tjenesten. Det åpner ingen nettverksport, bruker ingen Microsoft-konto og sender ingen meldinger. Bruk kun syntetiske data. Bruk samme utgivelse av tjeneste og pilotverktøy.

| Pakke | Hvem | Innhold |
| --- | --- | --- |
| `Arkiver-Pilot-win-x64` | IT | Prøveverktøy for Windows x64 og mappen `Cases` |
| `Arkiver-Cases` | Testdeltakere | De samme tolv prøvene uten programfiler |
| `Arkiver-ARE-win-x64` | IT ved godkjent installasjon | Tjeneste, Outlook-panel og driftsverktøy |

Kontroller SHA-256 mot kontrollsummen for den mottatte ZIP-filen. Pakk ut i en ny lokal mappe. Kjør kommandoene nedenfor fra den utpakkede pilotpakken. En kopi av prøvefilene skal aldri ligge under tjenestens webrot.

## 1. Test arkivfunksjonene før installasjon

Bruk vanlig PowerShell fra en lokal konto med en skrivbar midlertidig mappe på NTFS. Ingen tjenestekonto, produksjonskonfigurasjon eller administratorrettigheter trengs til denne testen.

```powershell
$tool = '.\win-x64\Arkiver.Pilot.exe'
& $tool --self-test
$LASTEXITCODE
```

Kontroller `Passed` og alle ni trinn, inklusive `cleanup`. Verktøyet oppretter en unik midlertidig mappe og en egen database. Det prøver fasebegrensninger, tolv EML-filer, vedlegg, bilder, duplikat, flytting og retur, gjenåpning av registeret og avvisning av en endret fil. Det sletter sin egen testmappe ved normal avslutning. Ved et avbrudd kan en mappe med navnet `Arkiver-` og en tilfeldig ID ligge igjen i brukerens midlertidige mappe.

Prøven gjelder maskinen, volumet og brukeren som kjører verktøyet. `ServiceAccountAndOutlookVerified` står alltid som `false`. Verifiser Windows-tjenesten, de faktiske NTFS-rettighetene, sertifikatet, Entra, Outlook og VPN separat.

## 2. Forbered en prøveserie

Åpne `Cases\Start.html` lokalt. Den medfølgende serien bruker `P22_1087`. Bruk bare en avtalt testrot med riktig prosjekt og de tre fasemappene. Fordel den samme serien mellom deltakerne. Lag en ny serie hvis koden er annerledes eller dere vil gjenta prøven med nye meldinger.

```powershell
& $tool --create .\NySerie P24_0150
```

Velg et nytt mappenavn. En eksisterende mappe overskrives ikke. En ny serie får en egen kode og egne kontrollsummer. Behold `series.json` sammen med prøvene. Hver mappe T01–T12 har et emne, tekst, PDF og eventuelt et ekstra vedlegg eller bilde. Bruk `Start.html` som veiledning og fyll ut en separat kopi av `Resultater.csv`. Før bare byggnummer, operasjons-ID, resultat og eventuell avviks-ID.

`Eksempel.eml` er en referanse for lokal testing. Adressene er fiktive. Ikke importer eller arkiver referansefilene i prosjektet som skal brukes til den virkelige Outlook-prøven. Lag nye meldinger mellom godkjente testkontoer etter avtale med IT. Behold testkoden i emnet og bruk filene i riktig rad. Meldinger må faktisk ligge i riktig Outlook-mappe ved arkivering.

## 3. Kontroller lagrede testfiler

Før dere tester flytting, kjør en kontroll på den lokale testprosjektmappen eller en isolert kopi. Bruk hele stien til **prosjektet**, med fasemappene rett under. Hvis dere har laget en ny serie, bytt ut `Cases` med den mappen og bruk tilhørende prosjekt.

```powershell
& $tool --check .\Cases 'D:\ARE-Test\Projects\P22_1087 Eksempel'
$LASTEXITCODE
```

Verktøyet åpner bare EML-filer med prøveseriens markør i navnet i de tre direkte fasemappene. Kontrollen endrer ingen filer. Den ser etter ID, forventet emnetekst, markører i meldingsteksten, testlenke, SHA-256 for forventede vedlegg og eventuelt det innebygde bildet med tilsvarende CID-referanse. Selve Outlook-eksporten kan ha andre transporthoder enn referansefilen. Ingen identiske EML-byte kreves mellom de to.

| Resultat | Oppfølging |
| --- | --- |
| `ok` | Én gjenkjent fil i forventet fase bestod innholdskontrollene. |
| `missing`, `multiple`, `wrong_phase` | Kontroller serie, emne, filnavn, antall og plassering. En omdøpt fil uten markør kan ikke identifiseres. |
| `subject`, `body` | Sjekk testkode, emne og tekst. En omskrevet testlenke kan kreve manuell vurdering. |
| `pdf`, `txt`, `inline_image` | Sjekk navn, filinnhold og eventuell bildekonvertering. Behold originalen og undersøk før ny prøve. |
| `unreadable` | Sjekk tilgang, lenker, MIME-format og størrelse. Denne prøven har en grense på 8 MiB per testfil. |

Returkode 0 betyr gjennomført kontroll uten registrerte avvik. Kode 1 gjelder feil i argumenter, mappe eller oppsett. Kode 2 betyr mislykket egenprøve eller avvik i filsettet. `OutlookAndNetworkVerified` står alltid som `false`. Kontroller avsender, mottakere, hele meldingen, vedlegg, synlig bilde, journal, uendret original og faktisk klient og nett i [pilotprotokollen](PILOT.md). Filkontrollen alene kan ikke avgjøre om piloten er godkjent.

## 4. Kontroller en samlet sikkerhetskopi av testarkivet

Ta en konsistent kopi mens testtjenesten er stoppet og ingen endrer prosjektfilene. Ta vare på prosjektroten, registermappen og konfigurasjonen fra samme tidspunkt. Registrer SHA-256 for den lukkede databasen på kildesiden og beskytt kontrollsummen separat. Bruk en lokal, isolert kopi med de opprinnelige mappenavnene, uten koblinger eller nettverksstier. Hold konfigurasjonen utenfor kontrollen.

```powershell
# Ved sikkerhetskopiering, mens testtjenesten er stoppet
$referanse = (Get-FileHash -Algorithm SHA256 -LiteralPath 'D:\ARE-Test\Data\arkiver.sqlite').Hash

# På den isolerte kopien, med referansen som ble registrert ved sikkerhetskopiering
& $tool --audit-copy 'D:\Gjenoppretting\Projects' 'D:\Gjenoppretting\Data' $referanse
$LASTEXITCODE
```

Første argument er **hele prosjektroten**. Andre argument er mappen som inneholder `arkiver.sqlite`. Det siste argumentet er valgfritt. Uten en uavhengig kontrollsum er `ReferenceMatched` tomt. Da kan verktøyet bare bekrefte indre samsvar. En eldre, komplett kopi kan også være konsistent.

Kontrollen åpner registeret skrivebeskyttet og sjekker SQLite, operasjoner, duplikater, flyttinger og kvitteringer. Den leser EML-filer direkte i fasemappene som registeret kjenner, i hver gjenkjent prosjektmappe. Et register fra før 0.9.0 har alltid de tre standardmappene. En prosjektmappe med nytt navn godtas når nummeret er det samme. Hver registrert original kontrolleres én gang med SHA-256. Andre undermapper, tilgangsregler og konfigurasjonsfiler ligger utenfor kontrollen. Et aktivt register, journalfiler og WAL-format avvises. Det gjøres ingen automatisk reparasjon.

| Felt eller kode | Tolkning |
| --- | --- |
| `Completed`, `Passed` | Kontrollen må være fullført uten avvik og minst én original må være bekreftet. Returkode 0 betyr bestått. Kode 2 betyr avvik eller at kopien ikke kunne kontrolleres. |
| `ReferenceMatched`, `reference_mismatch` | Ved avvik stanser kontrollen før lesing av e-post. Bekreft tidspunkt og versjon mot den separat lagrede kontrollsummen. |
| `VerifiedFiles`, `Originals`, `Duplicates`, `Moves` | Sammenlign antall unike filer, duplikatkvitteringer og gjennomførte flyttinger med testloggen. `FailedUploads` teller avsluttede, mislykkede overføringer. |
| `hash_mismatch`, `missing_eml`, `untracked_eml` | Undersøk endrede, manglende eller uregistrerte filer. Også manuelt lagrede EML-filer utløser avvik. Behold alle originaler. |
| `unresolved_operation`, `unresolved_move`, `unfinished_part`, `invalid_event` | Behold kopien uendret. Undersøk avbrutte operasjoner og journalen i en separat gjenopprettingstest. |
| `IssueCount`, `Counts`, `Examples` | Alle avvik telles. Inntil 50 eksempler viser kode og eventuell ID. Rapporten inneholder ingen emner, avsenderadresser, filnavn eller stier. |

En kopi tatt med `Manage-Arkiver.ps1 -Action Backup` mens tjenesten går, kontrolleres på samme måte. `Sha256` i svaret fra kommandoen er referansen. E-post som ble arkivert etter kopien, vises som `untracked_eml`.

Åpne kvitteringer etter gjenoppretting i et eget testmiljø. Kontroller også tjenestekonto, NTFS, rettigheter og klienter før bruk. Behold sikkerhetskopien urørt.
