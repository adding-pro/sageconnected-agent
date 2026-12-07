# Protocolo del túnel de SageConnected (versión 1.0)

Este documento describe con precisión cómo se comunican el **agente** (servicio de Windows en la red del
cliente) y el **relay** (servidor en el VPS de SageConnected). Es la referencia para implementar, revisar o
auditar cualquiera de las dos partes. El código que lo implementa está en `src/Tunnel.Protocol`.

## 1. Visión general

```
 VPS de SageConnected                                          Red del cliente
┌─────────────────────────────────────────────┐               ┌──────────────────────────────────┐
│ SageConnected Online (Docker)               │               │ SageConnected Agent (servicio)   │
│   │ TCP a 172.30.0.10:20001                 │               │   │                              │
│   ▼                                         │   WebSocket   │   │ TCP al único destino         │
│ Relay ── puerto 20001 del agente A ◄────────┼── (wss, 443) ─┼───┘ configurado                  │
│       ── puerto 20002 del agente B          │   iniciado    │   ▼                              │
│ (escucha solo en 172.30.0.10)               │   por el      │ SQL Server (SERVIDOR\SAGE200)    │
└─────────────────────────────────────────────┘   agente      └──────────────────────────────────┘
```

* El agente **solo hace conexiones salientes**: abre un WebSocket seguro con el relay y no escucha en
  ningún puerto. En el cliente no hay que abrir puertos de entrada.
* Cada agente tiene un puerto TCP propio en el relay. Lo que entra por ese puerto viaja por el WebSocket
  y el agente lo entrega a **su único destino SQL**, fijado en su configuración local.
* El protocolo **no tiene ningún campo de destino**. El relay no puede pedir al agente que conecte con
  otra máquina u otro puerto: la trama OPEN es obligatoriamente vacía (sección 5).
* El túnel transporta bytes TCP sin interpretarlos. El agente no conoce credenciales SQL, no analiza el
  tráfico TDS y no lo registra. SageConnected Online inicia sesión en SQL Server con sus propias
  credenciales, como si estuviera en la red del cliente.

## 2. Alta del agente

1. Un administrador crea el agente en el relay (`POST /admin/agents`, sección 9). El relay asigna un
   `agentId` (`agt-` + 12 caracteres), un puerto y un **código de alta** `SCON-XXXX-XXXX-XXXX`:
   * 12 símbolos del alfabeto Crockford base32 (60 bits aleatorios). Al introducirlo se ignoran
     mayúsculas, espacios y guiones, y se aceptan `O` por `0` e `I`/`L` por `1`.
   * Un solo uso y 7 días de validez. El relay guarda solo su SHA-256.
   * Puede incluir el servidor: `SCON-XXXX-XXXX-XXXX@relay.example.com`.
2. El asistente del agente envía (siempre por HTTPS):

   ```http
   POST /agent/v1/enroll
   Content-Type: application/json

   {"enrollmentCode": "SCON-7K2M-Q9XT-4HDP", "machineName": "SERVIDOR-SAGE"}
   ```

3. Respuestas:

   | Código | Significado |
   |---|---|
   | 200 | `{"agentId": "agt-…", "agentSecret": "<43 caracteres base64url>", "relayHost": "relay.example.com"}` |
   | 400 | Código no válido, caducado o ya usado. El mensaje es siempre el mismo, para no dar pistas. |
   | 429 | Más de 10 intentos por minuto desde la misma IP. |

4. El canje es atómico: el código se marca como usado en la misma operación que lo valida. El secreto
   (32 bytes aleatorios) se genera en ese momento; el relay guarda `SHA-256(sal ‖ secreto)` con una sal
   aleatoria de 16 bytes. El agente lo cifra con DPAPI de máquina y lo guarda en `config.json`.
5. Volver a dar de alta un agente (rotar el código y canjearlo) sustituye el secreto: el anterior deja de
   funcionar.

## 3. Conexión

El agente abre un WebSocket:

```http
GET /agent/v1/connect HTTP/1.1
Host: relay.example.com
Upgrade: websocket
Authorization: Bearer <agentSecret>
X-Agent-Id: agt-7k2mq9xt4hdp
X-Agent-Version: 1.0.0
```

| Respuesta | Motivo | Qué hace el agente |
|---|---|---|
| 101 | Aceptado. | Envía HELLO (sección 4). |
| 400 | No es una petición WebSocket. | Reintento con espera exponencial. |
| 401 | Agente desconocido, sin alta o secreto incorrecto. | Reintento cada **5 minutos**. |
| 403 | Agente desactivado por un administrador. | Reintento cada **5 minutos**. |
| 426 | `X-Agent-Version` menor que la mínima del relay (`MinAgentVersion`) o no válida. | Reintento cada **hora**. |

* Espera exponencial entre reintentos: 1 s, 2 s, 4 s… hasta 60 s, con variación aleatoria (cada espera
  es un valor entre la mitad y el total del techo actual) para que muchos agentes no reconecten a la vez.
  Tras una conexión correcta la espera vuelve a 1 s.
* El relay acepta **una sola conexión por agente**. Si llega una nueva con credenciales válidas, la
  anterior se cierra con `ERROR replaced` y el hecho queda en el log del relay.
* Proxy: el agente puede salir por un proxy HTTP (opción `ProxyUrl`), usando CONNECT.
* TLS: el agente exige `https`/`wss` y valida el certificado. Solo con `--insecure-dev` (pruebas locales)
  admite `http` y no valida el certificado; en ese modo lo avisa en cada arranque.

## 4. Saludo

Tras el 101, el agente envía **HELLO** antes de 10 segundos. Las cargas útiles de control son JSON UTF-8
con nombres en camelCase.

```json
{
  "protocolMajor": 1,
  "protocolMinor": 0,
  "agentId": "agt-7k2mq9xt4hdp",
  "version": "1.0.0",
  "machineName": "SERVIDOR-SAGE",
  "os": "Microsoft Windows 10.0.20348",
  "target": "10.0.0.5:49712",
  "lastSqlCheck": { "ok": true, "checkedAt": "2026-03-01T09:00:00+00:00", "detail": "SQL Server 2019 (15.0.2000.0), cifrado disponible" }
}
```

`target` y `lastSqlCheck` son **solo informativos** (para el log del relay y el soporte): el relay no puede
cambiar el destino. `lastSqlCheck` es el resultado de la comprobación PRELOGIN que el agente hace contra su
SQL Server antes de cada conexión (sin credenciales, sección 10).

El relay comprueba que `protocolMajor` es el suyo y que `agentId` coincide con la cabecera, y responde:

```json
{
  "protocolMajor": 1,
  "protocolMinor": 0,
  "displayName": "Talleres Pérez S.L.",
  "latestAgentVersion": "1.1.0",
  "serverTime": "2026-03-01T09:00:00.123+00:00"
}
```

`latestAgentVersion` es la versión publicada en el manifiesto de actualización, o `null`. Si la versión
mayor no coincide, el relay envía `ERROR unsupported_protocol` con un mensaje que pide actualizar el agente
y cierra.

## 5. Tramas

Cada mensaje **binario** del WebSocket contiene exactamente una trama. Los mensajes de texto, o los mayores
de 65 541 bytes (5 + 64 KiB), cierran la conexión.

```
 0        1                    5
┌────────┬────────────────────┬──────────────────────────┐
│ tipo   │ streamId           │ carga útil               │
│ 1 byte │ 4 bytes big-endian │ 0 … 65 536 bytes         │
└────────┴────────────────────┴──────────────────────────┘
```

| Tipo | Nombre | Sentido | streamId | Carga útil |
|---|---|---|---|---|
| 0x01 | HELLO | agente → relay | 0 | JSON, 1–16 384 bytes |
| 0x02 | HELLO_ACK | relay → agente | 0 | JSON, 1–16 384 bytes |
| 0x03 | OPEN | relay → agente | ≥ 1 | **vacía (0 bytes)** |
| 0x04 | OPEN_OK | agente → relay | ≥ 1 | vacía |
| 0x05 | OPEN_FAIL | agente → relay | ≥ 1 | motivo UTF-8, 0–512 bytes |
| 0x06 | DATA | ambos | ≥ 1 | bytes del stream, 1–65 536 |
| 0x07 | WINDOW_UPDATE | ambos | ≥ 1 | incremento uint32 big-endian, 1 … 2³¹−1 |
| 0x08 | CLOSE | ambos | ≥ 1 | 1 byte (0 = FIN, 1 = ABORT) + motivo UTF-8 de hasta 512 bytes |
| 0x09 | PING | ambos | 0 | 8 bytes (marca de tiempo Unix en ms, big-endian) |
| 0x0A | PONG | ambos | 0 | los mismos 8 bytes del PING |
| 0x0B | ERROR | ambos | 0 | JSON `{"code": "…", "message": "…"}`, 1–16 384 bytes |

Cualquier trama que incumpla esta tabla (tipo desconocido, streamId 0 donde se exige ≥ 1 o al revés,
longitud fuera de rango, incremento 0, tipo de CLOSE desconocido) es un error `invalid_frame`: quien la
recibe envía ERROR y cierra la conexión.

HELLO y HELLO_ACK solo son válidos durante el saludo; recibirlos después es `unexpected_frame`.

## 6. Streams

Un stream es una conexión TCP de un cliente al puerto del agente en el relay.

1. El cliente conecta al puerto del agente. El relay comprueba la lista de orígenes permitidos
   (sección 8) y que el agente está conectado; si no, cierra el socket con RST.
2. El relay envía `OPEN(streamId)`. **Solo el relay abre streams**: un OPEN recibido por el relay es
   `unexpected_frame`. Los `streamId` empiezan en 1 y son estrictamente crecientes en cada conexión
   WebSocket; un OPEN con un id no creciente es `invalid_frame`.
3. El agente conecta por TCP con **su destino configurado** (timeout de 10 s) y responde:
   * `OPEN_OK` si lo consigue;
   * `OPEN_FAIL` con un motivo breve si no (servidor apagado, timeout, límite de streams alcanzado).
4. Si el agente no responde en 15 s, el relay da la apertura por fallida. En cualquier fallo, el relay
   cierra el socket del cliente con RST.
5. A partir de ahí, los bytes se copian en ambos sentidos como tramas DATA.

Tramas para un stream que **ya existió** y está cerrado se ignoran (puede haber tramas en tránsito). Tramas
para un id **que nunca se abrió** (mayor que el último OPEN) son `invalid_frame`.

### Cierre

| Evento TCP | Trama | Efecto en el otro extremo |
|---|---|---|
| El cliente o SQL Server cierra su lado de escritura (FIN) | `CLOSE` con FIN | `shutdown(Send)` del socket: semicierre, el otro sentido sigue abierto. |
| Error, RST o cierre abrupto | `CLOSE` con ABORT y motivo | El socket se cierra con RST. |

El stream termina cuando los dos sentidos han enviado FIN o cuando cualquiera envía ABORT. DATA recibido
después del FIN del otro extremo es `unexpected_frame`.

## 7. Control de flujo

Cada stream tiene una **ventana de crédito** de 256 KiB en cada sentido:

* El emisor solo puede tener en vuelo tantos bytes como crédito le quede. Con el crédito agotado deja de
  leer de su socket, y TCP frena al origen.
* El receptor, a medida que la aplicación consume datos, devuelve crédito con `WINDOW_UPDATE`. Lo envía
  cuando acumula al menos ¼ de la ventana (64 KiB) consumido, para no enviar una trama por cada lectura.
* Si un emisor envía más bytes que su crédito, o un WINDOW_UPDATE hace que el crédito supere 2³¹−1, el
  receptor envía `ERROR flow_control` y cierra la conexión.
* Además, cada conexión tiene un máximo de bytes recibidos y aún no leídos (por defecto, máximo de
  streams × 256 KiB). Superarlo también es `flow_control`.

Así, un SQL Server o un cliente lento no hace crecer la memoria del agente ni del relay, y un stream lento
no bloquea a los demás.

## 8. Puertos del relay y aislamiento

* Cada agente tiene un puerto TCP fijo dentro del rango configurado (por defecto 20000–20999).
* Los puertos de los agentes se abren **solo en `TunnelBindAddress`** (en producción, la IP del relay en la
  red Docker privada `sconline-tunnel`, por ejemplo 172.30.0.10). Si `TunnelBindAddress` es `0.0.0.0`, `::`
  o está vacía, el relay **se niega a arrancar**.
* Cada agente tiene una lista de orígenes permitidos (IP o CIDR; no se admite `/0`). Una conexión desde
  otra IP se cierra con RST, se registra un aviso y no llega al agente.
* Si el agente está desconectado, la conexión se cierra al instante con RST (el cliente SQL ve un error
  inmediato en lugar de esperar un timeout).
* Máximo de 32 streams simultáneos por agente (configurable). Por encima, nuevas conexiones reciben RST.
* `GET /status/{puerto}` (puerto de estado, sección 9) devuelve `{"online": true, "lastSeen": "…",
  "version": "1.0.0"}` solo si quien pregunta está en la lista de orígenes de ese puerto; si no, 404. Así
  SageConnected Online puede distinguir "agente desconectado" de "SQL Server caído".

## 9. Puertos HTTP del relay

| Zona | Por defecto | Rutas | Quién la usa |
|---|---|---|---|
| Pública | `0.0.0.0:8080` (detrás de Nginx con TLS) | `/agent/v1/connect`, `/agent/v1/enroll`, `/agent/v1/update`, `/healthz` | Agentes |
| Administración | `127.0.0.1:8081` | `/admin/agents…`, `/healthz` | Administradores, por túnel SSH |
| Estado | `TunnelBindAddress:8082` | `/status/{puerto}`, `/healthz` | SageConnected Online |

Una ruta pedida en una zona que no es la suya responde 404. La API de administración exige además
`Authorization: Bearer <RELAY_ADMIN_TOKEN>` (mínimo 32 caracteres) y que el origen esté en
`AdminAllowedSources`; si no, 401.

| Método y ruta | Descripción |
|---|---|
| `POST /admin/agents` | `{"displayName", "allowedSources": [...], "port"?}` → 201 con `agentId`, `port`, `enrollmentCode`, `enrollmentCodeWithHost`, `expiresAt`. |
| `GET /admin/agents` | Lista de agentes con estado (`online`, `enrolled`, `lastSeen`, `lastVersion`…). Nunca incluye secretos. |
| `GET /admin/agents/{id}` | Un agente. |
| `PATCH /admin/agents/{id}` | Cambia `displayName` y/o `allowedSources`. Se aplica al momento, sin reiniciar. |
| `POST /admin/agents/{id}/disable` · `/enable` | Desactiva (desconecta con `ERROR disabled`, y a partir de ahí 403) o reactiva. |
| `POST /admin/agents/{id}/rotate-enrollment` | Nuevo código de alta; el anterior deja de valer. |
| `DELETE /admin/agents/{id}` | Elimina el agente, cierra su puerto y su conexión. |

## 10. Mantenimiento de la conexión

* Cada extremo envía `PING` cada 20 s con su hora en milisegundos; el otro responde `PONG` con los
  mismos 8 bytes.
* Si durante 60 s no llega **ninguna** trama del otro extremo, la conexión se da por muerta: se envía
  `ERROR timeout`, se cierra y el agente reconecta.
* Un stream sin tráfico durante 30 minutos se cierra con ABORT (motivo `inactividad`).
* Comprobación SQL: antes de cada conexión con el relay, y bajo demanda desde el asistente
  (`SageConnectedAgent.exe test`), el agente abre una conexión TCP con su destino y envía un paquete TDS
  **PRELOGIN** (tipo 0x12) con versión, cifrado OFF, sin instancia y sin MARS. La respuesta (tipo 0x04)
  le indica la versión de SQL Server y su política de cifrado. No hay inicio de sesión ni credenciales.

## 11. Errores

`ERROR` es siempre la última trama: después, quien la envía cierra el WebSocket.

| Código | Cuándo |
|---|---|
| `invalid_frame` | Trama mal formada o para un stream que nunca existió; HELLO con un `agentId` que no coincide. |
| `flow_control` | Se superó la ventana de un stream o el máximo de datos pendientes de la conexión. |
| `unexpected_frame` | Trama válida en un momento no válido (OPEN hacia el relay, HELLO fuera del saludo, DATA tras FIN). |
| `unsupported_protocol` | Versión mayor del protocolo distinta. |
| `replaced` | Otra conexión del mismo agente ha sustituido a esta. |
| `disabled` | Un administrador ha desactivado el agente. |
| `shutdown` | Parada ordenada del relay o del servicio del agente. |
| `timeout` | 60 s sin recibir nada del otro extremo. |

## 12. Límites

| Parámetro | Valor | Dónde se configura |
|---|---|---|
| Carga útil máxima de DATA | 64 KiB | Fijo (protocolo) |
| Carga útil máxima de control | 16 KiB | Fijo (protocolo) |
| Mensaje WebSocket máximo | 65 541 bytes | Fijo (protocolo) |
| Ventana inicial por stream y sentido | 256 KiB | Fijo (protocolo) |
| Streams simultáneos por agente | 32 | `MaxStreams` (agente) y `MaxStreamsPerAgent` (relay) |
| Timeout de conexión con SQL Server | 10 s | `ConnectTimeoutSeconds` (agente) |
| Timeout de OPEN en el relay | 15 s | `OpenTimeoutSeconds` (relay) |
| Inactividad de un stream | 30 min | `StreamIdleTimeoutMinutes` |
| PING / conexión muerta | 20 s / 60 s | Fijo |
| Saludo (HELLO) | 10 s | Fijo |
| Intentos de alta | 10 por minuto e IP | Fijo |

## 13. Actualizaciones automáticas

1. El relay sirve el manifiesto en `GET /agent/v1/update` (200), o 204 si no hay ninguno:

   ```json
   {
     "version": "1.1.0",
     "url": "https://github.com/…/releases/download/v1.1.0/SageConnectedAgent.exe",
     "sha256": "3f79bb7b435b05321651daefd374cdc681dc06faa65e374e38337b88ca046dea",
     "signature": "<firma Ed25519 en base64, 64 bytes>"
   }
   ```

2. La firma es Ed25519 sobre los bytes UTF-8 de

   ```
   sageconnected-agent-update/v1\n{version}\n{sha256 en hexadecimal minúsculas}
   ```

   La clave pública se fija **al compilar** el agente (`-p:UpdatePublicKey=<base64>`). Un agente compilado
   sin clave no se actualiza solo. La clave privada nunca sale del flujo de publicación
   (`tools/ReleaseSigner`, secreto `UPDATE_SIGNING_KEY`).
3. El agente comprueba el manifiesto 5–10 minutos después de arrancar y luego cada 6 horas. Solo actúa si la
   versión es mayor que la suya y no está bloqueada. Descarga el ejecutable (solo `https`), comprueba el
   SHA-256 y la firma, y si algo no cuadra lo descarta y lo registra.
4. Instalación: el ejecutable en uso se renombra a `.old`, el nuevo ocupa su lugar y el servicio se
   reinicia mediante la política de recuperación del SCM.
5. La versión nueva debe completar un saludo con el relay en **2 minutos**. Si lo consigue, se borra el
   `.old`. Si no (o si el servicio no llega a arrancar), se restaura el `.old`, el ejecutable fallido queda
   como `.failed`, la versión queda **bloqueada** y no se reintenta automáticamente.

## 14. Versionado del protocolo

* `protocolMajor` cambia solo con cambios incompatibles. Agente y relay deben tener la misma versión
  mayor; si no, `unsupported_protocol`.
* `protocolMinor` añade campos opcionales a los mensajes JSON o capacidades que la otra parte puede
  ignorar. Los lectores ignoran campos JSON desconocidos.
* El relay puede exigir una versión mínima del **agente** (`MinAgentVersion`, respuesta 426) para retirar
  versiones con fallos sin cambiar el protocolo.

## 15. Registros

* El agente escribe `logs\agent-AAAAMMDD.log` (30 días) y un registro de auditoría
  `logs\audit-AAAAMMDD.log` (365 días) con una línea por stream:

  ```
  apertura=2026-03-01 10:15:02.120 +01:00 cierre=2026-03-01 10:15:09.871 +01:00 duracion_ms=7751 stream=12 bytes_entrada=4821 bytes_salida=95730 resultado="ok"
  ```

  `bytes_entrada` son los recibidos del túnel (hacia SQL Server) y `bytes_salida` los enviados al túnel.
  Nunca se registra el contenido.
* El relay escribe JSON por la salida estándar (para `docker logs`): conexiones y desconexiones de agentes,
  sustituciones, rechazos por origen no permitido y aperturas fallidas. Nunca registra secretos, códigos de
  alta ni datos de los streams.
