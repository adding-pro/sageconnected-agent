# SageConnected Online: instalación en su servidor

Para que SageConnected Online pueda consultar su Sage, hay que instalar un pequeño programa, **SageConnected
Agent**, en el servidor donde está el SQL Server de Sage. Son unos cinco minutos.

## Qué recibirá de Adding

- El instalador `SageConnectedAgent-Setup-X.Y.Z.exe`.
- Un **código de alta** con la forma `SCON-XXXX-XXXX-XXXX@relay.adding.pro`. Sirve una sola vez y caduca a los 7
  días; si caduca, pídanos otro.

## Qué necesita

- Windows Server 2016 o posterior (o Windows 10/11), de 64 bits, en el servidor de Sage o en un equipo que llegue a él
  y esté siempre encendido.
- Un usuario con permisos de **administrador** de ese equipo.
- Salida a Internet por **HTTPS (puerto 443)** hacia `relay.adding.pro`. No hay que abrir ningún puerto de entrada ni
  tocar el router.

## Instalación

1. Copie el instalador en el servidor y ábralo con doble clic. Acepte el aviso de Windows que pide permisos de
   administrador.
2. Lea y acepte las **condiciones de uso**.
3. Escriba el **código de alta**, completo. Deje el campo del proxy vacío salvo que su informático le indique uno.
4. Elija el **SQL Server de Sage** de la lista (o escríbalo, por ejemplo `SERVIDOR\SAGE`).
5. Pulse **Instalar**. El instalador le mostrará el nombre de su empresa: confirme que es correcto.
6. La última pantalla le confirma que SageConnected Agent está **instalado y conectado**.

El instalador no le pedirá ningún usuario ni contraseña de SQL Server.

Si Windows muestra el aviso *Windows protegió su PC* al abrir el instalador, pulse *Más información* y *Ejecutar de
todas formas*.

## Qué hace y qué no hace

- Abre **una conexión saliente cifrada** con SageConnected Online y, a través de ella, deja pasar las consultas al
  **único SQL Server** que eligió en la instalación. No puede conectar con ningún otro equipo de su red.
- **No guarda** datos de Sage ni contraseñas de SQL Server, y no lee el contenido de las consultas.
- Deja constancia de cada conexión (hora, duración, bytes) en `C:\ProgramData\SageConnectedAgent\logs`.

## Usuario de SQL Server de solo lectura

SageConnected Online entra en SQL Server con un usuario propio. Le recomendamos que sea de **solo lectura**, para que
nada pueda modificar los datos de Sage. Su informático puede crearlo con SQL Server Management Studio (cambie el
nombre de la base de datos si no es `Sage` y elija una contraseña segura):

```sql
CREATE LOGIN sageconnected WITH PASSWORD = '<contraseña segura>', CHECK_POLICY = ON;
USE Sage;
CREATE USER sageconnected FOR LOGIN sageconnected;
ALTER ROLE db_datareader ADD MEMBER sageconnected;
DENY INSERT, UPDATE, DELETE, ALTER, EXECUTE TO sageconnected;
```

Después, facilítenos el usuario y la contraseña por un canal seguro (no por correo en claro).

## Detener, actualizar o desinstalar

- **Detener:** en *Servicios* de Windows, servicio **SageConnected Agent** → *Detener*. Mientras esté detenido,
  SageConnected Online no ve los datos.
- **Actualizar:** el agente se actualiza solo. Si le enviamos un instalador nuevo, ábralo: conserva la
  configuración y no pide el código.
- **Desinstalar:** *Configuración* → *Aplicaciones* → *Aplicaciones instaladas* → **SageConnected Agent** →
  *Desinstalar*.

## Soporte

Si algo no funciona, envíenos la salida de este comando (en PowerShell como administrador) y el último fichero
`C:\ProgramData\SageConnectedAgent\logs\agent-*.log`. Ninguno de los dos contiene datos de Sage ni contraseñas.

```powershell
& "C:\Program Files\SageConnected Agent\SageConnectedAgent.exe" status
```

## Instalación sin ventanas (para informáticos)

```powershell
$env:SAGECONNECTED_CODE = 'SCON-XXXX-XXXX-XXXX@relay.adding.pro'
.\SageConnectedAgent-Setup-X.Y.Z.exe /VERYSILENT /SUPPRESSMSGBOXES /SQL="SERVIDOR\SAGE"
```

Ejecútelo en una consola de PowerShell **como administrador**. El código de alta va en la variable
`SAGECONNECTED_CODE`, no en la línea de comandos, para que no quede en el registro del instalador. Opcional:
`/PROXY=http://proxy.empresa.local:8080`. Termina con el código `0` si todo ha ido bien y con el `7` si el alta ha
fallado (en ese caso no se instala nada).
