# Sidro v3 — Uputstvo o kraticama i brzom unosu

Sve radnje u Sidru su osmišljene tako da obaveza, mail ili dokument uđu u sistem za 1–2 sekunde bez klikanja kroz menije.

---

## 1. Globalne prečice (rade bilo gdje u Windowsu)

| Prečica | Šta radi |
| --- | --- |
| **`Ctrl + Alt + Space`** *(ili tvoja u Postavkama, npr. `Ctrl + Alt + S`)* | Otvara prozor **Brzog unosa** preko bilo kojeg programa. |
| **`Enter`** *(u Brzom unosu)* | Odmah snima stavku u bazu i zatvara prozor. |
| **`Esc`** *(u Brzom unosu)* | Zatvara prozor bez snimanja. |
| **Dvoklik na `Sidro · Spusti`** | Otvara puni Sidro u browseru bez lozinke. |
| **Desni klik na `Sidro · Spusti`** | Brzi meni: *Otvori Sidro*, *Brzi unos*, *Nadzirani folder*, *Sakrij Drop-zonu*, *Izlaz iz Sidra*. |

---

## 2. Tokeni u jednoj liniji (Brzi unos i Web UI)

Pišeš normalnu rečenicu i na bilo kojem mjestu ubaciš kratice:

| Kratica | Značenje | Primjeri |
| --- | --- | --- |
| **`#naziv`** | Dodjeljuje postojeću kategoriju (ne osjeća velika/mala slova ni kvačice; nepoznata `#riječ` ostaje dio teksta). | `#računi`, `#racuni`, `#posao`, `#licno`, `#finansije`, `#projekti` |
| **`@danas`** | Rok je današnji datum. | `Nazovi banku @danas` |
| **`@sutra`** | Rok je sutrašnji datum. | `Pošalji ponudu @sutra` |
| **`@prekosutra`** | Rok za dva dana. | `Preuzmi paket @prekosutra` |
| **`@dan`** | Sljedeći takav dan u sedmici (`@pon`, `@uto`, `@sri`, `@cet`, `@pet`, `@sub`, `@ned` ili puno ime npr. `@petak`). | `Plati struju @petak` |
| **`@YYYY-MM-DD`** | Tačan datum. | `Produži registraciju @2027-03-15` |
| **`@rok HH:mm`** | Datum + satnica (odmah poslije `@rok` sa razmakom). | `Sastanak sa klijentom @petak 14:00` |
| **`!1`** | Visok prioritet (crvena tačka). | `Hitno potvrdi ugovor !1` |
| **`!2`** | Normalan prioritet (podrazumijevano). | `Pregledaj fakturu !2` |
| **`!3`** | Nizak prioritet. | `Sredi arhivu !3` |
| **`!p`** | Privatna stavka — **blokirana za AI** (`ai_access = deny`). | `Nalaz krvi @sutra !p` |
| **`!sef`** | Otvara nativni prozor **Sefa** za siguran unos lozinki, kartica i PIN-ova (tajna se nikad ne kuca u ovu liniju). | `!sef` |

**Primjer u jednoj liniji:**  
`Plati račun Elektroprivreda #računi @petak 14:00 !1`  
→ Naslov: *Plati račun Elektroprivreda*, Kategorija: *Računi*, Rok: *sljedeći petak u 14:00*, Prioritet: *Visok*.

---

## 3. Mailovi i PDF dokumenti

| Izvor | Kako najbrže ubaciti | Privatni unos |
| --- | --- | --- |
| **Outlook Classic** | Prevuci jedan ili više mailova mišem na **`Sidro · Spusti`** (sa svim prilozima). | Drži **`Shift`** dok spuštaš mail. |
| **Gmail / Outlook Web (Chrome / Edge)** | Otvori mail i pritisni **`Alt + Shift + S`** ili klikni **Sidro ikonu** u browseru. | Označi *Privatno* u prozoru ekstenzije. |
| **PDF / `.eml` / `.msg` sa diska** | Prevuci fajl na **`Sidro · Spusti`**, na prozor Sidra u browseru, ili ubaci u **`Dokumenti\Sidro Inbox`**. | Drži **`Shift`** dok spuštaš fajl. |

---

## 4. Prečice u Web interfejsu (dok listaš stavke)

| Tipka | Šta radi |
| --- | --- |
| **`n`** | Fokusira polje za brzi unos nove stavke. |
| **`/`** | Fokusira polje za pretragu. |
| **`j`** / **`k`** | Pomjera izbor na sljedeću / prethodnu stavku u listi. |
| **`Esc`** | Zatvara desni panel detalja ili izlazi iz polja za kucanje. |
| **`?`** | Otvara ovaj brzi podsjetnik kratica. |

---

## 5. Savjeti za pretragu

- **Kvačice i `đ` ne moraš kucati:** `racun` pronalazi *Račun*, *Računa*, *računima*; `dordevic` pronalazi *Đorđević*.
- **Više riječi:** `racun telekom` pronalazi sve stavke (ili PDF priloge) koje sadrže obje riječi.
- **Tačna fraza:** stavi pod navodnike, npr. `"broj ugovora 45"`.
- **Skenirani PDF-ovi:** tekst sa skeniranih računa se automatski izvlači OCR-om u pozadini i postaje pretraživ.

---

## 6. Sef (lozinke, kartice, PIN-ovi)

- **Otvaranje:** ukucaj **`!sef`** u Brzom unosu, ili desni klik na `Sidro · Spusti` (ili tray ikonu) → **Otvori Sef**.
- **Sigurnost:** Sef radi isključivo u nativnom Windows prozoru (nikad u browseru) nad zasebnom bazom `sidro-vault.db` sa AES-256-GCM enkripcijom i Argon2id zaštitom.
- **Ključ za oporavak (RK):** prikazuje se samo jednom pri kreiranju — obavezno ga zapiši na papir!
- **Kopiranje:** kopirana tajna je isključena iz Windows istorije (`Win+V`) i briše se automatski nakon 30 sekundi.
- **Auto-zaključavanje:** nakon 10 minuta neaktivnosti, pri zaključavanju Windowsa ili uspavljivanju računara.

---

## 7. AI sloj i MCP (opcionalno)

- U **Postavke → AI / MCP konekcije** generišeš token za svoj AI klijent (`http://127.0.0.1:5180/mcp`).
- AI po defaultu samo **čita dozvoljene stavke i predlaže** (sažetak, kategorije, rok, pod-zadatke). Promjene i pod-zadaci nastaju tek kada ih označiš i potvrdiš u pogledu **Čeka AI potvrdu**.
- Privatne stavke (`!p`, `Shift`-spuštanje, kategorije bez AI poput *Lično* i *Finansije*) i **Sef** su potpuno nevidljivi AI-ju.
