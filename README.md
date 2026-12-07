# SageConnected Agent

SageConnected Agent es un pequeño servicio de Windows que permite que **SageConnected Online** (la versión
alojada en los servidores de Adding) trabaje con el SQL Server de Sage 200c / Sage Despachos que su empresa tiene
en sus propias instalaciones, **sin abrir ningún puerto de entrada** en su red. Se instala en cualquier equipo
Windows que llegue a su SQL Server y abre **una única conexión saliente cifrada** (WebSocket sobre TLS, puerto 443)
hacia el relay de Adding. Cuando SageConnected Online necesita datos, el relay se lo indica al agente y este abre una
conexión TCP con **el único servidor SQL que usted eligió al instalarlo**; a partir de ahí se limita a copiar bytes
en ambos sentidos. El tráfico SQL (protocolo TDS) va además cifrado de extremo a extremo por el propio cliente SQL
de SageConnected. El código es abierto (licencia MIT) para que su departamento de IT o su partner de Sage puedan
auditarlo.

```text
 SERVIDOR DE ADDING (SageConnected Online)
 +----------------------------------------------------------------------+
 |                                                                      |
 |  [Contenedor SageConnected] ---TDS--->  [SageConnected Relay]        |
 |   de su empresa             puerto del   red Docker interna          |
 |   (PDO sqlsrv, Encrypt=yes) cliente      + Nginx :443 (TLS)          |
 |                                                  ^                   |
 +--------------------------------------------------|-------------------+
                                                    |
        Internet: WebSocket TLS (wss://, TCP 443)   |  conexión SALIENTE:
                                                    |  la abre el agente
                                                    |
 +--------------------------------------------------|-------------------+
 |                                                  |                   |
 |  [SQL Server de Sage]  <---TCP---  [SageConnected Agent]             |
 |   único destino,                    servicio de Windows              |
 |   fijado al instalar                                                 |
 |                                                                      |
 +----------------------------------------------------------------------+
 RED DE SU EMPRESA (ningún puerto de entrada abierto)
```

## Índice

- [Lo que el agente NUNCA hace](#lo-que-el-agente-nunca-hace)
- [Requisitos](#requisitos)
- [Instalación paso a paso](#instalación-paso-a-paso)
- [Cortafuegos](#cortafuegos)
- [Proxy](#proxy)
- [Logs, auditoría y ficheros](#logs-auditoría-y-ficheros)
- [Referencia de comandos](#referencia-de-comandos)
- [Detener y desinstalar](#detener-y-desinstalar)
- [Actualización automática](#actualización-automática)
- [Solución de problemas](#solución-de-problemas)
- [Preguntas frecuentes (IT y partners de Sage)](#preguntas-frecuentes-it-y-partners-de-sage)
- [Desarrollo y prueba local](#desarrollo-y-prueba-local)
- [Documentación y licencia](#documentación-y-licencia)

## Lo que el agente NUNCA hace

- **No necesita ni guarda credenciales SQL.** El usuario y la contraseña de SQL Server los configura SageConnected
  Online; viajan dentro del tráfico TDS cifrado, que el agente no descifra.
- **No lee, no interpreta y no registra los datos.** Copia bytes entre el relay y su SQL Server sin analizarlos.
  El registro de auditoría solo anota horas, duración, bytes y resultado de cada conexión, nunca su contenido.
  (Lo único "SQL" que hace el propio agente es enviar un paquete PRELOGIN, sin iniciar sesión, para comprobar que
  el destino es un SQL Server y mostrar su versión.)
- **No abre puertos de entrada.** No escucha en ningún puerto, ni siquiera en `localhost`. Todas sus conexiones son
  salientes.
- **No se conecta a ningún otro destino.** Solo puede conectar con el servidor SQL (host y puerto) que se eligió
  localmente durante la instalación. El mensaje con el que el relay pide abrir una conexión (`OPEN`) no lleva ningún
  campo de destino: el relay no puede elegir adónde se conecta el agente. No hay SOCKS, ni reenvío genérico de
  puertos, ni ejecución de órdenes remotas.
- **No guarda datos de Sage.** No hay caché ni copia de nada. En disco solo quedan su configuración, su estado y
  los logs (sin contenido de las consultas).

## Requisitos

| Requisito | Detalle |
|---|---|
| Sistema operativo | Windows 10, Windows 11 o Windows Server 2016 o posterior, de 64 bits (x64). |
| .NET | No hace falta instalar nada: el ejecutable es autocontenido (incluye el runtime de .NET 8). |
| Red interna | El equipo debe llegar al puerto TCP de su SQL Server (1433 u otro). Para resolver instancias con nombre durante la instalación se usa SQL Browser (UDP 1434); es opcional si indica el puerto. |
| Salida a Internet | TCP 443 saliente hacia el servidor del relay que le indique Adding (directamente o a través de proxy). |
| Permisos | Una cuenta con permisos de administrador local para instalar. El servicio no necesita ningún permiso en SQL Server. |
| Disponibilidad | Un equipo que esté encendido mientras se use SageConnected Online (idealmente un servidor). |

## Instalación paso a paso

### Antes de empezar

Adding le facilitará:

1. **El instalador `SageConnectedAgent-Setup-X.Y.Z.exe`** (o, para instalar desde la consola, el programa
   `SageConnectedAgent.exe`), firmado digitalmente por Adding. Puede comprobar la firma con clic derecho →
   *Propiedades* → *Firmas digitales*, o con `Get-AuthenticodeSignature`. Si Windows SmartScreen muestra un aviso,
   compruebe que el editor es Adding antes de continuar.
2. **Un código de alta** con el formato `SCON-XXXX-XXXX-XXXX@servidor`. Es de **un solo uso** y caduca a los
   **7 días**. Normalmente incluye el servidor del relay después de la `@`; si no, el asistente se lo preguntará.

Tenga a mano también el nombre de su SQL Server de Sage (por ejemplo `SERVIDOR\SAGE200` o `SERVIDOR,1433`).

### Con el instalador (recomendado)

Ejecute `SageConnectedAgent-Setup-X.Y.Z.exe` en el equipo elegido y acepte el aviso de Windows (necesita permisos de
administrador). El instalador está en español o en catalán según el idioma de Windows y tiene estas pantallas:

| Pantalla | Qué ocurre |
|---|---|
| **Condiciones de uso** | Qué hace y qué no hace el programa, actualizaciones, datos y licencia. Hay que aceptarlas para seguir. |
| **Código de alta** | Escriba el código completo y, solo si su informático se lo indica, un proxy. Al pulsar *Siguiente* comprueba el formato y que el equipo llega al relay por HTTPS, **sin usar el código**. |
| **Servidor SQL de Sage** | Lista de SQL Server encontrados (registro de este equipo y SQL Browser en la red). Elija uno o escríbalo. Al pulsar *Siguiente* lo comprueba con TCP + PRELOGIN, sin iniciar sesión. |
| **Listo para instalar** | Resumen: servidor de SageConnected Online y servidor SQL. |
| **Instalación** | Hace el alta (aquí se usa el código), le pide **confirmar el nombre de su empresa**, copia el programa a `%ProgramFiles%\SageConnected Agent`, instala e inicia el servicio y espera a que conecte. Si responde que la empresa no es la suya, no instala nada. |
| **Final** | Indica si el agente ha conectado y con qué empresa. |

El instalador **nunca pide usuarios ni contraseñas de SQL Server**. El programa queda en *Aplicaciones instaladas*,
desde donde se puede desinstalar. Si el equipo ya tenía un agente configurado, el instalador lo **actualiza**:
conserva la configuración, sustituye el programa y vuelve a iniciar el servicio, sin pedir código.

Instalación desatendida con el instalador (por ejemplo, desde una herramienta de despliegue):

```powershell
$env:SAGECONNECTED_CODE = 'SCON-7K2M-Q9XT-4HDP@relay.example.com'
.\SageConnectedAgent-Setup-1.0.1.exe /VERYSILENT /SUPPRESSMSGBOXES /SQL="SERVIDOR\SAGE200"
```

El código de alta va en la variable de entorno `SAGECONNECTED_CODE` y nunca en la línea de comandos: Inno Setup copia
la línea de comandos en su registro y Windows la muestra a otros usuarios del equipo. Ejecútelo ya con permisos de
administrador (una consola de administrador o la herramienta de despliegue): si Windows tuviera que pedirlos, el
instalador se abriría sin la variable. Admite también `/PROXY=http://proxy.empresa.local:8080` y `/LOG="C:\ruta\setup.log"`. En modo desatendido no se
pide confirmar el nombre de la empresa. El código de salida es `0` si todo ha ido bien y `7` si el alta ha fallado
(en ese caso no se instala nada).

### Con el asistente de consola

1. Copie `SageConnectedAgent.exe` en el equipo elegido (por ejemplo, en *Descargas*) y **haga doble clic**.
2. Windows mostrará el aviso de **Control de cuentas de usuario (UAC)**: pulse **Sí**. El asistente necesita
   permisos de administrador y se abre en una ventana nueva. Si rechaza el aviso, no se cambia nada.
3. El asistente explica qué hace el programa y, si el equipo ya tenía un agente configurado, le pregunta si quiere
   configurarlo de nuevo (en ese caso detiene el servicio actual). Después sigue estos **7 pasos**:

| Paso | Qué ocurre |
|---|---|
| **1. Código de alta** | Escriba el código. Si no incluye el servidor (`@servidor`), el asistente le pide la dirección del relay. Solo se admite `https://`. |
| **2. Servidor SQL de Sage** | El asistente busca instancias de SQL Server en el registro de este equipo y, mediante SQL Browser (UDP 1434), en la red local, y le muestra una lista numerada. Elija una o pulse `M` para escribirla: `SERVIDOR\INSTANCIA`, `SERVIDOR,PUERTO`, `SERVIDOR:PUERTO`, o `.`/`(local)` para este equipo. Las instancias con nombre se traducen a su puerto TCP preguntando a SQL Browser. |
| **3. Comprobación del servidor SQL** | Conexión TCP y paquete TDS PRELOGIN, **sin iniciar sesión ni credenciales** (tiempo máximo 10 s). Muestra la versión de SQL Server y su política de cifrado, por ejemplo `SQL Server 2019 (15.0.4153.1), cifrado disponible — respuesta en 3 ms`. Si falla, puede (R)eintentar, (C)ambiar de servidor o (S)eguir de todos modos. |
| **4. Alta en SageConnected Online** | El agente se da de alta en el relay por HTTPS con el código y recibe su identificador y un secreto. La configuración se guarda en `%ProgramData%\SageConnectedAgent\config.json`, con el secreto cifrado con DPAPI. |
| **5. Prueba de conexión** | El agente conecta con el relay (saludo HELLO/HELLO_ACK) y le muestra el nombre de la cuenta a la que ha quedado vinculado: «Nombre de su empresa». Confirme que es correcto; si responde que no, el asistente se detiene sin instalar el servicio y deberá pedir un código nuevo. |
| **6. Servicio de Windows** | Copia el programa a `%ProgramFiles%\SageConnected Agent\SageConnectedAgent.exe`, registra el servicio **SageConnected Agent** (inicio automático retrasado, cuenta virtual `NT SERVICE\SageConnectedAgent`, reinicio automático si falla), aplica los permisos de las carpetas, lo inicia y espera hasta 30 s a que conecte. |
| **7. Resumen** | Empresa, identificador del agente, relay, servidor SQL (único destino), estado del servicio, ubicación de los logs y comandos útiles. Pulse Intro para cerrar la ventana. |

Al terminar puede comprobar el estado en cualquier momento (no necesita administrador):

```powershell
& "$env:ProgramFiles\SageConnected Agent\SageConnectedAgent.exe" status
```

### Instalación desatendida

Para instalaciones por script, ejecute desde una consola **ya elevada** (si no lo está, el programa se relanza
pidiendo UAC en otra ventana):

```powershell
.\SageConnectedAgent.exe setup --code SCON-7K2M-Q9XT-4HDP@relay.example.com --target "SERVIDOR\SAGE200" --yes
```

| Opción | Uso |
|---|---|
| `--code SCON-XXXX-XXXX-XXXX[@servidor]` | Código de alta (con o sin servidor). |
| `--relay servidor` | Servidor del relay, si el código no lo incluye. |
| `--target SERVIDOR\INSTANCIA` o `SERVIDOR,PUERTO` | Servidor SQL de destino. |
| `--proxy http://proxy.empresa.local:8080` | Proxy explícito (se guarda en `config.json`). |
| `--yes` | Sin preguntas: reconfigura sin pedir confirmación, no pide confirmar el nombre de la empresa y termina con error si la comprobación SQL falla. |
| `--no-service` | Configura el agente pero no instala el servicio. |

Con `--yes` indique siempre `--code` (con servidor o junto con `--relay`) y `--target`; si falta alguno, el
asistente lo preguntará. Códigos de salida: `0` correcto, `1` error, `2` argumentos incorrectos, `3` faltan
permisos de administrador.

## Cortafuegos

| Origen | Destino | Protocolo / puerto | ¿Cuándo? |
|---|---|---|---|
| Equipo del agente | Servidor del relay (p. ej. `relay.example.com`) | **TCP 443 saliente** | Siempre (o a través de su proxy). |
| Equipo del agente | Su SQL Server | TCP 1433 o el puerto de la instancia | Siempre (red interna). |
| Equipo del agente | Su red local / SQL Server | UDP 1434 (SQL Browser) | Solo durante el asistente, para buscar instancias. Opcional. |
| Equipo del agente | Servidor de descargas indicado en el manifiesto de actualización (con el flujo de publicación de este repositorio, GitHub Releases) | TCP 443 saliente | Solo si usa la actualización automática. Si filtra la salida por destino, consulte a Adding qué servidor se usa. |

**No hace falta ninguna regla de entrada**, ni en el cortafuegos perimetral ni en el Firewall de Windows del equipo
del agente. Si el SQL Server está en otro equipo y su Firewall de Windows bloquea el puerto, permita la entrada a
ese puerto solo desde la IP del equipo del agente.

## Proxy

- **Por defecto** el agente usa la configuración de proxy del sistema que aplica .NET: las variables de entorno
  `HTTPS_PROXY` / `HTTP_PROXY` / `NO_PROXY` si existen y, si no, la configuración de proxy de Windows de la cuenta
  que ejecuta el proceso. Admite autenticación integrada (NTLM/Kerberos) con las credenciales del proceso.
- **Importante:** el asistente se ejecuta con su usuario, pero el servicio se ejecuta con la cuenta
  `NT SERVICE\SageConnectedAgent`, que no hereda la configuración de proxy de su usuario. Por eso, si el asistente
  detecta que su usuario sale a Internet por un proxy, lo guarda en `config.json` y lo anuncia. Si la detección no
  basta (por ejemplo, un script PAC que el asistente no resuelve igual), indíquelo de forma explícita al instalar:

  ```powershell
  .\SageConnectedAgent.exe setup --proxy http://proxy.empresa.local:8080
  ```

  o edite `"proxyUrl"` en `%ProgramData%\SageConnectedAgent\config.json` (como administrador) y reinicie el
  servicio. Vacío o `null` significa "proxy del sistema".
- Con autenticación integrada, el servicio se identifica ante el proxy con la **cuenta del equipo**
  (`DOMINIO\EQUIPO$`). Autorícela en el proxy o exima de autenticación al servidor del relay.
- Si el proxy **inspecciona TLS**, excluya el servidor del relay: o bien la validación del certificado fallará, o
  bien (si su CA corporativa está instalada en Windows) el proxy podrá ver el secreto del agente. Consulte
  [SECURITY.md](SECURITY.md).

## Logs, auditoría y ficheros

Todo está en `%ProgramData%\SageConnectedAgent` (normalmente `C:\ProgramData\SageConnectedAgent`):

| Fichero | Contenido | Conservación |
|---|---|---|
| `logs\agent-AAAAMMDD.log` | Log de funcionamiento: arranque, conexión con el relay, errores, actualizaciones. Nunca contiene secretos ni datos. | 30 ficheros (uno por día; si uno supera 20 MB se crea `agent-AAAAMMDD_001.log`). |
| `logs\audit-AAAAMMDD.log` | **Auditoría**: una línea por cada conexión que atraviesa el túnel. | 365 ficheros (un año). |
| `state.json` | Estado actual para el comando `status`: conexión, empresa, destino, última comprobación SQL, conexiones activas, último error. Sin secretos. | Se sobrescribe. |
| `config.json` | Configuración: identificador del agente, URL del relay, secreto cifrado, destino SQL, proxy, límites y `autoUpdate`. | Hasta `uninstall --purge`. |
| `updates\` | Descargas de versiones nuevas y `update-state.json`. | Temporal. |

Formato de una línea del log de funcionamiento:

```text
2026-12-06 10:30:59.871 +01:00 [INF] Conectado al relay https://relay.example.com/ como «Su Empresa, S.L.». Destino SQL: SERVIDOR\SAGE200 (SERVIDOR:1433).
```

Formato de la **auditoría** (una línea por conexión; nunca hay contenido):

```text
apertura=2026-12-06 10:31:02.114 +01:00 cierre=2026-12-06 10:31:02.987 +01:00 duracion_ms=873 stream=12 bytes_entrada=4821 bytes_salida=18734 resultado="ok"
```

| Campo | Significado |
|---|---|
| `apertura`, `cierre` | Hora local de apertura y cierre de la conexión. |
| `duracion_ms` | Duración en milisegundos. |
| `stream` | Número de la conexión dentro de la sesión con el relay. |
| `bytes_entrada` | Bytes recibidos del relay y entregados a su SQL Server. |
| `bytes_salida` | Bytes recibidos de su SQL Server y enviados al relay. |
| `resultado` | `ok`, `rechazado: <motivo>` (no se pudo conectar con el SQL Server) o `cerrado: <motivo>` (cierre anómalo). |

**Quién puede leer qué:** los logs y `state.json` los pueden leer todos los usuarios del equipo, por
transparencia. `config.json` solo lo pueden leer `SYSTEM`, el grupo *Administradores* y, en lectura, la cuenta del
servicio `NT SERVICE\SageConnectedAgent`. El secreto que contiene está además cifrado con DPAPI de ámbito de
máquina, de modo que una copia de `config.json` no sirve en otro equipo.

Ejemplo de `config.json` (el secreto aparece cifrado):

```json
{
  "schemaVersion": 1,
  "agentId": "agt-7k2mq9xt4hdp",
  "relayUrl": "https://relay.example.com",
  "protectedSecret": "AQAAANCMnd8BFdERjHoAwE/Cl+sBAAAA…",
  "displayName": "Su Empresa, S.L.",
  "target": { "host": "SERVIDOR", "port": 1433, "display": "SERVIDOR\\SAGE200" },
  "proxyUrl": null,
  "maxStreams": 32,
  "connectTimeoutSeconds": 10,
  "streamIdleTimeoutMinutes": 30,
  "autoUpdate": true,
  "enrolledAt": "2026-12-06T09:15:00+00:00"
}
```

Si edita `config.json` (como administrador), reinicie el servicio para que los cambios tengan efecto. Límites
admitidos: `maxStreams` 1-256 y `connectTimeoutSeconds` 1-120.

## Referencia de comandos

Uso: `SageConnectedAgent.exe [comando] [opciones]`

| Comando | Qué hace | ¿Requiere administrador? |
|---|---|---|
| *(sin comando, doble clic)* | Abre el asistente de instalación. | Sí (lo pide con UAC). |
| `setup` | Asistente: código de alta, servidor SQL, comprobación, alta, prueba e instalación del servicio. Opciones: `--code`, `--relay`, `--target`, `--proxy`, `--yes`, `--no-service`. | Sí (se relanza con UAC). |
| `install` | Registra el servicio con la configuración existente (copia el ejecutable a `%ProgramFiles%\SageConnected Agent` si hace falta). No lo inicia: use `start`. | Sí |
| `uninstall` | Detiene y elimina el servicio, y borra la carpeta del programa (si no se está ejecutando desde ella). | Sí |
| `uninstall --purge` | Además borra `config.json`, `state.json` y `updates\`. Los logs se conservan. | Sí |
| `start` / `stop` | Inicia o detiene el servicio. | Sí |
| `status` | Estado del servicio, conexión con el relay, empresa, destino SQL, última comprobación SQL, conexiones activas, último error y versión. Sin secretos. | No |
| `test` | Comprueba el servidor SQL (TCP + PRELOGIN) y la conexión con el relay (HELLO). Si el servicio ya está conectado, no abre una segunda conexión para no interrumpirlo. | Sí |
| `run` | Ejecuta el agente en la consola, para depuración. Ctrl+C para parar. | En la práctica sí (necesita leer `config.json`). |
| `--version` | Muestra la versión. | No |
| `--help` | Muestra la ayuda. | No |
| `detect-sql` | Lista las instancias de SQL Server encontradas. Lo usa el instalador. | No |
| `check-code --code ... [--proxy ...]` | Comprueba el formato del código y que el equipo llega al relay, sin usar el código. Lo usa el instalador. | No |
| `check-sql --target ...` | Comprueba que el servidor SQL responde (TCP + PRELOGIN). Lo usa el instalador. | No |
| `install --start` | Registra el servicio si hace falta, lo inicia y espera hasta 45 s a que conecte. Lo usa el instalador. | Sí |
| `--result FICHERO` | Con los comandos anteriores y con `setup`: escribe el resultado en un INI (UTF-16) para el instalador. Sin secretos. | — |
| `--insecure-dev` | **Solo pruebas locales**: admite `http://` y no valida el certificado TLS del relay. Registra un aviso muy visible. Nunca lo use en un cliente. | — |

## Detener y desinstalar

Usted puede detener o desinstalar el agente **en cualquier momento**. Mientras esté detenido, SageConnected Online
no podrá acceder a sus datos de Sage; no se pierde nada y basta con iniciarlo de nuevo.

**Detener** (consola como administrador):

```powershell
& "$env:ProgramFiles\SageConnected Agent\SageConnectedAgent.exe" stop
```

O desde `services.msc`: servicio **SageConnected Agent** → *Detener*. El servicio tiene inicio *Automático
(inicio retrasado)*, así que volverá a arrancar al reiniciar el equipo; si quiere que siga parado, cambie el *Tipo
de inicio* a *Deshabilitado* (o `sc.exe config SageConnectedAgent start= disabled`).

**Desinstalar**: si lo instaló con `SageConnectedAgent-Setup`, desde *Configuración* → *Aplicaciones* →
*Aplicaciones instaladas* → **SageConnected Agent** → *Desinstalar*. Elimina el servicio, la configuración y la
carpeta del programa; los logs se conservan en `%ProgramData%\SageConnectedAgent\logs`.

Si lo instaló con el asistente de consola (consola como administrador):

```powershell
& "$env:ProgramFiles\SageConnected Agent\SageConnectedAgent.exe" uninstall --purge
```

Elimina el servicio y la configuración. Como el programa se está ejecutando desde su propia carpeta, le indicará
que borre `%ProgramFiles%\SageConnected Agent` al cerrar la ventana (si ejecuta `uninstall` con una copia del
`.exe` situada en otra carpeta, la borra él mismo). Los logs se conservan en
`%ProgramData%\SageConnectedAgent\logs`; bórrelos a mano si no los necesita. Instalado así, el agente no aparece en
*Aplicaciones instaladas*.

Sin el programa, el mismo resultado se obtiene con `sc.exe stop SageConnectedAgent`, `sc.exe delete
SageConnectedAgent` y borrando las carpetas `%ProgramFiles%\SageConnected Agent` y `%ProgramData%\SageConnectedAgent`.
Avise a Adding para que desactive también el agente en el relay.

## Actualización automática

Cuando se ejecuta como servicio, el agente se mantiene al día solo:

- Consulta `https://<relay>/agent/v1/update` entre 5 y 10 minutos después de arrancar y luego **cada 6 horas**.
- Si hay una versión más nueva, primero verifica la **firma Ed25519** del manifiesto con la clave pública
  **compilada dentro del agente**; solo entonces descarga el ejecutable (únicamente por `https`) y comprueba su
  **SHA-256**. Si algo no cuadra, no instala nada y lo anota en el log. Ni siquiera el relay puede hacer que el
  agente instale un ejecutable que Adding no haya firmado.
- Sustituye el ejecutable (conserva el anterior) y reinicia el servicio. La versión nueva debe conectar con el relay
  en **2 minutos**; si no lo consigue, se **restaura la versión anterior** y esa versión no se vuelve a intentar
  automáticamente.
- Está **desactivada** si la compilación no incluye la clave pública (se anota en el log) o si pone
  `"autoUpdate": false` en `config.json` (y reinicia el servicio).

**Actualización manual** (consola como administrador, con el `.exe` nuevo en la carpeta actual):

```powershell
.\SageConnectedAgent.exe stop
Copy-Item .\SageConnectedAgent.exe "$env:ProgramFiles\SageConnected Agent\SageConnectedAgent.exe" -Force
.\SageConnectedAgent.exe start
```

## Solución de problemas

Empiece siempre por `SageConnectedAgent.exe status` y por el último `logs\agent-*.log`. Si el servicio no llega a
arrancar, mire también el *Visor de eventos* → *Registros de Windows* → *Sistema* (origen *Service Control
Manager*).

### La comprobación del servidor SQL falla

| Mensaje | Qué hacer |
|---|---|
| `conexión rechazada (¿está el puerto TCP habilitado y el servicio SQL en marcha?)`, o la instancia aparece como `registro (TCP deshabilitado)` | En *SQL Server Configuration Manager* → *Configuración de red de SQL Server* → *Protocolos de <INSTANCIA>*, habilite **TCP/IP** y reinicie el servicio de SQL Server. Compruebe que el servicio está en marcha. |
| `No se pudo averiguar el puerto (¿servicio SQL Browser detenido o UDP 1434 bloqueado?)` | Inicie el servicio **SQL Server Browser**, permita UDP 1434, o escriba directamente `SERVIDOR,PUERTO`. |
| `tiempo de espera agotado (¿cortafuegos?)` o `Sin respuesta de … en 10 s` | El Firewall de Windows del servidor SQL (u otro cortafuegos interno) bloquea el puerto. Permita la entrada al puerto TCP de SQL Server desde la IP del equipo del agente. Pruebe con `Test-NetConnection SERVIDOR -Port 1433`. |
| `no se encuentra el servidor (revise el nombre)` | El nombre no se resuelve por DNS: use el nombre completo o la IP. |
| `respondió, pero no como un SQL Server` | El puerto no es el de SQL Server. Revise el puerto de la instancia. |

**Puertos dinámicos:** el agente guarda el puerto TCP que tenía la instancia al instalarlo. Si la instancia usa
puertos dinámicos y cambia de puerto tras un reinicio, el agente dejará de llegar a ella. Configure un **puerto TCP
fijo** (TCP/IP → *Direcciones IP* → *IPAll* → *Puerto TCP*) y vuelva a ejecutar el asistente.

### `credenciales rechazadas` (HTTP 401 o 403)

El relay rechaza la identidad del agente: Adding lo ha desactivado, se ha dado de alta en otro equipo o se ha
eliminado. El agente reintenta cada 5 minutos. Si no es intencionado, pida a Adding un código de alta nuevo y
ejecute de nuevo el asistente (responda que sí a "¿Quiere configurarlo de nuevo…?").

### `actualización necesaria` (HTTP 426)

El relay exige una versión más nueva del agente. Si la actualización automática está activa se instalará sola;
si no, haga la [actualización manual](#actualización-automática). El agente reintenta cada hora; tras actualizar,
reinicie el servicio para conectar de inmediato.

### El alta (paso 4) falla

| Mensaje | Qué hacer |
|---|---|
| `El código de alta no es válido, ha caducado o ya se usó` | Pida un código nuevo a Adding (caducan a los 7 días y son de un solo uso). |
| `Demasiados intentos. Espere un minuto y vuelva a probar.` | El relay limita los intentos de alta por IP. Espere un minuto. |
| `No se pudo contactar con …` | Revise la salida a Internet, el puerto 443 y el proxy (ver abajo). |

### Problemas de proxy

Síntomas: errores `407`, `No se pudo contactar con…`, o fallos de TLS (`The SSL connection could not be
established`) en el log. Indique el proxy con `--proxy` (o `proxyUrl`), autorice la cuenta del equipo
(`DOMINIO\EQUIPO$`) si el proxy exige autenticación, y excluya el servidor del relay de la inspección TLS. Ver
[Proxy](#proxy).

### Otros mensajes

| Mensaje | Qué hacer |
|---|---|
| `No se pudo descifrar el secreto del agente (¿se copió config.json desde otro equipo?)` | El secreto solo se puede descifrar en el equipo donde se dio de alta. Ejecute el asistente con un código nuevo. |
| `No tiene permisos para leer la configuración: ejecute el comando como administrador.` | Abra la consola con *Ejecutar como administrador*. |
| El asistente termina con `El servicio está en marcha pero aún no ha conectado` | Ejecute `status` pasados unos segundos y revise el log. |
| El log repite `Conexión con el relay cerrada: … Sustituida por una conexión nueva del mismo agente` | Hay otra conexión con la misma identidad (por ejemplo, `run` en una consola mientras el servicio está en marcha). Si no es suya, avise a Adding: puede que alguien tenga el secreto del agente. |

## Preguntas frecuentes (IT y partners de Sage)

**¿Puede Adding ejecutar cualquier consulta en mi SQL Server?**
SageConnected Online se conecta a su SQL Server con el **login SQL que ustedes crean** para SageConnected, y puede
hacer exactamente lo que ese login permita: ni más, ni menos. El agente no añade ni quita permisos, y nunca ve ni
guarda esas credenciales. Recomendamos un login **dedicado**, con contraseña larga y aleatoria, con acceso solo a
las bases de datos de Sage que use SageConnected y con los **permisos mínimos** (nunca `sysadmin`). Por ejemplo:

```sql
CREATE LOGIN sageconnected WITH PASSWORD = '<contraseña larga y aleatoria>', CHECK_POLICY = ON;
USE [BASE_DE_DATOS_DE_SAGE];
CREATE USER sageconnected FOR LOGIN sageconnected;
-- Conceda solo lo que necesite SageConnected (consúltelo con Adding), por ejemplo:
ALTER ROLE db_datareader ADD MEMBER sageconnected;
ALTER ROLE db_datawriter ADD MEMBER sageconnected;
```

Puede complementar esto con la auditoría de inicios de sesión de SQL Server (o SQL Server Audit) y con el registro
de auditoría del agente, que anota cada conexión.

**¿Qué datos pasan por el agente?**
Solo el tráfico TDS entre SageConnected Online y su SQL Server (consultas y resultados), cifrado por el cliente SQL.
El agente copia bytes sin interpretarlos ni guardarlos. Del equipo del agente, el relay solo recibe el identificador
del agente, su versión, el nombre del equipo, el sistema operativo, el destino `host:puerto` (para mostrarlo), el
resultado de la última comprobación SQL y, como en cualquier conexión a Internet, su IP pública.

**¿Está cifrado?**
Sí, en dos capas: (1) la conexión del agente con el relay es un WebSocket sobre TLS (`wss://`, puerto 443) con
validación estándar del certificado; (2) dentro de ella, el tráfico SQL va cifrado de extremo a extremo entre
SageConnected Online y su SQL Server (`Encrypt=yes` en el cliente). Los detalles y sus límites están en
[SECURITY.md](SECURITY.md).

**¿Qué pasa si detengo el servicio?**
SageConnected Online deja de ver sus datos al instante: el relay cierra las conexiones nuevas a su puerto y la
aplicación puede mostrar "el agente está desconectado". Las consultas en curso se interrumpen. En Sage no se pierde
nada. Al iniciarlo de nuevo, reconecta en segundos.

**¿Abre puertos en mi red?**
No. El agente no escucha en ningún puerto. Puede comprobarlo con
`Get-NetTCPConnection -OwningProcess (Get-Process SageConnectedAgent).Id`: solo verá conexiones salientes
(*Established*) hacia el relay y hacia su SQL Server.

**¿Puede el relay pedir al agente que conecte con otro equipo de mi red?**
No. El destino se fija en la instalación y la petición de apertura del relay no lleva destino. Solo un
administrador de este equipo puede cambiarlo (ejecutando de nuevo el asistente o editando `config.json`).

**¿Por qué no usar frp o una VPN?**
frp es una herramienta genérica de reenvío de puertos: puede exponer cualquier destino y Windows Defender clasifica
`frpc.exe` como aplicación potencialmente no deseada (`PUA:Win32/FRProxy`). Una VPN da acceso a nivel de red a
mucho más que su SQL Server y exige configurar su cortafuegos. El agente solo puede llegar a un servidor y puerto,
solo conecta hacia fuera, está firmado, identificado como producto de Adding, es auditable y usted lo controla.

**¿Cómo audito el binario?**

1. Lea el código fuente (licencia MIT). Lo esencial es pequeño: `src/Agent/Tunnel/AgentTunnel.cs` (reenvío),
   `src/Agent/Sql/SqlServerProbe.cs` (conexión al único destino) y `src/Tunnel.Protocol` (protocolo).
2. Compílelo usted mismo con el SDK de .NET 8:
   `dotnet publish src/Agent/Agent.csproj -c Release -r win-x64 -o publish`. Obtendrá un único
   `SageConnectedAgent.exe` autocontenido (sin la clave pública de actualizaciones, la actualización automática
   queda desactivada).
3. Revise los metadatos y la firma de la versión oficial:

   ```powershell
   (Get-Item .\SageConnectedAgent.exe).VersionInfo | Format-List CompanyName, ProductName, FileDescription, ProductVersion, LegalCopyright
   Get-AuthenticodeSignature .\SageConnectedAgent.exe | Format-List Status, SignerCertificate
   Get-FileHash .\SageConnectedAgent.exe -Algorithm SHA256
   ```

   Debe ver *Adding* / *SageConnected Agent* y una firma Authenticode válida de Adding.
4. El ejecutable no está ofuscado, ni comprimido, ni recortado, e incluye los símbolos de depuración: cualquier
   descompilador de .NET muestra el código. La compilación es determinista, pero no garantizamos que su compilación
   sea idéntica byte a byte a la oficial (la firma Authenticode y el entorno de compilación cambian el fichero).

**¿Necesita el agente permisos en SQL Server?**
No. El servicio se ejecuta con la cuenta virtual `NT SERVICE\SageConnectedAgent` y solo reenvía TCP. No le conceda
ningún login.

**¿Puedo conectar varias bases de datos o empresas de Sage?**
Sí, si están en la misma instancia de SQL Server: el agente da acceso a la instancia y SageConnected elige la base
de datos (limitado por los permisos del login). Cada agente tiene un único destino y en cada equipo se instala un
solo agente.

## Desarrollo y prueba local

### Estructura del repositorio

| Carpeta | Contenido |
|---|---|
| `src/Tunnel.Protocol` | Biblioteca compartida: tramas, multiplexación, control de flujo y mensajes. Solo depende de la BCL. |
| `src/Agent` | El agente: servicio de Windows, asistente y CLI en el mismo ejecutable (`SageConnectedAgent.exe`). |
| `src/Relay` | El relay: ASP.NET Core (Kestrel) para Linux, con su `Dockerfile`. |
| `tests/Tunnel.Protocol.Tests`, `tests/Agent.Tests`, `tests/Relay.Tests`, `tests/EndToEnd.Tests` | Pruebas xUnit. |
| `tools/Bench` | Mide la latencia que añade el túnel frente a una conexión directa. |
| `tools/ReleaseSigner` | Genera las claves Ed25519 y firma el manifiesto de actualización. |
| `deploy` | `docker-compose.relay.yml`, vhost de Nginx y notas de systemd. |
| `docs` | Protocolo ([docs/TUNNEL.md](docs/TUNNEL.md)) y despliegue del relay ([docs/RELAY-DEPLOY.md](docs/RELAY-DEPLOY.md)). |

### Compilar y ejecutar las pruebas

Con el SDK de .NET 8, en la raíz del repositorio:

```powershell
dotnet build
dotnet test
```

### Prueba manual local

Necesita un SQL Server accesible desde su equipo (local o por VPN) y un login SQL para probar. Use dos consolas
PowerShell en la raíz del repositorio: la **consola 1** para el relay y la **consola 2**, abierta con *Ejecutar como
administrador*, para todo lo demás.

> **Aviso:** el agente de desarrollo usa la carpeta real `%ProgramData%\SageConnectedAgent`. No haga esta prueba en
> un equipo que tenga un agente real instalado.

**1. Arrancar el relay (consola 1).** El token de administración debe tener al menos 32 caracteres:

```powershell
$bytes = New-Object byte[] 32
[System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
$env:RELAY_ADMIN_TOKEN = -join ($bytes | ForEach-Object { $_.ToString('x2') })
$env:RELAY_ADMIN_TOKEN   # cópielo para la consola 2
dotnet run --project src/Relay
```

`dotnet run` usa el perfil *Development* y, por tanto, `src/Relay/appsettings.Development.json`:

| Escucha | Dirección |
|---|---|
| Pública (WebSocket de agentes, alta, actualizaciones) | `http://127.0.0.1:5080` (`PublicBaseUrl` = `http://localhost:5080`) |
| API de administración | `127.0.0.1:5081` |
| Estado para SageConnected | `127.0.0.1:5082` |
| Puertos de túnel | `127.0.0.1`, rango 21000-21099 |
| Base de datos | `devdata/relay-dev.db`, relativa a la carpeta del proyecto (`src/Relay/devdata`) |

**2. Crear un agente con la API de administración (consola 2):**

```powershell
$env:RELAY_ADMIN_TOKEN = '<el token de la consola 1>'
$params = @{
  Method      = 'Post'
  Uri         = 'http://127.0.0.1:5081/admin/agents'
  Headers     = @{ Authorization = "Bearer $env:RELAY_ADMIN_TOKEN" }
  ContentType = 'application/json'
  Body        = '{"displayName":"Prueba local","allowedSources":["127.0.0.1"]}'
}
$agente = Invoke-RestMethod @params
$agente | Select-Object agentId, port, enrollmentCode, enrollmentCodeWithHost, expiresAt
```

La respuesta incluye `agentId`, `port` (21000 para el primer agente), `enrollmentCode` y `enrollmentCodeWithHost`
(por ejemplo `SCON-7K2M-Q9XT-4HDP@http://localhost:5080`).

**3. Configurar el agente (consola 2):**

```powershell
dotnet run --project src/Agent -- setup --insecure-dev --no-service
```

Cuando lo pida, pegue el `enrollmentCodeWithHost` y elija o escriba su SQL Server (por ejemplo `localhost\SQLEXPRESS`
o `192.168.1.20,1433`). También puede hacerlo sin preguntas:

```powershell
dotnet run --project src/Agent -- setup --insecure-dev --no-service --code $agente.enrollmentCodeWithHost --target "192.168.1.20,1433" --yes
```

Si prefiere probar el ejecutable publicado:

```powershell
dotnet publish src/Agent/Agent.csproj -c Release -r win-x64 -o publish
.\publish\SageConnectedAgent.exe setup --insecure-dev --no-service
```

**4. Ejecutar el agente en la consola (consola 2):**

```powershell
dotnet run --project src/Agent -- run --insecure-dev
```

Verá el aviso de `--insecure-dev` y `Conectado al relay … como «Prueba local»`. Déjelo en marcha y abra otra
consola para el paso siguiente.

**5. Conectar a través del túnel** al puerto del agente (`$agente.port`, normalmente 21000):

```powershell
sqlcmd -S 127.0.0.1,21000 -U <login> -P <contraseña> -C -Q "SELECT @@VERSION"
```

`-C` hace que sqlcmd confíe en el certificado del servidor, necesario porque el nombre del certificado de su SQL
Server no coincidirá con `127.0.0.1`. O mida la latencia con la herramienta de bench (directo frente a túnel):

```powershell
dotnet run -c Release --project tools/Bench -- --direct "Server=SQLHOST,1433;User Id=...;Password=...;Encrypt=True;TrustServerCertificate=True" --tunnel "Server=127.0.0.1,21000;User Id=...;Password=...;Encrypt=True;TrustServerCertificate=True" -n 200
```

**6. Consultar el estado** como lo haría SageConnected (desde `127.0.0.1`, que es el origen permitido):

```powershell
Invoke-RestMethod http://127.0.0.1:5082/status/21000
```

Devuelve `online`, `lastSeen` y `version`. El detalle completo está en
`Invoke-RestMethod http://127.0.0.1:5081/admin/agents -Headers @{ Authorization = "Bearer $env:RELAY_ADMIN_TOKEN" }`,
y cada conexión queda anotada en `%ProgramData%\SageConnectedAgent\logs\audit-*.log`.

**7. Limpiar** (detenga antes el agente y el relay con Ctrl+C):

```powershell
dotnet run --project src/Agent -- uninstall --purge
Remove-Item -Recurse src/Relay/devdata
```

### Prueba de extremo a extremo con un SQL Server real (opcional)

`tests/EndToEnd.Tests` incluye una prueba que ejecuta `SELECT @@VERSION` a través del túnel con un SQL Server real.
Se omite salvo que defina la cadena de conexión:

```powershell
$env:SCON_E2E_SQL_CONNECTION = "Server=SQLHOST,1433;User Id=...;Password=...;Encrypt=True;TrustServerCertificate=True"
dotnet test tests/EndToEnd.Tests
```

## Documentación y licencia

- [docs/TUNNEL.md](docs/TUNNEL.md): especificación del protocolo del túnel.
- [docs/RELAY-DEPLOY.md](docs/RELAY-DEPLOY.md): despliegue y operación del relay (para Adding).
- [SECURITY.md](SECURITY.md): modelo de amenazas y cómo informar de vulnerabilidades.
- [LICENSE](LICENSE): licencia MIT. Copyright (c) 2026 Adding.
