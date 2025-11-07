<#!
.SYNOPSIS
  Build and deploy EscapeFromDuckovCoopMod DLL to game Mods folder.

.DESCRIPTION
  1) dotnet build (default Release)
  2) Locate project output (netstandard2.1)
  3) Backup existing target DLL (timestamp suffix) unless -NoBackup
  4) Copy DLL (+ optional PDB + Localization folder) to target mod directory
  5) Optional: show summary / open explorer

.PARAMETER TargetModDir
  Destination folder that contains EscapeFromDuckovCoopMod.dll inside the game Mods structure.
  Example: 'D:/BaiduNetdiskDownload/Escape from Duckov1.0.33/Duckov_Data/Mods/EscapeFromDuckovCoopMod'

.PARAMETER Configuration
  Build configuration (Debug/Release). Default Release.

.PARAMETER IncludePdb
  Also copy PDB symbol file (useful for debugging).

.PARAMETER NoBackup
  Do not create a timestamped backup of existing DLL.

.PARAMETER Open
  Open the target folder in Explorer after deploy.

.PARAMETER DryRun
  Show what would be done without copying.

.EXAMPLE
  ./BuildAndDeploy.ps1 -TargetModDir "D:/Game/Duckov_Data/Mods/EscapeFromDuckovCoopMod" -IncludePdb

.NOTES
  You can set an env var $env:DUCKOV_MOD_DIR to avoid passing -TargetModDir every time.
#>

[CmdletBinding()] param(
  [string]$TargetModDir = $env:DUCKOV_MOD_DIR,
  [ValidateSet('Debug','Release')][string]$Configuration = 'Release',
  [switch]$IncludePdb,
  [switch]$NoBackup,
  [switch]$Open,
  [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$script:Step = 0
function Step($msg){ $script:Step++; Write-Host ("[#${script:Step}] $msg") -ForegroundColor Cyan }
function Warn($msg){ Write-Host ("[WARN] $msg") -ForegroundColor Yellow }
function Fail($msg){ Write-Host ("[FAIL] $msg") -ForegroundColor Red; exit 1 }

# Resolve repo root (directory of this script)
$RepoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $RepoRoot

# Find the project (assume unique .csproj under EscapeFromDuckovCoopMod folder)
$ProjectPath = Join-Path $RepoRoot 'EscapeFromDuckovCoopMod' 'EscapeFromDuckovCoopMod.csproj'
if(-not (Test-Path $ProjectPath)){ Fail "Project file not found: $ProjectPath" }

if(-not $TargetModDir){
  Fail "TargetModDir not specified and DUCKOV_MOD_DIR not set. Provide -TargetModDir or set $env:DUCKOV_MOD_DIR."
}
if(-not (Test-Path $TargetModDir)){
  Warn "TargetModDir does not exist. Creating: $TargetModDir"
  if(-not $DryRun){ New-Item -ItemType Directory -Force -Path $TargetModDir | Out-Null }
}

$OutDir = Join-Path (Split-Path $ProjectPath -Parent) "bin/$Configuration/netstandard2.1"
$DllName = 'EscapeFromDuckovCoopMod.dll'
$PdbName = 'EscapeFromDuckovCoopMod.pdb'
$DepsName = 'EscapeFromDuckovCoopMod.deps.json'

Step "Building project ($Configuration)"
$buildCmd = "dotnet build `"$ProjectPath`" -c $Configuration --nologo"
Write-Host "CMD> $buildCmd" -ForegroundColor DarkGray
if(-not $DryRun){
  $build = & dotnet build $ProjectPath -c $Configuration --nologo
  if($LASTEXITCODE -ne 0){ Fail "dotnet build failed" }
}

if(-not (Test-Path (Join-Path $OutDir $DllName))){ Fail "Build output DLL not found: $(Join-Path $OutDir $DllName)" }

Step "Preparing deploy list"
$Files = @()
$Files += (Join-Path $OutDir $DllName)
if($IncludePdb -and (Test-Path (Join-Path $OutDir $PdbName))){ $Files += (Join-Path $OutDir $PdbName) }
if(Test-Path (Join-Path $OutDir $DepsName)){ $Files += (Join-Path $OutDir $DepsName) }

# Localization directory (copy whole folder)
$LocSrc = Join-Path $OutDir 'Localization'
$LocDest = Join-Path $TargetModDir 'Localization'
$HasLoc = Test-Path $LocSrc

Step "Backing up existing DLL (unless disabled)"
$TargetDll = Join-Path $TargetModDir $DllName
if(Test-Path $TargetDll -and -not $NoBackup){
  $stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
  $bak = "$TargetDll.bak_$stamp"
  if($DryRun){ Write-Host "Would backup $TargetDll -> $bak" }
  else { Copy-Item $TargetDll $bak -Force }
}
elseif(-not (Test-Path $TargetDll)){
  Warn "No existing DLL to backup (fresh deploy)."
}

Step "Copying files"
foreach($f in $Files){
  $dest = Join-Path $TargetModDir (Split-Path $f -Leaf)
  if($DryRun){ Write-Host "Would copy $f -> $dest" }
  else { Copy-Item $f $dest -Force }
}

if($HasLoc){
  Step "Sync Localization folder"
  if($DryRun){ Write-Host "Would sync $LocSrc -> $LocDest" }
  else {
    if(Test-Path $LocDest){ Remove-Item $LocDest -Recurse -Force }
    Copy-Item $LocSrc $LocDest -Recurse -Force
  }
}
else {
  Warn "No Localization folder found in output (skipped)."
}

# Optional hash info
$NewHash = (Get-FileHash (Join-Path $TargetModDir $DllName) -Algorithm SHA256).Hash
Step "Deploy complete"
Write-Host " Deployed: $DllName" -ForegroundColor Green
Write-Host "   -> $TargetModDir" -ForegroundColor Green
Write-Host "   SHA256: $NewHash" -ForegroundColor DarkGreen
Write-Host "   Configuration: $Configuration" -ForegroundColor DarkGreen
if($IncludePdb){ Write-Host "   Symbols: copied" -ForegroundColor DarkGreen }
if($DryRun){ Write-Host "(DryRun mode - no changes were made)" -ForegroundColor Yellow }

if($Open -and -not $DryRun){
  Step "Opening Explorer"
  Start-Process explorer.exe $TargetModDir
}

Pop-Location
