#Requires -Version 7.0
<#
.SYNOPSIS
Buduje i pakuje bezpieczny artefakt wdrożeniowy SportRental (RentSpot) pod Azure App Service (Linux).

.DESCRIPTION
Skrypt pilnuje dyscypliny wydaniowej przed publikacją na produkcję:
- wymaga PowerShell 7+ (aby Compress-Archive zapisywał separatory '/' wymagane przez Linux App Service),
- odmawia publikacji z brudnego drzewa roboczego Git (chyba że podano -AllowDirty),
- domyślnie wymaga gałęzi 'main' (chyba że podano -AllowFeatureBranch),
- wykonuje czyste 'dotnet publish' z flagą '--runtime linux-x64' oraz walidacją artefaktów w SportRental.Admin.csproj,
- przy fladze -SelfContained uruchamiaj na App Service Linux poleceniem startowym 'dotnet SportRental.dll'
  lub upewnij się, że binarka ./SportRental ma bit wykonywalności (zalecane uruchamianie publikacji na serwerze buildowym Linux).
#>
[CmdletBinding()]
param(
    [string]$OutputRoot = "publish",
    [switch]$SelfContained,
    [switch]$AllowDirty,
    [switch]$AllowFeatureBranch
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
Push-Location $repoRoot

try {
    $branch = (git rev-parse --abbrev-ref HEAD).Trim()
    if ($LASTEXITCODE -ne 0) { throw "Nie udało się odczytać bieżącej gałęzi Git (exit $LASTEXITCODE)." }

    if (-not $AllowFeatureBranch -and $branch -ne "main") {
        throw "Publikacja produkcyjna wymaga gałęzi 'main' (bieżąca gałąź: '$branch'). Użyj -AllowFeatureBranch tylko do testowej paczki."
    }

    $dirty = git status --porcelain
    if ($LASTEXITCODE -ne 0) { throw "Nie udało się sprawdzić statusu Git (exit $LASTEXITCODE)." }
    if (-not $AllowDirty -and -not [string]::IsNullOrWhiteSpace(($dirty -join ""))) {
        throw "Drzewo robocze Git zawiera niecommitowane zmiany. Zacommituj zmiany i przejdź bramkę Kombajn przed publikacją."
    }

    $commit = (git rev-parse --short HEAD).Trim()
    if ($LASTEXITCODE -ne 0) { throw "Nie udało się odczytać skrótu commitu HEAD (exit $LASTEXITCODE)." }

    $resolvedOut = if ([System.IO.Path]::IsPathRooted($OutputRoot)) { $OutputRoot } else { Join-Path $repoRoot $OutputRoot }
    $linuxDir = Join-Path $resolvedOut "linux"
    $zipPath = Join-Path $resolvedOut "sportrental-linux-x64-$commit.zip"
    $latestZipPath = Join-Path $resolvedOut "app.zip"

    if (Test-Path $linuxDir) { Remove-Item $linuxDir -Recurse -Force }
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    if (Test-Path $latestZipPath) { Remove-Item $latestZipPath -Force }

    $scFlag = if ($SelfContained.IsPresent) { "true" } else { "false" }
    Write-Host "==> Publikacja SportRental.Admin (commit $commit, branch $branch, linux-x64, self-contained=$scFlag)..." -ForegroundColor Cyan

    & dotnet publish "SportRental.Admin/SportRental.Admin.csproj" `
        -c Release `
        --runtime linux-x64 `
        --self-contained $scFlag `
        -o $linuxDir `
        -nologo

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish zakończył się kodem błędu $LASTEXITCODE."
    }

    Write-Host "==> Pakowanie artefaktu: $zipPath" -ForegroundColor Cyan
    Compress-Archive -Path (Join-Path $linuxDir "*") -DestinationPath $zipPath -Force
    Copy-Item -Path $zipPath -Destination $latestZipPath -Force

    $sizeMb = [Math]::Round((Get-Item $zipPath).Length / 1MB, 2)
    Write-Host "OK: Artefakt gotowy ($sizeMb MB): $zipPath" -ForegroundColor Green
    Write-Host ""
    Write-Host "Następny krok (uzupełnij nazwy zasobów):" -ForegroundColor Yellow
    Write-Host "  az webapp deploy --resource-group <RESOURCE_GROUP> --name <APP_SERVICE_NAME> --src-path `"$zipPath`" --type zip --clean true"
    Write-Host "  pwsh scripts/deploy/verify-production.ps1 -BaseUrl https://<TWOJA_DOMENA> -RequireCommercialReady"
}
finally {
    Pop-Location
}
