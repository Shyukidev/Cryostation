#Requires -Version 5.1
<#
.SYNOPSIS
    Queued runtime check B (UML-F5): one launch of the untouched Steam installation of a game (Inscryption or Skul)
    through Steam ("Launch through Steam"), scripted through native UI Automation.

.DESCRIPTION
    Owner-authorised procedure from .claude\autodev\STATE.md ("Queued runtime checks", B). The Steam
    installation is only LAUNCHED through Steam: this script never installs, repairs, uninstalls or
    registers anything for it and never uses Locate Game. It runs in the REAL launcher profile and
    puts that folder back afterwards.

     1. Preconditions: no Launcher.App and no process of the game (ProcessName) running, >= 6 GB
        free, the test monitor connected (Move-GameWindowToMonitor.ps1 -Query). Records the steam*
        processes, a metadata inventory (path, size, write time; nothing opened for writing) of the
        Steam installation, and backs up the real data folder (copy + SHA-256).
     2. Copies the build (retries if a build changes it during the copy) and starts it with
        -UseRealProfile and no catalog arguments. Since 2026-12-06 (ADR 0009 amendment) a run without
        catalog arguments uses the built-in production catalog: the launcher may request it and its
        signature from shyukidev.github.io during the run (for example at start when a mod is
        installed). Launching never depends on the catalog.
     3. Opens the game's overview (GameTitle). Location must be SteamRoot and the game must not have a
        manual registration (no "Forget Path" button); otherwise it stops.
     4. For each run (arguments empty; then '-windowed' with -AlsoWindowed): ticks "Launch through
        Steam", sets the arguments, Save, Launch. Polls RunStatusBadge every 250 ms and records every
        status with a timestamp. When the game's process (image under SteamRoot) appears, moves its
        window to the test monitor (exit 1 = monitor gone: closes the game at once), records the
        window style, screenshots Steam dialogs and the game window, records the steam* processes,
        then closes the game with CloseMainWindow (never kills it, never touches Steam) and waits for
        "Exited". Unticks the option, restores the arguments, Save.
     5. Closes the launcher, compares the Steam inventory (reports what the game itself changed),
        keeps the run's data folder as evidence, restores the backup and verifies it by SHA-256.

    Steam is left running. Exit code 0 = every check passed, 1 = a check failed, 2 = not completed.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ScratchRoot,
    [string]$Configuration = 'Debug',
    [ValidateSet('Inscryption', 'Skul')][string]$Game = 'Skul',
    [string]$SteamRoot,
    # Runs .claude\scripts\Invoke-SkulRegistryGuard.ps1 Pre before and Post after the session
    # (workspace rule for every Skul launch); on by default for Skul.
    [Nullable[bool]]$RegistryGuard,
    [switch]$AlsoWindowed,
    [int]$GameSeconds = 20,
    [int]$StartTimeoutSeconds = 180
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).ProviderPath
$moveScript = Join-Path $repo '..\.claude\scripts\Move-GameWindowToMonitor.ps1'
Import-Module (Join-Path $PSScriptRoot 'CryoUia.psm1') -Force

if (-not ('CryoUia.WindowInfo' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
namespace CryoUia
{
    public static class WindowInfo
    {
        private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder text, int max);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr hwnd, int index);
        public const int GWL_STYLE = -16;
        public const int WS_CAPTION = 0x00C00000;

        // Visible top-level windows of the given process ids: "hwnd|pid|class|title".
        public static List<string> Visible(int[] pids)
        {
            var set = new HashSet<uint>();
            foreach (var p in pids) set.Add((uint)p);
            var list = new List<string>();
            EnumWindows((h, l) =>
            {
                uint pid; GetWindowThreadProcessId(h, out pid);
                if (set.Contains(pid) && IsWindowVisible(h))
                {
                    var t = new StringBuilder(256); GetWindowText(h, t, 256);
                    var c = new StringBuilder(256); GetClassName(h, c, 256);
                    list.Add(h.ToInt64() + "|" + pid + "|" + c + "|" + t);
                }
                return true;
            }, IntPtr.Zero);
            return list;
        }
    }
}
'@
}

$processName = $Game
$gameTitle = if ($Game -eq 'Skul') { 'Skul: The Hero Slayer' } else { 'Inscryption' }
if (-not $SteamRoot) { $SteamRoot = "E:\Steam\steamapps\common\$Game" }
if ($null -eq $RegistryGuard) { $RegistryGuard = ($Game -eq 'Skul') }
$guardScript = Join-Path $repo '..\.claude\scripts\Invoke-SkulRegistryGuard.ps1'
$guardPre = $null
$realData = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'UniversalModLauncher'
$runDir = Join-Path $ScratchRoot ('check-b-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$shots = Join-Path $runDir 'shots'
$appCopy = Join-Path $runDir 'app'
$exe = Join-Path $appCopy 'Launcher.App.exe'
$backup = Join-Path $runDir 'realdata-backup'
$failures = New-Object System.Collections.Generic.List[string]
$session = $null
$backupHashes = $null
$exitCode = 2

function Write-Step([string]$Text) { Write-Host ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss.fff'), $Text) }
function Add-Failure([string]$Text) { $failures.Add($Text); Write-Step "FAIL: $Text" }
function Test-Check([bool]$Condition, [string]$Text) { if ($Condition) { Write-Step "OK: $Text" } else { Add-Failure $Text } }
function Save-Window([IntPtr]$Handle, [string]$Name) {
    try { $r = Save-CryoScreenshot -Session ([pscustomobject]@{ WindowHandle = $Handle; Root = $null }) -Path (Join-Path $shots "$Name.png"); Write-Step "Screenshot $($r.Path) ($($r.Width)x$($r.Height))" }
    catch { Write-Step "Screenshot $Name failed: $($_.Exception.Message)" }
}
function Get-SteamProcesses { return @(Get-Process -Name 'steam*' -ErrorAction SilentlyContinue | Sort-Object ProcessName, Id) }
function Format-Processes($list) { return (($list | ForEach-Object { "$($_.ProcessName)#$($_.Id)" }) -join ', ') }
function Get-GameProcesses { return @(Get-Process -Name $processName -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($SteamRoot + '\', [StringComparison]::OrdinalIgnoreCase) }) }
function Get-Texts($s) {
    for ($attempt = 1; $attempt -le 5; $attempt++) {
        try {
            return @($s.Root.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                    (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                        [System.Windows.Automation.ControlType]::Text))) | ForEach-Object { $_.Current.Name })
        } catch { if ($attempt -eq 5) { throw }; Start-Sleep -Milliseconds 300 }
    }
}
function Get-OverviewLocation($s) {
    # @(): under StrictMode 2 a single string or $null (an unrolled empty result) has no Count.
    $texts = @(Get-Texts $s)
    for ($i = 0; $i -lt $texts.Count - 1; $i++) { if ($texts[$i] -eq 'Location') { return $texts[$i + 1] } }
    throw 'No Location row on the overview.'
}
function Assert-SteamRegistration($s) {
    $location = Get-OverviewLocation $s
    if (-not ($location -ieq $SteamRoot)) { throw "Overview Location is '$location', not the Steam installation '$SteamRoot'." }
    if ($null -ne (Find-CryoElement -Session $s -AutomationId 'RemoveGamePathButton' -TimeoutSeconds 0 -AllowMissing)) { throw 'The game has a manual registration (Forget Path is shown); check B needs the Steam-discovered installation.' }
}
function Get-Inventory([string]$Root) {
    $map = @{}
    foreach ($f in Get-ChildItem -LiteralPath $Root -Recurse -Force -File) { $map[$f.FullName.Substring($Root.Length)] = '{0}|{1}' -f $f.Length, $f.LastWriteTimeUtc.Ticks }
    return $map
}
function Get-HashList([string]$Root) {
    $list = @{}
    foreach ($file in Get-ChildItem -LiteralPath $Root -Recurse -Force -File) { $list[$file.FullName.Substring($Root.Length).TrimStart('\')] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash }
    return $list
}
function Copy-Tree([string]$From, [string]$To) {
    New-Item -ItemType Directory -Force -Path $To | Out-Null
    & robocopy.exe $From $To /E /COPY:DAT /DCOPY:DAT /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy $From failed ($LASTEXITCODE)." }
}

function Invoke-SteamRun($s, [string[]]$Arguments, [string]$Label) {
    Write-Step "=== Run '$Label' (arguments: '$($Arguments -join ' ')')"
    Assert-SteamRegistration $s
    $box = Find-CryoElement -Session $s -AutomationId 'LaunchArgumentsBox'
    $originalArguments = (Get-CryoText $box).Value
    [void](Set-CryoToggle -Element (Find-CryoElement -Session $s -AutomationId 'LaunchThroughSteamCheckBox') -State On)
    Set-CryoValue -Element $box -Value ($Arguments -join "`r`n")
    Invoke-CryoElement -Element (Find-CryoElement -Session $s -AutomationId 'SaveLaunchOptionsButton')
    Start-Sleep -Milliseconds 800
    $message = Find-CryoElement -Session $s -AutomationId 'LaunchOptionsMessage' -TimeoutSeconds 2 -AllowMissing
    Write-Step "Save: '$(if ($message) { "$($message.Current.Name): $($message.Current.HelpText)" } else { '(no message)' })'"
    $launch = Find-CryoElement -Session $s -AutomationId 'LaunchButton'
    Write-Step "Launch button: '$($launch.Current.Name)' enabled=$($launch.Current.IsEnabled) help='$($launch.Current.HelpText)'"
    $steamBefore = Get-SteamProcesses
    Write-Step "steam* before Launch: $(Format-Processes $steamBefore)"
    Save-Window $s.WindowHandle "$Label-01-before-launch"
    $badge = Find-CryoElement -Session $s -AutomationId 'RunStatusBadge'
    $existingSteamWindows = @([CryoUia.WindowInfo]::Visible(@($steamBefore | ForEach-Object { $_.Id })) | ForEach-Object { $_.Split('|')[0] })
    $clickAt = Get-Date
    Invoke-CryoElement -Element $launch
    $statuses = New-Object System.Collections.Generic.List[string]
    $last = $null; $game = $null; $moved = $false; $closedAt = $null; $closeAt = $null; $dialogsSeen = @{}
    foreach ($h in $existingSteamWindows) { $dialogsSeen[$h] = $false }
    $deadline = $clickAt.AddSeconds($StartTimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $name = $null; try { $name = $badge.Current.Name } catch { $badge = Find-CryoElement -Session $s -AutomationId 'RunStatusBadge' -TimeoutSeconds 2 -AllowMissing }
        if ($name -and $name -ne $last) {
            $statuses.Add(('+{0,6:N1} s {1}' -f ((Get-Date) - $clickAt).TotalSeconds, $name)); Write-Step "Status: $name"; $last = $name
        }
        # Steam windows that appear after Launch (dialogs): screenshot each once; never click.
        foreach ($w in [CryoUia.WindowInfo]::Visible(@((Get-SteamProcesses) | ForEach-Object { $_.Id }))) {
            $parts = $w.Split('|', 4)
            if (-not $dialogsSeen.ContainsKey($parts[0])) {
                $dialogsSeen[$parts[0]] = $true
                Write-Step "Steam window: class '$($parts[2])' title '$($parts[3])' (PID $($parts[1]))"
                Save-Window ([IntPtr][long]$parts[0]) ("$Label-steam-window-" + $parts[0])
            }
        }
        if ($null -eq $game) {
            $game = Get-GameProcesses | Where-Object { $_.StartTime -gt $clickAt.AddSeconds(-2) } | Select-Object -First 1
            if ($null -ne $game) {
                Write-Step "Game process PID $($game.Id) ($($game.Path)) at +$((((Get-Date) - $clickAt).TotalSeconds).ToString('N1')) s; parent $((Get-CimInstance Win32_Process -Filter "ProcessId=$($game.Id)").ParentProcessId)"
                Write-Step "steam* after the game started: $(Format-Processes (Get-SteamProcesses))"
            }
        }
        if ($null -ne $game -and -not $moved) {
            $game.Refresh()
            if ($game.MainWindowHandle -ne [IntPtr]::Zero) {
                & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $moveScript -ProcessId $game.Id -TimeoutSeconds 30 | ForEach-Object { Write-Step "move: $_" }
                $moveExit = $LASTEXITCODE
                $moved = $true
                if ($moveExit -eq 1) { [void]$game.CloseMainWindow(); throw 'Test monitor not connected (Move-GameWindowToMonitor exit 1); the game was closed at once.' }
                if ($moveExit -ne 0) { Add-Failure "Move-GameWindowToMonitor exit $moveExit" }
                $game.Refresh()
                $style = [CryoUia.WindowInfo]::GetWindowLong($game.MainWindowHandle, [CryoUia.WindowInfo]::GWL_STYLE)
                Write-Step ("Game window '{0}' style 0x{1:X8} ({2})" -f $game.MainWindowTitle, $style, $(if ($style -band [CryoUia.WindowInfo]::WS_CAPTION) { 'has a title bar: windowed' } else { 'no title bar: borderless or fullscreen' }))
                $cmd = (Get-CimInstance Win32_Process -Filter "ProcessId=$($game.Id)").CommandLine
                Write-Step "Game command line arguments: '$(($cmd -replace '^\s*"[^"]*"\s*', '') -replace [regex]::Escape($SteamRoot), '<SteamRoot>')'"
                $closeAt = (Get-Date).AddSeconds($GameSeconds)
            }
        }
        if ($moved -and $null -eq $closedAt -and (Get-Date) -ge $closeAt) {
            Save-Window $game.MainWindowHandle "$Label-02-game"
            Save-Window $s.WindowHandle "$Label-03-launcher-while-running"
            Write-Step "steam* while the game runs: $(Format-Processes (Get-SteamProcesses))"
            Write-Step 'Closing the game with CloseMainWindow.'
            [void]$game.CloseMainWindow()
            $closedAt = Get-Date
        }
        if ($null -ne $closedAt -and $game.HasExited -and $name -like 'Exited*') { break }
        if ($null -ne $closedAt -and ((Get-Date) - $closedAt).TotalSeconds -gt 60) { Add-Failure 'The game or the status did not reach Exited within 60 s of CloseMainWindow (the game was not killed).'; break }
        if ($null -eq $game -and $name -in @('Failed', 'Handed to Steam') -and ((Get-Date) - $clickAt).TotalSeconds -gt 5) {
            $err = Find-CryoElement -Session $s -AutomationId 'LaunchErrorBar' -TimeoutSeconds 0 -AllowMissing
            if ($err) { Write-Step "LaunchErrorBar: $($err.Current.HelpText)" }
            if ($name -eq 'Failed') { break }
        }
        Start-Sleep -Milliseconds 250
    }
    Save-Window $s.WindowHandle "$Label-04-after"
    Write-Step "steam* at the end of the run: $(Format-Processes (Get-SteamProcesses))"
    Write-Step "Status timeline ($Label):"; $statuses | ForEach-Object { Write-Step "  $_" }
    Test-Check ($null -ne $game) "$Label - the Steam installation's game process started"
    Test-Check ([bool]($statuses | Where-Object { $_ -like '*Starting through Steam*' })) "$Label - 'Starting through Steam...' shown"
    Test-Check ([bool]($statuses | Where-Object { $_ -match ' Running$| Handed to Steam$' })) "$Label - 'Running' or 'Handed to Steam' shown"
    Test-Check ($last -like 'Exited*') "$Label - final status '$last' is Exited"
    # Back to the earlier options.
    [void](Set-CryoToggle -Element (Find-CryoElement -Session $s -AutomationId 'LaunchThroughSteamCheckBox') -State Off)
    Set-CryoValue -Element (Find-CryoElement -Session $s -AutomationId 'LaunchArgumentsBox') -Value $originalArguments
    $save = Find-CryoElement -Session $s -AutomationId 'SaveLaunchOptionsButton'
    if ($save.Current.IsEnabled) { Invoke-CryoElement -Element $save; Start-Sleep -Milliseconds 800 }
    Write-Step "Options restored: Steam option Off, arguments '$originalArguments'."
}

try {
    # 1. Preconditions ---------------------------------------------------------------------------
    if (@(Get-Process -Name 'Launcher.App' -ErrorAction SilentlyContinue).Count) { throw 'A Launcher.App is running; close it first.' }
    $others = @(Get-Process -Name $processName -ErrorAction SilentlyContinue)
    if ($others.Count) { throw "A $processName process is running (PID $(($others | ForEach-Object { $_.Id }) -join ', ')); not launching another." }
    if (-not (Test-Path -LiteralPath (Join-Path $SteamRoot "$processName.exe"))) { throw "No Steam installation at $SteamRoot." }
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $moveScript -Query | ForEach-Object { Write-Step "monitor: $_" }
    if ($LASTEXITCODE -ne 0) { throw 'The test monitor is not connected; check B is not run.' }
    New-Item -ItemType Directory -Force -Path $shots | Out-Null
    $steamAtStart = @(Get-SteamProcesses)   # @(): no or one steam* process would have no Count under StrictMode 2
    Write-Step "steam* at start: $(if ($steamAtStart.Count) { Format-Processes $steamAtStart } else { '(Steam not running)' })"
    $inventoryBefore = Get-Inventory $SteamRoot
    Write-Step "Steam installation inventory: $($inventoryBefore.Count) files (metadata only)."
    Copy-Tree $realData $backup
    $backupHashes = Get-HashList $backup
    $live = Get-HashList $realData
    if ($live.Count -ne $backupHashes.Count -or @($live.Keys | Where-Object { $live[$_] -ne $backupHashes[$_] }).Count) { $backupHashes = $null; throw 'The real data backup does not match the live folder.' }
    Write-Step "Real data folder backed up: $($backupHashes.Count) files."

    # 2. App copy and start ------------------------------------------------------------------------
    $build = Join-Path $repo "src\Launcher.App\bin\$Configuration\net10.0"
    for ($attempt = 1; ; $attempt++) {
        Copy-Tree $build $appCopy
        if ((Get-FileHash (Join-Path $build 'Launcher.App.dll')).Hash -eq (Get-FileHash (Join-Path $appCopy 'Launcher.App.dll')).Hash) { break }
        if ($attempt -ge 3) { throw 'Launcher.App.dll kept changing during the copy (a build is running).' }
        Start-Sleep -Seconds 20
    }
    if ($RegistryGuard) {
        $guardPre = (& powershell.exe -NoProfile -ExecutionPolicy Bypass -File $guardScript -Phase Pre | Select-Object -Last 1)
        if ($LASTEXITCODE -ne 0 -or -not $guardPre) { $guardPre = $null; throw 'Skul registry guard (Pre) failed; not launching.' }
        Write-Step "Skul registry guard Pre: $guardPre"
    }
    Write-Step "Free memory $(Assert-CryoFreeMemory -MinimumGB 6) GB."
    $session = Start-CryoLauncher -ExePath $exe -UseRealProfile -Arguments @()
    Write-Step "Started launcher PID $($session.ProcessId)."

    # 3. Overview ------------------------------------------------------------------------------------
    [void](Find-CryoElement -Session $session -AutomationId 'NavigationList' -TimeoutSeconds 30)
    $list = Find-CryoElement -Session $session -AutomationId 'GameShortcutList' -TimeoutSeconds 15
    $item = @($list.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_ } |
            Where-Object { (Get-CryoItemLabel -Item $_) -eq $gameTitle }) | Select-Object -First 1
    if ($null -eq $item) { throw "GameShortcutList has no '$gameTitle' item." }
    Select-CryoItem -Item $item
    [void](Find-CryoElement -Session $session -AutomationId 'BackButton' -TimeoutSeconds 20)
    Start-Sleep -Seconds 2
    Assert-SteamRegistration $session
    Write-Step "Overview: Location $SteamRoot, Steam-discovered (no manual registration)."
    $steamBox = Find-CryoElement -Session $session -AutomationId 'LaunchThroughSteamCheckBox'
    Write-Step "LaunchThroughSteamCheckBox enabled=$($steamBox.Current.IsEnabled) help='$($steamBox.Current.HelpText)'"
    Save-Window $session.WindowHandle '00-overview'

    # 4. Runs ----------------------------------------------------------------------------------------
    Invoke-SteamRun $session @() 'run1-no-args'
    if ($AlsoWindowed) {
        if (-not (Get-GameProcesses)) { Invoke-SteamRun $session @('-windowed') 'run2-windowed' }
        else { Add-Failure 'The game is still running; the -windowed run was skipped.' }
    }
    $exitCode = 0
} catch {
    Write-Step "ERROR: $($_.Exception.Message)"
    $exitCode = 2
} finally {
    if ($null -ne $session) {
        try { $stop = Stop-CryoLauncher -Session $session; Write-Step "Closed launcher PID $($stop.ProcessId) via $($stop.Method)." }
        catch { Write-Step "ERROR closing the launcher: $($_.Exception.Message)"; $exitCode = 2 }
    }
    $running = @(Get-GameProcesses)
    if ($running.Count) { Write-Step "WARNING: the Steam installation's game is still running (PID $(($running | ForEach-Object { $_.Id }) -join ', ')); it was not killed." }
    Write-Step "steam* at the end (left running): $(Format-Processes (Get-SteamProcesses))"
    if ($null -ne $guardPre) {
        if ($running.Count) { Write-Step 'Skul registry guard Post NOT run: the game is still running. Run it after closing the game.' ; $exitCode = 2 }
        else {
            & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $guardScript -Phase Post -PreFile $guardPre | ForEach-Object { Write-Step "registry guard: $_" }
            if ($LASTEXITCODE -ne 0) { Add-Failure "Skul registry guard Post exit $LASTEXITCODE" }
        }
    }
    if (Test-Path variable:inventoryBefore) {
        try {
            $after = Get-Inventory $SteamRoot
            $added = @($after.Keys | Where-Object { -not $inventoryBefore.ContainsKey($_) })
            $removed = @($inventoryBefore.Keys | Where-Object { -not $after.ContainsKey($_) })
            $changed = @($after.Keys | Where-Object { $inventoryBefore.ContainsKey($_) -and $inventoryBefore[$_] -ne $after[$_] })
            Write-Step "Steam installation after the run (metadata): added $($added.Count), removed $($removed.Count), changed $($changed.Count) - written by the game or Steam, never by Cryostation."
            foreach ($p in ($added | ForEach-Object { "added $_" }) + ($removed | ForEach-Object { "removed $_" }) + ($changed | ForEach-Object { "changed $_" })) { Write-Step "  $p" }
        } catch { Write-Step "Inventory comparison failed: $($_.Exception.Message)" }
    }
    if ($null -ne $backupHashes -and -not @(Get-Process -Name 'Launcher.App' -ErrorAction SilentlyContinue).Count) {
        try {
            Copy-Tree $realData (Join-Path $runDir 'realdata-after-run')
            Get-ChildItem -LiteralPath $realData -Force | Remove-Item -Recurse -Force
            Copy-Tree $backup $realData
            $restored = Get-HashList $realData
            $bad = @($backupHashes.Keys | Where-Object { $restored[$_] -ne $backupHashes[$_] }) + @($restored.Keys | Where-Object { -not $backupHashes.ContainsKey($_) })
            if ($bad.Count) { Add-Failure "real data restore differs: $($bad -join ', ')" } else { Write-Step "Real data folder restored: $($restored.Count)/$($backupHashes.Count) files match by SHA-256." }
        } catch { Write-Step "ERROR restoring the real data folder (backup at $backup): $($_.Exception.Message)"; $exitCode = 2 }
    }
    if ($exitCode -eq 0 -and $failures.Count) { $exitCode = 1 }
}
if ($failures.Count) { Write-Step ("Failures: " + ($failures -join ' | ')) }
Write-Step "Result: exit $exitCode; run folder $runDir"
exit $exitCode
