<#
.SYNOPSIS
    End-to-end smoke test of the capture client and the viewer page.

.DESCRIPTION
    Starts capture.exe, opens the viewer page it serves in headless Microsoft Edge and
    drives it through its controls over the DevTools protocol: tokens and origins, watching every
    screen over H.264, choosing which screens to watch, zooming, popping a screen out into its own
    window, starting, pausing, resuming and stopping a recording and downloading it, changing the
    frame rate and the bit rate, switching to JPEG pictures and back, the camera, choosing which
    audio devices are recorded, redactions drawn with the mouse and paused screens and devices,
    pausing, stopping and starting the stream, switching between separate screens and the whole
    desktop, the overview of several PCs, reconnecting, key frames asked for by a browser that
    loses video packets (--test-drop-video), VP8 for viewers (--video-mode vp8, beside
    an H.264 window, and a window made to say it cannot play H.264), a window's own picture with another window
    of the script's own in front of it (--window-source window), and capture --stop. Before that, a recording
    encrypted to a certificate made for the run, and capture --decrypt; and people with tokens of
    their own (--people), with what each may do and the event log naming them.

    Almost every check is made on numbers and states the pages report (frames shown, codec,
    recording state, ...). Only the privacy checks look at the picture: that a redacted area
    shows no more than its box.

    Needs a built solution (dotnet build), an interactive desktop session, Microsoft Edge and
    PowerShell 7.
    Exits with the number of failed checks.

.EXAMPLE
    dotnet build; ./tests/EndToEnd.ps1
#>
#Requires -Version 7
[CmdletBinding()]
param(
    [string]$Configuration = 'Debug',
    [int]$CapturePort = 8091,
    [int]$DebugPort = 9343,

    # The address the capture client listens on (--bind). Another of this PC's IPv4 addresses checks that
    # the WebRTC media go through that adapter, and that the page served at that address may connect.
    [string]$Bind = '127.0.0.1',

    # The H.264 encoder the capture client uses (--encoder): hardware checks this PC's own encoder end to end.
    [ValidateSet('auto', 'hardware', 'software')]
    [string]$Encoder = 'auto',

    # Keep the recordings and logs (in a folder under the temp directory) instead of deleting them.
    [switch]$KeepOutput,

    # This PC is meant to have everything the checks use (two screens, a camera, audio devices): a
    # check that would be skipped for want of one fails instead. For the development PC.
    [switch]$Require,

    # How long to wait, at most, for other programs to leave the PC under 60% busy before starting
    # (0: not at all). Checks that wait for something wait longer while the PC is busy, and each
    # failed check says how busy it was, whatever this is.
    [int]$MaxWaitMinutes = 10
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'TestCommon.ps1')
$captureExe = Get-CaptureExe $Configuration
$edgeExe = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $edgeExe) { throw 'Microsoft Edge was not found.' }

$work = New-WorkFolder 'capture-e2e'
$config = Join-Path $work 'capture.json'
$captureLog = Join-Path $work 'capture.log'
$peopleLog = Join-Path $work 'people.log'

# Viewers have to give this: a check below also makes sure that one without it is turned away.
$token = "end-to-end-$([guid]::NewGuid().ToString('N'))"

# The capture client serves the page itself, at the address of its WebSocket.
$captureHost = if ($Bind -eq '127.0.0.1') { 'localhost' } else { $Bind }
$captureUrl = "ws://${captureHost}:$CapturePort/"
$pageRoot = "http://${captureHost}:$CapturePort/"
$pageUrl = "$($pageRoot)?token=$token"

# What the viewer page reports, as JavaScript expressions.
$stats = 'captureViewer.stats'
$state = 'captureViewer.state'

$script:commandId = 0
$script:pages = @{}       # name -> DevTools socket of that page
$script:current = $null   # the socket Get-Js talks to

# Set by one section of checks and used by later ones.
$script:processes = @()     # every process started, ended at the end whatever happens
$script:capture = $null     # the capture client the viewer page talks to
$script:sources = @()       # the ids of its streams, one per screen
$script:first = $null       # the first of them, which most checks use
$script:hasAudio = $false   # whether the capture client has audio
$script:overviewTab = $null # the overview's tab, while it is open

# Attaches to the page whose address matches, under a name; it becomes the current page. The page is
# ready once its script has set up $global: captureViewer for the viewer, captureOverview for the overview.
function Connect-Page([string]$name, [string]$urlPattern, [int]$timeoutSeconds = 15, [string]$global = 'captureViewer') {
    $deadline = (Get-Date).AddSeconds($timeoutSeconds)
    $page = $null
    while (-not $page -and (Get-Date) -lt $deadline) {
        try {
            $page = @(Invoke-RestMethod "http://127.0.0.1:$DebugPort/json") | ForEach-Object { $_ } |
                Where-Object { $_.type -eq 'page' -and $_.url -like $urlPattern } | Select-Object -First 1
        }
        catch {
            # A busy Edge can drop a request to its DevTools endpoint; ask again.
        }
        if (-not $page) { Start-Sleep -Milliseconds 200 }
    }
    if (-not $page) { return $false }

    $socket = [System.Net.WebSockets.ClientWebSocket]::new()
    $socket.ConnectAsync([Uri]$page.webSocketDebuggerUrl, [Threading.CancellationToken]::None).Wait()
    $script:pages[$name] = $socket
    $script:current = $socket

    # The page can be found before its module script has run; every check reads $global.
    while ((Get-Js "typeof $global") -ne 'object' -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 100 }
    return (Get-Js "typeof $global") -eq 'object'
}

function Use-Page([string]$name) { $script:current = $script:pages[$name] }

function Invoke-DevTools([string]$method, [hashtable]$parameters = @{}) {
    $script:commandId++
    $id = $script:commandId
    $json = @{ id = $id; method = $method; params = $parameters } | ConvertTo-Json -Depth 8 -Compress
    Send-Text $script:current $json ([Threading.CancellationToken]::None)

    # Edge answers in milliseconds; a minute without an answer means it has hung, and the run would too.
    $buffer = [byte[]]::new(1MB)
    $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromMinutes(1))
    try {
        while ($true) {
            $stream = [IO.MemoryStream]::new()
            do {
                $result = $script:current.ReceiveAsync([ArraySegment[byte]]::new($buffer), $timeout.Token).GetAwaiter().GetResult()
                $stream.Write($buffer, 0, $result.Count)
            } while (-not $result.EndOfMessage)
            $message = [Text.Encoding]::UTF8.GetString($stream.ToArray()) | ConvertFrom-Json -Depth 32
            if ($message.id -eq $id) { return $message.result }
        }
    }
    catch [OperationCanceledException] {
        throw "Edge did not answer $method within a minute."
    }
    finally {
        $timeout.Dispose()
    }
}

# Evaluates JavaScript in the current page and returns its value.
function Get-Js([string]$expression) {
    $result = Invoke-DevTools 'Runtime.evaluate' @{ expression = $expression; returnByValue = $true; awaitPromise = $true; userGesture = $true }
    if ($result.exceptionDetails) { throw "JavaScript failed: $($result.exceptionDetails.exception.description)" }
    return $result.result.value
}

# Passes as soon as the JavaScript condition is true; fails if it is not within the timeout. An
# exception (say, a stream that has not appeared yet) counts as not true yet; the last one is reported.
# While the PC is busy (over 85% for the last 5 s) it waits on, up to three times the timeout.
function Assert-Eventually([string]$what, [string]$condition, [int]$timeoutSeconds = 15) {
    $started = Get-Date
    $deadline = $started.AddSeconds($timeoutSeconds)
    $patience = $started.AddSeconds(3 * $timeoutSeconds)
    $lastError = $null
    do {
        try {
            if ((Get-Js "Boolean($condition)") -eq $true) { Assert-That $what $true; return }
        }
        catch {
            if ($_.Exception.Message -notlike 'JavaScript failed*') { throw }
            $lastError = $_.Exception.Message
        }
        Start-Sleep -Milliseconds 250
    } while ((Get-Date) -lt $deadline -or ((Get-Date) -lt $patience -and (Get-Load 5) -ge 85))
    Assert-That $what $false "still false after $([math]::Round(((Get-Date) - $started).TotalSeconds)) s: $condition$(if ($lastError) { " ($lastError)" })"
}

function Write-Skipped([string]$what) {
    if ($Require) { Assert-That "not skipped, as -Require says: $what" $false }
    else { Write-Host "  (skipped: $what)" }
}

# Connects to the capture client as a plain WebSocket client (no Origin, unless one is given) and
# returns the first message it sends, and whether it closed the connection straight after.
function Get-Greeting([string]$url, [string]$origin) {
    $socket = $null
    try {
        $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(10))
        $socket = Connect-WebSocket $url $timeout.Token $origin
        $message = Receive-Message $socket $timeout.Token | ConvertFrom-Json
        [pscustomobject]@{ Message = $message; Closed = $null -eq (Receive-Message $socket $timeout.Token) }
    }
    catch {
        [pscustomobject]@{ Message = $null; Closed = $false; Error = $_.Exception.Message }
    }
    finally {
        if ($socket) { $socket.Dispose() }
    }
}

function Invoke-Click([string]$selector) { Get-Js "document.querySelector(`"$selector`").click()" | Out-Null }

function Set-Field([string]$id, [string]$value) {
    Get-Js "(() => { const field = document.getElementById('$id'); field.value = '$value'; field.dispatchEvent(new Event('change')); })()" | Out-Null
}

# Chooses an entry of a select element by its position, for values that are awkward to quote (camera ids).
function Select-Option([string]$id, [int]$index) {
    Get-Js "(() => { const field = document.getElementById('$id'); field.selectedIndex = $index; field.dispatchEvent(new Event('change')); })()" | Out-Null
}

# Ticks or unticks an audio device in the page's Audio devices list.
function Switch-AudioDevice([string]$id) {
    Get-Js "[...document.querySelectorAll('#audio-devices input')].find(box => box.dataset.device === '$id').click()" | Out-Null
}

# Where a part of a stream's picture is on the page, as fractions of the picture.
function Get-TilePoint([string]$id, [double]$fx, [double]$fy) {
    $point = Get-Js "(() => { const r = document.querySelector('.tile[data-source=`"$id`"] .tile-picture').getBoundingClientRect(); return [r.left + r.width * $fx, r.top + r.height * $fy].join(' '); })()"
    return [double[]]($point -split ' ')
}

function Invoke-Drag([double[]]$from, [double[]]$to) {
    Invoke-DevTools 'Input.dispatchMouseEvent' @{ type = 'mousePressed'; x = $from[0]; y = $from[1]; button = 'left'; buttons = 1; clickCount = 1 } | Out-Null
    for ($step = 1; $step -le 5; $step++) {
        $x = $from[0] + ($to[0] - $from[0]) * $step / 5
        $y = $from[1] + ($to[1] - $from[1]) * $step / 5
        Invoke-DevTools 'Input.dispatchMouseEvent' @{ type = 'mouseMoved'; x = $x; y = $y; button = 'left'; buttons = 1 } | Out-Null
    }
    Invoke-DevTools 'Input.dispatchMouseEvent' @{ type = 'mouseReleased'; x = $to[0]; y = $to[1]; button = 'left'; buttons = 0; clickCount = 1 } | Out-Null
}

# Each file's event log: written whole at each event, with the file's SHA-256 once it is finished.
function Read-EventLog([IO.FileInfo]$file) {
    $path = Join-Path $file.DirectoryName "$($file.BaseName).events.json"
    if (Test-Path $path) { Get-Content $path -Raw | ConvertFrom-Json } else { $null }
}

# The capture client the viewer pages talk to. The duration is a safety net: capture.exe ends by
# itself if this script dies without stopping it.
function Start-CaptureServer([string]$log) {
    Start-Capture @('--config', $config, '--bind', $Bind, '--port', $CapturePort, '--layout', 'separate', '--no-record', '--output-dir', '.', '--stats', '0', '--duration', '600', '--token', $token, '--encoder', $Encoder) $log
}

# Checks that options naming a screen, camera or audio device that is not there are refused.
function Test-MissingDevices {
    Write-Host 'Options that name a screen, camera or audio device that is not there'
    foreach ($option in @(@('--screens', '64'), @('--audio-device', 'NoDeviceIsCalledThis'), @('--camera', 'NoCameraIsCalledThis'))) {
        $log = Join-Path $work 'bad-option.log'
        $run = Start-Capture (@('--config', $config) + $option) $log -Wait
        $message = (Get-Content "$log.err" -Raw) -replace '\s+', ' '
        Assert-That "$($option -join ' ') is refused as a mistake in the options" ($run.ExitCode -eq 2 -and $message -match '--list-devices') "exit code $($run.ExitCode): $message"
    }

    # The same camera twice, or more cameras than there can be, whether this PC has them or not.
    foreach ($option in @(@('--camera', 'SameCamera', '--camera', 'samecamera'), @('--camera', '1', '--camera', '2', '--camera', '3', '--camera', '4', '--camera', '5'))) {
        $log = Join-Path $work 'bad-option.log'
        $run = Start-Capture (@('--config', $config, '--output-dir', $work) + $option) $log -Wait
        $message = (Get-Content "$log.err" -Raw) -replace '\s+', ' '
        Assert-That "$($option -join ' ') is refused as a mistake in the options" ($run.ExitCode -eq 2 -and $message -match 'twice|at most 4 times') "exit code $($run.ExitCode): $message"
    }
}

# Checks that --help and --list-devices print what they are for.
function Test-HelpAndDeviceList {
    Write-Host 'The help and the device list'
    foreach ($info in @(@{ Option = '--help'; Expect = @('Usage: capture') }, @{ Option = '--list-devices'; Expect = @('Screens \(--screens\):', 'Cameras \(--camera\):', 'Audio devices \(--audio-device\):', 'H\.264 encoders \(--encoder\):') })) {
        $out = Join-Path $work 'info.log'
        $run = Start-Capture @($info.Option) $out -Wait
        $text = Get-Content $out -Raw
        $missing = @($info.Expect | Where-Object { $text -notmatch $_ })
        Assert-That "capture $($info.Option) exits with 0 and prints what it is for" ($run.ExitCode -eq 0 -and $missing.Count -eq 0) "exit code $($run.ExitCode); missing: $($missing -join ', ')"
    }
}

# Checks a recording made without a server, in segments, with the tray icon, that stops by itself.
function Test-UnattendedRecording {
    Write-Host 'Recording on its own, with the tray icon, and stopping by itself'
    $unattended = Join-Path $work 'unattended'
    $unattendedLog = Join-Path $work 'unattended.log'
    $run = Start-Capture @('--config', $config, '--no-server', '--duration', '5', '--segment', '2', '--layout', 'desktop', '--output-dir', $unattended, '-o', 'short.mp4', '--stats', '1', '--encoder', $Encoder, '--tray') $unattendedLog -Wait
    $lines = @(Get-Content $unattendedLog)
    $files = @(Get-ChildItem $unattended -Filter 'short-*.mp4' -ErrorAction SilentlyContinue)
    $saved = @($lines | Select-String 'Saved .*short-\d+\.mp4')
    Assert-That 'it exits with 0 when its time is up' ($run.ExitCode -eq 0 -and ($lines | Select-String -SimpleMatch 'Stopped.')) "exit code $($run.ExitCode)"
    Assert-That 'every segment is saved, and says so' ($files.Count -ge 2 -and $saved.Count -eq $files.Count -and -not ($files | Where-Object Length -lt 10KB)) "files: $(($files | ForEach-Object { "$($_.Name) $($_.Length) bytes" }) -join ', '); 'Saved' lines: $($saved.Count)"
    $negative = @($lines | Select-String '(?<![\w.])-\d+(\.\d+)? (fps|kbit/s|samples/s)')
    Assert-That 'the status line shows its figures, and none of them negative' (($lines | Select-String ' fps( \(\d+% unchanged\))?, capture ') -and $negative.Count -eq 0) ($negative -join ' / ')
    Assert-That 'the tray icon is shown, saying what it is for' ([bool]($lines | Select-String -SimpleMatch 'The tray icon shows whether this PC is being recorded')) (@($lines | Select-String 'tray') -join ' / ')
}

# Checks --copy-to with a folder: each finished file and its event log are moved there, the copy
# matching the SHA-256 the event log recorded, nothing is left here, and the log says where they went.
function Test-CopyTo {
    Write-Host 'Moving finished recordings to another folder (--copy-to)'
    $recorded = Join-Path $work 'copy-source'
    $archive = Join-Path $work 'copy-archive'
    $copyLog = Join-Path $work 'copy.log'
    $run = Start-Capture @('--config', $config, '--no-server', '--no-tray', '--duration', '4', '--segment', '2', '--layout', 'desktop', '--output-dir', $recorded, '-o', 'moved.mp4', '--stats', '0', '--encoder', $Encoder, '--copy-to', $archive) $copyLog -Wait
    $left = @(Get-ChildItem $recorded -File -ErrorAction SilentlyContinue)
    $moved = @(Get-ChildItem $archive -Filter 'moved-*.mp4' -ErrorAction SilentlyContinue)
    $matching = @($moved | Where-Object {
        $eventLog = Join-Path $archive "$($_.BaseName).events.json"
        (Test-Path $eventLog) -and (Get-Content $eventLog -Raw | ConvertFrom-Json).sha256 -eq (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    })
    Assert-That 'every finished file and its event log are moved to the folder, matching the SHA-256 recorded, and none is left here' ($run.ExitCode -eq 0 -and $moved.Count -ge 2 -and $matching.Count -eq $moved.Count -and $left.Count -eq 0) "exit code $($run.ExitCode); moved: $(($moved | ForEach-Object Name) -join ', '); matching their event logs: $($matching.Count); left here: $(($left | ForEach-Object Name) -join ', ')"
    $said = @(Select-String -Path $copyLog -Pattern 'Moved moved-\d+\.mp4 ')
    Assert-That 'the log says where they go, and each one moved' ([bool](Select-String -Path $copyLog -SimpleMatch "moved to $archive (a folder)") -and $said.Count -eq $moved.Count) "'Moved' lines: $($said.Count)"
}

# Checks a recording encrypted to a certificate (--encrypt-to a .cer file): only encrypted files are
# saved, and capture --decrypt with the .pfx gives back a file Windows reads as a finished MP4. The
# certificate is made in memory, and its files go in the work folder, never in a certificate store.
function Test-EncryptedRecording {
    Write-Host 'Recording encrypted to a certificate, and decrypting it'
    $encrypted = Join-Path $work 'encrypted'
    $encryptedLog = Join-Path $work 'encrypted.log'
    $cer = Join-Path $work 'recordings.cer'
    $pfx = Join-Path $work 'recordings.pfx'
    $password = "end-to-end-$([guid]::NewGuid().ToString('N'))"
    $key = [Security.Cryptography.RSA]::Create(2048)
    try {
        $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=capture end-to-end', $key, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $certificate = $request.CreateSelfSigned([DateTimeOffset]::Now.AddDays(-1), [DateTimeOffset]::Now.AddDays(1))
        [IO.File]::WriteAllBytes($cer, $certificate.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
        [IO.File]::WriteAllBytes($pfx, $certificate.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pfx, $password))
        $certificate.Dispose()
    }
    finally { $key.Dispose() }

    $run = Start-Capture @('--config', $config, '--no-server', '--duration', '4', '--layout', 'desktop', '--output-dir', $encrypted, '-o', 'secret.mp4', '--stats', '0', '--encoder', $Encoder, '--encrypt-to', $cer) $encryptedLog -Wait
    $names = @(Get-ChildItem $encrypted -ErrorAction SilentlyContinue | ForEach-Object Name | Sort-Object)
    Assert-That 'it saves the recording and its event log encrypted, and nothing in the clear' ($run.ExitCode -eq 0 -and ($names -join ', ') -eq 'secret.events.json.enc, secret.mp4.enc') "exit code $($run.ExitCode); files: $($names -join ', ')"
    Assert-That 'it says who the recordings are encrypted to' ([bool](Select-String -Path $encryptedLog -SimpleMatch 'encrypted to CN=capture end-to-end'))

    $decrypted = Join-Path $work 'decrypted'
    $decryptLog = Join-Path $work 'decrypt.log'
    $decrypt = Start-Capture @('--decrypt', (Join-Path $encrypted 'secret.mp4.enc'), (Join-Path $encrypted 'secret.events.json.enc'), '--cert', $pfx, '--cert-password', $password, '--output-dir', $decrypted) $decryptLog -Wait
    $mp4 = Join-Path $decrypted 'secret.mp4'
    $eventLog = Join-Path $decrypted 'secret.events.json'
    $header = if (Test-Path $mp4) { [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($mp4), 4, 4) } else { '' }
    $sha256 = if (Test-Path $eventLog) { (Get-Content $eventLog -Raw | ConvertFrom-Json).sha256 } else { $null }
    $expected = (Get-FileHash (Join-Path $encrypted 'secret.mp4.enc') -Algorithm SHA256).Hash.ToLowerInvariant()
    Assert-That 'capture --decrypt with the .pfx gives back the MP4 and its event log, which has the SHA-256 of the encrypted file' ($decrypt.ExitCode -eq 0 -and $header -eq 'ftyp' -and $sha256 -eq $expected) "exit code $($decrypt.ExitCode): $(Get-Content "$decryptLog.err" -Raw); header '$header'; sha256 $sha256, file $expected"

    # Windows shows a length only for a fragmented MP4 that was finished (its length written into its header).
    $shell = New-Object -ComObject Shell.Application
    $length = $shell.Namespace($decrypted)?.ParseName('secret.mp4')?.ExtendedProperty('System.Media.Duration')
    Assert-That 'and Windows reads it as a finished video of about the length recorded' ($length -gt 2e7 -and $length -lt 6e7) "length $length (100 ns units)"
}

# Checks people with tokens of their own (--people), on a capture client of its own on the next
# port, recording, with a people file in the work folder: capture --new-token makes each token
# and the line for the file; a person whose role is view is told who they are and may watch, not
# control, over the WebSocket or POST /control; and the event log names the person whose role is
# control as the one who paused (over the WebSocket) and put a marker in (over POST /control).
function Test-People {
    Write-Host 'People with tokens of their own'
    $tokens = @{}
    $entries = @()
    $hashes = @()
    foreach ($person in @(@{ Name = 'Alice Example'; Role = 'control' }, @{ Name = 'Training room'; Role = 'view' })) {
        $out = Join-Path $work 'new-token.log'
        $run = Start-Capture @('--new-token') $out -Wait
        $text = Get-Content $out -Raw
        $token = if ($text -match '(?m)^  ([A-Za-z0-9_-]+)\r?$') { $Matches[1] } else { '' }
        $line = if ($text -match '(?m)^  (\{.*\})\r?$') { $Matches[1] } else { '' }
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($token))).ToLowerInvariant()
        Assert-That "capture --new-token prints a token for $($person.Name), and the line for the people file with its SHA-256" ($run.ExitCode -eq 0 -and $token.Length -ge 20 -and $line.Contains($hash)) "exit code $($run.ExitCode): $text"
        $tokens[$person.Name] = $token
        $hashes += $hash
        $entries += $line.Replace('<their name>', $person.Name).Replace('"role": "view"', "`"role`": `"$($person.Role)`"")
    }

    $peopleFile = Join-Path $work 'people.json'
    Set-Content -Path $peopleFile -Value "{ `"people`": [ $($entries -join ', ') ] }"
    $port = $CapturePort + 1
    $folder = Join-Path $work 'people'
    $process = Start-Capture @('--config', $config, '--port', $port, '--people', $peopleFile, '--layout', 'desktop', '--output-dir', $folder, '-o', 'people.mp4', '--stats', '0', '--duration', '120', '--encoder', $Encoder) $peopleLog
    $script:processes += $process
    Wait-Port $port $process
    $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(30))
    $pause = '{"type":"command","target":"recording","action":"pause","reason":"pci","id":1}'
    try {
        $room = Connect-WebSocket "ws://127.0.0.1:$port/?token=$($tokens['Training room'])" $timeout.Token
        $state = Receive-Message $room $timeout.Token | ConvertFrom-Json
        Assert-That 'the state tells a person whose role is view their name and role, and that they may not control' ($state.you.name -eq 'Training room' -and $state.you.role -eq 'view' -and $state.remoteControl -eq $false) "you: $($state.you | ConvertTo-Json -Compress); remoteControl $($state.remoteControl)"
        Send-Text $room $pause $timeout.Token
        do { $message = Receive-Message $room $timeout.Token | ConvertFrom-Json } while ($message.type -ne 'error')
        Assert-That 'their pause over the WebSocket is refused, naming them' ($message.message -like 'Training room may watch*') $message.message
        $room.Dispose()
        $posted = Invoke-WebRequest -Method Post -Uri "http://127.0.0.1:$port/control?token=$($tokens['Training room'])" -Body $pause -ContentType 'application/json' -SkipHttpErrorCheck
        Assert-That 'and so is their POST /control' ($posted.StatusCode -eq 403) "status $($posted.StatusCode): $($posted.Content)"

        $alice = Connect-WebSocket "ws://127.0.0.1:$port/?token=$($tokens['Alice Example'])" $timeout.Token
        $state = Receive-Message $alice $timeout.Token | ConvertFrom-Json
        Assert-That 'the state tells a person whose role is control their name and role' ($state.you.name -eq 'Alice Example' -and $state.you.role -eq 'control' -and $state.remoteControl -eq $true) "you: $($state.you | ConvertTo-Json -Compress)"
        Send-Text $alice $pause $timeout.Token
        do { $message = Receive-Message $alice $timeout.Token | ConvertFrom-Json } while (-not ($message.type -eq 'state' -and $message.recording.state -eq 'paused') -and $message.type -ne 'error')
        Assert-That 'their pause over the WebSocket is carried out' ($message.type -eq 'state') $message.message
        $alice.Dispose()
        $mark = '{"type":"command","target":"recording","action":"mark","label":"people check"}'
        $posted = Invoke-WebRequest -Method Post -Uri "http://127.0.0.1:$port/control?token=$($tokens['Alice Example'])" -Body $mark -ContentType 'application/json' -SkipHttpErrorCheck
        Assert-That 'and so is their marker over POST /control' ($posted.StatusCode -eq 204) "status $($posted.StatusCode): $($posted.Content)"
    }
    finally {
        $timeout.Dispose()
        Start-Capture @('--stop', '--port', $port) -Wait | Out-Null
        $process.WaitForExit(15000) | Out-Null
    }

    $eventLog = Get-ChildItem $folder -Filter '*.events.json' -ErrorAction SilentlyContinue | Select-Object -First 1
    $events = if ($eventLog) { @((Get-Content $eventLog.FullName -Raw | ConvertFrom-Json).events) } else { @() }
    $paused = $events | Where-Object type -eq 'pause' | Select-Object -First 1
    $marker = $events | Where-Object type -eq 'marker' | Select-Object -First 1
    Assert-That 'the event log names Alice Example as the one who paused and the one who put a marker in' ($paused.person -eq 'Alice Example' -and $paused.from -like 'Alice Example (a viewer at *' -and $marker.person -eq 'Alice Example' -and $marker.from -like 'Alice Example (an HTTP client at *') "pause from '$($paused.from)', marker from '$($marker.from)'"
    $lines = @(Get-Content $peopleLog)
    Assert-That 'the log says how many people may connect, never their hashes, and who connected' (($lines | Select-String -SimpleMatch '2 people may watch or control this capture client') -and ($lines | Select-String -SimpleMatch 'Alice Example connected from') -and -not ($lines | Select-String -SimpleMatch $hashes[0])) (@($lines | Select-String 'people|connected') -join ' / ')
}

# Starts the capture client and Edge, and attaches to the viewer page as 'main'.
function Start-Viewer {
    Write-Host "Starting the capture client and Edge (output in $work)"
    $script:capture = Start-CaptureServer $captureLog
    $script:processes += $script:capture
    Wait-Port $CapturePort $script:capture -address $Bind

    $edge = Start-Process -FilePath $edgeExe -PassThru -ArgumentList @(
        '--headless=new', "--remote-debugging-port=$DebugPort", "--user-data-dir=`"$(Join-Path $work 'edge-profile')`"",
        '--autoplay-policy=no-user-gesture-required', '--no-first-run', '--window-size=1500,1000', $pageUrl)
    $script:processes += $edge
    Wait-Port $DebugPort $null
    if (-not (Connect-Page 'main' "$($pageRoot)?token=*")) { throw 'The viewer page did not open in Edge.' }
}

# Checks that every screen plays as a stream of its own over WebRTC, and the sound arrives.
function Test-WebRtcStreams {
    Write-Host 'H.264 over WebRTC, one stream per screen'
    Assert-Eventually 'the page receives the capture state' "$state !== null && $state.sources.length > 0"
    $script:sources = @(Get-Js "$state.sources.map(s => s.id)")
    $script:first = $script:sources[0]
    Add-Type -AssemblyName System.Windows.Forms
    $screenCount = [System.Windows.Forms.Screen]::AllScreens.Count
    Assert-That 'there is one stream per screen' ((Get-Js "$state.layout") -eq 'separate' -and $script:sources.Count -eq $screenCount) "layout $(Get-Js "$state.layout"), $screenCount screens, streams $($script:sources -join ', ')"
    $script:capture.Refresh()
    Assert-That 'the capture client runs above normal priority, so that busy programs cannot starve it' ($script:capture.PriorityClass -eq 'AboveNormal') "priority $($script:capture.PriorityClass)"
    Assert-Eventually 'every screen has a tile' "${stats}?.tiles?.length === $($script:sources.Count)"
    foreach ($id in $script:sources) {
        Assert-Eventually "$id is playing" "${stats}?.sources?.['$id']?.framesDecoded > 20" 30
    }
    Assert-That 'the video codec is H.264' ((Get-Js "$stats.video.codec") -like 'H.264*')
    $script:hasAudio = (Get-Js "$state.audio.enabled") -eq $true
    if ($script:hasAudio) {
        Assert-Eventually 'audio packets arrive' "${stats}?.audio?.packetsReceived > 50"
        Assert-That 'the audio codec is Opus, at 48 kHz' ((Get-Js "$stats.audio.codec") -eq 'Opus, 48 kHz') (Get-Js "$stats.audio.codec")
    }
    else {
        Write-Skipped 'the audio checks: the capture client has no audio'
    }
}

# Checks who is turned away and why: no token or the wrong one, another origin, viewers that vanish,
# and what is served besides the page.
function Test-Refusals {
    Write-Host 'Clients without the token'
    foreach ($client in @(@{ What = 'a client without the token'; Url = $captureUrl }, @{ What = 'a client with the wrong token'; Url = "$($captureUrl)?token=not-the-token" })) {
        $greeting = Get-Greeting $client.Url
        $told = $greeting.Message.type -eq 'error' -and $greeting.Message.code -eq 'refused' -and $greeting.Message.message -match 'token'
        Assert-That "$($client.What) is told why and turned away" ($told -and $greeting.Closed) "got $($greeting.Message | ConvertTo-Json -Compress), closed: $($greeting.Closed) $($greeting.Error)"
    }
    Assert-That 'a client with the token is let in' ((Get-Greeting "$($captureUrl)?token=$token").Message.type -eq 'state')

    # A viewer that vanishes without closing (a crashed browser, a pulled cable) has to be let go,
    # or it keeps its place among the clients, and its streams captured, for ever.
    for ($i = 0; $i -lt 5; $i++) {
        $vanishing = Connect-WebSocket "$($captureUrl)?token=$token" ([Threading.CancellationToken]::None)
        $vanishing.Abort()
        $vanishing.Dispose()
    }
    $deadline = (Get-Date).AddSeconds(10)
    do {
        Start-Sleep -Milliseconds 500
        $clients = (Get-Greeting "$($captureUrl)?token=$token").Message.streaming.clients
    } while ($clients -ne 2 -and (Get-Date) -lt $deadline)
    Assert-That 'viewers that vanish without closing are let go' ($clients -eq 2) "$clients clients counted; the page and this check make 2"

    $headers = (Invoke-WebRequest $pageRoot -UseBasicParsing).Headers
    Assert-That 'the viewer page may not be put in another site''s frame' ("$($headers['Content-Security-Policy'])" -eq "frame-ancestors 'none'" -and "$($headers['X-Frame-Options'])" -eq 'DENY') "CSP: $($headers['Content-Security-Policy']), X-Frame-Options: $($headers['X-Frame-Options'])"
    $missing = Invoke-WebRequest "$($pageRoot)capture.json" -UseBasicParsing -SkipHttpErrorCheck
    Assert-That 'and nothing but the page is served' ($missing.StatusCode -eq 404) "capture.json: $($missing.StatusCode)"

    # A page from elsewhere on this PC (Edge's blank page here) may not connect.
    $greeting = Get-Greeting $captureUrl -origin "http://localhost:$DebugPort"
    Assert-That 'a page from another origin is turned away' ($null -eq $greeting.Message -and $greeting.Error) "got $($greeting.Message | ConvertTo-Json -Compress)"

    # The viewer page, in a tab of its own, with the wrong token.
    $refusedUrl = "$($pageRoot)?refused&token=not-the-token"
    $tab = Invoke-RestMethod -Method Put "http://127.0.0.1:$DebugPort/json/new?$([Uri]::EscapeDataString($refusedUrl))"
    if (Connect-Page 'refused' "$($pageRoot)?refused*") {
        Assert-Eventually 'the viewer page says why it was turned away' "document.getElementById('status').textContent.includes('refused the connection') && document.getElementById('status').textContent.includes('token')"
        Start-Sleep -Seconds 3
        Assert-That 'and does not keep trying' ((Get-Js "document.getElementById('connect').textContent") -eq 'Connect') "the button says $(Get-Js "document.getElementById('connect').textContent")"

        # The page notices errors nothing handled (the check at the end relies on it).
        Get-Js "setTimeout(() => { throw new Error('a deliberate error'); }); Promise.reject(new Error('a deliberate rejection')); true" | Out-Null
        Assert-Eventually 'an error nothing handled is caught and shown in the log' "captureViewer.errors.length === 2 && document.getElementById('log').textContent.includes('Page error: a deliberate error')" 5
    }
    else {
        Assert-That 'the viewer page opens in a tab of its own' $false
    }
    Invoke-RestMethod "http://127.0.0.1:$DebugPort/json/close/$($tab.id)" | Out-Null
    Use-Page 'main'
}

# Checks that the page replaces a broken WebRTC session with a new one, and says so.
function Test-WebRtcRecovery {
    Write-Host 'WebRTC recovery'
    Assert-Eventually 'the WebRTC session has a number' "${stats}?.webrtcSession > 0"
    $broken = [int](Get-Js "$stats.webrtcSession")
    Get-Js 'captureViewer.breakWebrtc()' | Out-Null
    Assert-That 'the page says the stream stopped and is coming back' ((Get-Js "document.getElementById('status').dataset.state === 'error' && document.getElementById('status').textContent.includes('Trying again')") -eq $true) (Get-Js "document.getElementById('status').textContent")
    Assert-Eventually 'a new WebRTC session replaces the broken one' "${stats}?.webrtcSession > $broken && $stats.state === 'connected'" 30
    Assert-Eventually 'every screen plays again' "$stats.tiles.length === $($script:sources.Count) && $stats.tiles.every(id => $stats.sources[id]?.framesPerSecond > 5)" 30
    Assert-That 'the status line says live again' ((Get-Js "document.getElementById('status').dataset.state") -eq 'live') (Get-Js "document.getElementById('status').textContent")
}

# Checks the windows that show JPEG pictures, by choice or when WebRTC fails, beside one that stays H.264.
function Test-JpegViewers {
    Write-Host 'A viewer that cannot use WebRTC'
    # One window asks for JPEG pictures itself; another finds WebRTC failing and falls back. The main
    # window, and the capture client's method, stay H.264.
    foreach ($case in @(@{ Name = 'jpeg-by-choice'; Query = 'video=jpeg' }, @{ Name = 'jpeg-by-fallback'; Query = 'fallback' })) {
        $tab = Invoke-RestMethod -Method Put "http://127.0.0.1:$DebugPort/json/new?$([Uri]::EscapeDataString("$($pageRoot)?$($case.Query)&token=$token"))"
        if (-not (Connect-Page $case.Name "$($pageRoot)?$($case.Query)*")) {
            Assert-That "the $($case.Name) window opens" $false
            continue
        }

        if ($case.Name -eq 'jpeg-by-fallback') {
            Assert-Eventually 'a window that has not chosen gets H.264' "${stats}?.mode === 'h264' && $stats.webrtcSession > 0" 20
            for ($i = 0; $i -lt 3; $i++) { Get-Js 'captureViewer.breakWebrtc()' | Out-Null }
            Assert-Eventually 'after three WebRTC failures in a row it shows JPEG pictures instead, and says why' "${stats}?.mode === 'jpeg' && document.getElementById('log').textContent.includes('Showing JPEG pictures in this window instead')" 10
        }

        Assert-Eventually "the $($case.Name) window shows JPEG pictures of every screen" "${stats}?.mode === 'jpeg' && $stats.tiles.length > 0 && $stats.tiles.every(id => $stats.sources[id]?.codec === 'JPEG' && $stats.sources[id].framesDecoded > 1)" 20

        Invoke-Click '#connect' # Disconnect, as a person would before closing the window
        $script:pages[$case.Name].Dispose()
        $script:pages.Remove($case.Name)
        Invoke-RestMethod "http://127.0.0.1:$DebugPort/json/close/$($tab.id)" | Out-Null
    }
    Use-Page 'main'
    Assert-Eventually 'the windows that closed are let go' "$state.streaming.clients === 1" 15
    Assert-That 'the other window, and the capture client, stay with H.264' ((Get-Js "$state.video.mode === 'h264' && $stats.mode === 'h264' && $stats.tiles.every(id => $stats.sources[id]?.codec?.startsWith('H.264'))") -eq $true) (Get-Js "JSON.stringify({ server: $state.video.mode, page: $stats.mode })")
}

# Checks that a screen unticked is no longer shown or captured, and ticked again plays again.
function Test-ChoosingScreens {
    $first = $script:first
    if ($script:sources.Count -ge 2) {
        $second = $script:sources[1]
        Write-Host 'Choosing screens'
        Invoke-Click "#screens input[data-source='$second']"
        Assert-Eventually "$second is no longer shown" "!$stats.tiles.includes('$second')" 5
        Assert-Eventually "the capture client stops capturing $second" "$state.sources.find(s => s.id === '$second').capturing === false && $state.sources.find(s => s.id === '$second').viewers === 0" 10
        Assert-That "$first keeps playing" ((Get-Js "$state.sources.find(s => s.id === '$first').viewers") -eq 1)
        Invoke-Click "#screens input[data-source='$second']"
        Assert-Eventually "$second is shown and playing again" "$stats.tiles.includes('$second') && $stats.sources['$second']?.framesPerSecond > 5" 15
    }
    else {
        Write-Skipped 'choosing screens needs two screens'
    }
}

# Checks zooming into a tile with the mouse wheel, and back out with a double-click.
function Test-Zoom {
    $first = $script:first
    Write-Host 'Zoom'
    $zoomIn = "(() => { const view = document.querySelector('.tile[data-source=`"$first`"] .tile-view'); const r = view.getBoundingClientRect(); " +
              "view.dispatchEvent(new WheelEvent('wheel', { deltaY: -600, clientX: r.left + r.width * 0.25, clientY: r.top + r.height * 0.25, bubbles: true, cancelable: true })); " +
              "return document.querySelector('.tile[data-source=`"$first`"] .tile-zoom').textContent; })()"
    $zoomed = Get-Js $zoomIn
    Assert-That 'the mouse wheel zooms in' ([int]($zoomed -replace '%', '') -gt 100) "zoom shows $zoomed"
    Assert-That 'the picture is scaled' ((Get-Js "getComputedStyle(document.querySelector('.tile[data-source=`"$first`"] video')).transform") -ne 'none')
    Get-Js "document.querySelector('.tile[data-source=`"$first`"] .tile-view').dispatchEvent(new MouseEvent('dblclick', { bubbles: true }))" | Out-Null
    Assert-That 'double-click resets the zoom' ((Get-Js "document.querySelector('.tile[data-source=`"$first`"] .tile-zoom').textContent") -eq '100%')
}

# Checks a redaction drawn on a screen with the mouse: where it is, that the video hides it, moving
# and removing it.
function Test-Redactions {
    $first = $script:first
    Write-Host 'Privacy: redactions and pausing on their own'
    $tile = ".tile[data-source=`"$first`"]"
    $source = "$state.sources.find(s => s.id === '$first')"
    $redaction = "$state.privacy.redactions.find(r => !r.fixed)"

    Set-Field 'redact-kind' 'pci'
    Invoke-Click '#redact-draw'
    Invoke-Drag (Get-TilePoint $first 0.2 0.2) (Get-TilePoint $first 0.5 0.45)
    Assert-That 'dragging over a screen draws a box, not yet sent' ((Get-Js "!!document.querySelector('$tile .redaction[data-draft=`"true`"]') && $state.privacy.redactions.length === 0") -eq $true)
    Invoke-Click ".tile[data-source='$first'] .redaction-apply"
    Assert-Eventually 'Redact sends it: a PCI redaction, which mutes the sound' "$state.privacy.redactions.length === 1 && $redaction.kind === 'pci' && $state.privacy.audio === 'mute'"
    $placed = "Math.abs($redaction.left - ($source.left + $source.width * 0.2)) < $source.width * 0.03 && Math.abs($redaction.width - $source.width * 0.3) < $source.width * 0.03"
    Assert-That 'where it was drawn, in desktop pixels' ((Get-Js $placed) -eq $true) (Get-Js "JSON.stringify($redaction)")
    # A tenth of the way into the box, above "REDACTED": black in the video itself.
    $inBox = "(() => { const v = document.querySelector('$tile video'); const s = $source, r = $redaction; const c = document.createElement('canvas'); c.width = v.videoWidth; c.height = v.videoHeight; " +
             "const g = c.getContext('2d'); g.drawImage(v, 0, 0); const x = (r.left + r.width * 0.1 - s.left) / s.width * c.width, y = (r.top + r.height * 0.1 - s.top) / s.height * c.height; " +
             "const d = g.getImageData(Math.round(x), Math.round(y), 1, 1).data; return d[0] + d[1] + d[2]; })()"
    Assert-Eventually 'the video shows the area hidden' "$inBox < 60" 10

    $before = [int](Get-Js "$redaction.left")
    Invoke-Drag (Get-TilePoint $first 0.25 0.25) (Get-TilePoint $first 0.3 0.25)
    Assert-Eventually 'dragging it moves it' "$redaction.left > $before + $source.width * 0.03"
    Invoke-Click ".tile[data-source='$first'] .redaction[data-selected='true'] .redaction-remove"
    Assert-Eventually 'its bin removes it, and the sound is back' "$state.privacy.redactions.length === 0 && $state.privacy.audio === 'none'"
    Invoke-Click '#redact-draw'
    Assert-That 'Done redacting stops drawing' ((Get-Js "document.getElementById('redact-draw').getAttribute('aria-pressed')") -eq 'false')
}

# Checks redactions with screens side by side: a box follows the pointer from one tile onto the
# other and back, and one drawn across both covers both.
function Test-RedactionsAcrossScreens {
    if ($script:sources.Count -lt 2) {
        Write-Skipped 'dragging a redaction from one screen to another needs two screens'
        return
    }

    $redaction = "$state.privacy.redactions.find(r => !r.fixed)"
    $order = (Get-Js "$state.sources.filter(s => s.kind !== 'camera').sort((a, b) => a.left - b.left).map(s => s.id).join(' ')") -split ' '
    $leftId = $order[0]
    $rightId = $order[1]
    $leftSource = "$state.sources.find(s => s.id === '$leftId')"
    $rightSource = "$state.sources.find(s => s.id === '$rightId')"
    Set-Field 'redact-kind' 'display'
    Invoke-Click '#redact-draw'
    Invoke-Drag (Get-TilePoint $leftId 0.6 0.3) (Get-TilePoint $leftId 0.9 0.5)
    Invoke-Click ".tile[data-source='$leftId'] .redaction-apply"
    Assert-Eventually "a box drawn on $leftId" "$state.privacy.redactions.length === 1"
    Invoke-Click '#redact-draw' # done drawing: dragging a box moves it
    Invoke-Drag (Get-TilePoint $leftId 0.75 0.4) (Get-TilePoint $rightId 0.3 0.4)
    Assert-Eventually "dragged onto $rightId, it is there whole" "$redaction.left >= $rightSource.left && $redaction.left + $redaction.width <= $rightSource.left + $rightSource.width" 10
    $grab = Get-Js "(() => { const r = $redaction, s = $rightSource; return [(r.left - s.left + r.width / 2) / s.width, (r.top - s.top + r.height / 2) / s.height].join(' '); })()"
    $at = [double[]]($grab -split ' ')
    Invoke-Drag (Get-TilePoint $rightId $at[0] $at[1]) (Get-TilePoint $leftId 0.3 0.4)
    Assert-Eventually "and dragged back onto $leftId, it is there whole" "$redaction.left >= $leftSource.left && $redaction.left + $redaction.width <= $leftSource.left + $leftSource.width" 10
    Invoke-Click '#redactions-clear'
    Assert-Eventually 'Remove all removes it' "$state.privacy.redactions.length === 0"
    Invoke-Click '#redact-draw'
    Invoke-Drag (Get-TilePoint $leftId 0.8 0.6) (Get-TilePoint $rightId 0.2 0.7)
    Invoke-Click ".tile[data-source='$leftId'] .redaction-apply"
    Assert-Eventually 'a box drawn from one screen onto the other covers both' "$state.privacy.redactions.length === 1 && $redaction.left < $rightSource.left && $redaction.left + $redaction.width > $rightSource.left"
    Invoke-Click '#redact-draw'
    Invoke-Click '#redactions-clear'
    Assert-Eventually 'Remove all removes it' "$state.privacy.redactions.length === 0"
}

# Checks pausing a screen and the microphones on their own, Redact all for a screen, and Redact
# everything blurred with the sound garbled.
function Test-PrivacyPauses {
    $first = $script:first
    $tile = ".tile[data-source=`"$first`"]"
    $source = "$state.sources.find(s => s.id === '$first')"
    $redaction = "$state.privacy.redactions.find(r => !r.fixed)"

    $screen = [int](Get-Js "$source.screens[0]")
    $row = "[...document.querySelectorAll('#privacy-sources li')].find(li => li.querySelector('.privacy-name').textContent === 'Screen $screen')"
    Set-Field 'privacy-reason' 'privacy'
    Get-Js "$row.querySelector('button').click()" | Out-Null
    Assert-Eventually "screen $screen pauses on its own" "$state.privacy.screens.some(p => p.screen === $screen && p.reason === 'privacy') && $state.recording.state !== 'paused'"
    Get-Js "$row.querySelector('button').click()" | Out-Null
    Assert-Eventually 'and resumes' "$state.privacy.screens.length === 0"
    Set-Field 'redact-kind' 'display'
    Get-Js "$row.querySelectorAll('button')[1].click()" | Out-Null
    Assert-Eventually "Redact all covers screen $screen, with the sound left on" "$state.privacy.redactions.length === 1 && $redaction.width === $source.width && $state.privacy.audio === 'none'"
    Invoke-Click '#redactions-clear'
    Assert-Eventually 'Remove all removes it' "$state.privacy.redactions.length === 0"
    # Blurred and garbled, over every screen: a pause that keeps going, with a picture and a sound.
    $sharpness = "(() => { const v = document.querySelector('$tile video'); const c = document.createElement('canvas'); c.width = v.videoWidth; c.height = v.videoHeight; " +
                  "const g = c.getContext('2d'); g.drawImage(v, 0, 0); const y = Math.round(c.height * 0.08); const d = g.getImageData(0, y, c.width, 1).data; let most = 0; " +
                  "for (let x = 4; x < d.length; x += 4) most = Math.max(most, Math.abs(d[x] - d[x - 4]) + Math.abs(d[x + 1] - d[x - 3]) + Math.abs(d[x + 2] - d[x - 2])); return most; })()"
    $sharp = [int](Get-Js $sharpness)
    Set-Field 'redact-kind' 'pci'
    Set-Field 'redact-look' 'blur'
    Set-Field 'redact-sound' 'garble'
    Invoke-Click '#redact-everything'
    Assert-Eventually 'Redact everything covers every screen, blurred, and garbles the sound' "$state.privacy.redactions.length === 1 && $redaction.video === 'blur' && $redaction.audio === 'garble' && $state.privacy.audio === 'garble' && $state.sources.every(s => s.kind === 'camera' || ($redaction.left <= s.left && $redaction.left + $redaction.width >= s.left + s.width))"
    Assert-Eventually "the video is blurred (the sharpest step along a row was $sharp)" "$sharpness < 60" 10
    Invoke-Click '#redactions-clear'
    Assert-Eventually 'and Remove all brings the picture and the sound back' "$state.privacy.redactions.length === 0 && $state.privacy.audio === 'none'"
    Set-Field 'redact-look' 'black'
    Set-Field 'redact-sound' 'mute'
    if ($script:hasAudio) {
        $microphones = "[...document.querySelectorAll('#privacy-sources li')].find(li => li.querySelector('.privacy-name').textContent === 'Microphones')"
        Get-Js "$microphones.querySelector('button').click()" | Out-Null
        Assert-Eventually 'the microphones pause on their own' "$state.privacy.microphone === 'privacy' && $state.privacy.speakers === null"
        Get-Js "$microphones.querySelector('button').click()" | Out-Null
        Assert-Eventually 'and resume' "$state.privacy.microphone === null"
    }
}

# Checks popping a screen out into a window of its own, and closing it again.
function Test-Popout {
    $first = $script:first
    Write-Host 'Pop-out window'
    Invoke-Click ".tile[data-source='$first'] .tile-popout"
    Assert-Eventually "$first leaves the main window" "$stats.popouts.includes('$first') && !$stats.tiles.includes('$first')" 5
    if (Connect-Page 'popout' "*popout=$first*") {
        Assert-Eventually "the pop-out window plays $first" "${stats}?.sources?.['$first']?.framesDecoded > 20 && $stats.tiles.length === 1" 30
        Assert-That 'the pop-out window has no sound of its own' ($null -eq (Get-Js "$stats.audio"))
        Use-Page 'main'
        Assert-Eventually 'the capture client sends the pop-out its screen' "$state.streaming.clients === 2 && $state.sources.find(s => s.id === '$first').viewers === 1"
        Use-Page 'popout'
        Invoke-Click '.tile-popout' # "Close" in a pop-out window
        Use-Page 'main'
        Assert-Eventually "closing the pop-out brings $first back" "!$stats.popouts.includes('$first') && $stats.tiles.includes('$first')" 10
        Assert-Eventually "$first plays in the main window again" "$stats.sources['$first']?.framesPerSecond > 5" 15
        # Frames decoded are not frames shown: a video element whose play() the browser refused stays
        # black while its stream's frames go on being decoded.
        Assert-Eventually "the main window shows $first's picture, not just decodes it" "(v => v && !v.paused && v.currentTime > 0)(document.querySelector(`".tile[data-source='$first'] video`"))" 10
    }
    else {
        Assert-That 'the pop-out window opens' $false 'no page with popout= appeared'
    }
}

# Checks that the Start button starts a recording, one file per stream.
function Test-RecordingStart {
    Write-Host 'Recording control'
    Invoke-Click '#recording-start'
    Assert-Eventually 'recording starts with one file per stream' "$state.recording.state === 'recording' && $state.recording.files.length === $($script:sources.Count) && $state.recording.seconds > 1"
}

# Checks the overview of several PCs while this one records: its picture and link, how often it
# gets pictures, and the PCs that turn it away. Leaves the overview open for Test-OverviewPaused.
function Test-Overview {
    Write-Host 'The overview of several PCs'
    # This capture client three times over: with its token, with a wrong one, and (on localhost) by
    # another name, under which it does not accept the overview's origin.
    $overviewPcs = @("Here,$($captureUrl)?token=$token", "Wrong,$($captureUrl)?token=not-the-token")
    if ($Bind -eq '127.0.0.1') { $overviewPcs += "Other name,ws://127.0.0.1:$CapturePort/?token=$token" }
    $overviewUrl = "$($pageRoot)overview?$(($overviewPcs | ForEach-Object { "pc=$([Uri]::EscapeDataString($_))" }) -join '&')"
    $overviewTab = Invoke-RestMethod -Method Put "http://127.0.0.1:$DebugPort/json/new?$([Uri]::EscapeDataString($overviewUrl))"
    if (Connect-Page 'overview' "$($pageRoot)overview?*" -global 'captureOverview') {
        $script:overviewTab = $overviewTab
        $tiles = 'captureOverview.tiles'
        Assert-Eventually 'the overview shows this PC recording, with a red dot and a picture' "$tiles[0].status === 'recording' && $tiles[0].pictures > 0 && $tiles[0].wait === '' && !document.querySelector('.pc .pc-dot').hidden && document.querySelector('.pc canvas').width > 0" 30
        Assert-That 'its Open viewer link is the viewer page with the token' ((Get-Js "$tiles[0].link") -eq $pageUrl) (Get-Js "$tiles[0].link")
        $shownBefore = [int](Get-Js "$tiles[0].pictures")
        Start-Sleep -Seconds 3
        $shownAfter = [int](Get-Js "$tiles[0].pictures")
        Assert-That 'it gets about one picture a second (maxFps)' ($shownAfter - $shownBefore -ge 1 -and $shownAfter - $shownBefore -le 5) "$($shownAfter - $shownBefore) pictures in 3 s"
        Assert-Eventually 'a PC that refuses the token is said to have turned the overview away' "$tiles[1].status === 'refused' && $tiles[1].wait.includes('token') && !document.querySelectorAll('.pc')[1].querySelector('.pc-retry').hidden" 15
        if ($Bind -eq '127.0.0.1') {
            Assert-Eventually 'a PC that does not accept the overview''s origin says to start it with --allow-origin' "$tiles[2].status === 'not-allowed' && $tiles[2].wait.includes('--allow-origin $($pageRoot.TrimEnd('/'))')" 20
        }
        else {
            Write-Skipped 'the overview''s origin check needs --bind 127.0.0.1, where the same capture client has another name'
        }
    }
    else {
        Assert-That 'the overview opens in a tab of its own' $false
    }
    Use-Page 'main'
}

# Checks pausing the recording for a reason, and that the pause keeps its length.
function Test-RecordingPause {
    Set-Field 'recording-pause-reason' 'pci' # chosen before pausing: nothing is sent yet
    Invoke-Click '#recording-pause'
    Assert-Eventually 'recording pauses for PCI' "$state.recording.state === 'paused' && $state.recording.pauseReason === 'pci'"
    $pausedAt = [double](Get-Js "$state.recording.seconds")
    Start-Sleep -Seconds 2
    $laterAt = [double](Get-Js "$state.recording.seconds")
    Assert-That 'a pause keeps its length in the recording (the PAUSED card)' ($laterAt -ge $pausedAt + 1) "$pausedAt s -> $laterAt s"
}

# Checks that the overview, if it opened, says the PC is paused and why; then closes it.
function Test-OverviewPaused {
    if (-not $script:overviewTab) { return }

    $tiles = 'captureOverview.tiles'
    Use-Page 'overview'
    Assert-Eventually 'the overview says the PC is paused, and why' "$tiles[0].status === 'paused' && $tiles[0].headline.startsWith('Paused') && $tiles[0].headline.includes('PCI') && document.querySelector('.pc .pc-dot').hidden"
    $overviewErrors = Get-Js 'captureOverview.errors.join(" / ")'
    Assert-That 'the overview had no JavaScript errors' ([string]::IsNullOrEmpty($overviewErrors)) $overviewErrors
    $script:pages['overview'].Dispose()
    $script:pages.Remove('overview')
    Invoke-RestMethod "http://127.0.0.1:$DebugPort/json/close/$($script:overviewTab.id)" | Out-Null
    $script:overviewTab = $null
    Use-Page 'main'
}

# Checks another reason while paused, resuming, and a marker.
function Test-RecordingResume {
    Set-Field 'recording-pause-reason' 'break'
    Assert-Eventually 'another reason while paused carries on paused, for it' "$state.recording.state === 'paused' && $state.recording.pauseReason === 'break'"
    Invoke-Click '#recording-pause'
    Assert-Eventually 'recording resumes' "$state.recording.state === 'recording' && $state.recording.pauseReason === null"
    Set-Field 'recording-mark-label' 'end-to-end'
    Invoke-Click '#recording-mark'
    Assert-Eventually 'the marker field is cleared once the marker is sent' "document.getElementById('recording-mark-label').value === ''"
}

# Checks stopping the recording, the files saved and their event logs, and downloading them from the page.
function Test-RecordingFiles {
    $sources = $script:sources
    Invoke-Click '#recording-stop'
    Assert-Eventually 'recording stops' "$state.recording.state === 'stopped'"
    $deadline = (Get-Date).AddSeconds(30) # finalizing takes a second or two, far longer on a busy machine
    # Case-sensitive: "Recordings are saved in ..." at startup must not count.
    while ((Get-Date) -lt $deadline -and @(Select-String -Path $captureLog -CaseSensitive -Pattern 'Saved .*\.mp4').Count -lt $sources.Count) { Start-Sleep -Milliseconds 250 }
    $recordings = @(Get-ChildItem $work -Filter *.mp4)
    Assert-That 'an MP4 file was saved for every stream' ($recordings.Count -eq $sources.Count -and -not ($recordings | Where-Object Length -lt 20KB)) "found: $(($recordings | ForEach-Object { "$($_.Name) $($_.Length) bytes" }) -join ', ')"

    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline -and ($recordings | Where-Object { -not (Read-EventLog $_)?.sha256 })) { Start-Sleep -Milliseconds 250 }
    $logged = @($recordings | ForEach-Object {
        $log = Read-EventLog $_
        $marker = @($log.events | Where-Object type -eq 'marker')
        $pause = @($log.events | Where-Object type -eq 'pause')
        "$($_.Name): sha256 $($log.sha256 -eq (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()), pause $($pause[0].reason), marker $($marker[0].label)"
    })
    Assert-That 'each file has its event log: the pause and its reason, the marker, and the SHA-256 of the file' (-not ($logged | Where-Object { $_ -notlike '*sha256 True, pause pci, marker end-to-end' })) ($logged -join '; ')
    $links = "[...document.querySelectorAll('#recordings-list a.recording-name')]"
    Assert-Eventually 'the page lists the files recorded, each to download' "!document.getElementById('recordings').hidden && $links.length === $($sources.Count)" 20
    $downloaded = Get-Js "Promise.all($links.map(a => fetch(a.href).then(async r => a.textContent + ' ' + r.headers.get('content-disposition').startsWith('attachment') + ' ' + (await r.arrayBuffer()).byteLength))).then(x => x.sort().join(', '))"
    $onDisk = ($recordings | Sort-Object Name | ForEach-Object { "$($_.Name) true $($_.Length)" }) -join ', '
    Assert-That 'and each download is the whole file' ($downloaded -eq $onDisk) "downloaded: $downloaded; on disk: $onDisk"
    $refused = Get-Js "Promise.all([fetch('/recordings'), fetch('/recordings/1?token=wrong-token-1234'), fetch('/recordings/99?token=$token')]).then(r => r.map(x => x.status).join(' '))"
    Assert-That 'without the token nothing is listed or downloaded, nor a file it did not record' ($refused -eq '403 403 404') $refused
}

# Checks that a new frame rate reaches the capture client and the page.
function Test-FrameRate {
    Write-Host 'Frame rate'
    Set-Field 'frame-rate' '10'
    Assert-Eventually 'the capture client reports 10 fps' "$state.video.frameRate === 10"
    # Each stream gets a new encoder for the new rate; once they are running the rate settles at about 10.
    Assert-Eventually 'the page receives about 10 fps' "${stats}?.video?.framesPerSecond >= 8 && $stats.video.framesPerSecond <= 12" 30
}

# Checks choosing a bit rate and a JPEG quality, and going back to the bit rate worked out per stream.
function Test-BitRate {
    Write-Host 'Bit rate and JPEG quality'
    Set-Field 'bitrate' '700'
    Assert-Eventually 'every stream is encoded at the bit rate chosen' "$state.video.bitrateKbps === 700 && $state.sources.every(s => s.bitrateKbps === 700)" 20
    Assert-Eventually 'and the video goes on' "${stats}?.video?.framesPerSecond >= 8" 30
    Set-Field 'jpeg-quality' '30'
    Assert-Eventually 'the capture client reports the JPEG quality chosen' "$state.video.jpegQuality === 30"
    Set-Field 'bitrate' ''
    Assert-Eventually 'an empty bit rate goes back to one worked out for each stream' "$state.video.bitrateKbps === null && $state.sources.every(s => s.bitrateKbps !== 700)" 20
}

# Checks that a refused request is shown in the right place, and cleared by the next one.
function Test-RefusedRequests {
    Write-Host 'Refused requests'
    Set-Field 'layout' 'grid' # no such option: the select sends '', which the capture client refuses
    Assert-Eventually 'the refusal is shown under Remote control' "document.getElementById('control-note').dataset.kind === 'error' && document.getElementById('control-note').textContent.includes('layout')"
    Assert-That 'and not under Audio devices' ((Get-Js "document.getElementById('audio-note').dataset.kind") -ne 'error')
    Set-Field 'layout' 'separate'
    Assert-Eventually 'the next request clears it' "document.getElementById('control-note').dataset.kind !== 'error'"
}

# Checks JPEG pictures of every screen, and PCM sound, over the WebSocket.
function Test-JpegMode {
    Write-Host 'JPEG pictures over the WebSocket'
    Set-Field 'video-mode' 'jpeg'
    foreach ($id in $script:sources) {
        Assert-Eventually "pictures of $id are shown" "${stats}?.sources?.['$id']?.codec === 'JPEG' && $stats.sources['$id'].framesDecoded > 10" 20
    }
    if ($script:hasAudio) {
        Assert-Eventually 'PCM audio arrives' "${stats}?.audio?.codec?.startsWith('PCM') && $stats.audio.packetsReceived > 50"
    }
}

# Checks choosing which audio devices are recorded, and that muting the page lets them close.
function Test-AudioDevices {
    Write-Host 'Audio devices'
    Assert-Eventually 'the page lists every audio device with a tick box' "$state.audio.devices.length >= 2 && document.querySelectorAll('#audio-devices input[type=checkbox]').length === $state.audio.devices.length"
    Assert-That 'each group starts with the Windows default' ((Get-Js "['input', 'output'].every(kind => $state.audio.devices.find(d => d.kind === kind).id === 'default-' + kind)") -eq $true)
    $selectedAtStart = Get-Js "JSON.stringify($state.audio.selected)"
    $output = Get-Js "$state.audio.devices.find(d => d.kind === 'output' && d.present && !d.id.startsWith('default-'))?.id ?? null"
    if ($output -and $selectedAtStart -eq '["default-input"]') {
        Switch-AudioDevice $output
        Assert-Eventually 'a playback device is recorded as well' "$state.audio.selected.includes('$output') && $state.audio.devices.find(d => d.id === '$output').status === 'capturing'" 20
        Switch-AudioDevice 'default-input'
        Assert-Eventually 'the default recording device is no longer recorded' "!$state.audio.selected.includes('default-input') && $state.audio.selected.length === 1"
        $before = [int](Get-Js "$stats.audio.packetsReceived")
        Start-Sleep -Seconds 2
        Assert-That 'audio keeps arriving from the playback device' ([int](Get-Js "$stats.audio.packetsReceived") -gt $before + 50)
        Switch-AudioDevice $output
        Assert-Eventually 'with nothing ticked the page says the audio is silence' "$state.audio.selected.length === 0 && document.getElementById('audio-note').textContent.includes('silence')"
        Switch-AudioDevice 'default-input'
        Assert-Eventually 'the default recording device is recorded again' "$state.audio.source === 'microphone' && ['capturing', 'starting'].includes($state.audio.devices[0].status)"
    }
    else {
        Write-Skipped "ticking devices needs a playback device and the default audio source; selected: $selectedAtStart"
    }

    # Nothing else uses the audio now (no recording, no other viewer): muting lets it close.
    Invoke-Click '#mute'
    Assert-Eventually 'muting the page lets the capture client close its audio devices' "$state.audio.devices.filter(d => $state.audio.selected.includes(d.id)).every(d => d.status === 'idle')" 10
    Invoke-Click '#mute'
    Assert-Eventually 'unmuting opens them again and the sound comes back' "$state.audio.devices.filter(d => $state.audio.selected.includes(d.id)).some(d => d.status === 'capturing')" 20
}

# Checks pausing, resuming, stopping and starting the stream.
function Test-StreamingControl {
    Write-Host 'Streaming control'
    Invoke-Click '#streaming-pause'
    Assert-Eventually 'streaming pauses' "$state.streaming.state === 'paused'"
    Start-Sleep -Milliseconds 1200
    $shownAt = [int](Get-Js "$stats.video?.framesDecoded ?? 0")
    Start-Sleep -Seconds 2
    $shownLater = [int](Get-Js "$stats.video?.framesDecoded ?? 0")
    Assert-That 'no pictures arrive while paused' ($shownLater -eq $shownAt) "$shownAt -> $shownLater"
    Invoke-Click '#streaming-pause'
    Assert-Eventually 'streaming resumes' "$state.streaming.state === 'streaming' && $stats.video?.framesDecoded > $shownAt"
    Invoke-Click '#streaming-stop'
    Assert-Eventually 'streaming stops' "$state.streaming.state === 'stopped' && $stats.video === null && $stats.tiles.length === 0"
    Invoke-Click '#streaming-start'
    Assert-Eventually 'streaming starts again' "$state.streaming.state === 'streaming' && $stats.video?.framesDecoded > 5"
}

# Checks going back from JPEG pictures to H.264 video at 30 fps.
function Test-BackToH264 {
    Write-Host 'Back to H.264'
    Set-Field 'video-mode' 'h264'
    Set-Field 'frame-rate' '30'
    Assert-Eventually 'H.264 video is playing again' "${stats}?.video?.codec?.startsWith('H.264') && $stats.video.framesDecoded > 20 * $stats.video.streams" 30
}

# Checks switching to the whole desktop as one stream and back, keeping desktop duplication.
function Test-DesktopLayout {
    Write-Host 'The whole desktop as one stream'
    $duplicating = (Get-Js "$state.sources.every(s => s.capture === 'DXGI desktop duplication')") -eq $true
    Set-Field 'layout' 'desktop'
    Assert-Eventually 'the capture client switches to one desktop stream' "$state.layout === 'desktop' && $state.sources.length === 1 && $state.sources[0].id === 'desktop'" 20
    Assert-Eventually 'the desktop is playing' "${stats}?.tiles?.length === 1 && $stats.sources?.desktop?.framesDecoded > 20" 30
    $desktop = Get-Js "JSON.stringify({ stream: [$state.sources[0].videoWidth, $state.sources[0].videoHeight], shown: [$stats.sources.desktop.width, $stats.sources.desktop.height] })"
    $sizes = $desktop | ConvertFrom-Json
    Assert-That 'the desktop picture has the size the capture client encodes' (($sizes.stream -join 'x') -eq ($sizes.shown -join 'x')) $desktop
    Set-Field 'layout' 'separate'
    Assert-Eventually 'the capture client switches back to one stream per screen' "$state.layout === 'separate' && $state.sources.length === $($script:sources.Count)" 20
    Assert-Eventually 'every screen plays again' "${stats}?.tiles?.length === $($script:sources.Count) && $stats.tiles.every(id => $stats.sources[id]?.framesDecoded > 20)" 30
    if ($duplicating) {
        # The new streams take the screens over from the old ones rather than falling back to GDI.
        $fallbacks = @(Select-String -Path $captureLog -Pattern 'capturing it with GDI')
        Assert-That 'layout changes keep desktop duplication' ($fallbacks.Count -eq 0) (($fallbacks | ForEach-Object Line) -join '; ')

        # A new stream takes its screen over from the old one at its first capture: until then it may show as partly GDI.
        Assert-Eventually 'and every screen is duplicated again' "$state.sources.every(s => s.capture === 'DXGI desktop duplication')" 10
    }
}

# Checks the camera as a stream of its own: its frame rate, a pop-out that keeps its session when it
# comes, recording it, JPEG pictures of it, and switching it off.
function Test-Camera {
    $first = $script:first
    Write-Host 'The camera'
    $cameras = [int](Get-Js "$state.camera.devices.length")
    Assert-That 'the state lists every camera, the first always there and off, and how many there can be' ((Get-Js "$state.cameras.max === 4 && $state.cameras.streams.length === 1 && $state.cameras.streams[0].id === 'camera' && $state.cameras.streams[0].selected === null && $state.cameras.devices.length === $cameras && $state.cameras.devices.every(d => d.stream === null)") -eq $true) (Get-Js "JSON.stringify($state.cameras)")
    if ($cameras -eq 0) {
        Write-Skipped 'the camera checks: this machine has no camera'
        return
    }

    # Several cameras can only be checked on a machine that has several; a camera can be added here all the same.
    Assert-That 'every camera can be added as another while none is captured' ((Get-Js "!document.getElementById('camera-add-row').hidden && document.getElementById('camera-add').options.length === $cameras + 1") -eq $true)

    Assert-That 'the camera is off at first, and every camera can be chosen' ((Get-Js "$state.camera.selected === null && document.getElementById('camera').options.length === $cameras + 1") -eq $true)
    Set-Field 'camera-rate' '15'
    Assert-Eventually 'the camera has a frame rate of its own' "$state.camera.frameRate === 15 && $state.video.frameRate === 30"
    # A pop-out of a screen does not show the camera, so the camera coming does not concern it.
    Invoke-Click ".tile[data-source='$first'] .tile-popout"
    $popoutSession = $null
    if (Connect-Page 'popout2' "*popout=$first*") {
        Assert-Eventually "the pop-out window plays $first" "${stats}?.sources?.['$first']?.framesDecoded > 20 && $stats.webrtcSession > 0" 30
        $popoutSession = [int](Get-Js "$stats.webrtcSession")
    }
    else {
        Assert-That 'the pop-out window opens' $false 'no page with popout= appeared'
    }
    Use-Page 'main'

    Select-Option 'camera' 1
    Assert-Eventually 'the camera becomes a stream of its own' "$state.camera.selected === $state.camera.devices[0].id && $state.sources.some(s => s.id === 'camera' && s.kind === 'camera')" 20
    Assert-Eventually 'the camera has a tile and plays' "${stats}?.tiles?.includes('camera') && $stats.sources?.camera?.framesDecoded > 20" 40

    if ($null -ne $popoutSession) {
        Use-Page 'popout2'
        Assert-That 'the pop-out keeps its WebRTC session when the camera comes' ([int](Get-Js "$stats.webrtcSession") -eq $popoutSession) "session $popoutSession -> $(Get-Js "$stats.webrtcSession")"
        Assert-Eventually "and goes on playing $first" "$stats.sources['$first']?.framesPerSecond > 5" 15
        Invoke-Click '.tile-popout' # "Close"
        Use-Page 'main'
        Assert-Eventually "closing the pop-out brings $first back" "!$stats.popouts.includes('$first') && $stats.tiles.includes('$first')" 10
    }
    Assert-That "the camera's video is H.264" ((Get-Js "$stats.sources.camera.codec") -like 'H.264*')
    Assert-Eventually 'the camera arrives at about 15 fps' "$stats.sources.camera.framesPerSecond >= 11 && $stats.sources.camera.framesPerSecond <= 18" 30
    Assert-That 'the screens keep their own frame rate' ((Get-Js "$state.sources.filter(s => s.kind !== 'camera').every(s => s.frameRate === 30) && $state.sources.find(s => s.kind === 'camera').frameRate === 15") -eq $true)
    Assert-That 'the Camera section says how the camera runs' ((Get-Js "document.getElementById('camera-note').dataset.kind !== 'error' && document.getElementById('camera-note').textContent.includes('H.264')") -eq $true) (Get-Js "document.getElementById('camera-note').textContent")

    Invoke-Click '#recording-start'
    Assert-Eventually 'a recording includes the camera' "$state.recording.state === 'recording' && $state.recording.files.some(f => f.endsWith('-camera.mp4'))" 20
    Start-Sleep -Seconds 3
    Invoke-Click '#recording-stop'
    Assert-Eventually 'recording stops' "$state.recording.state === 'stopped'"
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadline -and -not (Select-String -Path $captureLog -CaseSensitive -Pattern 'Saved .*-camera\.mp4')) { Start-Sleep -Milliseconds 250 }
    $cameraFile = Get-ChildItem $work -Filter '*-camera.mp4' | Select-Object -First 1
    Assert-That 'an MP4 file was saved for the camera' ($cameraFile -and $cameraFile.Length -gt 20KB) "$($cameraFile.Name) $($cameraFile.Length) bytes"

    Set-Field 'video-mode' 'jpeg'
    Assert-Eventually 'the camera is shown as JPEG pictures too' "${stats}?.sources?.camera?.codec === 'JPEG' && $stats.sources.camera.framesDecoded > 10" 30
    Set-Field 'video-mode' 'h264'

    Select-Option 'camera' 0
    Assert-Eventually 'switching the camera off removes its stream and its tile' "$state.camera.selected === null && !$state.sources.some(s => s.kind === 'camera') && !${stats}?.tiles?.includes('camera')" 20
    Assert-Eventually 'the screens play on' "${stats}?.video?.codec?.startsWith('H.264') && $stats.tiles.length === $($script:sources.Count) && $stats.tiles.every(id => $stats.sources[id]?.framesDecoded > 20)" 30
    Set-Field 'camera-rate' '30'
}

# Checks that the capture client refused none of the page's requests since the refused one above.
function Test-NoControlError {
    Assert-That 'the page shows no control error' ((Get-Js "document.getElementById('control-note').dataset.kind") -ne 'error') (Get-Js "document.getElementById('control-note').textContent")
}

# Checks the page's own helpers: how it shows figures, and how it reads messages and addresses.
function Test-PageHelpers {
    Write-Host 'The page''s own helpers'
    $codecs = "{mimeType:'video/H264', sdpFmtpLine:'profile-level-id=42e01f'}, {mimeType:'video/H264', sdpFmtpLine:'profile-level-id=4d001f'}, {mimeType:'video/H264', sdpFmtpLine:'profile-level-id=64001f'}, {mimeType:'audio/PCMU', clockRate:8000}, {mimeType:'audio/opus', clockRate:48000}"
    $shown = Get-Js "import('./format.js').then(f => [f.formatBitRate(2500000), f.formatBitRate(96000), f.formatBytes(3 * 1048576), f.formatBytes(2048), f.formatDuration(3725000), f.formatDuration(65000), ...[$codecs].map(f.describeCodec)].join('|'))"
    Assert-That 'rates, sizes, times and codecs are shown as people read them' ($shown -eq "2.50 Mbit/s|96 kbit/s|3.0 MB|2 KB|1:02:05|01:05|H.264 Constrained Baseline|H.264 Main|H.264 High|G.711 $([char]0xB5)-law, 8 kHz|Opus, 48 kHz") $shown
    $read = Get-Js "import('./protocol.js').then(p => { const m = p.parseMediaMessage(new Uint8Array([1, 3, 16, 0, 0, 0, 0, 0, 0, 0, 0xAB, 0xCD]).buffer); return [m.type, m.number, m.payload.length, m.payload[0], p.parseMediaMessage(new Uint8Array(9).buffer) === null].join('|'); })"
    Assert-That 'binary media messages are read by their header, and a short one is not read at all' ($read -eq '1|3|2|171|true') $read
    $addresses = Get-Js "import('./protocol.js').then(p => [p.recordingsAddress('ws://pc:8081/?token=abc&select=screen1'), p.recordingsAddress('wss://pc/', 3), String(p.recordingsAddress('http://pc/')), String(p.recordingsAddress('not an address'))].join('|'))"
    Assert-That 'the recordings are fetched from the capture client connected to, with its token' ($addresses -eq 'http://pc:8081/recordings?token=abc|https://pc/recordings/3|null|null') $addresses
}

# Checks that the page and a pop-out reconnect by themselves when the capture client is restarted.
function Test-Reconnecting {
    $first = $script:first
    Write-Host 'Reconnecting after the capture client restarts'
    Invoke-Click ".tile[data-source='$first'] .tile-popout"
    $reconnectPopout = Connect-Page 'popout3' "*popout=$first*"
    if ($reconnectPopout) {
        Assert-Eventually "the pop-out window plays $first" "${stats}?.sources?.['$first']?.framesDecoded > 20" 30
    }
    Use-Page 'main'
    Stop-Process -Id $script:capture.Id -Force
    $script:capture.WaitForExit(10000) | Out-Null
    Assert-Eventually 'the page says the connection was lost and that it is trying again' "document.getElementById('status').textContent.startsWith('Connection lost') && document.getElementById('connect').textContent === 'Disconnect'" 20
    $script:capture = Start-CaptureServer (Join-Path $work 'capture-2.log')
    $script:processes += $script:capture
    Wait-Port $CapturePort $script:capture -address $Bind
    Assert-Eventually 'the page reconnects by itself' "$state !== null && $state.streaming.state === 'streaming'" 30
    $shown = if ($reconnectPopout) { $script:sources.Count - 1 } else { $script:sources.Count }
    Assert-Eventually 'and plays again' "${stats}?.tiles?.length === $shown && $stats.tiles.every(id => $stats.sources[id]?.framesPerSecond > 5)" 40
    if ($reconnectPopout) {
        Use-Page 'popout3'
        Assert-Eventually 'the pop-out window stays open and plays again' "${stats}?.sources?.['$first']?.framesPerSecond > 5" 40
        Invoke-Click '.tile-popout' # "Close"
        Use-Page 'main'
        Assert-Eventually "closing the pop-out brings $first back" "$stats.tiles.includes('$first')" 10
    }
}

# The width and height of the video in an MP4 file: those of its first H.264 sample entry (avc1, in
# the stsd box: "avc1" is a brand in the ftyp box too), 24 bytes into its fields; null if it has none.
function Get-Mp4VideoSize([string]$path) {
    $bytes = [IO.File]::ReadAllBytes($path)
    $text = [Text.Encoding]::ASCII.GetString($bytes)
    $stsd = $text.IndexOf('stsd', [StringComparison]::Ordinal)
    $at = if ($stsd -ge 0) { $text.IndexOf('avc1', $stsd, [StringComparison]::Ordinal) } else { -1 }
    if ($at -lt 0) { return $null }
    $fields = $at + 4 + 24
    [pscustomobject]@{ Width = $bytes[$fields] * 256 + $bytes[$fields + 1]; Height = $bytes[$fields + 2] * 256 + $bytes[$fields + 3] }
}

# Checks congestion control on a capture client of its own, recording the whole desktop, whose
# viewers' networks look as if they lost half the video: a test-only option, not in the help
# (--test-rtcp-loss), makes every receiver report from the browser count as saying so. The viewer
# is switched to the stream's live encoder, at a lower bit rate and then a smaller size, and its
# browser goes on decoding; the recording is the stream as it is, at its full size.
function Test-CongestionControl {
    Write-Host 'A viewer on a network that loses packets (congestion control)'
    $port = $CapturePort + 2
    $folder = Join-Path $work 'congested'
    $log = Join-Path $work 'congested.log'
    $process = Start-Capture @('--config', $config, '--port', $port, '--layout', 'desktop', '--no-audio', '--output-dir', $folder, '-o', 'congested.mp4', '--stats', '0', '--duration', '180', '--token', $token, '--encoder', $Encoder, '--test-rtcp-loss', '50') $log
    $script:processes += $process
    $tab = $null
    $full = $null
    try {
        Wait-Port $port $process
        $url = "http://localhost:$port/?token=$token"
        $tab = Invoke-RestMethod -Method Put "http://127.0.0.1:$DebugPort/json/new?$([Uri]::EscapeDataString($url))"
        if (-not (Connect-Page 'congested' "http://localhost:$port/?token=*")) { throw 'The viewer page of the capture client with a lossy network did not open.' }
        Assert-Eventually 'the page plays the desktop over WebRTC' "${stats}?.sources?.desktop?.framesDecoded > 10" 30
        $full = Get-Js "JSON.stringify($state.sources[0])" | ConvertFrom-Json
        Assert-Eventually 'the capture client sends it reduced for its network, at a lower bit rate' "$state.webRtc?.[0]?.reduced === true && $state.webRtc[0].bitrateKbps < $($full.bitrateKbps)" 40
        Assert-Eventually 'the browser decodes it at a smaller size' "$stats.sources.desktop.width < $($full.videoWidth) && $stats.sources.desktop.height < $($full.videoHeight)" 60
        Assert-Eventually 'the page says so' "$stats.delivery?.reduced?.includes('desktop') && document.getElementById('video-stats').textContent.includes('reduced')" 10
        $decoded = [int](Get-Js "$stats.sources.desktop.framesDecoded")
        Start-Sleep -Seconds 3
        $later = [int](Get-Js "$stats.sources.desktop.framesDecoded")
        Assert-That 'and goes on decoding it' ($later -ge $decoded + 5) "$decoded frames decoded, then $later 3 s later"
        $pageErrors = Get-Js 'captureViewer.errors.join(" / ")'
        Assert-That 'that page had no JavaScript errors' ([string]::IsNullOrEmpty($pageErrors)) $pageErrors
    }
    finally {
        if ($script:pages['congested']) { $script:pages['congested'].Dispose(); $script:pages.Remove('congested') }
        if ($tab) { Invoke-RestMethod "http://127.0.0.1:$DebugPort/json/close/$($tab.id)" | Out-Null }
        Use-Page 'main'
        Start-Capture @('--stop', '--port', $port) -Wait | Out-Null
        $process.WaitForExit(15000) | Out-Null
    }

    $lines = @(Get-Content $log)
    Assert-That 'the log says once that the viewer gets the desktop reduced' (@($lines | Select-String -SimpleMatch 'which it now gets reduced').Count -eq 1) (@($lines | Select-String 'reduced|in full again') -join ' / ')
    $recording = Get-ChildItem $folder -Filter '*.mp4' -ErrorAction SilentlyContinue | Select-Object -First 1
    $size = if ($recording) { Get-Mp4VideoSize $recording.FullName } else { $null }
    Assert-That 'the recording has the desktop at its full size, as if nobody watched' ($full -and $size -and $size.Width -eq $full.videoWidth -and $size.Height -eq $full.videoHeight) "recording $($recording.Name): $($size.Width)x$($size.Height); the stream $($full.videoWidth)x$($full.videoHeight)"
}

# Checks that a browser that loses video packets asks for a key frame, and gets one, on a capture
# client of its own that drops 0.5% of the video packets it sends (a test-only option, not in the
# help: --test-drop-video), each still taking its sequence number, so that the browser sees the
# gap. Key frames come by themselves only every 30 s here (--gop 30), so a window that goes on
# decoding has had the ones it asked for: one window in H.264 (from the recording's encoder, at
# most every 2 s) and one in VP8 (from the VP8 encoder).
function Test-KeyFrameRequests {
    Write-Host 'A browser that loses video packets asks for key frames (PLI)'
    $port = $CapturePort + 7
    $folder = Join-Path $work 'lossy'
    $log = Join-Path $work 'lossy.log'
    $process = Start-Capture @('--config', $config, '--port', $port, '--layout', 'separate', '--no-audio', '--fps', '15', '--max-width', '1280', '--gop', '30', '--output-dir', $folder, '-o', 'lossy.mp4', '--stats', '0', '--duration', '180', '--token', $token, '--encoder', $Encoder, '--test-drop-video', '0.5') $log
    $script:processes += $process
    $tabs = @{}
    try {
        Wait-Port $port $process
        foreach ($case in @(@{ Name = 'lossy-h264'; Query = ''; Codec = 'H.264' }, @{ Name = 'lossy-vp8'; Query = '&video=vp8'; Codec = 'VP8' })) {
            $tab = Open-Tab $case.Name "http://localhost:$port/?token=$token$($case.Query)" "http://localhost:$port/?token=*$($case.Query)"
            if (-not $tab) { continue }
            $tabs[$case.Name] = $tab
            $first = "${stats}?.tiles?.[0]"
            Assert-Eventually "the $($case.Codec) window plays over WebRTC" "${stats}?.sources?.[$first]?.codec?.startsWith('$($case.Codec)') && $stats.sources[$first].framesDecoded > 10" 30
            Assert-Eventually "its browser loses packets and asks for key frames" "$stats.sources[$first].packetsLost > 0 && $stats.sources[$first].keyFramesAsked > 0" 30
            Assert-Eventually "and gets them: more key frames than the stream makes by itself" "$stats.sources[$first].keyFramesDecoded >= 3" 30
            # A browser that decodes in software can drop frames for some seconds after a loss.
            $decoded = [int](Get-Js "$stats.sources[$first].framesDecoded")
            Assert-Eventually "the $($case.Codec) window goes on decoding" "$stats.sources[$first].framesDecoded >= $($decoded + 10)" 20
            $pageErrors = Get-Js 'captureViewer.errors.join(" / ")'
            Assert-That "the $($case.Name) page had no JavaScript errors" ([string]::IsNullOrEmpty($pageErrors)) $pageErrors
            # One window at a time, so that each browser decodes on a PC not also busy with the other.
            $script:pages[$case.Name].Dispose(); $script:pages.Remove($case.Name)
            Invoke-RestMethod "http://127.0.0.1:$DebugPort/json/close/$($tab.id)" | Out-Null
            $tabs.Remove($case.Name)
            Use-Page 'main'
        }
    }
    finally {
        foreach ($name in @($tabs.Keys)) {
            if ($script:pages[$name]) { $script:pages[$name].Dispose(); $script:pages.Remove($name) }
            Invoke-RestMethod "http://127.0.0.1:$DebugPort/json/close/$($tabs[$name].id)" | Out-Null
        }
        Use-Page 'main'
        Start-Capture @('--stop', '--port', $port) -Wait | Out-Null
        $process.WaitForExit(15000) | Out-Null
    }
}

# Opens a page in a tab of its own and attaches to it under a name; returns the tab, or null (and a
# failed check) if the page did not open.
function Open-Tab([string]$name, [string]$url, [string]$urlPattern) {
    $tab = Invoke-RestMethod -Method Put "http://127.0.0.1:$DebugPort/json/new?$([Uri]::EscapeDataString($url))"
    if (Connect-Page $name $urlPattern) { return $tab }
    Assert-That "the $name window opens" $false
    Invoke-RestMethod "http://127.0.0.1:$DebugPort/json/close/$($tab.id)" | Out-Null
    return $null
}

# Checks VP8 for viewers (--video-mode vp8) on a capture client of its own, recording the screens:
# a window that follows the capture client plays every screen over WebRTC in VP8 (the codec its
# browser reports) while a window that asks for H.264 plays H.264 at the same time; each stream's
# VP8 encoder starts for the first VP8 viewer and stops 10 s after the last; a browser that cannot
# play H.264 (Edge made to say so here) takes VP8 for itself when the capture client sends H.264;
# and the recording is H.264 at each screen's full size, as if nobody watched. At 15 fps and at
# most 1280 wide, so that three windows of Edge, which decodes VP8 in software, keep up on a busy PC.
function Test-Vp8 {
    Write-Host 'VP8 for viewers (--video-mode vp8)'
    $port = $CapturePort + 6
    $root = "http://localhost:$port/"
    $folder = Join-Path $work 'vp8'
    $log = Join-Path $work 'vp8.log'
    $process = Start-Capture @('--config', $config, '--port', $port, '--layout', 'separate', '--video-mode', 'vp8', '--fps', '15', '--max-width', '1280', '--output-dir', $folder, '-o', 'vp8.mp4', '--stats', '0', '--duration', '240', '--token', $token, '--encoder', $Encoder) $log
    $script:processes += $process
    $tabs = @{}
    $streams = @()
    $playing = { param($codec) "$stats.tiles.length === $($streams.Count) && $stats.tiles.every(id => $stats.sources[id]?.codec?.startsWith('$codec') && $stats.sources[id].framesPerSecond > 5)" }
    try {
        Wait-Port $port $process
        $tabs['vp8-follows'] = Open-Tab 'vp8-follows' "$($root)?token=$token" "$($root)?token=*"
        if (-not $tabs['vp8-follows']) { return }
        Assert-Eventually 'the capture client offers VP8, and sends it' "${state}?.video.mode === 'vp8' && $state.video.modes.includes('vp8') && $state.sources.length > 0" 20
        $streams = @(Get-Js "$state.sources.map(s => JSON.stringify({ id: s.id, width: s.videoWidth, height: s.videoHeight }))" | ForEach-Object { $_ | ConvertFrom-Json })
        Assert-Eventually 'a window that follows it plays every screen over WebRTC in VP8, as its browser reports' "${stats}?.mode === 'vp8' && $(& $playing 'VP8') && $stats.tiles.every(id => $stats.sources[id].framesDecoded > 20)" 40
        Assert-Eventually 'its tiles say VP8' "[...document.querySelectorAll('.tile-info')].every(info => info.textContent.includes('VP8'))" 10
        Assert-That "the Video panel says VP8" ((Get-Js "$stats.video.codec") -eq 'VP8') (Get-Js "$stats.video.codec")

        $tabs['vp8-h264'] = Open-Tab 'vp8-h264' "$($root)?video=h264&token=$token" "$($root)?video=h264*"
        if ($tabs['vp8-h264']) {
            Assert-Eventually 'a window that asks for H.264 plays every screen in H.264 at the same time' "${stats}?.mode === 'h264' && $(& $playing 'H.264')" 60
        }
        Use-Page 'vp8-follows'
        $decoded = [int](Get-Js "$stats.tiles.reduce((sum, id) => sum + $stats.sources[id].framesDecoded, 0)")
        Start-Sleep -Seconds 3
        $later = [int](Get-Js "$stats.tiles.reduce((sum, id) => sum + $stats.sources[id].framesDecoded, 0)")
        Assert-That 'and the VP8 window goes on playing VP8 meanwhile' ($later -ge $decoded + 10 -and (Get-Js "$stats.tiles.every(id => $stats.sources[id].codec === 'VP8')")) "$decoded frames decoded, then $later 3 s later"
        $metrics = (Invoke-WebRequest "$($root)metrics?token=$token" -UseBasicParsing).Content
        Assert-That 'the metrics have a VP8 encoder running for each stream' (@($streams | Where-Object { $metrics -match "capture_vp8_encoder\{stream=`"$($_.id)`"\} 1" }).Count -eq $streams.Count) (@($metrics -split "`n" | Select-String 'capture_vp8_encoder') -join ' / ')

        # The H.264 window has shown what it is for: closed, so that Edge (on a busy PC) has two windows to keep up with from here.
        if ($script:pages['vp8-h264']) {
            Use-Page 'vp8-h264'
            $pageErrors = Get-Js 'captureViewer.errors.join(" / ")'
            Assert-That 'the vp8-h264 page had no JavaScript errors' ([string]::IsNullOrEmpty($pageErrors)) $pageErrors
            $script:pages['vp8-h264'].Dispose()
            $script:pages.Remove('vp8-h264')
            Invoke-RestMethod "http://127.0.0.1:$DebugPort/json/close/$($tabs['vp8-h264'].id)" | Out-Null
            $tabs.Remove('vp8-h264')
        }

        # Edge made to say it cannot receive H.264, as a browser without it would.
        $tabs['vp8-noh264'] = Open-Tab 'vp8-noh264' "$($root)?noh264&token=$token" "$($root)?noh264*"
        if ($tabs['vp8-noh264']) {
            Get-Js "(() => { const own = RTCRtpReceiver.getCapabilities.bind(RTCRtpReceiver); RTCRtpReceiver.getCapabilities = (kind) => { const found = own(kind); return kind === 'video' ? { ...found, codecs: found.codecs.filter(c => c.mimeType.toLowerCase() !== 'video/h264') } : found; }; return true; })()" | Out-Null
            Use-Page 'vp8-follows'
            Set-Field 'video-mode' 'h264'
            $failed = $script:failures
            Assert-Eventually 'switched to H.264 for everyone, the window that followed VP8 plays H.264' "$state.video.mode === 'h264' && $stats.mode === 'h264' && $(& $playing 'H.264')" 90
            if ($script:failures -gt $failed) {
                Write-Host "        $(Get-Js "JSON.stringify({ server: ${state}?.video.mode, page: ${stats}?.mode, session: ${stats}?.webrtcSession, state: ${stats}?.state, sources: Object.fromEntries(Object.entries(${stats}?.sources ?? {}).map(([id, s]) => [id, [s.codec, s.framesPerSecond]])) })")"
            }
            Use-Page 'vp8-noh264'
            Assert-Eventually 'a browser that cannot play H.264 takes VP8 for itself instead, and says why' "${stats}?.mode === 'vp8' && $(& $playing 'VP8') && document.getElementById('log').textContent.includes('cannot play H.264 over WebRTC')" 60
            foreach ($name in @('vp8-follows', 'vp8-noh264')) {
                if ($script:pages[$name]) {
                    Use-Page $name
                    $pageErrors = Get-Js 'captureViewer.errors.join(" / ")'
                    Assert-That "the $name page had no JavaScript errors" ([string]::IsNullOrEmpty($pageErrors)) $pageErrors
                }
            }

            # Its last VP8 viewer gone, each stream's VP8 encoder stops 10 s later.
            $script:pages['vp8-noh264'].Dispose()
            $script:pages.Remove('vp8-noh264')
            Invoke-RestMethod "http://127.0.0.1:$DebugPort/json/close/$($tabs['vp8-noh264'].id)" | Out-Null
            $tabs.Remove('vp8-noh264')
            $deadline = (Get-Date).AddSeconds(30)
            do {
                Start-Sleep -Milliseconds 500
                $stopped = @(Get-Content $log | Select-String -SimpleMatch 'its VP8 encoder stops').Count
            } while ($stopped -lt $streams.Count -and (Get-Date) -lt $deadline)
            Assert-That 'with no VP8 viewer left, each VP8 encoder stops, and the log says so' ($stopped -eq $streams.Count) "$stopped of $($streams.Count) stopped"
        }
    }
    finally {
        foreach ($name in @($tabs.Keys)) {
            if ($script:pages[$name]) { $script:pages[$name].Dispose(); $script:pages.Remove($name) }
            Invoke-RestMethod "http://127.0.0.1:$DebugPort/json/close/$($tabs[$name].id)" | Out-Null
        }
        Use-Page 'main'
        Start-Capture @('--stop', '--port', $port) -Wait | Out-Null
        $process.WaitForExit(15000) | Out-Null
    }

    $lines = @(Get-Content $log)
    Assert-That 'the log says when each stream''s VP8 encoder starts' (@($lines | Select-String -SimpleMatch 'a VP8 encoder starts for the viewers that get VP8').Count -ge $streams.Count) (@($lines | Select-String 'VP8') -join ' / ')
    foreach ($stream in $streams) {
        $recording = Get-ChildItem $folder -Filter "*$($stream.id)*.mp4" -ErrorAction SilentlyContinue | Select-Object -First 1
        $size = if ($recording) { Get-Mp4VideoSize $recording.FullName } else { $null }
        Assert-That "the recording of $($stream.id) is H.264 at its full size, as if nobody watched" ($size -and $size.Width -eq $stream.width -and $size.Height -eq $stream.height) "recording $($recording.Name): $($size.Width)x$($size.Height); the stream $($stream.width)x$($stream.height)"
    }
}

# Checks the GPU path (--gpu-path on) on two capture clients of their own, side by side, recording
# screen 1 with the same white redaction in its top-left corner: one keeps the pictures on the GPU
# all the way to the encoder (the software encoder here, which Media Foundation reads each surface
# back for), the other is the CPU path (--gpu-path off). The first says its pictures take the GPU
# path, the redaction is in its video, and its video is the CPU path's, cell by cell; its recording
# is saved at the screen's size.
function Test-GpuPath {
    Write-Host 'The GPU path (--gpu-path on), against the CPU path'
    $runs = @(@{ Name = 'gpu-on'; Mode = 'on'; Port = $CapturePort + 3 }, @{ Name = 'gpu-off'; Mode = 'off'; Port = $CapturePort + 4 })
    $video = ".tile[data-source='screen1'] video"
    # The average of red, green and blue in each cell of an 8 x 8 grid over the video, every fourth pixel.
    $cells = "(() => { const v = document.querySelector(`"$video`"); if (!v || !v.videoWidth) return ''; const c = document.createElement('canvas'); c.width = v.videoWidth; c.height = v.videoHeight; " +
             "const g = c.getContext('2d'); g.drawImage(v, 0, 0); const d = g.getImageData(0, 0, c.width, c.height).data; const out = []; " +
             "for (let cy = 0; cy < 8; cy++) for (let cx = 0; cx < 8; cx++) { let s = 0, k = 0; " +
             "for (let y = Math.floor(cy * c.height / 8); y < Math.floor((cy + 1) * c.height / 8); y += 4) for (let x = Math.floor(cx * c.width / 8); x < Math.floor((cx + 1) * c.width / 8); x += 4) { const i = (y * c.width + x) * 4; s += d[i] + d[i + 1] + d[i + 2]; k += 3; } " +
             "out.push(s / k); } return out.join(' '); })()"
    # Red, green and blue added up at points inside the redaction (400 x 300 desktop pixels from the
    # screen's corner, "REDACTED" across its middle): a tenth of the way in from its corners.
    $inBox = "(() => { const v = document.querySelector(`"$video`"); const s = $state.sources.find(s => s.id === 'screen1'); const c = document.createElement('canvas'); c.width = v.videoWidth; c.height = v.videoHeight; " +
             "const g = c.getContext('2d'); g.drawImage(v, 0, 0); const f = c.width / s.width; " +
             "return [[40, 30], [360, 30], [40, 270], [360, 270]].map(([x, y]) => { const d = g.getImageData(Math.round(x * f), Math.round(y * f), 1, 1).data; return d[0] + d[1] + d[2]; }).join(' '); })()"
    $tabs = @()
    try {
        foreach ($run in $runs) {
            $run.Folder = Join-Path $work $run.Name
            $run.Log = Join-Path $work "$($run.Name).log"
            $run.Process = Start-Capture @('--config', $config, '--port', $run.Port, '--layout', 'separate', '--screens', '1', '--no-audio', '--redact', '1:0,0,400,300/white', '--gpu-path', $run.Mode, '--output-dir', $run.Folder, '-o', 'gpu.mp4', '--stats', '1', '--duration', '180', '--token', $token, '--encoder', 'software') $run.Log
            $script:processes += $run.Process
        }

        foreach ($run in $runs) {
            Wait-Port $run.Port $run.Process
            $url = "http://localhost:$($run.Port)/?token=$token"
            $tabs += Invoke-RestMethod -Method Put "http://127.0.0.1:$DebugPort/json/new?$([Uri]::EscapeDataString($url))"
            if (-not (Connect-Page $run.Name "http://localhost:$($run.Port)/?token=*")) { throw "The viewer page of the capture client with --gpu-path $($run.Mode) did not open." }
            Assert-Eventually "with --gpu-path $($run.Mode) the page plays screen 1" "${stats}?.sources?.screen1?.framesDecoded > 20" 30
        }

        Use-Page 'gpu-on'
        Assert-Eventually 'with --gpu-path on, the state says screen 1''s pictures take the GPU path' "$state.sources.find(s => s.id === 'screen1').gpuPath === true" 15
        $gpuSource = Get-Js "JSON.stringify($state.sources.find(s => s.id === 'screen1'))" | ConvertFrom-Json
        $box = @((Get-Js $inBox) -split ' ' | ForEach-Object { [int]$_ })
        Assert-That 'the redaction is in the video of the GPU path: white at each of its corners' ($box.Count -eq 4 -and -not ($box | Where-Object { $_ -lt 700 })) "red + green + blue at its corners: $($box -join ', ')"
        Use-Page 'gpu-off'
        Assert-That 'with --gpu-path off, the pictures take the CPU path' ((Get-Js "$state.sources.find(s => s.id === 'screen1').gpuPath") -eq $false)

        # The same screen through either path: the cells' averages agree, but for what changed on the
        # screen between the two looks (a few tries), H.264 and colour conversion.
        $difference = [double]::MaxValue
        for ($try = 0; $try -lt 5 -and $difference -gt 4; $try++) {
            Use-Page 'gpu-on'
            $on = @((Get-Js $cells) -split ' ' | ForEach-Object { [double]$_ })
            Use-Page 'gpu-off'
            $off = @((Get-Js $cells) -split ' ' | ForEach-Object { [double]$_ })
            if ($on.Count -eq 64 -and $off.Count -eq 64) {
                $difference = (0..63 | ForEach-Object { [Math]::Abs($on[$_] - $off[$_]) } | Measure-Object -Average).Average
            }
            if ($difference -gt 4) { Start-Sleep -Milliseconds 500 }
        }
        Assert-That 'the video of the GPU path is the CPU path''s, cell by cell' ($difference -le 4) "they differ by $([Math]::Round($difference, 1)) levels on average"
    }
    finally {
        foreach ($run in $runs) {
            if ($script:pages[$run.Name]) { $script:pages[$run.Name].Dispose(); $script:pages.Remove($run.Name) }
        }
        foreach ($tab in $tabs) { Invoke-RestMethod "http://127.0.0.1:$DebugPort/json/close/$($tab.id)" | Out-Null }
        Use-Page 'main'
        foreach ($run in $runs) {
            Start-Capture @('--stop', '--port', $run.Port) -Wait | Out-Null
            $run.Process.WaitForExit(15000) | Out-Null
        }
    }

    $gpu = $runs[0]
    $lines = @(Get-Content $gpu.Log)
    Assert-That 'its log says once that screen 1''s pictures go to the encoder on the GPU, and nothing failed' (@($lines | Select-String -SimpleMatch 'Screen 1: its pictures go to the H.264 encoder on the GPU').Count -eq 1 -and -not ($lines | Select-String 'GPU path (failed|cannot be used)|cannot be put together on the GPU')) (@($lines | Select-String 'GPU') -join ' / ')
    Assert-That 'its status lines count pictures on the GPU path' ([bool]($lines | Select-String 'screen1 .*GPU path \d'))
    $recording = Get-ChildItem $gpu.Folder -Filter '*.mp4' -ErrorAction SilentlyContinue | Select-Object -First 1
    $size = if ($recording) { Get-Mp4VideoSize $recording.FullName } else { $null }
    Assert-That 'its recording is saved, with screen 1 at its size' ($gpu.Process.ExitCode -eq 0 -and $size -and $gpuSource -and $size.Width -eq $gpuSource.videoWidth -and $size.Height -eq $gpuSource.videoHeight) "exit code $($gpu.Process.ExitCode); $($recording.Name): $($size.Width)x$($size.Height); the stream $($gpuSource.videoWidth)x$($gpuSource.videoHeight)"
}

# Checks a window's own picture (--window-source window) on a capture client of its own: a window
# this script opens, blue, with another of its own (green) in front of it, is streamed as itself,
# never as what covers it, and the state and the log say how. The two windows are a PowerShell
# process of the script's own, shown without being activated (the person at the PC keeps their
# focus), and closed at the end; no other window is touched.
function Test-WindowSource {
    Write-Host 'A window''s own picture (--window-source window), with a window in front of it'
    $title = "capture-e2e-window-$([Guid]::NewGuid().ToString('N').Substring(0, 8))" # no spaces: Start-Process passes its arguments as they are
    $windowsScript = Join-Path $work 'windows.ps1'
    Set-Content -Path $windowsScript -Value @'
param([string]$Title)
# The window to capture, blue, and a green one right in front of it. Neither is activated. The
# green one is not the blue one's: Windows 10 puts a window's own dialogs in its picture while
# they lie within it. They close when this process ends, after two minutes at the latest.
Add-Type -AssemblyName System.Windows.Forms
Add-Type -Namespace CaptureEndToEnd -Name Native -MemberDefinition @"
[DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr window, int command);
[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
"@
$target = [System.Windows.Forms.Form]@{ Text = $Title; StartPosition = 'Manual'; Location = [System.Drawing.Point]::new(160, 160); Size = [System.Drawing.Size]::new(420, 320); BackColor = [System.Drawing.Color]::FromArgb(0x20, 0x80, 0xC0) }
$cover = [System.Windows.Forms.Form]@{ Text = "$Title cover"; StartPosition = 'Manual'; Location = [System.Drawing.Point]::new(160, 160); Size = [System.Drawing.Size]::new(420, 320); FormBorderStyle = 'None'; ShowInTaskbar = $false; BackColor = [System.Drawing.Color]::FromArgb(0x10, 0xE0, 0x10) }
foreach ($form in $target, $cover) { [CaptureEndToEnd.Native]::ShowWindow($form.Handle, 4) | Out-Null } # SW_SHOWNOACTIVATE
[CaptureEndToEnd.Native]::SetWindowPos($target.Handle, $cover.Handle, 0, 0, 0, 0, 0x13) | Out-Null # right behind it: SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE
$timer = [System.Windows.Forms.Timer]@{ Interval = 120000 }
$timer.add_Tick({ [System.Windows.Forms.Application]::ExitThread() })
$timer.Start()
[System.Windows.Forms.Application]::Run()
'@
    $windows = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList @('-NoProfile', '-File', "`"$windowsScript`"", '-Title', "`"$title`"") -PassThru -WindowStyle Hidden
    $script:processes += $windows
    $port = $CapturePort + 5
    $log = Join-Path $work 'window.log'
    $process = $null
    $tab = $null
    try {
        Add-Type -Namespace CaptureEndToEnd -Name Windows -MemberDefinition @'
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowW(string className, string title);
[DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr window, uint command);
'@
        $deadline = (Get-Date).AddSeconds(30)
        $target = $cover = [IntPtr]::Zero
        while (($target -eq [IntPtr]::Zero -or $cover -eq [IntPtr]::Zero) -and (Get-Date) -lt $deadline) {
            Start-Sleep -Milliseconds 200
            $target = [CaptureEndToEnd.Windows]::FindWindowW([NullString]::Value, $title)
            $cover = [CaptureEndToEnd.Windows]::FindWindowW([NullString]::Value, "$title cover")
        }
        if ($target -eq [IntPtr]::Zero -or $cover -eq [IntPtr]::Zero) { throw 'The windows to capture did not open.' }

        # Further down the order of windows from the green one (GW_HWNDNEXT), the blue one: it is behind it.
        $behind = $false
        for ($window = [CaptureEndToEnd.Windows]::GetWindow($cover, 2); $window -ne [IntPtr]::Zero -and -not $behind; $window = [CaptureEndToEnd.Windows]::GetWindow($window, 2)) { $behind = $window -eq $target }
        Assert-That 'the window to capture is behind another window, over all of it' $behind

        $process = Start-Capture @('--config', $config, '--port', $port, '--window', $title, '--window-source', 'window', '--no-record', '--output-dir', (Join-Path $work 'window'), '--no-audio', '--stats', '0', '--duration', '120', '--token', $token, '--encoder', 'software') $log
        $script:processes += $process
        Wait-Port $port $process
        $url = "http://localhost:$port/?token=$token"
        $tab = Invoke-RestMethod -Method Put "http://127.0.0.1:$DebugPort/json/new?$([Uri]::EscapeDataString($url))"
        if (-not (Connect-Page 'window' "http://localhost:$port/?token=*")) { throw 'The viewer page of the capture client with --window-source window did not open.' }
        Assert-Eventually 'the page plays the window''s stream' "${stats}?.sources?.window?.framesDecoded > 10" 30
        $method = Get-Js "$state.sources.find(s => s.id === 'window').capture"
        Assert-That 'the state says it is the window''s own picture' ($method -like 'Windows.Graphics.Capture*') $method

        # Below the middle of the video, in the window: its own blue, not the green of the window in front of it.
        $middle = "(() => { const v = document.querySelector(`".tile[data-source='window'] video`"); if (!v || !v.videoWidth) return ''; const c = document.createElement('canvas'); c.width = v.videoWidth; c.height = v.videoHeight; " +
                  "const g = c.getContext('2d'); g.drawImage(v, 0, 0); const d = g.getImageData(Math.round(c.width / 2), Math.round(c.height * 0.6), 1, 1).data; return [d[0], d[1], d[2]].join(' '); })()"
        $color = @()
        for ($try = 0; $try -lt 20; $try++) {
            $color = @((Get-Js $middle) -split ' ' | Where-Object { $_ } | ForEach-Object { [int]$_ })
            if ($color.Count -eq 3 -and $color[2] -gt 150 -and $color[1] -gt 90 -and $color[1] -lt 170 -and $color[0] -lt 80) { break }
            Start-Sleep -Milliseconds 250
        }
        Assert-That 'the video shows the window itself, not the window in front of it' ($color.Count -eq 3 -and $color[2] -gt 150 -and $color[1] -gt 90 -and $color[1] -lt 170 -and $color[0] -lt 80) "red, green, blue: $($color -join ', ') (the window is 32, 128, 192; the one in front 16, 224, 16)"
    }
    finally {
        if ($script:pages['window']) { $script:pages['window'].Dispose(); $script:pages.Remove('window') }
        if ($tab) { Invoke-RestMethod "http://127.0.0.1:$DebugPort/json/close/$($tab.id)" | Out-Null }
        Use-Page 'main'
        if ($process) {
            Start-Capture @('--stop', '--port', $port) -Wait | Out-Null
            $process.WaitForExit(15000) | Out-Null
        }
        Stop-Process -Id $windows.Id -Force -ErrorAction SilentlyContinue
    }

    $lines = @(Get-Content $log -ErrorAction SilentlyContinue)
    Assert-That 'its log follows the window, by its own picture, and nothing was refused' ([bool]($lines | Select-String -SimpleMatch "Following the window `"$title`"") -and [bool]($lines | Select-String -SimpleMatch 'Windows.Graphics.Capture (the window''s own picture)') -and -not ($lines | Select-String 'cannot be captured')) (@($lines | Select-String 'indow') -join ' / ')
}

# Checks that the main page had no JavaScript errors in the whole run.
function Test-NoPageErrors {
    Use-Page 'main'
    $pageErrors = Get-Js 'captureViewer.errors.join(" / ")'
    Assert-That 'the page had no JavaScript errors in the whole run' ([string]::IsNullOrEmpty($pageErrors)) $pageErrors
}

# Checks that capture --stop stops the capture client, and both exit with 0.
function Test-StopOption {
    Write-Host 'Stopping'
    $stop = Start-Capture @('--stop', '--port', $CapturePort) -Wait
    $stopped = $script:capture.WaitForExit(15000)
    Assert-That 'capture --stop stops the capture client, which exits with 0' ($stop.ExitCode -eq 0 -and $stopped -and $script:capture.ExitCode -eq 0) "--stop exit code $($stop.ExitCode); capture $(if ($stopped) { "exit code $($script:capture.ExitCode)" } else { 'still running' })"
}

Wait-QuietPc $MaxWaitMinutes
try {
    Test-MissingDevices
    Test-HelpAndDeviceList
    Test-UnattendedRecording
    Test-CopyTo
    Test-EncryptedRecording
    Test-People
    Start-Viewer
    Test-WebRtcStreams
    Test-Refusals
    Test-WebRtcRecovery
    Test-JpegViewers
    Test-ChoosingScreens
    Test-Zoom
    Test-Redactions
    Test-RedactionsAcrossScreens
    Test-PrivacyPauses
    Test-Popout
    Test-RecordingStart
    Test-Overview
    Test-RecordingPause
    Test-OverviewPaused
    Test-RecordingResume
    Test-RecordingFiles
    Test-FrameRate
    Test-BitRate
    Test-RefusedRequests
    Test-JpegMode
    if ($script:hasAudio) { Test-AudioDevices }
    Test-StreamingControl
    Test-BackToH264
    Test-DesktopLayout
    Test-Camera
    Test-NoControlError
    Test-PageHelpers
    Test-Reconnecting
    Test-CongestionControl
    Test-KeyFrameRequests
    Test-Vp8
    Test-GpuPath
    Test-WindowSource
    Test-NoPageErrors
    Test-StopOption

    foreach ($socket in $script:pages.Values) { $socket.Dispose() }
}
catch {
    # Startup failures and JavaScript exceptions end the run; they count, and get the logs shown below.
    Assert-That 'the run completed' $false $_.Exception.Message
}
finally {
    Stop-Started $script:processes
    # Edge starts helper processes of its own; they all carry the profile folder on their command line.
    Get-CimInstance Win32_Process -Filter "Name = 'msedge.exe'" | Where-Object { $_.CommandLine -like "*$work*" } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }

    Complete-Run $work @($captureLog, "$captureLog.err", (Join-Path $work 'capture-2.log'), (Join-Path $work 'capture-2.log.err'), $peopleLog, "$peopleLog.err", (Join-Path $work 'congested.log'), (Join-Path $work 'congested.log.err'), (Join-Path $work 'gpu-on.log'), (Join-Path $work 'gpu-on.log.err'), (Join-Path $work 'gpu-off.log'), (Join-Path $work 'gpu-off.log.err'), (Join-Path $work 'window.log'), (Join-Path $work 'window.log.err')) $KeepOutput
}

exit $script:failures
