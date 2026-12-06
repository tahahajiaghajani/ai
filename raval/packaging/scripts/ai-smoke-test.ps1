# CI (windows-latest, PowerShell 7): Raval's local AI on a real installation. The laptop model pack (fetch-deps.ps1
# -Models laptop -ModelsOnly -Out <pack>) is a 'models' folder next to the installer, the way an administrator brings it
# on a USB drive; with -AirGapped all outbound traffic is blocked (Windows Firewall), as on a bank's network. Then:
#   1. silent installation into a program folder outside Program Files (-InstallDir, under the drive root where every
#      user may add files: setup must lock it) -> setup copies and verifies the models of the pack -> chat and
#      embedding models active
#   2. the assistant streams an answer (server-sent events) from the chat model: the Raval service starts the bundled
#      llama.cpp (llama-server.exe) on demand, under its virtual account, with the plan LaunchPlanner made for this machine
#   3. documents: a Persian text is indexed, its chunks embedded by the embedding model and found by vector search; a
#      question about it is answered from it (RAG, streamed)
#   4. uninstall with /PURGE=1
# The runtime's state (AI administration), the llama-server logs and the installation's logs are copied to -Logs.
param(
    [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][string]$ModelPack,
    [string]$HostName = 'raval.ci.local',
    [string]$DataDir = 'C:\RavalAiData',
    [string]$InstallDir = 'C:\RavalAi',
    [string]$Logs = (Join-Path $(if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { $env:TEMP }) 'raval-ai-logs'),
    [int]$WaitMinutes = 15,
    [switch]$AirGapped
)
. (Join-Path $PSScriptRoot 'common.ps1')
if ($PSVersionTable.PSVersion.Major -lt 7) { Fail 'ai-smoke-test.ps1 needs PowerShell 7 (pwsh)' }

New-Item -ItemType Directory -Force -Path $Logs | Out-Null
Set-LogFile (Join-Path $Logs 'ai-smoke-test.log')
$edition = Read-Json (Join-Path (Get-PackagingDir) 'edition.json')
$installDir = $InstallDir
$raval = Join-Path $installDir 'raval.exe'
$appService = [string]$edition.services.app.name
$dbService = [string]$edition.services.db.name
$adminUser = 'admin'
$adminPassword = 'Smoke-Test-2026!'
$script:base = ''
$script:session = $null
$savedProfiles = Get-NetFirewallProfile | Select-Object Name, Enabled, DefaultOutboundAction

# ----- helpers ---------------------------------------------------------------------------------------------------------

# a property of a JSON object, or $null (the scripts run under Set-StrictMode, where a missing property throws)
function Get-Prop($Object, [string]$Name) {
    if ($null -eq $Object) { return $null }
    $p = $Object.PSObject.Properties[$Name]
    if ($p) { return $p.Value }
    return $null
}

function Invoke-Api([string]$Method, [string]$Path, $Body = $null, [int]$TimeoutSec = 120, [switch]$Quiet) {
    $p = @{ Uri = "$($script:base)$Path"; Method = $Method; SkipCertificateCheck = $true; Headers = @{ 'X-Raval-Request' = '1' }; TimeoutSec = $TimeoutSec }
    if ($script:session) { $p.WebSession = $script:session }
    if ($null -ne $Body) { $p.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 8 -Compress)); $p.ContentType = 'application/json; charset=utf-8' }
    try { return Invoke-RestMethod @p }
    catch {
        if ($Quiet) { throw }
        $details = if ($_.ErrorDetails) { $_.ErrorDetails.Message } else { '' }
        Show-Diagnostics
        Fail "$Method $Path failed: $($_.Exception.Message) $details"
    }
}

# A streamed AI answer: the parsed server-sent events. 429 (busy) and 503 (unavailable) are refusals before the stream
# starts, which the web app shows as "try again"; they are retried until -Minutes have passed.
function Invoke-Sse([string]$Path, $Body, [int]$Minutes = $WaitMinutes) {
    $deadline = (Get-Date).AddMinutes($Minutes)
    while ($true) {
        $p = @{
            Uri = "$($script:base)$Path"; Method = 'POST'; SkipCertificateCheck = $true; WebSession = $script:session; TimeoutSec = 60 * $Minutes
            Headers = @{ 'X-Raval-Request' = '1'; Accept = 'text/event-stream' }
            Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 8 -Compress)); ContentType = 'application/json; charset=utf-8'
        }
        $t = [Diagnostics.Stopwatch]::StartNew()
        try {
            $r = Invoke-WebRequest @p
            $content = if ($r.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($r.Content) } else { [string]$r.Content }
            $events = @($content -split "`n" | Where-Object { $_.StartsWith('data: ') } | ForEach-Object { $_.Substring(6) | ConvertFrom-Json })
            Write-Log "$Path streamed $($events.Count) events in $([math]::Round($t.Elapsed.TotalSeconds, 1)) s"
            return ,$events
        }
        catch {
            $status = 0
            $response = Get-Prop $_.Exception 'Response'
            if ($response) { $status = [int]$response.StatusCode }
            $details = if ($_.ErrorDetails) { $_.ErrorDetails.Message } else { $_.Exception.Message }
            if (($status -eq 429 -or $status -eq 503) -and (Get-Date) -lt $deadline) {
                Write-Log "$Path answered $status, trying again in 10 s: $details"
                Start-Sleep -Seconds 10
                continue
            }
            Show-Diagnostics
            Fail "POST $Path failed: $status $details"
        }
    }
}

# Polls until $Probe returns something (not $null/$false); fails after -Minutes.
function Wait-For([string]$What, [scriptblock]$Probe, [int]$Minutes = $WaitMinutes, [int]$EverySeconds = 5) {
    $deadline = (Get-Date).AddMinutes($Minutes)
    $t = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        $v = & $Probe
        if ($v) { Write-Log "$What after $([math]::Round($t.Elapsed.TotalSeconds)) s"; return $v }
        if ((Get-Date) -gt $deadline) { Show-Diagnostics; Fail "$What did not happen within $Minutes minutes" }
        Start-Sleep -Seconds $EverySeconds
    }
}

# (a function's array output is unrolled: an empty result reaches the caller as $null, so callers wrap it in @())
function Get-Events($Events, [string]$Type) { return @($Events | Where-Object { (Get-Prop $_ 'type') -eq $Type }) }

# What the AI administration page shows (runtime roles, plans, models, queue), the llama-server output and the logs of
# the installation, copied to -Logs.
function Save-Diagnostics {
    if ($script:session -and $script:base) {
        foreach ($x in @(@('ai-overview', '/api/ai/admin/overview'), @('ai-models', '/api/ai/admin/models'), @('ai-queue', '/api/ai/admin/queue'))) {
            try { Invoke-Api GET $x[1] -Quiet -TimeoutSec 30 | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $Logs "$($x[0]).json") -Encoding UTF8 }
            catch { Write-Log "could not read $($x[1]): $($_.Exception.Message)" }
        }
        foreach ($role in @('chat', 'embed')) {
            try {
                $r = Invoke-Api GET "/api/ai/admin/runtime/$role/log?lines=400" -Quiet -TimeoutSec 30
                @(Get-Prop $r 'lines') | Set-Content -LiteralPath (Join-Path $Logs "llama-server-$role.log") -Encoding UTF8
            }
            catch { Write-Log "could not read the $role runtime log: $($_.Exception.Message)" }
        }
    }
    $dir = Join-Path $Logs 'data-logs'
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    foreach ($f in @(Get-ChildItem (Join-Path $DataDir 'logs') -File -ErrorAction SilentlyContinue) + @(Get-ChildItem (Join-Path $DataDir 'db\log') -File -ErrorAction SilentlyContinue)) {
        Copy-Item $f.FullName $dir -Force -ErrorAction SilentlyContinue
    }
}

function Show-Diagnostics {
    Save-Diagnostics
    Write-Log '----- diagnostics (last lines) -----'
    foreach ($f in @(Get-ChildItem $Logs -Filter 'llama-server-*.log' -File -ErrorAction SilentlyContinue) + @(Get-ChildItem (Join-Path $Logs 'data-logs') -Filter '*.log' -File -ErrorAction SilentlyContinue)) {
        Write-Log "== $($f.Name)"
        Get-Content $f.FullName -Tail 40 -ErrorAction SilentlyContinue | ForEach-Object { Write-Log "   $_" }
    }
    $overview = Join-Path $Logs 'ai-overview.json'
    if (Test-Path $overview) { Write-Log "== ai-overview.json"; Get-Content $overview -Raw | Write-Host }
}

# The program folder holds what the services run and is on the machine PATH: only Administrators, SYSTEM (and
# TrustedInstaller) may change it, even outside Program Files.
function Assert-ProgramFolderLocked {
    $acl = Get-Acl -LiteralPath $installDir
    $sid = [Security.Principal.SecurityIdentifier]
    $trusted = @('S-1-5-32-544', 'S-1-5-18', 'S-1-3-0', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
    # an owner may always change the permissions again: Administrators after the lock (or the installing administrator)
    $owner = $acl.GetOwner($sid).Value
    if ($trusted -notcontains $owner -and $owner -ne [Security.Principal.WindowsIdentity]::GetCurrent().User.Value) { Fail "$installDir is owned by $owner" }
    # write, append, delete, change permissions or owner (also as generic rights of inherited entries)
    $open = @($acl.GetAccessRules($true, $true, $sid) | Where-Object { $_.AccessControlType -eq 'Allow' -and (([int]$_.FileSystemRights) -band 0x500D0156) -and ($trusted -notcontains $_.IdentityReference.Value) } |
        ForEach-Object { "$($_.IdentityReference.Value) $($_.FileSystemRights)" })
    if ($open.Count -gt 0) { Fail "$installDir may be changed by: $($open -join '; ')" }
    $exe = Get-Acl -LiteralPath (Join-Path $installDir 'pgsql\bin\postgres.exe')
    $openExe = @($exe.GetAccessRules($true, $true, $sid) | Where-Object { $_.AccessControlType -eq 'Allow' -and (([int]$_.FileSystemRights) -band 0x500D0156) -and ($trusted -notcontains $_.IdentityReference.Value) })
    if ($openExe.Count -gt 0) { Fail "pgsql\bin\postgres.exe may be changed by: $(@($openExe | ForEach-Object { $_.IdentityReference.Value }) -join ', ')" }
    Write-Log "program folder $installDir (owner $owner, inherits: $(-not $acl.AreAccessRulesProtected)): $(@($acl.GetAccessRules($true, $true, $sid) | ForEach-Object { "$($_.IdentityReference.Value) $($_.FileSystemRights)" }) -join '; ')"
}

function Assert-Services([bool]$Present) {
    foreach ($s in @($dbService, $appService)) {
        $svc = Get-Service -Name $s -ErrorAction SilentlyContinue
        if (-not $Present) { if ($svc) { Fail "service $s still exists" }; continue }
        if (-not $svc -or $svc.Status -ne 'Running') { Show-Diagnostics; Fail "service $s is not running ($(if ($svc) { $svc.Status } else { 'missing' }))" }
    }
}

function Enter-AirGap {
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
    try { Invoke-WebRequest -Uri 'https://huggingface.co/' -TimeoutSec 15 | Out-Null } catch { $leaked = $false; Write-Log "outbound blocked as expected: $($_.Exception.Message)" }
    if ($leaked) { Fail 'outbound traffic still reaches the Internet: the air-gap test would prove nothing' }
}

function Exit-AirGap {
    foreach ($p in $savedProfiles) { Set-NetFirewallProfile -Name $p.Name -Enabled $p.Enabled -DefaultOutboundAction $p.DefaultOutboundAction -ErrorAction SilentlyContinue }
    Get-NetFirewallRule -DisplayName 'ci-allow-runner', 'ci-allow-dns', 'ci-allow-platform' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    Write-Log 'outbound traffic restored'
}

# ----- the test --------------------------------------------------------------------------------------------------------

$pack = (Resolve-Path $ModelPack).Path
$packModels = Join-Path $pack 'models'
$packManifest = Read-Json (Join-Path $packModels 'models.json')
$packEntries = @($packManifest.models)
if ($packEntries.Count -eq 0) { Fail "no models listed in $packModels\models.json" }
foreach ($m in $packEntries) { if (-not (Test-Path (Join-Path $packModels $m.file))) { Fail "the model pack lacks $($m.file)" } }
foreach ($role in @('chat', 'embed')) { if (-not ($packEntries | Where-Object { $_.role -eq $role })) { Fail "the model pack has no $role model" } }
# the installer finds the pack as an administrator lays it out: a 'models' folder beside Raval-Setup-*.exe
$setup = Join-Path $pack (Split-Path -Leaf $Installer)
Copy-Item -LiteralPath (Resolve-Path $Installer).Path -Destination $setup -Force

try {
    $hosts = "$env:SystemRoot\System32\drivers\etc\hosts"
    if (-not (Select-String -LiteralPath $hosts -Pattern ([regex]::Escape($HostName)) -Quiet)) {
        Add-Content -Path $hosts -Value "`r`n127.0.0.1 $HostName" -Encoding ASCII
    }
    if ($AirGapped) { Enter-AirGap }

    # ----- 1. installation with the model pack -------------------------------------------------------------------------
    $packSize = ($packEntries | ForEach-Object { [long]$_.sizeBytes } | Measure-Object -Sum).Sum
    Write-Step "1. silent installation into $DataDir with the model pack beside the installer ($(@($packEntries | ForEach-Object name) -join ', '); $([math]::Round($packSize / 1GB, 2)) GB)"
    $log = Join-Path $Logs 'install.log'
    $t = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process -FilePath $setup -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=`"$log`"", "/DIR=`"$installDir`"", "/DATADIR=`"$DataDir`"", "/HOST=$HostName") -Wait -PassThru
    Write-Log "installer exit code $($p.ExitCode) after $([math]::Round($t.Elapsed.TotalSeconds)) s"
    if ($p.ExitCode -ne 0) { Show-Diagnostics; Fail "the installer exited with code $($p.ExitCode)" }
    Assert-Services $true
    Assert-ProgramFolderLocked

    $models = Get-Content -LiteralPath (Join-Path $DataDir 'models\models.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($m in $packEntries) {
        $got = @($models.models | Where-Object { $_.file -eq $m.file })
        if ($got.Count -ne 1) { Fail "setup did not register $($m.file) in models\models.json" }
        if ((Get-FileHash -LiteralPath (Join-Path $DataDir "models\$($m.file)") -Algorithm SHA256).Hash.ToLowerInvariant() -ne $m.sha256) { Fail "models\$($m.file) differs from the pack" }
    }
    foreach ($role in @('chat', 'embed')) {
        $active = @($models.models | Where-Object { $_.role -eq $role -and $_.active })
        if ($active.Count -ne 1) { Fail "setup made $($active.Count) $role models active, expected 1" }
        Write-Log "active $role model: $($active[0].name) ($($active[0].file))"
    }
    Invoke-Native -File $raval -Arguments @('models', 'list', '--data-dir', $DataDir) | Out-Null

    $f = Join-Path $DataDir 'setup-url.txt'
    if (-not (Test-Path -LiteralPath $f)) { Show-Diagnostics; Fail "no setup-url.txt in $DataDir" }
    $url = [Uri]((Get-Content -LiteralPath $f -Raw).Trim())
    $token = $url.Query.TrimStart('?').Split('&') | Where-Object { $_ -like 'token=*' } | ForEach-Object { [Uri]::UnescapeDataString($_.Substring(6)) } | Select-Object -First 1
    if (-not $token) { Fail 'setup-url.txt has no token' }
    $script:base = $url.GetLeftPart([UriPartial]::Authority)
    $script:session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    $r = Invoke-Api POST '/api/setup/first-admin' @{ token = $token; username = $adminUser; displayName = 'مدیر سامانه'; password = $adminPassword; orgName = 'بانک آزمایشی' }
    if (-not (Get-Prop $r 'ok')) { Fail "first-admin answered $($r | ConvertTo-Json -Compress)" }
    $script:session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    $r = Invoke-Api POST '/api/auth/login' @{ username = $adminUser; password = $adminPassword }
    if ((Get-Prop $r 'status') -ne 'ok') { Fail "sign-in answered $($r | ConvertTo-Json -Compress)" }

    $overview = Invoke-Api GET '/api/ai/admin/overview'
    $hw = Get-Prop $overview 'profile'
    Write-Log "hardware profile $(Get-Prop $hw 'tier'): AI slots $(Get-Prop $hw 'aiSlots'), context $(Get-Prop $hw 'aiContext'), threads $(Get-Prop $hw 'aiThreads'), model tier $(Get-Prop $hw 'modelTier')"
    $builds = @(Get-Prop (Get-Prop $overview 'runtime') 'builds')
    Write-Log "llama.cpp builds: $(($builds | ConvertTo-Json -Compress -Depth 4))"
    $status = Invoke-Api GET '/api/ai/status'
    Write-Log "AI status: $($status | ConvertTo-Json -Compress -Depth 4)"
    if (-not (Get-Prop $status 'enabled')) { Show-Diagnostics; Fail 'AI is not enabled on a new installation with models' }

    # ----- 2. the assistant: a streamed answer from the chat model -----------------------------------------------------
    Write-Step '2. the assistant streams an answer from the local chat model (llama-server started on demand)'
    $events = Invoke-Sse '/api/ai/chat' @{ messages = @(@{ role = 'user'; content = 'سلام! در یک جملهٔ کوتاه بگو چه کمکی از تو برمی‌آید.' }); maxTokens = 64 }
    $errors = @(Get-Events $events 'error')
    if ($errors.Count -gt 0) { Show-Diagnostics; Fail "the assistant streamed an error: $($errors[0] | ConvertTo-Json -Compress -Depth 4)" }
    $deltas = @(Get-Events $events 'delta')
    $final = @(Get-Events $events 'final')
    $answer = (@($deltas | ForEach-Object { [string](Get-Prop $_ 'text') }) -join '').Trim()
    if ($final.Count -ne 1) { Show-Diagnostics; Fail "the assistant's stream ended without its final event ($($events.Count) events)" }
    if (-not $answer) { Show-Diagnostics; Fail 'the assistant streamed no text' }
    if ($answer -match '</?think>') { Show-Diagnostics; Fail "the visible answer shows the model's reasoning tags: $answer" }
    Write-Log "answer ($($deltas.Count) deltas, model $(Get-Prop $final[0] 'model'), $(Get-Prop $final[0] 'tokensOut') tokens, queue $(Get-Prop $final[0] 'queueMs') ms, $(Get-Prop $final[0] 'durationMs') ms): $answer"
    if ([int](Get-Prop $final[0] 'tokensOut') -le 0) { Fail 'the final event reports no generated tokens' }
    $chatRole = @(Get-Prop (Invoke-Api GET '/api/ai/admin/runtime') 'roles') | Where-Object { (Get-Prop $_ 'role') -eq 'chat' }
    Write-Log "chat runtime: state $(Get-Prop $chatRole 'state'), backend $(Get-Prop $chatRole 'backend'), threads $(Get-Prop $chatRole 'threads'), parallel $(Get-Prop $chatRole 'parallel') x ctx $(Get-Prop $chatRole 'contextPerSlot'), load $(Get-Prop $chatRole 'loadSeconds') s, ~$(Get-Prop $chatRole 'estimatedRamMb') MB"
    if ((Get-Prop $chatRole 'state') -ne 'ready') { Show-Diagnostics; Fail "the chat runtime is $(Get-Prop $chatRole 'state') after answering" }

    # ----- 3. documents: embeddings, vector search and an answer from the document ------------------------------------
    Write-Step '3. a Persian document is indexed and embedded, found by vector search and asked about (RAG)'
    # a new library keeps AI off until it is turned on (and its summaries need it)
    $ws = Invoke-Api POST '/api/workspaces' @{ key = 'aismoke'; name = 'آزمون هوش مصنوعی'; description = 'AI smoke test' }
    $lib = Invoke-Api POST '/api/libraries' @{ workspaceId = (Get-Prop $ws 'id'); key = 'policies'; name = 'آیین‌نامه‌ها'; description = 'AI smoke test'; settings = @{ aiEnabled = $true; autoSummary = $true } }
    $libId = [string](Get-Prop $lib 'id')
    $text = @(
        'آیین‌نامهٔ تسهیلات رفاهی کارکنان بانک',
        '',
        'مادهٔ ۱ - وام مسکن: سقف وام مسکن کارکنان دو میلیارد ریال است و بازپرداخت آن حداکثر شصت ماه طول می‌کشد. نرخ سود این وام چهار درصد است.',
        '',
        'مادهٔ ۲ - وام ازدواج: کارکنانی که ازدواج می‌کنند تا سیصد میلیون ریال وام ازدواج با بازپرداخت سی‌وشش ماهه می‌گیرند.',
        '',
        'مادهٔ ۳ - مرخصی: هر کارمند در سال سی روز مرخصی استحقاقی دارد و تا پانزده روز آن را می‌تواند به سال بعد منتقل کند.'
    ) -join "`r`n"
    $docFile = Join-Path $Logs 'staff-benefits.txt'
    [IO.File]::WriteAllText($docFile, $text, [Text.UTF8Encoding]::new($false))
    # (Invoke-RestMethod emits a JSON array as one object: assign first, then index)
    $up = Invoke-RestMethod -Uri "$($script:base)/api/documents/upload?libraryId=$libId&publish=true" -Method POST -Form @{ file = Get-Item -LiteralPath $docFile } `
        -WebSession $script:session -Headers @{ 'X-Raval-Request' = '1' } -SkipCertificateCheck -TimeoutSec 120
    $up = @($up)
    $docId = [string](Get-Prop $up[0] 'documentId')
    if (-not $docId) { Fail "the upload answered $($up | ConvertTo-Json -Compress -Depth 4)" }
    Write-Log "document $docId uploaded ($(Get-Prop $up[0] 'outcome'))"
    $doc = Wait-For 'the document indexed and all its chunks embedded' {
        $d = Invoke-Api GET "/api/documents/$docId"
        $v = Get-Prop $d 'version'
        $state = Get-Prop $d 'indexStatus'
        if ($state -eq 'failed') { Show-Diagnostics; Fail "indexing failed: $(Get-Prop $d 'indexError')" }
        if ($state -eq 'indexed' -and [int](Get-Prop $v 'chunks') -gt 0 -and [int](Get-Prop $v 'embedded') -eq [int](Get-Prop $v 'chunks')) { return $d }
        return $null
    }
    Write-Log "chunks $(Get-Prop (Get-Prop $doc 'version') 'chunks'), embedded $(Get-Prop (Get-Prop $doc 'version') 'embedded')"
    $rag = Invoke-Api GET '/api/rag/status'
    Write-Log "documents AI: $($rag | ConvertTo-Json -Compress)"
    if (-not (Get-Prop $rag 'embed') -or -not (Get-Prop $rag 'chat')) { Show-Diagnostics; Fail 'the documents module does not see the chat and embedding models' }

    $q = [Uri]::EscapeDataString('حداکثر مدت بازپرداخت وام خرید خانه')
    $search = Invoke-Api GET "/api/rag/search?q=$q&libraryIds=$libId&limit=5"
    $hits = @(Get-Prop $search 'results')
    Write-Log "search: vector $(Get-Prop $search 'vector'), $($hits.Count) passages; first: $(if ($hits.Count) { Get-Prop $hits[0] 'snippet' })"
    if (-not (Get-Prop $search 'vector')) { Show-Diagnostics; Fail 'the search did not use the embedding model (vector: false)' }
    if (-not ($hits | Where-Object { [string](Get-Prop $_ 'documentId') -eq $docId })) { Fail 'the search did not find the document' }

    $events = Invoke-Sse '/api/rag/ask' @{ question = 'سقف وام مسکن کارکنان چقدر است و بازپرداخت آن چند ماه است؟'; libraryIds = @($libId) }
    $errors = @(Get-Events $events 'error')
    if ($errors.Count -gt 0) { Show-Diagnostics; Fail "the answer from the documents streamed an error: $($errors[0] | ConvertTo-Json -Compress -Depth 4)" }
    $final = @(Get-Events $events 'final')
    if ($final.Count -ne 1) { Show-Diagnostics; Fail "the answer from the documents ended without its final event ($($events.Count) events)" }
    $mode = [string](Get-Prop $final[0] 'mode')
    $citations = @(Get-Prop $final[0] 'citations')
    Write-Log "answer from the documents (mode $mode, $($citations.Count) citations): $(Get-Prop $final[0] 'answer')"
    # "search" would mean the chat model was not used (the non-AI fallback); a small model may answer without a marker
    if ($mode -notin @('ai', 'not_found')) { Show-Diagnostics; Fail "the answer from the documents is mode '$mode', expected the chat model's answer" }
    if ($mode -eq 'ai' -and $citations.Count -eq 0) { Show-Diagnostics; Fail 'the answer from the documents points to no source' }
    if ($mode -eq 'ai' -and -not ($citations | Where-Object { [string](Get-Prop $_ 'documentId') -eq $docId })) { Fail 'the answer from the documents does not point to the document' }
    if ($citations.Count -gt 0) { Write-Log "citation: $(Get-Prop $citations[0] 'title')$(if (Get-Prop $citations[0] 'matched') { ' (matched by the server: the model wrote no marker)' })" }

    # the library summarises new documents: background AI work (lane ai, docs.summarize) after indexing
    $summary = Wait-For "the document's summary by the chat model (docs.summarize, background priority)" {
        $s = [string](Get-Prop (Invoke-Api GET "/api/documents/$docId") 'summary')
        if ($s) { return $s }
        return $null
    } -Minutes 6 -EverySeconds 10
    Write-Log "summary: $summary"
    if ($summary -match '</?think>') { Fail "the summary shows the model's reasoning tags: $summary" }
    Save-Diagnostics

    # ----- 4. uninstall, everything removed ----------------------------------------------------------------------------
    Write-Step '4. uninstall with /PURGE=1'
    $unins = Join-Path $installDir 'unins000.exe'
    $p = Start-Process -FilePath $unins -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=`"$(Join-Path $Logs 'uninstall.log')`"", '/PURGE=1') -Wait -PassThru
    $until = (Get-Date).AddMinutes(5)
    while ((Get-Date) -lt $until -and (Test-Path $unins)) { Start-Sleep -Seconds 2 }
    Write-Log "uninstaller exit code $($p.ExitCode)"
    Assert-Services $false
    if (Test-Path $DataDir) { Fail "/PURGE=1 left $DataDir" }
    if (Get-Process -Name 'llama-server' -ErrorAction SilentlyContinue) { Fail 'llama-server is still running after the uninstallation' }
    Write-Step 'AI smoke test passed'
}
finally {
    if ($AirGapped) { Exit-AirGap }
    Remove-Item -LiteralPath $setup -Force -ErrorAction SilentlyContinue
}
# every check above throws on failure; reaching here is success. Without this the step would report the exit code of
# the last native program the test ran (a check that expects a failure, for example), which GitHub's PowerShell wrapper
# passes on.
exit 0
