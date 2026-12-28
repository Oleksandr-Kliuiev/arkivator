# ARE Arkiver · drift og installasjon

**Pilotkandidat 0.9.1 for Windows x64.** Ingen produksjonsmiljøer er konfigurert. Bruk syntetisk e-post og en separat prosjektrot til både tilgang og gjenoppretting er kontrollert. Testene som følger kildekoden, kjører også på macOS. De bekrefter ikke kundens Windows-, Outlook- eller VPN-oppsett.

## Separat prøveverktøy

Kjør først den separate pakken `Arkiver-Pilot-win-x64` lokalt på Windows med `win-x64\Arkiver.Pilot.exe --self-test`. Følg `PILOT_TOOL.md` i den pakken. Den bruker en egen midlertidig database og samme arkivbibliotek som tjenesten. `Arkiver-Cases` inneholder kun prøvefiler og veiledning. Hold begge pakkene utenfor tjenestens programmappe. Avtal eventuell installasjon av tjenesten separat.

## Før installasjon

1. Kontroller SHA-256 mot filen som følger ZIP-pakken. Pakk ut i en ny, versjonert mappe som bare administratorer kan endre. Bruk PowerShell 7.4 eller nyere. Pakken inneholder .NET og SQLite. Ingen installasjon av Node.js kreves på serveren.
2. Avklar internt DNS-navn, port og brannmur med IT. Tillat tjenesten kun fra godkjente nett og VPN. Bruk et HTTPS-sertifikat med riktig vertsnavn, gyldig kjede og privat nøkkel i `LocalMachine\My`. Planlegg fornyelse med oppdatert fingeravtrykk og omstart. Skriptene endrer ikke DNS, brannmur eller sertifikater.
3. Opprett to separate lokale NTFS-kataloger for prosjektene og SQLite. Ikke bruk nettverksstasjoner, koblinger eller synkroniserte mapper. Eksempel på struktur under prosjektroten er `P22_1087 Eksempel\2-Prosjekteringsfase`. Nummeret kan også skrives `P22-1087` eller `P22 1087`. Systemet bruker bare eksisterende mapper. Nummeret i mappenavnet må være først, fulgt av mellomrom, bindestrek, understrek eller slutten av navnet.
4. Test at klientene kan åpne panelet inne i Outlook, også via VPN. Klientene må nå `officeapis.public.onecdn.static.microsoft` (Office.js) og `login.microsoftonline.com` over HTTPS. [Lokale nettverksrestriksjoner i Edge](https://learn.microsoft.com/en-us/deployedge/ms-edge-local-network-access) kan påvirke webversjonen. Behold sikkerhetskontrollene. Dokumenter eventuelle avvik før piloten.

## Microsoft 365 og Entra ID

Bruk to appregistreringer i AREs egen tenant. Registrering og tildeling gjøres av en autorisert administrator.

| Felt i JSON | Verdi |
| --- | --- |
| TenantId | Directory (tenant) ID for ARE. |
| ApiId | Application (client) ID for API-registreringen. Bruk `api://<ApiId>`, [eksponer et delegert scope](https://learn.microsoft.com/en-us/entra/identity-platform/quickstart-configure-app-expose-web-apis) med navnet `Archive.Write`, og sett `api.requestedAccessTokenVersion` til 2. |
| ClientId | Application (client) ID for den separate SPA-registreringen. Følg [Microsofts veiledning for NAA](https://learn.microsoft.com/en-us/office/dev/add-ins/develop/enable-nested-app-authentication-in-your-add-in). Registrer `brk-multihub://<internt-vertsnavn>` inkludert eventuell egendefinert port, uten sti. Tildel delegert `api://<ApiId>/Archive.Write`. |
| Grants | Én oppføring per bruker. UserId er brukerens Object ID i AREs tenant. Bruk ulike ID-er for de to eksempelbrukerne. |
| Projects | Alle tre faser for hver oppført kode, f.eks. `["P22_1087"]`. Bruk `[]` når brukeren bare skal ha noen faser. |
| PhaseAccess | Begrens tilgang per prosjekt, f.eks. `{"P22_1087":["sales","design"]}`. Bruk kun `sales`, `design` og `purchase`. Samme kode kan ikke stå i begge listene for samme bruker. |
| MoveProjects | Valgfri liste per bruker, f.eks. `["P22_1087"]`. Utelatt eller `[]` gir ingen flytterett. Brukeren må allerede ha tilgang til minst to faser i hvert oppført prosjekt. |
| Phases | Valgfri liste over fasemapper, f.eks. `[{"Id":"sales","Name":"1-Salsfase"}]`. Utelatt gir de tre standardmappene. `Id` lagres i registeret og brukes i PhaseAccess: små bokstaver, tall og bindestrek. `Name` er det nøyaktige mappenavnet. Et mappenavn kan endres senere når `Id` beholdes. |
| EnforceContentPolicy | Valgfri, `false` som standard. Se «Innholdspolicy» nedenfor. |
| NetworkRoot | Valgfri UNC-bane til den samme prosjektroten sett fra klienten, f.eks. `"\\\\filserver\\prosjekter"` i JSON. Ingen avsluttende skråstrek. Bruk `null` for tydelig merket relativ bane. Skriving skjer alltid lokalt under ProjectRoot. |

**Registrering med skript.** `New-ArkiverAppRegistration.ps1` viser først hva som blir opprettet, uten innlogging og uten nettverk. Med `-Apply` oppretter det begge registreringene i Graph-økten som administratoren har åpnet, og gir samtykke bare for de oppgitte brukerne. Eksisterende registreringer endres eller slettes aldri. Skriptet er prøvd mot en etterligning av Graph, ikke mot en virkelig tenant.

```powershell
./New-ArkiverAppRegistration.ps1 -Origin $origin -UserId $pilotUser1,$pilotUser2
Connect-MgGraph -Scopes 'Application.ReadWrite.All','DelegatedPermissionGrant.ReadWrite.All'
$ids = ./New-ArkiverAppRegistration.ps1 -Origin $origin -UserId $pilotUser1,$pilotUser2 -Apply
```

`$ids` inneholder TenantId, ClientId og ApiId til `New-ArkiverConfig.ps1`.

Kontroller samtykke for pilotgruppen. Det trengs ingen klienthemmelighet, Graph-tilgang til e-post eller Exchange-applikasjonstillatelser. Bruk [Mailbox 1.14](https://learn.microsoft.com/en-us/javascript/api/requirement-sets/outlook/outlook-api-requirement-sets) og [NestedAppAuth 1.1](https://learn.microsoft.com/en-us/javascript/api/requirement-sets/common/nested-app-auth-requirement-sets). Test eksport og innlogging i hver faktisk klient.

**Viktig om rettigheter.** Tjenesten bruker sin egen Windows-identitet. `Grants` synkroniseres ikke med NTFS. Sammenlign listen med delings- og NTFS-rettighetene til hver deltaker for alle tre faser. Ved endringer oppdateres konfigurasjonen og tjenesten startes på nytt. Test tilbaketrekking med en tidligere kvittering. Ved krav om automatisk synkronisering må dette avklares og løses før bruk med reell e-post. Kun IT skal kunne opprette, bytte eller flytte prosjekt- og fasekataloger. En prosjektmappe kan få nytt navn når nummeret fortsatt står først. Kvitteringer, historikk og duplikatkontroll følger da mappen. To mapper med samme nummer sperrer prosjektet til én er fjernet.

## Registrering og kontroll

Opprett en beskyttet mappe for innstillinger utenfor programpakken, prosjektroten og SQLite-mappen. Bruk en lokal sti uten koblinger. For ett prosjekt kan IT bruke `New-ArkiverConfig.ps1` med egne identifikatorer og en eksplisitt liste over faser. Skriptet gir alle i listen de samme fasene i ett prosjekt, med flytting slått av. For forskjellige roller eller flere prosjekter, tilpass en kopi av `settings.example.json` og erstatt alle eksempelverdier. Origin er HTTPS-adressen uten skråstrek til slutt. MaxBytes er grensen for hele EML-filen, standardverdien i eksemplet er 25 MiB. Tjenesten avviser manglende eller tomme identifikatorer.

### Veiviser for ett prosjekt

Kjør fra den utpakkede tjenestepakken. Eksemplet forutsetter at variablene inneholder godkjente verdier fra IT. Katalogene må finnes på forhånd. Verktøyet oppretter bare en ny konfigurasjonsfil og overskriver aldri en eksisterende fil. PowerShell 5.1 støttes for denne veiviseren. Bruk PowerShell 7.4 eller nyere til tjenesteadministrasjon og klientkontroll.

```powershell
$config = 'C:\ProgramData\ArkiverARE\settings.json'
$setup = @{
    OutputFile = $config
    ProjectRoot = $projectRoot
    LedgerDirectory = $dataDirectory
    Origin = $origin
    CertificateThumbprint = $thumbprint
    TenantId = $tenantId
    ClientId = $clientId
    ApiId = $apiId
    UserId = @($pilotUser1, $pilotUser2)
    ProjectCode = 'P22_1087'
    Phase = @('sales')
}
./New-ArkiverConfig.ps1 @setup
```

Kontroller filen og gi tjenestekontoen lesetilgang etter registreringen. `win-x64\Arkiver.exe --validate-settings` med en absolutt konfigurasjonssti kontrollerer felter og tildelte mapper lokalt uten å opprette en database. Kode 0 betyr gyldige innstillinger, 1 betyr at innstillingene ikke kunne brukes og 2 betyr mappeavvik. Sertifikat, pålogging og NTFS må fortsatt kontrolleres separat. Felter med samme navn flere ganger og koblinger i stien til innstillingene avvises.

### Lagringsplass

`ReserveBytes` er som standard 16 MiB. Tjenesten sjekker tilgjengelig plass i prosjektmappen og ved registeret. Kjente overføringsstørrelser og pågående reservasjoner tas med. Ved ukjent lengde brukes `MaxBytes`. Velg en større reserve ved behov med `-ReserveMiB`. Avslag før overføring gir HTTP 507 og `storage_low`. Ved plassmangel underveis forsøker tjenesten å fjerne sin egen delfil før den skriver feilstatus til registeret. Kontroller status og ledig plass før nytt forsøk. Bruk diagnosen og avklar eventuelle `review`-saker.

### Installasjon

Kjør i den utpakkede katalogen på serveren etter godkjenning.

```powershell
$config = 'C:\ProgramData\ArkiverARE\settings.json'
./Manage-Arkiver.ps1 -Action Access -Config $config | Format-Table UserId,Project,Phase,Granted,CanMove
./Manage-Arkiver.ps1 -Action Check -Config $config
./Manage-Arkiver.ps1 -Action Manifest -Config $config -OutputFile ./ARE-Outlook.xml
./Manage-Arkiver.ps1 -Action Register -Config $config
```

`Access` viser planlagte tillatelser i JSON. Den leser ikke NTFS. `Check` kjører med rettighetene til den som starter skriptet. Registreringen oppretter en stoppet tjeneste under den virtuelle kontoen `NT SERVICE\ArkiverARE`. Gi denne kontoen minimumstilgang før oppstart. Registreringen setter også gjenoppretting etter krasj. Windows starter tjenesten på nytt etter 5 sekunder og deretter etter ett minutt. Ved tredje feil innen ett døgn blir den stående stoppet til IT har undersøkt årsaken. `Start` setter det samme for en tjeneste som ble registrert med en eldre versjon. Kontroller med `sc.exe qfailure ArkiverARE`.

- Les og kjør programfilene. Les konfigurasjonen og den aktuelle private sertifikatnøkkelen.
- List prosjektroten og tillatte kataloger. Les og opprett filer i godkjente faser. Tillat omdøping og sletting av tjenestens egne midlertidige filer. Begrens endring av eksisterende arkivfiler.
- Gi endringstilgang til egen beskyttet datakatalog for SQLite, journal og låsefil. Ingen ordinære brukere skal ha tilgang. Kjør kun én instans per arkivrot.

```powershell
./Manage-Arkiver.ps1 -Action Start
./Test-Client.ps1 -Origin 'https://arkiver.example.invalid' -Network Office -ReportPath .\office.json
./Test-Client.ps1 -Origin 'https://arkiver.example.invalid' -Network VPN -ReportPath .\vpn.json
```

Erstatt vertsnavnet i eksemplene og kjør de to siste kontrollene på riktig klientnett. Behold skriptet sammen med `ClientChecks.ps1`. Kontrollene undersøker HTTPS, åtte offentlige ressurser, mappadressen i manifestet, `ReadItem`, versjon og avvisning av elleve anonyme kall. PUT-prøven har tomt innhold og ingen prosjektkode. `-ReportPath` er valgfri og krever et nytt lokalt JSON-filnavn. Rapporten inneholder valgt nett, tidspunkt, varighet og kontrollresultater. Nettet angis av operatøren. Test også innlogging og eksport i Outlook. Ved feil, kontroller tjenestestatus, sertifikat, DNS og Windows-hendelsesloggen.

For å sjekke at mappen er synlig for den innloggede Windows-brukeren, legg til `-FolderPath` med en godkjent UNC-bane fra kvitteringen. Gjenta på begge nett. Kontroller også at brukeren kan åpne den aktuelle EML-filen. Ikke bruk en relativ bane i denne kontrollen.

Last opp **den genererte** `ARE-Outlook.xml` via [Integrated apps i Microsoft 365](https://learn.microsoft.com/en-us/office/dev/add-ins/publish/publish). Velg kun pilotgruppen. Tjenesten tilbyr også den ferdige filen på `/manifest.xml`. Ikke last opp malen som har `__ORIGIN__` i adressene. Godkjenn full utrulling først etter [pilotkontroll](PILOT.md).

### Nettleserpolicy

Outlook på nett er en offentlig side som henter panelet fra en intern adresse. Edge og Chrome krever tillatelse til det. Uten policy får brukeren et spørsmål, eller panelet blir tomt. Målingene står i `docs/BROWSER_ACCESS.md` i kildekoden.

| Policy | Verdi |
| --- | --- |
| `LocalNetworkAccessAllowedForUrls` | Liste: `https://outlook.office.com`, `https://outlook.office365.com`, `https://outlook.cloud.microsoft`. Det er adressene til Outlook, ikke til Arkiver. |
| `LocalNetworkAccessPermissionsPolicyDefaultEnabled` | `1`. Nødvendig hvis Outlook legger panelet i flere rammer. Krever omstart av nettleseren og versjon 146 eller nyere. |

Sett dem med gruppepolicy eller Intune for `SOFTWARE\Policies\Microsoft\Edge` og `SOFTWARE\Policies\Google\Chrome`. Listen er en undernøkkel med verdiene `1`, `2` og `3` som tekst. Kontroller i `edge://policy`. `Test-Client.ps1` leser registeret og viser `PanelInEdge` og `PanelInChrome`. `Allowed` er riktig. Policyer fra skyen kan mangle i registeret.

De tre Outlook-adressene kan da nå det interne nettet uten å spørre, og den andre policyen gjelder hele nettleseren. IT avgjør om det er akseptabelt. Policyene gjelder ikke ny Outlook for Windows. Prøv den klienten for seg.

### Innholdspolicy

Panelet sender en `Content-Security-Policy`. I pilotperioden er den fulle versjonen bare rapporterende: avvik vises i nettleserens konsoll, og ingenting blokkeres. Office.js kan trenge flere adresser i en virkelig Outlook-klient, og de kan bare finnes der. Når prøvene i alle tre klienter ikke gir avvik, sett `EnforceContentPolicy` til `true` og start tjenesten på nytt.

### Samtidige forespørsler

Tjenesten behandler høyst fire forespørsler per bruker samtidig. De neste 32 venter, og flere avvises med HTTP 429 og `busy`. Andre brukere påvirkes ikke.

## Oppdatering til 0.9.1

Ta en sikkerhetskopi med tjenesten stoppet. Registeret får et versjonsnummer og tabellen `phases` ved første oppstart. Kvitteringer og historikk beholdes. Manifestet er uendret, 1.0.7.0. Tilbakeføring til 0.8.1 med samme register er prøvd og fungerer så lenge `Phases` ikke er endret og ingen prosjektmappe har fått nytt navn. Versjon 0.8.1 kjenner ikke innstillingene `Phases` og `EnforceContentPolicy` og starter ikke hvis de står i filen. Fra 0.9.0 avviser tjenesten et register fra en nyere versjon.

## Oppdatering fra 0.2.0 til og med 0.5.0

Behold datakatalogen og konfigurasjonen. Ta en sikkerhetskopi med tjenesten stoppet. Bruk samme app-ID og generer manifestet på nytt for versjon 1.0.7.0. Oppdater også manifestet for pilotgruppen etter godkjenning. [Festing av panelet i Outlook](https://learn.microsoft.com/en-us/office/dev/add-ins/outlook/pinnable-taskpane) er aktivert i lesemodus for meldinger. Brukeren velger selv om panelet skal festes. Tillatelsen er fortsatt `ReadItem`.

Prosjektsøk og «Sist brukt» krever innlogging. Søket leser bare toppnivået under prosjektroten og kontrollerer tilgangen til fasene før visning. Prosjekter uten tilgjengelige faser, med koblet prosjektmappe eller med tvetydig kode vises ikke. Brukerens søketekst sendes i forespørselens innhold når brukeren trykker «Finn».

Tjenesten oppretter en indeks på den eksisterende tabellen `audit`. «Sist brukt» bygger på den innloggede brukerens bekreftede lagringer og duplikater. Tilgang og mapper kontrolleres på nytt. Ingen egne prosjektlister lagres i nettleseren. Test responstiden med en representativ prosjektrot og sjekk tilgangene igjen etter en endring.

### Historikk og duplikatkontroll

«Mine arkiveringer» viser inntil ti bekreftede operasjoner per side for innlogget bruker. Filtrer på prosjektnummer eller navn, faktisk fase og bekreftelsesdato i norsk tid. Filnavn kan inneholde avsender og emne. Sperr logging av forespørsels- og svarinnhold i mellomliggende systemer. To ekstra indekser på `audit` opprettes automatisk. Ingen ny konfigurasjon er nødvendig.

Listen viser tidligere operasjoner med nåværende tilgang og tilgjengelig fil. Ved åpning kontrollerer tjenesten også SHA-256 før den returnerer mappebanen. Ved sletting, manuell flytting utenfor Arkiver, endret innhold eller tilbakekalt tilgang skal IT kontrollere avviket. Bevar register og filer samlet.

Etter brukerens valg av mappe henter panelet EML fra Outlook og beregner SHA-256 lokalt. Før opplasting sendes prosjektnummer, fase, kontrollsum og eventuelt en hash av Message-ID til en autentisert kontroll med operasjons-ID. Ved identisk fil og gyldige rettigheter registreres en egen duplikatkvittering uten ny EML-overføring. Ved manglende treff kontrollerer tjenesten også hele opplastingen. Uten Web Crypto brukes ordinær opplasting. To samtidige førstegangsforespørsler kan begge overføre data. Bare én fil arkiveres.

## Retting av feil fase i 0.5.0

«Meld feil» viser operasjons-ID og fase fra kvitteringen. Brukeren sender teksten selv og legger til ønsket fase. Kontroller henvendelsen i en godkjent kanal og avklar at mottakerne i den nye fasen skal ha tilgang til e-posten. Ved feil prosjekt må IT behandle saken separat.

**Aktivering.** La `MoveProjects` stå tom som standard. Tildel bare navngitte operatører prosjektene de skal rette. En operatør kan med eksakt ID flytte også en kollegas arkiverte fil i samme prosjekt. Operatøren får ikke tilgang til kollegaens liste. Begge faser må være tilgjengelige. Kontroller `CanMove` med `-Action Access` og start tjenesten på nytt etter en godkjent endring.

**NTFS.** Test først med egne testmapper på samme lokale volum. Tjenestekontoen må kunne gi filen nytt navn og opprette og slette en tom prøvefil i målmappen. Sammenlign effektive delings- og NTFS-rettigheter manuelt. Før omdøping sammenligner tjenesten eier, gruppe og DACL for kildefilen med en ny prøvefil i målmappen. Ulikhet stopper flyttingen med `acl_mismatch`. Tjenesten endrer ingen rettigheter. Ikke åpne tilgangen for å omgå kontrollen. Avklar hvilke faser som kan bruke denne funksjonen.

**Gjennomføring.** Velg «Mine arkiveringer» og «Flytt med ID» eller åpne egen kvittering. Kontroller ID, prosjekt og nåværende fase. Velg ny fase og trykk «Bekreft flytting». Bare ett filnavn flyttes. Ingen fil erstattes. Ved endret plassering må du hente en ny forhåndsvisning. Ved brutt forbindelse, bruk «Kontroller flytting» i historikken på samme konto og enhet. Nettleseren lagrer kun en markør med flytte-ID per konto. Uten lokal lagring må operatøren ta vare på ID-en selv.

**Sporbarhet.** `archive_moves` opprettes ved oppstart. Den inneholder flytte-ID, operasjons-ID, operatør, prosjekt, opprinnelig og ny relativ bane, faser, SHA-256, tilstand og tidspunkt i UTC. Beskytt tabellen som `operations`. Hver fullført flytting oppdaterer alle kvitteringer for filen i samme transaksjon, også duplikater. Valgt fase og eldre hendelser i `audit` beholdes. Historikk og nye oppslag viser nåværende fase etter en ny tilgangskontroll.

| Status | Tiltak |
| --- | --- |
| `pending` | Avvent resultatet. Ved vedvarende feil, kontroller disk, rettigheter og register. Etter omstart undersøker tjenesten begge steder uten å flytte eller slette noe. |
| `moved` | Kun målfilen finnes med riktig kontrollsum. Kontroller kvitteringen og tilgangen i den nye fasen. |
| `aborted` | Kun kildefilen finnes med riktig kontrollsum. Undersøk årsaken og hent en ny forhåndsvisning før et eventuelt nytt forsøk. |
| `review` | Begge eller ingen filer, avvik i kontrollsum, endret tilgang eller uklar plassering. Stans nye forsøk. Sikre en konsistent kopi av begge mapper og registeret. `Review` viser funnet: `both`, `neither`, `changed`, `folder`, `unreadable`, eller `source` og `target` når saken er klar til å avgjøres. Sørg for at filen med riktig SHA-256 ligger i nøyaktig én av de to mappene, og start tjenesten på nytt. Den avgjør da flyttingen selv. |

Ved `pending` og `review` holdes kvitteringer og duplikatbekreftelser tilbake. Tjenesten undersøker `review` på nytt ved hver oppstart. Det finnes ingen knapp for å overstyre kontrollen. Ved tilbakeføring må du også sikre nye filer og flyttinger siden siste sikkerhetskopi. Eldre versjoner kjenner ikke til uavklarte flyttinger.

## Lokal diagnose

Kjør lokalt på serveren i PowerShell 7.4 eller nyere med godkjent lesetilgang til konfigurasjonen, sertifikatlageret, mappene og SQLite.

```powershell
$report = ./Manage-Arkiver.ps1 -Action Diagnose -Config $config
$report | Format-List
$report.Folders | Format-Table Project,Phase,Reason
$report.Ledger | Format-List
```

`NeedsAttention` varsler om stoppet eller manglende tjeneste, manglende gyldig sertifikat eller høyst 30 dager til utløp, ukjent ledig plass eller mindre enn `MaxBytes` ledig på et av volumene. Det samme gjelder mapper som mangler, er tvetydige eller utilgjengelige, feil ved lesing av registeret, avvik i SQLite `quick_check` og uavklarte operasjoner. Kjør på nytt etter pågående overføringer. Før første oppstart kan registeret mangle. Ugyldig konfigurasjon eller manglende rotmapper må rettes før rapporten kan lages.

Diagnosen leser registeret uten å opprette det og sammenligner tildelte faser med synlige mapper for kontoen som kjører kontrollen. Kontroller skrivetilgang som tjenesten og reell brukertilgang separat. Rapporten er lokal og inneholder prosjektkoder. HTTP-endepunktet `/health` viser bare om tjenesten svarer. Selve programmet `Arkiver.exe --diagnose` med absolutt konfigurasjonsbane returnerer 0 ved normal kontroll, 2 ved funn og 1 ved ugyldig oppsett. Ved 1 står årsaken på neste linje, for eksempel `Settings file not found.` PowerShell legger til tjenestestatus.

## Uavklarte arkiveringer

Etter at filnavnet er reservert, gjentar tjenesten omdøpingen og kontrollen av SHA-256 i omtrent ett sekund når filen er kortvarig låst, for eksempel av antivirus eller sikkerhetskopiering. Deretter avgjør mappen utfallet.

| Funn i mappen | Resultat |
| --- | --- |
| Filen mangler | `failed`. Ingenting ble arkivert. Brukeren eller en kollega kan lagre e-posten på nytt. |
| Filen finnes med registrert SHA-256 | `ready`. Kvitteringen gis ved neste oppslag. |
| En annen fil ligger under det reserverte navnet, eller mappen kan ikke leses | `review`. E-posten kan ikke arkiveres på nytt i prosjektet før saken er avklart. |

Tjenesten kontrollerer `review` på nytt ved hver oppstart og ved hvert nytt forsøk eller oppslag for samme e-post. Når mappen igjen gir et entydig svar, løses saken uten tiltak fra IT. Manuell oppfølging trengs bare når en fil med annet innhold ligger under det reserverte navnet.

```powershell
(./Manage-Arkiver.ps1 -Action Review -Config $config).Operations | Format-Table Id,Project,Phase,Finding,File
./Manage-Arkiver.ps1 -Action Stop
./Manage-Arkiver.ps1 -Action Release -Config $config -OperationId '<ID fra listen>'
./Manage-Arkiver.ps1 -Action Start
```

- `Review` leser registeret skrivebeskyttet og kan kjøres mens tjenesten går. `Finding` er `absent`, `intact`, `changed`, `folder` eller `unreadable`. `folder` betyr at prosjekt- eller fasemappen mangler, er flyttet eller er en lenke. Listen viser filnavn med avsender og emne og skal bli hos IT. `Moves` viser uavklarte flyttinger med funn. De frigis ikke, men avgjøres ved neste oppstart. Følg tabellen under «Retting av feil fase».
- Ved `folder` og `unreadable` retter du mappen eller rettighetene først. Tjenesten avklarer da saken selv. Bruk `Release` ved `changed`.
- `Release` krever stoppet tjeneste og undersøker mappen én gang til. Mangler filen, eller stemmer kontrollsummen, registreres det resultatet. Ellers gis det reserverte navnet opp. Operasjonen blir `failed`, hendelsen `released` skrives i `audit`, og filen blir liggende urørt. `Released` i svaret viser om navnet ble gitt opp.
- Sikre den avvikende filen og flytt den ut av fasemappen etter avtale med ARE. Kontrollen av sikkerhetskopier melder ellers `untracked_eml`. Be deretter brukeren lagre e-posten på nytt.
- `Arkiver.exe --review <konfigurasjon>` returnerer 0 når ingenting venter, 2 ved funn og 1 ved feil. `Arkiver.exe --release <konfigurasjon> <ID>` returnerer 0 når operasjonen er avklart, 2 når ID-en er ukjent eller venter på noe annet, og 1 ved feil eller når tjenesten kjører.

## Drift og avvik

- Kontroller `/health`, sertifikatets utløpsdato, ledig plass, avviste operasjoner og tjenestestatus. Helseendepunktet viser at HTTP-tjenesten svarer. Det tester ikke skrivetilgang.
- Søk på operasjons-ID i SQLite-tabellen `audit` med et godkjent skrivebeskyttet verktøy. Tidspunkter er i UTC. Filnavnet har meldingens tidspunkt i Oslo. `operations` inneholder relative filnavn med avsender og emne. Beskytt data og sikkerhetskopier. Avtal oppbevaring med ARE. Slett ikke indeksen mens arkivet er i bruk.
- Ved `duplicate` blir den eksisterende plasseringen returnert. En kopi fra en annen postboks har samme Message-ID, men andre leveringshoder. Da overføres e-posten én gang og sammenlignes med den arkiverte filen. Er innholdet og hodene `Message-ID`, `Date`, `From`, `Subject`, `MIME-Version`, `Content-Type` og `Content-Transfer-Encoding` like, får brukeren en duplikatkvittering for den eksisterende filen. Den først arkiverte kopien beholdes uendret. Leveringshoder fra senere kopier lagres ikke. Ved annet innhold avvises kopien med `conflict`. Ved `review` må IT kontrollere stien og SHA-256 mot filen før videre tiltak. Ikke flytt eller erstatt filer automatisk. Uten Message-ID oppdages bare identiske bytekopier.
- Ved nettverksbrudd, åpne panelet igjen med samme konto. Kontroller hver operasjon separat under «Andre lagringer». Panelet lagrer bare en markør per konto og operasjons-ID. Uten nettleserlagring er ID-en kun tilgjengelig i det åpne panelet. Bruk «Kopier ID» til en feilmelding til IT.
- Vent ved `receiving`. Ved `failed` har overføringen stoppet før arkivering. Det gjelder også når omdøpingen til det endelige filnavnet ikke lyktes. Et nytt forsøk trenger ny ID. Ved ukjent status må mappen kontrolleres før ny lagring. Bare `ready` og `duplicate` med bekreftet fil gir kvittering. «Kopier mappebane» viser den faktiske mappen. Hvis kopiering er sperret kan brukeren kopiere den markerte teksten manuelt.
- Panelet venter på opplastingen i to minutter pluss ett sekund per 32 KiB, omtrent 15 minutter for 25 MiB. Fra 5 MB ber panelet brukeren holde det åpent. Kontroller at brannmur, VPN eller omvendt proxy ikke bryter lange forespørsler tidligere.
- Ved feil skriver tjenesten operasjons-ID, trinn, unntakstype, feilkode og metode i loggen, for eksempel `Retrying rename for <ID>: IOException 0x80070020 at Archive.Save`. Loggen inneholder ikke filnavn, avsender eller emne.
- Daglig kopi kan tas mens tjenesten går. Kopier registeret først og prosjektfilene etterpå: `./Manage-Arkiver.ps1 -Action Backup -Config $config -OutputFolder 'E:\Backup\Arkiver-2026-12-28'`. Mappen må være ny. Svaret inneholder SHA-256 for kopien, som registreres separat. Kopien venter til en pågående skriving er ferdig, inntil 30 sekunder. Hver kvittering i kopien har da sin fil. E-post som arkiveres etterpå meldes som `untracked_eml`. En flytting mellom de to kopieringene gir avvik for den filen.
- Stopp tjenesten når du trenger en helt samtidig sikkerhetskopi av datakatalogen, konfigurasjon og prosjektfiler, for eksempel før en oppdatering. Oppbevar filene samlet med versjonsnummer. Test gjenoppretting på en isolert kopi med samme relative struktur. Registrer SHA-256 for den lukkede filen `arkiver.sqlite` separat. Før gjenoppstart kjører IT `--audit-copy` fra pilotpakken mot en isolert lokal kopi av testarkivet med kontrollsummen fra sikkerhetskopieringen. Se `PILOT_TOOL.md` i den pakken. Undersøk alle avvik uten å overskrive originalen. Prøv deretter gjenoppretting i et eget testmiljø. Åpne kvitteringene og sjekk at en gjentatt lagring ikke oppretter en ny fil.

## Stopp og tilbakeføring

Stopp ved feil plassering, innsyn uten rettighet, skadet e-post eller uriktig bekreftelse.

```powershell
./Manage-Arkiver.ps1 -Action Stop
```

Trekk tilbake tildelingen i Microsoft 365. Behold filene og databasen. Bruk manuell arkivering mens IT undersøker hendelsen. For å fjerne kun registreringen av en stoppet tjeneste, kjør `./Manage-Arkiver.ps1 -Action Remove`. Bekreft databasekompatibilitet før du registrerer forrige pakke og starter den. Kjør de berørte prøvene på nytt. Unngå å gjenopprette en gammel indeks over nyere data.
