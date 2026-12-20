# Sidro v3 Server — Deploy na Hetzner (pored postojeće aplikacije)

Sidro server radi u jednom laganom Docker kontejneru (`~80 MB RAM`) na lokalnom portu `127.0.0.1:5181` i ne dira postojeće aplikacije na serveru.

## 1. DNS (kod registra tvoje domene)
Dodaj dva `A` zapisa prema IP adresi tvog Hetzner servera:
- `sidro.<tvojadomena>` → `<IP Hetznera>`
- `sef.<tvojadomena>` → `<IP Hetznera>` *(izolovani origin samo za Sef na mobitelu)*

## 2. Pokretanje Docker kontejnera
```bash
git clone https://github.com/prodatabih/Sidro.git /opt/sidro
cd /opt/sidro/deploy
cp .env.example .env
# Uredi .env (postavi svoje poddomene i jaku lozinku naloga)
nano .env
docker compose up -d --build
```

## 3. Reverse Proxy (HTTPS)
- Ako na Hetzneru koristiš **Nginx**: kopiraj `deploy/nginx.conf.example` u `/etc/nginx/sites-available/sidro`, zamijeni domenu, omogući site i pokreni `sudo certbot --nginx -d sidro.<tvojadomena> -d sef.<tvojadomena>`.
- Ako koristiš **Caddy**: dodaj blokove iz `deploy/Caddyfile.example` u svoj `Caddyfile` i reload-aj Caddy (HTTPS se izdaje automatski).

## 4. Povezivanje laptopa i Android mobitela
1. Otvori `https://sidro.<tvojadomena>` u browseru i prijavi se lozinkom naloga iz `.env`.
2. Idi na **Postavke → Sinhronizacija & Uređaji → Upari novi uređaj** (npr. "Moj Laptop") i kopiraj `sidro_dev_...` token.
3. Na laptopu otvori lokalni Sidro → **Postavke → Sinhronizacija & Uređaji**, upiši `https://sidro.<tvojadomena>` i zalijepi token → klikni **Sačuvaj i sinhronizuj**.
4. Na Android mobitelu otvori `https://sidro.<tvojadomena>` u Chrome-u → meni `⋮` → **Dodaj na početni ekran (Install app)**.
5. Za Sef na mobitelu otvori `https://sef.<tvojadomena>` i otključaj svojom master lozinkom (server nikad ne vidi master lozinku ni sadržaj Sefa).
