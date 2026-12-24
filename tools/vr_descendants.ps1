# SteamVR processes started since $Since whose parent chain reaches our own process $RootId. Only those may be stopped: another
# program may start SteamVR at the same time. A chain broken by a launcher that has exited counts as not ours: left running, reported.
$vrNames = 'vrmonitor', 'vrserver', 'vrcompositor', 'vrdashboard', 'vrwebhelper', 'vrstartup', 'vrservice', 'vrserverhelper', 'vrprismhost'
function Stop-OwnSteamVR([int]$RootId, [datetime]$Since, [string]$What) {
    $vr = @(Get-Process -Name $vrNames -ErrorAction SilentlyContinue | Where-Object { try { $_.StartTime -ge $Since } catch { $false } })
    if (-not $vr) { return }
    $procs = @{}; Get-CimInstance Win32_Process | ForEach-Object { $procs[[int]$_.ProcessId] = [int]$_.ParentProcessId }
    $ours = @($vr | Where-Object { Test-Descendant $procs $_.Id $RootId })
    if ($vr.Count -gt $ours.Count) { Write-Host "NOTE: $($vr.Count - $ours.Count) SteamVR process(es) started meanwhile by something else: left running" }
    if ($ours) { $ours | Stop-Process -Force; throw "$What started SteamVR ($($ours.Count) processes, stopped): clean Steam\config items created since $Since" }
}
# $Parents = process id -> parent id
function Test-Descendant([hashtable]$Parents, [int]$Id, [int]$RootId) {
    $seen = @{}
    while ($Parents.ContainsKey($Id) -and -not $seen[$Id]) { $seen[$Id] = 1; $Id = $Parents[$Id]; if ($Id -eq $RootId) { return $true } }
    $false
}
