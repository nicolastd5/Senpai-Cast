; Gera o SenpaiCast-Setup.exe a partir de pacote/ (montada em .github/workflows/release.yml):
; ISCC /DVersao=1.2.0 app\instalador.iss
; Instala só para o usuário, sem administrador: o app grava senha, ferramentas e atualizações na própria pasta.
[Setup]
AppId={{6B0E6C1D-6C0B-4B57-9C58-6B8E3B0F7A21}
AppName=Senpai Cast
AppVersion={#Versao}
AppPublisherURL=https://github.com/nicolastd5/Senpai-Cast
DefaultDirName={localappdata}\Programs\Senpai Cast
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
; O app aberto no fim da instalação herdaria essa trava e não acharia o ffmpeg do winget, que é um link.
RedirectionGuard=no
ArchitecturesAllowed=x64compatible
AppMutex=SenpaiCast.SingleInstance
SetupIconFile=app.ico
UninstallDisplayIcon={app}\dist\SenpaiCast.exe
WizardStyle=modern
ShowLanguageDialog=auto
SolidCompression=yes
OutputDir=..
OutputBaseFilename=SenpaiCast-Setup

[Languages]
; Escolhe pelo idioma do Windows; se não for nenhum dos dois, pergunta.
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "pt"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"

[Tasks]
Name: "desktop"; Description: "{cm:CreateDesktopIcon}"

[Files]
Source: "..\pacote\*"; Excludes: "\config.yaml"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion
; Pode ter ajustes de quem usa.
Source: "..\pacote\config.yaml"; DestDir: "{app}"; Flags: onlyifdoesntexist

[Icons]
Name: "{autoprograms}\Senpai Cast"; Filename: "{app}\dist\SenpaiCast.exe"
Name: "{autodesktop}\Senpai Cast"; Filename: "{app}\dist\SenpaiCast.exe"; Tasks: desktop

[Run]
Filename: "{app}\dist\SenpaiCast.exe"; Description: "{cm:LaunchProgram,Senpai Cast}"; Flags: nowait postinstall skipifsilent

; O que o app baixou ou gerou. Senha e histórico ficam, para uma reinstalação.
[UninstallDelete]
Type: filesandordirs; Name: "{app}\dist"
Type: filesandordirs; Name: "{app}\tools"
Type: filesandordirs; Name: "{app}\node_modules"
Type: filesandordirs; Name: "{app}\.cache"
Type: filesandordirs; Name: "{app}\.update"
