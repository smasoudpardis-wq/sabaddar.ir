#!/usr/bin/env bash
# Run this on a machine WITH free internet access and Docker (your laptop, or a server outside Iran). It builds every image, pulls the base images and
# writes two files you copy to the Iranian server, which then needs no registry and no package mirror at all:
#   retailcloud-images.tar.gz   all images (docker save)          retailcloud-deploy.tar.gz   the deploy folder and the two files it reads from the repo
# On the server:   tar xzf retailcloud-deploy.tar.gz && cd deploy/docker && ./load-images.sh ../../retailcloud-images.tar.gz && ./deploy.sh init <domain> && ./deploy.sh up-offline
set -euo pipefail
cd "$(dirname "$0")"
ROOT="$(cd ../.. && pwd)"
E=.env.example
C="docker compose -f compose.staging.yaml --env-file $E --profile seed"
$C build
$C pull postgres valkey keycloak caddy   # no object store in the default bundle (see README)
IMAGES=$($C config --images | sort -u)
echo "saving: $IMAGES"
# shellcheck disable=SC2086
docker save $IMAGES | gzip > "$ROOT/retailcloud-images.tar.gz"
tar -C "$ROOT" --exclude='deploy/docker/.env' --exclude='deploy/docker/realm' --exclude='deploy/docker/caddy' --exclude='deploy/docker/certs' -czf "$ROOT/retailcloud-deploy.tar.gz" \
  deploy/docker docs/05-data/sql/00_bootstrap_superuser.sql src/backend/dev/keycloak/merchant-realm.json
ls -lh "$ROOT"/retailcloud-images.tar.gz "$ROOT"/retailcloud-deploy.tar.gz
