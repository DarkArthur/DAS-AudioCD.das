# Documento di Design: DiscCheck v2, masterizzazione

## Overview

La v2 aggiunge a DiscCheck la masterizzazione professionale di CD audio in Session-At-Once (SAO) da Sorgente FLAC/WAV/CUE/DDP, e la collega alle funzioni della v1 in un ciclo chiuso:

```
Burn_Project ─► validazione Red Book ─► Disc_Image (offset applicato, verificata) ─► Test_Write ─► scrittura SAO
     ─► verifica bit-perfect (altro Drive) ─► scansione C1/C2/CU ─► Burn_Job archiviato con esito
```

Il design riusa l'architettura della v1 (`.kiro/specs/disccheck/design.md`): logica di dominio in funzioni pure nel Core, hardware solo tramite `IScsiTransport`, errori come valori, ViewModel che orchestrano soltanto, grafici solo con `DasChartView`, colori solo con i Design_Token `Das.*`.

### Decisioni di design principali

| # | Decisione | Motivazione |
|---|-----------|-------------|
| 1 | Nuovo progetto `DiscCheck.Burn` (→ Core, Scsi) per l'orchestrazione; modello, layout, validazione, Cue_Sheet, CD_Text, ISRC/MCN, offset e DDP come funzioni pure nel Core | Stessa separazione della v1 (Req. 2): la logica che decide cosa scrivere è verificabile con property test senza hardware. |
| 2 | Scrittura implementata dallo standard MMC (D7 = a), cdrdao solo come riferimento di comportamento | Comandi tipizzati, errori come valori, fixture: le regole della v1 valgono anche per la scrittura. |
| 3 | SAO con PQ generati dal Drive dal Cue_Sheet; CD-Text nel lead-in in SAO (D8 = a) | Sottocanali conformi generati dal firmware; nessun sottocanale costruito dall'host da validare byte per byte. |
| 4 | **Disc_Image** su disco locale prima della scrittura, verificata contro la Sorgente decodificata (SHA-256 per traccia) | Durante la scrittura nessuna decodifica FLAC e nessun accesso a file della Sorgente: la causa più comune di buffer underrun e di dati errati è eliminata prima di accendere il laser. La stessa immagine è il riferimento della verifica. |
| 5 | Write_Offset applicato nella Disc_Image, non durante la scrittura | La compensazione è una funzione pura testabile (Property 9) e la scrittura invia solo blocchi già pronti. |
| 6 | WRITE(10) in blocchi di `min(27, MaxTransferBytes / 2352)` settori | 27 × 2.352 = 63.504 byte, sotto il limite di 64 KiB dei bridge USB (lezione della v1.3.2); la divisione riusa `IScsiTransport.MaxTransferBytes`. |
| 7 | Accesso esclusivo: blocco del volume (FSCTL_LOCK_VOLUME + FSCTL_DISMOUNT_VOLUME) sullo stesso handle del trasporto, PREVENT ALLOW MEDIUM REMOVAL, `SetThreadExecutionState` | Windows (Esplora, AutoPlay, IMAPI, antivirus) non deve inviare comandi al Drive durante la scrittura; il sistema non deve sospendersi. |
| 8 | Verifica incrociata su un Drive diverso da quello di scrittura per impostazione predefinita (D9 = c) | Un Drive tende a leggere bene i dischi che ha scritto; la verifica su un altro Drive è più severa. |
| 9 | Vista Masterizza nascosta nelle release pubblicate fino a B3 (impostazione `burnPreview`) | Le release 1.x restano conformi a v1 Req. 24.1 mentre B1-B2 sono già su `main` (Req. 1.6). |
| 10 | *(2026-12-14)* Modifiche all'elenco delle tracce come funzioni pure su `BurnProject` (`BurnProjectEditing`) | Il ViewModel resta orchestrazione (Req. 2.4); le regole di numerazione e di pausa della traccia 1 sono verificabili con property test (Req. 20). |
| 11 | *(2026-12-14)* Conversione della Sorgente come passo esplicito che produce file WAV 16/44,1, non durante la costruzione della Disc_Image | La Disc_Image resta una copia esatta della Sorgente (Req. 9.3) e la verifica bit-perfect ha un riferimento su disco (Req. 21.12); la conversione si fa una volta, si ripete in modo identico (seme del dither) e si documenta nel progetto. |

### Ricerca e fonti

- **T10 MMC-6** (riferimento normativo dei comandi). I punti seguenti guidano l'implementazione; ogni layout di byte va verificato sul testo dello standard e con risposte reali catturate come fixture in B1-B2, come per la v1.
  - **GET CONFIGURATION (0x46)**, feature **0x002E CD Mastering**: byte 4 con i bit BUF (protezione underrun), SAO, Raw MS, Raw, Test Write, CD-RW, R-W; byte 5-7 lunghezza massima del Cue_Sheet. Feature 0x002D (CD TAO) letta solo per completezza diagnostica.
  - **MODE SENSE/SELECT(10) pagina 0x05 "Write Parameters"**: tipo di scrittura (SAO = 2, Raw = 3), Test Write, BUFE, modalità traccia, tipo di blocco dati (0 = 2.352 byte grezzi), formato di sessione (0x00 CD-DA). Strategia: leggere la pagina corrente con MODE SENSE, modificare solo i campi necessari e riscriverla con MODE SELECT (PF = 1), così da preservare i campi specifici del Drive.
  - **SEND CUE SHEET (0x5D)**: voci da 8 byte (CTL/ADR, TNO, INDEX, DATA FORM, SCMS, MIN, SEC, FRAME); tempi assoluti in MSF con LBA -150 = 00:00:00; voci ADR 2 per MCN e ADR 3 per ISRC; voce di lead-in (TNO 0) e di lead-out (TNO 0xAA). I codici DATA FORM per audio e per lead-in con CD-Text si prendono dalla tabella del Cue_Sheet di MMC-6.
  - **WRITE(10) (0x2A)** con LBA a 32 bit in complemento a due (il pregap parte da -150); **READ BUFFER CAPACITY (0x5C)**; **SYNCHRONIZE CACHE (0x35)**, che in SAO fa scrivere il lead-out e chiude la sessione; **READ DISC INFORMATION (0x51)**; **READ TRACK INFORMATION (0x52)**; **BLANK (0xA1)**; **SET CD SPEED (0xBB)** con byte 4-5 = velocità di scrittura; **PREVENT ALLOW MEDIUM REMOVAL (0x1E)**.
  - Sense **02/04/08** (NOT READY, LONG WRITE IN PROGRESS): buffer del Drive pieno, il WRITE va ripetuto. Sense **02/04/07** (OPERATION IN PROGRESS) durante SYNCHRONIZE CACHE o BLANK con IMMED: attendere con TEST UNIT READY.
- **Red Book (IEC 60908)**: 44.100 Hz, 16 bit, stereo; frame di 588 campioni (1/75 s); massimo 99 tracce; traccia minima 4 s; pregap della traccia 1 di almeno 2 s; flag CTL di pre-enfasi e copia.
- **ISRC (ISO 3901)**: 12 caratteri, CC-XXX-YY-NNNNN. **MCN**: EAN-13 / UPC-A in 13 cifre con cifra di controllo modulo 10 pesata 1-3.
- **CD-Text (IEC 61866, Annex J di MMC)**: pacchetti da 18 byte (ID1 tipo 0x80-0x8F, ID2 traccia, ID3 sequenza, ID4 blocco/posizione carattere, 12 byte di testo, CRC-16 CCITT invertito), pacchetto 0x8F con le informazioni di dimensione del blocco. Limiti di pacchetti per blocco e codifiche ammesse da verificare sullo standard in B5.
- **DDP 2.00 (DCA)**: DDPID, DDPMS (descrittori delle stream), PQDESCR (descrittori PQ), immagine audio, CD-Text opzionale, checksum. Ordine dei byte dell'immagine audio, lunghezze dei record e regole del file di checksum da verificare sulla specifica e su DDP prodotti da software di mastering noti, prima di B6.
- **cdrdao** (GPL-2.0-or-later): riferimento per sequenza dei comandi, tempi di attesa e comportamenti di firmware in SAO; nessun codice copiato (D7).
- *(2026-12-14)* **Conversione di frequenza e profondità** (Req. 21): ricampionamento polifase con filtro FIR a fase lineare (sinc finestrata, per esempio Kaiser), rapporto razionale ridotto L/M (44.100/48.000 = 147/160; 44.100/96.000 = 147/320; 88.200 e 176.400 → interi 1/2 e 1/4). Calcolo in virgola mobile a 64 bit, dither TPDF ±1 LSB (somma di due variabili uniformi indipendenti) prima dell'arrotondamento a 16 bit. Le soglie del Req. 21.4 vanno verificate sulla risposta del filtro calcolata (test a esempi con sinusoidi e sweep), non dedotte. Implementazione originale in C# nel Core (decisione D10 = a).

## Architecture

### Dipendenze tra progetti

```
DiscCheck.App ──► DiscCheck.Burn ──► DiscCheck.Core
      │                 └──────────► DiscCheck.Scsi ──► DiscCheck.Core
      ├──► DiscCheck.Verify / Scanners / Data (v1, invariati)
      └──► DAS.Design, DAS.Design.Charts
```

`DiscCheck.Burn` non referenzia Verify, Scanners né Data: la verifica e la scansione dopo la scrittura sono orchestrate dall'App tramite le interfacce del Core già esistenti, e l'archiviazione tramite un nuovo `IBurnRepository` del Core implementato in Data.

### Flusso di un Burn_Job

```
App (BurnViewModel)                       Core (puro)                    Burn                         Scsi
 │ carica/edita Burn_Project ───────────► TrackLayoutPlanner.Plan
 │                                        RedBookValidator.Validate
 │ conferma (Req. 9.1)
 │ ──────────────────────────────────────────────────────────────────► DiscImageBuilder.Build ──► (file temp)
 │                                        WriteOffset.Apply, hash
 │ ──────────────────────────────────────────────────────────────────► BurnSession.Run
 │                                        CueSheetBuilder.Build           │ lock volume, PREVENT ─────► IScsiTransport
 │                                        CdTextEncoder.Encode            │ GET CONFIGURATION, READ DISC INFO
 │                                                                        │ [BLANK], SET CD SPEED, MODE SELECT 05
 │                                                                        │ SEND CUE SHEET
 │ ◄── BurnProgress ogni ≥1 s ─────────────────────────────────────────── │ WRITE(10) × N (BurnPipeline)
 │                                                                        │ SYNCHRONIZE CACHE, ALLOW, unlock
 │ verifica (Drive B) + scansione (LiteOnScanner/StandardC2) via servizi v1
 │ BurnOutcomeEvaluator.Evaluate ◄── esiti
 │ IBurnRepository.Save
```

### Pipeline di scrittura

Un thread dedicato (`BurnWriterThread`, creato con `TaskCreationOptions.LongRunning`) esegue tutti i comandi SCSI del Burn_Job in sequenza. Un secondo thread legge la Disc_Image a blocchi di `n` settori e li pubblica su un `Channel<WriteBlock>` bounded (capacità 1.024 blocchi, circa 62 MB: oltre 20 secondi a 16x). Prima del primo WRITE il canale viene riempito almeno a metà. Il thread di scrittura interroga READ BUFFER CAPACITY tra due WRITE al più una volta al secondo, e pubblica `BurnProgress` su un `IProgress<T>` consumato dalla UI.

### Macchina a stati della vista Masterizza

```
Idle ─► Validated ─► Preparing(Disc_Image) ─► Confirming ─► [Blanking] ─► Writing ─► Closing ─► Verifying ─► Scanning ─► Done
   ▲         │ errori                 │ errore/annulla          │ annulla        │ errore      │ errore
   └─────────┴────────────────────────┴─────────────── Failed / Cancelled ◄──────┴─────────────┘
```

Da `Writing` l'annullamento richiede la conferma del Req. 9.7; dopo `Closing` il disco è valido anche se verifica o scansione falliscono (l'esito del Burn_Job lo riflette).

## Components and Interfaces

### DiscCheck.Core (nuovi tipi, tutti puri)

| Componente | Responsabilità | Req. |
|---|---|---|
| `BurnProject`, `TrackSpec`, `IndexSpec`, `CdTextSet`, `TrackFlags` | Modello del progetto, immutabile (`record`) | 4 |
| `BurnProjectSerializer` | JSON versionato (`schemaVersion`), percorsi relativi al file di progetto, SHA-256 dei file | 4.7 |
| `CueImporter` | Da righe di un `.cue` a `BurnProject` (FILE, TRACK, INDEX, PREGAP, POSTGAP, ISRC, CATALOG, FLAGS, TITLE, PERFORMER, SONGWRITER) | 4.1 |
| `TrackLayoutPlanner.Plan(project, sourceLengths)` | Calcola `TrackLayout`: flusso continuo, inizio traccia al frame del primo campione, silenzio di coda, pregap, indici, lead-out | 4.4-4.6, 7 |
| `RedBookValidator.Validate(project, layout, capacitySectors)` | Elenco di `ValidationIssue(Severity, int? Track, RuleId, string Value)` | 5 |
| `IsrcCode`, `MediaCatalogNumber` | Parsing e validazione (cifra di controllo EAN-13) | 5.2 |
| `CueSheetBuilder.Build(layout)` | `byte[]` del Cue_Sheet MMC (voci da 8 byte) e TOC prevista | 7 |
| `CdTextEncoder.Encode(set)` / `CdTextDecoder.Decode(packs)` | Pacchetti da 18 byte con CRC-16; decoder usato da test e da lettura del disco | 8 |
| `WriteOffset.Apply(pcm, offsetSamples)` | Spostamento del flusso di -W campioni con silenzio ai bordi; numero di campioni persi | 11.4 |
| `CalibrationSignal.Generate(seconds, seed)` | Rumore pseudocasuale a -40 dBFS, deterministico | 11.2 |
| `WriteBlockPlanner.Plan(firstLba, sectors, maxTransferBytes)` | Sequenza di `(lba, count)` contigui per WRITE(10) | 6.2, 7.4 |
| `BurnOutcomeEvaluator.Evaluate(burnOk, verify, verdict)` | Pronto / Da controllare / Scartare | 12.3 |
| `SpeedAdvisor.Suggest(jobs)` | Velocità con media C2 (e C1) più bassa, almeno 3 Burn_Job per coppia | 12.5 |
| `DdpReader` / `DdpWriter` (formati puri su stream) | Parsing e scrittura di DDPID, DDPMS, PQDESCR; il Burn gestisce i file | 14 |
| Interfacce: `IBurnRepository`, `IDiscImageStore`, `IBurnService` | Confini verso Data, file system e Burn | 2.4 |
| `BurnProjectEditing.Insert/Remove/Move(project, …)` | Modifiche dell'elenco delle tracce; pausa della nuova traccia 1 portata a 150 frame, con indicazione della modifica | 20 |
| `ConversionPlan.For(format)` | Operazioni necessarie per un formato (ricampionamento, dither, canali) o motivo del rifiuto | 21.1, 21.2 |
| `SampleRateConverter` | Ricampionamento polifase a blocchi (stato tra un blocco e l'altro), uscita in virgola mobile | 21.4, 21.11 |
| `TpdfDither(seed)`, `ChannelMapper` | Riduzione a 16 bit con conteggio dei campioni limitati; mono → stereo | 21.5-21.7 |

### DiscCheck.Burn (conversione, Req. 21)

| Componente | Responsabilità |
|---|---|
| `SourceConverter` | Legge la Sorgente con `SourceProbe`, applica le funzioni del Core a blocchi, scrive il WAV in un file temporaneo e lo rinomina solo a conversione riuscita; spazio libero, avanzamento, annullamento (Req. 21.3, 21.8) |

### DiscCheck.Scsi (nuovi comandi)

Tutti come metodi statici di `MmcCommands` (stesso stile della v1), ciascuno con fixture e test di risposta troncata (Req. 6.3):

- `GetCdMasteringFeature` (parser della feature 0x002E sopra `GetConfiguration` esistente) → `CdMasteringCapabilities(Sao, Raw, RawMs, TestWrite, BufferUnderrunFree, RwSubcode, MaxCueSheetLength)`.
- `ModeSense10Raw(0x05)` esistente + `WriteParametersPage` (parser/serializzatore della pagina 0x05) + `ModeSelect10(page)`.
- `ReadDiscInformation` → `DiscInformation(Status: Blank/Appendable/Complete, Erasable, ...)`.
- `ReadTrackInformation`, `SendCueSheet(bytes)`, `Write10(lba, sectors, data)`, `ReadBufferCapacity` → `(TotalBytes, FreeBytes)`, `SynchronizeCache(immed)`, `Blank(type, immed)`, `SetCdSpeed(readKBps, writeKBps)` (estensione dell'esistente), `PreventAllowMediumRemoval(prevent)`.
- `WinScsiPassThrough` implementa anche `IExclusiveAccess { bool TryLockVolume(); void Unlock(); }` sullo stesso handle (FSCTL_LOCK_VOLUME, FSCTL_DISMOUNT_VOLUME, FSCTL_UNLOCK_VOLUME). Il Burner ottiene l'interfaccia per cast; il Fake_Transport la simula.

### DiscCheck.Burn

| Componente | Responsabilità |
|---|---|
| `WriteCapabilitiesProbe` | Legge feature 0x002E, pagina 0x2A, stato del supporto, ATIP → `DriveWriteReport` (Req. 3) |
| `DiscImageBuilder` | Decodifica la Sorgente (tramite `IFlacDecoder` e il lettore WAV della v1), applica layout e Write_Offset, scrive la Disc_Image in `%LOCALAPPDATA%\DiscCheck\burn\` e calcola SHA-256 per traccia; controlla lo spazio libero (Req. 9.3, 9.10) |
| `BurnSession` | Sequenza dei comandi del Burn_Job, accesso esclusivo, retry su 02/04/08, gestione degli errori, `BurnProgress` (Req. 9, 10, 13) |
| `BurnPipeline` | Lettura della Disc_Image e canale bounded verso il thread di scrittura |
| `WriteOffsetCalibrator` | Progetto di calibrazione dal `CalibrationSignal`, calcolo `W = Combined - Read` (Req. 11.2) |
| `DdpPackage` | Lettura/scrittura dei file DDP e checksum MD5 (Req. 14) |

### DiscCheck.Data

Migrazione `003_burn.sql` (Req. 16) e `SqliteBurnRepository : IBurnRepository`.

### DiscCheck.App

- `BurnViewModel` (macchina a stati sopra), `BurnProjectEditorViewModel`, `BurnTrackViewModel`; vista `BurnView` con icone del DAS_Icon_Set (nuove chiavi semantiche `burn`, `test-write`, `disc-image`) e un eventuale grafico velocità/buffer solo con `DasChartView`.
- `IPowerRequest` (implementazione Windows con `SetThreadExecutionState`) attivo durante `Writing` e `Closing`.
- Impostazioni nuove: `burnPreview` (bool, predefinito false nelle release), `burnImageFolder`, `burnCloseTimeoutSeconds` (predefinito 300), `burnLongWriteRetrySeconds` (predefinito 30).
- `DriveOperationGate`: registro in memoria dei Drive occupati, usato da Scansione, Verifica e Masterizza per il Req. 13.2.

## Data Models

### Tipi principali (Core)

```csharp
public sealed record BurnProject(int SchemaVersion, IReadOnlyList<TrackSpec> Tracks, string? Mcn, CdTextSet? DiscText, string? Name);
public sealed record TrackSpec(SourceRef Source, int PregapFrames, IReadOnlyList<int> ExtraIndexFrames,
                               string? Isrc, TrackFlags Flags, CdTextSet? Text, long? StartSample = null, long? EndSample = null);
public sealed record SourceRef(string Path, string Sha256);              // StartSample/EndSample: tracce di un unico file da CUE
[Flags] public enum TrackFlags { None = 0, PreEmphasis = 1, CopyPermitted = 2 }
public sealed record LayoutTrack(int Number, int PregapLba, int StartLba, int LengthFrames, IReadOnlyList<int> IndexLbas,
                                 string? Isrc, TrackFlags Flags, int AlignmentShiftSamples);
public sealed record TrackLayout(IReadOnlyList<LayoutTrack> Tracks, int LeadOutLba, int TailPaddingSamples, string? Mcn);
public enum IssueSeverity { Error, Warning }
public sealed record ValidationIssue(IssueSeverity Severity, int? Track, string RuleId, string Value);
public enum BurnOutcome { Ready, Review, Discard }                       // Pronto, Da controllare, Scartare
public sealed record BurnJob(long Id, string ProjectHash, long DriveId, string? MediaId, string? Manufacturer, int WriteSpeedKBps,
                             bool TestWrite, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, BurnJobStatus Status,
                             string? Error, long? VerificationId, long? ScanId, BurnOutcome? Outcome);
```

### Regole del Red_Book_Validator

| RuleId | Gravità | Regola (Req. 5.2-5.3) |
|---|---|---|
| RB-FMT | errore | Sorgente 44.100 Hz / 16 bit / 2 canali PCM |
| RB-TRK-MAX | errore | Al massimo 99 tracce |
| RB-TRK-MIN | errore | Ogni traccia ≥ 300 frame (4 s) |
| RB-PREGAP1 | errore | Pregap della traccia 1 ≥ 150 frame |
| RB-IDX | errore | Indici strettamente crescenti, numero ≤ 99 |
| RB-ISRC | errore | Formato ISRC |
| RB-MCN | errore | 13 cifre, cifra di controllo corretta |
| RB-CAP | errore | Lead-out ≤ capacità ATIP (nessun overburn) |
| RB-CDTEXT | errore | Dimensione e caratteri ISO 8859-1 |
| RB-ALIGN | avviso | Inizio traccia spostato per allineamento al frame |
| RB-ISRC-DUP | avviso | ISRC ripetuto |
| RB-74MIN | avviso | Durata oltre 74 minuti |
| RB-HTOA | avviso | HTOA presente |
| RB-EMPH | avviso | Pre-enfasi attiva |

### File di progetto (`*.dcburn.json`)

```json
{ "schemaVersion": 1, "name": "Album", "mcn": "8012345678905",
  "discText": { "title": "…", "performer": "…" },
  "tracks": [ { "source": { "path": "01.flac", "sha256": "…" }, "pregapFrames": 150,
                "extraIndexFrames": [], "isrc": "ITABC2600001", "flags": "None", "text": { "title": "…" } } ] }
```

*(Proposta 2026-12-14, Req. 21.3)* Una Sorgente convertita aggiunge a `source` il campo `convertedFrom`. Il serializzatore attuale (`JsonSerializerDefaults.Web`) ignora i campi sconosciuti: una versione precedente aprirebbe il progetto perdendo in silenzio la provenienza al salvataggio. Per questo un progetto con almeno un `convertedFrom` si salva con `schemaVersion` 2, che le versioni precedenti rifiutano già (controllo su `CurrentSchemaVersion`); i progetti senza conversioni restano alla versione 1.

```json
"source": { "path": "DiscCheck 16-44.1/01.wav", "sha256": "…",
            "convertedFrom": { "path": "01.flac", "sha256": "…", "format": "96000 Hz, 24 bit, 2 canali",
                               "algorithm": "disccheck-src/1", "dither": "tpdf", "seed": 12345, "clippedSamples": 0 } }
```

### Schema SQLite (migrazione 003)

```sql
ALTER TABLE drives ADD COLUMN write_offset INTEGER NULL CHECK (write_offset BETWEEN -5000 AND 5000);
CREATE TABLE burn_jobs (
  id INTEGER PRIMARY KEY, project_hash TEXT NOT NULL, project_name TEXT,
  drive_id INTEGER NOT NULL REFERENCES drives(id), media_id TEXT, manufacturer TEXT,
  write_speed_kbps INTEGER NOT NULL, test_write INTEGER NOT NULL,
  started_at TEXT NOT NULL, ended_at TEXT, status TEXT NOT NULL, error TEXT,
  verification_id INTEGER REFERENCES verifications(id), scan_id INTEGER REFERENCES scans(id), outcome TEXT);
CREATE TABLE burn_tracks (
  burn_job_id INTEGER NOT NULL REFERENCES burn_jobs(id) ON DELETE CASCADE, track_no INTEGER NOT NULL,
  start_lba INTEGER NOT NULL, length_frames INTEGER NOT NULL, index_lbas TEXT NOT NULL, isrc TEXT, flags INTEGER NOT NULL,
  PRIMARY KEY (burn_job_id, track_no));
CREATE INDEX ix_burn_jobs_drive_media ON burn_jobs(drive_id, manufacturer, write_speed_kbps);
```

## Correctness Properties

*A property is a characteristic or behavior that should hold true across all valid executions of a system—essentially, a formal statement about what the system should do. Properties serve as the bridge between human-readable specifications and machine-verifiable correctness guarantees.*

I property test usano FsCheck.Xunit con almeno 100 iterazioni e il commento `// Feature: disccheck-burn, Property N: <testo>`.

### Property 1: Il Track_Layout di un progetto valido rispetta il Red Book
*Per ogni* Burn_Project generato con vincoli validi, il Track_Layout calcolato ha al più 99 tracce, ogni traccia ≥ 300 frame, pregap della traccia 1 ≥ 150 frame, indici crescenti, e il Red_Book_Validator non restituisce errori.
**Validates: Requirements 5.2, 5.6**

### Property 2: Il layout conserva l'audio
*Per ogni* insieme di tracce con pause casuali (anche 0), la concatenazione dei campioni della Disc_Image, esclusi i pregap di silenzio e il silenzio di coda (ma incluso l'eventuale audio HTOA), è uguale alla concatenazione dell'audio della Sorgente; il silenzio di coda è < 588 campioni.
**Validates: Requirements 4.4, 4.6**

### Property 3: Allineamento al frame
*Per ogni* traccia con INDEX 01 in posizione p del flusso continuo (posizione 0 = LBA -150), `StartLba = p / 588 - 150` (divisione intera) e `AlignmentShiftSamples = p mod 588`.
**Validates: Requirements 4.5**

### Property 4: Round-trip Cue_Sheet → TOC
*Per ogni* Track_Layout valido, la TOC ricavata dalle voci del Cue_Sheet generato (numero tracce, LBA di inizio, lead-out) coincide con quella del Track_Layout, e ogni voce ha MSF = LBA + 150.
**Validates: Requirements 7.1, 7.5**

### Property 5: Flag CTL coerenti
*Per ogni* traccia, i bit CTL delle sue voci nel Cue_Sheet codificano esattamente `TrackFlags` del progetto e sono uguali per tutti gli indici della traccia.
**Validates: Requirements 7.2**

### Property 6: Round-trip del CD_Text
*Per ogni* insieme di testi ISO 8859-1 entro i limiti, `Decode(Encode(set)) == set`.
**Validates: Requirements 8.1, 8.5**

### Property 7: CRC dei pacchetti CD_Text
*Per ogni* pacchetto generato il CRC-16 è valido, e alterando un qualsiasi bit dei primi 16 byte il CRC non è più valido.
**Validates: Requirements 8.2**

### Property 8: Validazione di ISRC e MCN
*Per ogni* codice valido generato la validazione lo accetta; *per ogni* modifica di una sola cifra di un MCN valido la validazione lo rifiuta.
**Validates: Requirements 5.2**

### Property 9: Round-trip del Write_Offset
*Per ogni* W in ±5000 e flusso PCM sintetico, simulare la scrittura con offset W sui dati compensati con `WriteOffset.Apply(-W)` restituisce il flusso originale, salvo esattamente |W| campioni di bordo indicati come persi.
**Validates: Requirements 11.4, 11.5**

### Property 10: Piano dei WRITE
*Per ogni* primo LBA, numero di settori e `MaxTransferBytes` ≥ 2.352, i comandi pianificati sono contigui, coprono tutti i settori senza sovrapposizioni e nessuno supera `MaxTransferBytes`.
**Validates: Requirements 6.2, 7.4**

### Property 11: Esito del Burn_Job
*Per ogni* combinazione di esito della scrittura, della verifica e del Verdetto, `BurnOutcomeEvaluator` restituisce Ready solo con scrittura riuscita, verifica identica e Verdetto OK; Discard se la scrittura non è riuscita, se la verifica ha trovato differenze (`Different`) o se il Verdetto è KO; Review altrimenti, compresi una verifica in errore (`Error`, nessun confronto concluso) e una verifica o scansione non eseguita (precisazione del 2026-12-14: un disco non è mai dichiarato pronto senza prova, né scartato senza un difetto dimostrato).
**Validates: Requirements 12.3**

### Property 12: Round-trip DDP
*Per ogni* Burn_Project valido, `DdpReader(DdpWriter(p))` restituisce lo stesso Track_Layout, PQ_Data, CD_Text e audio identico.
**Validates: Requirements 14.3**

### Property 13: Round-trip del file di progetto
*Per ogni* Burn_Project, `Deserialize(Serialize(p)) == p`.
**Validates: Requirements 4.7**

### Property 14: Round-trip del repository dei Burn_Job
*Per ogni* Burn_Job con le sue tracce, salvataggio e rilettura (SQLite in memoria) restituiscono valori uguali.
**Validates: Requirements 16.3**

### Property 15: Calibrazione
*Per ogni* seme e W in ±5000, il rilevamento dell'offset del Verifier (v1) sul Calibration_Signal spostato di W restituisce W.
**Validates: Requirements 11.2**

### Property 16: Modifica dell'elenco delle tracce
*Per ogni* Burn_Project e coppia di posizioni valide (i, j), `Move(Move(p, i, j), j, i)` è uguale a `p` salvo la pausa della traccia 1 portata a 150 frame; `Remove(p, k)` lascia invariate, nell'ordine, tutte le tracce diverse dalla k; dopo ogni operazione la traccia 1 ha una pausa di almeno 150 frame.
**Validates: Requirements 20.4, 20.6**

### Property 17: Conversione deterministica e identità
*Per ogni* flusso PCM convertibile e seme, due conversioni con gli stessi parametri producono uscite identiche bit per bit; *per ogni* flusso a 16 bit / 44.100 Hz stereo l'uscita è identica all'ingresso; *per ogni* flusso mono a 16 bit / 44.100 Hz ogni canale dell'uscita è identico all'ingresso.
**Validates: Requirements 21.6, 21.10**

### Property 18: Lunghezza dell'uscita del ricampionamento
*Per ogni* n e frequenza f ammessa, il numero di campioni dell'uscita è `round(n × 44.100 / f)`, indipendentemente dalla dimensione dei blocchi in cui l'ingresso è suddiviso, e l'uscita a blocchi è identica a quella calcolata in un solo blocco.
**Validates: Requirements 21.4, 21.11**

### Riflessione sulle proprietà

- Le proprietà 2 e 3 restano distinte: la 2 riguarda il contenuto audio, la 3 la posizione degli indici; un errore in una non implica un errore nell'altra.
- La 4 copre la TOC prevista; la verifica sulla TOC del disco reale è un test hardware (Req. 7.5), non una proprietà.
- La sequenza dei comandi SCSI (Req. 6.4, 9, 10, 13) non si presta a proprietà generali: è coperta da test a esempi con Fake_Transport, uno per ogni passo e per ogni errore.

## Error Handling

- **Errori come valori** fino a `BurnSession`, come nella v1; `BurnSession.Run` restituisce `BurnSessionResult(Status, FailedStep, Lba, MmcError?)` e non solleva eccezioni salvo bug di programmazione.
- **Prima del primo WRITE** ogni errore lascia il supporto intatto: messaggio con causa, nessun avviso di supporto danneggiato.
- **Dopo il primo WRITE** un errore (escluso 02/04/08 entro il limite) termina il Burn_Job: il messaggio dice che il CD-R è inutilizzabile o che il CD-RW va cancellato (Req. 9.6).
- **02/04/08**: retry dello stesso WRITE con attesa crescente 10 → 200 ms fino a `burnLongWriteRetrySeconds`.
- **SYNCHRONIZE CACHE**: con IMMED = 1 e attesa su TEST UNIT READY (02/04/07 = ancora in corso) fino a `burnCloseTimeoutSeconds`.
- **Rilascio garantito** in `finally`: ALLOW MEDIUM REMOVAL, sblocco del volume, `IPowerRequest` disattivato, Disc_Image cancellata (conservata solo con Modalità_Debug).
- **Disconnessione** del Drive o del bridge: errore di trasporto → stato Failed con causa (Req. 13.3).
- **Log**: ogni comando di scrittura a livello Verbose con la Modalità_Debug; ogni errore con comando, LBA e Sense_Data.

## Testing Strategy

- **Property test** (Core): Property 1-15, in `DiscCheck.Core.Tests` (DDP e repository nei rispettivi progetti di test).
- **Test a esempi con Fake_Transport** (`DiscCheck.Scsi.Tests`): ogni comando nuovo con fixture e risposta troncata; `BurnSession` passo per passo: ordine dei comandi, contenuto di MODE SELECT e SEND CUE SHEET, LBA e dimensioni dei WRITE, retry su 02/04/08, ogni errore in ogni passo, rilascio in `finally`, annullamento.
- **Fixture reali**: risposte di GET CONFIGURATION, pagina 0x05, READ DISC INFORMATION e READ BUFFER CAPACITY catturate dal DH16AFSH in B1 (stessa procedura della v1, `dh16afsh-*.bin`).
- **Test hardware** (`Category=Hardware`): B1 lettura delle capacità; B2 Test_Write completo con supporto ancora vuoto al termine; B3-B5 scrittura reale solo con `DISCCHECK_HW_BURN=1` (Req. 17.4) e `DISCCHECK_HW_BURN_DRIVE`/`DISCCHECK_HW_VERIFY_DRIVE` per i due Drive di D9.
- **Test di prestazione** (`Category=Performance`): costruzione della Disc_Image di 80 minuti e throughput della pipeline sopra 16x su disco locale.
- *(2026-12-14)* **Conversione**: oltre alle Property 17-18, test a esempi con sinusoidi a 1 kHz e 19 kHz (ampiezza e fase entro le soglie del Req. 21.4), sinusoidi tra 22.050 e 48.000 Hz all'ingresso a 96 kHz (residuo sotto -100 dB), rumore TPDF con media nulla e varianza attesa, conteggio dei campioni limitati su un segnale a 0 dBFS; `SourceConverter` con file temporanei e annullamento.
- **Non regressione della v1**: tutti i test esistenti restano invariati (Req. 1.3).
