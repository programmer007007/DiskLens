# Builds the self-contained app and the installer.
#   .\build.ps1                 -> dist\DiskLens-Setup-<version>.exe
#   .\build.ps1 -Version 1.2.0
param([string]$Version = "1.0.0", [string]$Iscc = "")
$ErrorActionPreference = "Stop"

# Find Inno Setup's compiler: -Iscc, PATH, or the default install folders.
if (-not $Iscc) {
    $Iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
    if (-not $Iscc) {
        $Iscc = @("${env:ProgramFiles(x86)}\Inno Setup 7\ISCC.exe", "$env:ProgramFiles\Inno Setup 7\ISCC.exe",
                  "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
                 Where-Object { Test-Path $_ } | Select-Object -First 1
    }
    if (-not $Iscc) { throw "Inno Setup not found. Install it from https://jrsoftware.org/isinfo.php or pass -Iscc <path to ISCC.exe>." }
}
$root = $PSScriptRoot
$app  = Join-Path $root "dist\app"

if (Test-Path $app) { Remove-Item -Recurse -Force $app }
dotnet publish (Join-Path $root "src\DiskLens.csproj") -c Release -r win-x64 --self-contained true `
    -p:PublishReadyToRun=true -p:Version=$Version -p:DebugType=none -p:SatelliteResourceLanguages=en -o $app
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

& $Iscc "/DAppVersion=$Version" "/DSourceDir=$app" (Join-Path $root "installer\DiskLens.iss")
if ($LASTEXITCODE -ne 0) { throw "ISCC failed" }
Get-Item (Join-Path $root "dist\DiskLens-Setup-$Version.exe") | Select-Object Name, @{n='MB';e={[math]::Round($_.Length/1MB,1)}}
