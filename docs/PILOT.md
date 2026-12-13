# Arkiver · pilot hos ARE

**Mål** — to ansatte skal kunne lagre innkommende og sendte meldinger i riktig prosjekt uten ekstra kopier. Sett av én uke etter teknisk godkjenning. Start med syntetiske meldinger og en separat testmappe.

Versjon ______  Ansvarlig hos IT ______  Ansvarlig hos ARE ______  Periode ______

## Klargjøring i 0.8.0

- [ ] Kontroller SHA-256 for hver pakke. Kjør `--self-test` i den separate pilotpakken på et lokalt NTFS-volum. Registrer maskintype, programversjon og utfall.
- [ ] Bruk samme prøveserie for IT og begge deltakere. Åpne `Start.html` i prøvefilene og ta en kopi av `Resultater.csv`. T01–T04 gjelder nye Outlook, T05–T08 klassisk Outlook og T09–T12 nettleseren.
- [ ] Etter godkjent oppsett kjører IT `Test-Client.ps1` fra tjenestepakken separat på kontoret og via VPN. Noter valgt nett, faktisk klient, innlogging, støtte for Mailbox 1.14 og NestedAppAuth 1.1.
- [ ] Bruk `--check` før prøvene med flytting. Følg `PILOT_TOOL.md` i pilotpakken. Kontroller også alle tolv rutene manuelt. Egenprøven og filkontrollen kan ikke bekrefte arbeidsflyten i Outlook.

## Teknisk kontroll før oppstart

Bruk forskjellige testmeldinger i de 12 rutene. Noter byggnummer, resultat og operasjons-ID. Åpne den lagrede EML-filen og sammenlign tekst, avsender, mottakere og vedlegg med originalen. Test PDF, flere vedlegg og et innebygd bilde. En lenke til en skyfil skal fortsatt være en lenke.

| Klient | Kontor, innboks | Kontor, sendt | VPN, innboks | VPN, sendt |
| --- | --- | --- | --- | --- |
| Ny Outlook ______ | — | — | — | — |
| Klassisk Outlook ______ | — | — | — | — |
| Outlook på nett ______ | — | — | — | — |

- [ ] Prøv `P22 1087`, `p22-1087` og `P22_1087`. Kontroller at `P22_10870` ikke velges ved en feil.
- [ ] Test manglende nummer, to numre, manuell retting, manglende fase, ukjent og tvetydig prosjekt.
- [ ] Test de tre fasene med ulike meldinger. Bytt melding før lagring. Ingen melding må lagres i feil prosjekt.
- [ ] Sammenlign de seks rutene nedenfor med `Manage-Arkiver.ps1 -Action Access` og faktiske Windows-rettigheter. Test at en bruker uten tilgang ikke kan finne eller lagre i et annet prosjekt.
- [ ] Trekk tilbake tilgangen til én fase og start testtjenesten på nytt. Kontroller at den gamle kvitteringen, et direkte lagringsforsøk og et duplikat ikke røper den skjulte mappen.
- [ ] Test «Kopier ID» og «Kopier mappebane» i begge nett. Kontroller at relativ bane er merket når NetworkRoot mangler. Lim en godkjent nettverksbane inn i Filutforsker og åpne filen.
- [ ] Prøv samme melding fra to arbeidsplasser. Det skal bare være én fil i prosjektet. Kontroller at lik Message-ID med ulikt innhold varsles.
- [ ] Velg en annen fase for samme melding. Bekreft at kvitteringen peker til den opprinnelige fasen.
- [ ] Start to ulike lagringer i to vinduer. Bryt testforbindelsen under sending og etter lagring før svar. Kontroller begge ID-er etter gjenåpning. Test at en annen konto ikke ser disse ID-ene.
- [ ] Avbryt testtjenesten under overføring og separat etter at filen har fått sitt endelige navn, før kvittering. Kontroller fullstendig fil, kontrollsum og sikker gjentakelse etter oppstart.
- [ ] Simuler full testdisk eller manglende skrivetilgang. Kontroller størrelsesgrensen. Ingen feil skal gi en vellykket kvittering.
- [ ] Ta en samlet kopi av prosjektfiler og register med testtjenesten stoppet. Registrer SHA-256 for `arkiver.sqlite` separat. Kjør `--audit-copy` på en isolert lokal testkopi. Avklar alle avvik.
- [ ] Kontroller diskreserven og prøv avslag ved plassmangel på et eget lite testvolum. Behold ledig plass på systemvolumet. Kontroller at mislykket lagring ikke har en positiv kvittering.
- [ ] Kontroller automatisk oppstart etter avtalt omstart på testserveren. Test oppgradering og tilbakeføring med et separat prøvearkiv.
- [ ] Test gjenoppretting, start og stopp på testserveren. Kontroller opprinnelige kvitteringer og duplikater. Bekreft at opprinnelig e-post er urørt.

### Prosjektsøk og festet panel i 0.3.0

- [ ] Åpne en melding uten nummer. Søk med del av navn, med norsk bokstav og med del av kode. Et enkelt treff krever også at brukeren velger prosjekt og deretter mappe.
- [ ] Kontroller «Sist brukt» med to kontoer. Det skal vises inntil fem ulike, tilgjengelige prosjekter for den aktuelle brukeren. Trekk tilbake en tilgang, start testtjenesten på nytt og søk igjen. Verken søk eller historikk skal vise det utilgjengelige prosjektet.
- [ ] Fest panelet med tegnestiften i hver støttet Outlook-klient. Gå gjennom ti e-poster med ulike prosjekter. Ta med en melding uten nummer og en med flere numre. Ved tomt utvalg er lagring sperret.
- [ ] Bytt e-post under søk, eksport og overføring. Forrige melding kan bare bli lagret i prosjektet som allerede var valgt for den. Sjekk forrige operasjon under «Andre lagringer». Kontroller at valgt mappe ikke følger med til neste e-post.

### Historikk og duplikatkontroll i 0.4.0

- [ ] Sammenlign to brukeres «Mine arkiveringer». Test både prosjektnavn og kode, norsk arkiveringsdato, faktisk fase, eldre sider, nullstilling og kopiering av mappebane.
- [ ] Fjern en tilgang og start testtjenesten på nytt. En tidligere åpen liste skal ikke gi tilgang til en ny kvittering. Oppdater listen og bekreft at prosjektet er borte.
- [ ] Lagre en syntetisk melding med et stort vedlegg på nytt via VPN. Ved identiske EML-data skal bare den korte kontrollen sendes til arkivtjenesten. Kontroller datamengden uten å logge innhold eller tokens.
- [ ] Test samme Message-ID med ulikt innhold. Endre en arkivert testfil på en isolert kopi og kontroller at ingen ny bekreftelse gis. Ved tap av svar på en duplikatkontroll skal ID-en kunne sjekkes på nytt.

### Retting og diagnose i 0.5.0

- [ ] Velg «Meld feil» på en kvittering. Kontroller at meldingen bare har ID og fase, og at ingenting sendes automatisk.
- [ ] Uten `MoveProjects` skal flytting være utilgjengelig. Tildel én operatør to testfaser etter godkjenning. Test at en tredje fase og andre prosjekter er sperret.
- [ ] Lagre samme testmelding med to kontoer. Bruk «Flytt med ID», avbryt først og flytt deretter mellom faser med like filrettigheter. Bekreft én identisk EML med vedlegg, begge kvitteringer, historikken, gammel og ny bane i registeret og brukerens faktiske tilgang.
- [ ] Test ulik DACL, opptatt filnavn og to samtidige operatører. Ingen eksisterende fil skal erstattes. Ved brudd etter bekreftelse, sjekk flytte-ID før nytt forsøk. Test omstart og kontrollsum på en isolert kopi.
- [ ] Kjør `-Action Diagnose` og sammenlign med tjenestestatus, sertifikat, disk og en bevisst manglende testfase. Kontroller at ingen filnavn eller kontoer finnes i rapporten.

### Tilgang per fase

Fyll inn faktisk tilgang i Windows, tillatelse i Arkiver og testresultat i hver rute. Bruk syntetiske meldinger. Stopp hvis tilgangene avviker.

| Deltaker | 1-Salsfase | 2-Prosjekteringsfase | 3-Prosjektinnkjøp |
| --- | --- | --- | --- |
| 1 | — | — | — |
| 2 | — | — | — |

## Prøveuke

Begge deltakerne bruker brukerveiledningen i `help.html`. Noter avvik med tidspunkt, operasjons-ID og symptom. Utelat innhold, emner og vedlegg fra tilbakemeldingen. Stopp straks ved feil plassering, skade, uriktig bekreftelse eller innsyn uten rettighet.

| Deltaker | Innkommende | Sendt | VPN | Åpne avvik |
| --- | --- | --- | --- | --- |
| 1 | — | — | — | — |
| 2 | — | — | — | — |

Før utvidelse må feil som kan gi tap, feil plassering, duplikater eller uautorisert tilgang være lukket og testet på nytt. IT bekrefter ansvar for sertifikat, tilgangslister, logging og gjenoppretting. ARE beslutter om gruppen kan utvides.

Beslutning ______  Dato ______  Begrensninger og oppfølgingsansvar ______
