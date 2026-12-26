# Build machine: compiles pgvector (the tag and commit pinned in packaging\deps.json) with MSVC against the PostgreSQL of
# fetch-deps.ps1 and adds vector.dll and its extension files to <Dist>\core\pgsql. Raval's schema needs pgvector
# (docs.chunks.embedding): a failed build fails the installer build. The result is cached by tag, commit and
# PostgreSQL version.
#   powershell -ExecutionPolicy Bypass -File packaging\scripts\build-pgvector.ps1
param(
    [string]$Dist = (Join-Path $PSScriptRoot '..\dist'),
    [string]$Cache = (Join-Path $PSScriptRoot '..\.cache')
)
. (Join-Path $PSScriptRoot 'common.ps1')

$Dist = (Resolve-Path $Dist).Path
$Cache = (Resolve-Path $Cache).Path
Set-LogFile (Join-Path $Cache 'build-pgvector.log')
$deps = Read-Json (Join-Path (Get-PackagingDir) 'deps.json')
$tag = [string]$deps.pgvector.tag
$commit = [string]$deps.pgvector.commit
$full = Join-Path $Cache 'pgsql-full'
$pg = Join-Path $Dist 'core\pgsql'
if (-not (Test-Path (Join-Path $full 'include\server\postgres.h'))) { Fail "PostgreSQL headers not found in $full (run fetch-deps.ps1 first)" }
if (-not (Test-Path (Join-Path $pg 'bin\postgres.exe'))) { Fail "$pg has no PostgreSQL (run fetch-deps.ps1 first)" }

Write-Step "pgvector $tag ($commit)"
$src = Join-Path $Cache "pgvector-$tag"
$dll = Join-Path $full 'lib\vector.dll'
$done = Join-Path $Cache "pgvector-$tag-$($commit.Substring(0, 12))-pg$($deps.postgresql.version).ok"
if ((Test-Path $done) -and (Test-Path $dll) -and (Test-Path (Join-Path $src 'LICENSE'))) {
    Write-Log "cached build: $dll"
} else {
    if (Test-Path $src) { Remove-Item -Recurse -Force $src }
    Invoke-Native -File 'git' -Arguments @('-c', 'advice.detachedHead=false', 'clone', '--quiet', '--depth', '1', '--branch', $tag, $deps.pgvector.repo, $src) | Out-Null
    $head = (& git -C $src rev-parse HEAD).Trim()
    if ($head -ne $commit) { Fail "pgvector $tag is commit $head, expected $commit (deps.json)" }
    Write-Log "commit verified: $head"

    $vcvars = Join-Path (Get-VsPath) 'VC\Auxiliary\Build\vcvars64.bat'
    if (-not (Test-Path $vcvars)) { Fail "vcvars64.bat not found: $vcvars" }
    # a batch file: no command-line quoting between PowerShell and cmd.exe
    $bat = Join-Path $Cache 'build-pgvector.cmd'
    Set-Content -LiteralPath $bat -Encoding ASCII -Value @(
        '@echo off',
        "call `"$vcvars`" >nul || exit /b 1",
        "set `"PGROOT=$full`"",
        "cd /d `"$src`" || exit /b 1",
        'nmake /NOLOGO /F Makefile.win || exit /b 1',
        'nmake /NOLOGO /F Makefile.win install || exit /b 1'
    )
    Write-Step 'nmake /F Makefile.win (MSVC x64)'
    Invoke-Native -File 'cmd.exe' -Arguments @('/d', '/c', $bat) | Out-Null
    if (-not (Test-Path $dll)) { Fail 'vector.dll was not produced' }
    Set-Content -LiteralPath $done -Value $head
}

Copy-Item $dll (Join-Path $pg 'lib\vector.dll') -Force
$ext = Join-Path $pg 'share\extension'
Copy-Item (Join-Path $full 'share\extension\vector.control') $ext -Force
Copy-Item (Join-Path $full 'share\extension\vector--*.sql') $ext -Force
$control = Get-Content -LiteralPath (Join-Path $ext 'vector.control') -Raw
$version = $tag.TrimStart('v')
if ($control -notmatch "default_version\s*=\s*'$([regex]::Escape($version))'") { Fail "vector.control does not name version $version" }
$licenseDir = Join-Path $Dist 'core\licenses\pgvector'
New-Item -ItemType Directory -Force -Path $licenseDir | Out-Null
Copy-Item (Join-Path $src 'LICENSE') (Join-Path $licenseDir 'LICENSE.txt') -Force
$n = (Get-ChildItem $ext -Filter 'vector--*.sql').Count
Write-Step "pgvector $version added: vector.dll, vector.control, $n upgrade scripts"
