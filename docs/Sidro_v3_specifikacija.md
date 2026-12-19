# Sidro v3 — prerađena specifikacija

Dec 17, 2026 · @Zikret Dedic

## Ključne odluke

Sidro v3 je u potpunosti vlastito rješenje: brzi unos, mailovi, pretraga, Sef, sinhronizacija i AI sloj su dijelovi jedne aplikacije. Ovaj dokument zamjenjuje tri dokumenta verzije 2 (Arhitektura, Funkcionalna i Tehnička specifikacija) i jedini je važeći.

| Oblast | Odluka | Razlog |
| --- | --- | --- |
| Zavisnosti | Nijedna vanjska aplikacija ni cloud servis nisu obavezni. Koriste se samo open-source biblioteke ugrađene u Sidro. | Vlastito rješenje, bez pretplata i tuđih naloga. |
| Baza | SQLite na svakom čvoru, uključujući server. PostgreSQL se ne koristi. | Jedan korisnik: jedna šema, jedne migracije i identična pretraga svuda. |
| Modovi rada | `Standalone` (samo laptop) i `Synced` (laptop + vlastiti server + mobitel). | Tri moda iz v2 svode se na pitanje “ima li servera”. |
| Sinhronizacija | Kursor je serverski redni broj promjene, ne sat uređaja. Konflikt rješava server, a gubitnička verzija ostaje u dnevniku konflikata. | Vremenski kursor gubi zapise kad uređaj kasni sa slanjem ili mu sat odstupa. |
| ID prevučenog maila | Deterministički UUIDv5 iz `Message-ID`. | Isti mail prevučen na dva uređaja postaje isti zapis, bez sudara. |
| Gmail | Ekstenzija preuzima sirovu poruku (`.eml`) i šalje je u isti ingest kao Outlook. Gmail API se ne koristi. | Jedan put obrade, pravi `Message-ID`, prilozi uključeni, bez OAuth-a. |
| Skenirani PDF | Lokalni OCR (Tesseract) kad PDF nema tekstualni sloj. | Skenirani računi inače ne bi bili pretraživi. |
| Sef | Poseban fajl baze, jedan ključ Sefa omotan master lozinkom, ključ za oporavak, enkriptovani i naslovi. | Brzo otključavanje, provjera lozinke, promjena lozinke bez ponovne enkripcije, stvarna izolacija. |
| AI | AI samo predlaže, korisnik potvrđuje. Uz MCP postoji i opcionalna automatska trijaža u backendu. | MCP klijent sam ne reaguje na prevučeni mail; mailovi su tuđi tekst kojem se ne vjeruje. |
| Vidljivost za AI | Odluka `ai_access` na svakoj stavci, postavljena pravilima u trenutku unosa. | Osjetljiv mail ne smije biti vidljiv prije nego što dobije kategoriju. |
| Autentifikacija | Svaki API zahtijeva ključ ili prijavu, i lokalno. | U v2 je bio zaštićen samo MCP. |
| Rokovi | Rok je lokalni datum (`due_on`) sa opcionalnim vremenom, ne UTC trenutak. | “Petak” mora ostati petak u svakoj vremenskoj zoni. |
| Platforma | .NET 10 LTS umjesto .NET 8. | Podrška za .NET 8 istekla je u novembru 2026. |

## Cilj, opseg i principi

Sidro je lični sistem jednog korisnika za hvatanje obaveza: unos za dvije sekunde, mail ili PDF prevučen bez prekucavanja, trenutna pretraga, Sef za tajne i AI pomoć kojoj korisnik odobrava svaki prijedlog.

### U opsegu

1. Brzi unos globalnom prečicom na laptopu i kroz PWA na mobitelu.
2. Unos mailova i PDF-ova prevlačenjem iz Outlook Classic-a, novog Outlooka, Thunderbirda, Gmaila i sa diska, te kroz nadzirani folder.
3. Pretraga kroz bilješke, zadatke, mailove i tekst priloga, uključujući skenirane PDF-ove.
4. Sef za lozinke, PIN-ove i kartice sa enkripcijom na uređaju.
5. Sinhronizacija između laptopa, vlastitog servera i mobitela, uz rad bez mreže.
6. Korisnički definisane kategorije, statusi i pravila privatnosti prema AI-ju.
7. MCP server za AI klijente i opcionalna automatska trijaža.
8. Backup, vraćanje podataka i izvoz u otvorenim formatima.

### Van opsega

- Slanje i odgovaranje na mailove, te sinhronizacija cijelog sandučeta. Sidro prima samo ono što korisnik prevuče.
- Višekorisnički rad i dijeljenje.
- Kalendarski i Gantt prikazi, WYSIWYG editor.
- Automatsko popunjavanje lozinki u browseru.

### Principi

- **Laptop je potpun sam za sebe.** Sve radi bez servera i bez interneta; server samo povezuje uređaje.
- **Jedan put obrade.** Svaki mail, bez obzira na izvor, postaje `.eml` ili `.msg` fajl i prolazi isti ingest.
- **Ništa se ne gubi tiho.** Konflikt, odbijen unos ili neuspjela obrada ostavljaju vidljiv trag koji korisnik može pregledati.
- **Zatvoreno po defaultu.** Bez ključa nema pristupa API-ju, bez dozvole stavka nije vidljiva AI-ju, bez potvrde AI ne mijenja podatke.
- **Sef je druga zona.** Poseban fajl, poseban projekat u kodu, posebna lozinka; AI sloj nema ni referencu na njega.
- **Standardna kriptografija.** Koriste se samo provjereni algoritmi iz platformskih biblioteka; nijedan algoritam se ne piše ručno.

## Arhitektura

Sistem ima tri vrste čvorova, a svaki drži svoju kopiju podataka. Laptop i server pokreću isti .NET kod nad SQLite bazom; mobitel je PWA sa IndexedDB kopijom.

```mermaid
flowchart TB
    subgraph LAPTOP["Laptop (Windows): Sidro.Tray"]
        L1["Prečica, drop-zona, prozor Sefa"]
        L2["API na 127.0.0.1: REST i /mcp"]
        L3[("sidro.db<br/>stavke, prilozi")]
        L4[("sidro-vault.db<br/>Sef, samo šifrat")]
    end
    subgraph SERVER["Vlastiti server: Sidro.Api (opcionalno)"]
        S1["API: REST, sync, /mcp, PWA"]
        S2["Uređaji i dnevnik konflikata"]
        S3[("sidro.db<br/>stavke, prilozi")]
        S4[("sidro-vault.db<br/>Sef, samo šifrat")]
    end
    SRC["Outlook, fajlovi<br/>prevlačenje, folder"] -- ".msg, .eml, .pdf" --> LAPTOP
    EXT["Ekstenzija<br/>Gmail, Outlook Web"] -- ".eml" --> LAPTOP
    LAPTOP <-- "push / pull" --> SERVER
    PWA["Mobitel (PWA)<br/>IndexedDB kopija"] <-- "push / pull" --> SERVER
    AI["AI klijent<br/>MCP, samo prijedlozi"] -- "/mcp" --> SERVER
```

*Dijagram: svaki čvor drži svoju kopiju podataka, a server samo povezuje uređaje. Sef je poseban fajl baze i AI sloj mu nema pristup.*

Laptop radi sam; server i mobitel se dodaju uparivanjem. AI klijent se može spojiti i na lokalni `/mcp` na laptopu, bez servera.

| Čvor | Šta pokreće | Gdje su podaci | Obavezan |
| --- | --- | --- | --- |
| Laptop (Windows) | `Sidro.Tray` sa ugrađenim API-jem na `127.0.0.1:5180` | `sidro.db`, `sidro-vault.db`, folder `blobs/` | Da |
| Server (vlastita mašina ili VPS, Linux/Docker) | `Sidro.Api`: sync čvorište, PWA, udaljeni MCP | Isti fajlovi kao laptop | Samo za `Synced` |
| Mobitel / browser | React PWA | IndexedDB (keš i red čekanja) | Ne |

### Modovi rada

- **`Standalone`:** samo laptop. Nema servera, nema mreže, MCP radi na `127.0.0.1`.
- **`Synced`:** laptop i mobitel se sinhronizuju preko vlastitog servera. Svaki čvor i dalje čita i piše lokalno, pa rad bez mreže ostaje potpun.

Prelazak iz `Standalone` u `Synced` je uparivanje sa serverom i prvo slanje svih zapisa; povratak je odjava uređaja. Šema i kod su isti u oba moda.

### Projekti u repozitoriju

| Projekat | Sadržaj | Smije referencirati |
| --- | --- | --- |
| `Sidro.Core` | Entiteti, parser brzog unosa, parseri maila i PDF-a, pravila vidljivosti | ništa |
| `Sidro.Data` | EF Core nad SQLite, migracije, FTS5, repozitoriji | Core |
| `Sidro.Vault` | `sidro-vault.db`, kriptografija Sefa | Core |
| `Sidro.Sync` | Protokol sinhronizacije, klijent i server strana | Core, Data, Vault |
| `Sidro.Mcp` | MCP alati, prijedlozi, AI pogled na podatke | Core, Data |
| `Sidro.Api` | REST, autentifikacija, hostovanje PWA i `/mcp` | sve |
| `Sidro.Tray` | WPF: prečica, drop-zona, nativni prozor Sefa, hostuje API u istom procesu | sve |
| `sidro-web` | React + TypeScript + Vite PWA, Dexie za IndexedDB | REST |
| `sidro-ext` | Chrome/Edge ekstenzija, Manifest V3 | REST |
| `Sidro.Tests` | Jedinični, integracijski i arhitekturni testovi | sve |

`Sidro.Mcp` nema referencu na `Sidro.Vault`. Arhitekturni test pada ako se ta referenca ikad pojavi.

### Biblioteke

| Namjena | Biblioteka |
| --- | --- |
| Outlook `.msg` | MsgReader |
| `.eml` (MIME) | MimeKit |
| Tekst iz PDF-a | UglyToad.PdfPig |
| OCR skeniranih PDF-ova | Tesseract (jezici `bos`, `hrv`, `srp_latn`, `eng`) i PDFium za pretvaranje stranica u slike |
| Čišćenje HTML-a | HtmlAgilityPack |
| MCP | zvanični C# MCP SDK (`ModelContextProtocol.AspNetCore`) |
| Argon2id | libsodium u .NET-u, WASM verzija u browseru |
| Logovi | Serilog |

## Model podataka

Podaci su u dva SQLite fajla: `sidro.db` (stavke, prilozi, kategorije, prijedlozi) i `sidro-vault.db` (Sef). Primarni ključevi su UUID kao `TEXT`.

### Pravila koja važe za sve tabele

- **Vremena** su UTC u tačno jednom formatu, `yyyy-MM-ddTHH:mm:ss.fffZ`, da bi se poređenje stringova slagalo sa poređenjem vremena.
- **Rokovi** nisu vremena nego lokalni datum `due_on` (`YYYY-MM-DD`) i opcionalno `due_time` (`HH:mm`).
- **ID ručno unesene stavke** je UUIDv7 (sortira se po vremenu nastanka).
- **ID prevučenog maila** je `UUIDv5(NS_SIDRO, "msg:" + message_id)`, gdje je `message_id` bez zagrada i malim slovima. Bez `Message-ID` zaglavlja koristi se SHA-256 od pošiljaoca, naslova, zaglavlja `Date` i tijela.
- **ID samostalnog PDF-a** je `UUIDv5(NS_SIDRO, "pdf:" + sha256)`, a ID priloga `UUIDv5(NS_SIDRO, item_id + ":" + sha256)`.
- **Brisanje** je uvijek meko (`is_deleted = 1`). Ponovno prevlačenje obrisanog maila vraća isti zapis.

Svaka tabela koja se sinhronizuje ima ovih pet kolona:

```sql
updated_at  TEXT    NOT NULL,           -- kad je red zadnji put promijenjen
updated_by  TEXT    NOT NULL,           -- device_id uređaja koji ga je promijenio
is_deleted  INTEGER NOT NULL DEFAULT 0,
server_seq  INTEGER NULL,               -- verzija koju je server zadnju potvrdio
dirty       INTEGER NOT NULL DEFAULT 0  -- lokalna izmjena koja čeka slanje
```

### Glavne tabele (`sidro.db`)

U definicijama ispod `/* sync */` označava tih pet kolona.

```sql
CREATE TABLE statuses (
    id TEXT PRIMARY KEY, name TEXT NOT NULL, color TEXT NOT NULL DEFAULT '#4A5568',
    is_default INTEGER NOT NULL DEFAULT 0, is_closed INTEGER NOT NULL DEFAULT 0,
    sort_order INTEGER NOT NULL DEFAULT 0 /* sync */
);

CREATE TABLE categories (
    id TEXT PRIMARY KEY, name TEXT NOT NULL, color TEXT NOT NULL DEFAULT '#0D9488',
    allow_ai INTEGER NOT NULL DEFAULT 1, parent_id TEXT NULL REFERENCES categories(id),
    sort_order INTEGER NOT NULL DEFAULT 0 /* sync */
);

CREATE TABLE items (
    id            TEXT PRIMARY KEY,
    parent_id     TEXT NULL REFERENCES items(id),   -- pod-zadatak
    title         TEXT NOT NULL,
    body          TEXT NOT NULL DEFAULT '',
    source_type   TEXT NOT NULL DEFAULT 'manual',   -- manual | email | pdf | ai
    source_app    TEXT NULL,                        -- outlook | gmail | thunderbird | file | ext
    source_ref    TEXT NULL,                        -- normalizovan Message-ID ili sha256
    source_url    TEXT NULL,                        -- link "Otvori original"
    sender_name   TEXT NULL,
    sender_email  TEXT NULL,
    received_at   TEXT NULL,
    status_id     TEXT NOT NULL REFERENCES statuses(id),
    priority      INTEGER NOT NULL DEFAULT 2,       -- 1 visok, 2 normalan, 3 nizak
    due_on        TEXT NULL,
    due_time      TEXT NULL,
    ai_access     TEXT NOT NULL,                    -- allow | deny
    ai_access_why TEXT NULL,                        -- default | rule:<id> | manual | private_drop
    ai_summary    TEXT NULL,
    created_at    TEXT NOT NULL /* sync */
);
CREATE UNIQUE INDEX ux_items_source_ref ON items(source_ref) WHERE source_ref IS NOT NULL;

CREATE TABLE item_categories (
    item_id TEXT NOT NULL REFERENCES items(id),
    category_id TEXT NOT NULL REFERENCES categories(id),
    /* sync */
    PRIMARY KEY (item_id, category_id)
);

CREATE TABLE attachments (
    id             TEXT PRIMARY KEY,
    item_id        TEXT NOT NULL REFERENCES items(id),
    file_name      TEXT NOT NULL,                   -- samo za prikaz, nikad putanja na disku
    mime_type      TEXT NOT NULL,
    size_bytes     INTEGER NOT NULL,
    sha256         TEXT NOT NULL,                   -- adresa sadržaja u blobs/
    text_state     TEXT NOT NULL DEFAULT 'none',    -- none | pending | text | ocr | failed
    extracted_text TEXT NOT NULL DEFAULT '',
    created_at     TEXT NOT NULL /* sync */
);

CREATE TABLE ai_proposals (
    id              TEXT PRIMARY KEY,
    item_id         TEXT NOT NULL REFERENCES items(id),
    origin          TEXT NOT NULL,                  -- mcp:<connection_id> | auto
    summary         TEXT NULL,
    categories_json TEXT NOT NULL DEFAULT '[]',
    priority        INTEGER NULL,
    due_on          TEXT NULL,
    subtasks_json   TEXT NOT NULL DEFAULT '[]',     -- [{title, due_on}]
    state           TEXT NOT NULL DEFAULT 'pending',-- pending | accepted | partial | rejected
    decided_at      TEXT NULL,
    created_at      TEXT NOT NULL /* sync */
);

CREATE TABLE privacy_rules (
    id TEXT PRIMARY KEY,
    match_type TEXT NOT NULL,                       -- sender_email | sender_domain | subject_contains
    pattern    TEXT NOT NULL,
    ai_access  TEXT NOT NULL                        -- allow | deny
    /* sync */
);
```

`item_categories` je meko brisana kao i ostale tabele, pa uklanjanje kategorije sa stavke putuje kroz sinhronizaciju.

### Sef (`sidro-vault.db`)

```sql
CREATE TABLE vault_meta (
    id                  TEXT PRIMARY KEY CHECK (id = 'vault'),
    kdf                 TEXT NOT NULL,              -- argon2id
    kdf_params_json     TEXT NOT NULL,              -- {"m":65536,"t":3,"p":1}
    salt                TEXT NOT NULL,              -- Base64, 16 bajtova
    wrapped_vk_password TEXT NOT NULL,              -- ključ Sefa omotan master lozinkom
    wrapped_vk_recovery TEXT NOT NULL,              -- ključ Sefa omotan ključem za oporavak
    key_version         INTEGER NOT NULL DEFAULT 1,
    created_at          TEXT NOT NULL /* sync */
);

CREATE TABLE vault_items (
    id                TEXT PRIMARY KEY,
    payload_encrypted TEXT NOT NULL,                -- Base64: ciphertext || tag
    nonce             TEXT NOT NULL,                -- Base64, 12 bajtova
    key_version       INTEGER NOT NULL,
    created_at        TEXT NOT NULL /* sync */
);
```

Sef nema nijedno čitljivo polje: naslov, korisničko ime, tajna, URL i napomena su svi unutar `payload_encrypted`.

### Tabele koje se ne sinhronizuju

| Tabela | Gdje | Svrha |
| --- | --- | --- |
| `sync_state` | klijent | `device_id`, adresa servera, `last_pull_seq`, verzija šeme |
| `blob_state` | svaki čvor | koji `sha256` sadržaji su fizički prisutni na ovom čvoru |
| `ocr_queue` | laptop, server | prilozi koji čekaju izvlačenje teksta |
| `ai_connections` | čvor koji služi MCP | heš tokena, dozvole, rok važenja, zadnja upotreba |
| `devices` | server | upareni uređaji, heš tokena, `last_pull_seq`, opoziv |
| `sync_seq` | server | brojač iz kojeg se dodjeljuje `server_seq` |
| `conflict_log` | server | gubitničke verzije redova iz konflikata |
| `audit_log` | svaki čvor | prijave, pozivi MCP alata, otključavanja Sefa (bez sadržaja) |
| `settings` | svaki čvor | lokalne postavke: prečica, nadzirani folder, auto-lock |

## Brzi unos i unos mailova

Svaki unos završava u lokalnoj bazi čvora na kojem je nastao, bez čekanja na mrežu ili AI.

### Brzi unos

- **Prečica:** podrazumijevana je `Ctrl+Alt+Space`, promjenjiva u postavkama. `Alt+Space` nije default jer je to sistemska prečica Windowsa i često je zauzeta. Ako registracija ne uspije, Tray to javlja i nudi izbor druge.
- **Prozor:** bez okvira, 560 × 72 px, jedno polje. `Enter` snima i zatvara, `Esc` zatvara bez snimanja.
- **Tokeni u liniji:**

| Token | Značenje | Primjer |
| --- | --- | --- |
| `#naziv` | dodjeljuje postojeću kategoriju; nepoznat naziv ostaje dio teksta | `#računi` |
| `@rok` | `@danas`, `@sutra`, dan u sedmici, ili `@YYYY-MM-DD`; opcionalno vrijeme `@petak 14:00` | `@petak` |
| `!1` `!2` `!3` | prioritet | `!1` |
| `!sef` | otvara dijalog Sefa; tajna se nikad ne kuca u ovu liniju | `!sef` |
| `!p` | stavka je privatna (`ai_access = deny`) | `!p` |

Parser je jedna funkcija u `Sidro.Core`, a isti kod (preveden u TypeScript, sa zajedničkim test primjerima) radi u PWA.

### Ulazni kanali za mail i PDF

| Izvor | Kako stiže | Šta Sidro dobije |
| --- | --- | --- |
| Outlook Classic | prevlačenje na Tray drop-zonu (OLE `FileGroupDescriptorW` + `FileContents`) | `.msg` iz memorije |
| Novi Outlook, Thunderbird | prevlačenje na Tray ili PWA; ako aplikacija ne preda fajl direktno, prevlačenje u nadzirani folder | `.eml` |
| Gmail, Outlook Web | jedan klik u ekstenziji `sidro-ext`, koja preuzima sirovu poruku sa prilozima | `.eml` |
| Gmail bez ekstenzije | Gmail opcija “Download message”, pa prevlačenje fajla | `.eml` |
| Fajl sa diska | prevlačenje `.eml`, `.msg` ili `.pdf` na Tray ili PWA | fajl |
| Nadzirani folder | svaki fajl snimljen u odabrani folder (npr. `Dokumenti\Sidro Inbox`) | fajl |

Držanje tipke `Shift` pri spuštanju označava stavku kao privatnu.

### Tok obrade

Svi kanali zovu isti `IngestService`, a koraci idu ovim redom:

1. **Validacija:** najviše 50 MB po fajlu; tip se određuje iz sadržaja, ne iz ekstenzije.
2. **Parsiranje:** MsgReader za `.msg`, MimeKit za `.eml`. Izvlače se naslov, pošiljalac, datum, `Message-ID`, tijelo i prilozi.
3. **Identitet:** iz `Message-ID` se računa ID stavke. Ako stavka već postoji, odgovor je `200` sa `duplicate: true`; ako je bila obrisana, vraća se.
4. **Čišćenje tijela:** HTML se pretvara u čist tekst (bez skripti, stilova i ugrađenih slika). Citirani raniji mailovi i potpisi se ne uklanjaju, jer heuristike za to griješe.
5. **Prilozi:** sadržaj se snima kao `blobs/<prva dva znaka>/<sha256>`, a originalno ime samo u bazu.
6. **Vidljivost za AI:** `ai_access` se računa odmah, po pravilima iz sekcije o AI-ju.
7. **Upis:** stavka, prilozi i FTS red u jednoj transakciji. Korisnik dobija potvrdu (“Mail učitan + 1 prilog”).
8. **Tekst priloga, u pozadini:** PdfPig izvlači tekst. Ako stranica ima manje od 20 znakova teksta, ide na OCR. Rezultat se upisuje u `extracted_text` i FTS, a `text_state` postaje `text`, `ocr` ili `failed`.

Cijeli izvučeni tekst se čuva za pretragu, do 2 MB po prilogu. AI alati dobijaju najviše prvih 20.000 znakova po prilogu.

Korak 8 radi na laptopu i serveru. Mobitel prilog samo otprema, a tekst izvlači prvi čvor koji ima OCR.

### Ekstenzija `sidro-ext`

- Manifest V3, dozvole `activeTab`, `scripting`, `storage` i pristup adresi Sidro API-ja.
- **Gmail:** iz otvorene poruke čita interni ID i sa korisnikovom postojećom prijavom preuzima sirovu poruku, isto što radi “Download message”. Bajtove šalje na `POST /api/ingest/file`.
- **Outlook Web:** isti princip preko opcije za preuzimanje poruke.
- **Rezerva:** ako preuzimanje sirove poruke ne uspije, šalje naslov, pošiljaoca, tekst i URL na `POST /api/ingest/email-json`. Takva stavka nema priloge i označena je kao nepotpuna.
- Ekstenzija se uparuje jednom, ključem koji prikaže Tray.

## Pretraga

Pretraga je SQLite FTS5 na laptopu i serveru, sa istim ponašanjem na oba, i pronalazi riječ bez obzira na padež i kvačice.

```sql
CREATE VIRTUAL TABLE items_fts USING fts5(
    item_id UNINDEXED, title, sender, body, attachments_text,
    tokenize = "unicode61 remove_diacritics 2",
    prefix = '2 3 4'
);
```

- **Normalizacija:** funkcija `Fold()` u `Sidro.Core` pretvara tekst u mala slova i `đ` u `d` prije upisa u indeks i prije upita. Tokenizator sam uklanja kvačice sa `č`, `ć`, `š`, `ž`, ali `đ` ne tretira kao slovo sa kvačicom.
- **Prefiksni upit:** svaka unesena riječ postaje prefiks, pa `racun` nalazi “račun”, “računa” i “računima”. Unos `racun telekom` postaje `"racun"* "telekom"*`. Tekst pod navodnicima traži se kao tačna fraza.
- **Rangiranje:** `bm25` sa težinama naslov 10, pošiljalac 5, tijelo 1, prilozi 0,5. Uz svaki rezultat ide isječak (`snippet`) sa označenim pogotkom.
- **Ažuriranje indeksa:** isključivo kroz repozitorij, u istoj transakciji kao izmjena stavke ili priloga. To važi i za redove primljene sinhronizacijom.
- **Filteri:** status, kategorija, vrsta izvora, rok (danas, zakašnjelo, ova sedmica, bez roka), ima prilog, čeka potvrdu AI prijedloga.
- **Polje za unos:** debounce 200 ms; korisnički unos se uvijek escapuje prije gradnje FTS upita.

Mobitel sa mrežom pretražuje preko servera. Bez mreže pretražuje lokalni keš po naslovu, pošiljaocu i tijelu jednostavnim poklapanjem normalizovanog teksta, bez teksta priloga.

## Sinhronizacija

Server je jedini koji dodjeljuje redoslijed promjena: svaka prihvaćena izmjena dobija sljedeći `server_seq`, a uređaji povlače “sve iznad broja koji imam”. Satovi uređaja ne određuju šta se sinhronizuje, nego samo ko pobjeđuje u stvarnom konfliktu.

### Slanje (`POST /api/sync/push`)

Klijent šalje sve redove sa `dirty = 1`, do 500 po zahtjevu. Uz svaki ide `base_seq`: vrijednost `server_seq` koju je red imao prije lokalne izmjene, ili `null` za novi red. Server svaki red obrađuje ovako:

| Stanje na serveru | Ishod | Odgovor klijentu |
| --- | --- | --- |
| Red ne postoji | Upis, novi `server_seq` | `accepted` |
| Postoji i `server_seq = base_seq` | Izmjena, novi `server_seq` | `accepted` |
| Postoji, `server_seq ≠ base_seq`, dolazni `updated_at` je noviji | Izmjena; stara verzija ide u `conflict_log` | `accepted` |
| Postoji, `server_seq ≠ base_seq`, dolazni `updated_at` je stariji | Bez izmjene; dolazna verzija ide u `conflict_log` | `superseded` |

- Dolazni `updated_at` koji je u budućnosti server spušta na svoje trenutno vrijeme. Kod istog vremena pobjeđuje veći `device_id`.
- Na `accepted` klijent upisuje novi `server_seq` i gasi `dirty`, ali samo ako red u međuvremenu nije ponovo mijenjan.
- Na `superseded` klijent gasi `dirty`, pa će sljedeće povlačenje donijeti serversku verziju.
- Cijeli zahtjev je jedna transakcija na serveru i može se bezbjedno ponoviti.

### Povlačenje (`GET /api/sync/pull?since=<seq>`)

Server vraća redove sa `server_seq > since`, po rastućem redoslijedu, do 500 odjednom, uz `next_since` i `has_more`. Klijent ih primjenjuje u jednoj transakciji:

- Red koji lokalno nije `dirty` se prepisuje, zajedno sa FTS indeksom.
- Red koji je lokalno `dirty` se preskače i zadržava stari `base_seq`, pa će o njemu odlučiti server pri sljedećem slanju.
- Strani ključevi se provjeravaju na kraju transakcije (`PRAGMA defer_foreign_keys = ON`), jer dijete može stići prije roditelja.
- `last_pull_seq` se pomjera tek kad transakcija uspije.

### Ritam i redoslijed

Uvijek prvo slanje, pa povlačenje. Pokreće se odmah nakon lokalne izmjene (sa zadrškom od 2 sekunde), svakih 60 sekundi dok je aplikacija otvorena, pri povratku mreže i ručno.

### Fajlovi priloga

- Sadržaj je adresiran SHA-256 hešom: `PUT /api/blobs/{sha256}` i `GET /api/blobs/{sha256}`. Server provjerava da heš odgovara sadržaju.
- Slanje je odvojeno od redova i nastavlja se nakon prekida. Red `attachments` stiže odmah, a `blob_state` kaže da li je sadržaj već tu.
- Laptop preuzima sve priloge u pozadini. Mobitel preuzima prilog tek kad ga korisnik otvori.

### Posebna pravila

- **Početni zapisi:** podrazumijevani statusi i kategorije imaju fiksne, unaprijed poznate ID-jeve, pa se isti zapis sa dva uređaja stapa umjesto da se udvostruči.
- **Sef:** `vault_meta` i `vault_items` putuju istim protokolom, kao šifrat. Server odbija drugi, različit `vault_meta`; novi uređaj mora prvo povući postojeći.
- **Obrisani redovi:** server ih trajno uklanja nakon 180 dana, i to tek kad su ih svi upareni uređaji povukli. Uređaj neaktivan duže od toga radi punu sinhronizaciju od `since=0`.
- **Verzija šeme:** svaki zahtjev nosi verziju. Ako se razlikuje od serverske, odgovor je `409` i klijent traži ažuriranje aplikacije.
- **Dnevnik konflikata:** vidljiv u postavkama. Korisnik može pregledati gubitničku verziju i vratiti je jednim klikom.

PWA na mobitelu implementira isti protokol u TypeScriptu nad Dexie tabelama sa istim kolonama.

## Sef

Sef štiti jedan nasumični ključ (ključ Sefa, VK), a master lozinka služi samo da taj ključ otključa. Otključavanje je zato jedna derivacija bez obzira na broj zapisa, pogrešna lozinka se otkriva odmah, a promjena lozinke ne dira zapise.

### Ključevi

| Ključ | Kako nastaje | Gdje živi |
| --- | --- | --- |
| KEK | `Argon2id(master lozinka, salt)`, 64 MiB memorije, 3 prolaza, 1 nit, izlaz 32 bajta | samo u memoriji, tokom otključavanja |
| Ključ Sefa (VK) | 32 nasumična bajta, generisan jednom pri kreiranju Sefa | u memoriji dok je Sef otključan |
| Ključ za oporavak (RK) | 32 nasumična bajta, prikazan jednom kao tekst za štampu | samo kod korisnika, na papiru |

- `wrapped_vk_password` = AES-256-GCM(KEK, VK). `wrapped_vk_recovery` = AES-256-GCM(RK, VK).
- Parametri Argon2id su zapisani u `vault_meta`, pa se mogu pojačati kasnije bez promjene formata.
- Master lozinka i lozinka naloga na serveru su dvije različite lozinke. Master lozinka nikad ne napušta uređaj.

### Zapis

- Enkripcija: AES-256-GCM ključem VK, novi nasumični `nonce` od 12 bajtova pri svakom snimanju, tag od 16 bajtova.
- Dodatni autentifikovani podaci (AAD): `id + "|" + key_version`. Šifrat prenesen u drugi red se ne može dešifrovati.
- Sadržaj: `{ "title", "kind", "username", "secret", "pin", "url", "notes" }`, gdje je `kind` lozinka, kartica, PIN ili bilješka.
- Binarni format je isti u browseru i u .NET-u: `ciphertext || tag`, Base64. U .NET-u se tag spaja i razdvaja ručno, jer `AesGcm` radi sa odvojenim nizovima.

### Operacije

| Operacija | Šta se dešava |
| --- | --- |
| Kreiranje Sefa | Generišu se salt, VK i RK; RK se prikazuje jednom i traži se potvrda da je zapisan. U `Synced` modu samo dok je uređaj povezan sa serverom. |
| Otključavanje | Derivacija KEK-a, odmotavanje VK-a. Neispravan tag znači pogrešnu lozinku. Zatim se svi zapisi dešifruju u memoriju radi liste i pretrage. |
| Zaključavanje | Nakon 10 minuta neaktivnosti, pri zaključavanju ili uspavljivanju Windowsa, na mobitelu 60 sekundi nakon odlaska aplikacije u pozadinu, i ručno. Ključevi i dešifrovani zapisi se brišu iz memorije. |
| Promjena master lozinke | Novi salt i KEK, ponovo se omota samo VK. |
| Oporavak | Unos RK-a odmotava VK, nakon čega se postavlja nova master lozinka. Bez lozinke i bez RK-a podaci su nepovratni. |
| Rotacija ključa | Novi VK, `key_version + 1`, svi zapisi se ponovo enkriptuju. Ručna akcija, kad postoji sumnja da je ključ otkriven. |
| Izvoz | Enkriptovani fajl `.sidrovault` (meta i zapisi), koji se može uvesti na drugom uređaju. Čitljivi CSV samo nakon ponovnog unosa master lozinke. |

### Izolacija

- **Podaci:** poseban fajl `sidro-vault.db`. AI sloj nema konekciju na njega, a konfiguracijska opcija koja bi to dozvolila ne postoji.
- **Kod:** `Sidro.Mcp` ne referencira `Sidro.Vault`, što čuva arhitekturni test.
- **Laptop:** Sef se otvara u nativnom WPF prozoru. Dešifrovanje se ne dešava u browseru.
- **Mobitel i web:** ekran Sefa se služi sa posebnog origin-a (npr. `sef.<domena>`), sa strogim CSP-om (`default-src 'self'`, bez inline skripti, bez tuđih resursa). Na tom origin-u se nikad ne prikazuje sadržaj mailova ni priloga.
- **Server:** vidi samo šifrat i nikad ne dobija master lozinku ni ključeve.

### Unos i kopiranje

- `!sef` u brzom unosu otvara dijalog sa poljima naslov, korisničko ime i tajna (maskirano). Tajna ne prolazi kroz parser linije ni kroz logove.
- Ugrađeni generator lozinki (dužina, skupovi znakova).
- **Kopiranje na laptopu:** međuspremnik se označava tako da ga Windows ne snima u istoriju (`Win+V`) ni u cloud, i briše se nakon 30 sekundi ako je sadržaj i dalje naš.
- **Kopiranje u browseru:** brisanje nakon 30 sekundi je najbolji pokušaj, jer browser ne može isključiti istoriju međuspremnika. Ekran to jasno kaže.

Ograničenje koje ostaje: implementacija nije prošla nezavisnu sigurnosnu reviziju. Ublažava se standardnim algoritmima iz platformskih biblioteka, testnim vektorima koji moraju dati isti rezultat u browseru i .NET-u, i redovnim enkriptovanim izvozom.

## AI sloj

AI u Sidru ima jednu ulogu: predlaže. Sažetak, kategorije, rok i pod-zadaci nastaju kao prijedlog koji korisnik prihvata, djelimično prihvata ili odbija. Sidro u potpunosti radi i bez ijednog AI klijenta.

### Šta AI smije vidjeti

`ai_access` se postavlja u trenutku nastanka stavke, prvim pravilom koje odgovara:

1. Unos sa `Shift` pri spuštanju ili tokenom `!p` → `deny`.
2. Prvo korisničko pravilo iz `privacy_rules` koje odgovara pošiljaocu, domeni ili naslovu → vrijednost iz pravila.
3. Podrazumijevana vrijednost za vrstu izvora (ručni unos, mail, PDF), podešena u postavkama.

Stavka je vidljiva AI-ju samo ako su ispunjena sva četiri uslova: `ai_access = allow`, nije obrisana, nijedna njena kategorija (ni nadređena kategorija) nema `allow_ai = 0`, i roditeljska stavka je vidljiva. Prilozi slijede svoju stavku. Korisnik može ručno promijeniti `ai_access` na svakoj stavci.

Pravilo je implementirano jednom, kao SQL pogledi `ai_items` i `ai_attachments`. `Sidro.Mcp` čita isključivo kroz te poglede i nema mapiranje na osnovne tabele, pa filter ne može biti zaboravljen u pojedinom alatu.

### Prijedlozi

1. AI pošalje prijedlog za stavku; nastaje red u `ai_proposals` sa stanjem `pending`.
2. Stavka u listi dobija oznaku “čeka potvrdu”, a detalj prikazuje sažetak, predložene kategorije, rok i pod-zadatke, svaki sa svojom kvačicom.
3. Korisnik potvrđuje sve ili dio. Tek tada se upisuje `ai_summary`, dodjeljuju kategorije i kreiraju pod-zadaci sa `parent_id`.
4. Noviji prijedlog za istu stavku zamjenjuje stariji koji još čeka.

### Dva izvora prijedloga

- **MCP (na zahtjev):** korisnik u svom AI klijentu kaže “obradi inbox”, a klijent zove alate ispod.
- **Automatska trijaža (opcionalno, isključeno po defaultu):** pozadinski radnik nakon unosa šalje tekst stavke na podešeni model i upisuje prijedlog. Podešava se adresa API-ja kompatibilnog sa OpenAI formatom, model i ključ, pa radi i sa lokalnim modelom na vlastitoj mašini. Radi na samo jednom čvoru, samo za stavke sa `ai_access = allow`, a odgovor mora proći JSON šemu ili se odbacuje.

### MCP alati

Endpoint je `/mcp` (Streamable HTTP), lokalno `http://127.0.0.1:5180/mcp`, udaljeno `https://<domena>/mcp`.

| Alat | Dozvola | Ulaz | Ponašanje |
| --- | --- | --- | --- |
| `list_reference` | `read` | — | Vraća važeće nazive kategorija i statusa. |
| `list_inbox` | `read` | `only_untriaged?`, `limit?` | Stavke u podrazumijevanom statusu, sa skraćenim tekstom. |
| `get_item` | `read` | `item_id` | Cijela stavka i tekst priloga (do 20.000 znakova po prilogu). |
| `search_items` | `read` | `query`, `include_closed?`, `limit?` | Pretraga, najviše 25 rezultata sa isječcima. |
| `daily_plan` | `read` | `date?` | Zakašnjeli zadaci, zadaci za datum i otvoreni visokog prioriteta. |
| `capture_item` | `capture` | `title`, `body?`, `due_on?`, `priority?`, `category_names?` | Nova stavka u podrazumijevanom statusu, `source_type = ai`. |
| `propose_triage` | `propose` | `item_id`, `summary`, `category_names?`, `priority?`, `due_on?`, `subtasks?` | Upisuje prijedlog. Ne mijenja stavku. |
| `organize_item` | `write` | `item_id`, `status_name?`, `category_names?`, `priority?`, `due_on?` | Direktna izmjena jedne stavke. |
| `complete_task` | `write` | `item_id`, `reschedule_to?` | Zatvara zadatak ili pomjera rok. |

- Novi token dobija `read`, `capture` i `propose`. Dozvola `write` se uključuje posebno, po tokenu.
- Token ima oblik `sidro_mcp_<64 heksadecimalna znaka>`, čuva se samo njegov SHA-256 heš, važi 90 dana i može se opozvati.
- Nepoznat naziv kategorije ili statusa vraća grešku sa listom važećih naziva; AI ne može kreirati kategorije.
- Ograničenje je 60 poziva u minuti po tokenu. Svaki poziv ide u `audit_log` (alat, ID stavke, vrijeme), bez sadržaja.

### Tekst maila kao nepouzdan ulaz

Mail je tuđi tekst i može sadržavati uputstva namijenjena AI-ju. Odbrana je u onome što alati uopšte mogu:

- Nijedan alat ne šalje podatke van Sidra, ne briše i ne dira Sef.
- Alati sa dozvolom `write` mijenjaju jednu stavku po pozivu, a sve ostalo prolazi kroz korisnikovu potvrdu.
- Tekst maila i priloga se u odgovorima alata vraća u posebnom polju `untrusted_content`, a opis svakog alata navodi da je to podatak, a ne uputstvo.

Ograničenje koje ostaje: AI klijent koji uz Sidro ima i alate za mrežu ili komandnu liniju može biti naveden da podatke iznese tim putem. Za rad sa Sidrom preporučen je profil klijenta bez takvih alata.

## Autentifikacija i sigurnost

Nijedan endpoint ne odgovara bez dokaza identiteta, ni na `127.0.0.1`. Korisnik je jedan, ali svaki klijent ima svoj ključ koji se može pojedinačno opozvati.

| Klijent | Kako se dokazuje | Gdje se ključ čuva |
| --- | --- | --- |
| Tray prema lokalnom API-ju | lokalni ključ generisan pri instalaciji | Windows DPAPI |
| Web UI na laptopu | Tray otvara browser sa jednokratnim kodom, koji se mijenja za sesijski kolačić | `HttpOnly`, `SameSite=Strict` kolačić |
| Ekstenzija | ključ uparivanja koji prikaže Tray ili server | `chrome.storage` |
| PWA prema serveru | lozinka naloga i opcionalno TOTP, zatim sesijski kolačić | `HttpOnly`, `Secure`, `SameSite=Strict` kolačić |
| Laptop prema serveru (sync) | token uređaja dobijen pri uparivanju | Windows DPAPI |
| AI klijent | MCP token sa dozvolama | u konfiguraciji AI klijenta |

### Pravila

- **Lozinka naloga** se na serveru čuva kao Argon2id heš. Prijava je ograničena na 5 pokušaja u minuti, sa rastućom zadrškom.
- **Tokeni** su 32 nasumična bajta. U bazi je samo SHA-256 heš, a poređenje je u konstantnom vremenu.
- **Lokalni API** sluša samo na `127.0.0.1` i odbija zahtjeve čije `Host` zaglavlje nije `127.0.0.1` ili `localhost`.
- **CORS** dozvoljava samo tačno navedene origin-e: PWA, origin Sefa i ID ekstenzije.
- **Izmjene** (POST, PUT, PATCH, DELETE) traže i zaglavlje `X-Sidro-Client`, koje obična forma sa tuđe stranice ne može poslati.
- **TLS** je obavezan na serveru, uz HSTS. Server bez certifikata ne pokreće `Synced` mod.
- **Prilozi** se služe sa `X-Content-Type-Options: nosniff` i `Content-Security-Policy: sandbox`. PDF i slike se mogu prikazati u pregledniku; svi ostali tipovi se samo preuzimaju.
- **Logovi** nikad ne sadrže tekst stavki, tajne ni tokene.

### Backup i izvoz

- **Automatski backup:** jednom dnevno `VACUUM INTO` za oba fajla baze i kopija novih fajlova iz `blobs/` u odabrani folder. Čuva se 14 dnevnih i 8 sedmičnih kopija.
- **Vraćanje:** izbor kopije u postavkama. Automatski test vraća backup u praznu instalaciju i provjerava broj stavki i pretragu.
- **Izvoz:** sve stavke kao JSON i prilozi kao fajlovi sa originalnim imenima, da podaci ostanu čitljivi i bez Sidra.

## Korisnički interfejs

Interfejs ima pet cjelina. Laptop koristi Tray prozore i web UI na `127.0.0.1`; mobitel koristi istu React aplikaciju kao PWA.

| Cjelina | Gdje | Sadržaj |
| --- | --- | --- |
| Brzi unos i drop-zona | Tray | Jedno polje, zona za prevlačenje, potvrda od jedne sekunde (“Sačuvano”, “Mail učitan + 1 prilog”, “Već postoji”). |
| Stavke | Web UI, PWA | Polje za unos i pretragu, filteri, lista sa ikonom izvora, rokom i oznakom “čeka potvrdu”; kvačica za završavanje. |
| Detalj stavke | Web UI, PWA | Prijedlog AI-ja sa potvrdom po stavkama, tekst maila, prilozi, “Otvori original”, prekidač vidljivosti za AI, pod-zadaci. |
| Sef | Tray prozor; PWA na posebnom origin-u | Otključavanje, lista i pretraga, kopiranje, generator, izvoz. |
| Postavke | Web UI, PWA | Kategorije i statusi, pravila privatnosti, MCP tokeni, automatska trijaža, uređaji, stanje sinhronizacije i konflikti, backup, prečica, nadzirani folder. |

- **Stanje sinhronizacije** je uvijek vidljivo: zadnja uspješna sinhronizacija, broj izmjena koje čekaju, broj neprenesenih priloga.
- **Neuspjeli unosi** (nepodržan fajl, oštećen mail, neuspio OCR) imaju svoju listu sa razlogom i dugmetom “Pokušaj ponovo”.
- **Tastatura:** sve radnje nad listom imaju prečice (novi unos, pretraga, završi, pomjeri rok, potvrdi prijedlog).

## REST API

Sve rute traže autentifikaciju. Greške se vraćaju kao JSON `{ "code", "message" }`, a liste se straniče kursorom.

| Metoda i ruta | Svrha | Odgovori |
| --- | --- | --- |
| `GET /api/items` | Lista sa filterima i pretragom (`q`) | `200` |
| `POST /api/items` | Novi unos: sirova linija ili strukturirana polja | `201` |
| `GET /api/items/{id}` | Detalj sa prilozima, pod-zadacima i prijedlogom | `200`, `404` |
| `PATCH /api/items/{id}` | Izmjena polja, kategorija, `ai_access` | `200` |
| `DELETE /api/items/{id}` | Meko brisanje | `204` |
| `POST /api/items/{id}/restore` | Vraćanje obrisane stavke | `200` |
| `POST /api/ingest/file` | `.msg`, `.eml` ili `.pdf` (`multipart/form-data`, polje `private`) | `201`; `200` sa `duplicate: true`; `413`; `415` |
| `POST /api/ingest/email-json` | Rezervni unos iz ekstenzije | `201`; `200` sa `duplicate: true` |
| `GET /api/attachments/{id}/content` | Sadržaj priloga | `200`; `404` sa `blob_not_synced` |
| `GET /api/proposals` | Prijedlozi po stanju | `200` |
| `POST /api/proposals/{id}/decide` | Potvrda cijelog ili dijela prijedloga, ili odbijanje | `200` |
| `/api/categories`, `/api/statuses`, `/api/privacy-rules` | CRUD | `200`, `201`, `204` |
| `GET, PUT /api/vault/meta` | Meta Sefa, samo šifrat | `200`; `409` ako već postoji drugačiji |
| `/api/vault/items` | CRUD nad šifratom | `200`, `201`, `204` |
| `POST /api/sync/push` | Slanje izmjena | `200`; `409` kod različite verzije šeme |
| `GET /api/sync/pull` | Povlačenje izmjena | `200`; `409` |
| `HEAD, GET, PUT /api/blobs/{sha256}` | Sadržaj priloga između čvorova | `200`, `201`, `404`; `422` kod pogrešnog heša |
| `GET /api/sync/conflicts`, `POST /api/sync/conflicts/{id}/restore` | Dnevnik konflikata | `200` |
| `POST /api/auth/login`, `POST /api/auth/logout` | Prijava na server | `200`, `401`, `429` |
| `POST /api/devices/pair`, `GET /api/devices`, `DELETE /api/devices/{id}` | Uparivanje i opoziv uređaja | `200`, `201`, `204` |
| `/api/ai-connections` | Izdavanje i opoziv MCP tokena | `200`, `201`, `204` |
| `POST /api/backup`, `GET /api/export` | Ručni backup i izvoz | `200` |
| `POST /mcp` | MCP Streamable HTTP | prema MCP protokolu |

## Faze izrade

Faze idu redom i svaka završava nečim što se može koristiti i provjeriti. Faze 1 do 4 daju upotrebljiv alat na laptopu; ostale ga šire bez prepravljanja jezgra.

| # | Faza | Isporuka | Gotovo kad |
| --- | --- | --- | --- |
| 0 | Provjere izvodljivosti | Mali probni programi za stavke iz zadnje sekcije | Svaka provjera ima odgovor “radi” ili odabranu rezervu. |
| 1 | Jezgro | `Core`, `Data`, migracije, FTS, REST za stavke, lokalna autentifikacija | Stavka se kreira, mijenja, briše i nalazi pretragom kroz API. |
| 2 | Tray i brzi unos | Prečica, prozor, parser tokena, hostovanje API-ja u Tray-u | Unos prečicom završava u bazi ispod 300 ms. |
| 3 | Unos mailova i PDF-a | OLE drop, `.eml`, `.pdf`, nadzirani folder, identitet i duplikati, `blobs/`, tekst i OCR u pozadini | Mail sa skeniranim računom se nalazi po riječi iz računa. |
| 4 | Web UI | Lista, pretraga, filteri, detalj, postavke kategorija i statusa | Svakodnevni rad na laptopu bez ijednog drugog alata. |
| 5 | AI sloj | Pravila vidljivosti i pogledi, prijedlozi sa potvrdom, MCP alati, tokeni, dnevnik poziva | AI klijent predloži pod-zadatke, a oni nastanu tek nakon potvrde. |
| 6 | Sef | `Sidro.Vault`, nativni prozor, ključ za oporavak, izvoz, međuspremnik | Testni vektori prolaze; baza ne sadrži nijedno čitljivo polje. |
| 7 | Server i sinhronizacija | Docker slika, prijava i uparivanje, `push`/`pull`, prilozi, dnevnik konflikata | Dva laptop profila ostaju usklađena kroz test sa prekidima mreže. |
| 8 | PWA na mobitelu | Instalacija, IndexedDB kopija, isti protokol u TypeScriptu, Sef na posebnom origin-u | Unos u avionskom načinu stiže na laptop nakon povratka mreže. |
| 9 | Ekstenzija | Gmail i Outlook Web, uparivanje | Jedan klik daje istu stavku kao prevlačenje iz Outlooka. |
| 10 | Završni sloj | Automatska trijaža, backup i vraćanje, instalacijski paket, ažuriranje | Vraćanje iz backupa u praznu instalaciju prolazi automatski test. |

## Kriteriji prihvatljivosti

Svaki kriterij je automatski test, osim gdje piše “ručno”.

| # | Oblast | Kriterij |
| --- | --- | --- |
| AC-01 | Brzi unos | Od tipke `Enter` do upisa u bazu i zatvaranja prozora prođe manje od 300 ms. |
| AC-02 | Outlook Classic | Prevučen mail sa PDF prilogom daje stavku sa tačnim naslovom, pošiljaocem i pretraživim tekstom priloga (ručno). |
| AC-03 | Identitet maila | Isti mail unesen prevlačenjem, ekstenzijom i na drugom uređaju daje jednu stavku nakon sinhronizacije. |
| AC-04 | OCR | Skenirani PDF bez tekstualnog sloja nalazi se pretragom po riječi sa skena. |
| AC-05 | Pretraga | `racun` nalazi “Računa”; `dordevic` nalazi “Đorđević”; tekst pod navodnicima nalazi samo tačnu frazu. |
| AC-06 | Sinhronizacija | Uređaj A bez mreže napravi 50 izmjena, uređaj B se u međuvremenu sinhronizuje, A se vrati: baze su identične. Isto važi kad je sat uređaja A pomjeren dan unaprijed ili unazad. |
| AC-07 | Konflikt | Ista stavka izmijenjena na dva uređaja: jedna verzija pobjeđuje, druga je u dnevniku konflikata i može se vratiti. |
| AC-08 | Uklanjanje kategorije | Kategorija skinuta sa stavke na jednom uređaju nestaje i na drugom. |
| AC-09 | Sef, čitljivost | U `sidro-vault.db` nema nijednog čitljivog naslova, korisničkog imena ni tajne. |
| AC-10 | Sef, ključevi | Pogrešna lozinka se odbija; promjena lozinke ne mijenja nijedan red u `vault_items`; oporavak ključem RK radi. |
| AC-11 | Sef, kompatibilnost | Zapis enkriptovan u browseru dešifruje se u .NET-u i obrnuto, nad zajedničkim testnim vektorima. |
| AC-12 | Sef, brzina | Otključavanje Sefa sa 500 zapisa traje ispod 2 s na laptopu i ispod 5 s na mobitelu (ručno na mobitelu). |
| AC-13 | Vidljivost za AI | Stavka sa `deny`, stavka u kategoriji sa `allow_ai = 0`, njen pod-zadatak i njen prilog ne pojavljuju se ni u jednom MCP alatu, uključujući pretragu. |
| AC-14 | Prijedlozi | `propose_triage` ne mijenja stavku; pod-zadaci nastaju tek nakon potvrde, i to samo oni koji su potvrđeni. |
| AC-15 | Dozvole | Token bez `write` dobija odbijenicu za `organize_item` i `complete_task`. |
| AC-16 | Autentifikacija | Svaka ruta bez ključa vraća `401`; test prolazi kroz sve registrovane rute. |
| AC-17 | Izolacija Sefa | Arhitekturni test pada ako `Sidro.Mcp` referencira `Sidro.Vault`. |
| AC-18 | Backup | Backup vraćen u praznu instalaciju daje isti broj stavki i iste rezultate pretrage. |

## Provjere prije kodiranja i otvorene odluke

Deset pretpostavki u ovoj specifikaciji zavisi od ponašanja tuđih programa i uređaja, pa se provjeravaju malim probnim programima u fazi 0. Svaka ima rezervu, tako da nijedna ne zaustavlja projekat.

| # | Pretpostavka | Kako se provjerava | Rezerva ako ne prođe |
| --- | --- | --- | --- |
| 1 | Outlook Classic predaje `.msg` WPF prozoru kroz OLE | Prazan WPF prozor; jedan i deset mailova odjednom | Nadzirani folder |
| 2 | Novi Outlook predaje fajl pri prevlačenju na drugu aplikaciju | Isti probni prozor | Prevlačenje u nadzirani folder |
| 3 | Ekstenzija može preuzeti sirovu Gmail poruku sa prilozima | Probna ekstenzija nad vlastitim nalogom | “Download message” i prevlačenje; unos bez priloga |
| 4 | Isto za Outlook Web | Probna ekstenzija | Unos bez priloga |
| 5 | Argon2id sa 64 MiB radi u browseru mobitela ispod 3 s | Mjerenje na stvarnom mobitelu | Manje memorije (parametar je u `vault_meta`) |
| 6 | Tesseract dovoljno dobro čita domaće račune | Dvadeset stvarnih skenova, ručna ocjena | Veća rezolucija, kombinacija jezika; ostatak označen `failed` |
| 7 | WPF može isključiti sadržaj iz istorije međuspremnika | Kopiranje i provjera u `Win+V` | Upozorenje korisniku i kraći rok brisanja |
| 8 | Odabrani AI klijent se spaja na `/mcp` sa tokenom u zaglavlju | Jedan probni alat preko zvaničnog SDK-a | Lokalni most (stdio) koji prosljeđuje na `/mcp` |
| 9 | PWA na mobitelu trajno čuva IndexedDB | Instalacija, sedmica nekorištenja, provjera | Mobitel je ionako keš; puna sinhronizacija od `since=0` |
| 10 | Globalna prečica se pouzdano registruje | Proba uz druge alate koji hvataju prečice | Izbor druge prečice u postavkama |

### Odluke koje čekaju vlasnika

| Odluka | Opcije | Preporuka |
| --- | --- | --- |
| Gdje stoji server | Kućna mašina ili iznajmljeni VPS | Bilo koje; bitan je vlastiti domen i TLS certifikat. |
| Enkripcija glavne baze na disku | Enkripcija diska (BitLocker, LUKS) ili SQLCipher | Enkripcija diska na laptopu i serveru; `sidro.db` sadrži tekst mailova u čitljivom obliku. |
| Model za automatsku trijažu | Lokalni model na vlastitoj mašini ili API u oblaku | Lokalni model ako je cilj da tekst mailova ne napušta vaše uređaje. |
| Mobilna platforma | Android, iOS ili oba | Određuje na čemu se testira faza 8. |
| Potpisivanje instalacije | Nepotpisan `.exe` ili certifikat za potpisivanje koda | Nepotpisan za ličnu upotrebu; Windows će pri prvoj instalaciji prikazati upozorenje. |
