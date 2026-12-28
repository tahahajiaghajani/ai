# Build machine: builds Raval's Windows installer, packaging\out\Raval-Setup-<version>.exe:
#   1. raval.exe: dotnet publish win-x64, self-contained, single file, ReadyToRun   -> <Dist>\core
#   2. the web app: npm ci + npm run build in web\                                     -> <Dist>\core\wwwroot
#   3. checks PostgreSQL + pgvector (fetch-deps.ps1, build-pgvector.ps1) and llama.cpp -> <Dist>\core\pgsql, <Dist>\llama
#   4. edition.json, VERSION, docs\INSTALL_FA.md, licences and THIRD-PARTY-NOTICES.txt  -> <Dist>\core
#   5. Inno Setup (ISCC) with the names of packaging\edition.json and windows\raval.iss
# Prerequisites: .NET SDK 10, Node.js 22, and fetch-deps.ps1 then build-pgvector.ps1 run before.
#   powershell -ExecutionPolicy Bypass -File packaging\scripts\build-installer.ps1
param(
    [string]$Dist = (Join-Path $PSScriptRoot '..\dist'),
    [string]$Cache = (Join-Path $PSScriptRoot '..\.cache'),
    [string]$Out = (Join-Path $PSScriptRoot '..\out'),
    [switch]$SkipServer,
    [switch]$SkipWeb
)
. (Join-Path $PSScriptRoot 'common.ps1')

$packaging = Get-PackagingDir
$root = (Resolve-Path (Join-Path $packaging '..')).Path
New-Item -ItemType Directory -Force -Path $Dist, $Out | Out-Null
$Dist = (Resolve-Path $Dist).Path
$Cache = (Resolve-Path $Cache).Path
$Out = (Resolve-Path $Out).Path
Set-LogFile (Join-Path $Out 'build-installer.log')
$edition = Read-Json (Join-Path $packaging 'edition.json')
$deps = Read-Json (Join-Path $packaging 'deps.json')
$version = Get-RavalVersion
# Windows file versions are numbers only: 1.2.0-beta.1 -> 1.2.0
$fileVersion = $version -replace '[^0-9.].*$', ''
if ($fileVersion -notmatch '^\d+(\.\d+){0,3}$') { Fail "version '$version' has no numeric part for the file version" }
$core = Join-Path $Dist 'core'
New-Item -ItemType Directory -Force -Path $core | Out-Null
Write-Step "$($edition.product) $version installer"

# ----- 1. raval.exe ----------------------------------------------------------------------------------------------------
if (-not $SkipServer) {
    Write-Step 'raval.exe (dotnet publish: win-x64, self-contained, single file, ReadyToRun)'
    $publish = Reset-Dir (Join-Path $Dist 'publish')
    Invoke-Native -File 'dotnet' -Arguments @(
        'publish', (Join-Path $root 'server\src\Raval.Server\Raval.Server.csproj'), '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
        '-p:PublishSingleFile=true', '-p:PublishReadyToRun=true', '-p:IncludeNativeLibrariesForSelfExtract=false',
        '-p:DebugType=none', '-p:DebugSymbols=false', '-p:IsTransformWebConfigDisabled=true', '-o', $publish) -Quiet | Out-Null
    if (-not (Test-Path (Join-Path $publish 'raval.exe'))) { Fail 'dotnet publish produced no raval.exe' }
    foreach ($item in Get-ChildItem $publish) {
        if ($item.Extension -eq '.pdb' -or $item.Name -eq 'web.config') { continue }
        Copy-Item $item.FullName (Join-Path $core $item.Name) -Recurse -Force
    }
    $reported = (Invoke-Native -File (Join-Path $core 'raval.exe') -Arguments @('version')) -join ' '
    if ($reported -notmatch [regex]::Escape($version)) { Fail "raval.exe reports '$reported', expected $version" }
    Write-Log "raval.exe: $([math]::Round((Get-Item (Join-Path $core 'raval.exe')).Length / 1MB, 1)) MB"
}

# ----- 2. web app ------------------------------------------------------------------------------------------------------
$web = Join-Path $root 'web'
if (-not $SkipWeb) {
    Write-Step 'web app (npm ci, npm run build)'
    Invoke-Native -File 'npm' -Arguments @('ci', '--no-audit', '--no-fund') -WorkingDirectory $web -Quiet | Out-Null
    Invoke-Native -File 'npm' -Arguments @('run', 'build') -WorkingDirectory $web -Quiet | Out-Null
    $wwwroot = Reset-Dir (Join-Path $core 'wwwroot')
    Copy-Item (Join-Path $web 'dist\*') $wwwroot -Recurse -Force
}

# ----- 3. everything the installation needs is there ---------------------------------------------------------------------
Write-Step 'checking the program folder'
# libHarfBuzzSharp.dll: the native library raval.exe shapes the Persian text of its PDF files with (not bundled into the single file)
foreach ($p in @('raval.exe', 'libHarfBuzzSharp.dll', 'wwwroot\index.html', 'pgsql\bin\postgres.exe', 'pgsql\bin\pg_ctl.exe', 'pgsql\bin\initdb.exe', 'pgsql\bin\pg_dump.exe',
                 'pgsql\bin\pg_restore.exe', 'pgsql\bin\vcruntime140.dll', 'pgsql\lib\vector.dll', 'pgsql\lib\pg_stat_statements.dll',
                 'pgsql\share\extension\vector.control', 'licenses\postgresql\COPYRIGHT.txt', 'licenses\pgvector\LICENSE.txt', 'licenses\llama.cpp\LICENSE.txt')) {
    if (-not (Test-Path (Join-Path $core $p))) { Fail "$p is missing from $core (run fetch-deps.ps1 and build-pgvector.ps1 first)" }
}
foreach ($v in @('cpu', 'vulkan')) {
    if (-not (Test-Path (Join-Path $Dist "llama\$v\llama-server.exe"))) { Fail "llama\$v\llama-server.exe is missing (run fetch-deps.ps1 first)" }
}

# ----- 4. names, version, guide, licences ------------------------------------------------------------------------------
Copy-Item (Join-Path $packaging 'edition.json') (Join-Path $core 'edition.json') -Force
Write-Utf8 (Join-Path $core 'VERSION') "$version`r`n"
$docs = Join-Path $core 'docs'
New-Item -ItemType Directory -Force -Path $docs | Out-Null
Copy-Item (Join-Path $root 'docs\INSTALL_FA.md') (Join-Path $docs 'INSTALL_FA.md') -Force

# the licences of what raval.exe and wwwroot contain, from what this build used (Node.js, as for the web app; the same
# under Windows PowerShell 5.1 and PowerShell 7): every NuGet package compiled into raval.exe and the .NET runtime packs
# of the self-contained publish (server-packages.txt, dotnet\), every production npm package of the web app with the
# licence files it ships (web-packages.txt). A package without a licence text or a needed copyright line fails here:
# packaging\licenses\notices.json and the bundled <SPDX id>.txt texts complete them.
$licenses = Join-Path $core 'licenses'
$noticesScript = Join-Path $PSScriptRoot 'third-party-notices.mjs'
$assets = Join-Path $root 'server\src\Raval.Server\obj\project.assets.json'
if (-not (Test-Path -LiteralPath $assets)) { Fail "$assets not found: the notices need the assets file of the win-x64 publish (run without -SkipServer)" }
if (-not (Test-Path -LiteralPath (Join-Path $web 'node_modules'))) { Fail "$web\node_modules not found: the notices need the web app's installed packages (run without -SkipWeb)" }
Invoke-Native -File 'node' -Arguments @($noticesScript, 'server', '--runtime', '--assets', $assets, '--out', $licenses, '--product', [string]$edition.product) | Out-Null
Invoke-Native -File 'node' -Arguments @($noticesScript, 'web', '--lock', (Join-Path $web 'package-lock.json'), '--out', $licenses, '--product', [string]$edition.product) | Out-Null

$notice = New-Object System.Text.StringBuilder
[void]$notice.AppendLine("$($edition.product) ($($edition.productFa)) $version - third-party software")
[void]$notice.AppendLine('')
[void]$notice.AppendLine('This installation contains the open-source components below. Their licence texts follow and are')
[void]$notice.AppendLine('installed in the "licenses" folder of the program folder.')
[void]$notice.AppendLine('')
[void]$notice.AppendLine("  PostgreSQL $($deps.postgresql.version) (EDB Windows binaries)  PostgreSQL License         licenses\postgresql")
[void]$notice.AppendLine("  pgvector $($deps.pgvector.tag.TrimStart('v'))                             PostgreSQL License         licenses\pgvector")
[void]$notice.AppendLine("  llama.cpp $($deps.llamacpp.build)                          MIT                        licenses\llama.cpp")
[void]$notice.AppendLine('  LLVM OpenMP runtime (libomp.dll of llama.cpp)  Apache-2.0 WITH LLVM-exception')
[void]$notice.AppendLine('  Microsoft .NET runtime (inside raval.exe)  MIT                        licenses\dotnet')
[void]$notice.AppendLine('  .NET packages inside raval.exe (Npgsql, Jint, Dapper, Serilog, MailKit, PdfPig, HarfBuzzSharp, QRCoder ...) and the Vazirmatn font of its PDF files  licenses\server-packages.txt')
[void]$notice.AppendLine('  Microsoft Visual C++ runtime (app-local)   Visual Studio redistributable licence terms')
[void]$notice.AppendLine('  Web application packages (React, Ant Design, ECharts, bpmn-js ...)     licenses\web-packages.txt')
[void]$notice.AppendLine('')
[void]$notice.AppendLine('AI models are not part of this installer: their licences are recorded in <data>\models\models.json.')
foreach ($part in @(@('PostgreSQL', 'postgresql\COPYRIGHT.txt'), @('pgvector', 'pgvector\LICENSE.txt'), @('llama.cpp', 'llama.cpp\LICENSE.txt'), @('LLVM OpenMP runtime', 'llama.cpp\LICENSE-LLVM-OpenMP.txt'))) {
    $file = Join-Path $licenses $part[1]
    if (-not (Test-Path $file)) { continue }
    [void]$notice.AppendLine('')
    [void]$notice.AppendLine("======== $($part[0]) ========")
    [void]$notice.AppendLine((Get-Content -LiteralPath $file -Raw -Encoding UTF8).Trim())
}
# with a byte-order mark: the installer's licence page (LicenseFile) and older Notepads read a .txt without one as ANSI
Write-Utf8 (Join-Path $licenses 'THIRD-PARTY-NOTICES.txt') ($notice.ToString() -replace "(?<!`r)`n", "`r`n") -Bom

# ----- 5. Inno Setup ---------------------------------------------------------------------------------------------------
$iscc = Join-Path $Cache "innosetup-$($deps.innosetup.version)\ISCC.exe"
$farsi = Join-Path $Cache 'Farsi.isl'
if (-not (Test-Path $iscc)) { Fail "ISCC.exe not found in $iscc (run fetch-deps.ps1)" }
if (-not (Test-Path $farsi)) { Fail "Farsi.isl not found in $Cache (run fetch-deps.ps1)" }
$sizeMb = [math]::Round(((Get-ChildItem $Dist -Recurse -File | Where-Object { $_.FullName -notlike (Join-Path $Dist 'publish\*') } | Measure-Object Length -Sum).Sum) / 1MB)
Write-Step "Inno Setup $($deps.innosetup.version): compressing $sizeMb MB (LZMA2)"
$iss = Join-Path $packaging 'windows\raval.iss'
Invoke-Native -File $iscc -Arguments @(
    '/Qp',
    "/DAppVersion=$version",
    "/DFileVersion=$fileVersion",
    "/DDistDir=$Dist",
    "/DOutputDir=$Out",
    "/DFarsiIsl=$farsi",
    "/DAppGuid=$(([string]$edition.appId).Trim('{', '}'))",
    "/DAppName=$($edition.product)",
    "/DAppNameFa=$($edition.productFa)",
    "/DAppPublisher=$($edition.publisher)",
    "/DSetupPrefix=$($edition.setupFilePrefix)",
    "/DAppService=$($edition.services.app.name)",
    "/DDbService=$($edition.services.db.name)",
    "/DRegistryKey=$($edition.registryKey)",
    $iss) | Out-Null
$setup = Join-Path $Out "$($edition.setupFilePrefix)-$version.exe"
if (-not (Test-Path $setup)) { Fail "ISCC produced no $setup" }
$hash = Get-Sha256 $setup
Write-Utf8 "$setup.sha256" "$hash  $(Split-Path -Leaf $setup)`n"
Write-Step "installer: $setup ($([math]::Round((Get-Item $setup).Length / 1MB, 1)) MB, sha256 $hash)"
