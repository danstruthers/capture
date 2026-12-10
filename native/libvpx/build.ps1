<#
.SYNOPSIS
Builds the libvpx that the program ships, x64\vpx.dll, for VP8 to viewers.

.DESCRIPTION
libvpx 1.17.0, with VP8 only (no VP9), built by vcpkg at a fixed commit with the recipe in port\
(vcpkg's own for 1.16.0, made 1.17.0 and VP8 only) as a static library with the C runtime built
in (/MT), then linked into a DLL that exports libvpx's public functions (its own export lists).
The DLL so needs no Visual C++ runtime on the PC: it imports from KERNEL32.dll alone, which the
script checks. It needs Git and Visual Studio 2022 or later with the C++ desktop workload; vcpkg
fetches the rest (MSYS2's make and perl, and NASM) into the work folder. It takes about 15
minutes the first time.

It writes, beside this script, x64\vpx.dll, x64\layout.txt (what layout.c prints: the structs as
these headers lay them out, which Vp8EncoderTests checks Interop\Vpx.cs against), and libvpx's
LICENSE and PATENTS, which go with the DLL wherever it goes. Commit them together.

.PARAMETER Work
Where vcpkg, the sources and the build go; kept between runs, so a second run is quick.
#>
param([string]$Work = (Join-Path ([IO.Path]::GetTempPath()) 'capture-libvpx'))

$ErrorActionPreference = 'Stop'
$vcpkgCommit = '1b8684647ee9b939927db3af292056024fdf68f9' # vcpkg master on 2026-12-10
$triplet = 'x64-windows-static-release'
$output = Join-Path $PSScriptRoot 'x64'

function Invoke-Checked([string]$what, [scriptblock]$command) {
    & $command
    if ($LASTEXITCODE -ne 0) { throw "$what failed (exit code $LASTEXITCODE)." }
}

New-Item -ItemType Directory -Force $Work, $output | Out-Null

# vcpkg, at the commit this was built with.
$vcpkg = Join-Path $Work 'vcpkg'
if (-not (Test-Path (Join-Path $vcpkg '.git'))) {
    Invoke-Checked 'git init' { git init -q $vcpkg }
}
if ((git -C $vcpkg rev-parse HEAD 2>$null) -ne $vcpkgCommit) {
    Invoke-Checked 'Fetching vcpkg' { git -C $vcpkg fetch -q --depth 1 https://github.com/microsoft/vcpkg $vcpkgCommit }
    Invoke-Checked 'Checking out vcpkg' { git -C $vcpkg checkout -q --detach FETCH_HEAD }
}
if (-not (Test-Path (Join-Path $vcpkg 'vcpkg.exe'))) {
    Invoke-Checked 'Bootstrapping vcpkg' { & (Join-Path $vcpkg 'bootstrap-vcpkg.bat') }
}

# libvpx, as a static library.
$installed = Join-Path $Work 'installed'
$buildtrees = Join-Path $Work 'buildtrees'
$packages = Join-Path $Work 'packages'
$ports = Join-Path $PSScriptRoot 'port'
$triplets = Join-Path $PSScriptRoot 'triplets'
Invoke-Checked 'Building libvpx' {
    # From source every time (no binary cache): its export lists and licence are taken from there.
    & (Join-Path $vcpkg 'vcpkg.exe') install "libvpx:$triplet" --classic --binarysource=clear `
        "--overlay-ports=$ports" "--overlay-triplets=$triplets" `
        "--x-install-root=$installed" "--x-buildtrees-root=$buildtrees" "--x-packages-root=$packages"
}
$library = Join-Path $installed "$triplet\lib\vpx.lib"
$include = Join-Path $installed "$triplet\include"
$source = Get-ChildItem (Join-Path $buildtrees 'libvpx\src') -Directory | Where-Object Name -like 'v1.17.0-*' | Select-Object -First 1
if (-not $source) { throw "The libvpx sources are not in $buildtrees." }

# The exports: libvpx's own lists for what is common, the encoder, the decoder and VP8.
$def = Join-Path $Work 'vpx.def'
$exports = foreach ($list in 'vpx\exports_com', 'vpx\exports_enc', 'vpx\exports_dec', 'vp8\exports_enc', 'vp8\exports_dec') {
    foreach ($line in Get-Content (Join-Path $source.FullName $list)) {
        $kind, $name = -split $line
        if ($kind -eq 'data') { "    $name DATA" } elseif ($kind -eq 'text') { "    $name" }
    }
}
Set-Content $def (@('LIBRARY vpx', 'EXPORTS') + $exports) -Encoding ascii

# Visual C++, for linking and for the layout probe.
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$studio = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $studio) { throw 'Visual Studio with the C++ desktop workload is needed.' }
$vcvars = Join-Path $studio 'VC\Auxiliary\Build\vcvars64.bat'

$dll = Join-Path $Work 'vpx.dll'
$probe = Join-Path $Work 'layout.exe'
$commands = @(
    "call `"$vcvars`" >nul 2>&1",
    "link /nologo /DLL /MACHINE:X64 /RELEASE /OPT:REF /OPT:ICF /DYNAMICBASE /NXCOMPAT /HIGHENTROPYVA /DEF:`"$def`" /OUT:`"$dll`" `"$library`"",
    "cl /nologo /W4 /I`"$include`" `"$(Join-Path $PSScriptRoot 'layout.c')`" /Fo`"$Work\\`" /Fe`"$probe`""
) -join ' && '
Invoke-Checked 'Linking vpx.dll and the layout probe' { cmd /c $commands }

# The C runtime is in the DLL: nothing to import but Windows itself.
$dependents = cmd /c "call `"$vcvars`" >nul 2>&1 && dumpbin /nologo /dependents `"$dll`""
$imports = @($dependents | ForEach-Object { $_.Trim() } | Where-Object { $_ -match '^\S+\.dll$' })
if (($imports -join ',') -ne 'KERNEL32.dll') { throw "vpx.dll imports $($imports -join ', '), not KERNEL32.dll alone." }

Copy-Item $dll (Join-Path $output 'vpx.dll') -Force
$layout = & $probe
if ($LASTEXITCODE -ne 0) { throw 'The layout probe failed.' }
Set-Content (Join-Path $output 'layout.txt') $layout -Encoding ascii
Copy-Item (Join-Path $source.FullName 'LICENSE') (Join-Path $output 'LICENSE') -Force
Copy-Item (Join-Path $source.FullName 'PATENTS') (Join-Path $output 'PATENTS') -Force

$hash = (Get-FileHash (Join-Path $output 'vpx.dll') -Algorithm SHA256).Hash
Write-Host "x64\vpx.dll: $((Get-Item (Join-Path $output 'vpx.dll')).Length) bytes, SHA-256 $hash"
