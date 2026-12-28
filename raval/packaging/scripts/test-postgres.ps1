# CI (the windows-tests job) or a Windows developer machine: a throwaway PostgreSQL cluster for the server's test suite
# (dotnet test), run from <Dist>\core\pgsql - the pinned PostgreSQL of fetch-deps.ps1 with the pgvector of
# build-pgvector.ps1, the files the installer ships. initdb as `raval setup` runs it on Windows (UTF8, SCRAM passwords,
# data checksums, ICU fa-IR collation with LC_CTYPE en-US, then the same fallbacks as PgServer.LocaleAttempts), the
# superuser raval with the password raval as the Linux job's service container has it, pg_ctl start on the first free
# port of 127.0.0.1 from 5433. RAVAL_TEST_PG (the tests' connection string) and RAVAL_TEST_PG_BIN (pg_dump and
# pg_restore of the server's version) are written to $env:GITHUB_ENV on CI and printed. The server's log is
# <Root>\postgres.log, this script's own <Root>\test-postgres.log. -Stop stops the cluster (its files stay).
#   powershell -ExecutionPolicy Bypass -File packaging\scripts\test-postgres.ps1 [-Root DIR] [-Port N] [-Stop]
param(
    [string]$Dist = (Join-Path $PSScriptRoot '..\dist'),
    [string]$Root = (Join-Path $(if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { $env:TEMP }) 'raval-test-pg'),
    [int]$Port = 0,
    [switch]$Stop
)
. (Join-Path $PSScriptRoot 'common.ps1')

$Root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Root)
$pg = Join-Path $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Dist) 'core\pgsql'
$bin = Join-Path $pg 'bin'
$data = Join-Path $Root 'data'
$log = Join-Path $Root 'postgres.log'
$pgCtl = Join-Path $bin 'pg_ctl.exe'
# a cluster for tests only, listening on 127.0.0.1: the credentials of the Linux job's service container
$user = 'raval'
$password = 'raval'

function Show-PgLog {
    if (-not (Test-Path -LiteralPath $log)) { return }
    Write-Log "----- $log (last lines) -----"
    Get-Content -LiteralPath $log -Tail 60 -ErrorAction SilentlyContinue | ForEach-Object { Write-Log "   $_" }
}

function Stop-Cluster([string]$Mode) {
    if (-not (Test-Path -LiteralPath (Join-Path $data 'postmaster.pid'))) { Write-Log "no server runs in $data"; return }
    # exit code 1: no server answered to the pid file (it ended already)
    Invoke-Native -File $pgCtl -Arguments @('stop', '-D', $data, '-m', $Mode, '-w', '-t', '120') -OkCodes @(0, 1) | Out-Null
}

# 127.0.0.1:<port> is free when this process can hold it alone (as PostgreSQL does on Windows); ports Windows reserves
# (Hyper-V, WinNAT) refuse the bind as well
function Test-PortFree([int]$Candidate) {
    try {
        $listener = New-Object System.Net.Sockets.TcpListener -ArgumentList ([System.Net.IPAddress]::Loopback), $Candidate
        $listener.ExclusiveAddressUse = $true
        $listener.Start()
        $listener.Stop()
        return $true
    } catch {
        return $false
    }
}

if ($Stop) {
    if (Test-Path -LiteralPath $Root) { Set-LogFile (Join-Path $Root 'test-postgres.log') }
    Write-Step "stopping the test cluster in $data"
    Stop-Cluster 'fast'
    exit 0
}

foreach ($f in @('bin\initdb.exe', 'bin\pg_ctl.exe', 'bin\postgres.exe', 'bin\psql.exe', 'bin\pg_dump.exe', 'bin\pg_restore.exe', 'lib\vector.dll', 'share\extension\vector.control')) {
    if (-not (Test-Path -LiteralPath (Join-Path $pg $f))) { Fail "$pg lacks $f (run fetch-deps.ps1 and build-pgvector.ps1 first)" }
}
# the cluster of an earlier run of this script
if (Test-Path -LiteralPath (Join-Path $data 'postmaster.pid')) { Stop-Cluster 'immediate' }
$Root = Reset-Dir $Root
Set-LogFile (Join-Path $Root 'test-postgres.log')
$version = (Invoke-Native -File (Join-Path $bin 'postgres.exe') -Arguments @('--version') -Quiet) -join ' '
Write-Step "throwaway cluster for the server's tests: $version"

# initdb and pg_ctl give up administrator rights (a restricted token): the account gets a grant of its own on the
# folder of the cluster and its log, as raval setup gives one before initdb
$sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
Invoke-Native -File (Join-Path ([Environment]::SystemDirectory) 'icacls.exe') -Arguments @($Root, '/grant', ('*{0}:(OI)(CI)F' -f $sid), '/Q') -Quiet | Out-Null

if ($Port -le 0) {
    $Port = 5433
    while (-not (Test-PortFree $Port)) {
        $Port++
        if ($Port -gt 5532) { Fail 'no free port between 5433 and 5532 on 127.0.0.1' }
    }
} elseif (-not (Test-PortFree $Port)) {
    Fail "port $Port on 127.0.0.1 is not free"
}

# the superuser's password through a file (never on a command line), deleted right after initdb
$pwfile = Join-Path $Root 'pwfile.txt'
Write-Utf8 $pwfile "$password`n"
$common = @('-D', $data, '-U', $user, "--pwfile=$pwfile", '-E', 'UTF8', '--auth=scram-sha-256', '--data-checksums')
# PgServer.LocaleAttempts(windows: true), in its order
$attempts = @(
    @('ICU fa-IR collation, LC_CTYPE en-US', @('--locale=C', '--lc-ctype=en-US', '--locale-provider=icu', '--icu-locale=fa-IR')),
    @('libc C collation, LC_CTYPE en-US', @('--locale=C', '--lc-ctype=en-US')),
    @('libc C (no Unicode character classes)', @('--locale=C'))
)
$locale = $null
try {
    foreach ($attempt in $attempts) {
        Write-Step "initdb: $($attempt[0])"
        Invoke-Native -File (Join-Path $bin 'initdb.exe') -Arguments ($common + $attempt[1]) -OkCodes @(0, 1) | Out-Null
        if ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath (Join-Path $data 'PG_VERSION'))) { $locale = $attempt[0]; break }
        Write-Warn "initdb with $($attempt[0]) failed (exit code $LASTEXITCODE); trying the next locale setup"
        if (Test-Path -LiteralPath $data) { Remove-Item -LiteralPath $data -Recurse -Force }
    }
} finally {
    Remove-Item -LiteralPath $pwfile -Force -ErrorAction SilentlyContinue
}
if (-not $locale) { Fail 'initdb failed with every locale setup' }
if ($locale -ne $attempts[0][0]) { Write-Warn "the test cluster uses $locale, not the ICU fa-IR collation raval setup gives a bank's server" }

# 127.0.0.1 only, no Unix-domain socket and the time zone and messages of raval setup (PgConfig); no durability (a
# throwaway cluster: fsync off), connections for the tests' parallel classes, everything logged into postgres.log
$settings = @(
    '',
    '# test-postgres.ps1: a throwaway cluster for the server tests',
    "listen_addresses = '127.0.0.1'",
    "port = $Port",
    "unix_socket_directories = ''",
    'max_connections = 200',
    "timezone = 'UTC'",
    "lc_messages = 'C'",
    'huge_pages = off',
    'fsync = off',
    'synchronous_commit = off',
    'full_page_writes = off',
    'logging_collector = off',
    "log_line_prefix = '%m [%p] %q%u@%d '"
)
Add-Content -LiteralPath (Join-Path $data 'postgresql.conf') -Value $settings -Encoding ASCII

Write-Step "pg_ctl start on 127.0.0.1:$Port (log: $log)"
# The server keeps the output handles pg_ctl gives it (through cmd.exe): reading pg_ctl's output (Invoke-Native) or
# giving it this console would wait for the server's end. A hidden console of its own: only pg_ctl's exit is awaited.
$p = Start-Process -FilePath $pgCtl -ArgumentList @('start', '-D', "`"$data`"", '-l', "`"$log`"", '-w', '-t', '120') -WindowStyle Hidden -PassThru
$null = $p.Handle # keeps the exit code readable once pg_ctl has ended
if (-not $p.WaitForExit(180000)) { Show-PgLog; Fail 'pg_ctl start did not end within 3 minutes' }
if ($p.ExitCode -ne 0) { Show-PgLog; Fail "pg_ctl start exited with code $($p.ExitCode)" }

$env:PGPASSWORD = $password
try {
    $psql = @('-h', '127.0.0.1', '-p', "$Port", '-U', $user, '-d', 'postgres', '-X', '-A', '-t', '-v', 'ON_ERROR_STOP=1', '-c')
    $about = Invoke-Native -File (Join-Path $bin 'psql.exe') -Arguments ($psql + @("select version() || ' | collate ' || datcollate::text || ' | ctype ' || datctype::text || ' | provider ' || datlocprovider::text from pg_database where datname = 'template1'")) -Quiet
    Write-Log "server: $($about -join ' ')"
    # the extensions the migrations create, in a transaction that is rolled back (the cluster stays as initdb left it)
    Invoke-Native -File (Join-Path $bin 'psql.exe') -Arguments ($psql + @("begin; create extension vector; create extension pg_trgm; create extension citext; create extension pgcrypto; select '[1,2,3]'::vector <-> '[1,2,5]'::vector; rollback;")) -Quiet | Out-Null
} catch {
    Show-PgLog
    throw
} finally {
    Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue
}

$connection = "Host=127.0.0.1;Port=$Port;Username=$user;Password=$password;Database=postgres"
if ($env:GITHUB_ENV) {
    [System.IO.File]::AppendAllText($env:GITHUB_ENV, "RAVAL_TEST_PG=$connection`nRAVAL_TEST_PG_BIN=$bin`n", (New-Object System.Text.UTF8Encoding $false))
}
Write-Log "RAVAL_TEST_PG=$connection"
Write-Log "RAVAL_TEST_PG_BIN=$bin"
Write-Step "PostgreSQL ready on 127.0.0.1:$Port ($locale); stop it with test-postgres.ps1 -Stop"
