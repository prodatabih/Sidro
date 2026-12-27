#!/usr/bin/env bash
set -euo pipefail

# Skripta za brzi deploy / ažuriranje Sidro v3 servera na Contabo (/opt/biztools/sidro)
APP_DIR="/opt/biztools/sidro"
REPO_URL="https://github.com/prodatabih/Sidro.git"

echo "==> 1. Provjera direktorija $APP_DIR..."
if [ ! -d "$APP_DIR/.git" ]; then
  mkdir -p /opt/biztools
  git clone "$REPO_URL" "$APP_DIR"
else
  git -C "$APP_DIR" fetch origin main
  git -C "$APP_DIR" reset --hard origin/main
fi

cd "$APP_DIR/deploy"

if [ ! -f .env ]; then
  cp .env.example .env
  echo ""
  echo "VAŽNO: Kreiran je $APP_DIR/deploy/.env iz šablona."
  echo "Otvori ga i postavi jaku SIDRO_ACCOUNT_PASSWORD lozinku:"
  echo "  nano $APP_DIR/deploy/.env"
  echo "Zatim ponovo pokreni ovu skriptu."
  exit 1
fi

echo "==> 2. Provjera Docker mreže web_proxy..."
docker network inspect web_proxy >/dev/null 2>&1 || docker network create web_proxy

echo "==> 3. Build i pokretanje sidro-server kontejnera..."
docker compose up -d --build

echo "==> 4. Provjera Caddy konfiguracije (/opt/proxy/Caddyfile)..."
if ! grep -q "sidro.biztools.ba" /opt/proxy/Caddyfile 2>/dev/null; then
  echo ""
  echo "Dodaj blokove iz $APP_DIR/deploy/Caddyfile.example u /opt/proxy/Caddyfile, pa pokreni:"
  echo "  docker exec caddy-proxy caddy validate --config /etc/caddy/Caddyfile"
  echo "  docker exec caddy-proxy caddy reload --config /etc/caddy/Caddyfile"
else
  docker exec caddy-proxy caddy validate --config /etc/caddy/Caddyfile
  docker exec caddy-proxy caddy reload --config /etc/caddy/Caddyfile
fi

echo "==> Gotovo! Sidro Server je aktivan na https://sidro.biztools.ba i https://sef.biztools.ba"
