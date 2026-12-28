# Arkiver · klargjøring før første dag på teststedet

Ett ark for ARE og IT. Alt under kan forberedes før noen kobler seg til. Når punktene er på plass, kan første dag brukes på prøver i stedet for avklaringer. Bruk bare syntetiske e-poster og en egen testmappe.

## 1. Dette trenger vi

| Hva | Hvem | Klart |
| --- | --- | --- |
| Windows-server (x64) med lokal NTFS-disk, PowerShell 7.4 og en administrator som er til stede | IT | ☐ |
| Egen testrot med én prosjektmappe, for eksempel `P22_1087 Eksempel`, og fasemappene | IT | ☐ |
| Egen, lukket mappe for registeret på samme server, utenfor prosjektroten | IT | ☐ |
| Internt DNS-navn og HTTPS-sertifikat med privat nøkkel i `LocalMachine\My`. Navn på den som fornyer det | IT | ☐ |
| Åpning fra kontornett og VPN til tjenestens port | IT | ☐ |
| Utgående HTTPS fra klientene til `officeapis.public.onecdn.static.microsoft` og `login.microsoftonline.com` | IT | ☐ |
| Nettleserpolicy for internt nett i Edge og Chrome, se punkt 3 | IT | ☐ |
| Administrator i Entra som kan opprette to appregistreringer og gi samtykke | IT | ☐ |
| Administrator i Microsoft 365 som kan tildele tillegget til to brukere | IT | ☐ |
| Object ID for to pilotbrukere med ulike rettigheter | IT | ☐ |
| Versjon av Outlook og type postboks (Exchange Online eller lokal) for begge brukerne | IT | ☐ |

## 2. Dette må ARE bestemme

| Spørsmål | Forslag | Svar |
| --- | --- | --- |
| Heter fasemappene nøyaktig `1-Salsfase`, `2-Prosjekteringsfase` og `3-Prosjektinnkjøp` i alle prosjekter? | Andre navn legges i `Phases` uten ny versjon. | |
| Begynner alle prosjektmapper med nummeret, som `P22_1087`, `P22-1087` eller `P22 1087`? | Send 10–15 ekte mappenavn uten kundenavn, også de vanskelige. | |
| Den samme e-posten ligger hos to kolleger. Den første arkiverer den. Hva skal den andre se? | «Allerede arkivert» med mappen. Den første kopien beholdes, og leveringshodene fra den andre lagres ikke. | |
| En arkivert fil er slettet fra mappen. Skal e-posten kunne arkiveres på nytt? | Nei, IT undersøker først. Slik er det nå. | |
| Hvem får rette feil fase? | Ingen under første prøve. Deretter én navngitt person. | |
| Er mapperettighetene like for alle i pilotgruppen? | Hvis nei: én liste per person og fase, sammenlignet med NTFS. | |
| Største e-post som skal kunne arkiveres | 25 MB | |
| Hvor lenge skal registeret og sikkerhetskopiene beholdes? | Så lenge arkivet er i bruk. | |

## 3. Panelet må få åpnes fra en intern adresse

Edge og Chrome stopper en offentlig side som vil hente innhold fra det interne nettet. Outlook på nett er en slik side, og Arkiver ligger internt. Det hjelper ikke at adressen virker i en egen fane.

- **Outlook på nett:** IT setter to policyer i Edge og Chrome. Verdiene står i [driftsveiledningen](OPERATIONS.md) under «Nettleserpolicy».
- **Ny Outlook for Windows:** disse policyene gjelder ikke der. Programmet avgjør selv. Prøv denne klienten først av alle. Hvis panelet er tomt, må ARE velge mellom klassisk Outlook og nettleser i piloten, eller en annen publisering av tjenesten.
- **Klassisk Outlook:** ikke undersøkt. Prøves på stedet.

## 4. Rekkefølge første dag

Stopp ved første punkt som ikke går, og avklar årsaken før neste.

| Nr. | Prøve | Godkjent når |
| ---: | --- | --- |
| 1 | `Arkiver.Pilot.exe --self-test` på serveren | Ni kontroller er bestått. |
| 2 | `New-ArkiverAppRegistration.ps1`, først uten og så med `-Apply` | ClientId og ApiId er notert, og samtykket gjelder to brukere. |
| 3 | `New-ArkiverConfig.ps1`, deretter `Check`, `Register` og `Start` | `Diagnose` viser `NeedsAttention: False`. |
| 4 | `Test-Client.ps1` fra kontoret og via VPN | Begge rapportene er lagret uten feil. |
| 5 | Panelet åpnes i ny Outlook, deretter i Outlook på nett | Panelet viser knappen for innlogging eller prosjektet. Et tomt panel tyder på punkt 3 over. |
| 6 | Innlogging | Panelet slutter å be om innlogging. En kode som `AADSTS65001` gis til Entra-administratoren. |
| 7 | Én mottatt og én sendt e-post med vedlegg | Filen åpnes fra mappen, og vedlegget er likt originalen. |
| 8 | Samme e-post fra den andre brukeren | «Allerede arkivert», fortsatt én fil. |
| 9 | Bruker uten tilgang | Prosjektet vises ikke. |
| 10 | Punkt 6–8 i de to andre klientene | Resultatene er ført i `Resultater.csv`. |

**Svar i panelet «Du er logget inn, men arkivet godtok ikke innloggingen»** betyr at Entra utstedte et token som tjenesten avviser. Kontroller at `requestedAccessTokenVersion` er 2, og at TenantId, ApiId og ClientId i konfigurasjonen er de samme som i Entra.

## 5. Når prøvene stoppes

Ved lagring i feil prosjekt, innsyn uten rettighet, skadet e-post eller en bekreftelse som ikke stemmer: kjør `./Manage-Arkiver.ps1 -Action Stop`, behold filer og register, og bruk manuell arkivering til årsaken er funnet.

Videre: [drift og installasjon](OPERATIONS.md) · [pilotprogram](PILOT.md) · [prøveverktøy](PILOT_TOOL.md)
