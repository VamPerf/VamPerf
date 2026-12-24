# Whole-tool presets of VamPerf (presets\presets.json): Performance / Balanced / Quality / Ultra,
# plus Off (every VamPerf module switched off = VaM as it is). A preset is a set of values in the modules' BepInEx config
# files; nothing else is touched, and VaM's own settings stay as they are.
#   tools\preset.ps1 -Mode List                       the presets and what they are for
#   tools\preset.ps1 -Mode Show  -Name Balanced       every value of the preset next to what the config files hold now
#   tools\preset.ps1 -Mode Apply -Name Balanced       write the values (VaM must be closed); the files as they were are
#                                                     copied to <VaM>\VamPerf_backup\<time>\config first
# Only the keys a preset names are changed: your own skin look ("My look values", "Custom values"), keys of other
# sections and other people's config files stay. A skin look (Stock / Natural / Soft / Cinematic) sets the five skin
# sliders to that look's values, like choosing it in the settings window.
param(
    [ValidateSet('List', 'Show', 'Apply')][string]$Mode = 'List',
    [string]$Name = '',
    [string]$VamPath = 'C:\VaM',
    [string]$File = (Join-Path (Split-Path $PSScriptRoot -Parent) 'presets\presets.json')
)
$ErrorActionPreference = 'Stop'
$inv = [Globalization.CultureInfo]::InvariantCulture
$data = Get-Content -LiteralPath $File -Raw | ConvertFrom-Json
$cfgDir = Join-Path $VamPath 'BepInEx\config'
$moduleNames = @($data.modules.PSObject.Properties | ForEach-Object Name)

function Format-Value($v) { if ($v -is [bool]) { if ($v) { 'true' } else { 'false' } } elseif ($v -is [double] -or $v -is [decimal] -or $v -is [single]) { ([double]$v).ToString('0.####', $inv) } else { [string]$v } }

# A value may depend on another module being on: { "value": X, "whenOn": "<module>", "otherwise": Y } = X while that module
# is on, else Y. "On" = the preset itself switches that module on, or (when the preset does not name it) its config file
# in the VaM folder says Enabled = true right now. (FasterTextures: on only together with the loading screen.)
function Get-Now($module, $section, $key) {   # what the install's config file holds, $null = not set
    $file = $data.modules.PSObject.Properties[$module]
    if (-not $file) { return $null }
    $path = Join-Path $cfgDir $file.Value; if (Test-Path -LiteralPath $path) { Get-CfgValue ([IO.File]::ReadAllText($path)) $section $key }
}
# { "value": X, "onlyIfNow": Y } = X, but only where the config file holds exactly Y: a preset takes back what Ultra had set (its sky, its pores),
# while a value you chose yourself stays.
# shortcut: a user who picked exactly Ultra's value by hand loses it too; telling them apart needs a record of who set a value.
function Test-Applies($module, $section, $key, $v) { $v -isnot [pscustomobject] -or -not $v.PSObject.Properties['onlyIfNow'] -or (Get-Now $module $section $key) -ieq (Format-Value $v.onlyIfNow) }
function Resolve-Value($preset, $v) {
    if ($v -is [pscustomobject] -and $v.PSObject.Properties['onlyIfNow']) { return $v.value }
    if ($v -isnot [pscustomobject] -or -not $v.PSObject.Properties['whenOn']) { return $v }
    $dep = [string]$v.whenOn; $on = $false
    $inPreset = $preset.PSObject.Properties[$dep]
    if ($inPreset -and $inPreset.Value.PSObject.Properties['General'] -and $inPreset.Value.General.PSObject.Properties['Enabled']) { $on = [bool]$inPreset.Value.General.Enabled }
    else { $on = (Get-Now $dep 'General' 'Enabled') -eq 'true' }
    if ($on) { return $v.value } else { return $v.otherwise }
}

# preset -> ordered list of @{ Module; Section; Key; Value } ; "Off" = every module's General.Enabled = false
function Get-PresetValues($name) {
    $list = New-Object System.Collections.ArrayList
    if ($name -eq 'Off') { foreach ($m in $moduleNames) { [void]$list.Add(@{ Module = $m; Section = 'General'; Key = 'Enabled'; Value = 'false' }) }; return , $list }
    $p = $data.presets.PSObject.Properties[$name]
    if (-not $p) { throw "no preset '$name' (have: $(@($data.presets.PSObject.Properties | ForEach-Object Name) -join ', '), Off)" }
    foreach ($m in $moduleNames) {
        $mod = $p.Value.PSObject.Properties[$m]
        if (-not $mod) { continue }
        foreach ($sec in $mod.Value.PSObject.Properties) { foreach ($kv in $sec.Value.PSObject.Properties) { if (Test-Applies $m $sec.Name $kv.Name $kv.Value) { [void]$list.Add(@{ Module = $m; Section = $sec.Name; Key = $kv.Name; Value = (Format-Value (Resolve-Value $p.Value $kv.Value)) }) } } }
    }
    # the skin look: the preset entry of the settings window + its five slider values
    $look = [string]$p.Value.skinLook
    if ($look) {
        $vals = $data.skinLooks.PSObject.Properties[$look]
        if (-not $vals) { throw "preset '$name' names the skin look '$look', which presets.json does not define" }
        [void]$list.Add(@{ Module = 'skinshader'; Section = 'Skin Upgrades'; Key = 'Preset'; Value = $look })
        foreach ($kv in $vals.Value.PSObject.Properties) { [void]$list.Add(@{ Module = 'skinshader'; Section = 'Skin Upgrades'; Key = $kv.Name; Value = (Format-Value $kv.Value) }) }
    }
    return , $list
}

# BepInEx cfg text: value of [section] key, or $null
function Get-CfgValue([string]$text, $section, $key) {
    $cur = ''
    foreach ($line in $text -split "`r?`n") {
        if ($line -match '^\s*\[(.+)\]\s*$') { $cur = $Matches[1]; continue }
        if ($cur -eq $section -and $line -match ('^\s*' + [regex]::Escape($key) + '\s*=\s*(.*)$')) { return $Matches[1].Trim() }
    }
    return $null
}
# returns the text with [section] key = value set (key line replaced, or added at the end of its section, or a new section)
function Set-CfgValue([string]$text, $section, $key, $value) {
    $lines = New-Object System.Collections.Generic.List[string]
    if ($text) { foreach ($l in $text -split "`r?`n") { $lines.Add($l) } }
    $secStart = -1; $secEnd = $lines.Count; $cur = ''
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match '^\s*\[(.+)\]\s*$') {
            if ($secStart -ge 0 -and $secEnd -eq $lines.Count) { $secEnd = $i }
            $cur = $Matches[1]
            if ($cur -eq $section -and $secStart -lt 0) { $secStart = $i; $secEnd = $lines.Count }
            continue
        }
        if ($cur -eq $section -and $secStart -ge 0 -and $secEnd -eq $lines.Count -and $lines[$i] -match ('^\s*' + [regex]::Escape($key) + '\s*=')) { $lines[$i] = "$key = $value"; return ($lines -join "`r`n") }
    }
    if ($secStart -lt 0) {
        if ($lines.Count -gt 0 -and $lines[$lines.Count - 1].Trim() -ne '') { $lines.Add('') }
        $lines.Add("[$section]"); $lines.Add(''); $lines.Add("$key = $value"); $lines.Add('')
    }
    else {
        $at = $secEnd
        while ($at -gt $secStart + 1 -and $lines[$at - 1].Trim() -eq '') { $at-- }   # before the blank lines that end the section
        $lines.Insert($at, "$key = $value"); $lines.Insert($at, '')
    }
    return ($lines -join "`r`n")
}
function Write-Flushed($path, [string]$text) {
    $bytes = (New-Object Text.UTF8Encoding($false)).GetBytes($text)
    # tmp + flush + replace: a power cut mid-write must never leave the user's cfg (tuned sliders) zero-filled
    $tmp = "$path.tmp"
    $fs = [IO.File]::Open($tmp, 'Create', 'Write', 'None')
    try { $fs.Write($bytes, 0, $bytes.Length); $fs.Flush($true) } finally { $fs.Dispose() }
    if (Test-Path -LiteralPath $path) { [IO.File]::Replace($tmp, $path, [NullString]::Value) } else { [IO.File]::Move($tmp, $path) }
}

if ($Mode -eq 'List') {
    foreach ($p in $data.presets.PSObject.Properties) { "{0,-12} {1}" -f $p.Name, $p.Value.intent }
    "{0,-12} {1}" -f 'Off', 'Every VamPerf module switched off: VaM as it is (the baseline of every measurement).'
    return
}
if (-not $Name) { throw '-Name <preset> is needed (tools\preset.ps1 -Mode List shows them)' }
$values = Get-PresetValues $Name

if ($Mode -eq 'Show') {
    "preset $Name, against the config files in $cfgDir"
    $rows = foreach ($v in $values) {
        $f = Join-Path $cfgDir $data.modules.($v.Module)
        $now = if (Test-Path -LiteralPath $f) { Get-CfgValue (Get-Content -LiteralPath $f -Raw) $v.Section $v.Key } else { $null }
        [pscustomobject]@{ module = $v.Module; section = $v.Section; key = $v.Key; preset = $v.Value; now = $(if ($null -eq $now) { '(not set)' } else { $now }); same = $(if ($null -ne $now -and $now -ieq $v.Value) { '' } else { '<-' }) }
    }
    $rows | Format-Table -AutoSize
    return
}

# ---- Apply ----
if (-not (Test-Path -LiteralPath (Join-Path $VamPath 'VaM.exe'))) { throw "$VamPath is not a VaM folder (no VaM.exe)" }
if (-not (Test-Path -LiteralPath $cfgDir)) { throw "$cfgDir not found: install BepInEx and start VaM once" }
$here = (Resolve-Path -LiteralPath $VamPath).Path.TrimEnd('\')
if (@(Get-Process VaM -ErrorAction SilentlyContinue | Where-Object { $p = try { $_.Path } catch { $null }; -not $p -or (Split-Path $p -Parent).TrimEnd('\') -ieq $here })) { throw "VaM is running from $VamPath`: close it first (it rewrites its config files)" }
$backup = Join-Path $VamPath ("VamPerf_backup\" + (Get-Date -Format 'yyyyMMdd_HHmmss') + '\config')
$changed = 0
foreach ($m in @($values | ForEach-Object { $_.Module } | Select-Object -Unique)) {
    $f = Join-Path $cfgDir $data.modules.$m
    $old = if (Test-Path -LiteralPath $f) { [IO.File]::ReadAllText($f) } else { '' }
    $new = $old
    foreach ($v in $values | Where-Object { $_.Module -eq $m }) { $new = Set-CfgValue $new $v.Section $v.Key $v.Value }
    if ($new -eq $old) { "unchanged  $($data.modules.$m)"; continue }
    if (Test-Path -LiteralPath $f) { [IO.Directory]::CreateDirectory($backup) | Out-Null; Write-Flushed (Join-Path $backup (Split-Path $f -Leaf)) $old }
    Write-Flushed $f $new
    $changed++
    "written    $($data.modules.$m)"
}
if ($changed -and (Test-Path -LiteralPath $backup)) { "the files as they were: $backup" }
"preset $Name applied ($changed files changed). It takes effect at the next start of VaM."
