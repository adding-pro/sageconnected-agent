# Seguridad de SageConnected Agent y SageConnected Relay

Este documento describe el modelo de amenazas del túnel de SageConnected Online, qué controles concretos mitigan
cada amenaza, qué riesgo queda y cómo informar de una vulnerabilidad. Las referencias a código apuntan a este
repositorio, para que cualquiera pueda comprobarlas.

## Qué se protege

| Activo | Por qué importa |
|---|---|
| El acceso al SQL Server del cliente | Es lo que el túnel hace posible. Debe limitarse a SageConnected Online y a lo que permita el login SQL del cliente. |
| La red interna del cliente | El agente está dentro de ella: no debe convertirse en una puerta a otros equipos. |
| El secreto de cada agente | Identifica al agente ante el relay. |
| El token de administración del relay | Permite crear, modificar y borrar agentes. |
| La clave privada de firma de actualizaciones | Permite publicar ejecutables que los agentes instalarán. |

## Principios de diseño

- **Un único destino, fijado localmente.** El agente solo conecta con el `host:puerto` de SQL Server elegido en el
  asistente (`config.json`). El mensaje `OPEN` del protocolo no tiene campo de destino.
- **Solo conexiones salientes.** El agente no escucha en ningún puerto, ni siquiera en `localhost`.
- **Sin credenciales ni datos.** El agente no conoce las credenciales SQL, no interpreta el tráfico TDS y no lo
  guarda. Solo copia bytes y anota metadatos (horas, bytes, resultado) en su registro de auditoría.
- **Cifrado en dos capas.** TLS entre agente y relay; TDS cifrado entre el cliente SQL de SageConnected y el SQL
  Server del cliente.
- **Aislamiento entre clientes en el relay.** Un puerto por cliente, con lista de orígenes permitidos, abierto solo
  en la red Docker interna.
- **Actualizaciones firmadas** con una clave que no está en el relay.
- **Código abierto, pequeño y sin ofuscar**, con metadatos de producto claros.

## Resumen del modelo de amenazas

| Amenaza | Controles principales | Riesgo residual |
|---|---|---|
| [A. Relay comprometido](#a-relay-comprometido) | `OPEN` sin destino; destino fijado en el agente; actualizaciones firmadas fuera del relay; límites; auditoría local | Puede hablar TDS con ese SQL Server (limitado por el login SQL); interceptación activa si el cliente SQL no valida el certificado |
| [B. Secreto del agente robado](#b-secreto-del-agente-robado) | 256 bits; DPAPI de máquina + ACL NTFS; el relay solo guarda hash con sal; una sesión por agente; rotación y desactivación | Un administrador local puede extraerlo; ventana hasta la detección |
| [C. Contenedor malicioso u otro cliente en el servidor del relay](#c-contenedor-malicioso-u-otro-cliente-en-el-servidor-del-relay) | Lista de orígenes por puerto (RST + log); puertos solo en la IP interna; estado solo para el origen permitido; API de administración separada con token y lista de orígenes; límite de altas | Depende de que las IP de la red Docker no se puedan suplantar |
| [D. Intermediario (man in the middle)](#d-intermediario-man-in-the-middle) | TLS con validación estándar; `--insecure-dev` explícito y ruidoso; TDS cifrado; alta por HTTPS; actualizaciones con SHA-256 + Ed25519 y reversión | Proxies con inspección TLS; CA comprometida |
| [E. Denegación de servicio y consumo de recursos](#e-denegación-de-servicio-y-límites) | Control de flujo, tamaños máximos, límites de streams y tiempos | El relay puede dejar de dar servicio (afecta a SageConnected Online, no a la red del cliente) |
| [F. Cadena de suministro](#f-cadena-de-suministro) | Código abierto, compilación determinista, sin ofuscación, metadatos, firma Authenticode, clave de actualizaciones fuera del repositorio | Confianza en el SDK de .NET y en las dependencias NuGet |

## A. Relay comprometido

*Supuesto:* un atacante controla el proceso del relay o su servidor y puede enviar al agente cualquier trama.

**Controles:**

- **El relay no puede elegir el destino.** La trama `OPEN` no transporta ningún dato: el códec exige que su carga
  útil esté vacía y trata cualquier `OPEN` con carga como un error de protocolo que cierra la conexión
  (`src/Tunnel.Protocol/FrameCodec.cs`). El agente conecta siempre con el destino de `config.json` mediante
  `TargetConnector`, que se construye una sola vez con ese host y puerto (`src/Agent/Sql/SqlServerProbe.cs`).
- **No hay otras capacidades.** El protocolo no tiene tramas para ejecutar órdenes, leer ficheros, cambiar la
  configuración o abrir conexiones a otros destinos. El `HELLO_ACK` del relay solo aporta el nombre del cliente, la
  última versión disponible y la hora del servidor. Solo el relay abre streams; el agente rechaza las tramas que
  no le corresponden.
- **El relay no puede instalar software en el agente.** Los ejecutables nuevos se verifican con una firma Ed25519
  hecha con una clave privada que no está en el relay (ver [D](#d-intermediario-man-in-the-middle)).
- **Límites.** Como mucho 32 streams simultáneos, 10 s para conectar con el SQL Server, cierre tras 30 min sin
  tráfico (ver [E](#e-denegación-de-servicio-y-límites)).
- **Transparencia para el cliente.** Cada conexión queda en `%ProgramData%\SageConnectedAgent\logs\audit-*.log`
  con horas, duración, bytes y resultado, y el cliente puede detener el servicio en cualquier momento.

**Riesgo residual:**

- Un relay comprometido **sí puede abrir conexiones TCP con ese SQL Server y hablar TDS** con él: por ejemplo,
  intentar inicios de sesión. El acceso queda limitado por el login SQL. Recomendaciones para el cliente: login
  **dedicado** para SageConnected con contraseña larga y aleatoria, `CHECK_POLICY = ON`, permisos mínimos y solo en
  las bases de datos de Sage (nunca `sysadmin`), auditoría de inicios de sesión fallidos en SQL Server y revisión
  del registro de auditoría del agente.
- **Confidencialidad del tráfico SQL.** El relay solo ve TDS cifrado entre el cliente SQL de SageConnected y el SQL
  Server; un atacante que solo observe el tráfico no puede leerlo. Pero si el cliente SQL usa
  `TrustServerCertificate=yes` (habitual, porque el nombre del certificado de SQL Server no coincide con la IP del
  relay), el cifrado **no autentica al servidor**: un relay comprometido que actúe activamente podría presentar su
  propio certificado e interponerse en esa sesión TLS. Para cerrar este hueco, el cliente SQL debe validar el
  certificado del SQL Server (por ejemplo con `HostNameInCertificate`, si el controlador lo admite, y un certificado
  de confianza instalado en SQL Server).
- Quien compromete el servidor de Adding probablemente compromete también los contenedores de SageConnected, que
  guardan las credenciales SQL. Por eso el control decisivo sigue siendo **qué permite el login SQL**.
- Disponibilidad: un relay caído o malicioso puede dejar sin servicio a SageConnected Online.

## B. Secreto del agente robado

*Supuesto:* un atacante obtiene el secreto con el que el agente se autentica ante el relay.

**Controles:**

- **Secreto fuerte y de un solo origen.** 256 bits aleatorios (`RandomNumberGenerator`), emitidos por el relay solo
  al canjear un código de alta por HTTPS (`src/Relay/Security/Credentials.cs`). Nunca se escribe en logs.
- **Almacenamiento en el agente.** Cifrado con DPAPI de ámbito de máquina (`DataProtectionScope.LocalMachine`, con
  entropía adicional) en `config.json`, cuyos permisos NTFS se limitan a `SYSTEM` y *Administradores* (control
  total) y a `NT SERVICE\SageConnectedAgent` (lectura), sin herencia (`src/Agent/Config/FileSystemAcl.cs`). Una copia
  de `config.json` no se puede descifrar en otro equipo.
- **Almacenamiento en el relay.** Solo se guarda `SHA-256(sal ‖ secreto)` con una sal aleatoria de 16 bytes por
  agente, y se compara en tiempo constante. Una copia de la base de datos del relay no revela secretos. Los códigos
  de alta se guardan también solo como hash.
- **Una sola sesión por agente.** Si un ladrón conecta con el secreto, su conexión sustituye a la legítima y el relay
  lo registra (`El agente … abrió una conexión nueva desde <IP>: se cierra la anterior`). El agente legítimo
  reconecta en segundos y desplaza al intruso, lo que produce un "baile" de sustituciones muy visible en los logs
  del relay y en los del agente (`Sustituida por una conexión nueva del mismo agente`).
- **Revocación.**
  - `POST /admin/agents/{id}/disable` cierra la sesión activa al momento y rechaza nuevas conexiones con 403.
  - `POST /admin/agents/{id}/rotate-enrollment` emite un código de alta nuevo y anula los pendientes. Cuando el
    cliente ejecuta de nuevo el asistente con ese código, el relay genera un **secreto nuevo**: el anterior deja de
    valer en ese instante y su sesión se cierra. Mientras el agente esté desactivado no se puede canjear un código
    (actívelo justo antes de que el cliente ejecute el asistente).
  - `DELETE /admin/agents/{id}` elimina el agente, su puerto y sus códigos.

**Riesgo residual:**

- DPAPI de máquina protege frente a la copia del fichero, no frente a quien ya controla el equipo: **cualquier
  administrador local** (o malware con privilegios) puede obtener el secreto. Limite quién es administrador del
  equipo del agente y manténgalo actualizado.
- Con el secreto, un atacante puede hacerse pasar por el agente y recibir las conexiones de SageConnected Online.
  No obtiene acceso a la red del cliente, pero si el cliente SQL usa `TrustServerCertificate=yes` podría hacerse
  pasar por el SQL Server ante SageConnected (ver [A](#a-relay-comprometido)). La validación del certificado del SQL
  Server en el cliente lo impide.
- Entre el robo y su detección hay una ventana. Vigile en el relay las sustituciones de sesión repetidas.

## C. Contenedor malicioso u otro cliente en el servidor del relay

*Supuesto:* un contenedor de la red Docker interna (por ejemplo, el de otro cliente) intenta llegar al SQL Server de
otro cliente, consultar su estado o administrar el relay.

**Controles:**

- **Lista de orígenes por puerto.** Cada agente tiene su puerto y una lista obligatoria de IP o redes CIDR
  permitidas (`allowedSources`; no se admite `/0`). Las conexiones desde cualquier otro origen se cierran con RST y
  se registran (`Conexión rechazada en el puerto … origen no autorizado`). La comprobación usa la IP de origen real
  de la conexión TCP, nunca cabeceras (`src/Relay/Tunnels/TunnelPortManager.cs`).
- **Puertos solo en la red interna.** Los puertos de túnel se abren únicamente en `TunnelBindAddress`, la IP del
  relay en la red Docker interna. El relay **se niega a arrancar** si esa dirección es `0.0.0.0` o `::` (y lo mismo
  para la escucha de estado) (`src/Relay/RelayOptions.cs`). Estos puertos no se publican en el host.
- **Estado solo para quien corresponde.** `GET /status/{puerto}` solo responde a un origen permitido para ese puerto;
  a cualquier otro le devuelve 404, de modo que un cliente no puede saber ni si existe el agente de otro.
- **API de administración aislada.** Escucha en un puerto propio y cada ruta solo responde en el puerto de su zona
  (`src/Relay/RelayZones.cs`). Exige el token `RELAY_ADMIN_TOKEN` (al menos 32 caracteres; el relay no arranca sin
  él), comparado en tiempo constante, **y** que el origen esté en `AdminAllowedSources`. En el despliegue de
  referencia se publica solo en `127.0.0.1` del host. Los intentos rechazados se registran.
- **Altas limitadas.** `POST /agent/v1/enroll` admite 10 peticiones por minuto y por IP. Los códigos tienen 60 bits
  aleatorios, son de un solo uso y caducan a los 7 días.
- **Contenedor del relay endurecido.** Usuario sin privilegios, sistema de ficheros de solo lectura, sin
  capacidades (`cap_drop: ALL`) y `no-new-privileges` (`deploy/docker-compose.relay.yml`).

**Riesgo residual:**

- El aislamiento se basa en la IP de origen dentro de la red Docker. Un contenedor capaz de suplantar IP en esa red
  (por ejemplo, con la capacidad `NET_RAW`, que Docker concede por defecto) podría intentar hacerse pasar por otro.
  Recomendamos asignar IP fijas, ejecutar los contenedores de clientes sin `NET_RAW` y no conectar a la red
  `sconline-tunnel` nada que no sea de Adding. Aun así, el atacante necesitaría el login SQL de ese cliente.
- Al dar de baja un cliente, elimine su agente (o cambie `allowedSources`) **antes** de reutilizar su IP para otro
  contenedor.
- Quien controla el host Docker controla todo el relay.

## D. Intermediario (man in the middle)

*Supuesto:* un atacante en la red entre el agente y el relay (o un proxy) intenta leer o modificar el tráfico, o
suplantar al relay.

**Controles:**

- **TLS con validación estándar.** El agente se conecta a `wss://<relay>/agent/v1/connect` validando el certificado
  con el almacén de certificados de Windows. Solo se puede desactivar con la opción explícita `--insecure-dev`
  (pensada para pruebas locales), que además permite `http://` y escribe en el log, en cada arranque, un aviso muy
  visible. No existe ninguna opción en `config.json` para desactivarla. Si un servicio se instalara con esa opción,
  quedaría a la vista en su línea de comandos: compruébelo con `sc.exe qc SageConnectedAgent`.
- **Alta por HTTPS**, con la misma validación. El secreto solo viaja en la respuesta del alta y en la cabecera
  `Authorization` de la conexión, siempre dentro de TLS.
- **Segunda capa:** el tráfico SQL va cifrado de extremo a extremo por el cliente SQL (`Encrypt=yes`).
- **Actualizaciones firmadas.** El agente descarga el manifiesto de `/agent/v1/update` y:
  1. verifica una firma **Ed25519** sobre el texto exacto
     `"sageconnected-agent-update/v1\n{version}\n{sha256}"` con la **clave pública compilada en el agente**; la
     clave privada no está ni en el relay ni en el repositorio;
  2. solo descarga por `https`;
  3. comprueba el **SHA-256** del fichero descargado contra el del manifiesto firmado;
  4. si algo falla, no instala nada y lo registra;
  5. tras instalar, la versión nueva debe conectar con el relay en 2 minutos o se restaura la anterior, y la
     versión fallida no se reintenta automáticamente.

  Así, ni un intermediario ni un relay malicioso pueden hacer que el agente ejecute un binario no firmado por Adding.
  Si la compilación no incluye la clave pública, la actualización automática queda desactivada.

**Riesgo residual:**

- **Proxies corporativos con inspección TLS.** Si la empresa inspecciona TLS con una CA propia instalada en Windows,
  el proxy podrá ver el secreto del agente (no el contenido SQL, que sigue cifrado). Excluya el servidor del relay
  de la inspección.
- El compromiso de una autoridad de certificación de confianza permitiría suplantar al relay (pero no instalar
  actualizaciones, que dependen de la firma Ed25519).
- La capa TDS solo autentica al SQL Server si el cliente SQL valida su certificado (ver [A](#a-relay-comprometido)).

## E. Denegación de servicio y límites

| Límite | Valor por defecto | Efecto |
|---|---|---|
| Ventana de control de flujo por stream y sentido | 256 KiB | Un lector lento detiene al emisor: nadie acumula datos sin límite. |
| Tamaño máximo de una trama `DATA` | 64 KiB (mensaje WebSocket de 64 KiB + 5 bytes de cabecera) | Se rechazan mensajes mayores. |
| Tramas de control (HELLO, ERROR…) | 16 KiB | Se rechazan mayores. |
| Datos recibidos pendientes por conexión | streams × ventana (8 MiB con 32 streams) | Si se supera, la conexión se cierra con error. |
| Streams simultáneos por agente | 32 (`maxStreams` en el agente, `MaxStreamsPerAgent` en el relay) | Las aperturas de más se rechazan. |
| Conexión con el SQL Server | 10 s | `OPEN_FAIL` y línea `rechazado` en la auditoría. |
| Respuesta del agente a un `OPEN` | 15 s (relay) | La conexión entrante se cierra. |
| Stream sin tráfico | 30 min | Se cierra. |
| Keepalive | `PING` cada 20 s; conexión muerta a los 60 s sin tráfico | Se detectan conexiones colgadas. |
| Cuerpo de las peticiones HTTP del relay | 64 KiB | Se rechazan mayores. |
| Altas | 10 por minuto y por IP | Respuesta 429. |
| Reconexión del agente | Exponencial con variación aleatoria de 1 s a 60 s; 5 min tras 401/403; 1 h tras 426 | El agente no satura el relay. |

## F. Cadena de suministro

- **Código abierto** (MIT), pequeño y legible, con pocas dependencias: Microsoft.Extensions, Serilog, BouncyCastle
  (Ed25519) en el agente y Microsoft.Data.Sqlite en el relay, con versiones fijadas de forma centralizada
  (`Directory.Packages.props`).
- **Compilación determinista** (`Deterministic`), reproducible con
  `dotnet publish src/Agent/Agent.csproj -c Release -r win-x64`. No garantizamos que el resultado sea idéntico byte a
  byte al oficial (la firma Authenticode y el entorno de compilación lo cambian), pero sí que se obtiene a partir de
  este código.
- **Sin ofuscación**: ejecutable único sin compresión ni recorte, con los símbolos de depuración incluidos.
- **Metadatos claros**: compañía *Adding*, producto *SageConnected Agent*, descripción y copyright, visibles en las
  propiedades del ejecutable.
- **Firma Authenticode**: los ejecutables que Adding entrega a clientes deben ir firmados. No instale un
  `SageConnectedAgent.exe` cuya firma no sea válida o no sea de Adding.
- **Clave de firma de actualizaciones** fuera del repositorio y del relay (secreto del sistema de integración
  continua o custodia fuera de línea).

## Huella local del agente

| Aspecto | Detalle |
|---|---|
| Puertos de escucha | Ninguno, ni siquiera en `localhost`. |
| Conexiones salientes | TCP 443 al relay (y al servidor de descarga de actualizaciones, si se usa); TCP al SQL Server configurado. Solo durante el asistente: consultas UDP 1434 a SQL Browser (en este equipo y por difusión en la red local) para listar instancias. |
| Cuenta del servicio | Cuenta virtual `NT SERVICE\SageConnectedAgent`. No necesita permisos en SQL Server; en la red actúa como la cuenta del equipo. |
| Ficheros | `%ProgramFiles%\SageConnected Agent` (ejecutable; el servicio puede modificarlo para aplicar actualizaciones firmadas; los usuarios solo leen y ejecutan) y `%ProgramData%\SageConnectedAgent` (`config.json` restringido; logs y estado legibles por los usuarios del equipo). |
| Cambios en Windows | Solo el registro del servicio (`sc.exe create`, `description`, `failure`, `failureflag`, `sidtype`) y los permisos NTFS de sus dos carpetas. |
| Auditoría | Una línea por conexión en `audit-*.log`, conservada 365 días. |
| Control del cliente | El servicio se puede detener, deshabilitar o desinstalar en cualquier momento (ver el [README](README.md#detener-y-desinstalar)). |

## Recomendaciones

**Para el cliente:**

1. Cree un login SQL dedicado para SageConnected, con permisos mínimos y solo en las bases de datos de Sage.
2. Active la auditoría de inicios de sesión fallidos en SQL Server.
3. Si es posible, haga que el cliente SQL de SageConnected valide el certificado de su SQL Server.
4. Limite quién es administrador del equipo del agente.
5. Compruebe la firma Authenticode del ejecutable antes de instalarlo y no use nunca `--insecure-dev`.
6. Excluya el servidor del relay de la inspección TLS de su proxy.
7. Revise de vez en cuando `audit-*.log`.

**Para el operador del relay (Adding):**

1. Guarde `RELAY_ADMIN_TOKEN` en un fichero con permisos 600 o en un gestor de secretos, y no publique nunca el
   puerto de administración fuera de `127.0.0.1`.
2. Custodie la clave privada de firma de actualizaciones fuera de línea o como secreto del sistema de integración
   continua.
3. Vigile en los logs: orígenes no autorizados, autenticaciones rechazadas, sustituciones de sesión repetidas y
   peticiones de administración rechazadas.
4. Asigne IP fijas a los contenedores de la red `sconline-tunnel` y ejecútelos sin `NET_RAW`.

## Cómo informar de una vulnerabilidad

Si encuentra una vulnerabilidad en el agente, el relay o el protocolo, **no abra una incidencia pública**. Escriba
a la dirección de seguridad indicada en la página del proyecto o abra un aviso privado en GitHub (pestaña
*Security* → *Advisories* → **Report a vulnerability**).

Incluya, en la medida de lo posible:

- componente y versión afectados (`SageConnectedAgent.exe --version` o la imagen del relay);
- descripción del problema y su impacto;
- pasos para reproducirlo o una prueba de concepto;
- cualquier mitigación que conozca.

Acusaremos recibo en un plazo máximo de **5 días laborables**, le mantendremos informado del análisis y la
corrección, y acordaremos con usted la fecha de publicación (divulgación coordinada). Le reconoceremos el
hallazgo si lo desea.
