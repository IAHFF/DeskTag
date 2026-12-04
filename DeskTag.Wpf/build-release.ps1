$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

Write-Host "1/3 运行单元测试..." -ForegroundColor Cyan
dotnet test ".\tests\DeskTag.Tests\DeskTag.Tests.csproj" -v minimal

Write-Host "2/3 编译发布主程序 DeskTag.exe..." -ForegroundColor Cyan
dotnet publish ".\src\DeskTag\DeskTag.csproj" -c Release -r win-x64 --self-contained false -o ".\release"

Write-Host "3/3 打包单文件图形化安装器 DeskTagSetup.exe..." -ForegroundColor Cyan
dotnet publish ".\src\DeskTag.Installer\DeskTag.Installer.csproj" -c Release -r win-x64 --self-contained false -o ".\release-installer"
Copy-Item ".\release-installer\DeskTagSetup.exe" ".\release\DeskTagSetup.exe" -Force

Write-Host "发布完成！产物位于 release 目录：" -ForegroundColor Green
Get-ChildItem ".\release" | Select-Object Name, @{N="SizeKB";E={[math]::Round($_.Length/1KB,1)}} | Format-Table -AutoSize
