# MechControl 开发运行脚本
# 日常改代码不需要重装 67MB 安装包：
#   .\dev.ps1              编译 Release，直接从 build 输出启动（和 MyFinder 的开发流程一致）
#   .\dev.ps1 -Silent      后台启动（只留托盘）
#   .\dev.ps1 -Deploy      编译并 publish 成自包含目录，覆盖安装目录后启动
#                          （不生成安装包、不走 Inno Setup；需要管理员权限，会自动提权）
param(
    [switch]$Deploy,
    [switch]$Silent
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

$isAdmin = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)

if ($Deploy -and -not $isAdmin) {
    $argList = @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass',
        '-File', "`"$PSCommandPath`"", '-Deploy'
    )
    if ($Silent) { $argList += '-Silent' }
    Start-Process powershell.exe -Verb RunAs -ArgumentList $argList
    exit
}

Get-Process MechControl -ErrorAction SilentlyContinue | Stop-Process -Force

if ($Deploy) {
    $publishDir = Join-Path $root 'dist\run'
    dotnet publish (Join-Path $root 'MechControl.csproj') `
        -c Release -p:Platform=x64 -r win-x64 --self-contained true `
        -p:PublishTrimmed=false -p:WindowsPackageType=None `
        -o $publishDir --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "publish 失败，退出码 $LASTEXITCODE"
    }

    # 发布目录瘦身：删掉重复的嵌套 win-x64 完整副本、非中英文语言资源、调试符号。
    $nested = Join-Path $publishDir 'win-x64'
    if ((Test-Path (Join-Path $publishDir 'MechControl.exe')) -and
        (Test-Path (Join-Path $nested 'MechControl.exe'))) {
        Remove-Item $nested -Recurse -Force
    }

    $keepCultures = @('zh-CN', 'en-us')
    Get-ChildItem $publishDir -Directory | Where-Object {
        $keepCultures -notcontains $_.Name -and
        $_.Name -match '^[A-Za-z]{2,3}(-[A-Za-z0-9]+)+$' -and
        @(Get-ChildItem $_.FullName -File -ErrorAction SilentlyContinue).Count -eq 2 -and
        @(Get-ChildItem $_.FullName -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -like '*.mui' }).Count -ge 1
    } | Remove-Item -Recurse -Force

    Get-ChildItem $publishDir -Filter '*.pdb' -File -ErrorAction SilentlyContinue |
        Remove-Item -Force

    # 运行时不加载的 ML/搜索组件，直接剔除。
    foreach ($unused in @('onnxruntime.dll', 'DirectML.dll', 'Microsoft.Windows.Search.dll')) {
        Get-ChildItem $publishDir -Filter $unused -File -ErrorAction SilentlyContinue |
            Remove-Item -Force
    }

    $target = 'C:\Program Files\MechControl'
    if (-not (Test-Path $target)) {
        throw "未找到安装目录 $target，请先运行一次安装包"
    }

    Copy-Item (Join-Path $publishDir '*') $target -Recurse -Force
    $exe = Join-Path $target 'MechControl.exe'
    Write-Host "已覆盖安装目录：$target"
}
else {
    dotnet build (Join-Path $root 'MechControl.csproj') -c Release -p:Platform=x64 --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "编译失败，退出码 $LASTEXITCODE"
    }

    # 优先使用带 win-x64 的完整输出（含 Assets/Fonts、PRI/XBF）。
    $ridExe = Join-Path $root 'bin\x64\Release\net8.0-windows10.0.19041.0\win-x64\MechControl.exe'
    if (Test-Path $ridExe) {
        $exe = $ridExe
    }
    else {
        $buildExe = Get-ChildItem (Join-Path $root 'bin\x64\Release') -Recurse -Filter 'MechControl.exe' |
            Sort-Object LastWriteTime -Descending |
            Select-Object -First 1
        if (-not $buildExe) {
            throw "找不到编译输出 MechControl.exe"
        }

        $exe = $buildExe.FullName
    }
}

if ($Silent) {
    Start-Process -FilePath $exe -ArgumentList '--silent'
}
else {
    Start-Process -FilePath $exe
}

Write-Host "已启动：$exe"
