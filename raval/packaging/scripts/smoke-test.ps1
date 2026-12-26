# CI (windows-latest, PowerShell 7): the installer as a bank's administrator runs it, silently, on a fresh machine.
# Port 443 is held by another program (the installer must move HTTPS to the next free port) and, with -AirGapped, all
# outbound traffic is blocked by Windows Firewall (only the runner's own processes, DNS and the cloud platform stay
# reachable). Then:
#   1. silent install -> services RavalDB and Raval running as their virtual accounts -> /api/health over HTTP and HTTPS
#      (the certificate names the host) -> HTTP redirects to HTTPS -> /api/meta firstRun -> the first administrator with
#      the token of setup-url.txt -> sign-in -> a workspace -> a report as PDF -> raval status / backup / models list ->
#      `raval demo-package` into the installer's folder (the workflow publishes it beside the installer), `raval restore`
#      of it, a demo person signs in over HTTPS, then the backup restored again -> the administrator moves HTTP to
#      another port with `raval setup`
#   2. RavalDB is first turned into what older versions registered (pg_ctl runservice), then the same installer again:
#      an upgrade in place keeps ports (also the one `raval setup` changed), secrets and data and makes RavalDB
#      raval.exe db-service again; then PostgreSQL's server process is killed: alone, alone while one of its children is
#      suspended (a child that never runs keeps the shared memory and the port: RavalDB's job object must end it), and
#      with its whole tree children first; Windows' service recovery must bring RavalDB back each time with nothing of
#      the old PostgreSQL left, Raval answering and signing in; a last crash is followed by `raval service stop` before
#      Windows' queued restart, which must not start RavalDB (held)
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
    # what Windows recorded in the last half hour: services that did not start or ended (before a service could write
    # a log of its own, e.g. raval.exe failing as RavalDB), recovery actions, crashes
    $since = (Get-Date).AddMinutes(-30)
    Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Service Control Manager'; StartTime = $since } -ErrorAction SilentlyContinue |
        Where-Object { $_.Message -match [regex]::Escape($appService) } | Sort-Object TimeCreated | Select-Object -Last 30 |
        ForEach-Object { Write-Log "System $($_.TimeCreated.ToString('HH:mm:ss')) $($_.Id): $($_.Message)" }
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $since } -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match 'PostgreSQL|Raval|\.NET Runtime|Application Error|Windows Error Reporting' } | Sort-Object TimeCreated | Select-Object -Last 30 |
        ForEach-Object { Write-Log "Application $($_.TimeCreated.ToString('HH:mm:ss')) $($_.ProviderName) $($_.Id): $($_.Message)" }
    Save-Logs 'failure'
}

# the state of each thread of a process from the system's process list ("Wait/Suspended" for a suspended thread)
function Get-ThreadStates([int]$Id) {
    try {
        return @((Get-Process -Id $Id -ErrorAction Stop).Threads | ForEach-Object {
            if ("$($_.ThreadState)" -eq 'Wait') { "Wait/$($_.WaitReason)" } else { "$($_.ThreadState)" }
        }) -join ', '
    } catch { return "not readable: $($_.Exception.Message)" }
}

# the Windows functions the crash cases call (one type: Add-Type cannot add members to a type it has built already)
function Initialize-Native {
    if ('RavalSmoke.Native' -as [type]) { return }
    Add-Type -Namespace RavalSmoke -Name Native -MemberDefinition @'
[DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);
[DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenThread(uint access, bool inheritHandle, int threadId);
[DllImport("kernel32.dll", SetLastError = true)] public static extern bool CloseHandle(IntPtr handle);
[DllImport("ntdll.dll")] public static extern int NtSuspendProcess(IntPtr process);
[DllImport("ntdll.dll")] public static extern int NtQueryInformationThread(IntPtr thread, int infoClass, out int info, int length, IntPtr returnLength);
'@
}

# each thread of a process with its suspend count (NtQueryInformationThread, ThreadSuspendCount, Windows 8.1 and later)
# and its state. NtSuspendProcess raises the count of every thread at once, but a thread in a kernel wait that holds
# off kernel APCs keeps reading "Wait/Executive" until that wait ends; it can never run its own code again before the
# suspension lands, so the count - not the state - says whether a thread is suspended. -1: not readable.
function Get-SuspendCounts([int]$Id) {
    Initialize-Native
    [System.Diagnostics.Process]::EnterDebugMode()
    $threads = @()
    foreach ($t in @((Get-Process -Id $Id -ErrorAction Stop).Threads)) {
        $state = if ("$($t.ThreadState)" -eq 'Wait') { "Wait/$($t.WaitReason)" } else { "$($t.ThreadState)" }
        $count = -1
        $h = [RavalSmoke.Native]::OpenThread(0x0040, $false, [int]$t.Id) # THREAD_QUERY_INFORMATION
        if ($h -ne [IntPtr]::Zero) {
            try {
                $value = 0
                if ([RavalSmoke.Native]::NtQueryInformationThread($h, 35, [ref]$value, 4, [IntPtr]::Zero) -eq 0) { $count = $value }
            } finally { [void][RavalSmoke.Native]::CloseHandle($h) }
        }
        $threads += [pscustomobject]@{ Id = [int]$t.Id; Count = $count; State = $state }
    }
    return $threads
}

# suspends every thread of a process (NtSuspendProcess, as a debugger does): the state of a PostgreSQL child created
# suspended and never resumed because its server process was killed in that moment. It needs SeDebugPrivilege: the
# processes of NT SERVICE\RavalDB grant administrators no access of their own.
function Suspend-Process([int]$Id) {
    Initialize-Native
    [System.Diagnostics.Process]::EnterDebugMode()
    $h = [RavalSmoke.Native]::OpenProcess(0x0800, $false, $Id) # PROCESS_SUSPEND_RESUME
    if ($h -eq [IntPtr]::Zero) { Fail "process $Id cannot be opened to suspend it (error $([Runtime.InteropServices.Marshal]::GetLastWin32Error()))" }
    try {
        $status = [RavalSmoke.Native]::NtSuspendProcess($h)
        if ($status -ne 0) { Fail ('NtSuspendProcess of process {0} returned 0x{1:X8}' -f $Id, $status) }
    } finally { [void][RavalSmoke.Native]::CloseHandle($h) }
}

# the program of a Win32_Process, with backslashes: its ExecutablePath, else the first (quoted) word of its command
# line. A process that never ran may have no ExecutablePath (WMI reads it from loader data the process has not built
# yet), and PostgreSQL starts its children as "C:/Program Files/Raval/pgsql/bin/postgres.exe" --forkchild=... - with
# forward slashes (canonicalize_path), so the command line never starts with the program as Windows writes it
function Get-ProgramOf($Process) {
    if ($Process.ExecutablePath) { return [string]$Process.ExecutablePath }
    $cmd = "$($Process.CommandLine)".TrimStart()
    if ($cmd.StartsWith('"')) {
        $end = $cmd.IndexOf('"', 1)
        if ($end -gt 0) { $first = $cmd.Substring(1, $end - 1) } else { $first = $cmd.Substring(1) }
    } else { $first = ($cmd -split '\s+', 2)[0] }
    return $first.Replace('/', '\')
}

# the lines RavalDB wrote to its own log since $Since (each entry starts with its local time, yyyy-MM-dd HH:mm:ss.fff)
function Get-DbServiceLog([datetime]$Since) {
    $lines = @(Get-Content -LiteralPath (Join-Path $DataDir 'db\log\db-service.log') -ErrorAction SilentlyContinue)
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $t = [datetime]::MinValue
        if ($lines[$i].Length -ge 23 -and
            [datetime]::TryParseExact($lines[$i].Substring(0, 23), 'yyyy-MM-dd HH:mm:ss.fff', [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$t) -and $t -ge $Since) {
            return $lines[$i..($lines.Count - 1)]
        }
    }
    return @()
}

# what Windows and the processes looked like when a service did not come back: service states, command lines and
# rights, the PostgreSQL, pg_ctl and raval processes (and the postgres.exe whose parent is gone, with the states of
# their threads), who holds the PostgreSQL port, and the event logs since $Since
function Show-RecoveryDiagnostics([datetime]$Since) {
    Write-Log '----- recovery diagnostics -----'
    foreach ($svc in @($dbService, $appService)) {
        foreach ($a in @(@('queryex', $svc), @('qc', $svc), @('qfailure', $svc), @('qfailureflag', $svc), @('sdshow', $svc))) {
            $out = & (Join-Path $env:SystemRoot 'System32\sc.exe') @a 2>&1
            Write-Log "sc $($a -join ' '):"
            $out | Where-Object { "$_".Trim() } | ForEach-Object { Write-Log "   $_" }
        }
    }
    $all = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue)
    $all | Where-Object { $_.Name -in @('postgres.exe', 'pg_ctl.exe', 'raval.exe', 'WerFault.exe', 'cmd.exe', 'conhost.exe', 'llama-server.exe') } |
        ForEach-Object { Write-Log "process $($_.Name) $($_.ProcessId) (parent $($_.ParentProcessId), started $($_.CreationDate)): $($_.CommandLine)" }
    # a postgres.exe whose parent is gone outlived its server process; "Wait/Suspended" in every thread is a child that
    # was created suspended and never ran, which still holds the shared memory and the port it inherited
    $byId = @{}
    foreach ($p in $all) { $byId[[int]$p.ProcessId] = $p }
    foreach ($p in @($all | Where-Object { $_.Name -eq 'postgres.exe' })) {
        $parent = $byId[[int]$p.ParentProcessId]
        # a parent ID that names a younger process is not the parent (Windows reuses process IDs)
        if ($parent -and $parent.CreationDate -le $p.CreationDate) { continue }
        Write-Log "orphaned postgres.exe $($p.ProcessId) (parent $($p.ParentProcessId) is gone, started $($p.CreationDate)), threads: $(Get-ThreadStates ([int]$p.ProcessId)); $($p.CommandLine)"
    }
    $port = [int](Get-Config).db.port
    if ($port -le 0) { $port = 5432 }
    # netstat names the process that created a socket, which may have ended: a child that inherited it keeps it open
    & (Join-Path $env:SystemRoot 'System32\netstat.exe') -ano -p tcp 2>&1 | Select-String -SimpleMatch ":$port " | ForEach-Object { Write-Log "netstat (PID = the socket's creator): $_" }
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
        # setup and `raval service start` give back the start type `raval service stop` held as Disabled
        if ($cim.StartMode -ne 'Auto') { Fail "service $s has start mode $($cim.StartMode), expected Auto" }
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

# HTTPS /api/health answers again (after `raval restore`, which stops Raval and starts it again), within 3 minutes
function Wait-Health([int]$Https) {
    $deadline = (Get-Date).AddMinutes(3)
    while ((Get-Date) -lt $deadline) {
        try { if ((Invoke-WebRequest -Uri "https://$($HostName):$Https/api/health" -SkipCertificateCheck -TimeoutSec 10 -UseBasicParsing).StatusCode -eq 200) { return } } catch { }
        Start-Sleep -Seconds 3
    }
    Show-Logs
    Fail "HTTPS /api/health did not answer within 3 minutes"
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

# RavalDB runs raval.exe db-service (PostgreSQL in its job object), not pg_ctl, and writes its own log in the cluster
function Assert-DbServiceCommand {
    $svc = Get-CimInstance Win32_Service -Filter "Name='$dbService'"
    $want = "`"$raval`" db-service --data-dir `"$DataDir`""
    if ($svc.PathName -ne $want) { Show-Logs; Fail "$dbService runs '$($svc.PathName)', expected '$want'" }
    $p = Get-CimInstance Win32_Process -Filter "ProcessId=$([int]$svc.ProcessId)"
    $postmaster = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$([int]$svc.ProcessId)" | Where-Object { $_.Name -eq 'postgres.exe' })
    if (-not $p -or $p.Name -ne 'raval.exe' -or $postmaster.Count -ne 1) {
        Show-RecoveryDiagnostics (Get-Date).AddMinutes(-10)
        Fail "$dbService (process $($svc.ProcessId), $(if ($p) { $p.Name } else { 'gone' })) does not run exactly one PostgreSQL server process ($($postmaster.Count))"
    }
    $log = Join-Path $DataDir 'db\log\db-service.log'
    if (-not (Test-Path -LiteralPath $log)) { Fail "$dbService wrote no $log" }
    # whatever shows the events (Event Viewer, a monitoring agent, this script) keeps the message file loaded: one in the
    # program folder could not be replaced by an upgrade or removed by an uninstallation
    $source = Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\Application\$dbService" -ErrorAction SilentlyContinue
    $messageFile = if ($source) { [Environment]::ExpandEnvironmentVariables("$($source.EventMessageFile)") } else { '' }
    if (-not $messageFile -or -not (Test-Path -LiteralPath $messageFile)) { Fail "the event source $dbService has no message file ('$messageFile')" }
    if ($messageFile.StartsWith($installDir.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { Fail "the event source $dbService takes its messages from the program folder ($messageFile)" }
    Write-Log "$dbService runs $($svc.PathName) (process $($svc.ProcessId), PostgreSQL's server process $($postmaster[0].ProcessId)); its events take their text from $messageFile"
}

# how often Raval's watch had to start RavalDB itself: its safety net for when Windows' service recovery does not
function Get-WatchStarts {
    $n = 0
    foreach ($f in @(Get-ChildItem (Join-Path $DataDir 'logs') -Filter 'raval*.log' -File -ErrorAction SilentlyContinue)) {
        $n += @(Get-Content -LiteralPath $f.FullName -ErrorAction SilentlyContinue | Select-String -SimpleMatch 'service recovery did not start it').Count
    }
    return $n
}

# PostgreSQL's server process ends unexpectedly. RavalDB ends what is left of PostgreSQL in its job object and stops with
# an error; Windows' service recovery starts it again (after 5 s, 15 s, then 60 s) in a new process, without Raval's
# watch, and nothing of the old PostgreSQL may be left. -FrozenChild first suspends the server process's checkpointer
# (every thread, as a child created suspended in the kill window that never runs): it then outlives the server process
# with the cluster's shared memory and port inherited, and only RavalDB's job can end it - with pg_ctl this state
# blocked every restart. -Tree ends the whole tree children first (taskkill /T); whether the server process starts a
# child in that gap is a race, so that run proves less.
function Test-CrashRecovery([string]$Label, [switch]$Tree, [switch]$FrozenChild) {
    Write-Step "PostgreSQL crashes ($Label): Windows' service recovery starts RavalDB again"
    $svc = Get-CimInstance Win32_Service -Filter "Name='$dbService'"
    $dbPid = [int]$svc.ProcessId
    $appPid = [int](Get-CimInstance Win32_Service -Filter "Name='$appService'").ProcessId
    $postmaster = Get-CimInstance Win32_Process -Filter "ParentProcessId=$dbPid" | Where-Object { $_.Name -eq 'postgres.exe' } | Select-Object -First 1
    if (-not $postmaster) { Show-RecoveryDiagnostics (Get-Date).AddMinutes(-5); Fail "$dbService (process $dbPid) runs no PostgreSQL server process" }
    $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($postmaster.ProcessId)")
    $frozen = $null
    if ($FrozenChild) {
        # the checkpointer never ends on its own while it is suspended (it cannot notice its server process is gone)
        $frozen = $children | Where-Object { "$($_.CommandLine)" -match '--forkchild="checkpointer"' } | Select-Object -First 1
        if (-not $frozen) { Show-RecoveryDiagnostics (Get-Date).AddMinutes(-5); Fail "PostgreSQL's server process $($postmaster.ProcessId) has no checkpointer: $(@($children | ForEach-Object { $_.CommandLine }) -join '; ')" }
        # every thread's suspend count is 1 or more; a thread the checkpointer started after NtSuspendProcess listed its
        # threads would not be, so the process is suspended again (at most three times in all)
        Suspend-Process ([int]$frozen.ProcessId)
        $threads = @(Get-SuspendCounts ([int]$frozen.ProcessId))
        for ($try = 1; $try -lt 3 -and @($threads | Where-Object { $_.Count -lt 1 }).Count -gt 0; $try++) {
            Suspend-Process ([int]$frozen.ProcessId)
            $threads = @(Get-SuspendCounts ([int]$frozen.ProcessId))
        }
        $described = @($threads | ForEach-Object { "$($_.Id) $($_.State) (suspend count $($_.Count))" }) -join ', '
        if ($threads.Count -eq 0 -or @($threads | Where-Object { $_.Count -lt 1 }).Count -gt 0) {
            Show-RecoveryDiagnostics (Get-Date).AddMinutes(-5)
            Fail "the checkpointer $($frozen.ProcessId) is not suspended: threads $described"
        }
        # the suspension lands in a thread in a kernel wait only when that wait ends: its state is logged, not required,
        # but the threads that can take it now should show it (db-service.log names the process with these states)
        $deadline = (Get-Date).AddSeconds(5)
        do {
            Start-Sleep -Milliseconds 500
            $states = Get-ThreadStates ([int]$frozen.ProcessId)
        } while (@($states -split ', ' | Where-Object { $_ -eq 'Wait/Suspended' }).Count -eq 0 -and (Get-Date) -lt $deadline)
        Write-Log "the checkpointer postgres.exe $($frozen.ProcessId) is suspended: threads $described; now $states"
    }
    $watchBefore = Get-WatchStarts
    $killedAt = Get-Date
    $taskkill = Join-Path $env:SystemRoot 'System32\taskkill.exe'
    if ($Tree) {
        # taskkill /T ends the children first, then the server process. Children that end by themselves or are being
        # created or ended in that moment are refused, and taskkill exits with 128 when every refusal is "There is no
        # running instance of the task", with 255 when another one is ("The operation attempted is not supported").
        # What this case needs is the server process ended - the checks below prove that nothing of the old tree is
        # left and that Windows' recovery brought RavalDB back
        $pmId = [int]$postmaster.ProcessId
        $out = @(Invoke-Native -File $taskkill -Arguments @('/PID', "$pmId", '/T', '/F') -OkCodes @(0, 128, 255))
        if (-not @($out | Where-Object { $_ -match "^\s*SUCCESS: The process with PID $pmId\b" }).Count) {
            Show-RecoveryDiagnostics (Get-Date).AddMinutes(-5)
            Fail "taskkill /T did not end PostgreSQL's server process $($pmId): $($out -join ' | ')"
        }
    }
    else { Invoke-Native -File $taskkill -Arguments @('/PID', "$($postmaster.ProcessId)", '/F') | Out-Null }
    Write-Log "PostgreSQL's server process ended (postgres.exe $($postmaster.ProcessId), $($children.Count) child processes$(if ($Tree) { ', killed with it' })); $dbService was process $dbPid, $appService process $appPid"

    # back: RavalDB runs in a process created after the kill (Windows reuses process IDs, so the creation time decides)
    $deadline = (Get-Date).AddMinutes(4)
    $back = $false
    $db = $null
    $app = $null
    while (-not $back -and (Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 3
        $db = Get-CimInstance Win32_Service -Filter "Name='$dbService'"
        $app = Get-CimInstance Win32_Service -Filter "Name='$appService'"
        if ($db.State -ne 'Running' -or $app.State -ne 'Running' -or [int]$db.ProcessId -le 0) { continue }
        $p = Get-CimInstance Win32_Process -Filter "ProcessId=$([int]$db.ProcessId)"
        $back = [bool]($p -and $p.CreationDate -gt $killedAt)
    }
    if (-not $back) { Show-RecoveryDiagnostics $killedAt; Show-Logs; Fail "$dbService was not started again within 4 minutes after PostgreSQL's server process ended ($Label)" }
    $took = [int]((Get-Date) - $killedAt).TotalSeconds
    $how = 'Raval kept running'
    if ([int]$app.ProcessId -ne $appPid) { $how = "Raval was restarted too (process $appPid ended)" }
    Write-Log "$dbService runs again in process $($db.ProcessId) after $took s ($how)"

    # nothing of the killed PostgreSQL is left: every postgres.exe of this installation belongs to the new server process
    $pgExe = Join-Path $installDir 'pgsql\bin\postgres.exe'
    $newServer = Get-CimInstance Win32_Process -Filter "ParentProcessId=$([int]$db.ProcessId)" | Where-Object { $_.Name -eq 'postgres.exe' } | Select-Object -First 1
    if (-not $newServer) { Show-RecoveryDiagnostics $killedAt; Fail "$dbService runs again but no PostgreSQL server process under it" }
    $strays = @(Get-CimInstance Win32_Process -Filter "Name='postgres.exe'" | Where-Object {
        (Get-ProgramOf $_) -eq $pgExe -and $_.ProcessId -ne $newServer.ProcessId -and $_.ParentProcessId -ne $newServer.ProcessId })
    if ($strays.Count -gt 0) {
        Show-RecoveryDiagnostics $killedAt
        Fail "postgres.exe processes of the killed server are still there: $(@($strays | ForEach-Object { "$($_.ProcessId) (parent $($_.ParentProcessId)): $($_.CommandLine)" }) -join '; ')"
    }
    # Windows' recovery brought it back, not Raval's safety net (which waits 75 s before it starts RavalDB itself)
    if ((Get-WatchStarts) -gt $watchBefore) { Show-RecoveryDiagnostics $killedAt; Show-Logs; Fail "Windows' service recovery did not start $dbService again: Raval's watch had to" }
    Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Service Control Manager'; StartTime = $killedAt } -ErrorAction SilentlyContinue |
        Where-Object { $_.Message -match [regex]::Escape($dbService) } | Sort-Object TimeCreated |
        ForEach-Object { Write-Log "System $($_.TimeCreated.ToString('HH:mm:ss')) $($_.Id): $($_.Message)" }
    $serviceLog = @(Get-DbServiceLog $killedAt)
    $serviceLog | Select-Object -First 60 | ForEach-Object { Write-Log "db-service.log: $_" }
    # the Application event log, which more people read than the cluster's folder, gets why RavalDB stopped and where
    # PostgreSQL's last log lines are - never the lines themselves (they can quote data); db-service.log has them
    $events = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = $dbService; StartTime = $killedAt } -ErrorAction SilentlyContinue)
    foreach ($e in $events) {
        $text = "$($e.Message) $(@($e.Properties | ForEach-Object { $_.Value }) -join ' ')"
        if ($text -match 'Last lines of') { Fail "an Application event of $dbService carries PostgreSQL's log lines: $text" }
    }
    if (-not ($serviceLog | Where-Object { $_ -match '^Last lines of ' })) { Fail "db-service.log has no lines of PostgreSQL's log since the kill" }
    Write-Log "$($events.Count) Application event(s) of $dbService since the kill, none with PostgreSQL's log lines (db-service.log has them)"
    if ($frozen) {
        # the suspended checkpointer is gone (a process with its ID now would be younger), and RavalDB's job ended it -
        # not the cleanup by program path before the next start, which would also have found it
        $frozenId = [int]$frozen.ProcessId
        if (@(Get-CimInstance Win32_Process -Filter "ProcessId=$frozenId" | Where-Object { $_.CreationDate -eq $frozen.CreationDate }).Count -gt 0) {
            Show-RecoveryDiagnostics $killedAt
            Fail "the suspended checkpointer $frozenId is still there"
        }
        $ended = $serviceLog | Where-Object { $_ -match 'ended with the job' -and $_ -match "postgres\.exe $frozenId \(" } | Select-Object -First 1
        if (-not $ended) { Show-RecoveryDiagnostics $killedAt; Fail "db-service.log does not name the suspended checkpointer $frozenId among the processes ended with the job" }
        Write-Log "RavalDB's job ended the suspended checkpointer $frozenId$(if ($ended -match 'Wait/Suspended') { ' (db-service.log saw its threads suspended)' })"
    }

    $deadline = (Get-Date).AddMinutes(2)
    while ((Get-Date) -lt $deadline) {
        try { if ((Invoke-WebRequest -Uri "https://$($HostName):$https/api/health" -SkipCertificateCheck -TimeoutSec 10 -UseBasicParsing).StatusCode -eq 200) { break } } catch { }
        Start-Sleep -Seconds 3
    }
    Assert-Health $https $http
    Assert-SignIn | Out-Null
}

# PostgreSQL ends again, and the administrator (or the installer, before it replaces the files of an upgrade) runs
# `raval service stop` while Windows' recovery has the restart of RavalDB queued: the stop holds both services (start
# type Disabled), so that restart fails instead of starting raval.exe and PostgreSQL from the program folder, and
# `raval service start` gives them their start types back. Run after the crashes above: from RavalDB's third failure of
# the day on, Windows waits 60 s before it restarts it, time enough to stop the services first.
function Test-StopHoldsQueuedRestart {
    Write-Step "PostgreSQL crashes and raval service stop comes before Windows' queued restart of $dbService, which must not start it"
    $svc = Get-CimInstance Win32_Service -Filter "Name='$dbService'"
    $postmaster = Get-CimInstance Win32_Process -Filter "ParentProcessId=$([int]$svc.ProcessId)" | Where-Object { $_.Name -eq 'postgres.exe' } | Select-Object -First 1
    if (-not $postmaster) { Show-RecoveryDiagnostics (Get-Date).AddMinutes(-5); Fail "$dbService (process $($svc.ProcessId)) runs no PostgreSQL server process" }
    $watchBefore = Get-WatchStarts
    $killedAt = Get-Date
    Invoke-Native -File (Join-Path $env:SystemRoot 'System32\taskkill.exe') -Arguments @('/PID', "$($postmaster.ProcessId)", '/F') | Out-Null
    $deadline = (Get-Date).AddSeconds(30)
    do {
        Start-Sleep -Seconds 1
        $db = Get-CimInstance Win32_Service -Filter "Name='$dbService'"
    } while ($db.State -ne 'Stopped' -and (Get-Date) -lt $deadline)
    if ($db.State -ne 'Stopped' -or [int]$db.ExitCode -ne 1067) {
        Show-RecoveryDiagnostics $killedAt
        # the crashes above come back to back: RavalDB runs only seconds between them, which Raval's watch must not take
        # for a stop of minutes (it counts from RavalDB's newest event in the Application log, not from its looks alone)
        $who = if ((Get-WatchStarts) -gt $watchBefore) { "; Raval's watch started it, before Windows' queued restart" } else { '' }
        Fail "$dbService is $($db.State) (exit code $($db.ExitCode)) after its server process ended, expected Stopped with exit code 1067 (so that Windows' recovery restarts it)$who"
    }
    Write-Log "$dbService stopped with exit code $($db.ExitCode) $([int]((Get-Date) - $killedAt).TotalSeconds) s after the kill: Windows' recovery has its restart queued"
    Invoke-Raval @('service', 'stop') | Out-Null
    foreach ($s in @($dbService, $appService)) {
        $w = Get-CimInstance Win32_Service -Filter "Name='$s'"
        if ($w.State -ne 'Stopped' -or $w.StartMode -ne 'Disabled') { Show-RecoveryDiagnostics $killedAt; Fail "after raval service stop $s is $($w.State) with start mode $($w.StartMode), expected Stopped and Disabled" }
    }
    $status = (Invoke-Raval @('status', '--json') -OkCodes @(0, 1)) -join "`n" | ConvertFrom-Json
    if (-not (@($status.problems) | Where-Object { "$_" -match 'held' })) { Fail "raval status does not say that the services are held: $(@($status.problems) -join '; ')" }
    # past Windows' longest restart delay (60 s) after the crash
    $until = $killedAt.AddSeconds(85)
    while ((Get-Date) -lt $until) {
        Start-Sleep -Seconds 5
        foreach ($s in @($dbService, $appService)) {
            $w = Get-CimInstance Win32_Service -Filter "Name='$s'"
            if ($w.State -ne 'Stopped') { Show-RecoveryDiagnostics $killedAt; Fail "$s is $($w.State) again after raval service stop: the restart Windows' recovery had queued started it" }
        }
    }
    Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Service Control Manager'; StartTime = $killedAt } -ErrorAction SilentlyContinue |
        Where-Object { $_.Message -match [regex]::Escape($dbService) } | Sort-Object TimeCreated |
        ForEach-Object { Write-Log "System $($_.TimeCreated.ToString('HH:mm:ss')) $($_.Id): $($_.Message)" }
    Write-Log "$dbService and $appService stayed stopped and held $([int]((Get-Date) - $killedAt).TotalSeconds) s after the crash"
    Invoke-Raval @('service', 'start') | Out-Null
    Assert-Services 'running'
    Assert-DbServiceCommand
    $deadline = (Get-Date).AddMinutes(2)
    while ((Get-Date) -lt $deadline) {
        try { if ((Invoke-WebRequest -Uri "https://$($HostName):$https/api/health" -SkipCertificateCheck -TimeoutSec 10 -UseBasicParsing).StatusCode -eq 200) { break } } catch { }
        Start-Sleep -Seconds 3
    }
    Assert-Health $https $http
    Assert-SignIn | Out-Null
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
    Assert-DbServiceCommand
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

    Write-Step 'a report as PDF, drawn by raval.exe (libHarfBuzzSharp.dll and the embedded Vazirmatn: no browser, no Office)'
    $pdfFile = Join-Path $Logs 'report.pdf'
    $pdfBody = @{ spec = @{ dataset = 'users'; measures = @(@{ agg = 'count' }) }; title = 'کاربران سامانه' } | ConvertTo-Json -Depth 5 -Compress
    try {
        Invoke-WebRequest -Uri "$($script:base)/api/reports/pdf" -Method POST -SkipCertificateCheck -WebSession $s -Headers @{ 'X-Raval-Request' = '1' } `
            -ContentType 'application/json; charset=utf-8' -Body ([Text.Encoding]::UTF8.GetBytes($pdfBody)) -TimeoutSec 60 -OutFile $pdfFile | Out-Null
    } catch {
        $details = if ($_.ErrorDetails) { $_.ErrorDetails.Message } else { '' }
        Show-Logs
        Fail "POST /api/reports/pdf failed: $($_.Exception.Message) $details"
    }
    $pdfBytes = [IO.File]::ReadAllBytes($pdfFile)
    if ($pdfBytes.Length -lt 1000 -or [Text.Encoding]::ASCII.GetString($pdfBytes, 0, 5) -ne '%PDF-') { Fail "POST /api/reports/pdf answered no PDF ($($pdfBytes.Length) bytes)" }
    Write-Log "report PDF: $([math]::Round($pdfBytes.Length / 1KB)) KB"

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

    # the demo package (docs/spec/DEMO.md §6): built on a temporary database of this PostgreSQL - the live database is
    # not opened - into the installer's folder, where the workflow's release step attaches it beside the installer
    Write-Step 'the demo package: raval demo-package, raval restore of it, a demo person signs in over HTTPS, the backup back'
    $demoPackage = Join-Path (Split-Path -Parent $Installer) "Raval-Demo-$(Get-RavalVersion).ravbak"
    if (Test-Path -LiteralPath $demoPackage) { Remove-Item -LiteralPath $demoPackage -Force }
    Invoke-Raval @('demo-package', '--out', $demoPackage) | Out-Null
    if (-not (Test-Path -LiteralPath $demoPackage)) { Fail "raval demo-package wrote no $demoPackage" }
    Write-Log "demo package: $demoPackage ($([math]::Round((Get-Item -LiteralPath $demoPackage).Length / 1MB, 1)) MB)"
    if (Get-ChildItem (Join-Path $DataDir 'tmp') -Directory -Filter 'demo-package-*' -ErrorAction SilentlyContinue) { Fail 'raval demo-package left its temporary folder in tmp' }
    if (-not (@(Invoke-Api GET '/api/workspaces' $null $s) | Where-Object { $_.key -eq 'smoke' })) { Fail 'raval demo-package changed the live database' }
    # the package was made with this installation's master key: raval restore takes it without --keep-key
    Invoke-Raval @('restore', $demoPackage, '--yes') | Out-Null
    Assert-Services 'running'
    Wait-Health $https
    $meta = Invoke-Api GET '/api/meta'
    if ($meta.org.name -ne 'بانک نمونه') { Fail "the restored demo names the organisation '$($meta.org.name)', expected بانک نمونه" }
    $demoAccounts = @((Invoke-Api GET '/api/auth/demo').accounts)
    if (-not ($demoAccounts | Where-Object { $_.username -eq 'dev.ghasemi' })) { Fail 'after the restore demo mode is off or lists no dev.ghasemi' }
    Write-Log "demo mode on: $($demoAccounts.Count) accounts to sign in with one click"
    $d = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    $r = Invoke-Api POST '/api/auth/login' @{ username = 'dev.ghasemi'; password = 'Raval-Demo-1405' } $d
    if ($r.status -ne 'ok') { Fail "dev.ghasemi's sign-in answered $($r | ConvertTo-Json -Compress)" }
    $me = Invoke-Api GET '/api/auth/me' $null $d
    if ($me.user.username -ne 'dev.ghasemi') { Fail "signed in as '$($me.user.username)', not dev.ghasemi" }
    $startable = @(Invoke-Api GET '/api/processes/startable' $null $d)
    if (-not ($startable | Where-Object { $_.key -eq 'leave-request' })) { Fail 'dev.ghasemi may not start the leave request' }
    Write-Log "signed in over HTTPS as dev.ghasemi with the demo password; $($startable.Count) processes to start"
    Save-Logs 'demo'
    # the smoke test's own installation back: the stages below sign in as its administrator and look for its workspace
    Invoke-Raval @('restore', $backup.FullName, '--yes') | Out-Null
    Assert-Services 'running'
    Wait-Health $https
    $s = Assert-SignIn
    if (-not (@(Invoke-Api GET '/api/workspaces' $null $s) | Where-Object { $_.key -eq 'smoke' })) { Fail 'the backup restored after the demo has no workspace smoke' }

    Write-Step 'the administrator moves HTTP to another port with raval setup'
    $httpMoved = Get-FreePort ($http + 1)
    Invoke-Raval @('setup', '--http-port', "$httpMoved") | Out-Null
    Assert-Services 'running'
    $http = [int](Get-Config).server.httpPort
    if ($http -ne $httpMoved) { Fail "raval setup --http-port $httpMoved left HTTP on $http" }
    if ((Get-Recorded 'HttpPort') -ne "$httpMoved") { Fail "raval setup did not record HTTP port $httpMoved for the installer's next run" }

    # ----- 2. upgrade in place ---------------------------------------------------------------------------------------
    # older versions registered RavalDB with pg_ctl (pg_ctl runservice): the upgrade must turn that service into
    # raval.exe db-service in place, keeping its account, start mode and recovery actions
    Write-Step '2. an installation as older versions left it: RavalDB registered by pg_ctl (pg_ctl runservice)'
    Assert-DbServiceCommand
    $pgCtl = Join-Path $installDir 'pgsql\bin\pg_ctl.exe'
    $legacy = "`"$pgCtl`" runservice -N `"$dbService`" -D `"$(Join-Path $DataDir 'db')`" -w -t 300"
    $changed = Invoke-CimMethod -InputObject (Get-CimInstance Win32_Service -Filter "Name='$dbService'") -MethodName Change -Arguments @{ PathName = $legacy }
    if ($changed.ReturnValue -ne 0) { Fail "Win32_Service.Change(PathName) of $dbService returned $($changed.ReturnValue)" }
    Invoke-Raval @('service', 'restart') | Out-Null
    $legacySvc = Get-CimInstance Win32_Service -Filter "Name='$dbService'"
    $legacyProc = Get-CimInstance Win32_Process -Filter "ProcessId=$([int]$legacySvc.ProcessId)"
    if ($legacySvc.State -ne 'Running' -or -not $legacyProc -or $legacyProc.Name -ne 'pg_ctl.exe') { Show-Logs; Fail "$dbService does not run pg_ctl: $($legacySvc.State), $($legacySvc.PathName)" }
    Write-Log "$dbService runs $($legacySvc.PathName) (process $($legacySvc.ProcessId))"

    Write-Step 'the same installer again (upgrade in place: no parameters, the installation keeps its values)'
    $before = Get-Config
    Invoke-Installer @()
    Assert-Services 'running'
    Assert-DbServiceCommand
    if (-not (Get-Content -LiteralPath (Join-Path $DataDir 'logs\setup.log') -ErrorAction SilentlyContinue | Select-String -SimpleMatch "$dbService ran pg_ctl")) {
        Fail "setup.log does not say that $dbService was changed from pg_ctl to raval.exe db-service"
    }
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

    # RavalDB stops with an error when PostgreSQL ends, so Windows' recovery actions (5 s, 15 s, then every minute)
    # start it again; Raval keeps running and reconnects. The server process alone (the way it crashes); then alone
    # while its checkpointer is suspended, the state in which a child that never ran kept every pg_ctl restart from
    # working (deterministic: the job must end it); then the whole tree children first, which may or may not leave such
    # a child; last, a stop before Windows' queued restart (60 s from the third failure on).
    Test-CrashRecovery 'the server process'
    Save-Logs 'recovery'
    Test-CrashRecovery 'the server process, while a child of it is suspended and never runs again' -FrozenChild
    Save-Logs 'recovery-frozen'
    Test-CrashRecovery 'the whole process tree, children first' -Tree
    Save-Logs 'recovery-tree'
    Test-StopHoldsQueuedRestart
    Save-Logs 'recovery-held'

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
    Assert-DbServiceCommand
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
# the last native program the test ran on purpose (taskkill of PostgreSQL's tree exits with 128 when a child had
# already ended), which GitHub's PowerShell wrapper passes on.
exit 0
