#Requires -Version 5.1
<#
.SYNOPSIS
    ADR 0014 phase 3 native check (section 15): one real start of Shadow Tower Abyss in the owner's
    normal PCSX2 from Cryostation, scripted through native UI Automation.

.DESCRIPTION
    Needs the owner's explicit OK for EACH run (ADR 0014 section 15). Run it once per OK; it never
    retries.

     1. Preconditions: no Launcher.App, no game/editor/emulator process (PCSX2 included: an open
        PCSX2 of the owner is never closed), >= 6 GB free, the test monitor connected. Lists the
        NAMES of the .chd files next to the image (delta/parent CHD question, L3); the image and
        its folder are never opened, read, hashed or changed by this script.
     2. Copies the Debug build output into <RunDir>\app (hash-checked) and starts that copy with an
        ISOLATED profile in <RunDir>\profile (-Placement Right). Never -UseRealProfile.
     3. Opens the Shadow Tower Abyss overview, registers the game by its disc image (Choose Disc
        Image..., common file dialog driven by the Value pattern of its file-name edit and the
        Invoke pattern of Open; anything else stops with exit 2), chooses pcsx2-qt.exe the same
        way, sets "Start in full screen" Off and "Close PCSX2 when the game shuts down" On, Save.
     4. Launch. Polls RunStatusBadge every 250 ms (timestamped). When pcsx2-qt starts, reads its
        command line through CIM (the process, not any config). When its window appears, runs
        Move-GameWindowToMonitor.ps1 (any non-zero exit: PCSX2 is closed at once and the run
        stops). While it runs, records the duplicate refusal of a second Launch. Takes NO in-game
        action; screenshots PCSX2 at 15 s, 30 s and BootSeconds, then CloseMainWindow. A shutdown
        confirmation is answered Yes through UIA only if it is about shutting down the VM and no
        save-state box in it is ticked; any other dialog is recorded and left alone (exit 2).
        PCSX2 is killed only if it is still alive 60 s after CloseMainWindow (recorded).
     5. Waits for Exited, closes the launcher, checks the real launcher data folder is unchanged,
        scans the isolated profile's logs for paths, deletes the app copy, evaluates criteria.

    Never uses the cursor, SendInput, SendKeys, SetFocus or SetForegroundWindow. Never reads or
    writes a PCSX2 setting, INI, memory card, save state or the PCSX2 folder; passes no -datapath.
    Exit code: 0 every check passed, 1 a check failed, 2 the run was not completed.
#>
[CmdletBinding()]
param(
    [string]$RunDir,
    [string]$Pcsx2Path = 'E:\Programme\PCSX2\pcsx2-qt.exe',
    [string]$ImagePath = 'E:\Externe Games\PS2 Games\Shadow Tower Abyss (Japan) (T-En by Mord of Swoonlight v1.0).chd',
    [string]$Configuration = 'Debug',
    [ValidateRange(30, 55)][int]$BootSeconds = 40,
    [int]$StartTimeoutSeconds = 60,
    # Owner-approved only (2026-12-07, "Yes, with backup"): run Cryostation in the REAL profile so that PCSX2
    # inherits the owner's real user folders. Backs up the real launcher data folder (copy + SHA-256) first,
    # refuses an existing Shadow Tower Abyss registration, forgets the registration it added, keeps the run's
    # data folder as evidence and restores the backup, verified by SHA-256 (as Check-B-SteamLaunch.ps1).
    # Without this switch the run is isolated (default).
    [switch]$UseRealProfile
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).ProviderPath
$workspace = [System.IO.Path]::GetFullPath((Join-Path $repo '..')).TrimEnd('\')
$moveScript = Join-Path $workspace '.claude\scripts\Move-GameWindowToMonitor.ps1'
Import-Module (Join-Path $PSScriptRoot 'CryoUia.psm1') -Force

if (-not $RunDir) { $RunDir = Join-Path $repo ('.claude\visual\native\p3-' + (Get-Date -Format 'yyyyMMdd-HHmmss')) }
$gameTitle = 'Shadow Tower Abyss'
$imageName = [System.IO.Path]::GetFileName($ImagePath)
$imageFolder = [System.IO.Path]::GetDirectoryName($ImagePath)
$appCopy = Join-Path $RunDir 'app'
$exe = Join-Path $appCopy 'Launcher.App.exe'
$profileRoot = Join-Path $RunDir 'profile'
$realData = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'UniversalModLauncher'
$backup = Join-Path $RunDir 'realdata-backup'
$afterRun = Join-Path $RunDir 'realdata-after-run'
$backupHashes = $null
$addedRegistration = $false
$runStart = [DateTimeOffset]::Now
$shots = Join-Path $RunDir 'shots'
$trees = Join-Path $RunDir 'trees'
$logFile = Join-Path $RunDir 'run.log'
$timelineFile = Join-Path $RunDir 'status-timeline.txt'
$pollFile = Join-Path $RunDir 'status-polls.txt'
$gamePattern = '^(Inscryption|Skul|CloverPit|Lunacid|pcsx2.*|Godot.*|INCUBRIS|Unity)$'
$failures = New-Object System.Collections.Generic.List[string]
$results = [ordered]@{}
$session = $null
$pcsx = $null
$leavePcsx2Open = $false
$exitCode = 2

New-Item -ItemType Directory -Force -Path $RunDir, $shots, $trees | Out-Null

if (-not ('CryoUiaP3.Windows' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
namespace CryoUiaP3
{
    public static class Windows
    {
        private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder text, int max);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        public const int GWL_STYLE = -16;
        public const int WS_CAPTION = 0x00C00000;

        // Visible top-level windows of one process: "hwnd|class|title". Read-only.
        public static List<string> Visible(int processId)
        {
            var list = new List<string>();
            EnumWindows((h, l) =>
            {
                uint pid; GetWindowThreadProcessId(h, out pid);
                if (pid == (uint)processId && IsWindowVisible(h))
                {
                    var t = new StringBuilder(512); GetWindowText(h, t, 512);
                    var c = new StringBuilder(256); GetClassName(h, c, 256);
                    list.Add(h.ToInt64() + "|" + c + "|" + t);
                }
                return true;
            }, IntPtr.Zero);
            return list;
        }

        public static uint ForegroundProcess()
        {
            uint pid; GetWindowThreadProcessId(GetForegroundWindow(), out pid); return pid;
        }
    }
}
'@
}

function Hide-Paths([string]$Text) {
    # Reports carry no owner paths except the two fixed inputs: the workspace and profile prefixes are shortened.
    if ($null -eq $Text) { return $Text }
    $t = $Text.Replace($workspace, '<ws>').Replace('E:\CryostationTestGames', '<testgames>')
    $userProfile = [Environment]::GetFolderPath('UserProfile')
    if ($userProfile) { $t = $t.Replace($userProfile, '<user>') }
    return $t
}
function Protect-TreeFile([string]$Path) {
    # UIA dumps can contain paths shown by shell dialogs: shortened like the run log.
    if (-not (Test-Path -LiteralPath $Path)) { return }
    $text = [System.IO.File]::ReadAllText($Path)
    [System.IO.File]::WriteAllText($Path, (Hide-Paths $text), (New-Object System.Text.UTF8Encoding($false)))
}
function Write-Step([string]$Text) {
    $line = ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss.fff'), (Hide-Paths $Text))
    Write-Host $line
    Add-Content -LiteralPath $logFile -Value $line -Encoding UTF8
}
function Add-Failure([string]$Text) { $failures.Add($Text); Write-Step "FAIL: $Text" }
function Set-Result([string]$Key, [bool]$Ok, [string]$Text) {
    $results[$Key] = ('{0}: {1}' -f $(if ($Ok) { 'PASS' } else { 'FAIL' }), $Text)
    if ($Ok) { Write-Step "OK ${Key}: $Text" } else { Add-Failure "${Key}: $Text" }
}
function Shot($s, [string]$Name, [string]$Method = 'PrintWindow') {
    try { $r = Save-CryoScreenshot -Session $s -Path (Join-Path $shots "$Name.png") -Method $Method; Write-Step "screenshot $Name.png ($($r.Width)x$($r.Height), $Method)" }
    catch { Write-Step "screenshot $Name ($Method) failed: $($_.Exception.Message)" }
}
function Shot-Window([IntPtr]$Handle, [string]$Name, [string]$Method = 'PrintWindow') {
    Shot ([pscustomobject]@{ WindowHandle = $Handle; Root = $null }) $Name $Method
}
function Tree($s, [string]$Name) {
    try { [void](Get-CryoTree -Session $s -Path (Join-Path $trees "$Name.txt")); Protect-TreeFile (Join-Path $trees "$Name.txt"); Write-Step "UIA tree $Name.txt" } catch { Write-Step "tree $Name failed: $($_.Exception.Message)" }
}
function Describe($element) { if ($null -eq $element) { return '<absent>' }; $c = $element.Current; return "name='$($c.Name)' enabled=$($c.IsEnabled) help='$($c.HelpText)'" }
function Get-Texts($s) {
    for ($attempt = 1; $attempt -le 5; $attempt++) {
        try {
            return @($s.Root.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                    (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                        [System.Windows.Automation.ControlType]::Text))) | ForEach-Object { $_.Current.Name })
        } catch { if ($attempt -eq 5) { throw }; Start-Sleep -Milliseconds 300 }
    }
}
function Invoke-Id($s, [string]$Id, [double]$Timeout = 10) { Invoke-CryoElement -Element (Find-CryoElement -Session $s -AutomationId $Id -TimeoutSeconds $Timeout) }
function Wait-Until([scriptblock]$Condition, [double]$Seconds, [int]$PollMs = 250) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) { try { if (& $Condition) { return $true } } catch { }; Start-Sleep -Milliseconds $PollMs }
    try { return [bool](& $Condition) } catch { return $false }
}
function Get-GameProcesses { return @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -match $gamePattern }) }
function Get-Pcsx2Processes { return @(Get-Process -Name 'pcsx2-qt' -ErrorAction SilentlyContinue) }
function Get-HashList([string]$Root) {
    $list = @{}
    foreach ($file in Get-ChildItem -LiteralPath $Root -Recurse -Force -File) { $list[$file.FullName.Substring($Root.Length).TrimStart('\')] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash }
    return $list
}
function Copy-Tree([string]$From, [string]$To) {
    New-Item -ItemType Directory -Force -Path $To | Out-Null
    & robocopy.exe $From $To /E /COPY:DAT /DCOPY:DAT /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE)." }
}

# Common item dialog (Open) of the launcher's own PID. The managed UIA client sees its file-name box, Open and
# Cancel only as panes without patterns (step A, 2026-12-07), so CryoUia's Select-CryoFileInPicker sets the name
# with WM_SETTEXT and presses Open with BM_CLICK, only on child windows of that dialog in that PID (lead decision
# q65). No keystrokes, no WM_CHAR, no cursor or focus. Throws 'PICKER:' when that is not possible (exit 2).
function Select-FileInPicker($s, [string]$FilePath, [string]$Title, [string]$Label) {
    $uia = [System.Windows.Automation.AutomationElement]
    $condition = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition($uia::ControlTypeProperty, [System.Windows.Automation.ControlType]::Window)),
        (New-Object System.Windows.Automation.PropertyCondition($uia::ProcessIdProperty, $s.ProcessId)))
    $dialog = $null
    $deadline = (Get-Date).AddSeconds(15)
    while ($null -eq $dialog) {
        $candidates = @($s.Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) | ForEach-Object { $_ }) +
            @($uia::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $condition) | ForEach-Object { $_ })
        foreach ($c in $candidates) { if ($c.Current.ClassName -eq '#32770' -and $c.Current.Name -eq $Title) { $dialog = $c; break } }
        if ($null -ne $dialog) { break }
        if ((Get-Date) -gt $deadline) { throw "PICKER: no file dialog '$Title' of PID $($s.ProcessId) within 15 s." }
        Start-Sleep -Milliseconds 250
    }
    Write-Step "File dialog '$Title' found (class #32770, PID $($s.ProcessId))."
    Start-Sleep -Milliseconds 500
    try { [void](Get-CryoTree -Root $dialog -Path (Join-Path $trees "$Label-dialog.txt") -MaxDepth 8 -MaxNodes 3000); Protect-TreeFile (Join-Path $trees "$Label-dialog.txt") } catch { Write-Step "dialog tree failed: $($_.Exception.Message)" }
    # A modal box on top of the dialog (for example "Location is not available") disables it: report it, press nothing.
    if (-not $dialog.Current.IsEnabled) {
        $modal = $dialog.FindFirst([System.Windows.Automation.TreeScope]::Children,
            (New-Object System.Windows.Automation.PropertyCondition($uia::ControlTypeProperty, [System.Windows.Automation.ControlType]::Window)))
        $modalText = if ($null -ne $modal) { "'$($modal.Current.Name)': " + ((@($modal.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name } | Where-Object { $_ })) -join ' | ') } else { '(no child window found)' }
        throw "PICKER: the file dialog is disabled by a modal box $modalText"
    }
    try { [void](Select-CryoFileInPicker -Session $s -Title $Title -FileName $FilePath) }
    catch { throw "PICKER: $($_.Exception.Message)" }
    Write-Step "File dialog '$Title': file name set by WM_SETTEXT (read back), Open pressed by BM_CLICK; dialog closed."
}

function Open-Overview($s) {
    [void](Find-CryoElement -Session $s -AutomationId 'NavigationList' -TimeoutSeconds 30)
    $list = Find-CryoElement -Session $s -AutomationId 'GameShortcutList' -TimeoutSeconds 15
    $items = @($list.FindAll([System.Windows.Automation.TreeScope]::Children,
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                [System.Windows.Automation.ControlType]::ListItem))) | ForEach-Object { $_ })
    $target = $items | Where-Object { (Get-CryoItemLabel -Item $_) -eq $gameTitle } | Select-Object -First 1
    if ($null -eq $target) { throw "GameShortcutList has no '$gameTitle' item." }
    Select-CryoItem -Item $target
    [void](Find-CryoElement -Session $s -AutomationId 'BackButton' -TimeoutSeconds 20)
    Start-Sleep -Seconds 2
}

# Closes the PCSX2 started by this run, gracefully. Returns when it exited, was left open on purpose
# (unknown or save dialog) or was killed after 60 s (recorded).
function Close-Pcsx2Gracefully($proc, [string]$Why, $s, [System.Collections.Generic.List[string]]$Statuses) {
    if ($null -eq $proc -or $proc.HasExited) { return }
    $before = @{}
    foreach ($w in @([CryoUiaP3.Windows]::Visible($proc.Id))) { $before[$w.Split('|')[0]] = $true }
    foreach ($h in @($script:seenWindows.Keys)) { $before[$h] = $true }
    Write-Step "Closing PCSX2 PID $($proc.Id) with CloseMainWindow ($Why)."
    [void]$proc.CloseMainWindow()
    $closedAt = Get-Date
    $script:closeRequestedAt = $closedAt
    $handled = @{}
    while (-not $proc.HasExited) {
        if ($null -ne $s -and $null -ne $Statuses) { [void](Read-Status $s $Statuses) }
        foreach ($w in @([CryoUiaP3.Windows]::Visible($proc.Id))) {
            $parts = $w.Split('|', 3)
            if ($before.ContainsKey($parts[0]) -or $handled.ContainsKey($parts[0])) { continue }
            # After Yes on the shutdown confirmation PCSX2 is shutting down: later windows are recorded, not answered.
            if ($script:shutdownDialogAnswered) { $handled[$parts[0]] = $true; Write-Step "PCSX2 window after the shutdown answer: class '$($parts[1])' title '$($parts[2])' (not answered)"; continue }
            $handled[$parts[0]] = $true
            Write-Step "PCSX2 window after close: class '$($parts[1])' title '$($parts[2])'"
            Shot-Window ([IntPtr][long]$parts[0]) ('pcsx2-close-dialog-' + $parts[0])
            try { Answer-Pcsx2Dialog ([IntPtr][long]$parts[0]) } catch { Write-Step "dialog could not be read or answered (nothing pressed): $($_.Exception.Message)" }
            if ($script:leavePcsx2Open) { return }
        }
        if (((Get-Date) - $closedAt).TotalSeconds -gt 60) {
            Write-Step 'PCSX2 is still alive 60 s after CloseMainWindow: killing it (recorded).'
            $script:pcsx2Killed = $true
            $proc.Kill()
            [void]$proc.WaitForExit(10000)
            break
        }
        Start-Sleep -Milliseconds 250
    }
    if ($proc.HasExited) {
        $script:pcsx2ExitedAt = Get-Date
        $code = $null; try { $code = $proc.ExitCode } catch { }
        Write-Step ("PCSX2 exited {0:N1} s after CloseMainWindow, exit code {1}." -f (((Get-Date) - $closedAt).TotalSeconds), $code)
    }
}

# A dialog PCSX2 shows on close. Yes is invoked only for a VM shutdown confirmation without a ticked
# save-state box; anything else is recorded and left alone.
function Answer-Pcsx2Dialog([IntPtr]$Handle) {
    $uia = [System.Windows.Automation.AutomationElement]
    $root = $null
    try { $root = $uia::FromHandle($Handle) } catch { Write-Step "dialog: no UIA element ($($_.Exception.Message))"; $script:leavePcsx2Open = $true; return }
    try { [void](Get-CryoTree -Root $root -Path (Join-Path $trees ('pcsx2-close-dialog-' + $Handle.ToInt64() + '.txt')) -MaxNodes 2000); Protect-TreeFile (Join-Path $trees ('pcsx2-close-dialog-' + $Handle.ToInt64() + '.txt')) } catch { }
    $all = @($root.FindAll([System.Windows.Automation.TreeScope]::Subtree, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_ })
    $texts = @($all | ForEach-Object { $_.Current.Name } | Where-Object { $_ })
    Write-Step "dialog texts: $($texts -join ' | ')"
    $joined = $texts -join ' '
    $isShutdown = $joined -match '(?i)shut\s*down' -and $joined -match '(?i)virtual machine|\bVM\b|shut\s*down'
    $checkBoxes = @($all | Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::CheckBox })
    $tickedSave = $false
    foreach ($cb in $checkBoxes) {
        $state = $null; $object = $null
        if ($cb.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$object)) { $state = [string]$object.Current.ToggleState }
        Write-Step "dialog check box '$($cb.Current.Name)' state=$state enabled=$($cb.Current.IsEnabled)"
        if ($cb.Current.Name -match '(?i)save|state|resume' -and $state -ne 'Off') { $tickedSave = $true }
    }
    $yes = @($all | Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button -and $_.Current.Name -match '^&?Yes$' }) | Select-Object -First 1
    if (-not $isShutdown) { Write-Step 'dialog is not a VM shutdown confirmation: nothing pressed; PCSX2 left open for the owner.'; $script:leavePcsx2Open = $true; return }
    if ($tickedSave) { Write-Step 'dialog has a ticked save-state box: Yes would save a state, so nothing is pressed; PCSX2 left open for the owner.'; $script:leavePcsx2Open = $true; return }
    if ($null -eq $yes) { Write-Step 'dialog has no Yes button: nothing pressed; PCSX2 left open for the owner.'; $script:leavePcsx2Open = $true; return }
    $script:shutdownDialogAnswered = $true
    Write-Step "dialog is the VM shutdown confirmation without a save box ticked: invoking '$($yes.Current.Name)' through UIA."
    Invoke-CryoElement -Element $yes
}

$script:lastStatus = $null
$script:launchClickAt = $null
function Read-Status($s, [System.Collections.Generic.List[string]]$Statuses) {
    $name = $null
    try { $name = $script:badge.Current.Name } catch { $script:badge = Find-CryoElement -Session $s -AutomationId 'RunStatusBadge' -TimeoutSeconds 1 -AllowMissing; if ($script:badge) { try { $name = $script:badge.Current.Name } catch { } } }
    $now = Get-Date
    $offset = if ($script:launchClickAt) { ($now - $script:launchClickAt).TotalSeconds } else { 0 }
    Add-Content -LiteralPath $pollFile -Value ('{0} +{1,7:N3} s {2}' -f $now.ToString('HH:mm:ss.fff'), $offset, $name) -Encoding UTF8
    if ($name -and $name -ne $script:lastStatus) {
        $line = ('{0} +{1,7:N3} s {2}' -f $now.ToString('HH:mm:ss.fff'), $offset, $name)
        $Statuses.Add($line)
        Add-Content -LiteralPath $timelineFile -Value $line -Encoding UTF8
        Write-Step "Status: $name"
        $script:lastStatus = $name
    }
    return $name
}

$script:seenWindows = @{}
$script:closeRequestedAt = $null
$script:pcsx2ExitedAt = $null
$script:pcsx2Killed = $false
$script:shutdownDialogAnswered = $false
$realStampBefore = $null
$statuses = New-Object System.Collections.Generic.List[string]
try {
    Write-Step "Check P3 (ADR 0014 section 15) run folder: $RunDir"
    # 1. Preconditions -------------------------------------------------------------------------------
    if (@(Get-Process -Name 'Launcher.App' -ErrorAction SilentlyContinue).Count) { throw 'A Launcher.App is running; close it first.' }
    $games = @(Get-GameProcesses)
    if ($games.Count) { throw "A game, editor or emulator is running: $(($games | ForEach-Object { "$($_.ProcessName) $($_.Id)" }) -join ', '); not starting (an open PCSX2 of the owner is never closed)." }
    Write-Step "Free memory $(Assert-CryoFreeMemory -MinimumGB 6) GB."
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $moveScript -Query | ForEach-Object { Write-Step "monitor: $_" }
    if ($LASTEXITCODE -ne 0) { throw 'The test monitor is not connected; the check is not run.' }
    if (-not (Test-Path -LiteralPath $Pcsx2Path -PathType Leaf)) { throw 'pcsx2-qt.exe not found at the fixed path.' }
    Write-Step 'PCSX2 program present (existence only; nothing in its folder is opened).'
    # L3: only the NAMES of .chd files in the image's folder; nothing is opened.
    $chdNames = @([System.IO.Directory]::EnumerateFiles($imageFolder, '*.chd') | ForEach-Object { [System.IO.Path]::GetFileName($_) } | Sort-Object)
    if (-not ($chdNames -contains $imageName)) { throw 'The disc image is not in its folder listing.' }
    $otherChd = @($chdNames | Where-Object { $_ -ne $imageName })
    Write-Step ".chd files next to the image: $($chdNames.Count) ($($chdNames -join ' | '))"
    $results['7-other-chd'] = "INFO: $($otherChd.Count) other .chd file(s) next to the image$(if ($otherChd.Count) { ': ' + ($otherChd -join ' | ') } else { ' (no parent CHD candidates by name)' })"
    if ($UseRealProfile) {
        # Backup exactly as Check-B-SteamLaunch.ps1: copy, then SHA-256 of every file compared with the live folder.
        Write-Step 'REAL PROFILE mode (owner OK 2026-12-07 "Yes, with backup"): backing up the real launcher data folder.'
        Copy-Tree $realData $backup
        $backupHashes = Get-HashList $backup
        $live = Get-HashList $realData
        if ($live.Count -ne $backupHashes.Count -or @($live.Keys | Where-Object { $live[$_] -ne $backupHashes[$_] }).Count) { $backupHashes = $null; throw 'The real data backup does not match the live folder.' }
        Write-Step "Real data folder backed up: $($backupHashes.Count) files, SHA-256 equal to the live folder."
    } else {
        $realStampBefore = Get-CryoRealDataStamp
        Write-Step "Real launcher data fingerprint before: files $($realStampBefore.Files), bytes $($realStampBefore.Bytes)."
    }

    # 2. App copy and isolated start -------------------------------------------------------------------
    $build = Join-Path $repo "src\Launcher.App\bin\$Configuration\net10.0"
    for ($attempt = 1; ; $attempt++) {
        Copy-Tree $build $appCopy
        if ((Get-FileHash (Join-Path $build 'Launcher.App.dll')).Hash -eq (Get-FileHash (Join-Path $appCopy 'Launcher.App.dll')).Hash) { break }
        if ($attempt -ge 3) { throw 'Launcher.App.dll kept changing during the copy (a build is running).' }
        Start-Sleep -Seconds 20
    }
    Write-Step "Build copied: Launcher.App.dll SHA-256 $((Get-FileHash (Join-Path $appCopy 'Launcher.App.dll')).Hash)."
    # Start-CryoLauncher creates the profile's Desktop/Documents/Downloads (the file dialog needs Desktop;
    # attempt p3-20261207-070914 was blocked by "Location is not available" without it).
    if ($UseRealProfile) {
        $session = Start-CryoLauncher -ExePath $exe -UseRealProfile -Arguments @() -Placement Right
        Write-Step "Launcher PID $($session.ProcessId) on $($session.MonitorDevice), REAL profile, no catalog arguments."
    } else {
        if (Test-Path -LiteralPath $profileRoot) { throw 'The isolated profile folder already exists; use a new run folder.' }
        $session = Start-CryoLauncher -ExePath $exe -ProfileRoot $profileRoot -Arguments @() -Placement Right
        Write-Step "Launcher PID $($session.ProcessId) on $($session.MonitorDevice), isolated data folder $($session.DataDirectory)."
    }
    $script:badge = $null

    # 3. Registration by image, PCSX2 path, toggles ----------------------------------------------------
    Open-Overview $session
    Shot $session '01-overview-unregistered'
    Tree $session '01-overview-unregistered'
    # An existing registration of the owner is recorded and never changed.
    $existingForget = Find-CryoElement -Session $session -AutomationId 'RemoveGamePathButton' -TimeoutSeconds 0 -AllowMissing
    $statusBefore = (Find-CryoElement -Session $session -AutomationId 'RunStatusBadge' -TimeoutSeconds 5).Current.Name
    $imageBefore = $null; try { $imageBefore = (Find-CryoElement -Session $session -AutomationId 'InstallationDiscImageName' -TimeoutSeconds 1 -AllowMissing).Current.Name } catch { }
    Write-Step "Before registration: status '$statusBefore', image '$imageBefore', Forget Path shown: $($null -ne $existingForget)."
    if ($null -ne $existingForget -or $statusBefore -ne 'Not configured: choose the disc image') {
        throw "Shadow Tower Abyss already has a registration (status '$statusBefore'); recorded, not changed. Stopping before any launch."
    }
    $chooseImage = Find-CryoElement -Session $session -AutomationId 'ChooseDiscImageButton' -TimeoutSeconds 10
    Write-Step "ChooseDiscImageButton: $(Describe $chooseImage)"
    Invoke-CryoElement -Element $chooseImage
    Select-FileInPicker $session $ImagePath 'Choose the PS2 disc image' 'image-picker'
    $registered = Wait-Until { -not (Find-CryoElement -Session $session -AutomationId 'DiscImageCheckingNote' -TimeoutSeconds 0 -AllowMissing) -and
        (Find-CryoElement -Session $session -AutomationId 'InstallationDiscImageName' -TimeoutSeconds 0 -AllowMissing).Current.Name -eq $imageName } 20
    $shownImage = $null; try { $shownImage = (Find-CryoElement -Session $session -AutomationId 'InstallationDiscImageName' -TimeoutSeconds 1 -AllowMissing).Current.Name } catch { }
    Shot $session '02-after-image-registration'
    if (-not $registered) {
        Write-Step "Overview texts: $((Get-Texts $session) -join ' | ')"
        Set-Result '1-registration' $false "the overview shows image '$shownImage', not the chosen file"
        throw 'Registration by disc image did not complete; stopping before any launch.'
    }
    $addedRegistration = $true
    $badgeText = (Find-CryoElement -Session $session -AutomationId 'RunStatusBadge' -TimeoutSeconds 5).Current.Name
    Write-Step "After registration: image shown '$shownImage', status '$badgeText'."

    $choosePcsx2 = Find-CryoElement -Session $session -AutomationId 'ChoosePcsx2Button' -TimeoutSeconds 10
    Write-Step "ChoosePcsx2Button: $(Describe $choosePcsx2)"
    Invoke-CryoElement -Element $choosePcsx2
    Select-FileInPicker $session $Pcsx2Path 'Choose PCSX2 (pcsx2-qt.exe)' 'pcsx2-picker'
    Start-Sleep -Milliseconds 800
    $optMsg = Find-CryoElement -Session $session -AutomationId 'LaunchOptionsMessage' -TimeoutSeconds 1 -AllowMissing
    Write-Step "After choosing PCSX2: options message $(Describe $optMsg)"
    $fullscreen = Set-CryoToggle -Element (Find-CryoElement -Session $session -AutomationId 'StartFullscreenCheckBox') -State Off
    $batch = Set-CryoToggle -Element (Find-CryoElement -Session $session -AutomationId 'ExitWithGameCheckBox') -State On
    Write-Step "Toggles: Start in full screen $fullscreen, Close PCSX2 when the game shuts down $batch."
    $save = Find-CryoElement -Session $session -AutomationId 'SaveLaunchOptionsButton'
    Write-Step "SaveLaunchOptionsButton: $(Describe $save)"
    if ($save.Current.IsEnabled) { Invoke-CryoElement -Element $save; Start-Sleep -Milliseconds 1200 }
    $optMsg = Find-CryoElement -Session $session -AutomationId 'LaunchOptionsMessage' -TimeoutSeconds 1 -AllowMissing
    Write-Step "After Save: options message $(Describe $optMsg)"
    $launch = Find-CryoElement -Session $session -AutomationId 'LaunchButton'
    $badgeText = (Find-CryoElement -Session $session -AutomationId 'RunStatusBadge').Current.Name
    Write-Step "Launch: $(Describe $launch); status '$badgeText'."
    Shot $session '03-configured'
    Tree $session '03-configured'
    $pcsxAccepted = $launch.Current.IsEnabled -and $badgeText -notlike 'Not configured*' -and -not ($optMsg -and $optMsg.Current.Name -match '(?i)error|cannot|refus')
    Set-Result '1-registration' ($registered -and $pcsxAccepted) "image registered (shown '$shownImage'); PCSX2 path accepted and saved (Launch enabled=$($launch.Current.IsEnabled), status '$badgeText')"
    if (-not $pcsxAccepted) { throw 'PCSX2 path not accepted or Launch not enabled; stopping before any launch.' }

    # 4. Launch and observation --------------------------------------------------------------------------
    $games = @(Get-GameProcesses)
    if ($games.Count) { throw "A game or emulator process appeared before Launch: $(($games | ForEach-Object { $_.ProcessName }) -join ', ')." }
    $script:badge = Find-CryoElement -Session $session -AutomationId 'RunStatusBadge'
    [void](Read-Status $session $statuses)
    $script:launchClickAt = Get-Date
    Write-Step 'Invoking Launch.'
    Invoke-CryoElement -Element $launch
    $moveProc = $null; $moveExit = $null; $moveOut = Join-Path $RunDir 'move-window.txt'
    $windowSeenAt = $null; $pcsxStartedAt = $null; $dupDone = $false; $cmdline = $null; $parentPid = $null
    $shotPlan = @(15, 30, $BootSeconds); $shotDone = @{}; $titles = @{}; $script:seenWindows = @{}; $seenWindows = $script:seenWindows
    $closeReason = $null
    while ($true) {
        $loopStart = Get-Date
        $name = Read-Status $session $statuses
        $sinceClick = ($loopStart - $script:launchClickAt).TotalSeconds
        if ($null -eq $pcsx) {
            $pcsx = @(Get-Pcsx2Processes | Where-Object { $_.StartTime -gt $script:launchClickAt.AddSeconds(-2) }) | Select-Object -First 1
            if ($null -ne $pcsx) {
                $pcsxStartedAt = Get-Date
                $cim = Get-CimInstance Win32_Process -Filter "ProcessId=$($pcsx.Id)"
                $cmdline = $cim.CommandLine; $parentPid = $cim.ParentProcessId
                Write-Step ("pcsx2-qt PID {0} at +{1:N2} s, parent PID {2} (launcher {3}); path matches the fixed input: {4}" -f $pcsx.Id, $sinceClick, $parentPid, $session.ProcessId, ($pcsx.Path -ieq $Pcsx2Path))
                Write-Step "pcsx2-qt command line (Win32_Process.CommandLine): $cmdline"
                $others = @(Get-Pcsx2Processes | Where-Object { $_.Id -ne $pcsx.Id })
                if ($others.Count) { Write-Step "WARNING: other pcsx2-qt processes: $(($others | ForEach-Object { $_.Id }) -join ', ')" }
            } elseif ($sinceClick -gt $StartTimeoutSeconds) {
                $err = Find-CryoElement -Session $session -AutomationId 'LaunchErrorBar' -TimeoutSeconds 0 -AllowMissing
                Write-Step "No pcsx2-qt within $StartTimeoutSeconds s; error bar: $(Describe $err)"
                Shot $session '04-no-pcsx2'
                throw 'PCSX2 did not start.'
            }
        }
        if ($null -ne $pcsx -and -not $pcsx.HasExited) {
            foreach ($w in @([CryoUiaP3.Windows]::Visible($pcsx.Id))) {
                $parts = $w.Split('|', 3)
                if (-not $seenWindows.ContainsKey($parts[0])) {
                    $seenWindows[$parts[0]] = $true
                    Write-Step ("PCSX2 window {0} at +{1:N2} s: class '{2}' title '{3}'" -f $parts[0], $sinceClick, $parts[1], $parts[2])
                }
                if (-not $titles.ContainsKey($parts[0]) -or $titles[$parts[0]] -ne $parts[2]) {
                    if ($titles.ContainsKey($parts[0])) { Write-Step ("PCSX2 window {0} title now '{1}' (+{2:N2} s)" -f $parts[0], $parts[2], $sinceClick) }
                    $titles[$parts[0]] = $parts[2]
                }
            }
            if ($null -eq $windowSeenAt) {
                $pcsx.Refresh()
                if ($pcsx.MainWindowHandle -ne [IntPtr]::Zero) {
                    $windowSeenAt = Get-Date
                    Write-Step ("PCSX2 main window at +{0:N2} s; foreground process now PID {1}." -f $sinceClick, [CryoUiaP3.Windows]::ForegroundProcess())
                    $moveArgs = "-NoProfile -ExecutionPolicy Bypass -File `"$moveScript`" -ProcessId $($pcsx.Id) -TimeoutSeconds 30"
                    $moveProc = Start-Process -FilePath 'powershell.exe' -ArgumentList $moveArgs -PassThru -WindowStyle Hidden -RedirectStandardOutput $moveOut -RedirectStandardError (Join-Path $RunDir 'move-window-err.txt')
                    [void]$moveProc.Handle
                }
            }
            if ($null -ne $moveProc -and $null -eq $moveExit -and $moveProc.HasExited) {
                $moveExit = $moveProc.ExitCode
                foreach ($l in @(Get-Content -LiteralPath $moveOut -ErrorAction SilentlyContinue)) { Write-Step "move: $l" }
                Write-Step "Move-GameWindowToMonitor exit $moveExit."
                if ($moveExit -ne 0) { $closeReason = "Move-GameWindowToMonitor exit $moveExit ($(if ($moveExit -eq 1) { 'test monitor not connected' } else { 'window not placed on the test monitor' }))"; break }
                $pcsx.Refresh()
                $style = [CryoUiaP3.Windows]::GetWindowLong($pcsx.MainWindowHandle, [CryoUiaP3.Windows]::GWL_STYLE)
                Write-Step ("PCSX2 main window style 0x{0:X8} ({1}); device {2}." -f $style, $(if ($style -band [CryoUiaP3.Windows]::WS_CAPTION) { 'title bar: windowed' } else { 'no title bar' }), [CryoUia.MonitorNative]::DeviceOf($pcsx.MainWindowHandle))
            }
            # Duplicate refusal: a second Launch while PCSX2 runs.
            if (-not $dupDone -and $moveExit -eq 0 -and $null -ne $windowSeenAt -and ((Get-Date) - $windowSeenAt).TotalSeconds -ge 8) {
                $dupDone = $true
                $l2 = Find-CryoElement -Session $session -AutomationId 'LaunchButton'
                $dupState = Describe $l2
                Write-Step "Second Launch while PCSX2 runs: LaunchButton $dupState"
                Shot $session '05-launcher-while-running'
                Tree $session '05-launcher-while-running'
                if (-not $l2.Current.IsEnabled) {
                    try { Invoke-CryoElement -Element $l2; $dupMessage = '(invoke unexpectedly accepted)' } catch { $dupMessage = $_.Exception.Message }
                    Write-Step "Second Launch refused by the UI: $dupMessage"
                    $results['5-duplicate'] = "PASS: Launch disabled while PCSX2 runs; HelpText '$($l2.Current.HelpText)'"
                    if ($l2.Current.HelpText -notmatch '(?i)already running') { Set-Result '5-duplicate' $false "Launch disabled but HelpText '$($l2.Current.HelpText)' does not name the running game" }
                } else {
                    Write-Step 'Launch is ENABLED while PCSX2 runs; invoking it once to observe the service refusal.'
                    Invoke-CryoElement -Element $l2
                    Start-Sleep -Seconds 3
                    $err = Find-CryoElement -Session $session -AutomationId 'LaunchErrorBar' -TimeoutSeconds 2 -AllowMissing
                    $second = @(Get-Pcsx2Processes | Where-Object { $_.Id -ne $pcsx.Id })
                    foreach ($p in $second) { Write-Step "A SECOND pcsx2-qt PID $($p.Id) started; closing it with CloseMainWindow."; [void]$p.CloseMainWindow() }
                    Shot $session '05b-second-launch'
                    Set-Result '5-duplicate' ($second.Count -eq 0 -and $null -ne $err -and $err.Current.HelpText -match '(?i)already running') "Launch was enabled; after a second Launch: error bar $(Describe $err); second PCSX2 processes $($second.Count)"
                }
            }
            if ($null -ne $pcsxStartedAt) {
                $sincePcsx = ((Get-Date) - $pcsxStartedAt).TotalSeconds
                foreach ($at in $shotPlan) {
                    if (-not $shotDone.ContainsKey($at) -and $sincePcsx -ge $at -and $moveExit -eq 0) {
                        $shotDone[$at] = $true
                        $pcsx.Refresh()
                        Write-Step ("PCSX2 at {0} s: alive, main window title '{1}', foreground PID {2}." -f $at, $pcsx.MainWindowTitle, [CryoUiaP3.Windows]::ForegroundProcess())
                        foreach ($w in @([CryoUiaP3.Windows]::Visible($pcsx.Id))) {
                            $h = [IntPtr][long]($w.Split('|')[0])
                            Shot-Window $h ("pcsx2-{0:D2}s-{1}" -f $at, $h.ToInt64()) 'PrintWindow'
                            Shot-Window $h ("pcsx2-{0:D2}s-{1}-screen" -f $at, $h.ToInt64()) 'Screen'
                        }
                    }
                }
                if ($shotDone.ContainsKey($BootSeconds)) {
                    try { [void](Get-CryoTree -Root ([System.Windows.Automation.AutomationElement]::FromHandle($pcsx.MainWindowHandle)) -Path (Join-Path $trees 'pcsx2-main-window.txt') -MaxNodes 3000); Protect-TreeFile (Join-Path $trees 'pcsx2-main-window.txt'); Write-Step 'UIA tree pcsx2-main-window.txt' } catch { Write-Step "PCSX2 tree failed: $($_.Exception.Message)" }
                    Shot $session '06-launcher-before-close'
                    $closeReason = "planned close after $BootSeconds s"
                    break
                }
            }
        }
        if ($null -ne $pcsx -and $pcsx.HasExited) { Write-Step "PCSX2 exited on its own at +$('{0:N2}' -f $sinceClick) s (exit code $($pcsx.ExitCode))."; $script:pcsx2ExitedAt = Get-Date; break }
        if ($sinceClick -gt 180) { $closeReason = 'overall timeout (180 s)'; break }
        $elapsed = ((Get-Date) - $loopStart).TotalMilliseconds
        if ($elapsed -lt 250) { Start-Sleep -Milliseconds ([int](250 - $elapsed)) }
    }
    $aliveBeforeClose = ($null -ne $pcsx -and -not $pcsx.HasExited)
    $ranSeconds = if ($null -ne $pcsxStartedAt) { ((Get-Date) - $pcsxStartedAt).TotalSeconds } else { 0 }
    if ($aliveBeforeClose) { Close-Pcsx2Gracefully $pcsx $closeReason $session $statuses }
    if ($script:leavePcsx2Open) { throw 'PCSX2 showed a dialog that the run does not answer; PCSX2 was left open for the owner.' }
    # Wait for Exited in Cryostation (polling continues).
    $exitWait = (Get-Date).AddSeconds(20)
    while ((Get-Date) -lt $exitWait) {
        $name = Read-Status $session $statuses
        if ($name -like 'Exited*' -or $name -eq 'Failed') { break }
        Start-Sleep -Milliseconds 250
    }
    for ($i = 0; $i -lt 4; $i++) { [void](Read-Status $session $statuses); Start-Sleep -Milliseconds 250 }
    Shot $session '07-launcher-after-exit'
    Tree $session '07-launcher-after-exit'
    $quick = Find-CryoElement -Session $session -AutomationId 'LaunchErrorBar' -TimeoutSeconds 0 -AllowMissing
    Write-Step "After exit: LaunchErrorBar $(Describe $quick); Launch $(Describe (Find-CryoElement -Session $session -AutomationId 'LaunchButton'))"
    if ($closeReason -and $closeReason -notlike 'planned*') { throw "Stopped: $closeReason." }

    # Criteria 2 to 6 ----------------------------------------------------------------------------------
    $argsPart = if ($cmdline) { ($cmdline -replace '^\s*("[^"]*"|\S+)\s*', '') } else { '' }
    $expectedImage = [regex]::Escape($ImagePath)
    $exactVector = $argsPart -match ('^-batch\s+--\s+"?' + $expectedImage + '"?\s*$')
    Set-Result '2-arguments' ($exactVector -and $argsPart -notmatch '(?i)-datapath' -and $argsPart -notmatch '(?i)-fullscreen' -and $parentPid -eq $session.ProcessId) "arguments '$argsPart' (exact '-batch -- <image>': $exactVector; parent is the launcher: $($parentPid -eq $session.ProcessId))"
    # q65 step B (2026-12-07): pcsx2-qt inherits the isolated USERPROFILE from Cryostation, so it may start with a new,
    # empty data folder in <profile>\Documents\PCSX2 and show its first-run "Setup Wizard" instead of booting. That is
    # not a boot: criteria 3 and 6 fail then. Only the folder's existence is checked; nothing in it is opened.
    $wizardTitles = @($titles.Values | Where-Object { $_ -match '(?i)setup wizard' })
    $isolatedPcsx2 = Test-Path -LiteralPath (Join-Path $profileRoot 'Documents\PCSX2')
    if ($wizardTitles.Count -or $isolatedPcsx2) { Write-Step "PCSX2 did NOT use the owner's profile: setup wizard shown: $($wizardTitles.Count -gt 0); data folder created in the isolated profile: $isolatedPcsx2." }
    $realProfileUsed = -not ($wizardTitles.Count -or $isolatedPcsx2)
    Set-Result '3-boot-while-held' ($realProfileUsed -and $aliveBeforeClose -and $ranSeconds -ge ($BootSeconds - 1) -and $ranSeconds -lt 60 -and @($shotDone.Keys).Count -eq $shotPlan.Count) ("PCSX2 ran {0:N1} s (inside the 60 s image hold) without exiting or an error bar; screenshots at {1} s; whether it shows the boot must be judged from the screenshots" -f $ranSeconds, (($shotDone.Keys | Sort-Object) -join ', '))
    $hasStarting = [bool]($statuses | Where-Object { $_ -match 'Starting PCSX2' })
    $hasRunning = [bool]($statuses | Where-Object { $_ -match 'Running in PCSX2' })
    $hasExited = $script:lastStatus -like 'Exited*'
    $order = ($hasStarting -and $hasRunning -and $hasExited)
    Set-Result '4-status' $order "timeline: $(($statuses | ForEach-Object { $_.Trim() }) -join ' -> ')"
    if (-not $results.Contains('5-duplicate')) { Set-Result '5-duplicate' $false 'the second Launch was not observed (PCSX2 not on the test monitor or gone too early)' }
    $closeOk = $realProfileUsed -and $aliveBeforeClose -and $null -ne $script:pcsx2ExitedAt -and -not $script:pcsx2Killed -and $hasExited
    $closeSeconds = if ($script:closeRequestedAt -and $script:pcsx2ExitedAt) { ($script:pcsx2ExitedAt - $script:closeRequestedAt).TotalSeconds } else { -1 }
    Set-Result '6-batch-exit' $closeOk ("CloseMainWindow ended pcsx2-qt after {0:N1} s (shutdown dialog answered: {1}; killed: {2}); final status '{3}'" -f $closeSeconds, $script:shutdownDialogAnswered, $script:pcsx2Killed, $script:lastStatus)
    $exitCode = 0
} catch {
    Write-Step "ERROR: $($_.Exception.Message)"
    try { Write-Step "  at line $($_.InvocationInfo.ScriptLineNumber): $($_.InvocationInfo.Line.Trim())" } catch { }
    $exitCode = 2
} finally {
    # Never leave a PCSX2 started by this run behind, unless a dialog was deliberately left for the owner.
    if ($null -ne $pcsx -and -not $pcsx.HasExited -and -not $script:leavePcsx2Open) {
        try { Close-Pcsx2Gracefully $pcsx 'cleanup after an error' $null $null } catch { Write-Step "ERROR closing PCSX2: $($_.Exception.Message)" }
    }
    if ($null -ne $pcsx -and -not $pcsx.HasExited) { Write-Step "WARNING: PCSX2 PID $($pcsx.Id) is still running (left for the owner)."; $exitCode = 2 }
    if ($UseRealProfile -and $addedRegistration -and $null -ne $session -and -not $session.Process.HasExited -and ($null -eq $pcsx -or $pcsx.HasExited)) {
        try {
            $forget = Find-CryoElement -Session $session -AutomationId 'RemoveGamePathButton' -TimeoutSeconds 10
            Write-Step "Forget Path: $(Describe $forget)"
            Invoke-CryoElement -Element $forget
            # After a finished run the badge keeps the last result ("Exited (code 0)") by design; only a
            # Stopped game shows "Not configured". So "forgotten" = Forget Path gone and Launch disabled,
            # with the badge either "Not configured: choose the disc image" or the last Exited result.
            $gone = Wait-Until {
                $badge = (Find-CryoElement -Session $session -AutomationId 'RunStatusBadge' -TimeoutSeconds 1).Current.Name
                $stillForget = Find-CryoElement -Session $session -AutomationId 'RemoveGamePathButton' -TimeoutSeconds 0 -AllowMissing
                $launchNow = Find-CryoElement -Session $session -AutomationId 'LaunchButton' -TimeoutSeconds 1
                ($null -eq $stillForget) -and -not $launchNow.Current.IsEnabled -and
                    ($badge -eq 'Not configured: choose the disc image' -or $badge -like 'Exited*')
            } 15
            Shot $session '08-after-forget-path'
            $badgeAfter = (Find-CryoElement -Session $session -AutomationId 'RunStatusBadge' -TimeoutSeconds 1).Current.Name
            if ($gone) { Write-Step "Registration added by this run forgotten (Forget Path gone, Launch disabled, badge '$badgeAfter')." } else { Add-Failure "Forget Path did not remove the registration in the UI within 15 s (badge '$badgeAfter'); the restore puts the data back anyway." }
        } catch { Write-Step "Forget Path failed: $($_.Exception.Message) (the SHA-256 restore still puts the data back)" }
    }
    if ($null -ne $session) {
        try { $stop = Stop-CryoLauncher -Session $session; Write-Step "Closed launcher PID $($stop.ProcessId) via $($stop.Method)." }
        catch { Write-Step "ERROR closing the launcher: $($_.Exception.Message)"; $exitCode = 2 }
    }
    # Criterion 8: no paths in the isolated profile's logs; the database (which stores the registration) is not a log.
    try {
        $dataDir = Join-Path $profileRoot 'AppData\Local\UniversalModLauncher'
        if ($UseRealProfile) {
            $dataDir = $afterRun
            if ($null -ne $session -and $session.Process.HasExited -and -not (Test-Path -LiteralPath $afterRun)) { Copy-Tree $realData $afterRun; Write-Step 'Run data folder kept as evidence (realdata-after-run).' }
        }
        $logFiles = @(Get-ChildItem -LiteralPath $dataDir -Recurse -Force -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -notmatch '\.db(-wal|-shm|-journal)?$' })
        $hits = New-Object System.Collections.Generic.List[string]
        $logCount = 0
        foreach ($f in $logFiles) {
            $relative = $f.FullName.Substring($dataDir.Length)
            $isLog = $relative -match '^\\(logs|crashes)\\'
            if ($isLog) { $logCount++ }
            $text = [System.IO.File]::ReadAllText($f.FullName)
            if ($UseRealProfile -and $isLog) {
                # Only lines written during this run (JSON lines carry "Timestamp"); older owner log lines are not judged.
                $text = ((@($text -split "\r?\n") | Where-Object {
                                $m = [regex]::Match($_, '"Timestamp":"([^"]+)"')
                                $m.Success -and [DateTimeOffset]::Parse($m.Groups[1].Value) -ge $runStart
                            }) -join "`n")
            } elseif ($UseRealProfile) { $text = '' }
            $found = New-Object System.Collections.Generic.List[string]
            foreach ($needle in @($ImagePath, $imageName, $imageFolder, $Pcsx2Path, [System.IO.Path]::GetDirectoryName($Pcsx2Path))) {
                if ($text.IndexOf($needle, [StringComparison]::OrdinalIgnoreCase) -ge 0) { $found.Add('contains a fixed input path or name') }
            }
            foreach ($m in [regex]::Matches($text, '(?i)\b[A-Z]:\\[^\s"'']*|\\\\[^\s"'']+')) { $found.Add("'$(Hide-Paths $m.Value)'") }
            foreach ($x in $found) {
                if ($isLog) { $hits.Add("$relative`: $x") } else { Write-Step "  (not a log) $relative`: $x" }
            }
        }
        Write-Step "Isolated profile files scanned for paths: $($logFiles.Count), of them logs/crashes $logCount ($(($logFiles | ForEach-Object { $_.FullName.Substring($dataDir.Length) }) -join ', '))"
        foreach ($h in $hits) { Write-Step "  log path hit: $h" }
        if ($exitCode -ne 2 -or $results.Contains('2-arguments')) {
            Set-Result '8-no-save-no-paths' ($hits.Count -eq 0 -and $logCount -gt 0) "no input was sent to PCSX2 except CloseMainWindow$(if ($script:shutdownDialogAnswered) { ' and Yes on the shutdown confirmation' }); Cryostation has no save action; $($hits.Count) path hit(s) in $logCount log file(s)"
        }
    } catch { Write-Step "Log scan failed: $($_.Exception.Message)" }
    if ($UseRealProfile -and $null -ne $backupHashes -and -not @(Get-Process -Name 'Launcher.App' -ErrorAction SilentlyContinue).Count) {
        try {
            if (-not (Test-Path -LiteralPath $afterRun)) { Copy-Tree $realData $afterRun }
            Get-ChildItem -LiteralPath $realData -Force | Remove-Item -Recurse -Force
            Copy-Tree $backup $realData
            $restored = Get-HashList $realData
            $bad = @($backupHashes.Keys | Where-Object { $restored[$_] -ne $backupHashes[$_] }) + @($restored.Keys | Where-Object { -not $backupHashes.ContainsKey($_) })
            if ($bad.Count) { Add-Failure "real data restore differs: $($bad -join ', ')" } else { Write-Step "Real data folder restored: $($restored.Count)/$($backupHashes.Count) files match the backup by SHA-256." }
        } catch { Write-Step "ERROR restoring the real data folder (backup in the run folder): $($_.Exception.Message)"; $exitCode = 2 }
    } elseif ($UseRealProfile -and $null -ne $backupHashes) { Write-Step 'ERROR: a Launcher.App is still running; the real data folder was NOT restored (backup in the run folder).'; $exitCode = 2 }
    if ($null -ne $realStampBefore) {
        try {
            $after = Get-CryoRealDataStamp
            $same = $after.Files -eq $realStampBefore.Files -and $after.Bytes -eq $realStampBefore.Bytes -and $after.NewestUtc -eq $realStampBefore.NewestUtc
            if ($same) { Write-Step 'Real launcher data folder unchanged (metadata fingerprint).' } else { Add-Failure 'The real launcher data folder changed during the run.' }
        } catch { Write-Step "Real data fingerprint failed: $($_.Exception.Message)" }
    }
    if ($null -ne $session -and $session.Process.HasExited -and (Test-Path -LiteralPath $appCopy)) {
        try { Remove-Item -LiteralPath $appCopy -Recurse -Force; Write-Step 'App copy deleted.' } catch { Write-Step "App copy not deleted: $($_.Exception.Message)" }
    }
    if ($exitCode -eq 0 -and $failures.Count) { $exitCode = 1 }
    Write-Step '=== Criteria'
    foreach ($k in $results.Keys) { Write-Step "  $k $($results[$k])" }
    if ($failures.Count) { Write-Step ('Failures: ' + ($failures -join ' | ')) }
    Write-Step "Result: exit $exitCode; run folder $RunDir"
}
exit $exitCode
