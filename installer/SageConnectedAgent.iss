; Instalador de Windows de SageConnected Agent (Inno Setup 6.3 o posterior).
; Ojo: en [Code] ninguna línea puede empezar por '[' (Inno Setup la tomaría por el inicio de una sección).
;
; Compilar (después de publicar el agente en publish\agent):
;   ISCC.exe /DAppVersion=1.0.1 installer\SageConnectedAgent.iss
; Resultado: publish\installer\SageConnectedAgent-Setup-1.0.1.exe
;
; Pantallas: bienvenida, condiciones de uso, código de alta (y proxy opcional), servidor SQL, resumen e instalación.
; Cada pantalla se valida con el propio agente (check-code, detect-sql, check-sql); el alta se hace una sola vez,
; justo antes de copiar los archivos (setup --yes --no-service), y al final se instala e inicia el servicio
; (install --start). El instalador nunca pide ni guarda credenciales de SQL Server.
;
; Si el equipo ya tiene un agente configurado, actúa como actualización: conserva la configuración, detiene el
; servicio, sustituye el programa y lo vuelve a iniciar.
;
; Instalación desatendida (por ejemplo, para el informático del cliente). El código de alta va en una variable de
; entorno y nunca en la línea de comandos: Inno Setup copia la línea de comandos en su registro y Windows la
; muestra a otros usuarios del equipo.
;   $env:SAGECONNECTED_CODE = 'SCON-XXXX-XXXX-XXXX@relay.adding.pro'
;   SageConnectedAgent-Setup-1.0.1.exe /VERYSILENT /SUPPRESSMSGBOXES /SQL=SERVIDOR\INSTANCIA [/PROXY=http://proxy:8080]

#define AppName "SageConnected Agent"
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef AgentExe
  #define AgentExe "..\publish\agent\SageConnectedAgent.exe"
#endif

[Setup]
AppId={{9347E605-B493-4C28-8193-48CAF4E71079}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=Adding
AppCopyright=Copyright (c) 2026 Adding
VersionInfoVersion={#AppVersion}
VersionInfoCompany=Adding
VersionInfoDescription=Instalador de {#AppName}
VersionInfoProductName={#AppName}
VersionInfoProductVersion={#AppVersion}
; La misma carpeta que usa el agente (AgentPaths.InstallDirectory).
DefaultDirName={commonpf64}\SageConnected Agent
DisableDirPage=yes
UsePreviousAppDir=no
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
WizardStyle=modern
ShowLanguageDialog=auto
Compression=lzma2/max
SolidCompression=yes
OutputDir=..\publish\installer
OutputBaseFilename=SageConnectedAgent-Setup-{#AppVersion}
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\SageConnectedAgent.exe
; El servicio se detiene y se inicia desde el código de abajo.
CloseApplications=no
RestartApplications=no
SetupLogging=yes
; Firma Authenticode (pendiente del certificado de Adding): definir en ISCC una herramienta "firma" con /S
; y descomentar la línea siguiente.
; SignTool=firma

[Languages]
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"; LicenseFile: "condiciones-es.txt"
Name: "ca"; MessagesFile: "compiler:Languages\Catalan.isl"; LicenseFile: "condicions-ca.txt"

[Files]
Source: "{#AgentExe}"; DestDir: "{app}"; Flags: ignoreversion

[UninstallRun]
; Detiene y elimina el servicio y borra la configuración (los logs se conservan en C:\ProgramData).
Filename: "{app}\SageConnectedAgent.exe"; Parameters: "uninstall --purge"; Flags: runhidden waituntilterminated; RunOnceId: "EliminarServicio"

[UninstallDelete]
; Restos de las actualizaciones automáticas (.old, .failed).
Type: filesandordirs; Name: "{app}"

[CustomMessages]
es.CodeCaption=Código de alta
es.CodeDescription=Vincula este equipo con su empresa en SageConnected Online.
es.CodeSubCaption=Escriba el código que le ha facilitado Adding, completo, por ejemplo SCON-7K2M-Q9XT-4HDP@relay.adding.pro.%n%nDeje el proxy vacío salvo que su informático le indique uno.
es.CodePrompt=Código de alta:
es.ProxyPrompt=Proxy (opcional; por ejemplo http://proxy.empresa.local:8080):
es.CodeMissing=Escriba el código de alta.
es.CheckingCaption=Comprobando
es.CheckingDescription=Un momento, por favor.
es.CheckingCode=Comprobando el código y la conexión con SageConnected Online...
es.SearchingSql=Buscando servidores SQL Server...
es.CheckingSql=Comprobando el servidor SQL...
es.SqlCaption=Servidor SQL de Sage
es.SqlDescription=El único servidor SQL al que podrá acceder SageConnected Online.
es.SqlListLabel=Elija el SQL Server donde está la base de datos de Sage:
es.SqlNoneFound=No se ha encontrado ningún SQL Server automáticamente. Escríbalo abajo.
es.SqlManualLabel=O escríbalo (SERVIDOR\INSTANCIA o SERVIDOR,PUERTO):
es.SqlMissing=Elija un servidor SQL de la lista o escríbalo.
es.SqlFailed=El servidor SQL no responde:%n%n%1%n%nCompruebe el nombre y que SQL Server acepta conexiones TCP.
es.EnrollFailed=No se pudo completar el alta. No se ha instalado nada.%n%n%1
es.ConfirmCompany=Este equipo quedará vinculado a:%n%n%1%n%n¿Es el nombre de su empresa?
es.WrongCompany=El código de alta no corresponde a su empresa y no se ha instalado nada. Pida a Adding el código correcto y vuelva a ejecutar el instalador.
es.SilentMissing=Falta el código de alta (variable de entorno SAGECONNECTED_CODE) o el servidor SQL (/SQL=) para la instalación desatendida.
es.StartingService=Iniciando el servicio y conectando con SageConnected Online...
es.FinishedConnected=SageConnected Agent está instalado y conectado.%n%nEmpresa: %1%n%nEl servicio se inicia solo con Windows. Puede detenerlo desde Servicios o desinstalarlo desde Aplicaciones instaladas en cualquier momento.
es.FinishedNotConnected=SageConnected Agent está instalado, pero todavía no ha conectado con SageConnected Online.%n%nEn una consola como administrador ejecute "C:\Program Files\SageConnected Agent\SageConnectedAgent.exe" status o contacte con Adding.
es.FinishedFailed=El programa se ha instalado, pero el servicio no se pudo iniciar:%n%n%1
es.ReadyUpgrade=Se actualizará SageConnected Agent conservando su configuración actual.
es.ReadyServer=Servidor de SageConnected Online:
es.ReadySql=Servidor SQL:
es.UnknownError=Error desconocido. Consulte el registro de la instalación en la carpeta temporal de Windows.

ca.CodeCaption=Codi d'alta
ca.CodeDescription=Vincula aquest equip amb la vostra empresa a SageConnected Online.
ca.CodeSubCaption=Escriviu el codi que us ha facilitat Adding, sencer, per exemple SCON-7K2M-Q9XT-4HDP@relay.adding.pro.%n%nDeixeu el proxy buit tret que el vostre informàtic us n'indiqui un.
ca.CodePrompt=Codi d'alta:
ca.ProxyPrompt=Proxy (opcional; per exemple http://proxy.empresa.local:8080):
ca.CodeMissing=Escriviu el codi d'alta.
ca.CheckingCaption=Comprovant
ca.CheckingDescription=Un moment, si us plau.
ca.CheckingCode=Comprovant el codi i la connexió amb SageConnected Online...
ca.SearchingSql=Cercant servidors SQL Server...
ca.CheckingSql=Comprovant el servidor SQL...
ca.SqlCaption=Servidor SQL de Sage
ca.SqlDescription=L'únic servidor SQL al qual podrà accedir SageConnected Online.
ca.SqlListLabel=Trieu el SQL Server on hi ha la base de dades de Sage:
ca.SqlNoneFound=No s'ha trobat cap SQL Server automàticament. Escriviu-lo a sota.
ca.SqlManualLabel=O escriviu-lo (SERVIDOR\INSTÀNCIA o SERVIDOR,PORT):
ca.SqlMissing=Trieu un servidor SQL de la llista o escriviu-lo.
ca.SqlFailed=El servidor SQL no respon:%n%n%1%n%nComproveu el nom i que SQL Server accepta connexions TCP.
ca.EnrollFailed=No s'ha pogut completar l'alta. No s'ha instal·lat res.%n%n%1
ca.ConfirmCompany=Aquest equip quedarà vinculat a:%n%n%1%n%nÉs el nom de la vostra empresa?
ca.WrongCompany=El codi d'alta no correspon a la vostra empresa i no s'ha instal·lat res. Demaneu a Adding el codi correcte i torneu a executar l'instal·lador.
ca.SilentMissing=Falta el codi d'alta (variable d'entorn SAGECONNECTED_CODE) o el servidor SQL (/SQL=) per a la instal·lació desatesa.
ca.StartingService=Iniciant el servei i connectant amb SageConnected Online...
ca.FinishedConnected=SageConnected Agent està instal·lat i connectat.%n%nEmpresa: %1%n%nEl servei s'inicia sol amb Windows. El podeu aturar des de Serveis o desinstal·lar des d'Aplicacions instal·lades en qualsevol moment.
ca.FinishedNotConnected=SageConnected Agent està instal·lat, però encara no ha connectat amb SageConnected Online.%n%nEn una consola com a administrador executeu "C:\Program Files\SageConnected Agent\SageConnectedAgent.exe" status o contacteu amb Adding.
ca.FinishedFailed=El programa s'ha instal·lat, però el servei no s'ha pogut iniciar:%n%n%1
ca.ReadyUpgrade=S'actualitzarà SageConnected Agent conservant la configuració actual.
ca.ReadyServer=Servidor de SageConnected Online:
ca.ReadySql=Servidor SQL:
ca.UnknownError=Error desconegut. Consulteu el registre de la instal·lació a la carpeta temporal de Windows.

[Code]
var
  CodePage: TInputQueryWizardPage;
  SqlPage: TWizardPage;
  SqlListLabel: TNewStaticText;
  SqlList: TNewListBox;
  SqlEdit: TNewEdit;
  Progress: TOutputProgressWizardPage;
  SqlTargets: TArrayOfString;
  IsUpgrade: Boolean;
  SqlDetected: Boolean;
  TempAgentPath: String;
  EnrollCode: String;
  ProxyUrl: String;
  RelayHost: String;
  SqlTarget: String;
  CompanyName: String;
  FinishText: String;
  ResultCounter: Integer;

function ConfigFile: String;
begin
  Result := ExpandConstant('{commonappdata}\SageConnectedAgent\config.json');
end;

function InstalledAgent: String;
begin
  Result := ExpandConstant('{app}\SageConnectedAgent.exe');
end;

{ Copia del agente en la carpeta temporal del instalador, para las comprobaciones previas. }
function TempAgent: String;
begin
  if TempAgentPath = '' then
  begin
    ExtractTemporaryFile('SageConnectedAgent.exe');
    TempAgentPath := ExpandConstant('{tmp}\SageConnectedAgent.exe');
  end;
  Result := TempAgentPath;
end;

{ Entre comillas para la línea de comandos, sin comillas internas ni barras finales que las anularían. }
function Quote(const Value: String): String;
var
  S: String;
begin
  S := Trim(Value);
  StringChangeEx(S, '"', '', True);
  while (Length(S) > 0) and (S[Length(S)] = '\') do
    Delete(S, Length(S), 1);
  Result := '"' + S + '"';
end;

{ Ejecuta el agente con --result y devuelve si terminó bien. ResultFile queda con el INI de respuesta.
  Command es solo el nombre del comando, para el registro: los parámetros pueden incluir el código de alta. }
function RunAgent(const Exe, Command, Params: String; var ResultFile: String): Boolean;
var
  ProcessExitCode: Integer;
begin
  ResultCounter := ResultCounter + 1;
  ResultFile := ExpandConstant('{tmp}\resultado-') + IntToStr(ResultCounter) + '.ini';
  DeleteFile(ResultFile);
  Log('SageConnectedAgent.exe ' + Command);
  if not Exec(Exe, Command + ' ' + Params + ' --result ' + Quote(ResultFile), '', SW_HIDE, ewWaitUntilTerminated, ProcessExitCode) then
  begin
    Log('No se pudo ejecutar el agente: ' + SysErrorMessage(ProcessExitCode));
    Result := False;
    Exit;
  end;
  Result := GetIniString('result', 'ok', '0', ResultFile) = '1';
  Log('Resultado: ' + IntToStr(ProcessExitCode) + ' ' + GetIniString('result', 'error', '', ResultFile));
end;

{ Código de alta para la instalación desatendida. No se acepta en la línea de comandos (/CODE=): Inno Setup la
  copia entera en su registro y Windows la muestra a otros usuarios del equipo. }
function EnvironmentCode: String;
begin
  Result := Trim(GetEnv('SAGECONNECTED_CODE'));
end;

function ResultError(const ResultFile: String): String;
begin
  Result := GetIniString('result', 'error', '', ResultFile);
  if Result = '' then
    Result := CustomMessage('UnknownError');
end;

function InitializeSetup: Boolean;
begin
  IsUpgrade := FileExists(ConfigFile);
  if IsUpgrade then
    Log('Ya hay un agente configurado: se actualiza conservando la configuración.');
  Result := True;
end;

procedure SqlListClick(Sender: TObject);
begin
  if SqlList.ItemIndex >= 0 then
    SqlEdit.Text := '';
end;

procedure SqlEditChange(Sender: TObject);
begin
  if Trim(SqlEdit.Text) <> '' then
    SqlList.ItemIndex := -1;
end;

procedure InitializeWizard;
var
  ManualLabel: TNewStaticText;
begin
  CodePage := CreateInputQueryPage(wpLicense, CustomMessage('CodeCaption'), CustomMessage('CodeDescription'),
    CustomMessage('CodeSubCaption'));
  CodePage.Add(CustomMessage('CodePrompt'), False);
  CodePage.Add(CustomMessage('ProxyPrompt'), False);
  CodePage.Values[0] := EnvironmentCode;
  CodePage.Values[1] := ExpandConstant('{param:PROXY|}');

  SqlPage := CreateCustomPage(CodePage.ID, CustomMessage('SqlCaption'), CustomMessage('SqlDescription'));

  SqlListLabel := TNewStaticText.Create(SqlPage);
  SqlListLabel.Parent := SqlPage.Surface;
  SqlListLabel.Top := 0;
  SqlListLabel.Width := SqlPage.SurfaceWidth;
  SqlListLabel.AutoSize := False;
  SqlListLabel.WordWrap := True;
  SqlListLabel.Height := ScaleY(30);
  SqlListLabel.Caption := CustomMessage('SqlListLabel');

  SqlList := TNewListBox.Create(SqlPage);
  SqlList.Parent := SqlPage.Surface;
  SqlList.Top := SqlListLabel.Top + SqlListLabel.Height + ScaleY(4);
  SqlList.Width := SqlPage.SurfaceWidth;
  SqlList.Height := ScaleY(110);
  SqlList.OnClick := @SqlListClick;

  ManualLabel := TNewStaticText.Create(SqlPage);
  ManualLabel.Parent := SqlPage.Surface;
  ManualLabel.Top := SqlList.Top + SqlList.Height + ScaleY(12);
  ManualLabel.Width := SqlPage.SurfaceWidth;
  ManualLabel.Caption := CustomMessage('SqlManualLabel');

  SqlEdit := TNewEdit.Create(SqlPage);
  SqlEdit.Parent := SqlPage.Surface;
  SqlEdit.Top := ManualLabel.Top + ManualLabel.Height + ScaleY(4);
  SqlEdit.Width := SqlPage.SurfaceWidth;
  SqlEdit.Text := ExpandConstant('{param:SQL|}');
  SqlEdit.OnChange := @SqlEditChange;

  Progress := CreateOutputProgressPage(CustomMessage('CheckingCaption'), CustomMessage('CheckingDescription'));
end;

{ Actualización: el código, el servidor SQL y las condiciones ya se aceptaron en la instalación original. }
function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := IsUpgrade and ((PageID = wpLicense) or (PageID = CodePage.ID) or (PageID = SqlPage.ID));
end;

procedure DetectSqlServers;
var
  ResultFile, Section, Line, Version: String;
  I, Count: Integer;
begin
  SqlDetected := True;
  SqlList.Items.Clear;
  Count := 0;
  if RunAgent(TempAgent, 'detect-sql', '', ResultFile) then
    Count := StrToIntDef(GetIniString('result', 'count', '0', ResultFile), 0);
  SetArrayLength(SqlTargets, Count);
  for I := 1 to Count do
  begin
    Section := 'sql' + IntToStr(I);
    SqlTargets[I - 1] := GetIniString(Section, 'target', '', ResultFile);
    Line := SqlTargets[I - 1];
    Version := GetIniString(Section, 'version', '', ResultFile);
    if Version <> '' then
      Line := Line + '   (' + Version + ')';
    SqlList.Items.Add(Line);
  end;
  if Count = 0 then
    SqlListLabel.Caption := CustomMessage('SqlNoneFound')
  else if Trim(SqlEdit.Text) = '' then
    SqlList.ItemIndex := 0;
end;

function CheckCodePage: Boolean;
var
  ResultFile, Params: String;
begin
  EnrollCode := Trim(CodePage.Values[0]);
  ProxyUrl := Trim(CodePage.Values[1]);
  if EnrollCode = '' then
  begin
    SuppressibleMsgBox(CustomMessage('CodeMissing'), mbError, MB_OK, IDOK);
    Result := False;
    Exit;
  end;

  Params := '--code ' + Quote(EnrollCode);
  if ProxyUrl <> '' then
    Params := Params + ' --proxy ' + Quote(ProxyUrl);

  Progress.SetText(CustomMessage('CheckingCode'), '');
  Progress.Show;
  try
    Result := RunAgent(TempAgent, 'check-code', Params, ResultFile);
    if Result then
    begin
      RelayHost := GetIniString('result', 'relay', '', ResultFile);
      if not SqlDetected then
      begin
        Progress.SetText(CustomMessage('SearchingSql'), '');
        DetectSqlServers;
      end;
    end;
  finally
    Progress.Hide;
  end;

  if not Result then
    SuppressibleMsgBox(ResultError(ResultFile), mbError, MB_OK, IDOK);
end;

function CheckSqlPage: Boolean;
var
  ResultFile: String;
begin
  SqlTarget := Trim(SqlEdit.Text);
  if (SqlTarget = '') and (SqlList.ItemIndex >= 0) then
    SqlTarget := SqlTargets[SqlList.ItemIndex];
  if SqlTarget = '' then
  begin
    SuppressibleMsgBox(CustomMessage('SqlMissing'), mbError, MB_OK, IDOK);
    Result := False;
    Exit;
  end;

  Progress.SetText(CustomMessage('CheckingSql'), SqlTarget);
  Progress.Show;
  try
    Result := RunAgent(TempAgent, 'check-sql', '--target ' + Quote(SqlTarget), ResultFile);
  finally
    Progress.Hide;
  end;

  if not Result then
    SuppressibleMsgBox(FmtMessage(CustomMessage('SqlFailed'), [ResultError(ResultFile)]), mbError, MB_OK, IDOK);
end;

{ En una instalación silenciosa Inno Setup también "pulsa" Siguiente en cada página. Ahí no se comprueba nada:
  PrepareToInstall hace el alta completa, que valida el código y el servidor SQL, y si falla termina con el
  código 7. Un MsgBox en modo silencioso dejaría el instalador esperando un clic que nadie puede dar. }
function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if WizardSilent then
    Exit;
  if CurPageID = CodePage.ID then
    Result := CheckCodePage
  else if CurPageID = SqlPage.ID then
    Result := CheckSqlPage;
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo,
  MemoGroupInfo, MemoTasksInfo: String): String;
begin
  if IsUpgrade then
    Result := CustomMessage('ReadyUpgrade')
  else
    Result := CustomMessage('ReadyServer') + NewLine + Space + RelayHost + NewLine + NewLine +
      CustomMessage('ReadySql') + NewLine + Space + SqlTarget;
end;

{ Antes de copiar archivos: en una actualización se detiene el servicio; en una instalación nueva se hace el
  alta (una sola vez: el código deja de valer) y se pide confirmar la empresa. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultFile, Params: String;
  ProcessExitCode: Integer;
begin
  Result := '';
  if IsUpgrade then
  begin
    if FileExists(InstalledAgent) then
    begin
      Exec(InstalledAgent, 'stop', '', SW_HIDE, ewWaitUntilTerminated, ProcessExitCode);
      Sleep(2000);
    end;
    Exit;
  end;

  if WizardSilent then
  begin
    EnrollCode := EnvironmentCode;
    SqlTarget := Trim(ExpandConstant('{param:SQL|}'));
    ProxyUrl := Trim(ExpandConstant('{param:PROXY|}'));
    if (EnrollCode = '') or (SqlTarget = '') then
    begin
      Result := CustomMessage('SilentMissing');
      Exit;
    end;
  end;

  Params := '--yes --no-service --code ' + Quote(EnrollCode) + ' --target ' + Quote(SqlTarget);
  if ProxyUrl <> '' then
    Params := Params + ' --proxy ' + Quote(ProxyUrl);
  if not RunAgent(TempAgent, 'setup', Params, ResultFile) then
  begin
    Result := FmtMessage(CustomMessage('EnrollFailed'), [ResultError(ResultFile)]);
    Exit;
  end;

  CompanyName := GetIniString('result', 'displayName', '', ResultFile);
  if not WizardSilent then
    if MsgBox(FmtMessage(CustomMessage('ConfirmCompany'), [CompanyName]), mbConfirmation, MB_YESNO) <> IDYES then
    begin
      RunAgent(TempAgent, 'uninstall', '--purge', ResultFile);
      Result := CustomMessage('WrongCompany');
    end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultFile: String;
begin
  if CurStep <> ssPostInstall then
    Exit;

  WizardForm.StatusLabel.Caption := CustomMessage('StartingService');
  if RunAgent(InstalledAgent, 'install', '--start', ResultFile) then
  begin
    if GetIniString('result', 'connected', '0', ResultFile) = '1' then
      FinishText := FmtMessage(CustomMessage('FinishedConnected'), [GetIniString('result', 'displayName', CompanyName, ResultFile)])
    else
      FinishText := CustomMessage('FinishedNotConnected');
  end
  else
    FinishText := FmtMessage(CustomMessage('FinishedFailed'), [ResultError(ResultFile)]);
  Log(FinishText);
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and (FinishText <> '') then
    WizardForm.FinishedLabel.Caption := FinishText;
end;
