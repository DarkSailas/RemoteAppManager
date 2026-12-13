param (
    [string]$Configuration = "Release",
    [string]$OutputDir = "$PSScriptRoot\publish",
    [switch]$RunTests = $true
)

$ErrorActionPreference = "Stop"

Write-Host "=============================================" -ForegroundColor Cyan
Write-Host " Building RemoteAppManager (.NET 10 / C# 14)" -ForegroundColor Cyan
Write-Host "=============================================" -ForegroundColor Cyan

# 1. Restore
Write-Host "`n[1/4] Restoring NuGet packages..." -ForegroundColor Yellow
dotnet restore "$PSScriptRoot\RemoteAppManager.slnx" --verbosity minimal

# 2. Build
Write-Host "`n[2/4] Compiling solution ($Configuration)..." -ForegroundColor Yellow
dotnet build "$PSScriptRoot\RemoteAppManager.slnx" -c $Configuration --no-restore

# 3. Tests
if ($RunTests) {
    Write-Host "`n[3/4] Running unit tests..." -ForegroundColor Yellow
    dotnet test "$PSScriptRoot\tests\RemoteAppManager.Tests\RemoteAppManager.Tests.csproj" -c $Configuration --no-build --logger "console;verbosity=normal"
}

# 4. Publish
Write-Host "`n[4/4] Publishing Web Windows Service..." -ForegroundColor Yellow

$webPublishDir = Join-Path $OutputDir "Web"
if (-not (Test-Path $webPublishDir)) {
    New-Item -ItemType Directory -Path $webPublishDir -Force | Out-Null
}

$webArgs = @("publish", "$PSScriptRoot\src\RemoteAppManager.Web\RemoteAppManager.Web.csproj", "-c", $Configuration, "-o", $webPublishDir)
Write-Host "  -> Publishing RemoteAppManager.Web to $webPublishDir..." -ForegroundColor DarkGray
dotnet @webArgs
if ($LASTEXITCODE -ne 0) { throw "Web publish failed (exit code $LASTEXITCODE)" }

if ($RunTests) {
    pwsh -NoProfile -File "$PSScriptRoot\tests\Test-BrokerExport.ps1" -CoreAssemblyPath "$webPublishDir\RemoteAppManager.Core.dll"
    if ($LASTEXITCODE -ne 0) { throw "Published broker export regression test failed (exit code $LASTEXITCODE)" }
}

# Copy service installation script
Copy-Item "$PSScriptRoot\scripts\INSTALL_SERVICE.ps1" "$webPublishDir\" -Force

Write-Host "`n=============================================" -ForegroundColor Green
Write-Host " Build and publish completed successfully!" -ForegroundColor Green
Write-Host " Service & Web Directory: $webPublishDir" -ForegroundColor Green
Write-Host "=============================================" -ForegroundColor Green
