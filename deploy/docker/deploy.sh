#!/usr/bin/env bash
# RetailCloud staging on one machine.   ./deploy.sh init <domain> [--local]   then   ./deploy.sh up
#   init  writes .env (random secrets) and the Keycloak realm; --local = http on localhost ports for a trial on your own computer
#   up    builds the images and starts everything;  up-offline  starts from images loaded with load-images.sh;  status | logs [service] | demo-code | down | reset (DELETES all data)
set -euo pipefail
cd "$(dirname "$0")"
C="docker compose -f compose.staging.yaml --env-file .env"
rnd() { head -c 32 /dev/urandom | base64 | tr -d '\n'; }
pw() { head -c 24 /dev/urandom | base64 | tr -d '/+=\n'; }
case "${1:-}" in
  init)
    DOMAIN=${2:?usage: deploy.sh init <domain> [--local]}
    LOCAL=false; [ "${3:-}" = "--local" ] && LOCAL=true
    [ -f .env ] && { echo ".env exists; remove it to start over"; exit 1; }
    if $LOCAL; then SCHEME=http; PREFIX=http://; HTTPS=false; COOKIE=false; else SCHEME=https; PREFIX=; HTTPS=true; COOKIE=true; fi
    SECRET=$(pw)
    S3=; PROFILES=   # object storage is off by default: the MinIO image is no longer published on the usual registries
    sed -e "s|^RC_DOMAIN=.*|RC_DOMAIN=$DOMAIN|" -e "s|^RC_SCHEME=.*|RC_SCHEME=$SCHEME|" -e "s|^RC_SITE_PREFIX=.*|RC_SITE_PREFIX=$PREFIX|" \
        -e "s|^S3_URL=.*|S3_URL=$S3|" -e "s|^COMPOSE_PROFILES=.*|COMPOSE_PROFILES=$PROFILES|" -e "s|^RC_REQUIRE_HTTPS=.*|RC_REQUIRE_HTTPS=$HTTPS|" -e "s|^RC_COOKIE_SECURE=.*|RC_COOKIE_SECURE=$COOKIE|" \
        -e "s|^PG_SUPERUSER_PASSWORD=.*|PG_SUPERUSER_PASSWORD=$(pw)|" -e "s|^PG_MIGRATOR_PASSWORD=.*|PG_MIGRATOR_PASSWORD=$(pw)|" \
        -e "s|^PG_APP_PASSWORD=.*|PG_APP_PASSWORD=$(pw)|" -e "s|^PG_WORKER_PASSWORD=.*|PG_WORKER_PASSWORD=$(pw)|" \
        -e "s|^KC_DB_PASSWORD=.*|KC_DB_PASSWORD=$(pw)|" -e "s|^KC_ADMIN_PASSWORD=.*|KC_ADMIN_PASSWORD=$(pw)|" -e "s|^KC_CLIENT_SECRET=.*|KC_CLIENT_SECRET=$SECRET|" \
        -e "s|^SESSION_ENC_KEY=.*|SESSION_ENC_KEY=$(rnd)|" -e "s|^CUSTOMER_TOKEN_KEY=.*|CUSTOMER_TOKEN_KEY=$(rnd)|" \
        -e "s|^CUSTOMER_ENC_KEY=.*|CUSTOMER_ENC_KEY=$(rnd)|" -e "s|^CUSTOMER_INDEX_KEY=.*|CUSTOMER_INDEX_KEY=$(rnd)|" \
        -e "s|^CREDIT_ENC_KEY=.*|CREDIT_ENC_KEY=$(rnd)|" -e "s|^CREDIT_INDEX_KEY=.*|CREDIT_INDEX_KEY=$(rnd)|" \
        -e "s|^S3_ACCESS_KEY=.*|S3_ACCESS_KEY=$(pw)|" -e "s|^S3_SECRET_KEY=.*|S3_SECRET_KEY=$(pw)|" -e "s|^METRICS_TOKEN=.*|METRICS_TOKEN=$(pw)|" \
        .env.example | sed -E '/^[A-Z_]+=/ s/[[:space:]]+#.*$//' > .env
    chmod 600 .env
    python3 make-realm.py "$SCHEME://admin.$DOMAIN" "$SECRET" true
    echo "wrote .env (secrets are random; keep it safe: it is the only copy of the encryption keys)"
    echo "Keycloak admin password: $(grep ^KC_ADMIN_PASSWORD .env | cut -d= -f2)   (user: admin, at $SCHEME://id.$DOMAIN)"
    ;;
  up) $C up -d --build ;;
  up-offline) $C up -d --no-build --pull never ;;   # images loaded by load-images.sh (no registry needed)
  status) $C ps ;;
  logs) shift; $C logs --tail 200 -f "$@" ;;
  demo-code) $C logs --tail 50 api | grep "DEMO OTP" | tail -5 ;;
  down) $C down ;;
  reset) read -r -p "This DELETES the database and all data. Type yes: " a; [ "$a" = yes ] && $C down -v ;;
  *) sed -n 2,5p "$0" ;;
esac
