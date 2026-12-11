# Fixtures SCSI

File `.bin`: payload di dati (senza CDB) restituiti da `FakeScsiTransport.WhenFixture`.

## Fixture Lite-On (`liteon-*.bin`)

**Sintetiche: non catturate da hardware.** Costruite a mano dai layout in `docs/liteon-cdb.md` (task 13.6). Rappresentano risposte plausibili, non tracce reali di un drive. Vanno sostituite o affiancate da catture reali quando il rischio R1 (`docs/risks.md`) sarà verificato su hardware.

| File | Comando | Dimensione | Contenuto |
|------|---------|-----------:|-----------|
| `liteon-init-old-a.bin` … `-e.bin` | init Vecchio `DF A3` / `DF A0` (A-E) | 256 | zeri (contenuto non usato) |
| `liteon-probe-new.bin` | probe Nuovo `F3 0E` | 16 | zeri (conta solo l'esito) |
| `liteon-block-new.bin` | poll Nuovo `F3 0E` | 16 | M:S:F = 00:02:00 (offset 1-3), BLER = 300 (4-5), E22 = 7 (6-7) |
| `liteon-old-read.bin` | `DF 82 09` | 256 | zeri |
| `liteon-old-getdata.bin` | `DF 82 05` | 256 | BLER = 0x0123 (0-1), E22 = 0x0045 (2-3), E32 = 9 (4) |
| `liteon-old-interval-reset.bin` | `DF 97` | 256 | zeri |
| `liteon-old-end.bin` | `DF A3 01` | 256 | zeri |

Il SEEK e il SET CD SPEED non trasferiscono dati e non hanno fixture.

## Fixture di scrittura (v2, B1)

**Sintetiche: non catturate da hardware.** Costruite a mano dalle tabelle MMC-6 (feature 0x002E, READ DISC INFORMATION, READ TRACK INFORMATION, READ BUFFER CAPACITY, pagine 0x05 e 0x2A, ATIP). Le catture reali del task 1.3 (`WriteCapabilitiesHardwareTests` con `DISCCHECK_HW_CAPTURE_DIR`) le affiancheranno. Le varianti troncate sono ricavate nei test tagliando questi file.

| File | Comando | Dimensione | Contenuto |
|------|---------|-----------:|-----------|
| `get-configuration-cd-mastering.bin` | `46 02 00 2E` | 16 | header + feature 0x002E corrente: BUF, SAO, Test_Write, CD-RW, R-W (byte 4 = 0x67), cue sheet massimo 4.096 byte |
| `read-disc-information-blank.bin` | `51` | 34 | CD-R vuoto: stato 0, lead-in 97:26:66, ultimo lead-out possibile 79:59:74 |
| `read-disc-information-complete-rw.bin` | `51` | 34 | CD-RW completo (erasable, stato 2), 9 tracce, lead-out FF:FF:FF |
| `read-track-information.bin` | `52 01 … FF` | 36 | traccia 1 vuota, NWA valido = 0, 359.849 blocchi liberi |
| `read-buffer-capacity.bin` | `5C` | 12 | buffer 2 MiB, liberi 0x1F0000 byte |
| `mode-sense-05.bin` | `5A 08 05` | 60 | header 8 + pagina 0x05 (lunghezza 0x32): BUFE, Write_Type SAO, traccia audio |
| `mode-sense-2a-write.bin` | `5A 08 2A` (512) | 56 | pagina 0x2A con scrittura CD-R/CD-RW/test e 4 descrittori di velocità (8.467, 5.645, 4.234, 2.822 kB/s) |
| `read-atip-blank-cdr.bin` | `43 … 04` | 28 | ATIP di CD-R 80 minuti: lead-in 97:26:66, lead-out 79:59:74, disc type CD-R |

## Catture reali del DH16AFSH (`dh16afsh-*.bin`)

**Reali**: risposte dell'ATAPI DVD A DH16AFSH, fw DS2M, attraverso il bridge USB ICY BOX, con un CD-R finalizzato inserito. Le ha salvate `WriteCapabilitiesHardwareTests` il 2026-12-11 (`docs/risks.md`, R4) e le usa `Dh16afshCaptureTests`.

| File | Comando | Dimensione |
|------|---------|-----------:|
| `dh16afsh-get-configuration-002e.bin` | `46 02 00 2E` | 16 |
| `dh16afsh-get-configuration-all.bin` | `46 00 00 00` | 352 |
| `dh16afsh-mode-sense-05.bin` | `5A 08 05` | 60 |
| `dh16afsh-mode-sense-2a.bin` | `5A 08 2A` (512) | 80 |
| `dh16afsh-read-atip.bin` | `43 … 04` | 28 |
| `dh16afsh-read-buffer-capacity.bin` | `5C` | 12 |
| `dh16afsh-read-disc-information.bin` | `51` | 34 |

Seconda cattura dello stesso giorno con un **CD-R vuoto** (`dh16afsh-blank-*.bin`). ATIP e READ BUFFER CAPACITY sono identici alla prima cattura e non sono duplicati.

| File | Comando | Dimensione |
|------|---------|-----------:|
| `dh16afsh-blank-get-configuration-002e.bin` | `46 02 00 2E` | 16 |
| `dh16afsh-blank-get-configuration-all.bin` | `46 00 00 00` | 352 |
| `dh16afsh-blank-mode-sense-05.bin` | `5A 08 05` | 60 |
| `dh16afsh-blank-mode-sense-2a.bin` | `5A 08 2A` (512) | 80 |
| `dh16afsh-blank-read-disc-information.bin` | `51` | 34 |
| `dh16afsh-blank-read-track-information.bin` | `52 01 … FF` | 36 |

Le catture `dh16afsh-blank-*` sono anche lo stato iniziale di `FakeBurner` (`tests/DiscCheck.Scsi.Tests`), il masterizzatore simulato dei test di `BurnSession` e del `BurnViewModel` (linkato in `DiscCheck.App.Tests`). Le risposte ai comandi di scrittura (MODE SELECT, SEND CUE SHEET, WRITE, SYNCHRONIZE CACHE) sono simulate, non catturate.
