# Requirements Document

> **Stato: approvati il 2026-12-11.** Design in `design.md`, piano di implementazione in `tasks.md`. Decisioni D4, D6-D9 risolte (`docs/decisions.md`).
>
> **Revisione approvata il 2026-12-14:** Requirement 20 (modifica dell'elenco delle tracce) e Requirement 21 (conversione esplicita della Sorgente), con le modifiche collegate a Introduction, Requirement 1.4, 4.1, 5.2, 18.1 e 19 (criteri 3, 7, 8 e nuovo criterio 9). Decisione D10 risolta. I testi sostituiti sono riportati nelle note "Testo del 2026-12-11".

## Introduction
Questa specifica descrive la **v2 di DiscCheck**: la masterizzazione professionale di CD audio da Sorgente digitale (FLAC/WAV 16 bit / 44,1 kHz, singoli file o CUE), integrata con le funzioni della v1 (verifica bit-perfect, scansione C1/C2/CU, archivio SQLite). La decisione D4 ("Masterizzazione integrata in v2") è risolta con "sì" (vedi `docs/decisions.md`).

"Professionale" significa in questo documento:

1. scrittura solo in **Session-At-Once** (SAO, detta anche Disc-At-Once), con controllo esatto di pregap, pause (anche 0 secondi), indici e traccia nascosta prima della traccia 1 (HTOA);
2. **dati PQ completi**: ISRC per traccia, codice UPC/EAN del disco (MCN), flag di pre-enfasi e di copia, CD-Text;
3. **conformità al Red Book** verificata prima di scrivere, senza conversioni implicite della Sorgente (la conversione del Requirement 21 avviene solo su richiesta esplicita dell'utente e produce file nuovi, che diventano la Sorgente del Burn_Project);
4. **disco identico bit per bit alla Sorgente**, grazie alla compensazione del Write_Offset del Drive;
5. **ciclo chiuso di qualità**: dopo la scrittura il disco viene verificato contro la Sorgente e scansionato (C1/C2/CU), e l'esito è archiviato con Drive, supporto e velocità;
6. scambio con le stamperie tramite **DDP 2.0** (decisione D6).

La specifica della v1 (`.kiro/specs/disccheck/requirements.md`) resta valida: i requisiti della v1 sono citati come "v1 Requirement N". La v1 non contiene funzioni di masterizzazione (v1 Requirement 24.1 e 25.5); la masterizzazione esce con la versione 2.0.0.

Hardware di riferimento (decisione D9, rivista il 2026-12-11): Lite-On OEM DH16AFSH (fw DS2M) tramite bridge USB ICY BOX IB-525-U3, per la scrittura, la verifica bit-perfect e la scansione di qualità. La verifica incrociata su un secondo Drive è facoltativa, se disponibile.

Restano fuori scope: scrittura di DVD e BD, CD dati e CD misti (Enhanced CD), decodifica di formati con perdita (MP3, AAC, Ogg Vorbis, Opus) e di formati senza perdita diversi da FLAC e WAV (ALAC, APE, WavPack, AIFF), conversioni implicite della Sorgente, masterizzazione su Linux/macOS, scrittura multisessione. La conversione esplicita da FLAC/WAV hi-res, a 48 kHz o mono a 16 bit / 44,1 kHz stereo è nel Requirement 21 (aggiunto il 2026-12-14; nel testo del 2026-12-11 era fuori scope).

## Glossary
- **Burner**: il nuovo progetto `DiscCheck.Burn` (orchestrazione della scrittura), che referenzia solo `DiscCheck.Core` e `DiscCheck.Scsi`.
- **Burn_Project**: il progetto di masterizzazione: elenco ordinato delle tracce con Sorgente, pause, indici, ISRC, MCN, CD-Text e flag.
- **Track_Layout**: la disposizione calcolata delle tracce sul disco in settori (frame da 1/75 s, 588 campioni stereo): pregap, indici, inizio di ogni traccia, lead-out.
- **PQ_Data**: i dati dei sottocanali P e Q che descrivono tracce, indici, ISRC, MCN e flag.
- **Cue_Sheet**: il cue sheet MMC (comando SEND CUE SHEET, 0x5D), voci da 8 byte che descrivono il layout SAO al Drive. Da non confondere con il file `.cue` della Sorgente.
- **CD_Text**: testi di disco e tracce (titolo, interprete, autore, compositore, arrangiatore, messaggio, codici) scritti nel lead-in in pacchetti da 18 byte con CRC.
- **ISRC**: International Standard Recording Code, 12 caratteri (paese 2 lettere, registrante 3 alfanumerici, anno 2 cifre, designazione 5 cifre).
- **MCN**: Media Catalog Number, codice UPC/EAN-13 del disco (13 cifre con cifra di controllo).
- **HTOA**: Hidden Track One Audio, audio nel pregap della traccia 1 (indice 0 oltre i 2 secondi minimi).
- **Red_Book_Validator**: funzione pura del Core che verifica la conformità del Burn_Project e del Track_Layout al Red Book e alla capacità del supporto.
- **Write_Capabilities**: capacità di scrittura del Drive lette con GET CONFIGURATION e MODE SENSE: SAO, Raw, Test_Write, protezione dal buffer underrun, velocità di scrittura.
- **Test_Write**: scrittura di prova (simulazione, laser spento) del Drive; nulla viene scritto sul supporto.
- **Write_Offset**: scostamento in campioni della scrittura del Drive; con il Read_Offset (v1 Requirement 15) compone il Combined_Offset.
- **Burn_Job**: un'esecuzione di masterizzazione: Burn_Project, Drive, supporto (Media_ID), velocità, esito, e collegamenti alla verifica e alla scansione successive.
- **Burn_Pipeline**: pipeline producer/consumer che decodifica la Sorgente e alimenta il Drive durante la scrittura.
- **DDP_Image**: immagine Disc Description Protocol 2.0 (file DDPID, DDPMS, PQDESCR, immagine audio, CD-Text opzionale, checksum MD5).
- **PMCD**: Pre-Master CD, CD-R masterizzato destinato alla stampa.
- **Disc_Image**: file temporaneo con il PCM dell'intero disco (dal pregap della traccia 1 alla fine dell'ultima traccia), Write_Offset già applicato, da cui il Burner legge durante la scrittura.
- **Calibration_Signal**: segnale audio deterministico generato dal Core (rumore pseudocasuale a basso livello con seme fisso) usato per la calibrazione del Write_Offset.

## Requirements

### Requirement 1: Ambito della v2 e rapporto con la v1

**User Story:** Come responsabile del progetto, voglio confini espliciti per la v2, così che la masterizzazione non comprometta le funzioni della v1.

#### Acceptance Criteria

1. THE DiscCheck SHALL implementare in v2 la masterizzazione di CD audio (CD-DA) su supporti CD-R e CD-RW in modalità SAO, senza esporre scritture in modalità Track-At-Once.
2. THE DiscCheck SHALL escludere dalla v2 la scrittura di DVD, BD, CD dati, CD misti e dischi multisessione, senza esporre nell'App comandi o opzioni per tali scritture.
3. THE DiscCheck SHALL mantenere invariati comportamento e risultati delle funzioni della v1 (verifica, scansione, archivio, confronto, degrado, export): ogni test esistente della v1 SHALL restare superato senza modifiche alle sue asserzioni, salvo modifiche approvate esplicitamente.
4. THE DiscCheck SHALL escludere ogni conversione implicita della Sorgente (frequenza di campionamento, profondità di bit, canali, dithering): una Sorgente non conforme SHALL essere rifiutata dal Red_Book_Validator, e potrà essere usata solo dopo una conversione esplicita secondo il Requirement 21.
   - Testo del 2026-12-11, sostituito il 2026-12-14: "THE DiscCheck SHALL escludere dalla v2 la conversione della Sorgente (frequenza di campionamento, profondità di bit, canali, dithering): una Sorgente non conforme SHALL essere rifiutata dal Red_Book_Validator."
5. WHEN viene pubblicata la prima release che espone all'utente la masterizzazione, THE DiscCheck SHALL avere versione 2.0.0 (commit con piè di pagina `Release-As: 2.0.0` letto da release-please).
6. WHILE la milestone B3 non è completata, THE App delle release pubblicate SHALL tenere nascosti la vista Masterizza e ogni comando di scrittura (v1 Requirement 24.1), abilitandoli solo nelle build di sviluppo con l'impostazione `burnPreview`.

### Requirement 2: Struttura della soluzione

**User Story:** Come sviluppatore, voglio che la masterizzazione segua l'architettura della v1, così che resti testabile e indipendente dall'hardware.

#### Acceptance Criteria

1. THE DiscCheck SHALL aggiungere il progetto `src/DiscCheck.Burn`, con riferimenti solo a `DiscCheck.Core` e `DiscCheck.Scsi`, referenziato da `DiscCheck.App`.
2. THE Burner SHALL eseguire ogni operazione sul Drive esclusivamente tramite `IScsiTransport` (v1 Requirement 1.6).
3. THE Core SHALL contenere come funzioni pure, senza accesso a file o hardware: il calcolo del Track_Layout, il Red_Book_Validator, la costruzione del Cue_Sheet, la codifica del CD_Text, la validazione di ISRC e MCN, l'applicazione del Write_Offset e il calcolo dello stato dei Burn_Job.
4. THE ViewModel della masterizzazione SHALL limitarsi all'orchestrazione e non contenere logica di layout, validazione o codifica (v1 Requirement 1.7).
5. THE App SHALL registrare i servizi di masterizzazione tramite dependency injection, senza istanziare implementazioni concrete nei ViewModel.

### Requirement 3: Capacità di scrittura del Drive

**User Story:** Come utente, voglio sapere prima di iniziare se il mio Drive e il supporto inserito permettono una masterizzazione professionale.

#### Acceptance Criteria

1. WHEN l'utente seleziona un Drive nella vista Masterizza, THE Burner SHALL leggere le Write_Capabilities con GET CONFIGURATION (feature 0x002E "CD Mastering": SAO, Raw, Test_Write, protezione dal buffer underrun) e MODE SENSE 0x2A (velocità di scrittura supportate).
2. IF il Drive non dichiara la scrittura SAO, THEN THE App SHALL indicare che il Drive non supporta la masterizzazione professionale e disabilitare il comando di masterizzazione per quel Drive.
3. WHEN è inserito un supporto, THE Burner SHALL leggere con READ DISC INFORMATION (0x51) lo stato del supporto (vuoto, scritto, riscrivibile) e con l'ATIP (v1 Requirement 5) Media_ID, produttore e capacità in settori.
4. IF il supporto non è vuoto e non è riscrivibile, THEN THE App SHALL indicare che il supporto non è scrivibile e disabilitare il comando di masterizzazione.
5. THE App SHALL mostrare per il Drive selezionato: supporto SAO, Test_Write, protezione dal buffer underrun, velocità di scrittura disponibili per il supporto inserito, Write_Offset (noto o "non determinato").

### Requirement 4: Burn_Project

**User Story:** Come utente, voglio comporre un progetto di masterizzazione dai miei file, con il pieno controllo di pause, indici e codici.

#### Acceptance Criteria

1. THE App SHALL creare un Burn_Project da: una cartella di file FLAC/WAV (ordine alfabetico, come la Sorgente della v1), un file `.cue` (comandi FILE, TRACK, INDEX, PREGAP, POSTGAP, ISRC, CATALOG, FLAGS, TITLE, PERFORMER, SONGWRITER), una DDP_Image (Requirement 14), oppure una selezione di file FLAC/WAV aggiunti uno per uno a un progetto vuoto (Requirement 20).
2. THE Burn_Project SHALL consentire per ogni traccia: pausa prima della traccia (indice 0) da 0 frame in su, indici da 2 a 99, ISRC, flag di pre-enfasi e di copia consentita, testi CD_Text.
3. THE Burn_Project SHALL consentire per il disco: MCN, testi CD_Text del disco, HTOA come audio della traccia 1 prima dell'indice 1.
4. THE Burn_Project SHALL trattare l'audio di tracce consecutive con pausa 0 come flusso continuo, senza inserire campioni tra le tracce (album gapless).
5. WHEN il confine tra due tracce non cade su un confine di frame (588 campioni), THE Core SHALL collocare l'inizio della traccia sul frame che contiene il primo campione della traccia senza alterare l'audio, e THE Red_Book_Validator SHALL segnalarlo come avviso con lo scostamento in campioni.
6. WHEN la lunghezza totale dell'audio non è multipla di 588 campioni, THE Core SHALL completare l'ultimo frame dell'ultima traccia con campioni di silenzio e indicarne il numero nel riepilogo del progetto.
7. THE App SHALL salvare e ricaricare un Burn_Project in un file JSON versionato, con percorsi della Sorgente e hash SHA-256 di ogni file; IF un file della Sorgente è cambiato rispetto all'hash salvato, THEN THE App SHALL indicarlo prima di consentire la masterizzazione.

### Requirement 5: Validazione Red Book

**User Story:** Come utente professionale, voglio che il progetto venga verificato prima di scrivere, così da non sprecare supporti né consegnare master non conformi.

#### Acceptance Criteria

1. THE Red_Book_Validator SHALL restituire un elenco di esiti, ciascuno con gravità (errore o avviso), traccia (se applicabile), regola violata e valore riscontrato.
2. THE Red_Book_Validator SHALL segnalare come errore: Sorgente diversa da 44.100 Hz, 16 bit, 2 canali PCM (con l'indicazione del formato riscontrato e, se il formato è convertibile, della conversione disponibile secondo il Requirement 21); più di 99 tracce; traccia più corta di 4 secondi (300 frame); pregap della traccia 1 inferiore a 2 secondi (150 frame); indici non crescenti o oltre 99; ISRC non conforme al formato; MCN di lunghezza diversa da 13 cifre o con cifra di controllo errata; durata totale del Track_Layout superiore alla capacità del supporto inserito letta dall'ATIP; CD_Text oltre la dimensione massima.
3. THE Red_Book_Validator SHALL segnalare come avviso: inizio traccia spostato per allineamento al frame (Requirement 4.5); ISRC ripetuti in tracce diverse; durata totale oltre 74 minuti; HTOA presente; pre-enfasi attiva.
4. IF il Red_Book_Validator restituisce almeno un errore, THEN THE App SHALL disabilitare Test_Write e masterizzazione e mostrare gli errori; THE App SHALL consentire di procedere con soli avvisi dopo una conferma dell'utente.
5. THE App SHALL escludere la sovrascrittura oltre la capacità del supporto (overburn), senza esporre alcuna opzione per abilitarla.
6. FOR ALL Burn_Project validi generati casualmente, il Track_Layout calcolato SHALL rispettare tutte le regole del criterio 2 (proprietà).

### Requirement 6: Comandi MMC di scrittura

**User Story:** Come sviluppatore, voglio i comandi di scrittura come metodi tipizzati e testati, come i comandi di lettura della v1.

#### Acceptance Criteria

1. THE Scsi_Layer SHALL implementare come metodi tipizzati: GET CONFIGURATION (0x46) con parsing delle feature di scrittura CD, MODE SELECT(10) (0x55) per la pagina 0x05 "Write Parameters", READ DISC INFORMATION (0x51), READ TRACK INFORMATION (0x52), SEND CUE SHEET (0x5D), WRITE(10) (0x2A), READ BUFFER CAPACITY (0x5C), SYNCHRONIZE CACHE (0x35), BLANK (0xA1), SET CD SPEED (0xBB) con velocità di scrittura, PREVENT ALLOW MEDIUM REMOVAL (0x1E).
2. THE Scsi_Layer SHALL dividere ogni WRITE(10) in modo che nessun comando superi `IScsiTransport.MaxTransferBytes` (ad esempio 27 settori da 2.352 byte sotto il limite di 64 KiB dei bridge USB).
3. THE Scsi_Layer SHALL fornire per ogni comando del criterio 1 almeno un test con Fake_Transport e Fixture e un test con risposta troncata o errore (v1 Requirement 3.9).
4. THE Scsi_Layer SHALL non inviare comandi di scrittura (WRITE, SEND CUE SHEET, BLANK, MODE SELECT pagina 0x05 con Test_Write disattivato) se non su richiesta esplicita del Burner durante un Burn_Job confermato dall'utente.

### Requirement 7: Cue_Sheet e layout SAO

**User Story:** Come utente, voglio che il disco scritto abbia esattamente il layout del progetto.

#### Acceptance Criteria

1. THE Core SHALL costruire il Cue_Sheet dal Track_Layout: voce di lead-in, voci per ogni indice di ogni traccia (CTL/ADR, numero traccia, indice, forma dati audio, tempo assoluto MSF), voci MCN e ISRC, voce di lead-out (traccia 0xAA).
2. THE Core SHALL codificare nei bit CTL di ogni traccia i flag di pre-enfasi e di copia consentita del Burn_Project.
3. WHEN la scrittura inizia, THE Burner SHALL impostare con MODE SELECT pagina 0x05: tipo di scrittura SAO, tipo di blocco dati audio grezzo 2.352 byte, Test_Write secondo la scelta dell'utente, protezione dal buffer underrun attiva se supportata.
4. THE Burner SHALL scrivere i dati dal primo LBA del Cue_Sheet (LBA -150, inizio del pregap della traccia 1, che con HTOA contiene audio e sposta l'indice 1 della traccia 1 oltre LBA 0) fino all'ultimo settore della traccia finale, senza salti di LBA.
5. FOR ALL Track_Layout validi, la TOC prevista dal Cue_Sheet (numero tracce, LBA di inizio, lead-out) SHALL coincidere con la TOC calcolata dal Track_Layout (proprietà), e dopo una scrittura reale SHALL coincidere con la TOC letta dal Disco con READ TOC (test hardware).

### Requirement 8: CD_Text

**User Story:** Come utente, voglio che lettori e software mostrino titoli e interpreti del mio disco.

#### Acceptance Criteria

1. THE Core SHALL codificare il CD_Text in pacchetti da 18 byte (tipo, traccia, numero di sequenza, blocco/carattere, 12 byte di testo, CRC-16) per i campi titolo, interprete, autore, compositore, arrangiatore, messaggio, codice UPC/EAN e ISRC, con codifica ISO 8859-1 in un blocco di lingua.
2. THE Core SHALL calcolare il CRC-16 di ogni pacchetto (polinomio CCITT, valore invertito) e il pacchetto di informazioni sulla dimensione del blocco.
3. IF un testo contiene caratteri non rappresentabili in ISO 8859-1, THEN THE Red_Book_Validator SHALL segnalarlo come errore indicando campo, traccia e carattere.
4. THE Burner SHALL scrivere il CD_Text nel lead-in con il metodo scelto dalla decisione D8.
5. FOR ALL insiemi di testi validi, la decodifica dei pacchetti generati SHALL restituire i testi originali (proprietà di andata e ritorno).

### Requirement 9: Scrittura

**User Story:** Come utente, voglio una masterizzazione affidabile, senza interruzioni del flusso dati e con un esito chiaro.

#### Acceptance Criteria

1. WHEN l'utente avvia la masterizzazione, THE App SHALL mostrare un riepilogo (Drive, supporto e produttore, velocità, numero di tracce, durata, Test_Write sì/no) e chiedere conferma; nessun comando di scrittura SHALL essere inviato prima della conferma.
2. WHILE un Burn_Job è in corso, THE Burner SHALL avere accesso esclusivo al Drive: cassetto bloccato (PREVENT ALLOW MEDIUM REMOVAL), nessun altro comando SCSI di DiscCheck sullo stesso Drive, sospensione e spegnimento dello schermo di Windows impediti.
3. WHEN l'utente conferma il Burn_Job, THE Burner SHALL preparare prima di ogni comando di scrittura una Disc_Image (PCM dell'intero disco con Write_Offset applicato) su disco locale e verificare che il suo audio coincida con la Sorgente decodificata (SHA-256 per traccia); durante la scrittura THE Burn_Pipeline SHALL leggere la Disc_Image su un thread separato e alimentare il Drive tramite un canale bounded, senza decodificare la Sorgente.
4. WHILE la scrittura è in corso, THE App SHALL mostrare almeno una volta al secondo: avanzamento in settori e percentuale, traccia corrente, velocità effettiva, riempimento del buffer del Drive (READ BUFFER CAPACITY).
5. WHEN tutti i dati sono stati inviati, THE Burner SHALL inviare SYNCHRONIZE CACHE e attendere la chiusura della sessione con un timeout configurabile, predefinito 300 secondi.
6. IF un comando di scrittura fallisce, THEN THE Burner SHALL interrompere il Burn_Job, registrare nel Log comando, LBA e Sense_Data, e mostrare un messaggio che indica che il supporto è da considerare inutilizzabile (CD-R) o da cancellare (CD-RW).
7. WHEN l'utente annulla dopo l'inizio della scrittura reale, THE App SHALL avvisare che il supporto diventerà inutilizzabile e chiedere conferma prima di interrompere.
8. WHERE il supporto è un CD-RW non vuoto, THE App SHALL proporre la cancellazione (BLANK rapida o completa) e chiedere conferma prima di eseguirla.
9. IF il Drive risponde a un WRITE con NOT READY, LONG WRITE IN PROGRESS (Sense 02/04/08), THEN THE Burner SHALL ripetere lo stesso WRITE dopo un'attesa crescente (da 10 a 200 ms) fino a un massimo configurabile, predefinito 30 secondi complessivi, senza considerarlo un errore.
10. IF la Disc_Image non coincide con la Sorgente decodificata o lo spazio libero non basta a contenerla, THEN THE App SHALL non avviare la scrittura e indicare la causa.

### Requirement 10: Test_Write

**User Story:** Come utente, voglio provare l'intera masterizzazione senza consumare un supporto.

#### Acceptance Criteria

1. WHERE il Drive dichiara Test_Write, THE App SHALL proporre la scrittura di prova come opzione del Burn_Job, attiva per impostazione predefinita al primo Burn_Job di ogni coppia Drive e produttore del supporto.
2. WHEN un Test_Write termina senza errori, THE App SHALL indicare l'esito e la velocità media, e verificare con READ DISC INFORMATION che il supporto sia ancora vuoto.
3. IF il supporto risulta scritto dopo un Test_Write, THEN THE App SHALL indicarlo come errore del Drive e registrarlo nel Log.

### Requirement 11: Write_Offset

**User Story:** Come utente professionale, voglio che il disco contenga esattamente i campioni della Sorgente nelle posizioni previste.

#### Acceptance Criteria

1. THE Repository SHALL salvare il Write_Offset di ogni Drive in campioni in `drives.write_offset` (valori interi tra -5000 e +5000, nullo se non determinato).
2. WHEN l'utente esegue la calibrazione, THE App SHALL masterizzare un Burn_Project di riferimento costruito dal Calibration_Signal, verificarlo con il Verifier usando il Read_Offset noto del Drive di lettura (v1 Requirement 15) e calcolare il Write_Offset come Combined_Offset rilevato meno Read_Offset.
3. IF il Read_Offset del Drive di lettura non è determinato, THEN THE App SHALL non avviare la calibrazione e indicare che serve prima il Read_Offset.
4. WHEN il Write_Offset è noto, THE Core SHALL spostare i dati inviati al Drive di -Write_Offset campioni, completando con silenzio i bordi, così che il disco risulti allineato alla Sorgente con offset 0.
5. FOR ALL Write_Offset in ±5000 campioni e flussi audio sintetici, scrittura simulata con offset seguita dalla compensazione SHALL restituire il flusso originale salvo i campioni di bordo esclusi (proprietà).

### Requirement 12: Verifica, scansione e archivio dopo la scrittura

**User Story:** Come utente, voglio sapere subito se il disco masterizzato è identico alla Sorgente e di buona qualità fisica.

#### Acceptance Criteria

1. WHEN un Burn_Job reale termina senza errori, THE App SHALL proporre (attive per impostazione predefinita) la verifica bit-perfect contro la Sorgente del Burn_Project (v1 Requirement 14) e la scansione di qualità (v1 Requirement 7 e 8), eseguite in sequenza; per la verifica THE App SHALL proporre per impostazione predefinita un Drive diverso da quello di scrittura, se collegato (decisione D9), e per la scansione il Drive con LiteOnScanner, se disponibile.
2. THE Repository SHALL salvare ogni Burn_Job con: Burn_Project (hash), Drive, Media_ID e produttore, velocità di scrittura, Test_Write sì/no, inizio, fine, esito, errore (se presente), identificativi della verifica e della scansione successive.
3. THE App SHALL mostrare per ogni Burn_Job un esito complessivo: "Pronto" solo se scrittura riuscita, verifica bit-perfect identica e Verdetto della scansione OK; "Da controllare" se il Verdetto è WARN; "Scartare" se la verifica non è identica o il Verdetto è KO.
4. THE Storico (v1 Requirement 17) SHALL elencare i Burn_Job con filtro per Drive, produttore del supporto e velocità.
5. WHEN esistono almeno 3 Burn_Job con scansione per la stessa coppia Drive e produttore del supporto, THE App SHALL indicare la velocità di scrittura con la media di C2 (e di C1, se misurato) più bassa tra quelle provate, come suggerimento non vincolante.

### Requirement 13: Sicurezza operativa

**User Story:** Come utente, voglio che una masterizzazione non possa partire per errore né danneggiare dati o Drive.

#### Acceptance Criteria

1. THE App SHALL inviare comandi di scrittura solo dopo la conferma esplicita del Requirement 9.1 e solo con privilegi di amministratore (v1 Requirement 26.7).
2. THE App SHALL impedire l'avvio di un Burn_Job se sullo stesso Drive è in corso una scansione, una verifica o un altro Burn_Job, e viceversa.
3. IF il Drive viene scollegato o il bridge USB va in errore durante la scrittura, THEN THE Burner SHALL terminare il Burn_Job con esito di errore, senza eccezioni non gestite, e indicare la causa.
4. THE Burner SHALL usare solo comandi MMC standard per la scrittura, senza comandi vendor.

### Requirement 14: DDP 2.0

**User Story:** Come utente professionale, voglio importare ed esportare immagini DDP, il formato richiesto dalle stamperie.

#### Acceptance Criteria

1. WHERE la decisione D6 è risolta con l'importazione, THE App SHALL creare un Burn_Project da una DDP_Image (DDPID, DDPMS, PQDESCR, immagine audio, CD-Text se presente) e verificarne i checksum MD5 prima dell'uso.
2. WHERE la decisione D6 è risolta con l'esportazione, THE App SHALL esportare un Burn_Project valido come DDP_Image con file di checksum MD5.
3. FOR ALL Burn_Project validi, esportazione DDP seguita da importazione SHALL restituire un Burn_Project con lo stesso Track_Layout, gli stessi PQ_Data, lo stesso CD_Text e audio identico (proprietà).
4. IF una DDP_Image ha checksum errati o file mancanti, THEN THE App SHALL rifiutarla indicando il file e il problema.

### Requirement 15: Vista Masterizza

**User Story:** Come utente, voglio una vista dedicata per preparare, provare e masterizzare un progetto.

#### Acceptance Criteria

1. THE App SHALL aggiungere la vista "Masterizza" con: selezione del Drive e stato del supporto (Requirement 3), editor del Burn_Project (Requirement 4), esiti della validazione (Requirement 5), opzioni di velocità e Test_Write, avanzamento (Requirement 9.4), esito e collegamenti a verifica e scansione (Requirement 12).
2. THE vista Masterizza SHALL usare colori e temi solo tramite i Design_Token `Das.*`, icone dal DAS_Icon_Set e, per l'eventuale grafico di velocità e buffer, solo `DasChartView` (v1 Requirement 35 e 38).
3. WHILE un Burn_Job è in corso, THE App SHALL impedire la chiusura della finestra senza conferma.

### Requirement 16: Database

**User Story:** Come sviluppatore, voglio che i dati della masterizzazione siano archiviati con le stesse regole della v1.

#### Acceptance Criteria

1. THE Migrator SHALL aggiungere con una nuova migrazione versionata: la colonna `drives.write_offset` e le tabelle `burn_jobs` e `burn_tracks` (layout effettivamente scritto: traccia, LBA, indici, ISRC).
2. WHEN il Database della v1 viene aperto dalla v2, THE Migrator SHALL applicare la migrazione senza perdita di dati esistenti.
3. THE Repository SHALL salvare e rileggere un Burn_Job con le sue tracce senza perdita di dati (test di andata e ritorno).

### Requirement 17: Strategia di test

**User Story:** Come sviluppatore, voglio provare la masterizzazione senza consumare supporti a ogni test.

#### Acceptance Criteria

1. THE DiscCheck SHALL coprire con property test FsCheck (almeno 100 iterazioni) Track_Layout, Cue_Sheet, CD_Text, Write_Offset e DDP (Requirement 5.6, 7.5, 8.5, 11.5, 14.3).
2. THE DiscCheck SHALL coprire la sequenza di comandi di un Burn_Job con Fake_Transport: ordine dei comandi, contenuto di MODE SELECT e SEND CUE SHEET, LBA e dimensione di ogni WRITE, gestione degli errori a ogni passo.
3. THE DiscCheck SHALL includere test hardware (`Category=Hardware`) di Test_Write sul Drive di riferimento, eseguibili con un supporto vuoto senza consumarlo.
4. THE DiscCheck SHALL eseguire i test hardware con scrittura reale solo se la variabile d'ambiente `DISCCHECK_HW_BURN` vale `1`, altrimenti SHALL saltarli con un messaggio che indica la variabile.

### Requirement 18: Decisioni aperte della v2

**User Story:** Come responsabile del progetto, voglio che le scelte aperte della v2 siano tracciate e risolte prima delle milestone che le richiedono.

#### Acceptance Criteria

1. THE registro delle decisioni SHALL contenere, con lo stesso formato di D1-D5: D6 (DDP 2.0), D7 (implementazione del layer di scrittura), D8 (metodo di scrittura del CD_Text), D9 (Drive di riferimento per la masterizzazione), D10 (implementazione della conversione della Sorgente).
2. WHEN inizia una milestone, THE DiscCheck SHALL avere nello stato "risolta" le decisioni bloccanti per quella milestone (Requirement 19); IF una decisione bloccante è "aperta", THEN THE DiscCheck SHALL non avviare la milestone.
3. WHERE la decisione D7 è risolta con il porting di codice da cdrdao, THE DiscCheck SHALL riportare nei file portati il file originale, il copyright, l'identificativo di licenza e l'indicazione delle modifiche, e documentarlo in `docs/licenses-porting.md` (come per QPxTool_Source, v1 Requirement 25.7).

### Requirement 19: Piano per milestone

**User Story:** Come responsabile del progetto, voglio la masterizzazione consegnata per milestone verificabili, dalla meno rischiosa alla più rischiosa.

#### Acceptance Criteria

1. WHEN viene dichiarata completata la milestone B1 (nessuna scrittura), THE DiscCheck SHALL soddisfare: progetto `DiscCheck.Burn` presente; Write_Capabilities e stato del supporto mostrati per il Drive di riferimento (Requirement 3); Burn_Project da cartella e da CUE, salvato e ricaricato (Requirement 4); Red_Book_Validator completo (Requirement 5); vista Masterizza con comando di masterizzazione non ancora disponibile. Decisione bloccante: nessuna.
2. WHEN viene dichiarata completata la milestone B2, THE DiscCheck SHALL soddisfare: comandi MMC del Requirement 6 con test; Cue_Sheet del Requirement 7; Test_Write completo sul Drive di riferimento con supporto ancora vuoto al termine (Requirement 10). Decisioni bloccanti: D7, D9.
3. WHEN viene dichiarata completata la milestone B3, THE DiscCheck SHALL soddisfare: masterizzazione reale di un Burn_Project senza ISRC, MCN e CD_Text (Requirement 9); TOC letta uguale alla TOC prevista; verifica e scansione automatiche e Burn_Job archiviato con esito complessivo (Requirement 12, 16); modifica dell'elenco delle tracce (Requirement 20). Decisioni bloccanti: nessuna nuova.
   - Testo del 2026-12-11, sostituito il 2026-12-14: identico, senza "modifica dell'elenco delle tracce (Requirement 20)".
4. WHEN viene dichiarata completata la milestone B4, THE DiscCheck SHALL soddisfare: calibrazione e compensazione del Write_Offset con verifica identica a offset 0 (Requirement 11); ISRC, MCN, flag, indici e HTOA scritti e riletti dal Disco.
5. WHEN viene dichiarata completata la milestone B5, THE DiscCheck SHALL soddisfare: CD_Text scritto e riletto dal Disco (Requirement 8). Decisione bloccante: D8.
6. WHEN viene dichiarata completata la milestone B6, THE DiscCheck SHALL soddisfare: DDP secondo la decisione D6 (Requirement 14); suggerimento di velocità (Requirement 12.5). Decisione bloccante: D6.
7. THE DiscCheck SHALL considerare completata una milestone solo se i test automatici relativi sono superati con 0 errori e i test hardware relativi sono superati sul Drive di riferimento (v1 Requirement 27.11), e non SHALL considerare completata una milestone Bk se una milestone Bn con n < k non è completata, salvo la milestone B7, che richiede solo il completamento di B3.
   - Testo del 2026-12-11, sostituito il 2026-12-14: identico, senza "salvo la milestone B7, che richiede solo il completamento di B3".
8. THE DiscCheck SHALL pubblicare la versione 2.0.0 al completamento della milestone B3, rendendo visibile la vista Masterizza (Requirement 1.5, 1.6); le milestone B4-B7 possono uscire come versioni 2.x successive.
   - Testo del 2026-12-11, sostituito il 2026-12-14: "B4-B6" al posto di "B4-B7".
9. WHEN viene dichiarata completata la milestone B7, THE DiscCheck SHALL soddisfare: conversione esplicita della Sorgente (Requirement 21) con property test e test a esempi superati; masterizzazione reale di un Burn_Project con almeno una traccia convertita da 24 bit / 96 kHz e verifica bit-perfect identica contro i file convertiti. Decisione bloccante: D10.

### Requirement 20: Modifica dell'elenco delle tracce

> Approvato il 2026-12-14. Milestone B3.

**User Story:** Come utente, voglio aggiungere, togliere e riordinare le tracce nella vista Masterizza, così da comporre il disco dai miei file senza rinominarli né scrivere un file `.cue`.

#### Acceptance Criteria

1. THE App SHALL consentire di creare un Burn_Project vuoto e di aggiungervi uno o più file FLAC/WAV, scelti con il selettore di file (selezione multipla) o trascinati nella vista; i file aggiunti SHALL essere inseriti dopo la traccia selezionata, o in coda se nessuna traccia è selezionata, nell'ordine alfabetico dei nomi.
2. WHEN vengono aggiunti dei file, THE App SHALL leggerne formato e durata e calcolarne lo SHA-256 (Requirement 4.7) senza bloccare l'interfaccia, e un file illeggibile o di estensione non supportata SHALL essere indicato senza essere aggiunto.
3. THE App SHALL consentire di togliere le tracce selezionate e di spostare una traccia in su, in giù o in una posizione qualsiasi (trascinamento), rinumerando le tracce.
4. WHEN una traccia diventa la traccia 1 e la sua pausa prima è inferiore a 150 frame, THE Core SHALL portarla a 150 frame e THE App SHALL indicarlo; ogni altro valore della traccia (pausa, indici, ISRC, flag, CD_Text) SHALL restare invariato dopo uno spostamento.
5. THE Core SHALL implementare inserimento, rimozione e spostamento come funzioni pure su `BurnProject`; dopo ogni modifica THE App SHALL rieseguire il Red_Book_Validator (Requirement 5).
6. FOR ALL Burn_Project e spostamenti validi, spostare una traccia dalla posizione i alla j e poi dalla j alla i SHALL restituire il progetto originale, salvo la pausa portata a 150 frame dal criterio 4; rimuovere una traccia SHALL lasciare invariate tutte le altre (proprietà).
7. WHILE il Burn_Project ha modifiche non salvate, THE App SHALL chiedere conferma prima di sostituirlo con un altro progetto o di chiudere la finestra.
8. WHILE un Burn_Job è in corso, THE App SHALL disabilitare ogni modifica del Burn_Project.

### Requirement 21: Conversione esplicita della Sorgente

> Approvato il 2026-12-14. Milestone B7. Decisione bloccante: D10 (risolta).

**User Story:** Come utente, voglio masterizzare anche album acquistati in alta risoluzione (per esempio 24 bit / 96 kHz), convertendoli in modo controllato e documentato in 16 bit / 44,1 kHz, senza dover usare un altro programma.

#### Acceptance Criteria

1. THE App SHALL proporre la conversione per i file FLAC/WAV PCM che il Red_Book_Validator segnala con RB-FMT e che hanno: frequenza di campionamento tra 32.000 e 192.000 Hz, profondità di 8, 16, 24 o 32 bit intera (o 32 bit in virgola mobile per il WAV), 1 o 2 canali. Ogni altro formato SHALL restare rifiutato senza proposta di conversione.
2. THE App SHALL eseguire una conversione solo su richiesta esplicita dell'utente, dopo aver mostrato per ogni file il formato di origine, le operazioni previste (ricampionamento, riduzione della profondità con dither, duplicazione del canale mono) e la cartella di destinazione; nessun file SHALL essere convertito implicitamente durante la creazione del progetto o la preparazione della Disc_Image (Requirement 1.4).
3. THE Burner SHALL scrivere ogni file convertito come WAV PCM 16 bit / 44.100 Hz / 2 canali in una cartella scelta dall'utente (predefinita: sottocartella `DiscCheck 16-44.1` accanto ai file di origine), senza modificare né sovrascrivere i file di origine; il Burn_Project SHALL usare il file convertito come Sorgente e registrare percorso e SHA-256 del file di origine, versione dell'algoritmo, parametri del dither e seme.
4. WHERE la frequenza di origine è diversa da 44.100 Hz, THE Core SHALL ricampionare con un filtro a banda limitata con: ondulazione in banda passante non superiore a ±0,01 dB fino a `min(20.000 Hz, 0,45 × f)`, attenuazione di almeno 100 dB sopra `min(22.050 Hz, f / 2)` (aliasing e immagini), fase lineare, nessun ritardo netto tra ingresso e uscita; f è la frequenza di origine.
   - Testo del 2026-12-14, corretto lo stesso giorno: "fino a 20.000 Hz" e "sopra 22.050 Hz", soglie impossibili da rispettare con f < 44.100 Hz (le immagini di un ingresso a 32 kHz cadono già sopra 16 kHz).
5. WHEN il risultato ha una precisione superiore a 16 bit (riduzione di profondità o ricampionamento), THE Core SHALL ridurlo a 16 bit con dither TPDF di ampiezza ±1 LSB, generato da un generatore pseudocasuale deterministico con seme registrato nel Burn_Project; nessun noise shaping in questa versione.
6. WHEN un file è già a 44.100 Hz e 16 bit ed è solo mono, THE Core SHALL duplicare il canale senza dither, così che ogni campione dell'uscita sia uguale al campione di origine.
7. IF la conversione produce campioni oltre il fondo scala (per esempio picchi tra un campione e l'altro dopo il ricampionamento), THEN THE Core SHALL limitarli al fondo scala e THE App SHALL indicare per ogni file il numero di campioni limitati come avviso, senza applicare variazioni di guadagno automatiche.
8. THE App SHALL mostrare l'avanzamento della conversione, consentirne l'annullamento (con rimozione dei file parziali) e verificare prima di iniziare lo spazio libero nella cartella di destinazione.
9. WHEN viene aperto un Burn_Project con file convertiti, THE App SHALL verificare gli SHA-256 sia dei file convertiti sia dei file di origine (Requirement 4.7), e IF un file convertito manca o è cambiato e il file di origine è invariato, THEN THE App SHALL proporre di ripetere la conversione con gli stessi parametri.
10. THE Core SHALL implementare ricampionamento, dither e gestione dei canali come funzioni pure; FOR ALL flussi PCM e parametri, la stessa conversione ripetuta con lo stesso seme SHALL produrre un'uscita identica bit per bit, e un ingresso già a 16 bit / 44.100 Hz stereo SHALL produrre un'uscita identica all'ingresso (proprietà).
11. FOR ALL ingressi di n campioni a frequenza f, l'uscita SHALL avere `round(n × 44.100 / f)` campioni (proprietà).
12. THE verifica bit-perfect dopo la scrittura (Requirement 12.1) SHALL confrontare il disco con i file convertiti, e il riepilogo del Burn_Job SHALL indicare quali tracce sono state convertite e da quale formato.
