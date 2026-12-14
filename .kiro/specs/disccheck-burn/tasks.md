# Implementation Plan: DiscCheck v2, masterizzazione

## Overview

Il piano segue le milestone B1-B6 del Requirement 19, dalla meno rischiosa (nessuna scrittura) alla più rischiosa. Ogni milestone termina con un checkpoint. Linguaggio, stack e regole sono quelli della v1 (`CLAUDE.md`, `.kiro/specs/disccheck/design.md`). I property test usano FsCheck.Xunit con almeno 100 iterazioni e il commento `// Feature: disccheck-burn, Property N: <testo>`.

Regole trasversali:
- Tutto l'hardware passa da `IScsiTransport`. La logica di layout, validazione, Cue_Sheet, CD_Text, offset e DDP sta in funzioni pure nel Core. I ViewModel orchestrano soltanto.
- Nessun comando di scrittura (WRITE, SEND CUE SHEET, BLANK, MODE SELECT 0x05 senza Test_Write) prima di B2, e in B2 solo con Test_Write.
- I layout di byte dei comandi MMC si verificano sullo standard T10 MMC-6 e con fixture catturate dai Drive di riferimento; non si deducono. cdrdao è solo un riferimento di comportamento (D7).
- I test hardware portano `[Trait("Category","Hardware")]`; quelli con scrittura reale si eseguono solo con `DISCCHECK_HW_BURN=1`.
- Fino al completamento di B3 la vista Masterizza è visibile solo con `burnPreview` attivo (Requirement 1.6). Ogni commit segue i Conventional Commits; il commit che chiude B3 porta il piè di pagina `Release-As: 2.0.0`.

## Tasks

- [ ] 1. B1: Capacità, progetto e validazione (nessuna scrittura)
  - [x] 1.1 Creare `src/DiscCheck.Burn` (→ Core, Scsi), referenziato dall'App, e aggiornare `CLAUDE.md` (struttura e regole)
    - _Requirements: 2.1, 2.2, 2.5_
  - [x] 1.2 Comandi di sola lettura per la scrittura in `MmcCommands`: parser della feature 0x002E su `GetConfiguration`, `ReadDiscInformation`, `ReadTrackInformation`, `ReadBufferCapacity`, parser della pagina 0x05 su `ModeSense10Raw`, con fixture e test di risposta troncata
    - _Requirements: 3.1, 3.3, 6.1, 6.3_
  - [x] 1.3 Catturare le fixture reali da iHAS124 e DH16AFSH (test hardware diagnostico, come `ReadCdProbeHardwareTests`) e registrare in `docs/risks.md` le capacità SAO, Test_Write, BUF e CD-Text di entrambi
    - Se nessuno dei due supporta il CD-Text in SAO, riaprire D8 prima di B5
    - DH16AFSH catturato il 2026-12-11, con disco finalizzato e con CD-R vuoto: SAO, Test_Write, BUF e CD-Text supportati (D8 confermata). D9 rivista: il DH16AFSH è l'unico Drive di riferimento, l'iHAS124 non è disponibile
    - _Requirements: 3.1, 17.3, 18.2_
  - [x] 1.4 `WriteCapabilitiesProbe` in Burn e relativi test con Fake_Transport
    - _Requirements: 3.1-3.5_
  - [x] 1.5 Modello `BurnProject`, `IsrcCode`, `MediaCatalogNumber`, `BurnProjectSerializer` (JSON versionato, SHA-256)
    - _Requirements: 4.2, 4.3, 4.7_
  - [x] 1.6 Property test: Property 8 (ISRC/MCN), Property 13 (round-trip del progetto)
    - _Requirements: 4.7, 5.2_
  - [x] 1.7 `CueImporter` e creazione da cartella (ordine alfabetico, lettori FLAC/WAV della v1)
    - _Requirements: 4.1_
  - [x] 1.8 `TrackLayoutPlanner`: flusso continuo, allineamento al frame, silenzio di coda, pregap, indici, HTOA
    - _Requirements: 4.4, 4.5, 4.6, 7.4_
  - [x] 1.9 Property test: Property 2 (conservazione dell'audio), Property 3 (allineamento)
    - _Requirements: 4.4-4.6_
  - [x] 1.10 `RedBookValidator` con le regole RB-* del design
    - _Requirements: 5.1-5.5_
  - [x] 1.11 Property test: Property 1 (layout valido rispetta il Red Book)
    - _Requirements: 5.6_
  - [x] 1.12 Vista Masterizza (dietro `burnPreview`): selezione Drive con capacità e stato del supporto, editor del progetto, esiti della validazione; comando di masterizzazione non disponibile; `DriveOperationGate` condiviso con Scansione e Verifica
    - _Requirements: 1.6, 3.2, 3.4, 3.5, 5.4, 13.2, 15.1, 15.2_
  - [ ] 1.13 Checkpoint B1: condizioni del Requirement 19.1; `dotnet test --filter "Category!=Hardware&Category!=Performance"` con 0 falliti; test hardware di 1.3 superati su entrambi i Drive

- [ ] 2. B2: Comandi di scrittura, Cue_Sheet e Test_Write
  - [x] 2.1 Comandi `ModeSelect10` (pagina 0x05), `SendCueSheet`, `Write10`, `SynchronizeCache`, `Blank`, `PreventAllowMediumRemoval`, `SetCdSpeed` con velocità di scrittura; fixture e test
    - _Requirements: 6.1, 6.3, 6.4_
  - [x] 2.2 `WriteBlockPlanner` e Property 10 (WRITE contigui entro `MaxTransferBytes`)
    - _Requirements: 6.2, 7.4_
  - [x] 2.3 `CueSheetBuilder` (lead-in, indici, MCN, ISRC, lead-out, CTL) e Property 4, Property 5
    - _Requirements: 7.1, 7.2, 7.5_
  - [x] 2.4 `IExclusiveAccess` su `WinScsiPassThrough` (lock/dismount/unlock del volume) e simulazione nel Fake_Transport; `IPowerRequest` nell'App
    - _Requirements: 9.2, 13.1_
  - [x] 2.5 `DiscImageBuilder` (decodifica, layout, spazio libero, SHA-256 per traccia) e `BurnPipeline` (canale bounded dalla Disc_Image)
    - _Requirements: 9.3, 9.10_
  - [x] 2.6 `BurnSession`: sequenza completa, retry su 02/04/08, SYNCHRONIZE CACHE con attesa, rilascio in `finally`, `BurnProgress`; test passo per passo con Fake_Transport per ogni comando ed errore
    - _Requirements: 7.3, 9.1, 9.4-9.9, 10, 13.3, 17.2_
  - [x] 2.7 Vista Masterizza: riepilogo e conferma, Test_Write (predefinito al primo Burn_Job per coppia Drive/produttore), avanzamento e buffer con `DasChartView`, chiusura della finestra bloccata durante il lavoro
    - _Requirements: 9.1, 9.4, 10.1, 10.2, 15.3_
    - Nota: in B2 il Test_Write è sempre attivo e non modificabile; la regola "predefinito al primo Burn_Job per coppia Drive/produttore" si applica da B3, quando la scrittura reale è abilitata.
  - [ ] 2.8 Test hardware: Test_Write completo sul DH16AFSH con supporto vuoto prima e dopo
    - _Requirements: 10.2, 10.3, 17.3_
    - `TestWriteHardwareTests` (categoria `Hardware`, variabili `DISCCHECK_HW_DRIVE` e `DISCCHECK_HW_BURN_SOURCE`): in attesa dell'esecuzione da amministratore con un CD-R vuoto.
  - [ ] 2.9 Checkpoint B2: condizioni del Requirement 19.2

- [ ] 3. B3: Prima masterizzazione reale e ciclo di qualità (release 2.0.0)
  - [x] 3.1 Abilitare la scrittura reale in `BurnSession` (Test_Write disattivabile), messaggi di supporto inutilizzabile, conferma di annullamento, BLANK per CD-RW
    - _Requirements: 9.6, 9.7, 9.8_
  - [x] 3.2 Migrazione `003_burn.sql`, `SqliteBurnRepository`, Property 14
    - _Requirements: 16.1-16.3_
  - [x] 3.3 `BurnOutcomeEvaluator` e Property 11
    - _Requirements: 12.3_
  - [x] 3.4 Orchestrazione nell'App: verifica bit-perfect sul secondo Drive (predefinito) e scansione con LiteOnScanner se disponibile, salvataggio del Burn_Job, esito; Storico con i Burn_Job e filtri
    - _Requirements: 12.1, 12.2, 12.4_
    - _Nota (2026-12-14): verifica contro la Disc_Image (offset combinato rilevato sulla prima traccia con corrispondenza univoca; senza corrispondenza univoca l'esito è "Da controllare"), scansione e archivio fatti con test su Fake_Transport; resta il controllo manuale dell'interfaccia e la prova reale in 3.5._
  - [ ] 3.5 Test hardware con `DISCCHECK_HW_BURN=1`: scrittura reale sul DH16AFSH di un progetto senza ISRC/MCN/CD-Text, TOC letta uguale alla prevista, verifica identica sullo stesso Drive (o su un secondo Drive, se disponibile)
    - _Requirements: 7.5, 17.4, 19.3_
  - [x] 3.6 `BurnProjectEditing` (Insert, Remove, Move, pausa della nuova traccia 1) nel Core e Property 16
    - _Requirements: 20.4, 20.5, 20.6_
  - [x] 3.7 Vista Masterizza: "Nuovo progetto vuoto", "Aggiungi file…" (selezione multipla e trascinamento), "Rimuovi", "Su"/"Giù" e trascinamento delle righe; lettura e SHA-256 in background; conferma per modifiche non salvate; modifiche disabilitate durante il Burn_Job
    - _Requirements: 4.1, 20.1-20.3, 20.7, 20.8_
    - Fatto il 2026-12-14 con test del ViewModel; selezione, trascinamento delle righe e dei file da Esplora risorse da provare a mano nell'app.
  - [ ] 3.8 Rendere visibile la vista Masterizza nelle release (rimuovere il vincolo `burnPreview`) e chiudere B3 con un commit che porta `Release-As: 2.0.0`
    - _Requirements: 1.5, 19.8_
  - [ ] 3.9 Checkpoint B3: condizioni del Requirement 19.3

- [ ] 4. B4: Write_Offset, codici e indici
  - [ ] 4.1 `WriteOffset.Apply` nella Disc_Image e Property 9; colonna `drives.write_offset`
    - _Requirements: 11.1, 11.4, 11.5_
  - [ ] 4.2 `CalibrationSignal`, `WriteOffsetCalibrator` e Property 15; comando di calibrazione nella vista Drive (richiede il Read_Offset)
    - _Requirements: 11.2, 11.3_
  - [ ] 4.3 ISRC, MCN, flag, indici aggiuntivi e HTOA nel Cue_Sheet e nell'editor; test hardware di rilettura dal disco (sottocanale Q)
    - _Requirements: 4.2, 4.3, 7.1, 7.2_
  - [ ] 4.4 Checkpoint B4: condizioni del Requirement 19.4 (verifica identica a offset 0 dopo calibrazione)

- [ ] 5. B5: CD_Text
  - [ ] 5.1 `CdTextEncoder`/`CdTextDecoder`, Property 6 e Property 7, regola RB-CDTEXT
    - _Requirements: 8.1-8.3, 8.5_
  - [ ] 5.2 Scrittura del CD_Text nel lead-in in SAO (D8) e lettura di controllo dal disco; test hardware
    - _Requirements: 8.4_
  - [ ] 5.3 Checkpoint B5: condizioni del Requirement 19.5

- [ ] 6. B6: DDP 2.0 e suggerimento di velocità
  - [ ] 6.1 Verificare sulla specifica DDP 2.00 e su DDP di riferimento ordine dei byte, record e checksum; registrare l'esito in `docs/risks.md`
    - _Requirements: 14_
  - [ ] 6.2 `DdpReader`/`DdpWriter` e `DdpPackage` (MD5), importazione nel Burn_Project ed esportazione; Property 12
    - _Requirements: 4.1, 14.1-14.4_
  - [ ] 6.3 `SpeedAdvisor` e indicazione nella vista Masterizza
    - _Requirements: 12.5_
  - [ ] 6.4 Checkpoint B6: condizioni del Requirement 19.6

- [ ] 7. B7: Conversione esplicita della Sorgente _(aggiunta il 2026-12-14; richiede solo B3, Requirement 19.7)_
  - [x] 7.1 Risolvere la decisione D10 in `docs/decisions.md`
    - _Requirements: 18.2, 21_
  - [x] 7.2 `ConversionPlan` e messaggio di RB-FMT con la conversione disponibile
    - _Requirements: 5.2, 21.1, 21.2_
  - [x] 7.3 `SampleRateConverter` (polifase a blocchi), test sulla risposta del filtro (banda passante, attenuazione, ritardo nullo) e Property 18
    - _Requirements: 21.4, 21.11_
  - [x] 7.4 `TpdfDither`, `ChannelMapper`, conteggio dei campioni limitati e Property 17
    - _Requirements: 21.5-21.7, 21.10_
  - [x] 7.5 Estensione della lettura della Sorgente a 8/24/32 bit interi e 32 bit float (WAV) e a 32-192 kHz, senza cambiare il comportamento della verifica della v1
    - _Requirements: 1.3, 21.1_
  - [x] 7.6 `SourceConverter` in Burn (file temporaneo, rinomina a conversione riuscita, spazio libero, annullamento) e `convertedFrom` nel file di progetto con `schemaVersion` 2; aggiornare Property 13
    - _Requirements: 4.7, 21.3, 21.8, 21.9_
  - [x] 7.7 Vista Masterizza: proposta di conversione per i file con RB-FMT, riepilogo e conferma, avanzamento, avvisi sui campioni limitati; tracce convertite nel riepilogo del Burn_Job
    - _Requirements: 21.2, 21.7, 21.8, 21.12_
    - Fatto il 2026-12-14 con test del ViewModel: «Converti…», riepilogo con cartella scelta o predefinita, avanzamento e annullamento, avviso RB-CLIP, tracce convertite nella conferma; all'apertura del progetto la conversione mancante viene riproposta con lo stesso seme (Req. 21.9). L'archivio dei Burn_Job non salva il progetto: le tracce convertite sono nella conferma e nel file di progetto. Da provare a mano nell'app.
  - [ ] 7.8 Test hardware con `DISCCHECK_HW_BURN=1`: masterizzazione di un progetto con una traccia convertita da 24 bit / 96 kHz e verifica bit-perfect identica contro il file convertito
    - _Requirements: 19.9, 21.12_
  - [ ] 7.9 Checkpoint B7: condizioni del Requirement 19.9
