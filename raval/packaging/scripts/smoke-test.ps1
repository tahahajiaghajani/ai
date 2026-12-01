# CI (windows-latest, PowerShell 7): the installer as a bank's administrator runs it, silently, on a fresh machine.
# Port 443 is held by another program (the installer must move HTTPS to the next free port) and, with -AirGapped, all
# outbound traffic is blocked by Windows Firewall (only the runner's own processes, DNS and the cloud platform stay
# reachable). Then:
#   1. silent install -> services RavalDB and Raval running as their virtual accounts -> /api/health over HTTP and HTTPS
#      (the certificate names the host) -> HTTP redirects to HTTPS -> /api/meta firstRun -> the first administrator with
#      the token of setup-url.txt -> sign-in -> a workspace -> raval status / backup / models list -> the administrator
#      moves HTTP to another port with `raval setup`
#   2. the same installer again: an upgrade in place keeps ports (also the one `raval setup` changed), secrets and data;
#      then PostgreSQL is killed and Windows' service recovery must bring RavalDB and Raval back
#   3. uninstall: services and firewall rule removed, the data folder kept
#   4. install again without parameters: the kept data folder is found (the administrator signs in as before), then
#      uninstall with /PURGE=1
# Installer, setup, server and PostgreSQL logs are copied to -Logs (uploaded by the workflow).
param(
    [Parameter(Mandatory)][string]$Installer,
    [string]$HostName = 'raval.ci.local',
    [string]$DataDir = 'C:\RavalData',
    [string]$Logs = (Join-Path $(if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { $env:TEMP }) 'raval-logs'),
    [switch]$AirGapped
)
. (Join-Path $PSScriptRoot 'common.ps1')
if ($PSVersionTable.PSVersion.Major -lt 7) { Fail 'smoke-test.ps1 needs PowerShell 7 (pwsh)' }

New-Item -ItemType Directory -Force -Path $Logs | Out-Null
Set-LogFile (Join-Path $Logs 'smoke-test.log')
$Installer = (Resolve-Path $Installer).Path
$edition = Read-Json (Join-Path (Get-PackagingDir) 'edition.json')
$installDir = [string]$edition.installDir
$raval = Join-Path $installDir 'raval.exe'
$config = Join-Path $DataDir ([string]$edition.configFile)
$appService = [string]$edition.services.app.name
$dbService = [string]$edition.services.db.name
$adminUser = 'admin'
$adminPassword = 'Smoke-Test-2026!'
$script:base = ''
$script:phase = 0
$savedProfiles = Get-NetFirewallProfile | Select-Object Name, Enabled, DefaultOutboundAction

function Save-Logs([string]$Label) {
    $dir = Join-Path $Logs $Label
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    foreach ($f in @(Get-ChildItem (Join-Path $DataDir 'logs') -File -ErrorAction SilentlyContinue) + @(Get-ChildItem (Join-Path $DataDir 'db\log') -File -ErrorAction SilentlyContinue)) {
        Copy-Item $f.FullName $dir -Force -ErrorAction SilentlyContinue
    }
}

function Show-Logs {
    Write-Log '----- logs (last lines) -----'
    $files = @(Get-ChildItem (Join-Path $DataDir 'logs') -Filter '*.log' -File -ErrorAction SilentlyContinue) +
             @(Get-ChildItem (Join-Path $DataDir 'logs') -Filter 'setup-error.txt' -File -ErrorAction SilentlyContinue) +
             @(Get-ChildItem (Join-Path $DataDir 'db\log') -File -ErrorAction SilentlyContinue)
    foreach ($f in $files) {
        Write-Log "== $($f.FullName)"
        Get-Content $f.FullName -Tail 60 -ErrorAction SilentlyContinue | ForEach-Object { Write-Log "   $_" }
    }
    foreach ($f in @(Get-ChildItem $Logs -Filter 'install-*.log' -File -ErrorAction SilentlyContinue)) {
        Write-Log "== $($f.FullName) (errors)"
        Get-Content $f.FullName -ErrorAction SilentlyContinue | Select-String -Pattern 'ERROR|error|failed|Exception|exit code' | Select-Object -Last 40 | ForEach-Object { Write-Log "   $_" }
    }
    Save-Logs 'failure'
}

# what Windows and the processes looked like when a service did not come back: service states and rights, the
# PostgreSQL, pg_ctl and raval processes, who holds the PostgreSQL port, and the event logs since $Since
function Show-RecoveryDiagnostics([datetime]$Since) {
    Write-Log '----- recovery diagnostics -----'
    foreach ($svc in @($dbService, $appService)) {
        foreach ($a in @(@('queryex', $svc), @('qfailure', $svc), @('sdshow', $svc))) {
            $out = & (Join-Path $env:SystemRoot 'System32\sc.exe') @a 2>&1
            Write-Log "sc $($a -join ' '):"
            $out | Where-Object { "$_".Trim() } | ForEach-Object { Write-Log "   $_" }
        }
    }
    Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object { $_.Name -in @('postgres.exe', 'pg_ctl.exe', 'raval.exe', 'WerFault.exe', 'cmd.exe', 'llama-server.exe') } |
        ForEach-Object { Write-Log "process $($_.Name) $($_.ProcessId) (parent $($_.ParentProcessId), started $($_.CreationDate)): $($_.CommandLine)" }
    $port = [int](Get-Config).db.port
    if ($port -le 0) { $port = 5432 }
    & (Join-Path $env:SystemRoot 'System32\netstat.exe') -ano -p tcp 2>&1 | Select-String -SimpleMatch ":$port " | ForEach-Object { Write-Log "netstat: $_" }
    Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Service Control Manager'; StartTime = $Since } -ErrorAction SilentlyContinue |
        Sort-Object TimeCreated | ForEach-Object { Write-Log "System $($_.TimeCreated.ToString('HH:mm:ss')) $($_.Id): $($_.Message)" }
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $Since } -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match 'PostgreSQL|Raval|\.NET Runtime|Application Error|Windows Error Reporting' } |
        Sort-Object TimeCreated | Select-Object -Last 40 | ForEach-Object { Write-Log "Application $($_.TimeCreated.ToString('HH:mm:ss')) $($_.ProviderName) $($_.Id): $($_.Message)" }
}

# a listener holding a port, the way IIS, Skype or another web server does on a laptop or a shared server
$script:squatters = @()
function Start-Squatter([int]$Port) {
    try {
        $l = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Any, $Port)
        $l.Start()
        $script:squatters += $l
        Write-Log "port $Port held by a dummy listener"
    } catch {
        Write-Log "port $Port is already held by another program on this runner: $($_.Exception.Message)"
    }
}

function Invoke-Installer([string[]]$Arguments, [int]$Expect = 0) {
    $script:phase++
    $log = Join-Path $Logs "install-$($script:phase).log"
    $all = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=`"$log`"") + $Arguments
    Write-Log "installer $([IO.Path]::GetFileName($Installer)) $($all -join ' ')"
    $t = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process -FilePath $Installer -ArgumentList $all -Wait -PassThru
    Write-Log "installer exit code $($p.ExitCode) after $([math]::Round($t.Elapsed.TotalSeconds)) s"
    if ($p.ExitCode -ne $Expect) { Show-Logs; Fail "the installer exited with code $($p.ExitCode), expected $Expect" }
    # the one-time address never reaches the installer's log
    if ((Get-Content -LiteralPath $log -Raw -ErrorAction SilentlyContinue) -match 'token=[^*&\s"]') { Fail "$log holds a setup token" }
}

function Invoke-Uninstaller([string[]]$Arguments) {
    $unins = Join-Path $installDir 'unins000.exe'
    if (-not (Test-Path $unins)) { Fail "no uninstaller at $unins" }
    $all = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=`"$(Join-Path $Logs "uninstall-$($script:phase).log")`"") + $Arguments
    Write-Log "uninstaller $($all -join ' ')"
    $p = Start-Process -FilePath $unins -ArgumentList $all -Wait -PassThru
    # the uninstaller runs a copy of itself from the temporary folder, which removes unins000.exe last
    $until = (Get-Date).AddMinutes(5)
    while ((Get-Date) -lt $until -and (Test-Path $unins)) { Start-Sleep -Seconds 2 }
    if (Test-Path $unins) { Show-Logs; Fail 'the uninstaller did not finish within 5 minutes' }
    Write-Log "uninstaller exit code $($p.ExitCode)"
}

function Assert-Services([string]$Want) {
    foreach ($s in @($dbService, $appService)) {
        $svc = Get-Service -Name $s -ErrorAction SilentlyContinue
        if ($Want -eq 'absent') {
            if ($svc) { Fail "service $s still exists" }
            continue
        }
        if (-not $svc -or $svc.Status -ne 'Running') { Show-Logs; Fail "service $s is not running ($(if ($svc) { $svc.Status } else { 'missing' }))" }
        $cim = Get-CimInstance Win32_Service -Filter "Name='$s'"
        if ($cim.StartName -ne "NT SERVICE\$s") { Fail "service $s runs as $($cim.StartName), expected the virtual account NT SERVICE\$s" }
        Write-Log "service $s running as $($cim.StartName), start mode $($cim.StartMode)$(if ($cim.DelayedAutoStart) { ' (delayed)' })"
    }
    if ($Want -ne 'absent') {
        if (-not (Get-CimInstance Win32_Service -Filter "Name='$appService'").DelayedAutoStart) { Fail "$appService is not a delayed automatic start" }
        $deps = @((Get-Service -Name $appService).ServicesDependedOn | ForEach-Object Name)
        if ($deps -notcontains $dbService) { Fail "$appService does not depend on $dbService" }
    }
}

function Invoke-Api([string]$Method, [string]$Path, $Body = $null, $Session = $null) {
    $p = @{ Uri = "$($script:base)$Path"; Method = $Method; SkipCertificateCheck = $true; Headers = @{ 'X-Raval-Request' = '1' }; TimeoutSec = 60 }
    if ($Session) { $p.WebSession = $Session }
    if ($null -ne $Body) { $p.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 5 -Compress)); $p.ContentType = 'application/json; charset=utf-8' }
    try { return Invoke-RestMethod @p }
    catch {
        $details = if ($_.ErrorDetails) { $_.ErrorDetails.Message } else { '' }
        Show-Logs
        Fail "$Method $Path failed: $($_.Exception.Message) $details"
    }
}

function Get-SetupBase {
    $f = Join-Path $DataDir 'setup-url.txt'
    if (-not (Test-Path -LiteralPath $f)) { Show-Logs; Fail "no setup-url.txt in $DataDir" }
    $u = [Uri]((Get-Content -LiteralPath $f -Raw).Trim())
    Write-Log "address from setup-url.txt: $($u.GetLeftPart([UriPartial]::Authority))"
    return $u
}

function Get-Config { return (Get-Content -LiteralPath $config -Raw -Encoding UTF8 | ConvertFrom-Json) }

# a value raval setup records under HKLM\SOFTWARE\Raval for the installer's next run, or $null
function Get-Recorded([string]$Name) {
    $key = Get-ItemProperty -Path "HKLM:\$($edition.registryKey)" -ErrorAction SilentlyContinue
    if (-not $key) { return $null }
    $p = $key.PSObject.Properties[$Name]
    if ($p) { return [string]$p.Value }
    return $null
}

# the first port from $From on that nothing listens on
function Get-FreePort([int]$From) {
    $p = $From
    while (Get-NetTCPConnection -LocalPort $p -State Listen -ErrorAction SilentlyContinue) { $p++ }
    return $p
}

function Assert-Health([int]$Https, [int]$Http) {
    $handler = [System.Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $handler.ServerCertificateCustomValidationCallback = [System.Net.Http.HttpClientHandler]::DangerousAcceptAnyServerCertificateValidator
    $client = [System.Net.Http.HttpClient]::new($handler)
    try {
        $r = $client.GetAsync("https://$($HostName):$Https/api/health").GetAwaiter().GetResult()
        if (-not $r.IsSuccessStatusCode) { Show-Logs; Fail "HTTPS /api/health answered $([int]$r.StatusCode)" }
        Write-Log "HTTPS /api/health: $($r.Content.ReadAsStringAsync().GetAwaiter().GetResult())"
        if ($Http -gt 0) {
            $r = $client.GetAsync("http://$($HostName):$Http/api/health").GetAwaiter().GetResult()
            if (-not $r.IsSuccessStatusCode) { Fail "HTTP /api/health answered $([int]$r.StatusCode)" }
            $r = $client.GetAsync("http://$($HostName):$Http/").GetAwaiter().GetResult()
            $location = [string]$r.Headers.Location
            if ([int]$r.StatusCode -ne 302 -or $location -notlike "https://$($HostName):$Https/*") { Fail "HTTP / answered $([int]$r.StatusCode) $location, expected a redirect to HTTPS $Https" }
            Write-Log "HTTP redirects to $location"
        }
    } finally { $client.Dispose() }

    # the certificate the server presents names the host (a self-signed one made by raval setup)
    $tcp = [System.Net.Sockets.TcpClient]::new($HostName, $Https)
    try {
        $ssl = [System.Net.Security.SslStream]::new($tcp.GetStream(), $false, { param($s, $c, $ch, $e) $true })
        $ssl.AuthenticateAsClient($HostName)
        $cert = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($ssl.RemoteCertificate)
        $san = ($cert.Extensions | Where-Object { $_.Oid.Value -eq '2.5.29.17' } | ForEach-Object { $_.Format($false) }) -join ' '
        Write-Log "TLS $($ssl.SslProtocol): $($cert.Subject), valid until $($cert.NotAfter.ToString('yyyy-MM-dd')), $san"
        if ($san -notmatch [regex]::Escape($HostName)) { Fail "the certificate does not name $HostName ($san)" }
        if ($cert.NotAfter -lt (Get-Date).AddYears(4)) { Fail "the self-signed certificate expires already on $($cert.NotAfter)" }
    } finally { $tcp.Dispose() }
}

function Assert-SignIn {
    $s = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    $r = Invoke-Api POST '/api/auth/login' @{ username = $adminUser; password = $adminPassword } $s
    if ($r.status -ne 'ok') { Fail "sign-in answered $($r | ConvertTo-Json -Compress)" }
    $me = ($(Invoke-Api GET '/api/auth/me' $null $s) | ConvertTo-Json -Compress -Depth 2)
    Write-Log "signed in: $($me.Substring(0, [math]::Min(160, $me.Length)))"
    return $s
}

function Invoke-Raval([string[]]$Arguments, [int[]]$OkCodes = @(0)) {
    return Invoke-Native -File $raval -Arguments ($Arguments + @('--data-dir', $DataDir)) -OkCodes $OkCodes
}

try {
    Write-Step "ports and host name ($HostName -> 127.0.0.1; 443 held like on a server that already runs a web site)"
    Add-Content -Path "$env:SystemRoot\System32\drivers\etc\hosts" -Value "`r`n127.0.0.1 $HostName" -Encoding ASCII
    Start-Squatter 443

    if ($AirGapped) {
        Write-Step 'block all outbound traffic (Windows Firewall), except the CI runner, DNS and the cloud platform'
        $runner = Get-Process | Where-Object { $_.ProcessName -match '^Runner\.(Listener|Worker)$' -and $_.Path } | ForEach-Object { Split-Path -Parent (Split-Path -Parent $_.Path) } | Sort-Object -Unique
        foreach ($root in $runner) {
            Get-ChildItem $root -Recurse -Filter '*.exe' -ErrorAction SilentlyContinue | ForEach-Object {
                New-NetFirewallRule -DisplayName 'ci-allow-runner' -Direction Outbound -Program $_.FullName -Action Allow | Out-Null
            }
            Write-Log "runner kept online: $root"
        }
        New-NetFirewallRule -DisplayName 'ci-allow-dns' -Direction Outbound -Protocol UDP -RemotePort 53 -Action Allow | Out-Null
        New-NetFirewallRule -DisplayName 'ci-allow-platform' -Direction Outbound -RemoteAddress 168.63.129.16, 169.254.169.254 -Action Allow | Out-Null
        Set-NetFirewallProfile -All -Enabled True -DefaultOutboundAction Block
        $leaked = $true
        try { Invoke-WebRequest -Uri 'https://www.microsoft.com/' -TimeoutSec 15 -UseBasicParsing | Out-Null } catch { $leaked = $false; Write-Log "outbound blocked as expected: $($_.Exception.Message)" }
        if ($leaked) { Fail 'outbound traffic still reaches the Internet: the air-gap test would prove nothing' }
    }

    # ----- 1. first installation -------------------------------------------------------------------------------------
    Write-Step "1. silent installation into $DataDir"
    # HTTPS on auto (443 is held), HTTP on a given port: the upgrade below must not put it back once it is changed
    $httpFirst = Get-FreePort 8085
    Invoke-Installer @("/DATADIR=`"$DataDir`"", "/HOST=$HostName", "/HTTPPORT=$httpFirst")
    Assert-Services 'running'
    $cfg = Get-Config
    $https = [int]$cfg.server.httpsPort
    $http = [int]$cfg.server.httpPort
    Write-Log "the installer chose HTTPS $https, HTTP $http, PostgreSQL $($cfg.db.port)"
    if ($https -eq 443) { Fail 'port 443 is held by another program, yet HTTPS was given 443' }
    if ($http -ne $httpFirst) { Fail "HTTP is on $http, not on the given $httpFirst" }
    if ($cfg.server.hostName -ne $HostName) { Fail "raval.json names host $($cfg.server.hostName), expected $HostName" }
    # the licences of what raval.exe and wwwroot contain are installed with them (generated by the build)
    foreach ($f in @('THIRD-PARTY-NOTICES.txt', 'server-packages.txt', 'web-packages.txt')) {
        if (-not (Test-Path -LiteralPath (Join-Path $installDir "licenses\$f"))) { Fail "licenses\$f is not installed" }
    }
    $serverNotices = Get-Content -LiteralPath (Join-Path $installDir 'licenses\server-packages.txt') -Raw -Encoding UTF8
    foreach ($p in @('Npgsql', 'Jint', 'Dapper', 'MailKit', 'Serilog')) { if ($serverNotices -notmatch "(?m)^$p \d") { Fail "licenses\server-packages.txt does not list $p" } }
    if (-not (Get-ChildItem (Join-Path $installDir 'licenses\dotnet') -Filter '*THIRD-PARTY-NOTICES.txt' -ErrorAction SilentlyContinue)) { Fail 'the .NET runtime notices (licenses\dotnet) are not installed' }
    # what the installer's next run shows (and passes on only when changed there)
    $recorded = '{0} {1} {2} {3}' -f (Get-Recorded 'Host'), (Get-Recorded 'HttpsPort'), (Get-Recorded 'HttpPort'), (Get-Recorded 'AiProfile')
    if ($recorded -ne "$HostName $https $http auto") { Fail "HKLM\$($edition.registryKey) records '$recorded', expected '$HostName $https $http auto'" }
    $url = Get-SetupBase
    if ($url.Port -ne $https) { Fail "setup-url.txt ($($url.GetLeftPart([UriPartial]::Authority))) does not carry HTTPS port $https" }
    $token = $url.Query.TrimStart('?').Split('&') | Where-Object { $_ -like 'token=*' } | ForEach-Object { [Uri]::UnescapeDataString($_.Substring(6)) } | Select-Object -First 1
    if (-not $token) { Fail 'setup-url.txt has no token' }
    $script:base = $url.GetLeftPart([UriPartial]::Authority)
    $fw = @(Get-NetFirewallRule -DisplayName $edition.firewallRule -ErrorAction SilentlyContinue | Get-NetFirewallPortFilter | ForEach-Object { $_.LocalPort })
    if (-not ($fw -contains "$https")) { Fail "the firewall rule allows '$($fw -join ', ')', not HTTPS $https" }
    Write-Log "firewall rule '$($edition.firewallRule)' allows $($fw -join ', ')"
    foreach ($p in @('setup.log')) {
        if ((Get-Content -LiteralPath (Join-Path $DataDir "logs\$p") -Raw) -match 'token=[^*&\s"]') { Fail "logs\$p holds the setup token" }
    }
    Assert-Health $https $http

    $meta = Invoke-Api GET '/api/meta'
    if (-not $meta.firstRun) { Fail '/api/meta: firstRun is false on a new installation' }
    Write-Step 'first administrator through the one-time token, sign-in, a workspace'
    $s = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    $r = Invoke-Api POST '/api/setup/first-admin' @{ token = $token; username = $adminUser; displayName = 'مدیر سامانه'; password = $adminPassword; orgName = 'بانک آزمایشی' } $s
    if (-not $r.ok) { Fail "first-admin answered $($r | ConvertTo-Json -Compress)" }
    if ((Invoke-Api GET '/api/meta').firstRun) { Fail 'firstRun is still true after the first administrator' }
    $s = Assert-SignIn
    $ws = Invoke-Api POST '/api/workspaces' @{ key = 'smoke'; name = 'فضای آزمون'; description = 'smoke test' } $s
    $list = @(Invoke-Api GET '/api/workspaces' $null $s)
    if (-not ($list | Where-Object { $_.key -eq 'smoke' })) { Fail 'the new workspace is not listed' }
    Write-Log "workspace $($ws.id) created"
    if ((Get-Config).security.PSObject.Properties['setupToken']) { Fail 'raval.json still holds the setup token after the first administrator' }

    Write-Step 'raval status, backup, models'
    Invoke-Raval @('status') | Out-Null
    $status = (Invoke-Raval @('status', '--json')) -join "`n" | ConvertFrom-Json
    if (-not $status.healthy) { Fail "raval status: $($status.problems -join '; ')" }
    Invoke-Raval @('backup') | Out-Null
    $backup = Get-ChildItem (Join-Path $DataDir 'backups') -Directory -Filter 'raval-backup-*' | Select-Object -First 1
    if (-not $backup -or -not (Test-Path (Join-Path $backup.FullName 'raval.dump'))) { Fail 'raval backup wrote no raval.dump' }
    Write-Log "backup: $($backup.FullName) ($([math]::Round((Get-ChildItem $backup.FullName -Recurse -File | Measure-Object Length -Sum).Sum / 1KB)) KB)"
    Invoke-Raval @('models', 'list') | Out-Null
    Save-Logs 'install'

    Write-Step 'the administrator moves HTTP to another port with raval setup'
    $httpMoved = Get-FreePort ($http + 1)
    Invoke-Raval @('setup', '--http-port', "$httpMoved") | Out-Null
    Assert-Services 'running'
    $http = [int](Get-Config).server.httpPort
    if ($http -ne $httpMoved) { Fail "raval setup --http-port $httpMoved left HTTP on $http" }
    if ((Get-Recorded 'HttpPort') -ne "$httpMoved") { Fail "raval setup did not record HTTP port $httpMoved for the installer's next run" }

    # ----- 2. upgrade in place ---------------------------------------------------------------------------------------
    Write-Step '2. the same installer again (upgrade in place: no parameters, the installation keeps its values)'
    $before = Get-Config
    Invoke-Installer @()
    Assert-Services 'running'
    $after = Get-Config
    if ([int]$after.server.httpPort -eq $httpFirst) { Fail "the upgrade put back HTTP port $httpFirst of the first installation over $httpMoved of raval setup" }
    if ([int]$after.server.httpsPort -ne $https -or [int]$after.server.httpPort -ne $http -or $after.db.port -ne $before.db.port) { Fail 'the upgrade changed the ports' }
    if ($after.server.hostName -ne $HostName -or $after.ai.runtime -ne $before.ai.runtime -or $after.resources.profile -ne $before.resources.profile) { Fail 'the upgrade changed the host or the profile' }
    if ($after.security.masterKey -ne $before.security.masterKey -or $after.db.password -ne $before.db.password) { Fail 'the upgrade changed the secrets' }
    if (Test-Path (Join-Path $DataDir 'setup-url.txt')) { Fail 'setup-url.txt is back although an administrator exists' }
    $script:base = "https://$($HostName):$https"
    Assert-Health $https $http
    if ((Invoke-Api GET '/api/meta').firstRun) { Fail 'the upgrade lost the users' }
    $s = Assert-SignIn
    if (-not (@(Invoke-Api GET '/api/workspaces' $null $s) | Where-Object { $_.key -eq 'smoke' })) { Fail 'the upgrade lost the workspace' }
    Save-Logs 'upgrade'

    # pg_ctl's service wrapper reports "stopped" with exit code 0 when PostgreSQL ends, so RavalDB's own restart actions
    # never apply: Raval notices and starts RavalDB again itself (setup lets its service account do so)
    Write-Step 'PostgreSQL ends unexpectedly: Raval starts RavalDB again'
    $killedAt = Get-Date
    $dbPid = [int](Get-CimInstance Win32_Service -Filter "Name='$dbService'").ProcessId
    $appPid = [int](Get-CimInstance Win32_Service -Filter "Name='$appService'").ProcessId
    # the server process (postmaster) is pg_ctl's child, directly or through cmd.exe; pg_ctl (the service) stays
    $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$dbPid")
    $postmaster = $children | Where-Object { $_.Name -eq 'postgres.exe' } | Select-Object -First 1
    if (-not $postmaster) {
        foreach ($c in @($children | Where-Object { $_.Name -eq 'cmd.exe' })) {
            $postmaster = Get-CimInstance Win32_Process -Filter "ParentProcessId=$($c.ProcessId)" | Where-Object { $_.Name -eq 'postgres.exe' } | Select-Object -First 1
            if ($postmaster) { break }
        }
    }
    if (-not $postmaster) { Fail "$dbService (pg_ctl, process $dbPid) runs no PostgreSQL: $(@($children | ForEach-Object Name) -join ', ')" }
    # only the server process, the way it crashes: its children notice and end by themselves. Killing the whole tree
    # children first (taskkill /T) is no crash: in the gap PostgreSQL starts a new logging process, which inherits the
    # server's redirected output, outlives everything and keeps the shared memory, so no restart can succeed.
    Invoke-Native -File (Join-Path $env:SystemRoot 'System32\taskkill.exe') -Arguments @('/PID', "$($postmaster.ProcessId)", '/F') | Out-Null
    Write-Log "PostgreSQL's server process ended (postgres.exe $($postmaster.ProcessId)); $dbService was process $dbPid, $appService process $appPid"
    # Raval looks every 10 s and starts RavalDB at once, then after 10, 20, 40 ... s while PostgreSQL's last processes
    # still hold its port or shared memory; Raval itself keeps running
    $deadline = (Get-Date).AddMinutes(4)
    $back = $false
    while (-not $back -and (Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 5
        $db = Get-CimInstance Win32_Service -Filter "Name='$dbService'"
        $app = Get-CimInstance Win32_Service -Filter "Name='$appService'"
        $back = $db.State -eq 'Running' -and $app.State -eq 'Running' -and [int]$db.ProcessId -ne $dbPid
    }
    if (-not $back) { Show-RecoveryDiagnostics $killedAt; Show-Logs; Fail "RavalDB was not started again within 4 minutes after PostgreSQL ended" }
    $how = 'Raval started it'
    if ([int]$app.ProcessId -ne $appPid) { $how = "Raval was restarted too (process $appPid ended)" }
    Write-Log "$dbService runs again ($how; processes $($db.ProcessId), $($app.ProcessId)) after $([int]((Get-Date) - $killedAt).TotalSeconds) s"
    $deadline = (Get-Date).AddMinutes(2)
    while ((Get-Date) -lt $deadline) {
        try { if ((Invoke-WebRequest -Uri "https://$($HostName):$https/api/health" -SkipCertificateCheck -TimeoutSec 10 -UseBasicParsing).StatusCode -eq 200) { break } } catch { }
        Start-Sleep -Seconds 3
    }
    Assert-Health $https $http
    Get-ChildItem (Join-Path $DataDir 'logs') -Filter 'raval*.log' -File -ErrorAction SilentlyContinue | Sort-Object LastWriteTime | Select-Object -Last 1 |
        ForEach-Object { Get-Content $_.FullName -ErrorAction SilentlyContinue | Select-String -SimpleMatch $dbService | Select-Object -Last 5 } |
        ForEach-Object { Write-Log "raval log: $_" }
    $s = Assert-SignIn
    Save-Logs 'recovery'

    # ----- 3. uninstall, data kept -----------------------------------------------------------------------------------
    Write-Step '3. uninstall (the data folder is kept)'
    Invoke-Uninstaller @()
    Assert-Services 'absent'
    if (Get-NetFirewallRule -DisplayName $edition.firewallRule -ErrorAction SilentlyContinue) { Fail 'the firewall rule is still there' }
    foreach ($p in @($config, (Join-Path $DataDir 'db\PG_VERSION'), $backup.FullName)) { if (-not (Test-Path $p)) { Fail "uninstall removed $p" } }
    if ((Get-ItemProperty -Path "HKLM:\$($edition.registryKey)" -ErrorAction SilentlyContinue).DataDir -ne $DataDir) { Fail 'the data folder is no longer recorded in the registry' }

    # ----- 4. install again on the kept data, then remove everything -------------------------------------------------
    # no /DATADIR: the installer finds the kept folder through the registry (its own previous data went with the
    # uninstallation), as an administrator who reinstalls without parameters or clicks through the wizard
    Write-Step '4. install again on the kept data (no parameters)'
    Invoke-Installer @()
    Assert-Services 'running'
    if (Test-Path (Join-Path ([string]$edition.dataDir) ([string]$edition.configFile))) { Fail "the reinstallation set up a new installation in $($edition.dataDir) instead of using $DataDir" }
    if ([int](Get-Config).server.httpsPort -ne $https -or [int](Get-Config).server.httpPort -ne $http) { Fail 'the reinstallation did not keep the ports of raval.json' }
    $script:base = "https://$($HostName):$https"
    $s = Assert-SignIn
    if (-not (@(Invoke-Api GET '/api/workspaces' $null $s) | Where-Object { $_.key -eq 'smoke' })) { Fail 'the reinstallation does not see the kept data' }
    Save-Logs 'reinstall'
    Write-Step 'uninstall with /PURGE=1 (everything removed)'
    Invoke-Uninstaller @('/PURGE=1')
    Assert-Services 'absent'
    if (Test-Path $DataDir) { Fail "/PURGE=1 left $DataDir" }
    if (Test-Path "HKLM:\$($edition.registryKey)") { Fail "/PURGE=1 left HKLM\$($edition.registryKey)" }
    Write-Step 'smoke test passed'
} finally {
    foreach ($l in $script:squatters) { try { $l.Stop() } catch { } }
    if ($AirGapped) {
        foreach ($p in $savedProfiles) { Set-NetFirewallProfile -Name $p.Name -Enabled $p.Enabled -DefaultOutboundAction $p.DefaultOutboundAction -ErrorAction SilentlyContinue }
        Get-NetFirewallRule -DisplayName 'ci-allow-runner', 'ci-allow-dns', 'ci-allow-platform' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
        Write-Log 'outbound traffic restored'
    }
}
# every check above throws on failure; reaching here is success. Without this the step would report the exit code of
# the last native program the test ran on purpose (taskkill of PostgreSQL), which GitHub's PowerShell wrapper passes on.
exit 0
