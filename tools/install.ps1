# Installs VamPerf into a VaM folder that already has BepInEx 5 (x64), or removes it again so the folder is as it was
# without VamPerf. VamPerf never changes a file of VaM itself: installing = copying our own DLLs (and the skin shader
# bundle, and RealismStack's starter HDRIs into its subfolder hdri) into BepInEx\plugins\VamPerf; uninstalling = removing exactly those again and moving our config files into a
# backup folder. Every module is off by default after an install (choose a preset with tools\preset.ps1, or switch
# single modules on in their cfg files or in the settings window of the BepInEx Configuration Manager, if you have it).
#   tools\install.ps1 -Mode Status                      what is installed, which modules are switched on
#   tools\install.ps1 -Mode Install                     build every module from this repo and install it
#   tools\install.ps1 -Mode Install -From <folder>      install prebuilt files from a folder (a release) instead of building
#   tools\install.ps1 -Mode Install -WithProfiler       also the Profiler (measuring tool, not needed to use VamPerf)
#   tools\install.ps1 -Mode Uninstall                   remove VamPerf; configs go to <VaM>\VamPerf_backup\<time>\config
#   tools\install.ps1 -Mode Uninstall -KeepConfig       remove the plugin files only, leave our cfg files where they are
#   tools\install.ps1 -Mode Uninstall -RemoveData       also delete BepInEx\VamPerf: measurements and reports, SmartLoading's scene pictures and load
#                                                       times, scene lists (only PluginTrust's "trust all" list is kept)
# Not installed by this script (not ours, never shipped by us): BepInEx itself and other people's plugins.
# Refuses while VaM runs.
param(
    [ValidateSet('Status', 'Install', 'Uninstall')][string]$Mode = 'Status',
    [string]$VamPath = 'C:\VaM',
    [string]$From = '',                  # Install: folder with prebuilt VamPerf.*.dll (+ vamperf_skinshader.bundle, VamPerfDlss.dll, nvngx_dlss.dll); '' = build from source
    [string]$BuildAgainst = '',          # Install from source: VaM folder whose VaM_Data\Managed the build references ('' = $VamPath)
    [switch]$WithProfiler,
    [switch]$KeepConfig,
    [switch]$RemoveData
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if (Test-Path -LiteralPath $VamPath) { $VamPath = (Resolve-Path -LiteralPath $VamPath).Path.TrimEnd('\') }   # a relative path too: names inside the plugin folder are cut from the full path
$plug = Join-Path $VamPath 'BepInEx\plugins\VamPerf'
$cfgDir = Join-Path $VamPath 'BepInEx\config'
$manifest = Join-Path $plug 'vamperf_install.json'
$lock = Join-Path $VamPath 'VamPerf_INSTALLING.txt'
$vanillaSha = 'b368d7a6bf3c2a51861741d26c13a0e92e687db55c99c6285320717d7e4978db'   # Assembly-CSharp.dll of VaM 1.22.0.13
# only files with these names are ever removed from the plugin folder
$oursPattern = '^(VamPerf\.[A-Za-z0-9]+\.(dll|pdb|exe|exe\.config)|vamperf_[a-z0-9_]+\.bundle|vamperf_install\.json|BebasNeue-Regular\.ttf|BebasNeue-OFL\.txt|VamPerfDlss\.dll|nvngx_dlss\.dll)$' # v0.4: SmartLoading's overlay exe + its font (SIL OFL); v0.9: DLSS' native side + NVIDIA's DLSS runtime (only in our folder)

function Get-Sha($p) { (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLower() }
function Copy-Flushed($src, $dst) {
    # the copy must be on the disk, not only in the cache (a power cut can zero-fill freshly written files)
    [IO.Directory]::CreateDirectory((Split-Path $dst -Parent)) | Out-Null
    $bytes = [IO.File]::ReadAllBytes($src)
    $fs = [IO.File]::Open($dst, 'Create', 'Write', 'None')
    try { $fs.Write($bytes, 0, $bytes.Length); $fs.Flush($true) } finally { $fs.Dispose() }
}
# v0.6: RealismStack's starter HDRIs (CC0, Poly Haven; credits in CREDITS.txt) live in the plugin folder's own subfolder hdri.
# The user's own HDRIs are in Custom\Images\HDRI, which this script never touches. RealismStack's picker also lists this
# folder, so a file somebody put here, or a starter somebody replaced, is NOT ours: in hdri only files that the install
# record names count as ours, and Uninstall removes one only while it still has the recorded hash.
$hdriPattern = '^(.+\.hdr|CREDITS\.txt)$'   # what Install takes from the source folder
function Get-Rel($f) { $f.FullName.Substring($plug.Length).TrimStart('\') }   # name inside the plugin folder, as the install record has it
function Get-Recorded {
    # name -> sha256 from the install record ('' when there is none or it cannot be read)
    $r = @{}
    if (Test-Path -LiteralPath $manifest) { try { foreach ($e in (Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json).files) { $r[[string]$e.name] = [string]$e.sha256 } } catch { } }
    $r
}
function Get-OurFiles {
    if (-not (Test-Path -LiteralPath $plug)) { return @() }
    $f = @(Get-ChildItem -LiteralPath $plug -File | Where-Object { $_.Name -match $oursPattern })
    $h = Join-Path $plug 'hdri'
    if (Test-Path -LiteralPath $h) { $rec = Get-Recorded; $f += @(Get-ChildItem -LiteralPath $h -File | Where-Object { $rec.ContainsKey((Get-Rel $_)) }) }
    @($f)
}
function Get-OurConfigs { if (Test-Path -LiteralPath $cfgDir) { @(Get-ChildItem -LiteralPath $cfgDir -File -Filter 'dev.vamperf.*') } else { @() } }
function Assert-Free {
    # a VaM started from this folder (a VaM whose path cannot be read counts as this one)
    $here = (Resolve-Path -LiteralPath $VamPath).Path.TrimEnd('\')
    $running = @(Get-Process VaM -ErrorAction SilentlyContinue | Where-Object { $p = try { $_.Path } catch { $null }; -not $p -or (Split-Path $p -Parent).TrimEnd('\') -ieq $here })
    if ($running) { throw "VaM is running from $VamPath`: close it first" }
    # SmartLoading's loading-screen process (its own exe in the plugin folder): while it runs, Windows keeps the exe locked and
    # an install or uninstall would stop half way. It ends with VaM; one that is still there is closed by hand.
    $overlay = @(Get-Process VamPerf.LoadingOverlay -ErrorAction SilentlyContinue | Where-Object { $p = try { $_.Path } catch { $null }; -not $p -or (Split-Path $p -Parent).TrimEnd('\') -ieq $plug.TrimEnd('\') })
    if ($overlay) { throw "VamPerf's loading screen (VamPerf.LoadingOverlay.exe, process $($overlay.Id -join ', ')) is still running from $plug`: end it in the Task Manager first" }
    if (-not $script:held -and (Test-Path -LiteralPath $lock)) { throw "another VamPerf installer is working in $VamPath. Try again when it is done; if none is open, delete $lock" }
}
# From here on files change: the lock file keeps a second installer away. The open handle deletes it however this run ends.
$held = $null
function Enter-Install {
    try {
        $script:held = New-Object IO.FileStream($lock, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]'ReadWrite, Delete', 4096, [IO.FileOptions]'WriteThrough, DeleteOnClose')
        $b = [Text.Encoding]::UTF8.GetBytes("VamPerf installer ($Mode)`r`nstart $(Get-Date -Format s)`r`n"); $script:held.Write($b, 0, $b.Length); $script:held.Flush($true)
    } catch [IO.IOException] { if (-not (Test-Path -LiteralPath $lock)) { throw } }   # it exists: Assert-Free says so
    Assert-Free
}
function Show-Status {
    "VaM folder: $VamPath"
    "BepInEx: $(if (Test-Path -LiteralPath (Join-Path $VamPath 'BepInEx\core\BepInEx.dll')) { 'present' } else { 'NOT installed' })"
    $files = Get-OurFiles
    if (-not $files) { 'VamPerf: not installed (no VamPerf file in BepInEx\plugins\VamPerf)' }
    else {
        $m = if (Test-Path -LiteralPath $manifest) { try { Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json } catch { $null } } else { $null }
        "VamPerf: $(@($files | Where-Object Name -ne 'vamperf_install.json').Count) files in $plug" + $(if ($m) { " (installed $($m.installedAt) from $($m.source))" } else { ' (no install record: deployed by a build)' })
        foreach ($f in $files | Where-Object Name -ne 'vamperf_install.json' | Sort-Object { Get-Rel $_ }) {
            $rel = Get-Rel $f
            $rec = if ($m) { $m.files | Where-Object name -eq $rel } else { $null }
            $state = if (-not $rec) { '' } elseif ($rec.sha256 -eq (Get-Sha $f.FullName)) { 'as installed' } else { 'CHANGED since the install' }
            "  {0,-30} {1,9} B  {2}  {3}" -f $rel, $f.Length, $f.LastWriteTime.ToString('yyyy-MM-dd HH:mm'), $state
        }
    }
    foreach ($c in Get-OurConfigs | Where-Object Extension -eq '.cfg') {
        $on = [regex]::Match([IO.File]::ReadAllText($c.FullName), '(?ms)^\[General\]((?!^\[).)*?^Enabled\s*=\s*(\w+)')   # the module's own switch: [Eyes] / [Hair] have an Enabled too
        "  config {0,-44} Enabled = {1}" -f $c.Name, $(if ($on.Success) { $on.Groups[2].Value } else { '?' })
    }
    $asm = Join-Path $VamPath 'VaM_Data\Managed\Assembly-CSharp.dll'
    if (Test-Path -LiteralPath $asm) { "VaM's own code (Assembly-CSharp.dll): $(if ((Get-Sha $asm) -eq $vanillaSha) { 'vanilla 1.22.0.13, untouched' } else { 'NOT the vanilla 1.22.0.13 file (another patch replaced it; VamPerf did not)' })" }
}

if (-not (Test-Path -LiteralPath (Join-Path $VamPath 'VaM.exe'))) { throw "$VamPath is not a VaM folder (no VaM.exe)" }

if ($Mode -eq 'Status') { Show-Status; return }

Assert-Free
$stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
$backup = Join-Path $VamPath "VamPerf_backup\$stamp"

try {   # (not indented) its finally gives the lock back, also when the user stops the script
if ($Mode -eq 'Install') {
    if (-not (Test-Path -LiteralPath (Join-Path $VamPath 'BepInEx\core\BepInEx.dll'))) {
        throw "BepInEx 5 (x64) is not installed in $VamPath. Get the official 5.4.x x64 release from github.com/BepInEx/BepInEx, unpack it next to VaM.exe, start VaM once, then run this again."
    }
    # 1. collect the files to install
    $src = @()
    if ($From) {
        if (-not (Test-Path -LiteralPath $From)) { throw "folder $From not found" }
        $src = @(Get-ChildItem -LiteralPath $From -File | Where-Object { $_.Name -match '^VamPerf\.[A-Za-z0-9]+\.(dll|exe|exe\.config)$' -or $_.Name -match '^vamperf_[a-z0-9_]+\.bundle$' -or $_.Name -match '^BebasNeue-(Regular\.ttf|OFL\.txt)$' })
        $source = (Resolve-Path -LiteralPath $From).Path
    }
    else {
        $dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
        if (-not (Test-Path -LiteralPath $dotnet)) { $cmd = Get-Command dotnet -ErrorAction SilentlyContinue; if (-not $cmd) { throw 'the .NET SDK (dotnet) was not found: install it, or use -From <folder with prebuilt files>' }; $dotnet = $cmd.Source }
        else { $env:DOTNET_ROOT = Split-Path $dotnet -Parent }
        $against = if ($BuildAgainst) { $BuildAgainst } else { $VamPath }
        foreach ($proj in Get-ChildItem (Join-Path $root 'src') -Directory | Where-Object Name -like 'VamPerf.*') {
            "building $($proj.Name) ..."
            $out = & $dotnet build $proj.FullName -c Release -p:NoDeploy=true "-p:VamPath=$against" 2>&1
            if ($LASTEXITCODE -ne 0) { $out | Select-Object -Last 15; throw "build of $($proj.Name) failed: nothing was installed" }
            if ($proj.Name -eq 'VamPerf.LoadingOverlay') {
                # v0.4: SmartLoading's desktop loading screen = its own process (.NET Framework 4.8 exe) + its font (SIL OFL)
                $o = Join-Path $proj.FullName 'bin\Release\net48'
                foreach ($n in 'VamPerf.LoadingOverlay.exe', 'VamPerf.LoadingOverlay.exe.config', 'BebasNeue-Regular.ttf', 'BebasNeue-OFL.txt') {
                    if (-not (Test-Path -LiteralPath (Join-Path $o $n))) { throw "$n missing after the build" }
                    $src += Get-Item -LiteralPath (Join-Path $o $n)
                }
                continue
            }
            $dll = Join-Path $proj.FullName "bin\Release\net35\$($proj.Name).dll"
            if (-not (Test-Path -LiteralPath $dll)) { throw "$dll missing after the build" }
            $src += Get-Item -LiteralPath $dll
        }
        # the shader bundles are a build product too (Unity editor, about 1 min): taken only when they were built from exactly these shader sources
        $builder = Join-Path $PSScriptRoot 'build_skinshader.ps1'
        if (-not (& $builder -Check)) {
            $unity = 'C:\Program Files\Unity\Hub\Editor\2018.1.9f2\Editor\Unity.exe'
            if (Test-Path -LiteralPath $unity) { 'building the shader bundles (Unity 2018.1.9f2, about 1 min) ...'; & $builder -Unity $unity -NoDeploy | Select-Object -Last 2 }
            else { 'NOTE: the shader bundles do not match the shader sources and Unity 2018.1.9f2 is not installed: they cannot be rebuilt here' }
        }
        if (& $builder -Check) { foreach ($x in 'vamperf_skinshader', 'vamperf_realism') { $src += Get-Item -LiteralPath (Join-Path $root "unity\bundles\$x") } }
        $git = try { (& git -C $root rev-parse --short HEAD 2>$null) } catch { '' }
        $source = "source" + $(if ($git) { " @ $git" } else { '' })
    }
    if (-not $WithProfiler) { $src = @($src | Where-Object Name -ne 'VamPerf.Profiler.dll') }
    # v0.9 DLSS: our native side (native\VamPerfDlss, built with MSVC against NVIDIA's SDK) + NVIDIA's runtime nvngx_dlss.dll. The SDK never
    # enters git (its licence): the runtime comes from the SDK folder (DLSS_SDK, default <repo>\dlss_sdk) or the release folder.
    if ($src | Where-Object Name -eq 'VamPerf.Dlss.dll') {
        $sdk = if ($env:DLSS_SDK) { $env:DLSS_SDK } else { Join-Path $root 'dlss_sdk' }
        $nat = if ($From) { Join-Path $From 'VamPerfDlss.dll' } else { Join-Path $root 'native\VamPerfDlss\VamPerfDlss.dll' }
        $ngx = if ($From) { Join-Path $From 'nvngx_dlss.dll' } else { Join-Path $sdk 'lib\Windows_x86_64\rel\nvngx_dlss.dll' }
        if (-not $From -and -not (Test-Path -LiteralPath (Join-Path $sdk 'include'))) { $nat = Join-Path $sdk 'include (missing: NVIDIA''s DLSS SDK is needed to build the native side)' }   # never ship an old native build
        elseif (-not $From) {
            'building DLSS'' native side (MSVC) ...'
            & cmd /c ('"' + (Join-Path $root 'native\VamPerfDlss\build.cmd') + '" 2>&1') | Select-Object -Last 2   # stderr inside cmd: vcvars' harmless 'vswhere' line must not stop the install
            if ($LASTEXITCODE -ne 0) { throw "build of native\VamPerfDlss failed: nothing was installed" }
        }
        if ((Test-Path -LiteralPath $nat) -and (Test-Path -LiteralPath $ngx)) { $src += Get-Item -LiteralPath $nat; $src += Get-Item -LiteralPath $ngx }
        else { $src = @($src | Where-Object Name -ne 'VamPerf.Dlss.dll'); "NOTE: VamPerf.Dlss is left out: $(if (-not (Test-Path -LiteralPath $nat)) { "no $nat" } else { "no NVIDIA runtime $ngx" })" }
    }
    if (-not ($src | Where-Object Name -like 'VamPerf.*.dll')) { throw 'no VamPerf DLL found to install' }
    # A DLL and its shader bundle belong together: one that comes without its bundle is left out, an installed one stays as it is with its own bundle.
    # RealismStack also works without any bundle (VaM's own FXAA), so it is left out only when an older one is installed.
    foreach ($m in @('VamPerf.SkinShader', 'vamperf_skinshader'), @('VamPerf.RealismStack', 'vamperf_realism')) {
        if (-not ($src | Where-Object Name -eq "$($m[0]).dll") -or ($src | Where-Object Name -in $m[1], "$($m[1]).bundle")) { continue }
        if ($m[1] -eq 'vamperf_realism' -and -not (Test-Path -LiteralPath (Join-Path $plug 'vamperf_realism.bundle'))) { 'NOTE: no vamperf_realism bundle: RealismStack runs without its own passes'; continue }
        "NOTE: $($m[0]) is left out: there is no matching $($m[1]) bundle (tools\build_skinshader.ps1 -NoDeploy builds it)"
        $src = @($src | Where-Object Name -ne "$($m[0]).dll")
    }

    # 2. copy (flushed), keeping a copy of every different file that gets replaced
    Enter-Install
    $files = @()
    $todo = @($src | ForEach-Object { [pscustomobject]@{ File = $_; Name = $(if ($_.Name -match '^vamperf_[a-z0-9_]+$') { "$($_.Name).bundle" } else { $_.Name }) } })   # Unity's bundle files have no extension
    # the starter HDRIs: assets\hdri of the repo, or the folder hdri of a release
    $hdriSrc = if ($From) { Join-Path $From 'hdri' } else { Join-Path $root 'assets\hdri' }
    if (Test-Path -LiteralPath $hdriSrc) { $todo += @(Get-ChildItem -LiteralPath $hdriSrc -File | Where-Object { $_.Name -match $hdriPattern } | ForEach-Object { [pscustomobject]@{ File = $_; Name = "hdri\$($_.Name)" } }) }
    else { "NOTE: no starter HDRIs found ($hdriSrc): RealismStack's HDRI presets need them, or your own files in Custom\Images\HDRI" }
    # our files from an earlier install that this one does not bring: the Profiler (on by default, a measuring tool) goes when
    # -WithProfiler is not given; anything else stays as it was (a module left out above keeps its installed, matching files)
    $names = @($todo | ForEach-Object Name)
    $done = @()   # (destination, backup or $null, new) of every file this run changed: a failure puts them all back
    $keptOld = @()   # our files that stay as installed: they go into the new record too
    foreach ($old in @(Get-OurFiles | Where-Object { $names -notcontains (Get-Rel $_) -and (Get-Rel $_) -ne 'vamperf_install.json' })) {
        $rel = Get-Rel $old
        if ($rel -eq 'VamPerf.Profiler.dll' -and -not $WithProfiler) { Copy-Flushed $old.FullName (Join-Path $backup "plugins\$rel"); $done += ,@($old.FullName, (Join-Path $backup "plugins\$rel"), $false); Remove-Item -LiteralPath $old.FullName -Force; "removed $rel (not asked for: -WithProfiler)" }
        else { $keptOld += $old; "NOTE: left as installed before (not part of this install): $rel" }
    }
    try {
        foreach ($t in $todo) {
            $f = $t.File; $name = $t.Name
            $dst = Join-Path $plug $name; $bk = $null
            $sha = Get-Sha $f.FullName; $isNew = -not (Test-Path -LiteralPath $dst)
            if (-not $isNew -and (Get-Sha $dst) -eq $sha) { "unchanged $name" }   # not written again: every write is one more file a power cut can ruin
            else {
                if (-not $isNew) { $bk = Join-Path $backup "plugins\$name"; Copy-Flushed $dst $bk }
                $done += ,@($dst, $bk, $isNew)   # before the copy: a copy that fails half-way has already emptied the file
                Copy-Flushed $f.FullName $dst
                if ((Get-Sha $dst) -ne $sha) { throw "$dst does not match its source after the copy" }
                "installed $name ($($f.Length) B)"
            }
            $files += [ordered]@{ name = $name; bytes = $f.Length; sha256 = $sha }
        }
    }
    catch {
        foreach ($d in $done) { try { if ($d[1]) { Copy-Flushed $d[1] $d[0] } elseif ($d[2]) { Remove-Item -LiteralPath $d[0] -Force } } catch { "could not put back $($d[0]): $_" } }
        throw "install stopped, the files of this run were put back (the earlier install record is unchanged): $_"
    }
    foreach ($o in $keptOld) { $files += [ordered]@{ name = (Get-Rel $o); bytes = $o.Length; sha256 = (Get-Sha $o.FullName) } }

    $json = [ordered]@{ installedAt = (Get-Date).ToString('s'); source = $source; files = $files; replacedFilesBackup = $(if (Test-Path -LiteralPath $backup) { $backup } else { $null }) } | ConvertTo-Json -Depth 5
    $tmp = [IO.Path]::GetTempFileName(); [IO.File]::WriteAllText($tmp, $json); Copy-Flushed $tmp $manifest; Remove-Item -LiteralPath $tmp
    if (Test-Path -LiteralPath $backup) { "replaced files were copied to $backup" }
    ''
    'Every module is OFF until you choose a preset:'
    "  powershell -ExecutionPolicy Bypass -File tools\preset.ps1 -Mode Apply -Name Balanced -VamPath `"$VamPath`""
    "or start VaM once and set Enabled = true in $cfgDir\dev.vamperf.<module>.cfg."
    ''
    Show-Status
    return
}

# ---- Uninstall ----
Enter-Install
$files = Get-OurFiles
$cfgs = if ($KeepConfig) { @() } else { Get-OurConfigs }
if (-not $files -and -not $cfgs) { 'VamPerf is not installed: nothing to remove' }
$recorded = Get-Recorded   # read before the record itself is removed
foreach ($f in $files) {
    $rel = Get-Rel $f
    if ($rel -like 'hdri\*' -and $recorded[$rel] -ne (Get-Sha $f.FullName)) { "left $rel (changed since the install: it is yours now)"; continue }
    Remove-Item -LiteralPath $f.FullName -Force; "removed $rel"
}
$hdriDir = Join-Path $plug 'hdri'
if ((Test-Path -LiteralPath $hdriDir) -and -not (Get-ChildItem -LiteralPath $hdriDir -Force)) { Remove-Item -LiteralPath $hdriDir }   # files that are not ours stay, and so does the folder
if ((Test-Path -LiteralPath $plug) -and -not (Get-ChildItem -LiteralPath $plug -Force)) { Remove-Item -LiteralPath $plug; 'removed the empty folder BepInEx\plugins\VamPerf' }
elseif (Test-Path -LiteralPath $plug) { "left in BepInEx\plugins\VamPerf (not VamPerf's): $((Get-ChildItem -LiteralPath $plug -Force | ForEach-Object Name) -join ', ')" }
foreach ($c in $cfgs) {
    # settings are moved, never deleted: the tuned skin sliders live here
    Copy-Flushed $c.FullName (Join-Path $backup "config\$($c.Name)")
    if ((Get-Sha (Join-Path $backup "config\$($c.Name)")) -ne (Get-Sha $c.FullName)) { throw "backup of $($c.Name) failed: it was left in place" }
    Remove-Item -LiteralPath $c.FullName -Force
    "moved $($c.Name) to $backup\config"
}
$data = Join-Path $VamPath 'BepInEx\VamPerf'
if (Test-Path -LiteralPath $data) {
    # PluginTrust's record of what "Trust all" switched on in VaM's own package settings: the only way to undo it later, so it
    # is never deleted with the measurement files
    $trustRecord = Join-Path $data 'plugintrust_trusted_all.txt'
    $hasTrust = (Test-Path -LiteralPath $trustRecord) -and (Get-Item -LiteralPath $trustRecord).Length -gt 0
    if ($RemoveData) {
        Get-ChildItem -LiteralPath $data -Force | Where-Object { -not ($hasTrust -and $_.FullName -ieq $trustRecord) } | Remove-Item -Recurse -Force
        $what = "measurements and reports, SmartLoading's scene pictures and load times, scene lists"
        if ($hasTrust) { "removed everything in BepInEx\VamPerf ($what) except plugintrust_trusted_all.txt" }
        else { Remove-Item -LiteralPath $data -Recurse -Force; "removed BepInEx\VamPerf ($what)" }
    }
    else { "left: BepInEx\VamPerf ($(@(Get-ChildItem -LiteralPath $data -File -Recurse).Count) files: measurements, reports, SmartLoading's scene pictures; -RemoveData deletes them)" }
    if ($hasTrust) {
        ''
        'NOTE: packages you trusted with PluginTrust''s "Trust all" stay trusted in VaM''s own settings (AddonPackagesUserPrefs).'
        "      The list is in $trustRecord. To take it back: install VamPerf again, switch PluginTrust on and use"
        '      "Undo trust all" in its settings, or untick "plugins always enabled" per package in VaM''s Package Manager.'
    }
}
''
# proof that the folder is back to "without VamPerf"
$left = @(Get-OurFiles) + @(if (-not $KeepConfig) { Get-OurConfigs })
if ($left) { "STILL THERE: $(($left | ForEach-Object Name) -join ', ')" } else { 'no VamPerf plugin or config file is left' }
Show-Status
if ($cfgs) { "To put the settings back after a new install: copy the files from $backup\config into $cfgDir." }
}
finally { if ($held) { $held.Dispose() } }
