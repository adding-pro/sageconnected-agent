# Despliegue y operación del relay de SageConnected Online

Guía para instalar y operar **SageConnected Relay** en un servidor Linux de Adding, dar de alta clientes y publicar
actualizaciones del agente. El protocolo está descrito en [TUNNEL.md](TUNNEL.md) y el modelo de seguridad en
[SECURITY.md](../SECURITY.md).

En los ejemplos, el nombre público del relay es `relay.example.com`, el repositorio está clonado en
`/opt/sageconnected-relay` y los comandos se ejecutan como `root` (por ejemplo, tras `sudo -i`).

## Arquitectura y puertos

```text
Internet ──443──► Nginx (TLS, Let's Encrypt) ──► 127.0.0.1:8080 ──► contenedor sageconnected-relay
                                                                       │ IP fija 172.30.0.10
Administrador (en el propio servidor) ──► 127.0.0.1:8081 (API admin) ──┘ red Docker "sconline-tunnel"
                                                                       │
Contenedor SageConnected del cliente (172.30.0.21) ──► 172.30.0.10:20000 (puerto de túnel del cliente)
                                                    └► 172.30.0.10:8082 (estado de su agente)
```

| Puerto | Dónde escucha | Quién lo usa |
|---|---|---|
| 8080 (público) | `0.0.0.0:8080` en el contenedor, publicado solo en `127.0.0.1:8080` del host | Nginx: WebSocket de los agentes, alta y manifiesto de actualización. |
| 8081 (administración) | `0.0.0.0:8081` en el contenedor, publicado solo en `127.0.0.1:8081` del host | Administradores desde el propio servidor. Exige token y origen permitido. |
| 8082 (estado) | `172.30.0.10:8082`, no publicado | Contenedores SageConnected, cada uno solo para su puerto. |
| 20000-20999 (túnel) | `172.30.0.10`, no publicados | Un puerto por cliente; solo lo puede usar su contenedor SageConnected. |

Como las escuchas pública y de administración usan `0.0.0.0` dentro del contenedor, también son alcanzables desde
la red `sconline-tunnel`; la API de administración sigue protegida por el token y por `AdminAllowedSources`, y cada
ruta solo responde en el puerto de su zona.

## 1. Requisitos previos

- Servidor Linux con **Docker Engine** y el **plugin de Compose** (`docker compose version`).
- **Nginx** y **Certbot** instalados en el host.
- Un registro **DNS** `A` (y `AAAA` si usa IPv6) de `relay.example.com` que apunte al servidor.
- Cortafuegos del servidor: entrada TCP 80 y 443 (además de su acceso de administración). Los puertos 8080 y 8081 no
  deben abrirse: Docker los publica solo en `127.0.0.1`.
- Acceso a Internet para construir la imagen (imágenes de `mcr.microsoft.com` y paquetes NuGet).
- El repositorio clonado:

```bash
git clone <url-del-repositorio> /opt/sageconnected-relay
```

## 2. Red Docker interna

Una sola vez en el servidor:

```bash
docker network create --subnet 172.30.0.0/24 sconline-tunnel
docker network inspect sconline-tunnel --format '{{(index .IPAM.Config 0).Gateway}}'   # 172.30.0.1
```

En esta red el relay usa la IP fija `172.30.0.10` y cada contenedor SageConnected tendrá su propia IP fija. Asigne
IP fijas a **todos** los contenedores que conecte a esta red y lleve un registro de cuál es de cada cliente: el
aislamiento entre clientes se basa en la IP de origen. No use `172.30.0.1` (puerta de enlace) ni `172.30.0.10`.

## 3. Token de administración

El relay **no arranca** sin un token de administración de al menos 32 caracteres en `RELAY_ADMIN_TOKEN`. Guárdelo
en un fichero `.env` junto al fichero de Compose, legible solo por `root`, y además en su gestor de secretos:

```bash
cd /opt/sageconnected-relay/deploy
umask 077
printf 'RELAY_ADMIN_TOKEN=%s\n' "$(openssl rand -hex 32)" > .env
chmod 600 .env
```

No añada nunca `.env` al repositorio.

## 4. Revisar `docker-compose.relay.yml`

El relay se configura con variables de entorno `Relay__<Opción>` (las listas, con índices: `__0`, `__1`…). Revise
estos valores en `deploy/docker-compose.relay.yml`:

| Variable | Valor de referencia | Qué revisar |
|---|---|---|
| `Relay__PublicBaseUrl` | `https://relay.example.com` | **Cámbielo** por su nombre real. Es la URL que se entrega a cada agente en el alta y la que acompaña al código (`SCON-…@relay.example.com`). Los agentes la guardan: no la cambie después. |
| `Relay__TunnelBindAddress` | `172.30.0.10` | Debe coincidir con `ipv4_address` del servicio. Nunca `0.0.0.0` ni `::`: el relay se niega a arrancar. |
| `Relay__StatusListen` | `172.30.0.10:8082` | Escucha de estado, solo en la red interna (tampoco admite `0.0.0.0`). |
| `Relay__PublicListen` | `0.0.0.0:8080` | Escucha pública dentro del contenedor; en `ports` se publica solo como `127.0.0.1:8080:8080`. |
| `Relay__AdminListen` | `0.0.0.0:8081` | API de administración; en `ports` solo `127.0.0.1:8081:8081`. Al arrancar el relay avisa de que no escucha en loopback: es lo esperado en este despliegue. |
| `Relay__AdminAllowedSources__0/1` | `127.0.0.1/32`, `172.30.0.1/32` | Orígenes admitidos por la API de administración, además del token. Hace falta la puerta de enlace `172.30.0.1` porque las peticiones que hace a `127.0.0.1:8081` desde el host entran en el contenedor con esa IP de origen. |
| `Relay__TrustedProxies__0/1` | `172.30.0.1/32`, `127.0.0.1/32` | Proxies cuya cabecera `X-Real-IP` se acepta. Por la misma razón que en el punto anterior, las peticiones de Nginx llegan desde `172.30.0.1`; sin esta entrada los logs mostrarían `172.30.0.1` como IP de todos los agentes y el límite de 10 altas por minuto se aplicaría a todos los clientes juntos. Esta cabecera solo se usa para logs, `remoteAddress` y ese límite, nunca para aislar clientes. |
| `Relay__PortRangeStart` / `PortRangeEnd` | `20000` / `20999` | Rango de puertos de túnel (1000 clientes). No puede solaparse con 8080-8082. No se publica en el host. |
| `Relay__DatabasePath` | `/data/relay.db` | Base de datos SQLite en el volumen `relay-data`. |
| `Relay__UpdateManifestPath` | `/data/update-manifest.json` | Manifiesto firmado de la última versión del agente. |
| `Relay__MinAgentVersion` | `1.0.0` | Versión mínima admitida; las anteriores reciben HTTP 426. |

Las listas (`AdminAllowedSources`, `TrustedProxies`) sustituyen por completo al valor por defecto (solo
loopback). Si cambia la red Docker, actualice las dos con la nueva puerta de enlace.

Otras opciones, con sus valores por defecto: `Relay__MaxStreamsPerAgent` (32), `Relay__OpenTimeoutSeconds` (15),
`Relay__StreamIdleTimeoutMinutes` (30) y `Relay__EnrollmentCodeValidityDays` (7).

El fichero de Compose ya endurece el contenedor: usuario sin privilegios, sistema de ficheros de solo lectura,
`cap_drop: ALL`, `no-new-privileges` y rotación de logs de Docker (10 ficheros de 20 MB).

## 5. Construir y arrancar

```bash
cd /opt/sageconnected-relay/deploy
docker compose -f docker-compose.relay.yml up -d --build
docker compose -f docker-compose.relay.yml ps
docker logs --tail 50 sageconnected-relay
```

Si prefiere que systemd gestione el Compose, siga [deploy/systemd-notes.md](../deploy/systemd-notes.md).

### Si el relay no arranca

El relay se niega a arrancar con una configuración insegura o incompleta: escribe el motivo en la salida de error
y termina con código 2. Como el contenedor tiene `restart: unless-stopped`, lo verá en estado *Restarting*:

```bash
docker compose -f docker-compose.relay.yml ps
docker logs --tail 20 sageconnected-relay
```

Mensajes posibles:

```text
Configuración del relay no válida. Falta el token de administración: defina RELAY_ADMIN_TOKEN con al menos 32 caracteres aleatorios.
Configuración del relay no válida. Relay:TunnelBindAddress no puede ser 0.0.0.0 ni '::': los puertos de túnel solo se abren en la red interna.
Configuración del relay no válida. Relay:TunnelBindAddress debe ser la IP interna de la red Docker (por ejemplo 172.30.0.10).
Configuración del relay no válida. Relay:StatusListen no puede usar 0.0.0.0 ni '::': el estado solo se publica en la red interna.
Configuración del relay no válida. Relay:PublicBaseUrl debe ser la URL pública del relay (https://...).
Configuración del relay no válida. Los puertos de servicio no pueden estar dentro del rango de puertos de túnel.
```

Si `RELAY_ADMIN_TOKEN` ni siquiera está definido, es `docker compose` quien se niega a crear el contenedor, con un
error que contiene `required variable RELAY_ADMIN_TOKEN is missing a value`. Si `TunnelBindAddress` no coincide con
la IP del contenedor, el relay arranca pero no puede abrir los puertos de túnel: verá
`No se pudo abrir el puerto 172.30.0.10:<puerto> del agente …` en el log.

## 6. Nginx y certificado (Certbot)

`deploy/nginx-relay.conf` contiene el vhost completo. Como hace referencia a un certificado que aún no existe,
primero se obtiene el certificado con un vhost provisional que solo atiende el reto ACME:

```bash
DOMAIN=relay.example.com          # su nombre real
mkdir -p /var/www/certbot

# 1) Vhost provisional (puerto 80) para el reto de Let's Encrypt
cat > /etc/nginx/sites-available/$DOMAIN-acme <<EOF
server {
    listen 80;
    listen [::]:80;
    server_name $DOMAIN;
    location /.well-known/acme-challenge/ { root /var/www/certbot; }
}
EOF
ln -s /etc/nginx/sites-available/$DOMAIN-acme /etc/nginx/sites-enabled/
nginx -t && systemctl reload nginx
certbot certonly --webroot -w /var/www/certbot -d $DOMAIN

# 2) Vhost definitivo
rm /etc/nginx/sites-enabled/$DOMAIN-acme
sed "s/relay\.example\.com/$DOMAIN/g" /opt/sageconnected-relay/deploy/nginx-relay.conf > /etc/nginx/sites-available/$DOMAIN
ln -s /etc/nginx/sites-available/$DOMAIN /etc/nginx/sites-enabled/
nginx -t && systemctl reload nginx
```

Si ya usa el plugin de Nginx de Certbot, `certbot certonly --nginx -d $DOMAIN` también sirve para el paso 1. No
ejecute `certbot --nginx` (sin `certonly`) sobre este vhost: reescribiría su configuración. Las renovaciones usan el
mismo *webroot*, que el vhost definitivo sigue sirviendo; añada el *deploy hook* que recarga Nginx descrito en
[deploy/systemd-notes.md](../deploy/systemd-notes.md#renovación-del-certificado).

Qué hace el vhost y por qué:

- **Solo publica lo imprescindible:** `/agent/v1/connect` (WebSocket), `/agent/v1/enroll`, `/agent/v1/update` y
  `/healthz`. Todo lo demás devuelve 404: la API de administración y los puertos de túnel nunca pasan por Nginx.
- **WebSocket:** `proxy_http_version 1.1` y las cabeceras `Upgrade` y `Connection` (con el `map
  $http_upgrade $connection_upgrade`) son necesarias para que Nginx haga el *upgrade* a WebSocket. El `listen 443`
  no activa HTTP/2 porque el agente usa el *upgrade* de HTTP/1.1.
- **Tiempos:** `proxy_read_timeout` y `proxy_send_timeout` de 300 s. Nginx corta una conexión proxificada si pasa
  ese tiempo sin tráfico; como agente y relay se envían un `PING` cada 20 s, el WebSocket nunca está inactivo tanto
  tiempo y queda margen de sobra.
- **Sin búferes** (`proxy_buffering off`, `proxy_request_buffering off`) para que el tráfico TDS no sufra retrasos.
- **`X-Real-IP`:** IP real del agente para los logs y el límite de altas (ver `TrustedProxies` en el paso 4).
- `client_max_body_size 64k` (el alta es un JSON corto), TLS 1.2/1.3 y HSTS.

## 7. Verificación

```bash
curl -sS https://relay.example.com/healthz                                              # {"status":"ok"}
curl -sS -o /dev/null -w '%{http_code}\n' https://relay.example.com/agent/v1/connect   # 400: llega al relay (no es WebSocket)
curl -sS -o /dev/null -w '%{http_code}\n' https://relay.example.com/agent/v1/update    # 204 mientras no haya manifiesto
curl -sS -o /dev/null -w '%{http_code}\n' https://relay.example.com/admin/agents       # 404: la API no se publica

TOKEN=$(sed -n 's/^RELAY_ADMIN_TOKEN=//p' /opt/sageconnected-relay/deploy/.env)
curl -sS -H "Authorization: Bearer $TOKEN" http://127.0.0.1:8081/admin/agents          # [] en una instalación nueva
docker inspect --format '{{.State.Health.Status}}' sageconnected-relay                  # healthy
```

## 8. API de administración

Solo es accesible desde el propio servidor en `http://127.0.0.1:8081`, con el token en la cabecera
`Authorization: Bearer`. JSON en *camelCase*. Respuestas de error: `400` con `{"error":"…"}` (validación), `401` sin
cuerpo (token u origen no válidos; queda registrado) y `404` (agente inexistente).

```bash
TOKEN=$(sed -n 's/^RELAY_ADMIN_TOKEN=//p' /opt/sageconnected-relay/deploy/.env)
ADMIN=http://127.0.0.1:8081
```

### Vista de un agente

La mayoría de las respuestas devuelven esta vista (nunca incluye secretos):

```json
{
  "agentId": "agt-3f9k2m7q8x1d",
  "displayName": "Distribuciones Ejemplo, S.L.",
  "port": 20000,
  "allowedSources": ["172.30.0.21/32"],
  "enabled": true,
  "enrolled": true,
  "online": true,
  "activeStreams": 2,
  "createdAt": "2026-12-01T09:12:44.512+00:00",
  "lastSeen": "2026-12-06T10:45:03.2210000+00:00",
  "version": "1.0.0",
  "connectedSince": "2026-12-06T08:02:17.1180000+00:00",
  "remoteAddress": "203.0.113.45",
  "machineName": "SRV-SAGE",
  "os": "Microsoft Windows 10.0.20348",
  "target": "SRV-SAGE:1433",
  "lastSqlCheck": {
    "ok": true,
    "checkedAt": "2026-12-06T08:02:16.9010000+00:00",
    "detail": "SQL Server 2019 (15.0.4153.1), cifrado disponible"
  }
}
```

| Campo | Significado |
|---|---|
| `enrolled` | El agente ya canjeó un código de alta y tiene secreto. |
| `online`, `activeStreams`, `connectedSince` | Sesión actual (como mucho una por agente) y conexiones SQL abiertas. |
| `lastSeen` | Ahora, si está conectado; si no, la última vez que se vio. |
| `version` | Versión del agente conectado, o la última conocida. |
| `remoteAddress` | IP pública desde la que conecta el agente (la de `X-Real-IP` que envía Nginx, porque la puerta de enlace está en `TrustedProxies`). Si ve `172.30.0.1`, revise `TrustedProxies`. |
| `machineName`, `os`, `target`, `lastSqlCheck` | Datos del `HELLO` del agente: equipo, sistema, destino SQL (`host:puerto`, solo informativo) y última comprobación SQL. Solo se rellenan mientras está conectado (si no, `null`). |

### `POST /admin/agents` — crear un agente

Cuerpo: `displayName` (obligatorio, hasta 100 caracteres; es el nombre que el cliente verá en el asistente),
`allowedSources` (obligatorio: IP o redes CIDR; no se admite `/0`) y `port` (opcional, dentro del rango y libre; si
se omite se asigna el primero libre).

```bash
curl -sS -X POST "$ADMIN/admin/agents" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"displayName":"Distribuciones Ejemplo, S.L.","allowedSources":["172.30.0.21"]}'
```

Respuesta `201 Created` (con cabecera `Location: /admin/agents/{id}`):

```json
{
  "agentId": "agt-3f9k2m7q8x1d",
  "port": 20000,
  "enrollmentCode": "SCON-7K2M-Q9XT-4HDP",
  "enrollmentCodeWithHost": "SCON-7K2M-Q9XT-4HDP@relay.example.com",
  "expiresAt": "2026-12-08T09:12:44.5120000+00:00",
  "agent": {
    "agentId": "agt-3f9k2m7q8x1d",
    "displayName": "Distribuciones Ejemplo, S.L.",
    "port": 20000,
    "allowedSources": ["172.30.0.21/32"],
    "enabled": true,
    "enrolled": false,
    "online": false,
    "activeStreams": 0,
    "createdAt": "2026-12-01T09:12:44.5120000+00:00",
    "lastSeen": null,
    "version": null,
    "connectedSince": null,
    "remoteAddress": null,
    "machineName": null,
    "os": null,
    "target": null,
    "lastSqlCheck": null
  }
}
```

El código de alta solo se muestra en esta respuesta (en la base de datos se guarda su hash). Es de un solo uso y
caduca a los 7 días (`expiresAt`). El puerto del agente se abre en ese momento.

### `GET /admin/agents` — listar

```bash
curl -sS "$ADMIN/admin/agents" -H "Authorization: Bearer $TOKEN"
```

Devuelve una lista de vistas de agente, por orden de creación. Con `jq`, por ejemplo:

```bash
curl -sS "$ADMIN/admin/agents" -H "Authorization: Bearer $TOKEN" \
  | jq -r '.[] | [.agentId, .port, .displayName, (if .online then "conectado" else "desconectado" end), .version] | @tsv'
```

### `GET /admin/agents/{id}` — consultar uno

```bash
curl -sS "$ADMIN/admin/agents/agt-3f9k2m7q8x1d" -H "Authorization: Bearer $TOKEN"
```

Devuelve la vista del agente o `404`.

### `PATCH /admin/agents/{id}` — cambiar nombre u orígenes

Ambos campos son opcionales; los que no se envían no cambian. El cambio de orígenes se aplica al momento.

```bash
curl -sS -X PATCH "$ADMIN/admin/agents/agt-3f9k2m7q8x1d" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"displayName":"Distribuciones Ejemplo, S.L.","allowedSources":["172.30.0.21","172.30.0.22"]}'
```

Devuelve la vista actualizada (`allowedSources` normalizado, por ejemplo `["172.30.0.21/32","172.30.0.22/32"]`).

### `POST /admin/agents/{id}/disable` y `/enable` — suspender o reactivar

```bash
curl -sS -X POST "$ADMIN/admin/agents/agt-3f9k2m7q8x1d/disable" -H "Authorization: Bearer $TOKEN"
curl -sS -X POST "$ADMIN/admin/agents/agt-3f9k2m7q8x1d/enable"  -H "Authorization: Bearer $TOKEN"
```

Ambos devuelven la vista del agente (`"enabled": false` / `true`). Al desactivar se cierra la sesión activa y el
puerto de túnel, y el agente recibe 403 al reconectar (reintenta cada 5 minutos). Al activar se vuelve a abrir el
puerto; el agente reconecta en su siguiente intento (como mucho 5 minutos, o al reiniciar el servicio). Mientras
está desactivado no se puede canjear un código de alta.

### `POST /admin/agents/{id}/rotate-enrollment` — código de alta nuevo

```bash
curl -sS -X POST "$ADMIN/admin/agents/agt-3f9k2m7q8x1d/rotate-enrollment" -H "Authorization: Bearer $TOKEN"
```

```json
{
  "enrollmentCode": "SCON-2RBV-K7ZW-9MTE",
  "enrollmentCodeWithHost": "SCON-2RBV-K7ZW-9MTE@relay.example.com",
  "expiresAt": "2026-12-13T11:02:09.4410000+00:00"
}
```

Anula los códigos pendientes del agente. El secreto actual **sigue siendo válido hasta que se canjee el código
nuevo**; en ese momento el relay genera un secreto nuevo, el anterior deja de valer y su sesión se cierra.

### `DELETE /admin/agents/{id}` — eliminar

```bash
curl -sS -X DELETE "$ADMIN/admin/agents/agt-3f9k2m7q8x1d" -H "Authorization: Bearer $TOKEN" -w '%{http_code}\n'
```

Devuelve `204`. Cierra la sesión y el puerto y borra el agente y sus códigos. El agente recibirá 401.

## 9. Alta de un cliente paso a paso

> **Atajo:** [`deploy/scon-relay.sh`](../deploy/scon-relay.sh), instalado como `/usr/local/sbin/scon-relay`, hace los
> pasos 3 y 6 sin manejar el token a mano: `scon-relay ip-libre` propone una IP para el paso 1,
> `scon-relay alta "Empresa" <contenedor>` crea el agente con la IP fija del contenedor como único origen permitido y
> muestra el código y el servidor SQL que hay que configurar, y `scon-relay lista` / `scon-relay ver <agente>` muestran
> el estado. Al cliente entréguele [INSTALACION-CLIENTE.md](INSTALACION-CLIENTE.md) junto con el código.

1. **Elija una IP fija libre** para el contenedor SageConnected del cliente en `172.30.0.0/24` (por ejemplo
   `172.30.0.21`) y anótela en su registro de IP.
2. **Conecte el contenedor a la red** `sconline-tunnel` con esa IP. En su Compose:

   ```yaml
   services:
     sageconnected:
       # ... resto de la definición del contenedor del cliente ...
       networks:
         default: {}
         sconline-tunnel:
           ipv4_address: 172.30.0.21

   networks:
     sconline-tunnel:
       external: true
   ```

   o, con un contenedor ya creado: `docker network connect --ip 172.30.0.21 sconline-tunnel <contenedor>`.
3. **Cree el agente** con `allowedSources: ["172.30.0.21"]` (ver
   [`POST /admin/agents`](#post-adminagents--crear-un-agente)). Use como `displayName` el nombre de la empresa tal
   como el cliente lo reconocerá: el asistente se lo mostrará para que confirme. Anote `agentId`, `port` y
   `enrollmentCodeWithHost`.
4. **Entregue al cliente** el `enrollmentCodeWithHost` (de un solo uso, válido 7 días) y el instalador
   `SageConnectedAgent-Setup-X.Y.Z.exe` firmado, por un canal razonablemente seguro: hasta que se use, el código permite dar de alta un agente con la
   identidad de ese cliente.
5. **El cliente ejecuta el instalador** (ver [INSTALACION-CLIENTE.md](INSTALACION-CLIENTE.md)).
6. **Compruebe que está en línea:**

   ```bash
   curl -sS "$ADMIN/admin/agents/agt-3f9k2m7q8x1d" -H "Authorization: Bearer $TOKEN" \
     | jq '{enrolled, online, version, machineName, target, lastSqlCheck}'
   ```

   Debe ver `"enrolled": true`, `"online": true` y una `lastSqlCheck` correcta.
7. **Configure SageConnected** para usar como servidor SQL `172.30.0.10,<puerto>`, con el login SQL dedicado que haya
   creado el cliente. Con PDO `sqlsrv`:

   ```text
   sqlsrv:Server=172.30.0.10,20000;Database=<BASE_DE_DATOS_DE_SAGE>;Encrypt=true;TrustServerCertificate=true
   ```

   El cifrado (`Encrypt`) debe estar activado: es lo que protege el tráfico SQL de extremo a extremo. El certificado
   del SQL Server del cliente está emitido para su propio nombre (o es autofirmado) y no coincidirá con
   `172.30.0.10`, así que la validación del nombre fallaría. `TrustServerCertificate=true` lo evita, pero entonces el
   certificado no se valida (ver [SECURITY.md](../SECURITY.md#a-relay-comprometido)). Si su versión de ODBC Driver 18 y
   de `pdo_sqlsrv` admite `HostNameInCertificate`, es preferible indicar ahí el nombre del certificado y mantener la
   validación. En las opciones booleanas de `pdo_sqlsrv` use `true` (o `1`), que son los valores documentados.
8. **Pruebe la conexión** desde SageConnected y, si quiere, el estado (paso siguiente) desde el contenedor.

## 10. Estado del agente para SageConnected

Cada contenedor SageConnected puede consultar el estado de **su** agente:

```bash
curl -sS http://172.30.0.10:8082/status/20000
```

```json
{ "online": true, "lastSeen": "2026-12-06T10:45:03.2210000+00:00", "version": "1.0.0" }
```

Solo responde si la petición viene de un origen permitido para ese puerto; a cualquier otro (o si el puerto no
existe) le devuelve `404`. Úselo para mostrar "el agente está desconectado" en lugar de esperar a un error de SQL.
Además, mientras el agente está desconectado, las conexiones al puerto de túnel se cierran al instante (RST), sin
esperas. Ejemplo en PHP:

```php
$ctx = stream_context_create(['http' => ['timeout' => 2]]);
$json = @file_get_contents('http://172.30.0.10:8082/status/20000', false, $ctx);
$estado = $json === false ? null : json_decode($json, true);
if (!($estado['online'] ?? false)) {
    // Mostrar: "el agente está desconectado"
}
```

## 11. Reinstalar o mover el agente a otro equipo

1. Emita un código nuevo con
   [`rotate-enrollment`](#post-adminagentsidrotate-enrollment--código-de-alta-nuevo) y entréguelo al cliente.
2. El cliente ejecuta el asistente en el equipo nuevo con ese código y desinstala el agente del equipo anterior
   (`SageConnectedAgent.exe uninstall --purge`).
3. Al canjear el código, el relay genera un secreto nuevo y el del equipo anterior deja de valer. El puerto y
   `allowedSources` no cambian, así que no hay que tocar SageConnected.

Si el agente está desactivado, actívelo antes de que el cliente ejecute el asistente: con el agente desactivado el
alta falla (el código no se gasta y sirve en cuanto lo active). Si el código caduca sin usarse, emita otro.

Si sospecha que el secreto de un agente se ha filtrado (por ejemplo, sustituciones de sesión repetidas en los logs),
emita un código nuevo y pida al cliente que ejecute de nuevo el asistente; mientras tanto puede desactivar el agente.

## 12. Suspender o dar de baja un cliente

- **Suspensión temporal:** [`disable`](#post-adminagentsiddisable-y-enable--suspender-o-reactivar) y, para reanudar,
  `enable`.
- **Baja definitiva:**
  1. `DELETE /admin/agents/{id}`.
  2. Desconecte el contenedor SageConnected de la red (`docker network disconnect sconline-tunnel <contenedor>`) o
     elimínelo.
  3. Libere su IP en el registro. **No** reutilice una IP para otro cliente mientras algún agente la tenga en
     `allowedSources`.
  4. Pida al cliente que desinstale el agente (`uninstall --purge`).

## 13. Publicar una actualización del agente

Los agentes comprueban `/agent/v1/update` entre 5 y 10 minutos después de arrancar y luego cada 6 horas. Solo
instalan una versión si su manifiesto está firmado con la clave Ed25519 cuya parte pública se compiló en el agente
y el SHA-256 del fichero descargado coincide. El relay solo sirve el manifiesto: ni la clave privada ni el
ejecutable están en él.

### Una sola vez: generar las claves

En un equipo de confianza con el SDK de .NET 8:

```bash
dotnet run --project tools/ReleaseSigner -- keygen
```

Muestra la **clave privada** y la **clave pública** (Base64):

- La **privada** es el secreto que permite publicar ejecutables en todos los clientes: guárdela fuera de línea o
  como secreto `UPDATE_SIGNING_KEY` del sistema de integración continua. Nunca en el repositorio ni en el relay.
- La **pública** se guarda como variable `UPDATE_PUBLIC_KEY` y se compila en el agente con
  `-p:UpdatePublicKey=...`. Un agente compilado sin ella no se actualiza automáticamente.

Si pierde la clave privada o la cambia, los agentes existentes no aceptarán las versiones firmadas con la nueva:
habrá que actualizarlos a mano con un ejecutable que incluya la nueva clave pública.

### Cada versión con GitHub Actions

El flujo `.github/workflows/release.yml` se ejecuta al crear una etiqueta `vX.Y.Z`: compila el agente con la
versión de la etiqueta y la clave pública de la variable `UPDATE_PUBLIC_KEY`, genera `update-manifest.json` firmado
con el secreto `UPDATE_SIGNING_KEY` (apuntando al ejecutable de la release en GitHub) y crea la release **como
borrador**. Después:

1. Revise el borrador y **publíquelo**: hasta entonces la URL de descarga del manifiesto no existe.
2. Descargue `update-manifest.json` de la release y siga desde el paso 6 de la lista siguiente.

El paso de firma Authenticode del flujo está todavía comentado, a la espera del certificado de Adding. Si firma el
ejecutable con Authenticode fuera del flujo, su SHA-256 cambia: tendrá que volver a generar y firmar el manifiesto
(pasos 3 a 5) con el fichero ya firmado.

### Cada versión a mano

1. **Versión:** ajuste `<Version>` en `Directory.Build.props` (por ejemplo `1.2.0`). La versión del manifiesto debe
   ser exactamente la del ejecutable, con la forma `X.Y.Z`.
2. **Compile** el ejecutable con la clave pública:

   ```bash
   dotnet publish src/Agent/Agent.csproj -c Release -r win-x64 -p:UpdatePublicKey="$UPDATE_PUBLIC_KEY" -o publish
   ```

3. **Firme con Authenticode** `publish/SageConnectedAgent.exe` **antes** de calcular su hash: la firma Authenticode
   modifica el fichero.
4. **Suba el ejecutable** a una URL `https` accesible para los clientes (el relay no sirve ficheros). Si los
   clientes filtran su salida por destino, conviene usar un servidor estable y comunicárselo.
5. **Firme el manifiesto** (la clave privada se lee de una variable de entorno o de un fichero, nunca de un
   argumento; use rutas absolutas):

   ```bash
   export UPDATE_SIGNING_KEY='<clave privada>'   # mejor desde su gestor de secretos
   dotnet run --project tools/ReleaseSigner -- sign --key-env UPDATE_SIGNING_KEY \
     --version 1.2.0 --file /ruta/publish/SageConnectedAgent.exe \
     --url https://descargas.example.com/agent/1.2.0/SageConnectedAgent.exe \
     --out /ruta/update-manifest.json
   ```

   También admite `--key-file FICHERO` en lugar de `--key-env`. Puede comprobar el resultado con:

   ```bash
   dotnet run --project tools/ReleaseSigner -- verify --public-key "$UPDATE_PUBLIC_KEY" \
     --manifest /ruta/update-manifest.json --file /ruta/publish/SageConnectedAgent.exe
   ```

   El manifiesto tiene esta forma:

   ```json
   {
     "version": "1.2.0",
     "url": "https://descargas.example.com/agent/1.2.0/SageConnectedAgent.exe",
     "sha256": "<64 caracteres hexadecimales>",
     "signature": "<firma Ed25519 en Base64>"
   }
   ```

6. **Publíquelo en el relay** (el fichero debe ser legible por el usuario del contenedor):

   ```bash
   chmod 644 update-manifest.json
   docker cp update-manifest.json sageconnected-relay:/data/update-manifest.json
   curl -sS https://relay.example.com/agent/v1/update
   ```

   El relay recarga el manifiesto en cuanto cambia el fichero, sin reiniciar. Si el manifiesto no es válido, lo
   registra como error y responde `204`.
7. **Siga el despliegue** con `GET /admin/agents` (campo `version`). En unas 6 horas se habrán actualizado todos los
   agentes conectados con la actualización automática activa. Si una versión nueva no consigue conectar en 2
   minutos, el agente vuelve a la anterior y no la reintenta.

**Forzar una versión mínima.** Cuando la mayoría de los agentes estén actualizados, suba `Relay__MinAgentVersion` y
recree el contenedor (`docker compose -f docker-compose.relay.yml up -d`). Los agentes anteriores recibirán 426 y
reintentarán cada hora; como la consulta de actualizaciones no requiere autenticación, los que tengan la
actualización automática activa seguirán pudiendo actualizarse. Los demás necesitarán una actualización manual.

**Retirar una versión publicada.** Borre el manifiesto (`docker exec sageconnected-relay rm
/data/update-manifest.json`) para que no se instale en más agentes. Los agentes solo instalan versiones más nuevas
que la suya: para corregir los ya actualizados, publique una versión superior.

## 14. Logs

El relay escribe logs estructurados en JSON compacto (una línea por evento) en la salida estándar:

```bash
docker logs -f sageconnected-relay
docker logs --since 1h sageconnected-relay 2>&1 | jq -r '"\(."@t") \(."@l" // "Information") \(."@m")"'
```

Cada línea tiene `@t` (hora UTC), `@m` (mensaje), `@l` (nivel; se omite en *Information*) y las propiedades del
evento (`AgentId`, `Port`, `Client`…). Se registra, entre otras cosas:

- conexión y desconexión de agentes (IP, versión, equipo, destino SQL y última comprobación SQL);
- sustitución de una sesión por otra nueva del mismo agente;
- autenticaciones rechazadas (401), agentes desactivados (403) y versiones antiguas (426);
- puertos de túnel abiertos y cerrados, y **conexiones rechazadas por origen no autorizado**;
- cierre de cada stream con duración, bytes y resultado;
- cambios hechos con la API de administración y peticiones de administración rechazadas;
- altas completadas e intentos de alta con códigos no válidos.

**Nunca** se registran secretos de agentes, códigos de alta, el token de administración ni el contenido de las
conexiones. Docker conserva 10 ficheros de 20 MB por contenedor (ver `logging` en el Compose).

## 15. Copias de seguridad

> **Automático:** [`deploy/backup-relay.sh`](../deploy/backup-relay.sh), instalado en `/usr/local/sbin` y lanzado cada
> noche desde `/etc/cron.d/sageconnected-relay-backup`, hace la copia descrita aquí, la comprime con permisos solo para
> root y conserva 14 días. Lleve también esas copias fuera del servidor.

Todo el estado está en el volumen `relay-data`: `relay.db` (con sus ficheros `relay.db-wal` y `relay.db-shm`, porque
SQLite trabaja en modo WAL) y `update-manifest.json`. La base de datos solo contiene hashes, nunca secretos en claro,
pero trátela como confidencial (lista de clientes, puertos, IP).

Compose antepone el nombre del proyecto al del volumen; con los comandos de esta guía será `deploy_relay-data`
(compruébelo con `docker volume ls`). Para una copia consistente, detenga el relay unos segundos (los agentes
reconectan solos en menos de un minuto):

```bash
cd /opt/sageconnected-relay/deploy
VOL=deploy_relay-data
DEST=/var/backups/sageconnected-relay/$(date +%F)
mkdir -p "$DEST"
docker compose -f docker-compose.relay.yml stop relay
docker run --rm --user 0 --entrypoint sh -v "$VOL":/data:ro -v "$DEST":/backup sageconnected-relay:latest -c 'cp -a /data/. /backup/'
docker compose -f docker-compose.relay.yml start relay
```

Copiar solo `relay.db` con el relay en marcha puede perder los cambios recientes que aún estén en `relay.db-wal`.

Para restaurar:

```bash
docker compose -f docker-compose.relay.yml stop relay
docker run --rm --user 0 --entrypoint sh -v "$VOL":/data -v "$DEST":/backup:ro sageconnected-relay:latest \
  -c 'rm -f /data/relay.db-wal /data/relay.db-shm && cp -a /backup/. /data/ && chown -R app:app /data'
docker compose -f docker-compose.relay.yml start relay
```

Guarde aparte (no en el mismo servidor) el `.env` con el token de administración.

## 16. Monitorización

- **Disponibilidad externa:** compruebe `https://relay.example.com/healthz` (200, `{"status":"ok"}`) y la caducidad
  del certificado.
- **Salud del contenedor:** la imagen incluye un `HEALTHCHECK` cada 30 s;
  `docker inspect --format '{{.State.Health.Status}}' sageconnected-relay`.
- **Agentes:** consulte periódicamente `GET /admin/agents` y avise de los agentes `enabled` y `enrolled` que lleven
  tiempo con `online: false`, o con versiones atrasadas.
- **Alertas en los logs** (textos que conviene vigilar): `origen no autorizado`, `Autenticación de agente
  rechazada`, `se cierra la anterior` (sustituciones de sesión), `Petición de administración rechazada`,
  `Intento de alta con un código no válido`, `No se pudo abrir el puerto` y cualquier evento de nivel `Error`.
- **Capacidad:** espacio en disco (volumen y logs de Docker) y número de agentes frente al tamaño del rango de
  puertos.

## 17. Actualizar el relay

```bash
cd /opt/sageconnected-relay
git pull
cd deploy
docker compose -f docker-compose.relay.yml up -d --build
docker compose -f docker-compose.relay.yml ps
docker logs --since 5m sageconnected-relay
```

Al recrear el contenedor se cortan los túneles activos: las consultas en curso fallan y los agentes reconectan
solos (espera exponencial de 1 s a 60 s), normalmente en menos de un minuto. Hágalo en una franja de poco uso. El
estado se conserva en el volumen. Para volver atrás, haga `git checkout` de la versión anterior y repita el
`up -d --build`.

En lugar de construir la imagen en el servidor, puede usar la que publica el flujo de release en GitHub Container
Registry (`ghcr.io/<propietario>/sageconnected-relay:<versión>`): cambie `image:` en el Compose, quite la sección
`build:` y use `docker compose -f docker-compose.relay.yml pull` seguido de `up -d`.
