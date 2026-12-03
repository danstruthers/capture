<#
.SYNOPSIS
    Connects to the capture client and leaves again, many times, and checks that it lets go of
    what each connection used.

.DESCRIPTION
    Starts capture.exe in JPEG mode without recording, then opens a few hundred WebSocket
    connections one after another, as viewers do: most read the state, choose streams, take some
    pictures, sometimes change the frame rate, and close; some close at once, mid-setup, or simply
    drop the connection. Afterwards the capture client's handles, threads and memory must be about
    where they were after a short warm-up, and it must count no clients left over.

    Needs a build (dotnet build) and an interactive desktop session; no browser.
    Exits with the number of failed checks.

.EXAMPLE
    dotnet build; ./tests/Churn.ps1
#>
#Requires -Version 7
[CmdletBinding()]
param(
    [string]$Configuration = 'Debug',
    [int]$Port = 8093,
    [int]$Connections = 200,

    # How much the counts may grow over the run: a little is the runtime warming up, not a leak.
    [int]$HandleMargin = 150,
    [int]$ThreadMargin = 10,
    [int]$MemoryMarginMB = 100
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$framework = ([xml](Get-Content (Join-Path $root 'src\Capture\Capture.csproj'))).Project.PropertyGroup.TargetFramework | Where-Object { $_ } | Select-Object -First 1
$captureExe = Join-Path $root "src\Capture\bin\$Configuration\$framework\capture.exe"
if (-not (Test-Path $captureExe)) { throw "$captureExe is missing. Build first (dotnet build -c $Configuration)." }

$work = Join-Path ([IO.Path]::GetTempPath()) "capture-churn-$([Guid]::NewGuid().ToString('N').Substring(0, 8))"
New-Item -ItemType Directory -Force $work | Out-Null
$config = Join-Path $work 'capture.json'
Set-Content -Path $config -Value '{}'
$token = "churn-$([Guid]::NewGuid().ToString('N'))"
$address = "ws://127.0.0.1:$Port/?token=$token"
$script:failures = 0

function Assert-That([string]$what, [bool]$condition, [string]$detail = '') {
    if ($condition) { Write-Host "  ok    $what$(if ($detail) { " ($detail)" })" }
    else { $script:failures++; Write-Host "  FAIL  $what - $detail" -ForegroundColor Red }
}

function Receive-Message([System.Net.WebSockets.ClientWebSocket]$socket, [Threading.CancellationToken]$token) {
    $buffer = [byte[]]::new(64KB)
    $data = [IO.MemoryStream]::new()
    do {
        $part = $socket.ReceiveAsync([ArraySegment[byte]]::new($buffer), $token).GetAwaiter().GetResult()
        if ($part.MessageType -eq 'Close') { return $null }
        $data.Write($buffer, 0, $part.Count)
    } while (-not $part.EndOfMessage)
    if ($part.MessageType -eq 'Text') { [Text.Encoding]::UTF8.GetString($data.ToArray()) } else { $data.ToArray() }
}

function Send-Text([System.Net.WebSockets.ClientWebSocket]$socket, [string]$text, [Threading.CancellationToken]$token) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($text)
    $socket.SendAsync([ArraySegment[byte]]::new($bytes), 'Text', $true, $token).GetAwaiter().GetResult() | Out-Null
}

# One viewer: connects, and leaves in one of the ways viewers do.
function Invoke-Visit([int]$number, [string[]]$sources) {
    $socket = [System.Net.WebSockets.ClientWebSocket]::new()
    $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(10))
    try {
        $socket.ConnectAsync([Uri]$address, $timeout.Token).GetAwaiter().GetResult() | Out-Null
        switch ($number % 5) {
            0 { $socket.Abort(); return }                                     # drops the connection at once
            1 { $socket.CloseAsync('NormalClosure', 'bye', $timeout.Token).GetAwaiter().GetResult() | Out-Null; return } # leaves before reading
        }

        Receive-Message $socket $timeout.Token | Out-Null                     # the state
        $chosen = $sources | Select-Object -First (1 + $number % $sources.Count)
        Send-Text $socket (@{ type = 'select'; sources = @($chosen); audio = ($number % 2 -eq 0) } | ConvertTo-Json -Compress) $timeout.Token
        if ($number % 10 -eq 3) {
            Send-Text $socket (@{ type = 'configure'; frameRate = (10 + 5 * ($number % 3)); id = $number } | ConvertTo-Json -Compress) $timeout.Token
        }

        for ($i = 0; $i -lt 4; $i++) { Receive-Message $socket $timeout.Token | Out-Null } # pictures, sound, states
        if ($number % 5 -eq 2) { $socket.Abort() }
        else { $socket.CloseAsync('NormalClosure', 'bye', $timeout.Token).GetAwaiter().GetResult() | Out-Null }
    }
    catch {
        # A connection the capture client closed first, or a timeout: what matters is what it holds afterwards.
    }
    finally {
        $socket.Dispose()
    }
}

function Measure-Capture([System.Diagnostics.Process]$process) {
    $process.Refresh()
    [pscustomobject]@{ Handles = $process.HandleCount; Threads = $process.Threads.Count; MemoryMB = [math]::Round($process.PrivateMemorySize64 / 1MB) }
}

function Get-State {
    $socket = [System.Net.WebSockets.ClientWebSocket]::new()
    $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(10))
    try {
        $socket.ConnectAsync([Uri]$address, $timeout.Token).GetAwaiter().GetResult() | Out-Null
        Receive-Message $socket $timeout.Token | ConvertFrom-Json
    }
    finally {
        $socket.Abort()
        $socket.Dispose()
    }
}

$capture = $null
try {
    $capture = Start-Process -FilePath $captureExe -WorkingDirectory $work -PassThru -WindowStyle Hidden `
        -ArgumentList @('--config', $config, '--port', $Port, '--token', $token, '--video-mode', 'jpeg', '--no-record', '--stats', '0', '--duration', '1800') `
        -RedirectStandardOutput (Join-Path $work 'capture.log') -RedirectStandardError (Join-Path $work 'capture.err')
    $deadline = (Get-Date).AddSeconds(30)
    $state = $null
    while (-not $state -and (Get-Date) -lt $deadline) {
        try { $state = Get-State } catch { Start-Sleep -Milliseconds 250 }
    }
    if (-not $state) { throw 'The capture client did not start listening.' }
    $sources = @($state.sources | ForEach-Object id)
    Write-Host "Capturing $($sources -join ', '); $Connections connections, one after another"

    # The first connections set things up for good (the JPEG encoders, the audio devices, the runtime's own pools).
    for ($i = 0; $i -lt 20; $i++) { Invoke-Visit $i $sources }
    Start-Sleep -Seconds 3
    $before = Measure-Capture $capture

    $started = Get-Date
    for ($i = 0; $i -lt $Connections; $i++) {
        Invoke-Visit $i $sources
        if (($i + 1) % 50 -eq 0) { Write-Host "  $($i + 1) connections" }
    }

    Start-Sleep -Seconds 5 # the last closes, and the devices nobody watches any more, take a moment
    $after = Measure-Capture $capture
    $state = Get-State
    Write-Host "Before: $before"
    Write-Host "After:  $after ($([math]::Round(((Get-Date) - $started).TotalSeconds)) s)"

    Assert-That 'the capture client is still running' (-not $capture.HasExited)
    Assert-That 'no client is left over' ($state.streaming.clients -eq 1) "it counts $($state.streaming.clients), this one included"
    Assert-That 'nothing is being captured for nobody' (-not ($state.sources | Where-Object capturing)) "capturing: $(($state.sources | Where-Object capturing | ForEach-Object id) -join ', ')"
    Assert-That "handles stay within $HandleMargin of where they were" ($after.Handles - $before.Handles -le $HandleMargin) "$($before.Handles) -> $($after.Handles)"
    Assert-That "threads stay within $ThreadMargin of where they were" ($after.Threads - $before.Threads -le $ThreadMargin) "$($before.Threads) -> $($after.Threads)"
    Assert-That "memory stays within $MemoryMarginMB MB of where it was" ($after.MemoryMB - $before.MemoryMB -le $MemoryMarginMB) "$($before.MemoryMB) MB -> $($after.MemoryMB) MB"
}
catch {
    Assert-That 'the run completed' $false $_.Exception.Message
}
finally {
    if ($capture -and -not $capture.HasExited) { Stop-Process -Id $capture.Id -Force -ErrorAction SilentlyContinue }
    if ($script:failures -gt 0) {
        Write-Host "--- capture.log ---"
        Get-Content (Join-Path $work 'capture.log') -ErrorAction SilentlyContinue | Select-Object -Last 40 | Write-Host
        Write-Host "Output kept in $work"
    }
    else {
        Start-Sleep -Milliseconds 500
        Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host $(if ($script:failures -eq 0) { 'All checks passed.' } else { "$script:failures check(s) failed." })
exit $script:failures
