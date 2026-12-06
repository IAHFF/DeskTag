param(
    [switch]$IncludeStandalone,
    [string]$NuGetMirror = "https://repo.huaweicloud.com/repository/nuget/v3/index.json"
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$localNuGetCache = Join-Path $env:USERPROFILE ".nuget\packages"

function Invoke-RestoreWithFallback {
    param(
        [string]$ProjectPath,
        [string[]]$ExtraArgs = @()
    )
    # 1. 优先尝试离线本地缓存（命中时 <0.3s，避免国内网络访问 nuget.org 卡死）
    if (Test-Path $localNuGetCache) {
        & dotnet restore $ProjectPath --source $localNuGetCache --verbosity quiet @ExtraArgs 2>$null
        if ($LASTEXITCODE -eq 0) {
            return
        }
    }

    # 2. 本地缓存未命中时优先走国内高速镜像
    Write-Host "使用国内 NuGet 镜像还原依赖：$NuGetMirror" -ForegroundColor Yellow
    & dotnet restore $ProjectPath --source $NuGetMirror @ExtraArgs
    if ($LASTEXITCODE -eq 0) {
        return
    }

    # 3. 最后回退默认官方 NuGet 源
    Write-Host "镜像还原失败，回退默认 NuGet 源重试..." -ForegroundColor Yellow
    & dotnet restore $ProjectPath @ExtraArgs
    if ($LASTEXITCODE -ne 0) {
        throw "NuGet 还原失败：$ProjectPath"
    }
}

Write-Host "1/4 还原依赖并运行单元测试..." -ForegroundColor Cyan
Invoke-RestoreWithFallback ".\tests\DeskTag.Tests\DeskTag.Tests.csproj"
& dotnet test ".\tests\DeskTag.Tests\DeskTag.Tests.csproj" --no-restore -v minimal
if ($LASTEXITCODE -ne 0) { throw "单元测试未通过，终止发布。" }

Write-Host "2/4 编译发布轻量单文件主程序 DeskTag.exe..." -ForegroundColor Cyan
Invoke-RestoreWithFallback ".\src\DeskTag\DeskTag.csproj" @("-r", "win-x64", "/p:SelfContained=false")
& dotnet publish ".\src\DeskTag\DeskTag.csproj" -c Release -r win-x64 --self-contained false --no-restore -o ".\release"
if ($LASTEXITCODE -ne 0) { throw "发布 DeskTag.exe 失败。" }

Write-Host "3/4 打包 GZip 压缩单文件安装器 DeskTagSetup.exe..." -ForegroundColor Cyan
Invoke-RestoreWithFallback ".\src\DeskTag.Installer\DeskTag.Installer.csproj" @("-r", "win-x64", "/p:SelfContained=false")
& dotnet publish ".\src\DeskTag.Installer\DeskTag.Installer.csproj" -c Release -r win-x64 --self-contained false --no-restore -o ".\release-installer"
if ($LASTEXITCODE -ne 0) { throw "打包 DeskTagSetup.exe 失败。" }
Copy-Item ".\release-installer\DeskTagSetup.exe" ".\release\DeskTagSetup.exe" -Force

if ($IncludeStandalone) {
    Write-Host "4/4 编译发布免环境全独立版 DeskTag-Standalone-win-x64.exe..." -ForegroundColor Cyan
    Invoke-RestoreWithFallback ".\src\DeskTag\DeskTag.csproj" @("-r", "win-x64", "/p:SelfContained=true")
    & dotnet publish ".\src\DeskTag\DeskTag.csproj" -c Release -r win-x64 --self-contained true -p:EnableCompressionInSingleFile=true --no-restore -o ".\release-standalone"
    if ($LASTEXITCODE -ne 0) { throw "发布 Standalone 独立版失败。" }
    Copy-Item ".\release-standalone\DeskTag.exe" ".\release\DeskTag-Standalone-win-x64.exe" -Force
} else {
    Write-Host "4/4 跳过 Standalone 独立版（如需产出请加参数 -IncludeStandalone）" -ForegroundColor DarkGray
}

Write-Host "发布完成！产物位于 release 目录：" -ForegroundColor Green
Get-ChildItem ".\release" -Filter "*.exe" | Select-Object Name, @{N="SizeKB";E={[math]::Round($_.Length/1KB,1)}} | Format-Table -AutoSize
