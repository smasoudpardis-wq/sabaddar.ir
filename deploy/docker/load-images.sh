#!/usr/bin/env bash
# On the server: loads the images that bundle.sh saved.   ./load-images.sh <path to retailcloud-images.tar.gz>
set -euo pipefail
gunzip -c "${1:?usage: load-images.sh retailcloud-images.tar.gz}" | docker load
