# Installs VamPerf from the ready-made download: INSTALL.cmd, CHANGE PRESET.cmd and UNINSTALL.cmd run this script. It finds the VaM folder, gets BepInEx
# (the mod loader) from its official page if it is missing, and leaves the real work to tools\install.ps1 and tools\preset.ps1.
#   tools\setup.ps1 -Action Install | Preset | Uninstall  [-VamPath <folder>] [-Preset <name>] [-Yes]
# -Yes answers every question with its default (no questions at all: for scripts).
param(
    [ValidateSet('Install', 'Preset', 'Uninstall')][string]$Action = 'Install',
    [string]$VamPath = '',
    [string]$Preset = '',
    [switch]$Yes
)
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
$root = Split-Path $PSScriptRoot -Parent
$bepUrl = 'https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.5/BepInEx_win_x64_5.4.23.5.zip'
$bepSha = '82f9878551030f54657792c0740d9d51a09500eeae1fba21106b0c441e6732c4'   # the official file's; anything else is refused
$presets = [ordered]@{
    '1' = @('Performance', 'the most fps, VaM''s own skin')
    '2' = @('Balanced', 'faster, and it looks almost like plain VaM. Start here')
    '3' = @('Quality', 'nicer skin, when VaM already runs well')
    '4' = @('Ultra', 'the best picture, needs a strong PC')
    '0' = @('Off', 'everything off')
}
function Say([string]$text, $color = 'Gray') { Write-Host $text -ForegroundColor $color }
function Ask([string]$question, [string]$default) { if ($Yes) { return $default }; $a = ([string](Read-Host $question)).Trim(); if ($a) { $a } else { $default } }
function Find-Vam {
    if ($VamPath) { if (-not (Test-Path -LiteralPath (Join-Path $VamPath 'VaM.exe'))) { throw "There is no VaM.exe in $VamPath" }; return (Resolve-Path -LiteralPath $VamPath).Path }
    for ($d = $root; $d; $d = Split-Path $d -Parent) { if (Test-Path -LiteralPath (Join-Path $d 'VaM.exe')) { return $d } }   # unpacked inside the VaM folder
    Say 'Choose VaM.exe in the window that opens now.'
    Add-Type -AssemblyName System.Windows.Forms
    $pick = New-Object Windows.Forms.OpenFileDialog -Property @{ Title = 'Choose VaM.exe in your VaM folder'; Filter = 'VaM.exe|VaM.exe' }
    $front = New-Object Windows.Forms.Form -Property @{ TopMost = $true }   # without it the window can open behind this one
    try { if ($pick.ShowDialog($front) -ne 'OK') { throw 'No VaM folder chosen' } } finally { $front.Dispose() }
    Split-Path $pick.FileName -Parent
}
function Install-Loader($vam) {
    if (Test-Path -LiteralPath (Join-Path $vam 'BepInEx\core\BepInEx.dll')) { return }
    if (Test-Path -LiteralPath (Join-Path $vam 'winhttp.dll')) { throw "Another mod loader seems to be in $vam (winhttp.dll, but no BepInEx). Remove it first" }
    Say 'VamPerf needs BepInEx 5, a free mod loader. It is not in this VaM folder yet.'
    if ((Ask 'Download it now from its official page on GitHub (1 MB)? Y / N [Y]' 'Y') -notmatch '^[yY]') { throw "BepInEx is needed. You can get it yourself: $bepUrl  Unpack it next to VaM.exe and run INSTALL again" }
    $tmp = Join-Path ([IO.Path]::GetTempPath()) "VamPerf_$([guid]::NewGuid().ToString('N'))"; New-Item -ItemType Directory $tmp | Out-Null
    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        try { Invoke-WebRequest -UseBasicParsing -Uri $bepUrl -OutFile "$tmp\b.zip" } catch { throw "The download did not work ($($_.Exception.Message)). Get it yourself: $bepUrl  Unpack it next to VaM.exe and run INSTALL again" }
        if ((Get-FileHash -LiteralPath "$tmp\b.zip").Hash -ne $bepSha) { throw 'The downloaded file is not the official one (wrong checksum). Nothing was installed' }
        Add-Type -AssemblyName System.IO.Compression.FileSystem; [IO.Compression.ZipFile]::ExtractToDirectory("$tmp\b.zip", "$tmp\b")
        # winhttp.dll last: only with it does VaM load BepInEx, so a copy that was cut off changes nothing
        foreach ($n in 'BepInEx', 'changelog.txt', 'doorstop_config.ini', '.doorstop_version', 'winhttp.dll') { if ($n -ne 'changelog.txt') { Copy-Item -LiteralPath "$tmp\b\$n" -Destination $vam -Recurse -Force } }
    } finally { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
    Say 'BepInEx is installed.' Green
}
function Set-Preset($vam, [bool]$hasSettings) {
    $name = $Preset
    if (-not $name) {
        Say ''; Say 'Which preset do you want?' White
        foreach ($k in $presets.Keys) { Say ("  {0}  {1,-12} {2}" -f $k, $presets[$k][0], $presets[$k][1]) }
        $keep = $hasSettings -and $Action -eq 'Install'
        do { $a = if ($keep) { Ask 'Type a number, or press Enter to keep your settings' 'keep' } else { Ask 'Type a number [2]' '2' } } until ($presets.Contains($a) -or ($keep -and $a -eq 'keep'))
        if ($a -eq 'keep') { Say 'Your settings stay as they are.' Green; return }
        $name = $presets[$a][0]
    }
    New-Item -ItemType Directory -Force (Join-Path $vam 'BepInEx\config') | Out-Null   # BepInEx makes it at VaM's first start
    & (Join-Path $PSScriptRoot 'preset.ps1') -Mode Apply -Name $name -VamPath $vam | Out-Null
    Say "Preset $name is set." Green
}

try {
    $vam = Find-Vam
    Say "VaM folder: $vam" White
    if ($Action -ne 'Uninstall' -and $Action -ne 'Install' -and -not (Test-Path -LiteralPath (Join-Path $vam 'BepInEx\plugins\VamPerf'))) { throw 'VamPerf is not installed in this VaM folder. Run INSTALL first' }
    if ($Action -eq 'Install') {
        $had = @(Get-ChildItem -LiteralPath (Join-Path $vam 'BepInEx\config') -Filter 'dev.vamperf.*.cfg' -ErrorAction SilentlyContinue).Count -gt 0
        Install-Loader $vam
        Say 'Copying VamPerf ...'
        & (Join-Path $PSScriptRoot 'install.ps1') -Mode Install -VamPath $vam -From (Join-Path $root 'files') | Where-Object { $_ -match '^NOTE' } | ForEach-Object { Say $_ Yellow }
        Say 'VamPerf is installed.' Green
        Set-Preset $vam $had
        Say ''; Say 'Done. Start VaM as always.' Green
    }
    elseif ($Action -eq 'Preset') { Set-Preset $vam $true; Say 'It works from the next start of VaM.' }
    else {
        if ((Ask 'Remove VamPerf from this VaM folder? Y / N [Y]' 'Y') -notmatch '^[yY]') { Say 'Nothing was changed.'; return }
        & (Join-Path $PSScriptRoot 'install.ps1') -Mode Uninstall -VamPath $vam | Where-Object { $_ -match '^(NOTE|STILL THERE)' } | ForEach-Object { Say $_ Yellow }
        Say 'VamPerf is removed. Your settings are in VamPerf_backup in the VaM folder.' Green
        Say 'BepInEx stays, because other mods may need it. If you have no other mods, you can delete these from the VaM folder:'
        Say '  the folder BepInEx, winhttp.dll, doorstop_config.ini and .doorstop_version'
    }
}
catch {
    Say ''; Say ($_.Exception.Message.TrimEnd('.') + '.') Red
    if ($_.Exception.Message -match 'denied') { Say 'Windows does not allow changes in this folder. Right-click the file you started and choose "Run as administrator".' Yellow }
    exit 1
}
