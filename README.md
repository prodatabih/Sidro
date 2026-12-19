# Sidro v3

Lični sistem jednog korisnika za hvatanje obaveza bez trenja: brzi unos prečicom za dvije sekunde, mailovi i PDF-ovi prevlačenjem bez prekucavanja, trenutna pretraga kroz tekst i skenirane priloge — potpuno lokalno na tvom laptopu (`Standalone` mod), bez vanjskih servisa i pretplata.

Specifikacija: [docs/Sidro_v3_specifikacija.md](docs/Sidro_v3_specifikacija.md)

## Trenutni status (Faze 1–4 završene)

- **Faza 1 — Jezgro (`Sidro.Core`, `Sidro.Data`, `Sidro.Api`):** SQLite + WAL + FTS5 (`unicode61 remove_diacritics 2` + `đ → d` normalizacija + BM25 rangiranje), deterministički UUIDv5 identitet mailova i PDF-ova, pravila privatnosti, lokalna autentifikacija na svim rutama.
- **Faza 2 — `Sidro.Tray` (Windows WPF):** hostuje lokalni API na `127.0.0.1:5180` u istom procesu, DPAPI zaštita lokalnog ključa, globalna prečica `Ctrl+Alt+Space`, brzi unos (560 × 72 px), lebdeća Drop-zona i otvaranje Web UI-ja jednim klikom bez lozinke.
- **Faza 3 — Unos mailova, PDF-ova i OCR:** Outlook Classic OLE prevlačenje iz memorije (`.msg`, jedan ili više mailova odjednom), Novi Outlook / disk prevlačenje (`.eml`, `.msg`, `.pdf`), nadzirani folder (`Dokumenti\Sidro Inbox`), pozadinsko izvlačenje teksta (PdfPig) i lokalni OCR (Tesseract `bos`, `hrv`, `srp_latn`, `eng`) za skenirane PDF-ove.
- **Faza 4 — `sidro-web` (React + TypeScript):** pregled stavki, brzi unos sa živim prikazom tokena, FTS5 pretraga sa isječcima, detalj stavke sa prilozima i pod-zadacima, lista neuspjelih unosa/OCR-a i postavke kategorija, statusa i pravila privatnosti.

## Pokretanje na Windowsu (bez instalacije alata)

1. Preuzmi **`Sidro-v3-win-x64.zip`** sa stranice **Releases** (`v3-latest`).
2. Raspakuj ZIP u željeni folder (npr. `C:\Sidro`).
3. Pokreni **`Sidro.Tray.exe`**.

Sidro se pojavljuje u donjem desnom uglu (system tray) i prikazuje malu **Sidro · Spusti** zonu:
- **`Ctrl+Alt+Space`** — brzi unos bilo gdje u Windowsu (`Enter` snima, `Esc` zatvara).
- **Prevuci mail iz Outlooka ili PDF** na **Sidro · Spusti** zonu (drži `Shift` za privatni unos).
- **Dvoklik na ikonu ili Drop-zonu** — otvara puni Sidro interfejs u browseru bez kucanja lozinke.
- **Desni klik na Drop-zonu ili tray ikonu → Izlaz iz Sidra** — potpuno gasi aplikaciju.
- **Nadzirani folder** (`Dokumenti\Sidro Inbox`) — svaki `.eml`, `.msg` ili `.pdf` snimljen u taj folder automatski ulazi u Sidro.

### Gmail / Outlook Web jednim klikom (`sidro-ext`)

Ekstenzija je već uključena u raspakovanom folderu (`C:\Sidro\sidro-ext`):
1. U Chrome-u otvori `chrome://extensions` (ili u Edge-u `edge://extensions`) i uključi **Developer mode**.
2. Klikni **Load unpacked** i izaberi folder **`C:\Sidro\sidro-ext`**.
3. U Sidru otvori **Postavke → Generiši ključ ekstenzije → Kopiraj**, klikni Sidro ikonu u browseru i zalijepi ključ (jednokratno).
4. Od tada u bilo kojem otvorenom Gmail mailu klikni Sidro ikonu (ili **`Alt+Shift+S`**) i mail sa prilozima odmah ulazi u Sidro.

## Tokeni u brzom unosu

| Token | Značenje | Primjer |
| --- | --- | --- |
| `#naziv` | postojeća kategorija (nepoznata ostaje u tekstu) | `#računi` |
| `@rok` | `@danas`, `@sutra`, dan u sedmici ili `@YYYY-MM-DD`, opcionalno `HH:mm` | `@petak 14:00` |
| `!1` `!2` `!3` | prioritet (visok, normalan, nizak) | `!1` |
| `!p` | privatna stavka (blokirana za AI) | `!p` |
| `!sef` | rezervisano za Sef (Faza 6) | `!sef` |

## Ručna kompilacija i testovi

```bash
# 1. Build Web UI-ja
cd src/sidro-web
npm ci && npm run build

# 2. Pokretanje testova
cd ../..
dotnet test tests/Sidro.Tests/Sidro.Tests.csproj

# 3. Pokretanje samostalnog API-ja + Web UI-ja (Linux / Windows dev)
dotnet run --project src/Sidro.Api/Sidro.Api.csproj
```
