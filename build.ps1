#Requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$SkipTests,
    [switch]$SelfContained,
    [switch]$Force,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$DotnetExe = '',
    [string]$OutDir = ''
)

$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $OutDir) { $OutDir = Join-Path $Root 'dist\CampusNet-WinUI' }

if (-not [string]::IsNullOrWhiteSpace($DotnetExe)) {
    if (-not (Test-Path -LiteralPath $DotnetExe -PathType Leaf)) {
        throw "指定的 -DotnetExe 不存在：$DotnetExe"
    }
}
elseif (-not [string]::IsNullOrWhiteSpace($env:CAMPUSNET_DOTNET)) {
    if (-not (Test-Path -LiteralPath $env:CAMPUSNET_DOTNET -PathType Leaf)) {
        throw "环境变量 CAMPUSNET_DOTNET 指向的路径不存在：$($env:CAMPUSNET_DOTNET)"
    }
    $DotnetExe = $env:CAMPUSNET_DOTNET
}
else {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { $DotnetExe = $cmd.Source }
    else { throw "未找到 dotnet SDK（请安装 .NET 9 SDK 或通过 -DotnetExe / CAMPUSNET_DOTNET 指定）" }
}

$scFlag = if ($SelfContained) { 'true' } else { 'false' }
$testOut = $null

Push-Location $Root
try {
    if (-not $SkipTests) {
        Write-Host "=== 1/2 运行 CampusNet.Core 单元测试 ($Configuration) ===" -ForegroundColor Cyan
        $testOut = Join-Path $env:TEMP ("campusnet-winui-test-" + [guid]::NewGuid().ToString('N'))
        & $DotnetExe test 'tests\CampusNet.Core.Tests\CampusNet.Core.Tests.csproj' -c $Configuration -o $testOut -nodeReuse:false
        if ($LASTEXITCODE -ne 0) { throw "单元测试失败 (exit $LASTEXITCODE)" }
    }

    $modeLabel = if ($SelfContained) { 'Self-Contained' } else { 'Framework-Dependent' }
    Write-Host "=== 2/2 发布 WinUI 3 Unpackaged (win-x64, $Configuration, $modeLabel) ===" -ForegroundColor Cyan
    if (Test-Path -LiteralPath $OutDir) {
        $hasUserData = (Test-Path -LiteralPath (Join-Path $OutDir 'accounts.txt')) -or
                       (Test-Path -LiteralPath (Join-Path $OutDir 'config.json'))
        if ($hasUserData -and -not $Force) {
            throw "输出目录包含用户数据（accounts.txt 或 config.json），为防止误删已中止：$OutDir。请先备份，或显式传入 -Force 覆盖。"
        }
        Remove-Item -LiteralPath $OutDir -Recurse -Force
    }

    & $DotnetExe publish 'src\CampusNet.App\CampusNet.App.csproj' `
        -c $Configuration -r win-x64 --self-contained $scFlag `
        -p:WindowsAppSDKSelfContained=$scFlag `
        -p:Platform=x64 `
        -p:DebugType=none -p:DebugSymbols=false `
        -nodeReuse:false `
        -o $OutDir
    if ($LASTEXITCODE -ne 0) { throw "发布失败 (exit $LASTEXITCODE)" }

    # 仅保留中英文（zh-CN / en-US）语言包，清理其余 WinAppSDK 多国 .mui 目录
    $keepLocales = @('zh-CN', 'en-US')
    $removedLocales = 0
    Get-ChildItem -LiteralPath $OutDir -Directory | Where-Object {
        $_.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]+){1,2}$' -and
        ($keepLocales -notcontains $_.Name)
    } | ForEach-Object {
        $files = Get-ChildItem -LiteralPath $_.FullName -Recurse -File
        $onlyLocaleRes = ($files.Count -gt 0) -and -not ($files | Where-Object {
            $_.Extension -ne '.mui' -and $_.Name -notlike '*.resources.dll'
        })
        if ($onlyLocaleRes) {
            Remove-Item -LiteralPath $_.FullName -Recurse -Force
            $removedLocales++
        }
    }
    if ($removedLocales -gt 0) {
        Write-Host "[OK] 已精简多国语言包：移除 $removedLocales 个外语目录，仅保留 zh-CN / en-US" -ForegroundColor DarkGray
    }

    $discoverScript = Join-Path $Root 'discover-portal.ps1'
    if (Test-Path -LiteralPath $discoverScript) {
        Copy-Item -LiteralPath $discoverScript -Destination (Join-Path $OutDir 'discover-portal.ps1') -Force
    }

    $exe = Join-Path $OutDir 'CampusNet.exe'
    if (-not (Test-Path -LiteralPath $exe)) { throw "未生成 $exe" }
    $sizeMB = [math]::Round(((Get-ChildItem -LiteralPath $OutDir -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), 1)
    Write-Host "[OK] 发布完成：$OutDir（总计 ${sizeMB} MB）" -ForegroundColor Green
}
finally {
    Pop-Location
    if ($testOut -and (Test-Path -LiteralPath $testOut)) {
        try { Remove-Item -LiteralPath $testOut -Recurse -Force } catch { }
    }
}
