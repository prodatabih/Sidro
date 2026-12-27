# Sidro v3 Server — Deploy na Contabo (`sidro.biztools.ba` i `sef.biztools.ba`)

Sidro server radi kao jedan lagani Docker kontejner (`sidro-server`, ~80 MB RAM) na postojećoj eksternoj mreži `web_proxy`, bez izlaganja portova na hostu, iza postojećeg `caddy-proxy` kontejnera (`/opt/proxy/Caddyfile`). Ne dira ostale aplikacije na serveru.

---

## 1. DNS (Cloudflare za `biztools.ba`)
Dva `A` zapisa usmjerena na IP adresu Contabo servera:
- `sidro.biztools.ba` → `<IP Contabo servera>`
- `sef.biztools.ba` → `<IP Contabo servera>` *(izolovani origin isključivo za Sef na mobitelu/webu)*

*(Preporuka u Cloudflare-u: DNS only / sivi oblak, ili ako je proxy uključen onda SSL mod `Full (strict)` kako bi Caddy automatski izdao certifikate.)*

---

## 2. Instalacija na Contabo server (`/opt/biztools/sidro`)

```bash
mkdir -p /opt/biztools
git clone https://github.com/prodatabih/Sidro.git /opt/biztools/sidro
cd /opt/biztools/sidro/deploy
cp .env.example .env
nano .env   # obavezno postavi jaku SIDRO_ACCOUNT_PASSWORD lozinku!
docker compose up -d --build
```

---

## 3. Dodavanje u Caddy (`/opt/proxy/Caddyfile`)

Dodaj blokove za `sidro.biztools.ba` i `sef.biztools.ba` iz `deploy/Caddyfile.example` na kraj `/opt/proxy/Caddyfile`, zatim validiraj i reload-aj bez prekida rada ostalih servisa:

```bash
cat /opt/biztools/sidro/deploy/Caddyfile.example >> /opt/proxy/Caddyfile
docker exec caddy-proxy caddy validate --config /etc/caddy/Caddyfile
docker exec caddy-proxy caddy reload --config /etc/caddy/Caddyfile
```

Za buduća ažuriranja dovoljna je jedna komanda:
```bash
bash /opt/biztools/sidro/deploy/contabo-deploy.sh
```

---

## 4. Povezivanje laptopa i Android mobitela

1. Otvori **`https://sidro.biztools.ba`** u browseru i prijavi se lozinkom iz `.env` (`SIDRO_ACCOUNT_PASSWORD`).
2. Idi na **Postavke → Sinhronizacija, uređaji i konflikti → Upareni uređaji**:
   - Dodaj npr. **Moj Laptop** (`Laptop / Desktop`) → klikni **Upari uređaj** → kopiraj token `sidro_dev_...`.
3. Na svom laptopu otvori lokalni Sidro (`http://127.0.0.1:5180`) → **Postavke → Sinhronizacija, uređaji i konflikti**:
   - Adresa servera: `https://sidro.biztools.ba`
   - Token uređaja: zalijepi `sidro_dev_...`
   - Klikni **Poveži server**, zatim **Sinhronizuj sada**. *(Svi postojeći zadaci, mailovi, prilozi i šifrovani Sef sa laptopa prebacuju se automatski!)*
4. **Android mobitel:**
   - Otvori **`https://sidro.biztools.ba`** u Chrome-u → prijavi se → meni `⋮` → **Dodaj na početni ekran (Install app)**.
   - Za **Sef** na mobitelu otvori **`https://sef.biztools.ba`** → prijavi se lozinkom naloga → otključaj Sef svojom **master lozinkom Sefa** (server nikad ne vidi master lozinku ni sadržaj Sefa).
