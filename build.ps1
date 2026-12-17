param(
    [string]$GameDir = 'D:\Steam\steamapps\common\Nuclear Option'
)
$ErrorActionPreference = 'Stop'
$w = $PSScriptRoot

$bakManaged = 'C:\Users\MSI\Desktop\no-skills\NO035_Backup\Managed_035'
$bakCore    = 'C:\Users\MSI\Desktop\no-skills\NO035_Backup\BepInEx_035\core'

$m = if (Test-Path "$GameDir\NuclearOption_Data\Managed\Assembly-CSharp.dll") { "$GameDir\NuclearOption_Data\Managed" } else { $bakManaged }
$b = if (Test-Path "$GameDir\BepInEx\core\BepInEx.dll") { "$GameDir\BepInEx\core" } else { $bakCore }

if (-not (Test-Path "$m\Assembly-CSharp.dll")) { throw "Managed folder not found: $m" }
if (-not (Test-Path "$b\BepInEx.dll")) { throw "BepInEx core folder not found: $b" }

$csc = (Get-ChildItem 'C:\Program Files\dotnet\sdk' -Recurse -Filter 'csc.dll' | Sort-Object FullName -Descending | Select-Object -First 1).FullName
if (-not $csc) { throw 'Roslyn csc.dll not found under C:\Program Files\dotnet\sdk' }

$refs = @()
Get-ChildItem $m -Filter *.dll | Where-Object { $_.Name -ne '0Harmony20.dll' } | ForEach-Object { $refs += "-r:$($_.FullName)" }
Get-ChildItem $b -Filter *.dll | Where-Object { $_.Name -ne '0Harmony20.dll' } | ForEach-Object { $refs += "-r:$($_.FullName)" }

$patcherOut = Join-Path $w 'NO035CompatPatcher.dll'
$bridgeOut  = Join-Path $w 'NO035CompatBridge.dll'

$pArgs = @($csc, '-nologo', '-nostdlib', '-noconfig', '-target:library', '-langversion:latest',
           '-optimize+', '-deterministic', "-out:$patcherOut") + $refs + (Join-Path $w 'src\NO035CompatPatcher.cs')
& dotnet $pArgs
if ($LASTEXITCODE -ne 0) { Write-Host "PATCHER BUILD FAILED ($LASTEXITCODE)"; exit $LASTEXITCODE }
Write-Host ("BUILD OK: {0} ({1} bytes)" -f $patcherOut, (Get-Item $patcherOut).Length)

$bArgs = @($csc, '-nologo', '-nostdlib', '-noconfig', '-target:library', '-langversion:latest',
           '-optimize+', '-deterministic', "-out:$bridgeOut") + $refs + (Join-Path $w 'src\NO035CompatBridge.cs')
& dotnet $bArgs
if ($LASTEXITCODE -ne 0) { Write-Host "BRIDGE BUILD FAILED ($LASTEXITCODE)"; exit $LASTEXITCODE }
Write-Host ("BUILD OK: {0} ({1} bytes)" -f $bridgeOut, (Get-Item $bridgeOut).Length)
