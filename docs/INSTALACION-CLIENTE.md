# SageConnected Online: instalación en su servidor

Para que SageConnected Online pueda consultar su Sage, hay que instalar un pequeño programa, **SageConnected
Agent**, en el servidor donde está el SQL Server de Sage. Son unos cinco minutos.

## Qué recibirá de Adding

- El programa `SageConnectedAgent.exe`.
- Un **código de alta** con la forma `SCON-XXXX-XXXX-XXXX@relay.adding.pro`. Sirve una sola vez y caduca a los 7
  días; si caduca, pídanos otro.

## Qué necesita

- Windows Server 2016 o posterior (o Windows 10/11), de 64 bits, en el servidor de Sage o en un equipo que llegue a él
  y esté siempre encendido.
- Un usuario con permisos de **administrador** de ese equipo.
- Salida a Internet por **HTTPS (puerto 443)** hacia `relay.adding.pro`. No hay que abrir ningún puerto de entrada ni
  tocar el router.

## Instalación

1. Copie `SageConnectedAgent.exe` en una carpeta del servidor, por ejemplo `C:\SageConnected`.
2. Abra **PowerShell como administrador** (menú Inicio, escriba `PowerShell`, botón derecho, *Ejecutar como
   administrador*) y vaya a esa carpeta:

   ```powershell
   cd C:\SageConnected
   ```

3. Ejecute el asistente con su código:

   ```powershell
   .\SageConnectedAgent.exe setup --code SCON-XXXX-XXXX-XXXX@relay.adding.pro
   ```

   El asistente comprueba la conexión, le muestra los SQL Server que encuentra (elija el de Sage), le enseña el nombre
   de su empresa para que lo confirme e instala el servicio de Windows **SageConnected Agent**.

4. Compruebe que está conectado:

   ```powershell
   .\SageConnectedAgent.exe status
   ```

   Debe indicar `Conexión con el relay: conectado`.

Si Windows muestra el aviso *Windows protegió su PC* al ejecutar el programa, pulse *Más información* y *Ejecutar de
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

## Detener o desinstalar

En una consola de PowerShell como administrador:

| Para | Comando |
|---|---|
| Ver el estado | `SageConnectedAgent.exe status` |
| Detenerlo (SageConnected Online deja de ver los datos) | `SageConnectedAgent.exe stop` |
| Volver a ponerlo en marcha | `SageConnectedAgent.exe start` |
| Desinstalarlo por completo | `SageConnectedAgent.exe uninstall --purge` |

También puede detenerlo desde *Servicios* de Windows (servicio **SageConnected Agent**).

## Soporte

Si algo no funciona, envíenos la salida de `SageConnectedAgent.exe status` y el último fichero
`C:\ProgramData\SageConnectedAgent\logs\agent-*.log`. Ninguno de los dos contiene datos de Sage ni contraseñas.
