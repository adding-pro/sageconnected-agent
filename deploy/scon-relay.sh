#!/usr/bin/env bash
# Administración del relay de SageConnected Online desde el propio servidor.
#
#   scon-relay alta "Nombre del cliente" <contenedor-sageconnected>
#   scon-relay lista
#   scon-relay ver <id-agente>
#   scon-relay nuevo-codigo <id-agente>
#   scon-relay desactiva <id-agente>
#   scon-relay activa <id-agente>
#   scon-relay ip-libre
#
# Lee el token de administración de $RELAY_DIR/.env (nunca lo muestra) y habla con la API de
# administración, que solo escucha en 127.0.0.1 del servidor.
set -euo pipefail

RELAY_DIR="${RELAY_DIR:-/srv/sageconnected-relay}"
ADMIN_URL="${ADMIN_URL:-http://127.0.0.1:18481/admin}"
TUNNEL_NETWORK="${TUNNEL_NETWORK:-sconline-tunnel}"
RELAY_TUNNEL_IP="${RELAY_TUNNEL_IP:-10.143.31.10}"

die() { echo "Error: $*" >&2; exit 1; }

load_token() {
  [[ -r "$RELAY_DIR/.env" ]] || die "no se puede leer $RELAY_DIR/.env"
  RELAY_ADMIN_TOKEN="$(sed -n 's/^RELAY_ADMIN_TOKEN=//p' "$RELAY_DIR/.env")"
  [[ -n "$RELAY_ADMIN_TOKEN" ]] || die "RELAY_ADMIN_TOKEN vacío en $RELAY_DIR/.env"
}

api() { # método ruta [json]
  local method="$1" path="$2" body="${3:-}"
  local args=(-sS -X "$method" -H "Authorization: Bearer $RELAY_ADMIN_TOKEN" -w '\n%{http_code}')
  [[ -n "$body" ]] && args+=(-H 'Content-Type: application/json' --data "$body")
  local out code
  out="$(curl "${args[@]}" "$ADMIN_URL$path")"
  code="${out##*$'\n'}"
  out="${out%$'\n'*}"
  if [[ "$code" != 2* ]]; then
    die "la API respondió $code: $out"
  fi
  printf '%s' "$out"
}

# IP del contenedor en la red del túnel; exige que sea fija (ipv4_address en su docker-compose.yml),
# porque la lista de orígenes permitidos del agente se basa en ella.
container_ip() {
  local name="$1" ip static
  docker inspect "$name" >/dev/null 2>&1 || die "no existe el contenedor '$name' (vea 'docker ps')"
  ip="$(docker inspect "$name" --format "{{with index .NetworkSettings.Networks \"$TUNNEL_NETWORK\"}}{{.IPAddress}}{{end}}")"
  [[ -n "$ip" ]] || die "'$name' no está en la red $TUNNEL_NETWORK. Añádala a su docker-compose.yml con una ipv4_address fija (vea 'scon-relay ip-libre')."
  static="$(docker inspect "$name" --format "{{with index .NetworkSettings.Networks \"$TUNNEL_NETWORK\"}}{{with .IPAMConfig}}{{.IPv4Address}}{{end}}{{end}}")"
  [[ -n "$static" ]] || die "'$name' tiene la IP $ip en $TUNNEL_NETWORK pero no es fija: póngala como ipv4_address en su docker-compose.yml y recree el contenedor."
  printf '%s' "$ip"
}

print_agent() {
  python3 -c '
import json, sys
a = json.load(sys.stdin)
a = a.get("agent", a)
check = a.get("lastSqlCheck") or {}
rows = [
  ("Agente", a["agentId"]), ("Cliente", a["displayName"]), ("Puerto", a["port"]),
  ("Orígenes permitidos", ", ".join(a["allowedSources"])), ("Activo", "sí" if a["enabled"] else "NO"),
  ("Dado de alta", "sí" if a["enrolled"] else "pendiente del código"),
  ("Conectado", "sí desde %s" % a["connectedSince"] if a["online"] else "no (última vez: %s)" % (a.get("lastSeen") or "nunca")),
  ("Equipo", a.get("machineName") or "-"), ("Versión", a.get("version") or "-"),
  ("Destino SQL", a.get("target") or "-"), ("Conexiones activas", a["activeStreams"]),
]
for k, v in rows: print("  %-22s %s" % (k + ":", v))
'
}

cmd="${1:-}"; shift || true
case "$cmd" in
  alta)
    [[ $# -eq 2 ]] || die 'uso: scon-relay alta "Nombre del cliente" <contenedor-sageconnected>'
    load_token
    ip="$(container_ip "$2")"
    body="$(python3 -c 'import json,sys; print(json.dumps({"displayName": sys.argv[1], "allowedSources": [sys.argv[2] + "/32"]}))' "$1" "$ip")"
    res="$(api POST /agents "$body")"
    printf '%s' "$res" | python3 -c '
import json, sys
r = json.load(sys.stdin)
print("Cliente dado de alta.\n")
print("  Código para el cliente:  %s" % r["enrollmentCodeWithHost"])
print("  Caduca:                  %s (un solo uso)" % r["expiresAt"][:16].replace("T", " "))
print("  Agente:                  %s" % r["agentId"])'
    port="$(printf '%s' "$res" | python3 -c 'import json,sys; print(json.load(sys.stdin)["port"])')"
    echo "  Servidor SQL en SageConnected:  $RELAY_TUNNEL_IP,$port"
    ;;
  lista)
    load_token
    api GET /agents | python3 -c '
import json, sys
agents = json.load(sys.stdin)
print("%-18s %-6s %-9s %-10s %-16s %s" % ("AGENTE", "PUERTO", "ESTADO", "CONECTADO", "EQUIPO", "CLIENTE"))
for a in agents:
    print("%-18s %-6s %-9s %-10s %-16s %s" % (a["agentId"], a["port"], "activo" if a["enabled"] else "INACTIVO",
        "sí" if a["online"] else ("no" if a["enrolled"] else "pendiente"), (a.get("machineName") or "-")[:16], a["displayName"]))'
    ;;
  ver)
    [[ $# -eq 1 ]] || die "uso: scon-relay ver <id-agente>"
    load_token; api GET "/agents/$1" | print_agent ;;
  nuevo-codigo)
    [[ $# -eq 1 ]] || die "uso: scon-relay nuevo-codigo <id-agente>"
    load_token
    api POST "/agents/$1/rotate-enrollment" | python3 -c '
import json, sys
r = json.load(sys.stdin)
print("Nuevo código: %s (caduca %s). El anterior deja de valer." % (r["enrollmentCodeWithHost"], r["expiresAt"][:16].replace("T", " ")))'
    ;;
  desactiva|activa)
    [[ $# -eq 1 ]] || die "uso: scon-relay $cmd <id-agente>"
    load_token
    [[ "$cmd" == desactiva ]] && action=disable || action=enable
    api POST "/agents/$1/$action" >/dev/null
    echo "Agente $1: $([[ $action == disable ]] && echo 'desactivado (se cierra su túnel y su puerto)' || echo 'activado')." ;;
  ip-libre)
    used="$(docker network inspect "$TUNNEL_NETWORK" --format '{{range .Containers}}{{.IPv4Address}} {{end}}')"
    subnet="$(docker network inspect "$TUNNEL_NETWORK" --format '{{(index .IPAM.Config 0).Subnet}}')"
    prefix="${subnet%.*}"
    for i in $(seq 20 250); do
      if [[ " $used " != *" $prefix.$i/"* ]]; then echo "$prefix.$i"; exit 0; fi
    done
    die "no quedan IP libres en $subnet" ;;
  *)
    sed -n '2,12p' "$0" | sed 's/^# \{0,1\}//'
    exit 2 ;;
esac
