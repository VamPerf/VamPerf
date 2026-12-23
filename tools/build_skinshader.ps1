# Builds the SkinShader asset bundle with Unity 2018.1.9f2 (VaM's version) in batch mode and copies it next to the
# plugin. Needs an activated Unity Personal license (Unity Hub sign-in).
param([string]$Unity = 'C:\Program Files\Unity\Hub\Editor\2018.1.9f2\Editor\Unity.exe',
      [string]$Deploy = 'C:\VaM\BepInEx\plugins\VamPerf',
      [switch]$NoDeploy,   # compile check only: nothing is copied into VaM
      [switch]$Probe)      # test build: include the VAMPERF_PROBE calibration variants (SkinCalibrateAngle); shipped builds leave them out
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$project = Join-Path $root 'unity\SkinShaderBundle'
$log = Join-Path $root 'unity\build_skinshader.log'
$bundle = Join-Path $root 'unity\bundles\vamperf_skinshader'
if (Get-Process Unity -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $Unity }) { throw 'Unity 2018.1.9f2 is open; close it first (one instance per project)' }
$vrNames = 'vrmonitor', 'vrserver', 'vrcompositor', 'vrdashboard', 'vrwebhelper', 'vrstartup', 'vrservice', 'vrserverhelper', 'vrprismhost'
if (Get-Process -Name $vrNames -ErrorAction SilentlyContinue) { throw 'SteamVR is running: close it first' }
$started = Get-Date
# -vrmode None + VR off in the saved project: the editor must never start SteamVR (it did once).
# No -Wait: it also waits for child processes, so a SteamVR started by the editor would hang the script.
$unityArgs = @('-batchmode', '-quit', '-vrmode', 'None', '-projectPath', "`"$project`"", '-executeMethod', 'VamPerfBuild.Build', '-logFile', "`"$log`"")
if ($Probe) { $unityArgs += '-vamperfProbe' }
$p = Start-Process -FilePath $Unity -ArgumentList $unityArgs -PassThru
$p.WaitForExit()
"Unity exit code: $($p.ExitCode)"
$vr = @(Get-Process -Name $vrNames -ErrorAction SilentlyContinue | Where-Object { try { $_.StartTime -ge $started } catch { $false } })
# only processes whose parent chain reaches this Unity: you may start SteamVR yourself during the build.
# A chain broken by an exited launcher counts as not ours: left running, reported.
$procs = @{}; Get-CimInstance Win32_Process | ForEach-Object { $procs[[int]$_.ProcessId] = [int]$_.ParentProcessId }
$ours = @($vr | Where-Object { $id = $_.Id; $seen = @{}; while ($procs.ContainsKey($id) -and -not $seen[$id]) { $seen[$id] = 1; $id = $procs[$id]; if ($id -eq $p.Id) { return $true } }; $false })
if ($vr.Count -gt $ours.Count) { "NOTE: $($vr.Count - $ours.Count) SteamVR process(es) started during the build by something else: left running" }
if ($ours) { $ours | Stop-Process -Force; throw "the Unity build started SteamVR ($($ours.Count) processes, stopped): clean Steam\config items created since $started" }
Select-String -Path $log -Pattern 'VamPerfBuild|error|Shader error|licens' -CaseSensitive:$false | Select-Object -Last 25 | ForEach-Object { $_.Line }
if ($p.ExitCode -ne 0 -or -not (Test-Path $bundle)) { throw "bundle build failed, see $log" }
if (Select-String -Path $log -Pattern 'Shader error' -Quiet) { throw "shader compile errors (bundle NOT deployed), see $log" }
$realism = Join-Path $root 'unity\bundles\vamperf_realism'   # RealismStack's passes, built in the same run (Assets/VamPerf/Realism)
if ($NoDeploy) { "built $bundle ($((Get-Item $bundle).Length) bytes)$(if (Test-Path $realism) { " + vamperf_realism ($((Get-Item $realism).Length) bytes)" }), NOT deployed (-NoDeploy)"; return }
Copy-Item $bundle (Join-Path $Deploy 'vamperf_skinshader.bundle') -Force
"deployed $(Join-Path $Deploy 'vamperf_skinshader.bundle') ($((Get-Item $bundle).Length) bytes)"
if (Test-Path $realism) { Copy-Item $realism (Join-Path $Deploy 'vamperf_realism.bundle') -Force; "deployed vamperf_realism.bundle ($((Get-Item $realism).Length) bytes)" }
