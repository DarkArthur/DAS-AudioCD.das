# Registro delle decisioni

Ogni decisione riporta: identificativo, opzioni considerate, stato (`aperta` o `risolta`), opzione scelta, data di risoluzione (AAAA-MM-GG) e motivazione (almeno una frase).
Per le decisioni `aperta`, opzione scelta, data e motivazione sono `—` fino alla risoluzione.

| ID | Oggetto | Stato | Bloccante per |
|----|---------|-------|---------------|
| D1 | Decoder FLAC | risolta (a, 2026-11-27) | Nessuno (era bloccante per M5, Req. 25.2, 25.6) |
| D2 | Licenza del porting di QPxTool_Source | risolta (a, 2026-11-27; prima b) | Nessuno. Progetto distribuito con licenza GPL-2.0-or-later (Req. 25.7, 25.8) |
| D3 | Nome definitivo dell'applicativo | aperta | Primo rilascio (Req. 25.4) |
| D4 | Masterizzazione integrata in v2 | risolta (a, 2026-12-11) | Nessuno. Requisiti v2 in `.kiro/specs/disccheck-burn/` (la v1 resta senza masterizzazione, Req. 25.5) |
| D5 | Licenza degli asset di DAS_Design | risolta (b, 2026-11-27) | Nessuno. Titolare confermato: DarkArthur DAS (Req. 36.3, 36.4) |
| D6 | Formato DDP 2.0 | risolta (a, 2026-12-11) | Nessuno (era bloccante per B6, v2 Req. 14) |
| D7 | Implementazione del layer di scrittura | risolta (a, 2026-12-11) | Nessuno (era bloccante per B2, v2 Req. 6, 18.3) |
| D8 | Metodo di scrittura del CD-Text | risolta (a, 2026-12-11) | Nessuno (era bloccante per B5, v2 Req. 8.4); da riaprire se B1 mostra che il Drive di riferimento non lo supporta |
| D9 | Drive di riferimento per la masterizzazione | risolta (c, 2026-12-11) | Nessuno (era bloccante per B2, v2 Req. 19.2) |
| D10 | Implementazione della conversione della Sorgente | risolta (a, 2026-12-14) | Nessuno (era bloccante per B7, v2 Req. 21) |

## D1 - Decoder FLAC

- **Opzioni**:
  - (a) `CUETools.Codecs.FLAKE` (LGPL)
  - (b) `flac.exe` esterno
- **Stato**: risolta
- **Opzione scelta**: (a) `CUETools.Codecs.FLAKE` (LGPL)
- **Data di risoluzione**: 2026-11-27
- **Motivazione**: libreria .NET integrata, nessun eseguibile esterno da distribuire e da individuare a runtime. L'accesso resta isolato dietro `IFlacDecoder` nel Core, quindi la scelta è sostituibile senza modificare il Verifier.
- **Note**: l'accesso al decoder avviene solo tramite `IFlacDecoder` nel Core (Req. 25.9), quindi la scelta è sostituibile senza modificare il Verifier. Conformità LGPL: la libreria è usata come assembly separato e collegato dinamicamente (non incorporato nel Core), ogni distribuzione include il testo della LGPL e l'indicazione della libreria e della sua licenza, così che l'utente possa sostituirla con una versione modificata.

## D2 - Licenza del porting di QPxTool_Source

- **Opzioni**:
  - (a) Distribuzione del porting con licenza GPL-2.0 (obbligatoria in caso di distribuzione)
  - (b) Uso personale, senza distribuzione
- **Stato**: risolta
- **Opzione scelta**: (a) Distribuzione con licenza GPL-2.0 (sostituisce la scelta (b) presa in precedenza lo stesso giorno)
- **Data di risoluzione**: 2026-11-27
- **Motivazione**: il repository diventa pubblico e l'app viene distribuita (installer e zip delle release), quindi il porting è distribuito. Il progetto intero è rilasciato con licenza GPL-2.0-or-later, compatibile con la licenza "GPL v2 or later" di QPxTool. Il testo della GPL-2.0 è nel file `LICENSE` ed è incluso nell'installer e nello zip; i file portati mantengono l'intestazione originale (Req. 25.7, 25.8). Il titolare del copyright del progetto è "DarkArthur DAS".
- **Note**: se risolta con (a), ogni distribuzione include il testo completo della GPL-2.0 (Req. 25.8) e ogni file portato riporta l'intestazione richiesta dal Req. 25.7.

## D3 - Nome definitivo dell'applicativo

- **Opzioni**:
  - (a) Mantenere "DiscCheck" (nome di lavoro)
  - (b) Adottare un altro nome (da definire)
- **Stato**: aperta
- **Opzione scelta**: —
- **Data di risoluzione**: —
- **Motivazione**: —
- **Note**: il nome è mostrato accanto al DAS_Logo (Req. 32.2).

## D4 - Masterizzazione integrata in v2

- **Opzioni**:
  - (a) Sì
  - (b) No
- **Stato**: risolta
- **Opzione scelta**: (a) Sì
- **Data di risoluzione**: 2026-12-11
- **Motivazione**: la v1 fornisce già verifica bit-perfect, scansione C1/C2/CU e archivio; integrare la masterizzazione chiude il ciclo masterizza → verifica → scansiona → archivia in un solo strumento, che è il controllo richiesto per un Pre-Master CD.
- **Note**: la v1 resta senza funzioni di masterizzazione (Req. 25.5): la masterizzazione esce con la versione 2.0.0, al completamento della milestone B3. Requisiti in `.kiro/specs/disccheck-burn/requirements.md` (citati come "v2 Req. N").

## D5 - Licenza degli asset di DAS_Design

- **Opzioni** (Req. 36.2):
  - (a) Stessa licenza del progetto per codice e asset
  - (b) Licenza del progetto per il codice e CC-BY 4.0 per gli asset grafici (logo, icone)
  - (c) CC0 1.0 per gli asset grafici
- **Stato**: risolta
- **Opzione scelta**: (b) Licenza del progetto per il codice e CC-BY 4.0 per gli asset grafici (logo, icone)
- **Data di risoluzione**: 2026-11-27
- **Motivazione**: il codice resta sotto la licenza del progetto, mentre logo e icone possono essere riusati con l'obbligo di attribuzione al titolare, che tutela la paternità dell'identità grafica senza vincolare il codice.
- **Note**: `LICENSE-ASSETS.md` riporta licenza CC-BY 4.0, anno e titolare. Titolare confermato il 2026-11-27: DarkArthur DAS. L'attribuzione (Req. 36.6) è fornita da `AssetAttribution.CurrentText` e compare nella finestra Informazioni e nel report HTML. Il sorgente di DAS_Design è pubblico nel repository del progetto; non è pubblicato come pacchetto NuGet (Req. 36.3). Il font Inter resta sotto SIL OFL 1.1 indipendentemente da D5 (Req. 36.5).

## D6 - Formato DDP 2.0

- **Opzioni** (v2 Req. 14):
  - (a) Importazione ed esportazione di DDP_Image
  - (b) Solo esportazione
  - (c) Fuori scope della v2
- **Stato**: risolta
- **Opzione scelta**: (a) Importazione ed esportazione di DDP_Image
- **Data di risoluzione**: 2026-12-11
- **Motivazione**: il DDP è il formato con cui gli studi di mastering consegnano il master e con cui le stamperie lo ricevono: importarlo permette di masterizzare un PMCD esattamente dal master approvato (PQ, ISRC, CD-Text inclusi), esportarlo permette di consegnare un master verificato senza passare da un CD-R.
- **Note**: bloccante per la milestone B6. Prima di risolvere va verificato l'accesso alla specifica DDP 2.00 (pubblicata da DCA) e le condizioni d'uso.

## D7 - Implementazione del layer di scrittura

- **Opzioni** (v2 Req. 6, 18.3):
  - (a) Implementazione originale dallo standard MMC (T10 MMC-6)
  - (b) Porting parziale da cdrdao (GPL-2.0-or-later), con intestazioni e `docs/licenses-porting.md`
- **Stato**: risolta
- **Opzione scelta**: (a) Implementazione originale dallo standard MMC (T10 MMC-6)
- **Data di risoluzione**: 2026-12-11
- **Motivazione**: il layer di scrittura segue le stesse regole della v1 (errori come valori, solo `IScsiTransport`, comandi tipizzati con fixture e test con Fake_Transport), che un porting da C++ renderebbe più difficili da rispettare. cdrdao resta il riferimento per il comportamento reale dei Drive (sequenza dei comandi, attese, eccezioni di firmware), consultato senza copiarne il codice.
- **Note**: bloccante per la milestone B2. La licenza di cdrdao è compatibile con quella del progetto (GPL-2.0-or-later); in entrambi i casi tutto l'hardware passa da `IScsiTransport`.

## D8 - Metodo di scrittura del CD-Text

- **Opzioni** (v2 Req. 8.4):
  - (a) SAO con CD-Text passato al Drive per il lead-in (sottocanale R-W)
  - (b) Raw DAO-96 con sottocanali generati dall'host
- **Stato**: risolta
- **Opzione scelta**: (a) SAO con CD-Text passato al Drive per il lead-in (sottocanale R-W)
- **Data di risoluzione**: 2026-12-11
- **Motivazione**: in SAO è il Drive a generare i sottocanali P e Q secondo lo standard a partire dal Cue_Sheet: è il metodo più affidabile e più supportato, e riduce il rischio di sottocanali errati generati dall'host. Il Raw DAO-96 resta l'alternativa solo se le Write_Capabilities del Drive di riferimento (lette in B1) non supportano il CD-Text in SAO; in quel caso la decisione va riaperta.
- **Note**: bloccante per la milestone B5. La scelta dipende dal supporto effettivo dei Drive di riferimento (D9), da verificare con le Write_Capabilities in B1.
- **Verifica B1 (2026-12-11)**: il DH16AFSH (fw DS2M) dichiara SAO con sottocanale R-W (feature 0x002E, byte 4 = 0x7F), quindi l'opzione (a) è confermata almeno su quel Drive. Manca la verifica sull'iHAS124 (`docs/risks.md`, R4).

## D9 - Drive di riferimento per la masterizzazione

- **Opzioni** (v2 Req. 19.2):
  - (a) Lite-On iHAS124 tramite ICY BOX IB-525-U3
  - (b) Lite-On OEM DH16AFSH (fw DS2M) tramite ICY BOX IB-525-U3
  - (c) Entrambi
- **Stato**: risolta
- **Opzione scelta**: (b) Lite-On OEM DH16AFSH (fw DS2M) per la scrittura e per la verifica bit-perfect dopo la scrittura. Rivista il 2026-12-11: la scelta iniziale era (c), con l'iHAS124 in scrittura e il DH16AFSH in verifica.
- **Data di risoluzione**: 2026-12-11 (revisione dello stesso giorno)
- **Motivo della revisione**: il masterizzatore in uso è il DH16AFSH su K:, mentre l'iHAS124 non è disponibile. Le capacità lette in B1 (`docs/risks.md`, R4) coprono tutto ciò che serve: SAO con R-W, Test_Write, BUF, scrittura a 32x/24x/16x. La verifica avviene sullo stesso Drive che ha scritto ed è meno rigorosa di una verifica incrociata (un Drive tende a leggere bene i propri dischi). Se un secondo Drive diventa disponibile, la verifica incrociata resta un'opzione. La scansione di qualità usa lo scanner disponibile sul DH16AFSH: oggi StandardC2Scanner, cioè solo C2. C1 e CU richiedono i comandi vendor Lite-On (R1).
- **Motivazione originale (c)**: la verifica su un Drive diverso da quello che ha scritto è la prassi più rigorosa (un Drive tende a leggere bene i propri dischi), e l'iHAS124 è l'unico dei due con misura di C1 e CU tramite comandi vendor. I test hardware di scrittura (B2-B5) usano l'iHAS124; quelli di verifica incrociata usano il DH16AFSH.
- **Note**: bloccante per la milestone B2. Il DH16AFSH ha già richiesto un adattamento in lettura (fallback READ CD 0x12 → 0x14, v1.3.2); i bridge USB limitano ogni comando a 64 KiB (v2 Req. 6.2).

## D10 - Implementazione della conversione della Sorgente

- **Opzioni** (v2 Req. 21):
  - (a) Implementazione originale in C# nel Core (ricampionatore polifase con filtro FIR a fase lineare, dither TPDF), funzioni pure senza dipendenze
  - (b) libsoxr (LGPL-2.1-or-later) tramite P/Invoke, con la DLL nativa distribuita accanto all'app, come per `CUETools.Codecs.FLAKE` (D1)
  - (c) Resampler di Windows Media Foundation
- **Stato**: risolta
- **Opzione scelta**: (a) Implementazione originale in C# nel Core
- **Data di risoluzione**: 2026-12-14
- **Motivazione**: è l'unica opzione che mantiene la conversione come funzione pura del Core (Req. 2.3, 21.10), deterministica tra macchine e versioni di Windows e coperta da property test, al costo di dimostrare le soglie del Req. 21.4 con test sulla risposta del filtro. (b) ha qualità di riferimento, ma aggiunge una DLL nativa x64 da compilare o procurare, la conformità LGPL e un confine non puro. (c) dipende dalla versione di Windows, non garantisce un'uscita identica bit per bit e non documenta le caratteristiche del filtro.
- **Note**: era bloccante per la milestone B7. Il filtro e le sue soglie (Req. 21.4) si verificano sulla risposta calcolata con test a esempi; se un test non raggiunge le soglie con un numero di coefficienti compatibile con i tempi di conversione, la decisione va riaperta valutando (b).
