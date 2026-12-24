# Builds the SkinShader asset bundle with Unity 2018.1.9f2 (VaM's version) in batch mode and copies it next to the
# plugin. Needs an activated Unity Personal license (Unity Hub sign-in).
param([string]$Unity = 'C:\Program Files\Unity\Hub\Editor\2018.1.9f2\Editor\Unity.exe',
      [string]$Deploy = 'C:\VaM\BepInEx\plugins\VamPerf',
      [switch]$NoDeploy,   # compile check only: nothing is copied into VaM
      [switch]$Probe,      # test build: include the VAMPERF_PROBE calibration variants (SkinCalibrateAngle); it goes to unity\bundles\probe, never where install.ps1 looks
      [switch]$Check)      # builds nothing: $true when unity\bundles was built from exactly the shader sources that are here now
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$project = Join-Path $root 'unity\SkinShaderBundle'
$log = Join-Path $root 'unity\build_skinshader.log'
$bundles = Join-Path $root $(if ($Probe) { 'unity\bundles\probe' } else { 'unity\bundles' })
$bundle = Join-Path $bundles 'vamperf_skinshader'
$realism = Join-Path $bundles 'vamperf_realism'   # RealismStack's passes, built in the same run (Assets/VamPerf/Realism)
# built_from.txt = what the bundles were built from + the bundles themselves, by content. File dates lie: a checkout gives every source a new one,
# and a stale bundle was once stamped "current" by its date and shipped.
$stamp = Join-Path $bundles 'built_from.txt'
function Get-Sources {
    $a = Join-Path $project 'Assets'   # .meta files and the probe build's own materials are Unity's, not sources
    (Get-ChildItem -LiteralPath $a -Recurse -File | Where-Object { $_.Extension -ne '.meta' -and $_.FullName -notlike '*\ProbeKeep\*' } | Sort-Object FullName |
        ForEach-Object { "$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash) $($_.FullName.Substring($a.Length + 1))" }) -join "`n"
}
function Get-Built { ($bundle, $realism | ForEach-Object { "$((Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash) $(Split-Path $_ -Leaf)" }) -join "`n" }
if ($Check) { return (Test-Path -LiteralPath $stamp) -and (Test-Path -LiteralPath $bundle) -and (Test-Path -LiteralPath $realism) -and [IO.File]::ReadAllText($stamp) -eq "$(Get-Sources)`n$(Get-Built)" }
if (Get-Process Unity -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $Unity }) { throw 'Unity 2018.1.9f2 is open; close it first (one instance per project)' }
. (Join-Path $PSScriptRoot 'vr_descendants.ps1')
if (Get-Process -Name $vrNames -ErrorAction SilentlyContinue) { throw 'SteamVR is running: close it first' }
$sources = Get-Sources; if (Test-Path -LiteralPath $stamp) { Remove-Item -LiteralPath $stamp }
$started = Get-Date
# -vrmode None + VR off in the saved project: the editor must never start SteamVR (it did once).
# No -Wait: it also waits for child processes, so a SteamVR started by the editor would hang the script.
$unityArgs = @('-batchmode', '-quit', '-vrmode', 'None', '-projectPath', "`"$project`"", '-executeMethod', 'VamPerfBuild.Build', '-logFile', "`"$log`"")
if ($Probe) { $unityArgs += '-vamperfProbe' }
$p = Start-Process -FilePath $Unity -ArgumentList $unityArgs -PassThru
$p.WaitForExit()
"Unity exit code: $($p.ExitCode)"
Stop-OwnSteamVR $p.Id $started 'the Unity build'
Select-String -Path $log -Pattern 'VamPerfBuild|error|Shader error|licens' -CaseSensitive:$false | Select-Object -Last 25 | ForEach-Object { $_.Line }
if ($p.ExitCode -ne 0 -or -not (Test-Path $bundle)) { throw "bundle build failed, see $log" }
if (Select-String -Path $log -Pattern 'Shader error' -Quiet) { throw "shader compile errors (bundle NOT deployed), see $log" }
if ((Get-Sources) -ne $sources) { 'NOTE: shader sources changed while Unity was building: this bundle is not marked current, build again' }
elseif (Test-Path $realism) { [IO.File]::WriteAllText($stamp, "$sources`n$(Get-Built)") }
if ($NoDeploy) { "built $bundle ($((Get-Item $bundle).Length) bytes)$(if (Test-Path $realism) { " + vamperf_realism ($((Get-Item $realism).Length) bytes)" }), NOT deployed (-NoDeploy)"; return }
Copy-Item $bundle (Join-Path $Deploy 'vamperf_skinshader.bundle') -Force
"deployed $(Join-Path $Deploy 'vamperf_skinshader.bundle') ($((Get-Item $bundle).Length) bytes)"
if (Test-Path $realism) { Copy-Item $realism (Join-Path $Deploy 'vamperf_realism.bundle') -Force; "deployed vamperf_realism.bundle ($((Get-Item $realism).Length) bytes)" }
