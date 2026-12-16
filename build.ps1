<#
.SYNOPSIS
    Zero-dependency build script for WeAccountLauncher (微信多账号启动器).
    Uses the built-in Windows .NET Framework 4.x C# compiler (csc.exe).
#>
param(
    [string]$OutputName = "微信多账号启动器.exe"
)

$ErrorActionPreference = "Stop"

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpf = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF"

if (-not (Test-Path $csc)) {
    throw "未找到 .NET Framework 4.x 编译器：$csc"
}

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$src  = Join-Path $root "src\WeAccountLauncher.cs"
$ico  = Join-Path $root "src\app.ico"
$out  = Join-Path $root $OutputName

Write-Host "Building $OutputName ..." -ForegroundColor Cyan

& $csc /nologo /target:winexe /optimize+ /platform:x64 `
    /win32icon:"$ico" `
    /out:"$out" `
    /r:"$wpf\PresentationFramework.dll" `
    /r:"$wpf\PresentationCore.dll" `
    /r:"$wpf\WindowsBase.dll" `
    /r:"$wpf\UIAutomationClient.dll" `
    /r:"$wpf\UIAutomationTypes.dll" `
    /r:"System.Xaml.dll" `
    /r:"System.Drawing.dll" `
    /r:"System.Windows.Forms.dll" `
    /r:"System.Web.Extensions.dll" `
    "$src"

if ($LASTEXITCODE -ne 0) {
    throw "编译失败（退出码 $LASTEXITCODE）"
}

$info = Get-Item $out
Write-Host "Build succeeded: $($info.FullName) ($([math]::Round($info.Length / 1KB, 1)) KB)" -ForegroundColor Green
