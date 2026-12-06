# What the PowerShell test scripts (EndToEnd.ps1, Churn.ps1) share. Dot-source it from a script
# that has $Configuration; its functions then run in that script's scope, and count failures in
# its $script:failures. Start-Capture runs $script:captureExe in $script:work, which the script
# sets from Get-CaptureExe and New-WorkFolder.

$script:root = Split-Path -Parent $PSScriptRoot
$script:failures = 0

# The capture client as built: the build puts it in a folder named after its target framework.
function Get-CaptureExe([string]$configuration) {
    $project = Join-Path $script:root 'src\Capture\Capture.csproj'
    $framework = ([xml](Get-Content $project)).Project.PropertyGroup.TargetFramework | Where-Object { $_ } | Select-Object -First 1
    $exe = Join-Path $script:root "src\Capture\bin\$configuration\$framework\capture.exe"
    if (-not (Test-Path $exe)) { throw "$exe is missing. Build the solution first (dotnet build -c $configuration)." }
    return $exe
}

# A new folder under the temp directory for a run's files, with a capture.json of its own in it, so
# that a local capture.json cannot change what is tested. It turns the tray icon off: a capture
# client the script ends by force would leave its icon behind until the mouse passes over it (a
# check turns it on for a run that ends by itself).
function New-WorkFolder([string]$name) {
    $work = Join-Path ([IO.Path]::GetTempPath()) "$name-$([Guid]::NewGuid().ToString('N').Substring(0, 8))"
    New-Item -ItemType Directory -Force $work | Out-Null
    Set-Content -Path (Join-Path $work 'capture.json') -Value '{ "tray": false }'
    return $work
}

# One check's outcome, as a line: "  ok    what" or "  FAIL  what - detail", counted in $script:failures.
function Assert-That([string]$what, [bool]$condition, [string]$detail = '') {
    if ($condition) {
        Write-Host "  ok    $what"
    }
    else {
        $script:failures++
        Write-Host "  FAIL  $what$(if ($detail) { " - $detail" })" -ForegroundColor Red
    }
}

# Starts the capture client in the work folder, in a hidden window, and returns its process. With a
# log, what it prints goes there and its errors to the log's name with .err added; with -Wait, it
# returns once the capture client has exited.
function Start-Capture([string[]]$arguments, [string]$log, [switch]$wait) {
    $options = @{ FilePath = $script:captureExe; WorkingDirectory = $script:work; ArgumentList = $arguments; PassThru = $true; WindowStyle = 'Hidden'; Wait = $wait.IsPresent }
    if ($log) {
        $options.RedirectStandardOutput = $log
        $options.RedirectStandardError = "$log.err"
    }
    Start-Process @options
}

# Waits for a process to listen on a port. Generous: on a busy machine the capture client can take
# a good while to start. Gives up at once if the process has exited.
function Wait-Port([int]$port, [System.Diagnostics.Process]$process, [int]$timeoutSeconds = 60, [string]$address = '127.0.0.1') {
    $deadline = (Get-Date).AddSeconds($timeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if ($process -and $process.HasExited) { throw "$($process.ProcessName) exited with code $($process.ExitCode) before listening on port $port." }
        $client = [System.Net.Sockets.TcpClient]::new()
        try { $client.Connect($address, $port); return } catch { Start-Sleep -Milliseconds 200 } finally { $client.Dispose() }
    }
    throw "Nothing started listening on port $port within $timeoutSeconds s."
}

# Ends, by force, those of the processes the script started that are still running.
function Stop-Started([System.Diagnostics.Process[]]$processes) {
    foreach ($process in $processes) {
        if ($process -and -not $process.HasExited) { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue }
    }
}

# A WebSocket connected to the address. With an origin, it says it comes from there, as a browser
# page from there would; without one, it sends no Origin at all.
function Connect-WebSocket([string]$url, [Threading.CancellationToken]$token, [string]$origin) {
    $socket = [System.Net.WebSockets.ClientWebSocket]::new()
    if ($origin) { $socket.Options.SetRequestHeader('Origin', $origin) }
    try {
        $socket.ConnectAsync([Uri]$url, $token).GetAwaiter().GetResult() | Out-Null
        return $socket
    }
    catch {
        $socket.Dispose()
        throw
    }
}

# Sends one whole WebSocket text message.
function Send-Text([System.Net.WebSockets.WebSocket]$socket, [string]$text, [Threading.CancellationToken]$token) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($text)
    $socket.SendAsync([ArraySegment[byte]]::new($bytes), 'Text', $true, $token).GetAwaiter().GetResult() | Out-Null
}

# One whole WebSocket message, however many frames it came in: text as a string, binary as bytes;
# $null when the other side closed the connection.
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

# Ends a run: with failures, shows the end of each log that has anything in it and keeps the work
# folder; otherwise deletes it (unless $keep). Then says how it went.
function Complete-Run([string]$work, [string[]]$logs, [bool]$keep = $false) {
    if ($script:failures -gt 0) {
        foreach ($log in $logs) {
            if ((Test-Path $log) -and (Get-Item $log).Length -gt 0) {
                Write-Host "--- $(Split-Path -Leaf $log) ---"
                Get-Content $log | Select-Object -Last 40 | Write-Host
            }
        }
    }

    if ($keep -or $script:failures -gt 0) {
        Write-Host "Output kept in $work"
    }
    else {
        Start-Sleep -Milliseconds 500 # the processes' last writes
        Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    }

    Write-Host $(if ($script:failures -eq 0) { 'All checks passed.' } else { "$script:failures check(s) failed." })
}
