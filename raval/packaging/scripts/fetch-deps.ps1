# Build machine (the Windows CI runner, or an administrator's workstation with Internet access): downloads the pinned
# third-party files of packaging\deps.json, verifies them (SHA-256 and size), caches them in -Cache and lays them out
# for build-installer.ps1:
#   <Dist>\core\pgsql\{bin,lib,share}      PostgreSQL 17 (no pgAdmin, StackBuilder, docs or headers) + MSVC runtime
#   <Dist>\llama\cpu, <Dist>\llama\vulkan  llama.cpp (llama-server.exe and its libraries) + MSVC runtime
#   <Dist>\core\licenses\*                 the licences of PostgreSQL, llama.cpp and LLVM OpenMP
#   <Cache>\pgsql-full                     the complete PostgreSQL (headers, import libraries: build-pgvector.ps1)
#   <Cache>\innosetup-<version>\ISCC.exe   Inno Setup, installed portable; <Cache>\Farsi.isl its Persian messages
# -Models laptop|server|all also downloads the model pack into <Out>\models with a models.json (Raval's manifest
# format): copy that folder next to the installer (or import the files with `raval models import`).
# -ModelsOnly downloads just the model pack (no PostgreSQL, llama.cpp or Inno Setup).
#   powershell -ExecutionPolicy Bypass -File packaging\scripts\fetch-deps.ps1 [-Models server [-ModelsOnly]]
param(
    [string]$Dist = (Join-Path $PSScriptRoot '..\dist'),
    [string]$Cache = (Join-Path $PSScriptRoot '..\.cache'),
    [string]$Out = (Join-Path $PSScriptRoot '..\out'),
    [ValidateSet('', 'none', 'laptop', 'server', 'all')][string]$Models = '',
    [switch]$SkipInstaller,
    [switch]$ModelsOnly
)
. (Join-Path $PSScriptRoot 'common.ps1')

New-Item -ItemType Directory -Force -Path $Dist, $Cache, $Out | Out-Null
$Dist = (Resolve-Path $Dist).Path
$Cache = (Resolve-Path $Cache).Path
$Out = (Resolve-Path $Out).Path
Set-LogFile (Join-Path $Cache 'fetch-deps.log')
$deps = Read-Json (Join-Path (Get-PackagingDir) 'deps.json')
$licenses = Join-Path $Dist 'core\licenses'
New-Item -ItemType Directory -Force -Path $licenses | Out-Null

# The optional model pack: the GGUF files of a pack of deps.json (SHA-256 and size checked, cached) and a models.json
# in Raval's manifest format, in <Out>\models.
function Get-ModelPack([string]$Pack) {
    Write-Step "model pack '$Pack'"
    $names = @($deps.models.packs.$Pack)
    $modelsOut = Join-Path $Out 'models'
    New-Item -ItemType Directory -Force -Path $modelsOut | Out-Null
    $manifest = @()
    foreach ($m in @($deps.models.items | Where-Object { $names -contains $_.name })) {
        $file = Get-Pinned -Url $m.url -Sha256 $m.sha256 -Size ([long]$m.sizeBytes) -Cache (Join-Path $Cache 'models') -Name $m.file
        Copy-Item $file (Join-Path $modelsOut $m.file) -Force
        $manifest += [ordered]@{ name = $m.name; file = $m.file; role = $m.role; sha256 = $m.sha256; sizeBytes = [long]$m.sizeBytes; contextLength = [long]$m.contextLength; license = $m.license; active = $false; source = $m.source }
        Write-Log "model $($m.name): $($m.file) ($([math]::Round([long]$m.sizeBytes / 1GB, 2)) GB, $($m.license))"
    }
    Write-Utf8 (Join-Path $modelsOut 'models.json') ((@{ models = $manifest } | ConvertTo-Json -Depth 5) + "`r`n")
    Write-Log "model pack written to $($modelsOut): put this 'models' folder next to the installer (Raval-Setup-*.exe)"
}

if ($ModelsOnly) {
    if (-not $Models -or $Models -eq 'none') { Fail '-ModelsOnly needs -Models laptop|server|all' }
    Get-ModelPack $Models
    Write-Step 'model pack ready'
    exit 0
}

# ----- PostgreSQL ------------------------------------------------------------------------------------------------------
$pgDeps = $deps.postgresql
Write-Step "PostgreSQL $($pgDeps.version)"
$zip = Get-Pinned -Url $pgDeps.url -Sha256 $pgDeps.sha256 -Size ([long]$pgDeps.size) -Cache $Cache
$full = Join-Path $Cache 'pgsql-full'
$marker = Join-Path $full "VERSION-$($pgDeps.version)"
if (-not (Test-Path $marker)) {
    $x = Join-Path $Cache 'pgsql-x'
    Expand-Zip $zip $x
    if (Test-Path $full) { Remove-Item -Recurse -Force $full }
    Move-Item (Join-Path $x 'pgsql') $full
    Remove-Item -Recurse -Force $x
    Set-Content -LiteralPath $marker -Value $pgDeps.version
}
$pg = Reset-Dir (Join-Path $Dist 'core\pgsql')
foreach ($d in $pgDeps.ship) { Copy-Item -Recurse (Join-Path $full $d) (Join-Path $pg $d) }
# only the server's own files: no development leftovers (static and import libraries, debug symbols)
Get-ChildItem (Join-Path $pg 'lib') -Include '*.lib', '*.a', '*.pdb' -Recurse | Remove-Item -Force
foreach ($exe in @('postgres.exe', 'pg_ctl.exe', 'initdb.exe', 'pg_dump.exe', 'pg_restore.exe', 'psql.exe', 'pg_upgrade.exe')) {
    if (-not (Test-Path (Join-Path $pg "bin\$exe"))) { Fail "the PostgreSQL bundle lacks bin\$exe" }
}
foreach ($dll in @('pg_stat_statements.dll', 'pg_trgm.dll', 'citext.dll', 'pgcrypto.dll')) {
    if (-not (Test-Path (Join-Path $pg "lib\$dll"))) { Fail "the PostgreSQL bundle lacks lib\$dll" }
}
Copy-VcRuntime (Join-Path $pg 'bin')
$pgLicenses = Join-Path $licenses 'postgresql'
New-Item -ItemType Directory -Force -Path $pgLicenses | Out-Null
foreach ($f in $pgDeps.licenseFiles) {
    $p = Join-Path $full $f
    if (Test-Path $p) { Copy-Item $p $pgLicenses -Force } else { Write-Warn "PostgreSQL licence file $f not in the zip" }
}
$copyright = Get-Pinned -Url $pgDeps.copyright.url -Sha256 $pgDeps.copyright.sha256 -Cache $Cache -Name 'postgresql-COPYRIGHT.txt'
Copy-Item $copyright (Join-Path $pgLicenses 'COPYRIGHT.txt') -Force
$check = Invoke-Native -File (Join-Path $pg 'bin\postgres.exe') -Arguments @('--version')
if (($check -join ' ') -notmatch [regex]::Escape("PostgreSQL) $($pgDeps.version)")) { Fail "postgres.exe reports '$($check -join ' ')', expected $($pgDeps.version)" }

# ----- llama.cpp -------------------------------------------------------------------------------------------------------
$llama = $deps.llamacpp
foreach ($variant in @('cpu', 'vulkan')) {
    $v = $llama.variants.$variant
    Write-Step "llama.cpp $($llama.build) ($variant)"
    $zip = Get-Pinned -Url $v.url -Sha256 $v.sha256 -Size ([long]$v.size) -Cache $Cache
    $target = Join-Path $Dist "llama\$variant"
    Expand-Zip $zip $target
    foreach ($f in @('llama-server.exe', 'llama.dll', 'ggml.dll', 'ggml-base.dll')) {
        if (-not (Test-Path (Join-Path $target $f))) { Fail "llama.cpp $variant lacks $f" }
    }
    if ($variant -eq 'vulkan' -and -not (Test-Path (Join-Path $target 'ggml-vulkan.dll'))) { Fail 'llama.cpp vulkan lacks ggml-vulkan.dll' }
    Copy-VcRuntime $target
    $openmp = Join-Path $target 'LICENSE-LLVM-OpenMP'
    if (Test-Path $openmp) {
        New-Item -ItemType Directory -Force -Path (Join-Path $licenses 'llama.cpp') | Out-Null
        Copy-Item $openmp (Join-Path $licenses 'llama.cpp\LICENSE-LLVM-OpenMP.txt') -Force
    }
    # the launcher only: llama-server.exe answers --version without a model and without a GPU
    $ver = Invoke-Native -File (Join-Path $target 'llama-server.exe') -Arguments @('--version') -OkCodes @(0, 1)
    Write-Log "llama-server ($variant): $(($ver | Select-Object -Last 2) -join ' ')"
}
$llamaLicense = Get-Pinned -Url $llama.license.url -Sha256 $llama.license.sha256 -Cache $Cache -Name 'llama.cpp-LICENSE.txt'
New-Item -ItemType Directory -Force -Path (Join-Path $licenses 'llama.cpp') | Out-Null
Copy-Item $llamaLicense (Join-Path $licenses 'llama.cpp\LICENSE.txt') -Force

# ----- Inno Setup ------------------------------------------------------------------------------------------------------
if (-not $SkipInstaller) {
    $inno = $deps.innosetup
    Write-Step "Inno Setup $($inno.version)"
    $innoDir = Join-Path $Cache "innosetup-$($inno.version)"
    $iscc = Join-Path $innoDir 'ISCC.exe'
    if (-not (Test-Path $iscc)) {
        $setup = Get-Pinned -Url $inno.url -Sha256 $inno.sha256 -Size ([long]$inno.size) -Cache $Cache
        # portable mode: no registry entries, no uninstaller, nothing outside the cache folder
        $p = Start-Process -FilePath $setup -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', '/PORTABLE=1', '/CURRENTUSER', "/DIR=`"$innoDir`"") -Wait -PassThru
        if ($p.ExitCode -ne 0 -or -not (Test-Path $iscc)) { Fail "Inno Setup was not installed into $innoDir (exit code $($p.ExitCode))" }
    }
    Write-Log "ISCC: $iscc"
    $farsi = Get-Pinned -Url $inno.farsi.url -Sha256 $inno.farsi.sha256 -Size ([long]$inno.farsi.size) -Cache $Cache -Name 'Farsi.isl'
    Write-Log "Persian messages: $farsi"
}

# ----- the optional model pack ------------------------------------------------------------------------------------------
if ($Models -and $Models -ne 'none') { Get-ModelPack $Models }
Write-Step 'dependencies ready'
