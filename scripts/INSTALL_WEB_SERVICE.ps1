[CmdletBinding()]
param (
    [string]$ServiceName = "RemoteAppManagerWeb",
    [string]$DisplayName = "RemoteApp & RDS Session Manager Web Service",
    [string]$Description = "Веб-сервис управления фермами RemoteApp, сеансами пользователей, профилями и кэшем 1С",
    [switch]$Start
)

$ErrorActionPreference = "Stop"

# Ensure Administrator privileges
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Error "Скрипт должен быть запущен с правами Администратора (Run as Administrator)."
    exit 1
}

$serviceDir = (Get-Item $PSScriptRoot).Parent.FullName
$exePath = Join-Path $serviceDir "RemoteAppManager.Web.exe"

if (-not (Test-Path $exePath)) {
    # If run from repository root/scripts
    $altPath = Join-Path (Split-Path $PSScriptRoot -Parent) "publish\Web\RemoteAppManager.Web.exe"
    if (Test-Path $altPath) {
        $exePath = $altPath
        $serviceDir = Split-Path $altPath -Parent
    } else {
        Write-Error "Файл RemoteAppManager.Web.exe не найден. Выполните .\build.ps1 перед установкой."
        exit 1
    }
}

Write-Host "Регистрация службы $ServiceName..." -ForegroundColor Cyan

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "Остановка существующей службы $ServiceName..." -ForegroundColor Yellow
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    sc.exe delete $ServiceName | Out-Null
    Start-Sleep -Seconds 2
}

# Create Service using sc.exe
$binPath = "`"$exePath`""
$res = sc.exe create $ServiceName binPath= $binPath start= auto DisplayName= "`"$DisplayName`""
if ($LASTEXITCODE -ne 0) {
    Write-Error "Не удалось создать службу Windows: $res"
    exit $LASTEXITCODE
}

sc.exe description $ServiceName "`"$Description`"" | Out-Null
sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null

Write-Host "Служба $ServiceName успешно создана!" -ForegroundColor Green

if ($Start) {
    Write-Host "Запуск службы $ServiceName..." -ForegroundColor Cyan
    Start-Service -Name $ServiceName
    Start-Sleep -Seconds 2
    $svc = Get-Service -Name $ServiceName
    Write-Host "Статус службы: $($svc.Status)" -ForegroundColor Green
}
