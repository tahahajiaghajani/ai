# Shared helpers of Raval's packaging scripts (the build machine: the Windows CI runner). Windows PowerShell 5.1 and
# PowerShell 7 compatible. Installation logic is not here: it lives in raval.exe (`raval setup`, App/Cli).
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$script:LogFile = $null

function Set-LogFile([string]$Path) {
    $dir = Split-Path -Parent $Path
    if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    $script:LogFile = $Path
}

function Write-Log([string]$Message, [string]$Level = 'INFO') {
    # a safety net: a one-time setup address (any URL with a token) never reaches a log
    $Message = $Message -replace '(?i)(token=)[^&\s"'']+', '$1********'
    $line = '{0} [{1}] {2}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Level, $Message
    Write-Host $line
    if ($script:LogFile) {
        try { Add-Content -LiteralPath $script:LogFile -Value $line -Encoding UTF8 } catch { }
    }
}

function Write-Step([string]$Message) { Write-Log "==> $Message" 'STEP' }

function Write-Warn([string]$Message) {
    Write-Log $Message 'WARN'
    if ($env:GITHUB_ACTIONS -eq 'true') { Write-Host "::warning::$Message" }
}

function Fail([string]$Message) {
    Write-Log $Message 'ERROR'
    if ($env:GITHUB_ACTIONS -eq 'true') { Write-Host "::error::$Message" }
    throw $Message
}

# packaging\edition.json and packaging\deps.json
function Read-Json([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { Fail "$Path not found" }
    return (Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json)
}

function Get-PackagingDir { return (Resolve-Path (Join-Path $PSScriptRoot '..')).Path }

# The product version: <Version> of server\src\Raval.Server\Raval.Server.csproj
function Get-RavalVersion {
    $csproj = Join-Path (Get-PackagingDir) '..\server\src\Raval.Server\Raval.Server.csproj'
    $node = ([xml](Get-Content -LiteralPath $csproj -Raw)).SelectSingleNode('/Project/PropertyGroup/Version')
    if (-not $node -or -not $node.InnerText.Trim()) { Fail "no <Version> in $csproj" }
    return $node.InnerText.Trim()
}

# Run a program, log its command line (secrets masked) and output; throw with the output's tail when it fails.
function Invoke-Native {
    param([Parameter(Mandatory)][string]$File, [string[]]$Arguments = @(), [string[]]$Mask = @(), [int[]]$OkCodes = @(0), [switch]$Quiet, [string]$WorkingDirectory = '')
    $shown = ($Arguments | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }) -join ' '
    foreach ($m in $Mask) { if ($m) { $shown = $shown.Replace($m, '********') } }
    Write-Log "run: $File $shown"
    # Windows PowerShell 5.1 turns a native program's stderr into terminating errors under 'Stop'
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    if ($WorkingDirectory) { Push-Location $WorkingDirectory }
    try { $out = & $File @Arguments 2>&1 | ForEach-Object { "$_" } } finally { $ErrorActionPreference = $prev; if ($WorkingDirectory) { Pop-Location } }
    $code = $LASTEXITCODE
    if (-not $Quiet -or ($OkCodes -notcontains $code)) { foreach ($l in $out) { Write-Log "    $l" } }
    if ($OkCodes -notcontains $code) { Fail ("{0} exited with code {1}" -f (Split-Path -Leaf $File), $code) }
    return ,$out
}

function Get-Sha256([string]$Path) { return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }

# Download once into the cache and verify the pinned SHA-256 (and size): a mismatch is fatal, never ship an unverified file.
function Get-Pinned {
    param([Parameter(Mandatory)][string]$Url, [Parameter(Mandatory)][string]$Sha256, [Parameter(Mandatory)][string]$Cache, [string]$Name, [long]$Size = 0)
    if (-not (Test-Path $Cache)) { New-Item -ItemType Directory -Force -Path $Cache | Out-Null }
    if (-not $Name) { $Name = Split-Path -Leaf ([Uri]$Url).AbsolutePath }
    $file = Join-Path $Cache $Name
    if ((Test-Path -LiteralPath $file) -and ((Get-Sha256 $file) -eq $Sha256.ToLowerInvariant())) {
        Write-Log "cached: $Name"
        return $file
    }
    Write-Log "download: $Url"
    $tmp = "$file.part"
    for ($i = 1; $i -le 3; $i++) {
        try {
            [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
            Invoke-WebRequest -Uri $Url -OutFile $tmp -UseBasicParsing
            break
        } catch {
            if ($i -eq 3) { Fail "download failed: $Url ($($_.Exception.Message))" }
            Write-Warn "download attempt $i failed, retrying: $($_.Exception.Message)"
            Start-Sleep -Seconds (5 * $i)
        }
    }
    $length = (Get-Item -LiteralPath $tmp).Length
    if ($Size -gt 0 -and $length -ne $Size) {
        Remove-Item -LiteralPath $tmp -Force
        Fail "size mismatch for $Name`: expected $Size bytes, got $length"
    }
    $got = Get-Sha256 $tmp
    if ($got -ne $Sha256.ToLowerInvariant()) {
        Remove-Item -LiteralPath $tmp -Force
        Fail "SHA-256 mismatch for $Name`: expected $Sha256, got $got (update packaging/deps.json only after checking the new file)"
    }
    Move-Item -LiteralPath $tmp -Destination $file -Force
    Write-Log "verified: $Name ($got)"
    return $file
}

function Expand-Zip([string]$Zip, [string]$Destination) {
    if (Test-Path $Destination) { Remove-Item -Recurse -Force $Destination }
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    # ZipFile lives in System.IO.Compression.FileSystem (Windows PowerShell 5.1) or System.IO.Compression.ZipFile (7.x)
    foreach ($a in @('System.IO.Compression.FileSystem', 'System.IO.Compression.ZipFile')) { try { Add-Type -AssemblyName $a -ErrorAction Stop } catch { } }
    [System.IO.Compression.ZipFile]::ExtractToDirectory($Zip, $Destination)
}

function Write-Utf8([string]$Path, [string]$Text, [switch]$Bom) {
    [System.IO.File]::WriteAllText($Path, $Text, (New-Object System.Text.UTF8Encoding ([bool]$Bom)))
}

function Reset-Dir([string]$Path) {
    if (Test-Path -LiteralPath $Path) { Remove-Item -LiteralPath $Path -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $Path | Out-Null
    return (Resolve-Path -LiteralPath $Path).Path
}

# The Visual Studio installation (with the C++ tools) of the build machine.
function Get-VsPath {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path $vswhere)) { Fail 'vswhere.exe not found: Visual Studio with the C++ workload is required' }
    $vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $vs) { Fail 'Visual Studio C++ build tools not found' }
    return $vs
}

# The Visual C++ runtime (vcruntime140.dll, msvcp140.dll, ...) next to the programs of a folder that need it: bank
# servers often lack the redistributable, and app-local deployment needs no installation.
function Copy-VcRuntime([string]$Folder) {
    if (Test-Path -LiteralPath (Join-Path $Folder 'vcruntime140.dll')) { return }
    $vs = Get-VsPath
    $crt = Get-ChildItem (Join-Path $vs 'VC\Redist\MSVC') -Directory | Sort-Object Name -Descending |
        ForEach-Object { Get-ChildItem (Join-Path $_.FullName 'x64') -Directory -Filter 'Microsoft.VC14*.CRT' -ErrorAction SilentlyContinue } | Select-Object -First 1
    if (-not $crt) { Fail 'Visual C++ redistributable files (Microsoft.VC14x.CRT) not found in Visual Studio' }
    Copy-Item (Join-Path $crt.FullName '*.dll') $Folder -Force
    Write-Log "Visual C++ runtime copied from $($crt.FullName) to $Folder"
}
