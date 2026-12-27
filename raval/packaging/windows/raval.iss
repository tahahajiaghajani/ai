; Raval («روال») - the Windows installer (Inno Setup 6, Unicode). Built by packaging\scripts\build-installer.ps1:
;   ISCC.exe /DAppVersion=1.0.0 /DFileVersion=1.0.0 /DDistDir=<packaging\dist> /DOutputDir=<packaging\out>
;            /DFarsiIsl=<cache>\Farsi.isl /DAppGuid=<edition.json appId without braces> ... raval.iss
; It copies the program and runs `raval.exe setup` (all installation logic lives in raval.exe: App/Cli), which
; initialises PostgreSQL, registers the services RavalDB and Raval, writes raval.json, the certificate and the firewall
; rule, applies the migrations and writes <data>\setup-url.txt (the first-run address).
;
; Silent installation (every parameter is optional; an upgrade keeps the installation's values - raval.json - and
; changes only what a parameter, or the wizard page, gives):
;   Raval-Setup-1.0.0.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG="C:\raval-install.log"
;     /DIR="C:\Program Files\Raval"           program folder
;     /DATADIR="D:\RavalData"                 data folder (default: the installation's, else C:\ProgramData\Raval)
;     /HOST=raval.bank.local                  host name (default: the installation's, else this computer's DNS name)
;     /HTTPSPORT=443 /HTTPPORT=80 /PGPORT=5432  "auto" (default): the installation's ports, else the first free of
;                                             443, 8443, 9443 ... / 80, 8080, 8081 ... / 5432, 5433 ...; 0 turns HTTP(S) off
;     /AIPROFILE=auto|laptop|server|off       hardware and AI profile (default: the installation's, else auto)
;     /CERT="C:\certs\raval.pfx"              the bank's certificate (default: a self-signed one); its password comes
;                                             from the environment variable RAVAL_SETUP_CERT_PASSWORD of the elevated
;                                             prompt that starts Setup - never from the command line, which Setup
;                                             writes to its log (/CERTPASSWORD= is refused)
;     /COMPONENTS="core,ai,ai\cpu,ai\gpu,models"     default: everything ("models" when a models folder is beside the installer)
; Uninstallation: "C:\Program Files\Raval\unins000.exe" /VERYSILENT [/PURGE=1 also deletes the data folder]
; Exit codes: 0 done; 1-8 Inno Setup's own; 10 the files were installed but `raval setup` failed (the reason is in
;   <data>\logs\setup.log and setup-error.txt; fix it and run "C:\Program Files\Raval\raval.exe" setup as administrator).

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef FileVersion
  #define FileVersion "0.0.0"
#endif
#ifndef DistDir
  #define DistDir "..\dist"
#endif
#ifndef OutputDir
  #define OutputDir "..\out"
#endif
#ifndef FarsiIsl
  #define FarsiIsl "..\.cache\Farsi.isl"
#endif
#ifndef AppGuid
  #define AppGuid "16394A07-5290-48D3-B712-77258F311E6B"
#endif
#ifndef AppName
  #define AppName "Raval"
#endif
#ifndef AppNameFa
  #define AppNameFa "روال"
#endif
#ifndef AppPublisher
  #define AppPublisher "Raval"
#endif
#ifndef SetupPrefix
  #define SetupPrefix "Raval-Setup"
#endif
#ifndef AppService
  #define AppService "Raval"
#endif
#ifndef DbService
  #define DbService "RavalDB"
#endif
#ifndef RegistryKey
  #define RegistryKey "SOFTWARE\Raval"
#endif
; "{{" is Inno Setup's escaped "{": the AppId value is {GUID}
#define AppId "{{" + AppGuid + "}"

[Setup]
AppId={#AppId}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} ({#AppNameFa}) {#AppVersion}
AppPublisher={#AppPublisher}
VersionInfoVersion={#FileVersion}
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} installer
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
UsePreviousSetupType=yes
UsePreviousLanguage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Windows 10 1607 / Windows Server 2016 and later
MinVersion=10.0.14393
Compression=lzma2/ultra64
SolidCompression=yes
LZMAUseSeparateProcess=yes
LZMANumBlockThreads=4
OutputDir={#OutputDir}
OutputBaseFilename={#SetupPrefix}-{#AppVersion}
LicenseFile={#DistDir}\core\licenses\THIRD-PARTY-NOTICES.txt
WizardStyle=modern
; the mark of Setup and its uninstaller (raval.exe carries the same file: Raval.Server.csproj ApplicationIcon), made
; from branding\mark.svg by branding\icons.py; read from this script's folder (SourceDir)
SetupIconFile=raval.ico
ShowLanguageDialog=auto
LanguageDetectionMethod=uilanguage
; the services are stopped by PrepareToInstall (raval service stop), not by the Restart Manager
CloseApplications=no
RestartApplications=no
SetupLogging=yes
UninstallDisplayName={#AppName} ({#AppNameFa}) {#AppVersion}
UninstallDisplayIcon={app}\raval.exe
; `raval setup` adds the program folder to the machine PATH
ChangesEnvironment=yes

[Languages]
Name: "fa"; MessagesFile: "{#FarsiIsl}"
Name: "en"; MessagesFile: "compiler:Default.isl"

[Types]
Name: "full"; Description: "{cm:TypeFull}"
Name: "noai"; Description: "{cm:TypeNoAi}"
Name: "custom"; Description: "{cm:TypeCustom}"; Flags: iscustom

[Components]
Name: "core"; Description: "{cm:CompCore}"; Types: full noai custom; Flags: fixed
Name: "ai"; Description: "{cm:CompAi}"; Types: full
Name: "ai\cpu"; Description: "{cm:CompAiCpu}"; Types: full
Name: "ai\gpu"; Description: "{cm:CompAiGpu}"; Types: full
Name: "models"; Description: "{cm:CompModels}"; Types: full; Check: ModelsBesideInstaller

[InstallDelete]
; an AI runtime that is deselected on an upgrade is removed
Type: filesandordirs; Name: "{app}\llama\cpu"; Check: not WizardIsComponentSelected('ai\cpu')
Type: filesandordirs; Name: "{app}\llama\vulkan"; Check: not WizardIsComponentSelected('ai\gpu')

[Files]
; raval.exe (self-contained .NET), wwwroot, pgsql (PostgreSQL 17 + pgvector), licenses, edition.json, VERSION
Source: "{#DistDir}\core\*"; DestDir: "{app}"; Excludes: "\pgsql\lib\pgevent.dll"; Components: core; Flags: ignoreversion recursesubdirs createallsubdirs
; PostgreSQL's event message file: whatever shows events that use it (Event Viewer, a monitoring agent, Get-WinEvent)
; keeps it loaded, so a locked copy is replaced (or removed) when Windows restarts instead of failing the installation
Source: "{#DistDir}\core\pgsql\lib\pgevent.dll"; DestDir: "{app}\pgsql\lib"; Components: core; Flags: ignoreversion restartreplace uninsrestartdelete skipifsourcedoesntexist
Source: "{#DistDir}\llama\cpu\*"; DestDir: "{app}\llama\cpu"; Components: ai\cpu; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#DistDir}\llama\vulkan\*"; DestDir: "{app}\llama\vulkan"; Components: ai\gpu; Flags: ignoreversion recursesubdirs createallsubdirs

[Run]
Filename: "{code:GetOpenUrl}"; Description: "{cm:OpenFirstRun}"; Flags: postinstall shellexec runasoriginaluser nowait skipifsilent; Check: HasOpenUrl

[CustomMessages]
en.TypeFull=Full installation (application, database and local AI)
fa.TypeFull=نصب کامل (برنامه، پایگاه داده و هوش مصنوعی محلی)
en.TypeNoAi=Without local AI
fa.TypeNoAi=بدون هوش مصنوعی محلی
en.TypeCustom=Custom installation
fa.TypeCustom=نصب سفارشی
en.CompCore=Raval server, web application and PostgreSQL 17 database (required)
fa.CompCore=سرور روال، برنامهٔ وب و پایگاه دادهٔ PostgreSQL 17 (لازم)
en.CompAi=Local AI runtime (llama.cpp)
fa.CompAi=موتور هوش مصنوعی محلی (llama.cpp)
en.CompAiCpu=Processor (CPU): works on every computer
fa.CompAiCpu=پردازنده (CPU): روی همهٔ رایانه‌ها کار می‌کند
en.CompAiGpu=Graphics card (GPU through Vulkan): faster answers when the server has one
fa.CompAiGpu=کارت گرافیک (GPU با Vulkan): اگر سرور کارت گرافیک داشته باشد، پاسخ‌ها سریع‌تر است
en.CompModels=AI models found next to the installer (the "models" folder)
fa.CompModels=مدل‌های هوش مصنوعی کنار فایل نصب (پوشهٔ models)
en.DataTitle=Data folder
fa.DataTitle=پوشهٔ داده‌ها
en.DataDesc=Where should the database, attachments, backups and logs be kept?
fa.DataDesc=پایگاه داده، پیوست‌ها، نسخه‌های پشتیبان و گزارش‌ها کجا نگهداری شوند؟
en.DataSub=Choose a folder on a disk with enough free space (an SSD is recommended). Only administrators and Raval's services can open it. On an upgrade keep the folder of the current installation.
fa.DataSub=پوشه‌ای روی دیسکی با فضای خالی کافی انتخاب کنید (دیسک SSD توصیه می‌شود). فقط مدیران سیستم و سرویس‌های روال به این پوشه دسترسی دارند. هنگام به‌روزرسانی، همان پوشهٔ نصب فعلی را نگه دارید.
en.ServerTitle=Server address and ports
fa.ServerTitle=نشانی سرور و درگاه‌ها
en.ServerDesc=How will people reach Raval on the network?
fa.ServerDesc=کاربران با چه نشانی‌ای از طریق شبکه به روال دسترسی خواهند داشت؟
en.ServerSub=On an upgrade the current values are shown and kept unless you change them. "auto" keeps the current port or takes the first free one (443, 8443 ...; 80, 8080 ...; 5432, 5433 ...). 0 turns HTTP or HTTPS off.
fa.ServerSub=هنگام به‌روزرسانی مقدارهای فعلی نمایش داده می‌شوند و تا وقتی تغییرشان ندهید حفظ می‌شوند. با «auto» درگاه فعلی حفظ می‌شود یا نخستین درگاه آزاد انتخاب می‌شود (443، 8443 ...؛ 80، 8080 ...؛ 5432، 5433 ...). مقدار 0 ارتباط HTTP یا HTTPS را خاموش می‌کند.
en.HostPrompt=Host name, e.g. raval.bank.local (empty: the current name; on a first installation this computer's name):
fa.HostPrompt=نام میزبان، مثلاً raval.bank.local (خالی: نام فعلی؛ در نصب نخست نام همین رایانه):
en.HttpsPrompt=HTTPS port:
fa.HttpsPrompt=درگاه HTTPS:
en.HttpPrompt=HTTP port (only redirects to HTTPS):
fa.HttpPrompt=درگاه HTTP (فقط هدایت به HTTPS):
en.PgPrompt=PostgreSQL port (reachable from this computer only):
fa.PgPrompt=درگاه PostgreSQL (فقط از همین رایانه در دسترس است):
en.CertTitle=HTTPS certificate
fa.CertTitle=گواهی HTTPS
en.CertDesc=Use the bank's certificate, or let the installer make a self-signed one.
fa.CertDesc=از گواهی بانک استفاده کنید یا بگذارید نصب‌کننده یک گواهی خودامضا بسازد.
en.CertSub=Leave the file empty for a self-signed certificate (browsers trust it once its .cer file in the data folder's tls folder is distributed by group policy). The bank's certificate must be a PFX file with its private key, issued for the host name.
fa.CertSub=برای گواهی خودامضا مسیر فایل را خالی بگذارید (مرورگرها پس از توزیع فایل .cer پوشهٔ tls با Group Policy به آن اعتماد می‌کنند). گواهی بانک باید فایل PFX همراه با کلید خصوصی و صادرشده برای نام میزبان باشد.
en.CertFilePrompt=PFX file of the bank's certificate (optional):
fa.CertFilePrompt=فایل PFX گواهی بانک (اختیاری):
en.CertPasswordPrompt=Password of the PFX file:
fa.CertPasswordPrompt=گذرواژهٔ فایل PFX:
en.AiTitle=Hardware and AI profile
fa.AiTitle=نمایهٔ سخت‌افزار و هوش مصنوعی
en.AiDesc=How should Raval use this computer's memory and processors?
fa.AiDesc=روال از حافظه و پردازندهٔ این رایانه چگونه استفاده کند؟
en.AiSub=The profile sizes the database, the background work and the local AI models. It can be changed later in raval.json (resources.profile, ai.runtime).
fa.AiSub=این نمایه اندازهٔ پایگاه داده، کارهای پس‌زمینه و مدل‌های هوش مصنوعی محلی را تعیین می‌کند. بعداً می‌توانید آن را در raval.json (resources.profile و ai.runtime) تغییر دهید.
en.AiAuto=Automatic, from the hardware (recommended)
fa.AiAuto=خودکار، بر اساس سخت‌افزار (پیشنهادی)
en.AiLaptop=Laptop or test machine: light settings and the small model
fa.AiLaptop=لپ‌تاپ یا رایانهٔ آزمایشی: تنظیمات سبک و مدل کوچک
en.AiServer=Server: settings and model sized to the server
fa.AiServer=سرور: تنظیمات و مدل متناسب با سرور
en.AiOff=No local AI (the AI features stay off, everything else works)
fa.AiOff=بدون هوش مصنوعی محلی (قابلیت‌های هوشمند خاموش می‌مانند و بقیهٔ امکانات کار می‌کنند)
en.Configuring=Configuring the database, the services and HTTPS (this can take a few minutes) ...
fa.Configuring=در حال پیکربندی پایگاه داده، سرویس‌ها و HTTPS (ممکن است چند دقیقه طول بکشد) ...
en.SetupFailed=The files were installed, but configuring Raval failed (code %1):%n%n%2%n%nThe details are in %3. Fix the cause, then run this from an elevated command prompt:%n"%4" setup
fa.SetupFailed=فایل‌ها نصب شدند اما پیکربندی روال ناموفق بود (کد %1):%n%n%2%n%nجزئیات در %3 آمده است. پس از رفع مشکل، این فرمان را در خط فرمانِ اجراشده با دسترسی مدیر اجرا کنید:%n"%4" setup
en.FinishedFailed=Raval's files are installed, but its configuration did not finish. Read %1, fix the cause and run "raval setup" again as administrator.
fa.FinishedFailed=فایل‌های روال نصب شدند اما پیکربندی آن کامل نشد. فایل %1 را بخوانید، مشکل را رفع کنید و فرمان «raval setup» را دوباره با دسترسی مدیر اجرا کنید.
en.OpenFirstRun=Open Raval in the browser (first run: create the administrator account)
fa.OpenFirstRun=باز کردن روال در مرورگر (راه‌اندازی نخست: ساختن حساب مدیر)
en.InvalidPort=%1 is not a port number (1-65535), "auto", or 0 to turn it off.
fa.InvalidPort=مقدار «%1» شمارهٔ درگاه (1 تا 65535)، «auto» یا 0 (برای خاموش کردن) نیست.
en.BothPortsOff=HTTPS and HTTP cannot both be turned off.
fa.BothPortsOff=HTTPS و HTTP نمی‌توانند هر دو خاموش باشند.
en.InvalidHost=%1 is not a host name (letters, digits, hyphens and dots) or an IP address.
fa.InvalidHost=«%1» نام میزبان معتبر (حرف، رقم، خط تیره و نقطه) یا نشانی IP نیست.
en.DataDirRoot=The data folder cannot be the root of a drive: use a folder such as D:\RavalData.
fa.DataDirRoot=پوشهٔ داده‌ها نمی‌تواند ریشهٔ یک درایو باشد؛ پوشه‌ای مانند D:\RavalData انتخاب کنید.
en.CertNotFound=The certificate file was not found: %1
fa.CertNotFound=فایل گواهی پیدا نشد: %1
en.CertPasswordParam=/CERTPASSWORD is not accepted: Setup writes its whole command line to its log (%1), so the password would stay in that file. Delete that log, put the password in the environment variable RAVAL_SETUP_CERT_PASSWORD of the elevated prompt instead, and run Setup again without /CERTPASSWORD.
fa.CertPasswordParam=پارامتر /CERTPASSWORD پذیرفته نمی‌شود: نصب‌کننده کل خط فرمان را در گزارش خود (%1) می‌نویسد و گذرواژه در آن فایل می‌ماند. آن گزارش را حذف کنید، گذرواژه را در متغیر محیطی RAVAL_SETUP_CERT_PASSWORD همان خط فرمانِ اجراشده با دسترسی مدیر بگذارید و نصب را بدون /CERTPASSWORD دوباره اجرا کنید.
en.PurgeQuestion=Also delete all of Raval's data (database, attachments, backups and keys in %1)?%n%nChoose "No" to keep the data for a later installation.
fa.PurgeQuestion=آیا همهٔ داده‌های روال (پایگاه داده، پیوست‌ها، نسخه‌های پشتیبان و کلیدها در %1) نیز حذف شود؟%n%nبرای نگه داشتن داده‌ها برای نصب بعدی، «خیر» را انتخاب کنید.
en.UninstallFailed=Removing Raval's services did not finish (code %1). Details: %2
fa.UninstallFailed=حذف سرویس‌های روال کامل نشد (کد %1). جزئیات: %2
en.ReadyData=Data folder:
fa.ReadyData=پوشهٔ داده‌ها:
en.ReadyServer=Address and ports:
fa.ReadyServer=نشانی و درگاه‌ها:
en.ReadyCert=HTTPS certificate:
fa.ReadyCert=گواهی HTTPS:
en.ReadySelfSigned=self-signed (made by the installer)
fa.ReadySelfSigned=خودامضا (ساخته‌شده توسط نصب‌کننده)
en.ReadyProfile=Hardware and AI profile:
fa.ReadyProfile=نمایهٔ سخت‌افزار و هوش مصنوعی:
en.ThisComputer=(this computer)
fa.ThisComputer=(همین رایانه)

[Code]
const
  SetupFailedExitCode = 10;

var
  DataDirPage: TInputDirWizardPage;
  ServerPage: TInputQueryWizardPage;
  CertPage: TInputQueryWizardPage;
  AiPage: TInputOptionWizardPage;
  SetupFailed: Boolean;
  LastError: String;
  OpenUrl: String;
  // what the pages showed first (a parameter, else the installed values): read in InitializeWizard, because Setup
  // rewrites its own previous data (RegisterPreviousData) during the installation, before ssPostInstall
  ShownHost, ShownHttps, ShownHttp, ShownPg: String;
  ShownAi: Integer;

// the child process (raval.exe setup) inherits it: the certificate password never appears on a command line
function SetEnvironmentVariable(lpName: String; lpValue: String): Integer;
  external 'SetEnvironmentVariableW@kernel32.dll stdcall';

// /NAME=value of the command line (Setup or Uninstall), else Fallback
function ParamValue(const Name, Fallback: String): String;
var
  I: Integer;
  Prefix, P: String;
begin
  Result := Fallback;
  Prefix := '/' + UpperCase(Name) + '=';
  for I := 1 to ParamCount do
  begin
    P := ParamStr(I);
    if Pos(Prefix, UpperCase(P)) = 1 then
    begin
      Result := Copy(P, Length(Prefix) + 1, Length(P));
      Exit;
    end;
  end;
end;

// a value raval setup recorded under HKLM\{#RegistryKey} (it follows later `raval setup` runs and stays after an
// uninstallation that kept the data), else Fallback
function InstalledValue(const Name, Fallback: String): String;
var
  V: String;
begin
  V := '';
  if RegQueryStringValue(HKLM, '{#RegistryKey}', Name, V) and (Trim(V) <> '') then
    Result := Trim(V)
  else
    Result := Fallback;
end;

// a page value goes to raval setup when it was given on the command line, changed on the page, or when the data
// folder has no raval.json yet (a new installation); otherwise raval.json keeps its value (also what a later
// `raval setup` changed)
function Chosen(const Param, Value, Shown: String; NewData: Boolean): Boolean;
begin
  Result := NewData or (ParamValue(Param, '') <> '') or (CompareText(Trim(Value), Trim(Shown)) <> 0);
end;

function ModelsBesideInstaller: Boolean;
begin
  Result := DirExists(ExpandConstant('{src}\models'));
end;

function DataDir: String;
begin
  Result := RemoveBackslashUnlessRoot(Trim(DataDirPage.Values[0]));
end;

function PortOrAuto(const Value: String): String;
begin
  Result := Trim(Value);
  if Result = '' then
    Result := 'auto';
end;

function ValidPort(const Value: String; AllowOff: Boolean): Boolean;
var
  N: Integer;
begin
  if CompareText(PortOrAuto(Value), 'auto') = 0 then
    Result := True
  else
  begin
    N := StrToIntDef(Trim(Value), -1);
    Result := ((N >= 1) and (N <= 65535)) or (AllowOff and (N = 0));
  end;
end;

function ValidHost(const Value: String): Boolean;
var
  I: Integer;
  C: Char;
begin
  Result := True;
  for I := 1 to Length(Value) do
  begin
    C := Value[I];
    if not (((C >= 'a') and (C <= 'z')) or ((C >= 'A') and (C <= 'Z')) or ((C >= '0') and (C <= '9')) or (C = '-') or (C = '.') or (C = ':')) then
    begin
      Result := False;
      Exit;
    end;
  end;
end;

function AiProfileIndex(const Name: String): Integer;
begin
  if CompareText(Name, 'laptop') = 0 then
    Result := 1
  else if CompareText(Name, 'server') = 0 then
    Result := 2
  else if CompareText(Name, 'off') = 0 then
    Result := 3
  else
    Result := 0;
end;

function AiProfileName(Index: Integer): String;
begin
  case Index of
    1: Result := 'laptop';
    2: Result := 'server';
    3: Result := 'off';
  else
    Result := 'auto';
  end;
end;

function AiProfileCaption(Index: Integer): String;
begin
  case Index of
    1: Result := CustomMessage('AiLaptop');
    2: Result := CustomMessage('AiServer');
    3: Result := CustomMessage('AiOff');
  else
    Result := CustomMessage('AiAuto');
  end;
end;

// before anything is installed
function InitializeSetup: Boolean;
begin
  Result := True;
  // Setup writes its command line to its log (SetupLogging, /LOG): a password given there stays in that file
  if ParamValue('CERTPASSWORD', '') <> '' then
  begin
    Log('refused: /CERTPASSWORD on the command line');
    SuppressibleMsgBox(FmtMessage(CustomMessage('CertPasswordParam'), [ExpandConstant('{log}')]), mbCriticalError, MB_OK, IDOK);
    Result := False;
  end;
end;

procedure InitializeWizard;
begin
  DataDirPage := CreateInputDirPage(wpSelectComponents, CustomMessage('DataTitle'), CustomMessage('DataDesc'), CustomMessage('DataSub'), False, '');
  DataDirPage.Add('');
  // raval setup's record first: it names the folder after an uninstallation that kept the data (Setup's own previous
  // data went with its uninstall key) and after `raval setup --data-dir` moved the installation
  DataDirPage.Values[0] := ParamValue('DATADIR', InstalledValue('DataDir', GetPreviousData('DataDir', ExpandConstant('{commonappdata}\{#AppName}'))));

  ServerPage := CreateInputQueryPage(DataDirPage.ID, CustomMessage('ServerTitle'), CustomMessage('ServerDesc'), CustomMessage('ServerSub'));
  ServerPage.Add(CustomMessage('HostPrompt'), False);
  ServerPage.Add(CustomMessage('HttpsPrompt'), False);
  ServerPage.Add(CustomMessage('HttpPrompt'), False);
  ServerPage.Add(CustomMessage('PgPrompt'), False);
  // an upgrade or reinstallation shows the installed values (raval setup's record), else this installer's previous data
  ServerPage.Values[0] := ParamValue('HOST', InstalledValue('Host', GetPreviousData('Host', '')));
  ServerPage.Values[1] := ParamValue('HTTPSPORT', InstalledValue('HttpsPort', GetPreviousData('HttpsPort', 'auto')));
  ServerPage.Values[2] := ParamValue('HTTPPORT', InstalledValue('HttpPort', GetPreviousData('HttpPort', 'auto')));
  ServerPage.Values[3] := ParamValue('PGPORT', InstalledValue('PgPort', GetPreviousData('PgPort', 'auto')));
  ShownHost := ServerPage.Values[0];
  ShownHttps := ServerPage.Values[1];
  ShownHttp := ServerPage.Values[2];
  ShownPg := ServerPage.Values[3];

  CertPage := CreateInputQueryPage(ServerPage.ID, CustomMessage('CertTitle'), CustomMessage('CertDesc'), CustomMessage('CertSub'));
  CertPage.Add(CustomMessage('CertFilePrompt'), False);
  CertPage.Add(CustomMessage('CertPasswordPrompt'), True);
  CertPage.Values[0] := ParamValue('CERT', '');
  // typed here, or RAVAL_SETUP_CERT_PASSWORD in Setup's environment (raval.exe inherits it): never a parameter
  CertPage.Values[1] := '';

  AiPage := CreateInputOptionPage(CertPage.ID, CustomMessage('AiTitle'), CustomMessage('AiDesc'), CustomMessage('AiSub'), True, False);
  AiPage.Add(CustomMessage('AiAuto'));
  AiPage.Add(CustomMessage('AiLaptop'));
  AiPage.Add(CustomMessage('AiServer'));
  AiPage.Add(CustomMessage('AiOff'));
  AiPage.SelectedValueIndex := AiProfileIndex(ParamValue('AIPROFILE', InstalledValue('AiProfile', GetPreviousData('AiProfile', 'auto'))));
  ShownAi := AiPage.SelectedValueIndex;
end;

// also called on silent installations (the "clicks" Setup simulates): a False return stops them
function NextButtonClick(CurPageID: Integer): Boolean;
var
  Host: String;
begin
  Result := True;
  if CurPageID = DataDirPage.ID then
  begin
    if Length(DataDir) <= 3 then
    begin
      SuppressibleMsgBox(CustomMessage('DataDirRoot'), mbError, MB_OK, IDOK);
      Result := False;
    end;
  end
  else if CurPageID = ServerPage.ID then
  begin
    Host := Trim(ServerPage.Values[0]);
    if not ValidHost(Host) then
    begin
      SuppressibleMsgBox(FmtMessage(CustomMessage('InvalidHost'), [Host]), mbError, MB_OK, IDOK);
      Result := False;
    end
    else if not ValidPort(ServerPage.Values[1], True) then
    begin
      SuppressibleMsgBox(FmtMessage(CustomMessage('InvalidPort'), [ServerPage.Values[1]]), mbError, MB_OK, IDOK);
      Result := False;
    end
    else if not ValidPort(ServerPage.Values[2], True) then
    begin
      SuppressibleMsgBox(FmtMessage(CustomMessage('InvalidPort'), [ServerPage.Values[2]]), mbError, MB_OK, IDOK);
      Result := False;
    end
    else if not ValidPort(ServerPage.Values[3], False) then
    begin
      SuppressibleMsgBox(FmtMessage(CustomMessage('InvalidPort'), [ServerPage.Values[3]]), mbError, MB_OK, IDOK);
      Result := False;
    end
    else if (Trim(ServerPage.Values[1]) = '0') and (Trim(ServerPage.Values[2]) = '0') then
    begin
      SuppressibleMsgBox(CustomMessage('BothPortsOff'), mbError, MB_OK, IDOK);
      Result := False;
    end;
  end
  else if CurPageID = CertPage.ID then
  begin
    if (Trim(CertPage.Values[0]) <> '') and not FileExists(Trim(CertPage.Values[0])) then
    begin
      SuppressibleMsgBox(FmtMessage(CustomMessage('CertNotFound'), [Trim(CertPage.Values[0])]), mbError, MB_OK, IDOK);
      Result := False;
    end;
  end;
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
var
  Host, Cert: String;
begin
  Host := Trim(ServerPage.Values[0]);
  if Host = '' then
    Host := GetComputerNameString + ' ' + CustomMessage('ThisComputer');
  Cert := Trim(CertPage.Values[0]);
  if Cert = '' then
    Cert := CustomMessage('ReadySelfSigned');
  Result := MemoDirInfo + NewLine + NewLine + MemoComponentsInfo + NewLine + NewLine +
    CustomMessage('ReadyData') + NewLine + Space + DataDir + NewLine + NewLine +
    CustomMessage('ReadyServer') + NewLine + Space + Host + ' - HTTPS ' + PortOrAuto(ServerPage.Values[1]) +
    ', HTTP ' + PortOrAuto(ServerPage.Values[2]) + ', PostgreSQL ' + PortOrAuto(ServerPage.Values[3]) + NewLine + NewLine +
    CustomMessage('ReadyCert') + NewLine + Space + Cert + NewLine + NewLine +
    CustomMessage('ReadyProfile') + NewLine + Space + AiProfileCaption(AiPage.SelectedValueIndex);
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'DataDir', DataDir);
  SetPreviousData(PreviousDataKey, 'Host', Trim(ServerPage.Values[0]));
  SetPreviousData(PreviousDataKey, 'HttpsPort', PortOrAuto(ServerPage.Values[1]));
  SetPreviousData(PreviousDataKey, 'HttpPort', PortOrAuto(ServerPage.Values[2]));
  SetPreviousData(PreviousDataKey, 'PgPort', PortOrAuto(ServerPage.Values[3]));
  SetPreviousData(PreviousDataKey, 'AiProfile', AiProfileName(AiPage.SelectedValueIndex));
end;

// an upgrade: the running services hold raval.exe and the PostgreSQL files
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  Exe: String;
begin
  Result := '';
  Exe := ExpandConstant('{app}\raval.exe');
  if FileExists(Exe) then
  begin
    Log('upgrade: stopping the services of the installed version');
    if not Exec(Exe, 'service stop', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
    begin
      Log('raval service stop returned ' + IntToStr(ResultCode) + ': net stop');
      Exec(ExpandConstant('{sys}\net.exe'), 'stop {#AppService}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
      Exec(ExpandConstant('{sys}\net.exe'), 'stop {#DbService}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    end;
  end;
end;

// the output of raval setup: the "==>" steps become the progress text, the last [ERROR] line the failure reason
procedure SetupOutput(const S: String; const Error, FirstLine: Boolean);
var
  P: Integer;
begin
  Log(S);
  if Error then
  begin
    LastError := S;
    Exit;
  end;
  P := Pos('==> ', S);
  if P > 0 then
    WizardForm.FilenameLabel.Caption := Copy(S, P + 4, Length(S));
  P := Pos('[ERROR] ', S);
  if P > 0 then
    LastError := Copy(S, P + 8, Length(S));
end;

// --https-port and the like: the page's value when chosen, else auto (raval.json's port, while it is free)
function PortParam(const Option, Param, Value, Shown: String; NewData: Boolean): String;
begin
  if Chosen(Param, Value, Shown, NewData) then
    Result := ' ' + Option + ' ' + PortOrAuto(Value)
  else
    Result := ' ' + Option + ' auto';
end;

procedure RunRavalSetup;
var
  Params, CertFile: String;
  NewData: Boolean;
  ResultCode: Integer;
  Url: AnsiString;
begin
  // an upgrade or a reinstallation on kept data: raval.json keeps what this run does not change (Chosen)
  NewData := not FileExists(DataDir + '\raval.json');
  Params := 'setup --silent --install-dir "' + RemoveBackslashUnlessRoot(ExpandConstant('{app}')) + '"' +
    ' --data-dir "' + DataDir + '"' +
    PortParam('--https-port', 'HTTPSPORT', ServerPage.Values[1], ShownHttps, NewData) +
    PortParam('--http-port', 'HTTPPORT', ServerPage.Values[2], ShownHttp, NewData) +
    PortParam('--pg-port', 'PGPORT', ServerPage.Values[3], ShownPg, NewData);
  if (Trim(ServerPage.Values[0]) <> '') and Chosen('HOST', ServerPage.Values[0], ShownHost, NewData) then
    Params := Params + ' --host ' + Trim(ServerPage.Values[0]);
  // the profile likewise: a new installation, /AIPROFILE, or a choice changed on the page
  if NewData or (ParamValue('AIPROFILE', '') <> '') or (AiPage.SelectedValueIndex <> ShownAi) then
    case AiPage.SelectedValueIndex of
      1: Params := Params + ' --profile laptop --ai auto';
      3: Params := Params + ' --ai off';
    else
      Params := Params + ' --profile auto --ai auto';
    end;
  if WizardIsComponentSelected('models') then
    Params := Params + ' --models-from "' + ExpandConstant('{src}\models') + '"';
  CertFile := Trim(CertPage.Values[0]);
  if CertFile <> '' then
  begin
    Params := Params + ' --cert "' + CertFile + '"';
    // typed on the page; otherwise raval.exe inherits RAVAL_SETUP_CERT_PASSWORD from Setup's own environment
    if CertPage.Values[1] <> '' then
      SetEnvironmentVariable('RAVAL_SETUP_CERT_PASSWORD', CertPage.Values[1]);
  end;

  WizardForm.StatusLabel.Caption := CustomMessage('Configuring');
  WizardForm.FilenameLabel.Caption := '';
  WizardForm.ProgressGauge.Style := npbstMarquee;
  LastError := '';
  ResultCode := -1;
  try
    if not ExecAndLogOutput(ExpandConstant('{app}\raval.exe'), Params, ExpandConstant('{app}'), SW_SHOWNORMAL, ewWaitUntilTerminated, ResultCode, @SetupOutput) then
    begin
      LastError := SysErrorMessage(ResultCode);
      ResultCode := -1;
    end;
  except
    LastError := GetExceptionMessage;
    ResultCode := -1;
  end;
  if CertPage.Values[1] <> '' then
    SetEnvironmentVariable('RAVAL_SETUP_CERT_PASSWORD', '');
  WizardForm.ProgressGauge.Style := npbstNormal;

  if ResultCode <> 0 then
  begin
    SetupFailed := True;
    Log('raval setup failed with exit code ' + IntToStr(ResultCode));
    SuppressibleMsgBox(FmtMessage(CustomMessage('SetupFailed'), [IntToStr(ResultCode), LastError, DataDir + '\logs\setup.log', ExpandConstant('{app}\raval.exe')]),
      mbCriticalError, MB_OK, IDOK);
  end
  else if LoadStringFromFile(DataDir + '\setup-url.txt', Url) then
    OpenUrl := Trim(Url)
  else if LoadStringFromFile(DataDir + '\server-url.txt', Url) then
    OpenUrl := Trim(Url);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    RunRavalSetup;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and SetupFailed then
    WizardForm.FinishedLabel.Caption := FmtMessage(CustomMessage('FinishedFailed'), [DataDir + '\logs\setup.log']);
end;

function HasOpenUrl: Boolean;
begin
  Result := (not SetupFailed) and (OpenUrl <> '');
end;

function GetOpenUrl(Param: String): String;
begin
  Result := OpenUrl;
end;

function GetCustomSetupExitCode: Integer;
begin
  if SetupFailed then
    Result := SetupFailedExitCode
  else
    Result := 0;
end;

// a value this installer's RegisterPreviousData stored in its uninstall key, which is still there at usUninstall
// (GetPreviousData belongs to Setup)
function PreviousSetupValue(const Name: String): String;
var
  V: String;
begin
  V := '';
  if RegQueryStringValue(HKLM, ExpandConstant('Software\Microsoft\Windows\CurrentVersion\Uninstall\{#AppId}_is1'), 'Inno Setup CodeFile: ' + Name, V) then
    Result := Trim(V)
  else
    Result := '';
end;

// before the files are removed: services, firewall rule, PATH; the data folder only when asked (/PURGE=1 when silent)
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
  Params, Data, LogFile, TempDir: String;
  Purge: Boolean;
begin
  if CurUninstallStep <> usUninstall then
    Exit;
  // raval setup records the folder as soon as it has prepared it; a setup that failed before still had the folder
  // the wizard chose (Setup's previous data)
  Data := InstalledValue('DataDir', PreviousSetupValue('DataDir'));
  if Data = '' then
    Data := ExpandConstant('{commonappdata}\{#AppName}');
  if UninstallSilent then
    Purge := ParamValue('PURGE', '0') = '1'
  else
    Purge := MsgBox(FmtMessage(CustomMessage('PurgeQuestion'), [Data]), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
  // the log this run writes, named in the failure message: with the data while it stays, else in the temporary folder
  // (a purge deletes the data folder)
  TempDir := GetEnv('TEMP');
  if TempDir = '' then
    TempDir := ExpandConstant('{win}\Temp');
  if Purge or not DirExists(Data + '\logs') then
    LogFile := AddBackslash(TempDir) + 'raval-uninstall.log'
  else
    LogFile := Data + '\logs\uninstall.log';
  Params := 'uninstall --data-dir "' + Data + '" --log "' + LogFile + '"';
  if Purge then
    Params := Params + ' --purge --yes';
  if not Exec(ExpandConstant('{app}\raval.exe'), Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
  begin
    Log('raval uninstall returned ' + IntToStr(ResultCode) + ', log ' + LogFile);
    if not UninstallSilent then
      MsgBox(FmtMessage(CustomMessage('UninstallFailed'), [IntToStr(ResultCode), LogFile]), mbError, MB_OK);
  end;
end;
