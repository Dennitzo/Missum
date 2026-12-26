; Missum Labs – Installer (Inno Setup 6.1 or newer). Built by windows\build-installer.ps1, which passes:
;   AppVersion   release version, e.g. 2.1.0 or 2.1.0-rc1
;   ImageVersion numeric x.y.z (app assembly version = Docker image tag = AiStack folder name)
;   AppDir       the portable build (artifacts\portable\win-x64)
;   StackDir     the AI stack sources (artifacts\aistack\<ImageVersion>)
;   OutputDir    where Missum-Setup-<AppVersion>.exe is written
;
; Per-user installation without administrator rights. The installer sets up everything Missum needs
; except the local models (Modell Hub): it checks the requirements, offers Docker Desktop, copies the
; app and the AI stack sources, downloads the Unsloth llama.cpp build that fits this PC's NVIDIA GPU and
; CUDA driver from GitHub (the installer itself carries none), for images and videos also the stable-diffusion.cpp build
; that draws with the Text-to-Image and Text-to-Video models of the Modell Hub, and then runs install-ai-stack.ps1, which downloads the worker models,
; builds the Docker images on this PC and starts the services. Its progress, newest log lines and an
; abort button are shown on the "Lokaler KI-Stack" page. Running the installer again repairs or updates
; the stack; every step is idempotent.

#ifndef AppVersion
  #error AppVersion must be defined (/DAppVersion=x.y.z)
#endif

#define StackTarget "{localappdata}\Missum\AiStack\" + ImageVersion
; Missum's managed llama.cpp folder (default of ASSISTANT_LLAMA_INSTALL_ROOT); the downloaded build is installed there.
#define LlamaTarget "{localappdata}\Missum\NativeRuntime\llama.cpp"
; Where the native supervisor looks for sd-server.exe (workers\coding\image_runtime.py, find_server).
#define ImageTarget "{localappdata}\Missum\NativeRuntime\stable-diffusion.cpp"
; Tests of the installer UI may pass /DSetupScript=<stand-in script>; releases use the real one.
#ifndef SetupScript
  #define SetupScript SourcePath + "\install-ai-stack.ps1"
#endif

[Setup]
AppId={{6B0E2B9C-3F5A-4C1E-9D7B-8A2F4E6C1D35}
AppName=Missum Labs
AppVersion={#AppVersion}
AppVerName=Missum Labs {#AppVersion}
AppPublisher=Missum
AppPublisherURL=https://github.com/Dennitzo/Missum
AppSupportURL=https://github.com/Dennitzo/Missum/issues
AppUpdatesURL=https://github.com/Dennitzo/Missum/releases
DefaultDirName={localappdata}\Programs\Missum
DefaultGroupName=Missum Labs
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir={#OutputDir}
OutputBaseFilename=Missum-Setup-{#AppVersion}
SetupIconFile={#SourcePath}\..\..\src\Missum.App\Assets\AppLogo.ico
UninstallDisplayIcon={app}\Missum Labs.exe
UninstallDisplayName=Missum Labs
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "de"; MessagesFile: "compiler:Languages\German.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
de.TypeFull=Vollständig: Chat, Websuche, Medien, Sprache, Bild- und Videogenerierung
de.TypeBase=Basis: Chat, Websuche und Medien
de.TypeCustom=Benutzerdefiniert
de.ComponentCore=Missum und lokaler KI-Stack (Gateway, Websuche, Medien)
de.ComponentSpeech=Sprache: Transkription, Sprechererkennung, Sprachausgabe (etwa 30 GB)
de.ComponentImage=Bild- und Videogenerierung: Laufzeit stable-diffusion.cpp (etwa 1,4 GB; die Modelle lädst du im Modell Hub)
de.TaskStack=Lokalen KI-Stack jetzt einrichten (empfohlen; lädt Modelle und baut die Docker-Images)
de.DesktopIcon=Desktop-Verknüpfung erstellen
de.Requirements=Voraussetzungen
de.RequirementsDescription=Der lokale KI-Stack von Missum läuft in Docker Desktop und braucht eine NVIDIA-Grafikkarte.
de.InstallDocker=Docker Desktop jetzt mit winget installieren (fragt nach Administratorrechten)
de.NoDockerContinue=Ohne Docker Desktop lässt sich der lokale KI-Stack nicht einrichten. Trotzdem fortfahren?
de.NoGpuContinue=Es wurde keine NVIDIA-Grafikkarte gefunden. Die Missum-Dienste brauchen eine NVIDIA-GPU mit aktuellem Treiber; die Einrichtung des KI-Stacks wird voraussichtlich fehlschlagen. Trotzdem fortfahren?
de.StackCaption=Lokaler KI-Stack
de.StackDescription=Missum lädt die Modelle, baut die Docker-Images auf diesem PC und startet die Dienste. Beim ersten Mal dauert das je nach Internetverbindung 20 bis 90 Minuten.
de.StackStarting=Einrichtung wird gestartet …
de.StackAbort=Einrichtung abbrechen
de.StackAbortConfirm=Die Einrichtung des KI-Stacks abbrechen? Bereits geladene Dateien bleiben erhalten; ein erneuter Start des Installers setzt dort fort.
de.StackAborting=Wird abgebrochen …
de.StackFailed=Der lokale KI-Stack konnte nicht eingerichtet werden:%n%n%1%n%nErneut versuchen?
de.StackNotStarted=Die Einrichtung des KI-Stacks konnte nicht gestartet werden.
de.DockerRestart=Docker Desktop wurde gerade installiert und braucht vermutlich einen Neustart von Windows.%n%nNach dem Neustart öffnet sich der Missum-Installer erneut und setzt die Einrichtung fort. Jetzt so vormerken?
de.StackIncomplete=Missum ist installiert, der lokale KI-Stack ist aber noch nicht eingerichtet. Führe diesen Installer erneut aus, sobald Docker Desktop bereit ist; er setzt die Einrichtung fort.
de.LaunchApp=Missum starten
de.SetupLlama=Unsloth llama.cpp für diese Grafikkarte wird geladen und eingerichtet …
de.SetupImage=Laufzeit für Bilder und Videos (stable-diffusion.cpp, etwa 1 GB) wird geladen und eingerichtet …
de.RemoveStack=Sollen auch die Docker-Dienste und -Images von Missum entfernt werden? (Docker Desktop muss dafür laufen.)
de.RemoveData=Sollen auch die Missum-KI-Daten (Modelle unter %1) entfernt werden?
en.TypeFull=Full: chat, web search, media, speech, image and video generation
en.TypeBase=Base: chat, web search and media
en.TypeCustom=Custom
en.ComponentCore=Missum and local AI stack (gateway, web search, media)
en.ComponentSpeech=Speech: transcription, speaker recognition, speech output (about 30 GB)
en.ComponentImage=Image and video generation: stable-diffusion.cpp runtime (about 1.4 GB; you load the models in the Model Hub)
en.TaskStack=Set up the local AI stack now (recommended; downloads models and builds the Docker images)
en.DesktopIcon=Create a desktop shortcut
en.Requirements=Requirements
en.RequirementsDescription=The local Missum AI stack runs in Docker Desktop and needs an NVIDIA graphics card.
en.InstallDocker=Install Docker Desktop now with winget (asks for administrator rights)
en.NoDockerContinue=Without Docker Desktop the local AI stack cannot be set up. Continue anyway?
en.NoGpuContinue=No NVIDIA graphics card was found. The Missum services need an NVIDIA GPU with a current driver; setting up the AI stack will probably fail. Continue anyway?
en.StackCaption=Local AI stack
en.StackDescription=Missum downloads the models, builds the Docker images on this PC and starts the services. The first time this takes 20 to 90 minutes depending on your connection.
en.StackStarting=Starting the setup …
en.StackAbort=Cancel setup
en.StackAbortConfirm=Cancel the AI stack setup? Downloaded files are kept; running the installer again continues from there.
en.StackAborting=Cancelling …
en.StackFailed=The local AI stack could not be set up:%n%n%1%n%nTry again?
en.StackNotStarted=The AI stack setup could not be started.
en.DockerRestart=Docker Desktop was just installed and probably needs a Windows restart.%n%nAfter the restart the Missum installer opens again and continues the setup. Schedule that now?
en.StackIncomplete=Missum is installed, but the local AI stack is not set up yet. Run this installer again once Docker Desktop is ready; it continues the setup.
en.LaunchApp=Start Missum
en.SetupLlama=Downloading and setting up Unsloth llama.cpp for this graphics card …
en.SetupImage=Downloading and setting up the runtime for images and videos (stable-diffusion.cpp, about 1 GB) …
en.RemoveStack=Also remove the Missum Docker services and images? (Docker Desktop must be running.)
en.RemoveData=Also remove the Missum AI data (models in %1)?

[Types]
Name: "full"; Description: "{cm:TypeFull}"
Name: "base"; Description: "{cm:TypeBase}"
Name: "custom"; Description: "{cm:TypeCustom}"; Flags: iscustom

[Components]
; Disk space: images and build cache of the base services, plus images and worker models per option.
Name: "core"; Description: "{cm:ComponentCore}"; Types: full base custom; Flags: fixed; ExtraDiskSpaceRequired: 12884901888
Name: "speech"; Description: "{cm:ComponentSpeech}"; Types: full; ExtraDiskSpaceRequired: 31500000000
; The archives (1.0 GB) and the unpacked build (1.4 GB) exist side by side for a moment.
Name: "image"; Description: "{cm:ComponentImage}"; Types: full; ExtraDiskSpaceRequired: 2600000000

[Tasks]
Name: "aistack"; Description: "{cm:TaskStack}"
Name: "desktopicon"; Description: "{cm:DesktopIcon}"; Flags: unchecked

[Files]
Source: "{#AppDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StackDir}\*"; DestDir: "{#StackTarget}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SetupScript}"; DestDir: "{#StackTarget}"; DestName: "install-ai-stack.ps1"; Flags: ignoreversion
Source: "{#SourcePath}\run-ai-stack-setup.cmd"; DestDir: "{#StackTarget}"; Flags: ignoreversion
; The [Run] steps below. The app carries these scripts inside its single-file executable, so they are not in {app}.
Source: "{#SourcePath}\..\manage-llama-server.ps1"; DestDir: "{tmp}"; Flags: deleteafterinstall
Source: "{#SourcePath}\..\manage-image-runtime.ps1"; DestDir: "{tmp}"; Flags: deleteafterinstall; Components: image

[Icons]
Name: "{autoprograms}\Missum Labs"; Filename: "{app}\Missum Labs.exe"
Name: "{autodesktop}\Missum Labs"; Filename: "{app}\Missum Labs.exe"; Tasks: desktopicon

[Run]
; The Unsloth llama.cpp build for this PC: chosen from the release manifest for the NVIDIA GPU and CUDA driver,
; downloaded from GitHub (SHA-256 checked), checked against the GPUs and pinned (a newer pinned build stays).
; If this fails (offline, no CUDA device), Missum loads a matching build when its runtime first starts.
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File ""{tmp}\manage-llama-server.ps1"" -Action Setup -InstallRoot ""{#LlamaTarget}"" -SkipFirewall"; StatusMsg: "{cm:SetupLlama}"; Flags: runhidden waituntilterminated
; The program that draws images and videos, pinned and SHA-256 checked. Without it (component not chosen, offline) Missum
; loads it as soon as a Text-to-Image or Text-to-Video model is installed in the Modell Hub.
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File ""{tmp}\manage-image-runtime.ps1"" -InstallRoot ""{#ImageTarget}"""; StatusMsg: "{cm:SetupImage}"; Flags: runhidden waituntilterminated; Components: image
Filename: "{app}\Missum Labs.exe"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: filesandordirs; Name: "{#StackTarget}"

[Code]
const
  ResumeValueName = 'MissumLabsSetup';

var
  RequirementsPage: TOutputMsgMemoWizardPage;
  DockerBox: TNewCheckBox;
  DockerMissing, GpuReady: Boolean;
  StackPage: TOutputProgressWizardPage;
  StackLog: TNewMemo;
  StackAbortButton: TNewButton;
  StatusDirectory: String;
  StackIncomplete, RestartForDocker, DockerInstalledNow: Boolean;

function CommandSucceeds(const FileName, Params: String): Boolean;
var
  ResultCode: Integer;
begin
  Result := Exec(FileName, Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
end;

function OnPath(const Tool: String): Boolean;
begin
  Result := CommandSucceeds(ExpandConstant('{cmd}'), '/C where ' + Tool + ' >NUL 2>NUL');
end;

function Mark(const Met: Boolean): String;
begin
  if Met then Result := '[OK]    ' else Result := '[FEHLT] ';
end;

function StripBom(const S: String): String;
begin
  Result := S;
  if (Length(Result) > 0) and (Ord(Result[1]) = $FEFF) then Delete(Result, 1, 1);
end;

procedure StackAbortClick(Sender: TObject);
begin
  if MsgBox(CustomMessage('StackAbortConfirm'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
  begin
    SaveStringToFile(StatusDirectory + '\cancel', '1', False);
    StackAbortButton.Enabled := False;
    StackPage.SetText(CustomMessage('StackAborting'), '');
  end;
end;

procedure InitializeWizard;
var
  Report: String;
  WslReady: Boolean;
  FreeMB, TotalMB: Cardinal;
begin
  DockerMissing := not OnPath('docker') and not FileExists(ExpandConstant('{commonpf64}\Docker\Docker\Docker Desktop.exe'));
  WslReady := CommandSucceeds(ExpandConstant('{sys}\wsl.exe'), '--status');
  GpuReady := OnPath('nvidia-smi') or FileExists(ExpandConstant('{sys}\nvidia-smi.exe'));
  if not GetSpaceOnDisk(ExpandConstant('{localappdata}'), True, FreeMB, TotalMB) then FreeMB := 0;

  Report :=
    Mark(not DockerMissing) + 'Docker Desktop (Linux-Container, WSL2-Backend)' + #13#10 +
    Mark(WslReady) + 'Windows-Subsystem für Linux (WSL2)' + #13#10 +
    Mark(GpuReady) + 'NVIDIA-Grafikkarte mit aktuellem Treiber (nvidia-smi)' + #13#10 +
    Mark(FreeMB >= 49000) + Format('Freier Speicher: %d GB (vollständig etwa 49 GB für Images, Laufzeiten und Sprachmodelle)', [FreeMB div 1024]) + #13#10 + #13#10 +
    'Nach dem Kopieren richtet der Installer den lokalen KI-Stack vollständig ein: Er lädt die ' +
    'gewählten Sprachmodelle, baut die Docker-Images auf diesem PC (Docker lädt die ' +
    'Basis-Images automatisch) und startet die Dienste. Danach ist Missum einsatzbereit; das ' +
    'Chat-Modell und, falls du Bilder oder Videos erstellen möchtest, ein Text-to-Image- oder ' +
    'Text-to-Video-Modell wählst und lädst du in Missum im Modell Hub.';

  RequirementsPage := CreateOutputMsgMemoPage(wpSelectTasks, CustomMessage('Requirements'),
    CustomMessage('RequirementsDescription'), '', Report);
  DockerBox := TNewCheckBox.Create(RequirementsPage);
  DockerBox.Parent := RequirementsPage.Surface;
  DockerBox.Caption := CustomMessage('InstallDocker');
  DockerBox.Width := RequirementsPage.SurfaceWidth;
  DockerBox.Checked := DockerMissing and OnPath('winget');
  DockerBox.Enabled := DockerMissing and OnPath('winget');
  DockerBox.Visible := DockerMissing;
  RequirementsPage.RichEditViewer.Height := RequirementsPage.RichEditViewer.Height - ScaleY(28);
  DockerBox.Top := RequirementsPage.RichEditViewer.Top + RequirementsPage.RichEditViewer.Height + ScaleY(8);

  { Shown only while install-ai-stack.ps1 runs (after the files are copied). }
  StackPage := CreateOutputProgressPage(CustomMessage('StackCaption'), CustomMessage('StackDescription'));
  StackLog := TNewMemo.Create(StackPage);
  StackLog.Parent := StackPage.Surface;
  StackLog.ReadOnly := True;
  StackLog.ScrollBars := ssVertical;
  StackLog.WordWrap := False;
  StackLog.Font.Name := 'Consolas';
  StackLog.Left := 0;
  StackLog.Width := StackPage.SurfaceWidth;
  StackLog.Top := StackPage.ProgressBar.Top + StackPage.ProgressBar.Height + ScaleY(12);
  StackAbortButton := TNewButton.Create(StackPage);
  StackAbortButton.Parent := StackPage.Surface;
  StackAbortButton.Caption := CustomMessage('StackAbort');
  StackAbortButton.Width := ScaleX(160);
  StackAbortButton.Height := WizardForm.CancelButton.Height;
  StackAbortButton.Left := StackPage.SurfaceWidth - StackAbortButton.Width;
  StackAbortButton.Top := StackPage.SurfaceHeight - StackAbortButton.Height;
  StackAbortButton.OnClick := @StackAbortClick;
  StackLog.Height := StackAbortButton.Top - StackLog.Top - ScaleY(8);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID = RequirementsPage.ID) and WizardIsTaskSelected('aistack') then
  begin
    if DockerMissing and not DockerBox.Checked then
      Result := MsgBox(CustomMessage('NoDockerContinue'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
    if Result and not GpuReady then
      Result := MsgBox(CustomMessage('NoGpuContinue'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
  end;
end;

function SelectedComponents: String;
begin
  Result := '';
  if WizardIsComponentSelected('speech') then Result := 'speech';
end;

{ Runs install-ai-stack.ps1 hidden and mirrors its status file on StackPage until it ends.
  Returns its exit code (0 done, 1 failed, 2 cancelled) and the error text in ErrorText. }
function RunStackSetup(var ErrorText: String): Integer;
var
  StackDir, ExitFile, StatusFile, Title, Detail, Log, LastTitle, LastDetail, LastLog: String;
  Lines: TArrayOfString;
  ExitText: AnsiString;
  ResultCode, Position, I: Integer;
begin
  Result := 1;
  ErrorText := '';
  StackDir := ExpandConstant('{#StackTarget}');
  StatusDirectory := ExpandConstant('{tmp}\aistack-status');
  ForceDirectories(StatusDirectory);
  ExitFile := StatusDirectory + '\exit-code.txt';
  StatusFile := StatusDirectory + '\status.txt';
  DeleteFile(ExitFile);
  DeleteFile(StatusFile);
  DeleteFile(StatusDirectory + '\error.txt');
  DeleteFile(StatusDirectory + '\cancel');
  LastTitle := ''; LastDetail := ''; LastLog := '';
  StackLog.Text := '';
  StackAbortButton.Enabled := True;
  StackPage.SetText(CustomMessage('StackStarting'), '');
  StackPage.SetProgress(0, 1000);
  begin
    if not Exec(ExpandConstant('{cmd}'), '/C ""' + StackDir + '\run-ai-stack-setup.cmd" "' + StatusDirectory + '" "' +
        SelectedComponents + '""', StackDir, SW_HIDE, ewNoWait, ResultCode) then
    begin
      ErrorText := CustomMessage('StackNotStarted') + ' ' + SysErrorMessage(ResultCode);
      Exit;
    end;
    Position := 0;
    while not FileExists(ExitFile) do
    begin
      if LoadStringsFromFile(StatusFile, Lines) and (GetArrayLength(Lines) >= 3) then
      begin
        Position := StrToIntDef(Trim(StripBom(Lines[0])), Position);
        Title := Lines[1];
        Detail := Lines[2];
        Log := '';
        for I := 3 to GetArrayLength(Lines) - 1 do
          Log := Log + Lines[I] + #13#10;
        if (Title <> LastTitle) or (Detail <> LastDetail) then
        begin
          if StackAbortButton.Enabled then StackPage.SetText(Title, '');
          StackPage.Msg2Label.Caption := Detail;
          LastTitle := Title;
          LastDetail := Detail;
        end;
        if Log <> LastLog then
        begin
          StackLog.Text := Log;
          StackLog.SelStart := Length(Log);
          LastLog := Log;
        end;
      end;
      StackPage.SetProgress(Position, 1000); { also processes messages: repaint, abort button }
      Sleep(150);
    end;
    Sleep(300);
    { Show the script's final status (e.g. "Einrichtung fehlgeschlagen") behind any following dialog. }
    if LoadStringsFromFile(StatusFile, Lines) and (GetArrayLength(Lines) >= 3) then
    begin
      StackPage.SetText(Lines[1], '');
      StackPage.Msg2Label.Caption := Lines[2];
      StackPage.SetProgress(StrToIntDef(Trim(StripBom(Lines[0])), Position), 1000);
    end;
    if LoadStringFromFile(ExitFile, ExitText) then
      Result := StrToIntDef(Trim(String(ExitText)), 1);
    if (Result <> 0) and LoadStringsFromFile(StatusDirectory + '\error.txt', Lines) then
    begin
      ErrorText := '';
      for I := 0 to GetArrayLength(Lines) - 1 do
        ErrorText := ErrorText + StripBom(Lines[I]) + #13#10;
    end;
    if (Result <> 0) and (ErrorText = '') then
      ErrorText := Format('Exit code %d', [Result]);
    StackAbortButton.Enabled := False;
  end;
end;

procedure ScheduleResumeAfterRestart;
begin
  RegWriteStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\RunOnce', ResumeValueName,
    '"' + ExpandConstant('{srcexe}') + '"');
  RestartForDocker := True;
end;

procedure SetUpStack;
var
  Code: Integer;
  ErrorText: String;
begin
  { The page stays visible behind the error dialog, so its last log lines remain readable. }
  StackPage.Show;
  try
    repeat
      Code := RunStackSetup(ErrorText);
      if Code = 0 then Exit;
    until (Code = 2) or WizardSilent or
      (MsgBox(FmtMessage(CustomMessage('StackFailed'), [Trim(ErrorText)]), mbError, MB_RETRYCANCEL) <> IDRETRY);
  finally
    StackPage.Hide;
  end;
  StackIncomplete := True;
  if DockerInstalledNow and not WizardSilent and
     (MsgBox(CustomMessage('DockerRestart'), mbConfirmation, MB_YESNO) = IDYES) then
    ScheduleResumeAfterRestart;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if CurStep = ssInstall then
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\RunOnce', ResumeValueName);
  if CurStep <> ssPostInstall then Exit;
  if DockerMissing and DockerBox.Checked then
  begin
    { winget shows its own progress and elevates the Docker Desktop installer. }
    Exec(ExpandConstant('{cmd}'), '/C winget install --exact --id Docker.DockerDesktop --source winget --accept-package-agreements --accept-source-agreements',
      '', SW_SHOW, ewWaitUntilTerminated, ResultCode);
    DockerInstalledNow := FileExists(ExpandConstant('{commonpf64}\Docker\Docker\Docker Desktop.exe'));
  end;
  if WizardIsTaskSelected('aistack') then
    SetUpStack;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and StackIncomplete then
    WizardForm.FinishedLabel.Caption := CustomMessage('StackIncomplete');
end;

function NeedRestart: Boolean;
begin
  Result := RestartForDocker;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataRoot: String;
  ResultCode: Integer;
begin
  if (CurUninstallStep = usUninstall) and not UninstallSilent and
     (MsgBox(CustomMessage('RemoveStack'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES) then
    { Compose finds the project's containers by label, so no compose file is needed here. }
    Exec(ExpandConstant('{cmd}'), '/C docker compose --project-name missum-ai-stack down --rmi all --remove-orphans',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  if CurUninstallStep <> usPostUninstall then Exit;
  DataRoot := ExpandConstant('{commonappdata}\Missum-AI-Stack\Models');
  if DirExists(DataRoot) and not UninstallSilent and
     (MsgBox(FmtMessage(CustomMessage('RemoveData'), [DataRoot]), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES) then
    DelTree(DataRoot, True, True, True);
end;
