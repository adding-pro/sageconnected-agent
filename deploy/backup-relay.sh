#!/usr/bin/env bash
# Copia de seguridad diaria del volumen de datos del relay (relay.db y manifiesto de actualización).
# Detiene el relay unos segundos para que la copia de SQLite sea consistente; los agentes reconectan solos.
# Uso (root, desde cron):  15 3 * * *  /usr/local/sbin/backup-relay.sh
set -euo pipefail

RELAY_DIR="${RELAY_DIR:-/srv/sageconnected-relay}"
VOLUME="${VOLUME:-sageconnected-relay_relay-data}"
IMAGE="${IMAGE:-sageconnected-relay:1.0.0}"
BACKUP_ROOT="${BACKUP_ROOT:-/srv/backups/sageconnected-relay}"
KEEP_DAYS="${KEEP_DAYS:-14}"

dest="$BACKUP_ROOT/$(date +%F)"
umask 077
mkdir -p "$dest"
chmod 700 "$BACKUP_ROOT"

cd "$RELAY_DIR"
docker compose stop relay >/dev/null 2>&1
trap 'docker compose start relay >/dev/null 2>&1' EXIT
docker run --rm --user 0 --network none --entrypoint sh \
  -v "$VOLUME":/data:ro -v "$dest":/backup "$IMAGE" -c 'cp -a /data/. /backup/'
docker compose start relay >/dev/null 2>&1
trap - EXIT

tar -czf "$dest.tar.gz" -C "$BACKUP_ROOT" "$(basename "$dest")"
chmod 600 "$dest.tar.gz"
rm -rf "$dest"
find "$BACKUP_ROOT" -maxdepth 1 -name '*.tar.gz' -mtime +"$KEEP_DAYS" -delete
echo "Copia del relay: $dest.tar.gz"
