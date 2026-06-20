# ============================================================
# MuDevs License PROXY Service - Installer
# Compiles, installs, and starts the MITM proxy service.
# Run as Administrator on the server WITH a real license!
#
# USAGE:
#   powershell -ExecutionPolicy Bypass -File install_proxy_service.ps1
#   powershell -ExecutionPolicy Bypass -File install_proxy_service.ps1 -Uninstall
# ============================================================

param(
    [switch]$Uninstall
)

$serviceName = "MuDevsLicenseProxy"
$serviceDisplay = "MuDevs License Proxy"
$serviceDesc = "MITM proxy between game servers and real MuDevs license server. Captures all traffic for analysis."
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Definition
$csFile = Join-Path $scriptDir "license_proxy_service.cs"
$installDir = "C:\Program Files\MuDevsLicenseProxy"
$exeBuild = Join-Path $scriptDir "license_proxy_service.exe"
$exeFile = Join-Path $installDir "license_proxy_service.exe"

Write-Host ""
Write-Host "========================================" -ForegroundColor Cyan
Write-Host "  MuDevs License PROXY Installer" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan
Write-Host ""

# --- Check admin ---
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Host "[!] This script must be run as Administrator!" -ForegroundColor Red
    Write-Host "[!] Right-click PowerShell -> Run as Administrator" -ForegroundColor Yellow
    pause
    exit 1
}

# --- Uninstall ---
if ($Uninstall) {
    Write-Host "[*] Stopping service..." -ForegroundColor Yellow
    sc.exe stop $serviceName 2>$null | Out-Null
    Start-Sleep -Seconds 2
    Write-Host "[*] Removing service..." -ForegroundColor Yellow
    sc.exe delete $serviceName 2>$null | Out-Null
    Write-Host "[+] Service removed." -ForegroundColor Green
    pause
    exit 0
}

# --- Step 1: Create log dirs ---
Write-Host "[1/4] Creating log directories..." -ForegroundColor Cyan
try {
    if (-not (Test-Path "C:\logs")) { New-Item -Path "C:\logs" -ItemType Directory -Force | Out-Null }
    if (-not (Test-Path "C:\logs\captures")) { New-Item -Path "C:\logs\captures" -ItemType Directory -Force | Out-Null }
    Write-Host "  [+] C:\logs and C:\logs\captures ready." -ForegroundColor Green
} catch {
    Write-Host "  [!] Failed: $_" -ForegroundColor Red
}

# --- Step 2: Compile ---
Write-Host "[2/4] Compiling proxy service..." -ForegroundColor Cyan

$cscPath = Join-Path ([System.Runtime.InteropServices.RuntimeEnvironment]::GetRuntimeDirectory()) "csc.exe"
if (-not (Test-Path $cscPath)) {
    $cscPath = Get-ChildItem "C:\Windows\Microsoft.NET\Framework64" -Recurse -Filter "csc.exe" -ErrorAction SilentlyContinue |
               Sort-Object { $_.Directory.Name } -Descending | Select-Object -First 1 -ExpandProperty FullName
    if (-not $cscPath) {
        $cscPath = Get-ChildItem "C:\Windows\Microsoft.NET\Framework" -Recurse -Filter "csc.exe" -ErrorAction SilentlyContinue |
                   Sort-Object { $_.Directory.Name } -Descending | Select-Object -First 1 -ExpandProperty FullName
    }
}

if (-not $cscPath -or -not (Test-Path $cscPath)) {
    Write-Host "  [!] csc.exe not found! .NET Framework is required." -ForegroundColor Red
    pause
    exit 1
}

Write-Host "  [*] Using: $cscPath" -ForegroundColor Gray

# Stop existing service before overwriting exe
$svc = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
if ($svc) {
    Write-Host "  [*] Stopping existing service..." -ForegroundColor Yellow
    sc.exe stop $serviceName 2>$null | Out-Null
    Start-Sleep -Seconds 2
    sc.exe delete $serviceName 2>$null | Out-Null
    Start-Sleep -Seconds 1
}

$compileArgs = "/target:exe /out:`"$exeBuild`" /reference:System.ServiceProcess.dll `"$csFile`""
$proc = Start-Process -FilePath $cscPath -ArgumentList $compileArgs -Wait -NoNewWindow -PassThru -RedirectStandardOutput "$scriptDir\compile_proxy_out.txt" -RedirectStandardError "$scriptDir\compile_proxy_err.txt"

if ($proc.ExitCode -ne 0 -or -not (Test-Path $exeBuild)) {
    Write-Host "  [!] Compilation failed!" -ForegroundColor Red
    Get-Content "$scriptDir\compile_proxy_err.txt" -ErrorAction SilentlyContinue | Write-Host -ForegroundColor Red
    Get-Content "$scriptDir\compile_proxy_out.txt" -ErrorAction SilentlyContinue | Write-Host -ForegroundColor Red
    pause
    exit 1
}

# Copy to install directory
if (-not (Test-Path $installDir)) { New-Item -Path $installDir -ItemType Directory -Force | Out-Null }
Copy-Item -Path $exeBuild -Destination $exeFile -Force
Remove-Item -Path $exeBuild -Force -ErrorAction SilentlyContinue

Write-Host "  [+] Installed to: $exeFile" -ForegroundColor Green

# --- Step 3: Install service ---
Write-Host "[3/4] Installing service..." -ForegroundColor Cyan

sc.exe create $serviceName binPath= "`"$exeFile`"" start= auto DisplayName= "`"$serviceDisplay`"" | Out-Null
sc.exe description $serviceName "`"$serviceDesc`"" | Out-Null
sc.exe failure $serviceName reset= 60 actions= restart/5000/restart/10000/restart/30000 | Out-Null

Write-Host "  [+] Service '$serviceName' installed (auto-start)." -ForegroundColor Green

# --- Step 4: Start service ---
Write-Host "[4/4] Starting service..." -ForegroundColor Cyan

sc.exe start $serviceName | Out-Null
Start-Sleep -Seconds 2

$svc = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
if ($svc -and $svc.Status -eq "Running") {
    Write-Host "  [+] Service is RUNNING!" -ForegroundColor Green
} else {
    Write-Host "  [!] Service status: $($svc.Status)" -ForegroundColor Yellow
    Write-Host "  [!] Check C:\logs\proxy_*.log for details." -ForegroundColor Yellow
}

Write-Host ""
Write-Host "========================================" -ForegroundColor Cyan
Write-Host "  PROXY INSTALLATION COMPLETE" -ForegroundColor Cyan
Write-Host "  Service: $serviceName" -ForegroundColor Cyan
Write-Host "  Port: 1235 (intercepts -> real server)" -ForegroundColor Cyan
Write-Host "  Auto-start: YES" -ForegroundColor Cyan
Write-Host "  Logs: C:\logs\proxy_*.log" -ForegroundColor Cyan
Write-Host "  Captures: C:\logs\captures\" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan
Write-Host ""
Write-Host "IMPORTANT: This must run on the server WITH a real license!" -ForegroundColor Yellow
Write-Host "The hosts file must redirect l1.mudevs.com -> 127.0.0.1" -ForegroundColor Yellow
Write-Host ""
Write-Host "To uninstall: .\install_proxy_service.ps1 -Uninstall" -ForegroundColor Gray
Write-Host ""
pause
