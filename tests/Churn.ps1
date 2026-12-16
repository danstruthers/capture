<#
.SYNOPSIS
    Connects to the capture client and leaves again, many times, and checks that it lets go of
    what each connection used.

.DESCRIPTION
    Starts capture.exe in JPEG mode, recording the screens with their pictures on the GPU path
    (--gpu-path on, unless -GpuPath off, which records nothing), then opens a few hundred WebSocket
    connections one after another, as viewers do: most read the state, choose streams, take some
    pictures, sometimes change the frame rate, and close; some close at once, mid-setup, or simply
    drop the connection. Afterwards the capture client's handles, threads and memory must be about
    where they were after a short warm-up, and it must count no clients left over: the GPU path's
    textures and pools included, as JPEG viewers have its pictures read back and frame rate changes
    replace the encoder.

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

    # --gpu-path for the run: on records the screens with their pictures on the GPU path; off records
    # nothing, and the screens are captured only for the viewers.
    [ValidateSet('on', 'off')]
    [string]$GpuPath = 'on',

    # How much the counts may grow over the run: a little is the runtime warming up, not a leak.
    [int]$HandleMargin = 150,
    [int]$ThreadMargin = 10,
    [int]$MemoryMarginMB = 100,

    # How long to wait, at most, for other programs to leave the PC under 60% busy before starting
    # (0: not at all). A failed check says how busy the PC was, whatever this is.
    [int]$MaxWaitMinutes = 10
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'TestCommon.ps1')
$captureExe = Get-CaptureExe $Configuration
$work = New-WorkFolder 'capture-churn'
$config = Join-Path $work 'capture.json'
$log = Join-Path $work 'capture.log'
$token = "churn-$([Guid]::NewGuid().ToString('N'))"
$address = "ws://127.0.0.1:$Port/?token=$token"

# One viewer: connects, and leaves in one of the ways viewers do.
function Invoke-Visit([int]$number, [string[]]$sources) {
    $socket = $null
    $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(10))
    try {
        $socket = Connect-WebSocket $address $timeout.Token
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
        if ($socket) { $socket.Dispose() }
    }
}

function Measure-Capture([System.Diagnostics.Process]$process) {
    $process.Refresh()
    [pscustomobject]@{ Handles = $process.HandleCount; Threads = $process.Threads.Count; MemoryMB = [math]::Round($process.PrivateMemorySize64 / 1MB) }
}

function Get-State {
    $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(10))
    $socket = Connect-WebSocket $address $timeout.Token
    try {
        Receive-Message $socket $timeout.Token | ConvertFrom-Json
    }
    finally {
        $socket.Abort()
        $socket.Dispose()
    }
}

Wait-QuietPc $MaxWaitMinutes
$capture = $null
try {
    $recording = if ($GpuPath -eq 'on') { @('--record', '--gpu-path', 'on', '--no-audio', '--output-dir', (Join-Path $work 'recordings')) } else { @('--no-record', '--gpu-path', 'off') }
    $capture = Start-Capture (@('--config', $config, '--port', $Port, '--token', $token, '--video-mode', 'jpeg', '--stats', '0', '--duration', '1800') + $recording) $log
    Wait-Port $Port $capture 30
    $state = Get-State
    $sources = @($state.sources | ForEach-Object id)
    Write-Host "Capturing $($sources -join ', ') (--gpu-path $GpuPath); $Connections connections, one after another"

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
    if ($GpuPath -eq 'on') {
        # Recorded all along: every screen is captured, its pictures on the GPU path.
        $offGpu = @($state.sources | Where-Object { $_.kind -ne 'camera' -and -not $_.gpuPath } | ForEach-Object id)
        Assert-That 'the screens are recorded all along, their pictures on the GPU path' ($state.recording.state -eq 'recording' -and $offGpu.Count -eq 0) "recording $($state.recording.state); not on the GPU path: $($offGpu -join ', ')"
        $failed = @(Select-String -Path $log -Pattern 'GPU path (failed|cannot be used)|cannot be put together on the GPU')
        Assert-That 'the GPU path never failed' ($failed.Count -eq 0) ($failed -join ' / ')
    }
    else {
        Assert-That 'nothing is being captured for nobody' (-not ($state.sources | Where-Object capturing)) "capturing: $(($state.sources | Where-Object capturing | ForEach-Object id) -join ', ')"
    }
    Assert-That "handles stay within $HandleMargin of where they were" ($after.Handles - $before.Handles -le $HandleMargin) "$($before.Handles) -> $($after.Handles)"
    Assert-That "threads stay within $ThreadMargin of where they were" ($after.Threads - $before.Threads -le $ThreadMargin) "$($before.Threads) -> $($after.Threads)"
    Assert-That "memory stays within $MemoryMarginMB MB of where it was" ($after.MemoryMB - $before.MemoryMB -le $MemoryMarginMB) "$($before.MemoryMB) MB -> $($after.MemoryMB) MB"
}
catch {
    Assert-That 'the run completed' $false $_.Exception.Message
}
finally {
    Stop-Started $capture
    Complete-Run $work @($log, "$log.err")
}

exit $script:failures
