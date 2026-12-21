$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$ico = Join-Path $root "app.ico"
$trayCs = Join-Path $root "AIQuotaTray.cs"
$setupCs = Join-Path $root "AIQuotaSetup.cs"
$trayExe = Join-Path $root "AIQuotaTray.exe"
$distDir = Join-Path $root "dist"
$setupExe = Join-Path $distDir "AIQuota-Setup.exe"

New-Item -ItemType Directory -Force -Path $distDir | Out-Null

Stop-Process -Name AIQuotaTray -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

& $csc /nologo /target:winexe /optimize+ "/win32icon:$ico" "/out:$trayExe" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll $trayCs
if ($LASTEXITCODE -ne 0) { exit 1 }

& $csc /nologo /target:winexe /optimize+ "/win32icon:$ico" "/out:$setupExe" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll "/resource:$trayExe,AIQuotaTray.exe" $setupCs
if ($LASTEXITCODE -ne 0) { exit 1 }

if (Test-Path "$env:LOCALAPPDATA\AIQuota") {
    Copy-Item $trayExe "$env:LOCALAPPDATA\AIQuota\AIQuotaTray.exe" -Force
}

Write-Host "Build OK!" -ForegroundColor Green
Get-Item $trayExe, $setupExe | Select-Object Name, Length
