# What the PowerShell test scripts (EndToEnd.ps1, Churn.ps1) share. Dot-source it from a script
# that has $Configuration; its functions then run in that script's scope, and count failures in
# its $script:failures.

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
function Write-Result([bool]$passed, [string]$what, [string]$detail = '') {
    if ($passed) {
        Write-Host "  ok    $what"
    }
    else {
        $script:failures++
        Write-Host "  FAIL  $what$(if ($detail) { " - $detail" })" -ForegroundColor Red
    }
}

function Assert-That([string]$what, [bool]$condition, [string]$detail = '') { Write-Result $condition $what $detail }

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
