# Halcyon v3 Windows release build script (PowerShell 5.1+ compatible).
# Pipeline: clippy -> test -> linux-musl core check -> release build ->
#           Halcyon.com shim -> WebView2Loader.dll -> portable zip -> Inno Setup exe -> SHA256SUMS.txt
#
# Usage:
#   powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -SkipClippy -SkipMusl
[CmdletBinding()]
param(
    [string]$OutDir = '',
    [string]$RustupHome = '',
    [string]$CargoHome = '',
    [string]$Gcc = 'gcc',
    [string]$WebView2LoaderDll = '',
    [string]$Iscc = '',
    [string]$TempDir = '',
    [switch]$SkipClippy,
    [switch]$SkipTests,
    [switch]$SkipMusl,
    [switch]$SkipJsCheck,
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $OutDir) {
    $OutDir = Join-Path $Root 'dist'
}

if ($RustupHome) { $env:RUSTUP_HOME = $RustupHome }
if ($CargoHome)  { $env:CARGO_HOME  = $CargoHome }
if ($TempDir) {
    if (-not (Test-Path $TempDir)) { New-Item -ItemType Directory -Force -Path $TempDir | Out-Null }
    $env:TMP = $TempDir
    $env:TEMP = $TempDir
}
if ($env:CARGO_HOME) {
    $cargoBin = Join-Path $env:CARGO_HOME 'bin'
    if ((Test-Path $cargoBin) -and ($env:PATH -notlike "*$cargoBin*")) {
        $env:PATH = "$cargoBin;$env:PATH"
    }
}

function Invoke-Step {
    param([string]$Label, [scriptblock]$Action)
    Write-Host ''
    Write-Host "==> $Label" -ForegroundColor Cyan
    & $Action
    if ($LASTEXITCODE -ne 0) {
        throw "Step failed ($Label) with exit code $LASTEXITCODE"
    }
}

# Read workspace version from Cargo.toml
$cargoToml = Get-Content (Join-Path $Root 'Cargo.toml') -Raw -Encoding UTF8
$verMatch = [regex]::Match($cargoToml, '(?m)^\s*version\s*=\s*"([^"]+)"')
if (-not $verMatch.Success) {
    throw 'Failed to read workspace version from Cargo.toml'
}
$Version = $verMatch.Groups[1].Value
Write-Host "Building Halcyon v$Version ..."

# Locate WebView2Loader.dll (x64) inside Cargo registry cache if not passed explicitly
function Resolve-WebView2Loader {
    if ($WebView2LoaderDll) {
        if (-not (Test-Path $WebView2LoaderDll)) {
            throw "WebView2Loader.dll not found: $WebView2LoaderDll"
        }
        return (Resolve-Path $WebView2LoaderDll).Path
    }
    $cargoRoot = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $env:USERPROFILE '.cargo' }
    $regSrc = Join-Path $cargoRoot 'registry\src'
    if (Test-Path $regSrc) {
        $found = Get-ChildItem -Path $regSrc -Filter 'WebView2Loader.dll' -Recurse -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match 'webview2-com-sys' -and $_.FullName -match '\\x64\\' } |
            Sort-Object FullName -Descending |
            Select-Object -First 1
        if ($found) { return $found.FullName }
    }
    throw 'Unable to locate x64 WebView2Loader.dll in CARGO_HOME registry cache; pass -WebView2LoaderDll <path>.'
}

# Locate Inno Setup compiler (ISCC.exe) if available
function Resolve-Iscc {
    if ($Iscc) {
        if (-not (Test-Path $Iscc)) {
            throw "ISCC.exe not found: $Iscc"
        }
        return (Resolve-Path $Iscc).Path
    }
    $cmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $candidates = @(
        (Join-Path (Split-Path -Parent $Root) '_Tools\inno6\ISCC.exe'),
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe',
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
    )
    foreach ($c in $candidates) {
        if ($c -and (Test-Path $c)) { return (Resolve-Path $c).Path }
    }
    return ''
}

Push-Location $Root
try {
    if (-not $SkipJsCheck) {
        $nodeCmd = Get-Command node -ErrorAction SilentlyContinue
        if ($nodeCmd) {
            Invoke-Step 'Frontend JS syntax check (node --check)' {
                & node --check (Join-Path $Root 'web\app.js')
            }
        } else {
            Write-Host '==> Skipping node --check (node not found on PATH)' -ForegroundColor Yellow
        }
    }

    if (-not $SkipClippy) {
        Invoke-Step 'Cargo clippy (--workspace --all-targets -- -D warnings)' {
            & cargo clippy --workspace --all-targets -- -D warnings
        }
    }

    if (-not $SkipTests) {
        Invoke-Step 'Cargo test (--workspace)' {
            & cargo test --workspace
        }
    }

    if (-not $SkipMusl) {
        $installedTargets = & rustup target list --installed 2>$null
        if ($LASTEXITCODE -eq 0 -and ($installedTargets -contains 'x86_64-unknown-linux-musl')) {
            Invoke-Step 'Cross-platform core check (x86_64-unknown-linux-musl)' {
                & cargo check -p halcyon-core --target x86_64-unknown-linux-musl
            }
        } else {
            Write-Host '==> Skipping musl core check (target x86_64-unknown-linux-musl not installed)' -ForegroundColor Yellow
        }
    }

    $sw = [Diagnostics.Stopwatch]::StartNew()
    Invoke-Step 'Cargo build (--release --bin halcyon)' {
        & cargo build --release --bin halcyon
    }
    $sw.Stop()
    Write-Host ("    Release compiled in {0:F2}s" -f $sw.Elapsed.TotalSeconds)

    $stageDir = Join-Path $OutDir 'Halcyon'
    if (Test-Path $stageDir) { Remove-Item -Path $stageDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

    $exeSrc = Join-Path $Root 'target\release\halcyon.exe'
    $exeDst = Join-Path $stageDir 'Halcyon.exe'
    Copy-Item -Path $exeSrc -Destination $exeDst -Force

    $comDst = Join-Path $stageDir 'Halcyon.com'
    $shimSrc = Join-Path $Root 'shim\halcyon_com.c'
    Invoke-Step 'Compile Halcyon.com CUI shim (MinGW gcc)' {
        & $Gcc -Os -s -municode -mconsole -Wall -Wextra $shimSrc -o $comDst
    }

    $wv2Src = Resolve-WebView2Loader
    $wv2Dst = Join-Path $stageDir 'WebView2Loader.dll'
    Copy-Item -Path $wv2Src -Destination $wv2Dst -Force

    # Create UTF-8 portable zip archive using .NET ZipFile with forward-slash entry names
    $zipName = "Halcyon-$Version-win-x64-portable.zip"
    $zipPath = Join-Path $OutDir $zipName
    if (Test-Path $zipPath) { Remove-Item -Path $zipPath -Force }
    Write-Host ''
    Write-Host "==> Packaging UTF-8 portable archive: $zipName" -ForegroundColor Cyan
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $archive = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create, $utf8NoBom)
    try {
        foreach ($item in (Get-ChildItem -Path $stageDir -File | Sort-Object Name)) {
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive,
                $item.FullName,
                $item.Name,
                [System.IO.Compression.CompressionLevel]::Optimal
            ) | Out-Null
        }
    } finally {
        $archive.Dispose()
    }

    # Compile Windows Inno Setup installer (.exe) if ISCC.exe is available
    $setupName = "Halcyon-$Version-win-x64-setup.exe"
    $setupPath = Join-Path $OutDir $setupName
    $builtSetup = $false
    if (-not $SkipInstaller) {
        $isccExe = Resolve-Iscc
        $issFile = Join-Path $Root 'installer\halcyon.iss'
        if ($isccExe -and (Test-Path $issFile)) {
            if (Test-Path $setupPath) { Remove-Item -Path $setupPath -Force }
            Invoke-Step "Compile Inno Setup installer ($setupName)" {
                & $isccExe /Qp "/DMyAppVersion=$Version" "/DStageDir=$stageDir" "/DOutDir=$OutDir" $issFile
            }
            $builtSetup = Test-Path $setupPath
        } else {
            Write-Host '==> Skipping installer build (ISCC.exe not found; pass -Iscc <path> or install Inno Setup 6)' -ForegroundColor Yellow
        }
    }

    # Write SHA256SUMS.txt (UTF-8 without BOM, LF line endings)
    Write-Host '==> Generating SHA256SUMS.txt' -ForegroundColor Cyan
    $sumTargets = New-Object System.Collections.Generic.List[hashtable]
    if ($builtSetup) {
        $sumTargets.Add(@{ Path = $setupPath; Label = $setupName })
    }
    $sumTargets.Add(@{ Path = $zipPath; Label = $zipName })
    $sumTargets.Add(@{ Path = $exeDst;  Label = 'Halcyon/Halcyon.exe' })
    $sumTargets.Add(@{ Path = $comDst;  Label = 'Halcyon/Halcyon.com' })
    $sumTargets.Add(@{ Path = $wv2Dst;  Label = 'Halcyon/WebView2Loader.dll' })
    $lines = New-Object System.Collections.Generic.List[string]
    foreach ($t in $sumTargets) {
        $hash = (Get-FileHash -Path $t.Path -Algorithm SHA256).Hash.ToLowerInvariant()
        $lines.Add("$hash  $($t.Label)")
    }
    $sumPath = Join-Path $OutDir 'SHA256SUMS.txt'
    [System.IO.File]::WriteAllText($sumPath, ($lines -join "`n") + "`n", $utf8NoBom)

    Write-Host ''
    Write-Host 'Build complete:' -ForegroundColor Green
    $summaryFiles = New-Object System.Collections.Generic.List[string]
    $summaryFiles.Add($exeDst)
    $summaryFiles.Add($comDst)
    $summaryFiles.Add($wv2Dst)
    if ($builtSetup) { $summaryFiles.Add($setupPath) }
    $summaryFiles.Add($zipPath)
    $summaryFiles.Add($sumPath)
    foreach ($p in $summaryFiles) {
        $fi = Get-Item $p
        Write-Host ("  {0,-38} {1,10:N0} bytes ({2:F2} MB)" -f $fi.Name, $fi.Length, ($fi.Length / 1MB))
    }
} finally {
    Pop-Location
}
