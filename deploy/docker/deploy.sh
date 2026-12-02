#!/usr/bin/env bash
# RetailCloud staging on one machine.
#   ./deploy.sh init <domain> [--single-host] [--local]
#        writes .env (random secrets), the Keycloak realm and the proxy config.
#        default layout: three names   id.<domain>  admin.<domain>  app.<domain>
#        --single-host : only <domain> (panel + Keycloak under /idp) and www.<domain> (customer portal): fits a certificate for just those two names
#        --local       : http, for a trial on your own computer (use a *.localhost domain)
#   ./deploy.sh use-cert <fullchain.pem> <private-key.pem>   serve HTTPS with your own certificate instead of the automatic one
#   ./deploy.sh up | up-offline | seed-demo | status | logs [service] | demo-code | down | reset (DELETES all data)
set -euo pipefail
cd "$(dirname "$0")"
C="docker compose -f compose.staging.yaml --env-file .env"
rnd() { head -c 32 /dev/urandom | base64 | tr -d '\n'; }
pw() { head -c 24 /dev/urandom | base64 | tr -d '/+=\n'; }
envget() { grep "^$1=" .env | head -1 | cut -d= -f2-; }

# the proxy config: one site per public name; HTTPS is automatic unless a certificate was installed with use-cert
write_caddy() {
  local prefix tls admin portal idp single
  prefix=$(envget RC_SITE_PREFIX); admin=$(envget RC_ADMIN_HOST); portal=$(envget RC_PORTAL_HOST); idp=$(envget RC_IDP_HOST); single=$(envget RC_KC_PATH)
  tls=""; [ -f certs/fullchain.pem ] && tls=$'\ttls /certs/fullchain.pem /certs/privkey.pem\n'
  mkdir -p caddy certs
  {
    printf '{\n\tauto_https disable_redirects\n\tservers {\n\t\ttrusted_proxies static private_ranges\n\t}\n}\n'
    if [ -n "$single" ]; then
      printf '%s%s {\n%s\thandle /idp* {\n\t\treverse_proxy keycloak:8080\n\t}\n\thandle {\n\t\treverse_proxy admin:3000\n\t}\n}\n' "$prefix" "$admin" "$tls"
    else
      printf '%s%s {\n%s\treverse_proxy keycloak:8080\n}\n%s%s {\n%s\treverse_proxy admin:3000\n}\n' "$prefix" "$idp" "$tls" "$prefix" "$admin" "$tls"
    fi
    printf '%s%s {\n%s\treverse_proxy portal:3000\n}\n' "$prefix" "$portal" "$tls"
  } > caddy/Caddyfile
}

case "${1:-}" in
  init)
    DOMAIN=${2:?usage: deploy.sh init <domain> [--single-host] [--local]}; shift 2
    LOCAL=false; SINGLE=false
    for a in "$@"; do case "$a" in --local) LOCAL=true;; --single-host) SINGLE=true;; esac; done
    [ -f .env ] && { echo ".env exists; remove it to start over"; exit 1; }
    if $LOCAL; then SCHEME=http; PREFIX=http://; HTTPS=false; COOKIE=false; else SCHEME=https; PREFIX=; HTTPS=true; COOKIE=true; fi
    if $SINGLE; then ADMIN=$DOMAIN; PORTAL=www.$DOMAIN; IDP=$DOMAIN; KCPATH=/idp; IDPURL=$SCHEME://$DOMAIN/idp; ALIAS=id.$DOMAIN
    else ADMIN=admin.$DOMAIN; PORTAL=app.$DOMAIN; IDP=id.$DOMAIN; KCPATH=; IDPURL=$SCHEME://id.$DOMAIN; ALIAS=$IDP; fi
    SECRET=$(pw)
    sed -e "s|^RC_DOMAIN=.*|RC_DOMAIN=$DOMAIN|" -e "s|^RC_SCHEME=.*|RC_SCHEME=$SCHEME|" -e "s|^RC_SITE_PREFIX=.*|RC_SITE_PREFIX=$PREFIX|" \
        -e "s|^RC_ADMIN_HOST=.*|RC_ADMIN_HOST=$ADMIN|" -e "s|^RC_PORTAL_HOST=.*|RC_PORTAL_HOST=$PORTAL|" -e "s|^RC_IDP_HOST=.*|RC_IDP_HOST=$IDP|" -e "s|^RC_IDP_ALIAS=.*|RC_IDP_ALIAS=$ALIAS|" \
        -e "s|^RC_KC_PATH=.*|RC_KC_PATH=$KCPATH|" -e "s|^RC_IDP_URL=.*|RC_IDP_URL=$IDPURL|" -e "s|^RC_ADMIN_URL=.*|RC_ADMIN_URL=$SCHEME://$ADMIN|" -e "s|^RC_PORTAL_URL=.*|RC_PORTAL_URL=$SCHEME://$PORTAL|" \
        -e "s|^RC_REQUIRE_HTTPS=.*|RC_REQUIRE_HTTPS=$HTTPS|" -e "s|^RC_COOKIE_SECURE=.*|RC_COOKIE_SECURE=$COOKIE|" \
        -e "s|^PG_SUPERUSER_PASSWORD=.*|PG_SUPERUSER_PASSWORD=$(pw)|" -e "s|^PG_MIGRATOR_PASSWORD=.*|PG_MIGRATOR_PASSWORD=$(pw)|" \
        -e "s|^PG_APP_PASSWORD=.*|PG_APP_PASSWORD=$(pw)|" -e "s|^PG_WORKER_PASSWORD=.*|PG_WORKER_PASSWORD=$(pw)|" \
        -e "s|^KC_DB_PASSWORD=.*|KC_DB_PASSWORD=$(pw)|" -e "s|^KC_ADMIN_PASSWORD=.*|KC_ADMIN_PASSWORD=$(pw)|" -e "s|^KC_CLIENT_SECRET=.*|KC_CLIENT_SECRET=$SECRET|" \
        -e "s|^SESSION_ENC_KEY=.*|SESSION_ENC_KEY=$(rnd)|" -e "s|^CUSTOMER_TOKEN_KEY=.*|CUSTOMER_TOKEN_KEY=$(rnd)|" \
        -e "s|^CUSTOMER_ENC_KEY=.*|CUSTOMER_ENC_KEY=$(rnd)|" -e "s|^CUSTOMER_INDEX_KEY=.*|CUSTOMER_INDEX_KEY=$(rnd)|" \
        -e "s|^CREDIT_ENC_KEY=.*|CREDIT_ENC_KEY=$(rnd)|" -e "s|^CREDIT_INDEX_KEY=.*|CREDIT_INDEX_KEY=$(rnd)|" \
        -e "s|^S3_ACCESS_KEY=.*|S3_ACCESS_KEY=$(pw)|" -e "s|^S3_SECRET_KEY=.*|S3_SECRET_KEY=$(pw)|" -e "s|^METRICS_TOKEN=.*|METRICS_TOKEN=$(pw)|" \
        .env.example | sed -E '/^[A-Z_]+=/ s/[[:space:]]+#.*$//' > .env
    chmod 600 .env
    python3 make-realm.py "$SCHEME://$ADMIN" "$SECRET" true
    write_caddy
    echo "wrote .env (secrets are random; keep it safe: it is the only copy of the encryption keys)"
    echo "panel:  $SCHEME://$ADMIN     customers:  $SCHEME://$PORTAL     identity admin:  $IDPURL/admin  (user admin, password: $(envget KC_ADMIN_PASSWORD))"
    ;;
  use-cert)
    [ -f .env ] || { echo "run init first"; exit 1; }
    mkdir -p certs
    cp "${2:?usage: deploy.sh use-cert <fullchain.pem> <private-key.pem>}" certs/fullchain.pem
    cp "${3:?usage: deploy.sh use-cert <fullchain.pem> <private-key.pem>}" certs/privkey.pem
    chmod 600 certs/privkey.pem
    write_caddy
    echo "certificate installed; if the stack is running:  docker compose -f compose.staging.yaml --env-file .env restart caddy"
    ;;
  up) $C up -d --build ;;
  up-offline) $C up -d --no-build --pull never ;;   # images loaded by load-images.sh (no registry needed)
  seed-demo) $C --profile seed run --rm --no-deps seeder ;;   # a sample store with products, sales, customers and credit; safe to repeat (it skips if present)
  status) $C ps ;;
  logs) shift; $C logs --tail 200 -f "$@" ;;
  demo-code) $C logs --tail 50 api | grep "DEMO OTP" | tail -5 ;;
  down) $C down ;;
  reset) read -r -p "This DELETES the database and all data. Type yes: " a; [ "$a" = yes ] && $C down -v ;;
  *) sed -n 2,10p "$0" ;;
esac
