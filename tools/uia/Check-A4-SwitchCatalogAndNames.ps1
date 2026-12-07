#Requires -Version 5.1
<#
.SYNOPSIS
    Runtime check A4 (ADR 0013 owner decisions D4, D5, I-3 and D2): after a restart a profile switch
    loads the signed catalog itself, the switch plan and the interrupted-switch note name the mod by
    its display name, and planning can be cancelled. Inscryption TEST COPY, isolated profile, native
    UI Automation only. Never presses Launch.

.DESCRIPTION
    Steps (one script run, three launcher sessions in one isolated profile):

     1. Preconditions as check A3: no Launcher.App running, no process from the copy, no game process,
        the right half of the test monitor free, >= 6 GB free, the copies match -SnapshotManifest, the
        workspace transactions folder empty. The real %LOCALAPPDATA%\UniversalModLauncher is only
        fingerprinted and must be unchanged.
     2. Session 1: registers the copy, installs the BepInEx loader and the sample mod through the UI
        (Browse Mods loads the signed catalog), saves "A4 with mod" while that catalog is loaded (D5:
        the profile keeps the display name), uninstalls the mod, saves "A4 no mods". Closes normally.
     3. Session 2 (restart; Browse Mods is never opened): Switch to "A4 with mod". A background
        watcher polls the planning caption (ProfilePlanning) and, while it reads "Loading the signed
        catalog...", invokes ProfilePlanningCancelButton (I-3). If the cancel lands: no plan, no
        result, Launch and Switch available again, no file of the copy changed. If the plan arrives
        first, the cancel was not natively observable in that attempt (recorded, nothing faked).
        Then the switch is planned again (D4: it loads the catalog itself; log evidence), the plan
        must name "Cryostation Sample Mod" (not the ID), Switch now -> "Switched to", plugin with
        its original SHA-256. Then a clean switch back to "A4 no mods".
     4. Session 2 still: the switch to "A4 with mod" is interrupted like A3 (the launcher PID is
        killed on the first Created event in BepInEx\plugins).
     5. Session 3 (restart, catalog not loaded): the recovery banner and the note "The switch to
        "A4 with mod" was interrupted" must name the mod "Cryostation Sample Mod (cryostation-sample-mod)"
        (D5 with the LOW-2 rule: a kept name is shown with its ID). Recover now, Dismiss (no file
        changed). If the first cancel attempt missed and the recovery undid the switch, a second
        cancel attempt runs (this session has no catalog loaded either). D2 Check again appears only
        on the "could not check" notice, which this run cannot produce without hacks: its absence
        with a recorded change is checked and D2 itself is reported as headless-only.
     6. Cleanup through the UI (mod gone, loader uninstalled if it was not installed, path forgotten);
        copies SHA-256 equal to the snapshot; transactions folder empty; real data folder unchanged;
        no drive path in the run's app logs.

    Before the launches of sessions 2 and 3 it takes a Cryostation-TestGames snapshot (workspace
    backup tool); the caller takes the one before session 1 and passes its manifest.
    Exit 0 = every check passed, 1 = a check failed, 2 = the run could not complete.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ScratchRoot,
    [Parameter(Mandatory)][string]$SnapshotManifest,
    [string]$Configuration = 'Debug',
    [string]$CatalogUrl = 'https://shyukidev.github.io/cryostation-catalog/catalog.json',
    # Optional: path of a foreground sampler script (-Seconds <n> -Out <file>), started hidden for each session.
    [string]$FocusSampler,
    [int]$SamplerSeconds = 150,
    # Skip the in-run snapshots before sessions 2 and 3 (not recommended; the workspace rule asks for one per launch).
    [switch]$NoSessionSnapshots
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).ProviderPath
$workspace = [System.IO.Path]::GetFullPath((Join-Path $repo '..'))
Import-Module (Join-Path $PSScriptRoot 'CryoUia.psm1') -Force

$gameTitle = 'Inscryption'
$CopyRoot = 'E:\CryostationTestGames\Inscryption'
$testGamesRoot = 'E:\CryostationTestGames'
$otherGameProcesses = @('Inscryption', 'Skul', 'CloverPit', 'Lunacid', 'pcsx2', 'pcsx2-qt', 'Godot', 'INCUBRIS')
$modName = 'Cryostation Sample Mod'
$modId = 'cryostation-sample-mod'
$keptNameWithId = "$modName ($modId)"
$pluginRelative = 'BepInEx\plugins\CryostationSampleMod\Cryostation.SampleMod.dll'
$profileWith = 'A4 with mod'
$profileWithout = 'A4 no mods'
$ellipsis = [string][char]0x2026
$loadingCaption = 'Loading the signed catalog' + $ellipsis
$bannerTitle = 'An interrupted change is recorded'
$launchBlockedHelp = "An interrupted change of this game's mods is recorded. Recover it on this page before launching."
$switchBlockedHelp = 'A profile switch of this game is running. Launch the game when the switch has finished.'
$operationBlockedHelp = 'Cryostation is changing or checking the mods of this game in this window. Launch the game when that has finished.'
$recoveredTitle = 'The interrupted change was recovered'
$interruptedTitle = "The switch to `"$profileWith`" was interrupted"
$oneTransactionLead = 'The switch is one change, so the game is never left half switched'
$catalogLoadPattern = 'Loaded catalog revision|\{Host\} is unchanged'
$runStarted = Get-Date
$runDir = Join-Path $ScratchRoot ('check-a4-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$shots = Join-Path $runDir 'shots'
$trees = Join-Path $runDir 'trees'
$appCopy = Join-Path $runDir 'app'
$exe = Join-Path $appCopy 'Launcher.App.exe'
$profileRoot = Join-Path $runDir 'profile'
$dataDir = Join-Path $profileRoot 'AppData\Local\UniversalModLauncher'
$transactionsDir = Join-Path ([System.IO.Path]::GetPathRoot($CopyRoot)) '.cryostation\transactions'
$plugin = Join-Path $CopyRoot $pluginRelative
$pluginsDir = Join-Path $CopyRoot 'BepInEx\plugins'
$failures = New-Object System.Collections.Generic.List[string]
$samplers = New-Object System.Collections.Generic.List[object]
$summary = New-Object System.Collections.Generic.List[string]
$session = $null
$realStampBefore = $null
$exitCode = 2
$cancelObserved = $false
$cancelAttempts = 0

function Write-Step([string]$Text) { Write-Host ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss.fff'), $Text) }
function Add-Failure([string]$Text) { $failures.Add($Text); Write-Step "FAIL: $Text" }
function Test-Check([bool]$Condition, [string]$Text) { if ($Condition) { Write-Step "OK: $Text" } else { Add-Failure $Text } }
function Add-Summary([string]$Text) { $summary.Add($Text); Write-Step "SUMMARY: $Text" }
function Shot($s, [string]$name) {
    try { $r = Save-CryoScreenshot -Session $s -Path (Join-Path $shots "$name.png"); Write-Step "screenshot $($r.Path) ($($r.Width)x$($r.Height), dpi $($r.WindowDpi))" }
    catch { Write-Step "screenshot $name failed: $($_.Exception.Message)" }
}
function Tree($s, [string]$name) {
    try { [void](Get-CryoTree -Session $s -Path (Join-Path $trees "$name.txt")) } catch { Write-Step "tree $name failed: $($_.Exception.Message)" }
}
function Describe($element) { if ($null -eq $element) { return '<absent>' }; $c = $element.Current; return "name='$($c.Name)' enabled=$($c.IsEnabled) help='$($c.HelpText)'" }

function Get-Texts($s) {
    for ($attempt = 1; $attempt -le 5; $attempt++) {
        try {
            return @($s.Root.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                    (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                        [System.Windows.Automation.ControlType]::Text))) | ForEach-Object { $_.Current.Name })
        } catch {
            if ($attempt -eq 5) { throw }
            Start-Sleep -Milliseconds 300
        }
    }
}

function Get-OverviewLocation($s) {
    # @(): under StrictMode 2 a single string or $null (an unrolled empty result) has no Count.
    $texts = @(Get-Texts $s)
    for ($i = 0; $i -lt $texts.Count - 1; $i++) { if ($texts[$i] -eq 'Location') { return $texts[$i + 1] } }
    throw 'No Location row on the overview.'
}

function Assert-CopyLocation($s) {
    $location = Get-OverviewLocation $s
    if (-not ($location -ieq $CopyRoot)) { throw "Overview Location is '$location', not the test copy '$CopyRoot'; refusing any game-changing click." }
}

function Invoke-Id($s, [string]$id, [double]$timeout = 10) { Invoke-CryoElement -Element (Find-CryoElement -Session $s -AutomationId $id -TimeoutSeconds $timeout) }
function Find-Now($s, [string]$id) { return Find-CryoElement -Session $s -AutomationId $id -TimeoutSeconds 0 -AllowMissing }

function Show-Element($element) {
    $object = $null
    if ($element.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref]$object)) { $object.ScrollIntoView(); Start-Sleep -Milliseconds 600 }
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

function Get-SampleRowVerify($s, [double]$timeout = 2) {
    return @(Find-CryoElement -Session $s -AutomationId 'InstalledModVerifyButton' -All -TimeoutSeconds $timeout -AllowMissing |
            Where-Object { $_.Current.Name -like "*$modName*" })
}

function Wait-Until([scriptblock]$Condition, [double]$Seconds, [int]$PollMs = 250) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        try { if (& $Condition) { return $true } } catch { }
        Start-Sleep -Milliseconds $PollMs
    }
    try { return [bool](& $Condition) } catch { return $false }
}

function Get-Launch($s) { return Find-CryoElement -Session $s -AutomationId 'LaunchButton' -TimeoutSeconds 10 }
function Get-CurrentProfileText($s) { return (Find-CryoElement -Session $s -AutomationId 'ProfilesCurrent' -TimeoutSeconds 10).Current.Name }

function Install-SampleMod($s) {
    Assert-CopyLocation $s
    Invoke-Id $s 'BrowseModsButton'
    $details = Find-CryoElement -Session $s -Name "Show details for $modName" -ControlType ([System.Windows.Automation.ControlType]::Button) -TimeoutSeconds 30
    Invoke-CryoElement -Element $details
    $title = (Find-CryoElement -Session $s -AutomationId 'ModDetailsTitle' -TimeoutSeconds 15).Current.Name
    if ($title -ne $modName) { throw "Details page shows '$title'." }
    [void](Find-CryoElement -Session $s -Name "Target game: $gameTitle" -ControlType ([System.Windows.Automation.ControlType]::Text))
    Invoke-Id $s 'ModDetailsDownloadButton'
    $install = $null
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Date) -lt $deadline) {
        $install = Find-CryoElement -Session $s -AutomationId 'ModDetailsInstallButton'
        if ($install.Current.IsEnabled) { break }
        Start-Sleep -Milliseconds 500
    }
    if (-not $install.Current.IsEnabled) { throw "Install stayed disabled: '$($install.Current.HelpText)'." }
    Invoke-CryoElement -Element $install
    Invoke-Id $s 'ModDetailsConfirmInstallButton' 15
    if (-not (Wait-Until { (Get-Texts $s) -contains 'The mod was installed.' } 60 500)) { throw 'No "The mod was installed." result.' }
    Write-Step 'Sample mod installed through Details.'
    Open-Overview $s
    Assert-CopyLocation $s
}

function Uninstall-SampleMod($s) {
    Assert-CopyLocation $s
    $rows = @(Find-CryoElement -Session $s -AutomationId 'InstalledModUninstallButton' -All -TimeoutSeconds 10 -AllowMissing)
    if ($rows.Count -ne 1) { throw "Expected one InstalledModUninstallButton (the sample mod), found $($rows.Count)." }
    Invoke-CryoElement -Element $rows[0]
    Assert-CopyLocation $s
    Invoke-Id $s 'InstalledModConfirmUninstallButton'
    [void](Wait-Until { @(Get-SampleRowVerify $s 0).Count -eq 0 } 60 500)
    Test-Check (@(Get-SampleRowVerify $s 0).Count -eq 0) 'sample mod uninstalled through the UI'
}

function New-Profile($s, [string]$name) {
    $create = Find-CryoElement -Session $s -AutomationId 'ProfileCreateButton' -TimeoutSeconds 15
    Invoke-CryoElement -Element $create
    Set-CryoValue -Element (Find-CryoElement -Session $s -AutomationId 'ProfileNameBox' -TimeoutSeconds 10) -Value $name
    Invoke-Id $s 'ProfileCreateSaveButton'
    $expected = "Current mods match: $name"
    [void](Wait-Until { (Get-CurrentProfileText $s) -eq $expected } 15)
    $current = Get-CurrentProfileText $s
    Write-Step "Profile '$name' saved: current='$current'"
    if ($current -ne $expected) { throw "After saving '$name' the page reads '$current'." }
}

function Get-SwitchButton($s, [string]$name) {
    return Find-CryoElement -Session $s -AutomationId 'ProfileSwitchButton' -Name "Switch to $name" -TimeoutSeconds 10
}

function Get-HashList([string]$Root) {
    $list = @{}
    foreach ($file in Get-ChildItem -LiteralPath $Root -Recurse -Force -File) {
        $list[$file.FullName.Substring($Root.Length).TrimStart('\')] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    }
    return $list
}
function Get-CopyHashes { return Get-HashList $CopyRoot }
function Compare-HashLists($a, $b) {
    $diff = @($a.Keys | Where-Object { -not $b.ContainsKey($_) -or $b[$_] -ne $a[$_] }) + @($b.Keys | Where-Object { -not $a.ContainsKey($_) })
    return , $diff
}

function Compare-Snapshot {
    $expected = @{}
    foreach ($line in (Get-Content -LiteralPath $SnapshotManifest | Select-Object -Skip 1)) {
        $parts = $line -split "`t"
        if ($parts.Count -ge 4) { $expected[$parts[0]] = $parts[3].ToUpperInvariant() }
    }
    $actual = Get-HashList $testGamesRoot
    $added = @($actual.Keys | Where-Object { -not $expected.ContainsKey($_) })
    $missing = @($expected.Keys | Where-Object { -not $actual.ContainsKey($_) })
    $changed = @($actual.Keys | Where-Object { $expected.ContainsKey($_) -and $expected[$_] -ne $actual[$_] })
    $same = @($actual.Keys | Where-Object { $expected.ContainsKey($_) -and $expected[$_] -eq $actual[$_] }).Count
    $line = "Test copies vs snapshot: expected $($expected.Count), actual $($actual.Count), SHA-256 equal $same/$($expected.Count), added $($added.Count), missing $($missing.Count), changed $($changed.Count)"
    Write-Step $line
    foreach ($p in ($added + $missing + $changed)) { Write-Step "  differs: $p" }
    return [pscustomobject]@{ Clean = (($added.Count + $missing.Count + $changed.Count) -eq 0); Line = $line }
}

function Assert-TestMonitorFree {
    $running = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $otherGameProcesses -contains $_.ProcessName })
    if ($running.Count) { throw "A game or emulator is running: $(($running | ForEach-Object { "$($_.ProcessName) $($_.Id)" }) -join ', '); stopping." }
    $moveScript = Join-Path $workspace '.claude\scripts\Move-GameWindowToMonitor.ps1'
    $output = @(& powershell -NoProfile -ExecutionPolicy Bypass -File $moveScript -Query 2>&1 | ForEach-Object { "$_" })
    if ($LASTEXITCODE -eq 1) { throw 'The test monitor (PHL 346B1C) is not connected; stopping.' }
    $m = [regex]::Match(($output -join ' '), 'work area (-?\d+),(-?\d+) (\d+)x(\d+)')
    $device = [regex]::Match(($output -join ' '), '\\\\\.\\DISPLAY\d+').Value
    if (-not $m.Success -or -not $device) { throw "Could not read the test monitor from: $($output -join ' ')" }
    $left = [int]$m.Groups[1].Value; $width = [int]$m.Groups[3].Value
    $mid = $left + [int]($width / 2); $right = $left + $width
    $busy = New-Object System.Collections.Generic.List[string]
    $others = New-Object System.Collections.Generic.List[string]
    foreach ($p in Get-Process -ErrorAction SilentlyContinue) {
        $h = $p.MainWindowHandle
        if ($h -eq [IntPtr]::Zero -or [CryoUia.Native]::IsIconic($h)) { continue }
        if ([CryoUia.MonitorNative]::DeviceOf($h) -ne $device) { continue }
        $r = New-Object CryoUia.RECT
        if (-not [CryoUia.Native]::GetWindowRect($h, [ref]$r)) { continue }
        $others.Add("$($p.ProcessName) $($p.Id)")
        if ($r.Right -gt $mid -and $r.Left -lt $right) { $busy.Add("$($p.ProcessName) $($p.Id) '$($p.MainWindowTitle)'") }
    }
    if ($busy.Count) { throw "Windows on the right half of the test monitor ($device): $($busy -join '; '); stopping." }
    Write-Step "Test monitor $device right half is free; no game process runs (other windows on it: $(if ($others.Count) { $others -join ', ' } else { 'none' }))."
}

function Invoke-TestGamesSnapshot([string]$Reason) {
    if ($NoSessionSnapshots) { Write-Step "Session snapshot skipped (-NoSessionSnapshots): $Reason"; return }
    Push-Location -LiteralPath $workspace
    try {
        $out = @(& python -I (Join-Path $workspace '.claude\backup\claude_backup.py') snapshot --project Cryostation-TestGames --reason $Reason 2>&1 | ForEach-Object { "$_" })
        $code = $LASTEXITCODE
    } finally { Pop-Location }
    Write-Step "Snapshot ($Reason): exit $code; $(($out | Select-Object -Last 2) -join ' ')"
    if ($code -ne 0) { throw "The Cryostation-TestGames snapshot failed (exit $code); not launching." }
}

function Start-Sampler([string]$Name) {
    if (-not $FocusSampler) { return }
    $out = Join-Path $runDir "focus-$Name.txt"
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$FocusSampler`"", '-Seconds', "$SamplerSeconds", '-Out', "`"$out`"")
    $p = Start-Process -FilePath 'powershell.exe' -ArgumentList $argList -WindowStyle Hidden -PassThru
    $samplers.Add([pscustomobject]@{ Name = $Name; Process = $p; Out = $out; Started = Get-Date })
    Write-Step "Focus sampler '$Name' started (PID $($p.Id), $SamplerSeconds s) -> $out"
    Start-Sleep -Milliseconds 800
}

function Start-Session([string]$Name) {
    if (@(Get-Process -Name 'Launcher.App' -ErrorAction SilentlyContinue).Count) { throw 'A Launcher.App is running; not starting another.' }
    Assert-TestMonitorFree
    Write-Step "Free memory $(Assert-CryoFreeMemory -MinimumGB 6) GB."
    Start-Sampler $Name
    $s = Start-CryoLauncher -ExePath $exe -ProfileRoot $profileRoot -Arguments @('--catalog-url', $CatalogUrl) -Placement Right
    Write-Step "Session '$Name': started PID $($s.ProcessId) on $($s.MonitorDevice); data folder $($s.DataDirectory)."
    if (-not ($s.DataDirectory -ieq $dataDir)) { throw "Data folder '$($s.DataDirectory)' is not the expected '$dataDir'." }
    return $s
}

function Get-RunLogs { return @(Get-ChildItem -LiteralPath (Join-Path $dataDir 'logs') -Filter 'launcher-*.jsonl' -File -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -ge $runStarted.AddMinutes(-1) }) }
function Get-LogMatches([string]$Pattern) { $logs = @(Get-RunLogs); if (-not $logs.Count) { return @() }; return @($logs | Select-String -Pattern $Pattern) }
function Get-CatalogLoadCount { return @(Get-LogMatches $catalogLoadPattern).Count }
function Get-TxNames { return @(Get-ChildItem -LiteralPath $transactionsDir -Force -ErrorAction SilentlyContinue | ForEach-Object { $_.Name }) }

Add-Type -AssemblyName WindowsBase
if (-not ('CryoUia.CheckA4Probe' -as [type])) {
    $refs = @(
        [System.Windows.Automation.AutomationElement].Assembly.Location,
        [System.Windows.Automation.ControlType].Assembly.Location,
        [System.Windows.Rect].Assembly.Location
    )
    Add-Type -ReferencedAssemblies $refs -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Automation;
namespace CryoUia
{
    // As CheckA3Probe: samples Launch every ~10 ms and, when a process and folder are given, kills
    // that one process on the first Created event in the folder.
    public sealed class CheckA4Probe : IDisposable
    {
        private readonly Process process;
        private readonly FileSystemWatcher watcher;
        private readonly AutomationElement launch;
        private readonly Stopwatch clock = new Stopwatch();
        private readonly object gate = new object();
        private Thread poller;
        private volatile bool stop;
        public readonly List<string> Events = new List<string>();
        public readonly List<string> LaunchChanges = new List<string>();
        public readonly List<string> AllSamples = new List<string>();
        public int Samples, DisabledSamples, SwitchReasonSamples, OperationReasonSamples, StraddlingSamples, EnabledWithBlockingReasonSamples;
        public string LastLaunch = "";
        public bool Killed;
        public double KilledAtMs = -1, FirstDisabledMs = -1, LastDisabledMs = -1;
        public string SwitchReason = "", OperationReason = "";
        public CheckA4Probe(AutomationElement launch, Process process, string folder)
        {
            this.launch = launch;
            this.process = process;
            if (process != null)
            {
                watcher = new FileSystemWatcher(folder);
                watcher.IncludeSubdirectories = true;
                watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName;
                watcher.InternalBufferSize = 65536;
                watcher.Created += OnEvent; watcher.Deleted += OnEvent; watcher.Renamed += OnEvent;
            }
        }
        public void Arm()
        {
            clock.Restart();
            if (watcher != null) watcher.EnableRaisingEvents = true;
            poller = new Thread(Poll); poller.IsBackground = true; poller.Start();
        }
        private void Poll()
        {
            while (!stop)
            {
                try
                {
                    double t0 = clock.Elapsed.TotalMilliseconds;
                    var c = launch.Current;
                    bool enabled = c.IsEnabled; string help = c.HelpText; bool enabledAfter = c.IsEnabled;
                    double t = clock.Elapsed.TotalMilliseconds;
                    lock (gate)
                    {
                        Samples++;
                        bool blockingHelp = help == SwitchReason || help == OperationReason;
                        AllSamples.Add(string.Format("{0:F1}-{1:F1} ms enabled={2}/{3} help='{4}'", t0, t, enabled, enabledAfter, help));
                        if (enabled != enabledAfter) StraddlingSamples++;
                        else if (enabled && blockingHelp) EnabledWithBlockingReasonSamples++;
                        if (!enabledAfter)
                        {
                            DisabledSamples++;
                            if (FirstDisabledMs < 0) FirstDisabledMs = t0;
                            LastDisabledMs = t;
                            if (help == SwitchReason) SwitchReasonSamples++;
                            if (help == OperationReason) OperationReasonSamples++;
                        }
                        string state = "enabled=" + enabled + "/" + enabledAfter + " help='" + help + "'";
                        if (state != LastLaunch) { LaunchChanges.Add(string.Format("{0:F1}-{1:F1} ms {2}", t0, t, state)); LastLaunch = state; }
                    }
                }
                catch (Exception ex)
                {
                    lock (gate) { LaunchChanges.Add(string.Format("{0:F1} ms read failed: {1}", clock.Elapsed.TotalMilliseconds, ex.GetType().Name)); }
                    return;
                }
                Thread.Sleep(10);
            }
        }
        private void OnEvent(object sender, FileSystemEventArgs e)
        {
            lock (gate)
            {
                Events.Add(string.Format("{0:F1} ms {1} {2}", clock.Elapsed.TotalMilliseconds, e.ChangeType, e.Name));
                if (Killed || e.ChangeType != WatcherChangeTypes.Created) return;
                try { process.Kill(); Killed = true; KilledAtMs = clock.Elapsed.TotalMilliseconds; }
                catch (Exception ex) { Events.Add("kill failed: " + ex.GetType().Name); }
            }
        }
        public void Stop()
        {
            stop = true;
            if (poller != null) poller.Join(5000);
            if (watcher != null) watcher.EnableRaisingEvents = false;
        }
        public void Dispose() { Stop(); if (watcher != null) watcher.Dispose(); }
    }

    // Watches the profile switch planning area on a background thread: the planning caption
    // (ProfilePlanning), its Cancel button and the plan's buttons, read in one cached FindAll over the
    // children of the overview's content pane (the StackPanels around them have no UIA peer). With
    // CancelWhileLoading it invokes ProfilePlanningCancelButton (InvokePattern only) the first time
    // the caption reads the loading text and the button is enabled.
    public sealed class CheckA4PlanningWatcher : IDisposable
    {
        private readonly AutomationElement scope;
        private readonly Stopwatch clock = new Stopwatch();
        private readonly object gate = new object();
        private Thread poller;
        private volatile bool stop;
        public bool CancelWhileLoading;
        public string LoadingText = "";
        public readonly List<string> Log = new List<string>();
        public readonly List<string> Captions = new List<string>();
        public volatile string CurrentCaption;
        public volatile bool CancelInvoked;
        public string CancelError;
        public double CancelAtMs = -1, FirstLoadingMs = -1, LastLoadingMs = -1, FirstCaptionMs = -1, CaptionGoneMs = -1, ConfirmSeenMs = -1, BlockedSeenMs = -1, ResultSeenMs = -1;
        public bool CancelSeenEnabledWhileLoading;
        public string CancelHelpSeen;
        public int Polls, PollErrors;
        public double MaxPollMs, SumPollMs;
        public CheckA4PlanningWatcher(AutomationElement scope) { this.scope = scope; }
        public double ElapsedMs { get { return clock.Elapsed.TotalMilliseconds; } }
        public void Arm()
        {
            clock.Restart();
            poller = new Thread(Poll); poller.IsBackground = true; poller.Start();
        }
        private static Condition Id(string id) { return new PropertyCondition(AutomationElement.AutomationIdProperty, id); }
        private void Poll()
        {
            var request = new CacheRequest();
            request.Add(AutomationElement.AutomationIdProperty);
            request.Add(AutomationElement.NameProperty);
            request.Add(AutomationElement.IsEnabledProperty);
            request.Add(AutomationElement.HelpTextProperty);
            request.AutomationElementMode = AutomationElementMode.Full;
            var condition = new OrCondition(Id("ProfilePlanning"), Id("ProfilePlanningCancelButton"), Id("ProfileSwitchConfirmButton"),
                Id("ProfilePlanCloseButton"), Id("ProfileSwitchResult"));
            using (request.Activate())
            {
                string last = null;
                while (!stop)
                {
                    double t0 = clock.Elapsed.TotalMilliseconds;
                    AutomationElementCollection found;
                    try { found = scope.FindAll(TreeScope.Children, condition); }
                    catch (Exception ex)
                    {
                        lock (gate) { PollErrors++; if (PollErrors <= 5) Log.Add(string.Format("{0:F1} ms poll failed: {1}", t0, ex.GetType().Name)); }
                        Thread.Sleep(5);
                        continue;
                    }
                    double t1 = clock.Elapsed.TotalMilliseconds;
                    string caption = null; AutomationElement cancel = null; bool cancelEnabled = false; string cancelHelp = null;
                    bool confirm = false, blocked = false, result = false;
                    foreach (AutomationElement e in found)
                    {
                        string id; try { id = e.Cached.AutomationId; } catch { continue; }
                        if (id == "ProfilePlanning") caption = e.Cached.Name;
                        else if (id == "ProfilePlanningCancelButton") { cancel = e; cancelEnabled = e.Cached.IsEnabled; cancelHelp = e.Cached.HelpText; }
                        else if (id == "ProfileSwitchConfirmButton") confirm = true;
                        else if (id == "ProfilePlanCloseButton") blocked = true;
                        else if (id == "ProfileSwitchResult") result = true;
                    }
                    lock (gate)
                    {
                        Polls++; SumPollMs += t1 - t0; if (t1 - t0 > MaxPollMs) MaxPollMs = t1 - t0;
                        string state = "caption=" + (caption == null ? "<none>" : "'" + caption + "'") + " cancel=" + (cancel == null ? "<none>" : (cancelEnabled ? "enabled" : "disabled"))
                            + (confirm ? " confirm" : "") + (blocked ? " blocked" : "") + (result ? " result" : "");
                        if (state != last) { Log.Add(string.Format("{0:F1}-{1:F1} ms {2}", t0, t1, state)); last = state; }
                        if (caption != null)
                        {
                            if (FirstCaptionMs < 0) FirstCaptionMs = t0;
                            if (Captions.Count == 0 || Captions[Captions.Count - 1] != caption) Captions.Add(caption);
                        }
                        else if (CurrentCaption != null) CaptionGoneMs = t0;
                        CurrentCaption = caption;
                        if (caption != null && caption == LoadingText)
                        {
                            if (FirstLoadingMs < 0) FirstLoadingMs = t0;
                            LastLoadingMs = t1;
                            if (cancel != null && cancelEnabled) { CancelSeenEnabledWhileLoading = true; CancelHelpSeen = cancelHelp; }
                        }
                        if (confirm && ConfirmSeenMs < 0) ConfirmSeenMs = t0;
                        if (blocked && BlockedSeenMs < 0) BlockedSeenMs = t0;
                        if (result && ResultSeenMs < 0) ResultSeenMs = t0;
                    }
                    if (CancelWhileLoading && !CancelInvoked && CancelError == null && caption != null && caption == LoadingText && cancel != null && cancelEnabled)
                    {
                        try
                        {
                            var pattern = (InvokePattern)cancel.GetCurrentPattern(InvokePattern.Pattern);
                            double t = clock.Elapsed.TotalMilliseconds;
                            pattern.Invoke();
                            lock (gate) { CancelInvoked = true; CancelAtMs = t; Log.Add(string.Format("{0:F1} ms Cancel invoked", t)); }
                        }
                        catch (Exception ex) { lock (gate) { CancelError = ex.GetType().Name + ": " + ex.Message; Log.Add(string.Format("{0:F1} ms Cancel invoke failed: {1}", clock.Elapsed.TotalMilliseconds, CancelError)); } }
                    }
                    Thread.Sleep(1);
                }
            }
        }
        public void Stop() { stop = true; if (poller != null) poller.Join(5000); }
        public void Dispose() { Stop(); }
    }
}
'@
}

function New-Probe($launch, $process, [string]$folder) {
    $probe = New-Object CryoUia.CheckA4Probe($launch, $process, $folder)
    $probe.SwitchReason = $switchBlockedHelp
    $probe.OperationReason = $operationBlockedHelp
    return $probe
}

function Write-Probe($probe, [string]$label, [string]$file) {
    Write-Step "$label Launch samples: $($probe.Samples), disabled $($probe.DisabledSamples) (switch reason $($probe.SwitchReasonSamples), operation reason $($probe.OperationReasonSamples)), straddling $($probe.StraddlingSamples), enabled with a blocking reason $($probe.EnabledWithBlockingReasonSamples); every sample in $file"
    $probe.LaunchChanges | ForEach-Object { Write-Step "  launch: $_" }
    $probe.AllSamples | Set-Content -LiteralPath (Join-Path $runDir $file) -Encoding UTF8
    Test-Check ($probe.EnabledWithBlockingReasonSamples -eq 0) "$label Launch never enabled while its HelpText gives the switch or operation reason"
}

function Get-PlanScope($s) {
    # The overview content pane: the parent of ProfilesCurrent; the planning caption, its Cancel button
    # and the plan buttons are its children (their StackPanels have no UIA peer).
    $current = Find-CryoElement -Session $s -AutomationId 'ProfilesCurrent' -TimeoutSeconds 10
    $parent = [System.Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($current)
    if ($null -eq $parent) { throw 'ProfilesCurrent has no parent in the control view.' }
    return $parent
}

function Write-Watcher($w, [string]$label, [string]$file) {
    $avg = if ($w.Polls) { [math]::Round($w.SumPollMs / $w.Polls, 1) } else { 0 }
    Write-Step "$label planning watcher: $($w.Polls) polls (avg $avg ms, max $([math]::Round($w.MaxPollMs, 1)) ms, errors $($w.PollErrors)); captions seen: $(if ($w.Captions.Count) { ($w.Captions | ForEach-Object { "'$_'" }) -join ', ' } else { 'none' }); loading caption $($w.FirstLoadingMs)..$($w.LastLoadingMs) ms; Cancel enabled while loading: $($w.CancelSeenEnabledWhileLoading); Cancel invoked: $($w.CancelInvoked) at $($w.CancelAtMs) ms$(if ($w.CancelError) { " (error $($w.CancelError))" }); confirm seen at $($w.ConfirmSeenMs) ms; blocked at $($w.BlockedSeenMs) ms"
    $w.Log | ForEach-Object { Write-Step "  planning: $_" }
    $w.Log | Set-Content -LiteralPath (Join-Path $runDir $file) -Encoding UTF8
}

function Get-ChangeRowTexts($s) {
    $rows = Find-CryoElement -Session $s -AutomationId 'ProfileChangeRows' -TimeoutSeconds 2 -AllowMissing
    if (-not $rows) { return @() }
    return @($rows.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name } | Where-Object { $_ })
}

function Start-WatchedSwitch($s, [string]$name, [bool]$cancelWhileLoading, [string]$label) {
    # Invokes "Switch to <name>" with the planning watcher armed; returns when a plan, a blocked plan or
    # (after a cancel) a settled page is seen. The caller stops and reports the watcher.
    Assert-CopyLocation $s
    $button = Get-SwitchButton $s $name
    $w = New-Object CryoUia.CheckA4PlanningWatcher((Get-PlanScope $s))
    $w.LoadingText = $loadingCaption
    $w.CancelWhileLoading = $cancelWhileLoading
    $w.Arm()
    Invoke-CryoElement -Element $button
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Date) -lt $deadline) {
        if ($w.ConfirmSeenMs -ge 0 -or $w.BlockedSeenMs -ge 0) { break }
        if ($w.CancelInvoked -and $null -eq $w.CurrentCaption -and ($w.ElapsedMs - $w.CancelAtMs) -gt 3000) { break }
        if ($w.CancelError -and $null -eq $w.CurrentCaption -and $w.ElapsedMs -gt 3000) { break }
        Start-Sleep -Milliseconds 50
    }
    # A plan that arrives after a cancel would show up here.
    Start-Sleep -Milliseconds 700
    $w.Stop()
    Write-Watcher $w $label ("planning-" + ($label -replace '[^A-Za-z0-9]+', '-') + '.txt')
    return $w
}

function Test-CancelledPlanning($s, $w, $hashesBefore, $txBefore, [string]$currentBefore, [string]$label) {
    Test-Check ($w.ConfirmSeenMs -lt 0 -and $null -eq (Find-Now $s 'ProfileSwitchConfirmButton')) "$label no switch confirmation after Cancel"
    Test-Check ($w.BlockedSeenMs -lt 0 -and $null -eq (Find-Now $s 'ProfilePlanCloseButton')) "$label no blocked plan after Cancel"
    $result = Find-Now $s 'ProfileSwitchResult'
    Test-Check ($w.ResultSeenMs -lt 0 -and $null -eq $result) "$label no switch result after Cancel ($(Describe $result))"
    Test-Check ($null -eq (Find-Now $s 'ProfilePlanning')) "$label planning caption gone after Cancel"
    [void](Wait-Until { (Get-Launch $s).Current.IsEnabled } 5)
    $launch = Get-Launch $s
    Write-Step "$label Launch after Cancel: $(Describe $launch)"
    Test-Check ($launch.Current.IsEnabled) "$label Launch enabled again after Cancel (not invoked)"
    $switch = Get-SwitchButton $s $profileWith
    Write-Step "$label Switch after Cancel: $(Describe $switch)"
    Test-Check ($switch.Current.IsEnabled) "$label 'Switch to $profileWith' available again after Cancel"
    $current = Get-CurrentProfileText $s
    Test-Check ($current -eq $currentBefore) "$label page still reports '$current' after Cancel"
    $diff = Compare-HashLists $hashesBefore (Get-CopyHashes)
    Test-Check ($diff.Count -eq 0) "$label Cancel changed no file of the copy ($($hashesBefore.Count) files by SHA-256; differing: $($diff -join ', '))"
    $txAfter = @(Get-TxNames)
    Test-Check ((@($txAfter) -join '|') -eq (@($txBefore) -join '|')) "$label transactions folder unchanged by Cancel ($($txAfter.Count) entries)"
}

function Test-PlanNames($s, [string]$label) {
    $changes = @(Get-ChangeRowTexts $s)
    $title = Find-CryoElement -Session $s -Name "Switch $gameTitle to `"$profileWith`"?" -TimeoutSeconds 2 -AllowMissing
    Write-Step "$label plan: $(Describe $title); change rows: $($changes -join ' | ')"
    Test-Check ($null -ne $title) "$label confirmation reads 'Switch $gameTitle to `"$profileWith`"?'"
    Test-Check ($changes -contains $modName) "$label the plan names the mod '$modName' (live signed catalog)"
    Test-Check (-not (@($changes) -match [regex]::Escape($modId))) "$label the plan does not show the ID '$modId'"
    return ($changes -join ' | ')
}

function Invoke-Confirm($s, $confirm, [string]$name, [bool]$expectPlugin) {
    Write-Step "Launch while the plan is shown: $(Describe (Get-Launch $s))"
    Assert-CopyLocation $s
    $probe = New-Probe (Get-Launch $s) $null $null
    $probe.Arm()
    Invoke-CryoElement -Element $confirm
    $expectedTitle = "Switched to `"$name`""
    [void](Wait-Until { $r = Find-Now $s 'ProfileSwitchResult'; $null -ne $r -and $r.Current.Name } 120 100)
    Start-Sleep -Milliseconds 500
    $probe.Dispose()
    $result = Find-Now $s 'ProfileSwitchResult'
    Write-Step "Switch to '$name' result: $(Describe $result)"
    Write-Probe $probe "Switch to '$name':" ("launch-samples-switch-" + ($name -replace '\s', '-') + '-' + (Get-Date -Format 'HHmmss') + '.txt')
    Test-Check ($null -ne $result -and $result.Current.Name -like "$expectedTitle*") "switch to '$name' reports '$expectedTitle'"
    Test-Check ($probe.LastLaunch -like 'enabled=True/True*') "Launch enabled again after the switch to '$name' (not invoked)"
    $present = Test-Path -LiteralPath $plugin
    Test-Check ($present -eq $expectPlugin) "plugin present=$present after the switch to '$name' (expected $expectPlugin)"
    if ($expectPlugin -and $present) { Test-Check (((Get-FileHash -LiteralPath $plugin -Algorithm SHA256).Hash) -eq $pluginHash) "plugin has its original SHA-256 after the switch to '$name'" }
    $current = Get-CurrentProfileText $s
    Test-Check ($current -eq "Current mods match: $name") "page reports '$current' after the switch to '$name'"
    $close = Find-Now $s 'ProfileResultCloseButton'
    if ($close) { Invoke-CryoElement -Element $close; Start-Sleep -Milliseconds 300 }
    return $result
}

function Invoke-CancelAttempt($s, [string]$label) {
    # One I-3 attempt: Switch to "A4 with mod" (installs, so it loads the signed catalog when none is
    # loaded) with the watcher set to press Cancel while the loading caption shows. Returns the watcher.
    $script:cancelAttempts++
    $hashesBefore = Get-CopyHashes
    $txBefore = @(Get-TxNames)
    $currentBefore = Get-CurrentProfileText $s
    $loadsBefore = Get-CatalogLoadCount
    $w = Start-WatchedSwitch $s $profileWith $true $label
    Shot $s ("$label-after" -replace '[^A-Za-z0-9-]+', '-')
    if ($w.CancelInvoked -and $w.ConfirmSeenMs -lt 0 -and $w.BlockedSeenMs -lt 0) {
        $script:cancelObserved = $true
        Add-Summary "$label Cancel pressed natively $([math]::Round($w.CancelAtMs, 1)) ms after Switch while the caption read '$loadingCaption' (loading caption seen from $([math]::Round($w.FirstLoadingMs, 1)) ms)"
        Test-CancelledPlanning $s $w $hashesBefore $txBefore $currentBefore $label
        Write-Step "$label catalog load log lines: before $loadsBefore, after $(Get-CatalogLoadCount)"
    } elseif ($w.CancelInvoked) {
        # The Cancel button shares CancelSwitchCommand with the plan's Cancel. When the load finished
        # between the watcher's read and the Invoke reaching the UI thread, the plan appears and the
        # queued Cancel closes it: a race, not a defect. A plan that is still shown after the Cancel
        # is one (ADR 0013 I-3: a plan that arrives after the cancel is discarded).
        $planNow = (Find-Now $s 'ProfileSwitchConfirmButton')
        $blockedNow = (Find-Now $s 'ProfilePlanCloseButton')
        if ($null -ne $planNow -or $null -ne $blockedNow) {
            Add-Failure "$label Cancel was invoked at $($w.CancelAtMs) ms while the caption read '$loadingCaption', but a plan is still shown (confirm seen at $($w.ConfirmSeenMs) ms, blocked at $($w.BlockedSeenMs) ms)"
        } else {
            Add-Summary "$label Cancel not cleanly observable: invoked at $([math]::Round($w.CancelAtMs, 1)) ms while the caption read loading, the plan appeared at $([math]::Round($w.ConfirmSeenMs, 1)) ms and was closed by the queued Cancel (race)"
            $diff = Compare-HashLists $hashesBefore (Get-CopyHashes)
            Test-Check ($diff.Count -eq 0) "$label the cancelled plan changed no file of the copy ($($hashesBefore.Count) files by SHA-256; differing: $($diff -join ', '))"
        }
    } else {
        $why = if ($w.FirstLoadingMs -lt 0) { 'the loading caption was never seen by the watcher' } elseif (-not $w.CancelSeenEnabledWhileLoading) { 'Cancel was not seen enabled while loading' } else { "invoke failed: $($w.CancelError)" }
        Add-Summary "$label Cancel not natively observable: the plan arrived first ($why; polls avg $([math]::Round($w.SumPollMs / [math]::Max(1, $w.Polls), 1)) ms)"
    }
    return $w
}

function Invoke-ErrorCleanup($s) {
    # Best effort after an error: close any plan or result, recover a recorded change, dismiss the
    # switch note, then put the copy back through the UI (only while the Location is the copy).
    foreach ($id in 'ProfilePlanningCancelButton', 'ProfileSwitchCancelButton', 'ProfilePlanCloseButton', 'ProfileResultCloseButton') {
        $b = Find-Now $s $id
        if ($b -and $b.Current.IsEnabled) { Invoke-CryoElement -Element $b; Start-Sleep -Milliseconds 500 }
    }
    $r = Find-CryoElement -Session $s -AutomationId 'InstallationRecoverButton' -TimeoutSeconds 5 -AllowMissing
    if ($r -and $r.Current.IsEnabled) {
        Assert-CopyLocation $s
        Invoke-CryoElement -Element $r
        [void](Wait-Until { $null -eq (Find-Now $s 'InstallationRecoveryNotice') } 60 500)
        Write-Step "Cleanup: Recover now -> $(Describe (Find-Now $s 'InstallationRecoveryResult'))"
    }
    $d = Find-Now $s 'ProfileDismissButton'
    if ($d -and $d.Current.IsEnabled) { Invoke-CryoElement -Element $d; Start-Sleep -Seconds 1 }
    if (@(Get-SampleRowVerify $s 1).Count) { Uninstall-SampleMod $s }
    if ((Get-Variable -Scope Script -Name loaderWasInstalled -ValueOnly -ErrorAction SilentlyContinue) -eq $false) {
        Assert-CopyLocation $s
        $u = Find-CryoElement -Session $s -AutomationId 'UninstallBepInExLoaderButton' -TimeoutSeconds 2 -AllowMissing
        if ($u -and $u.Current.IsEnabled) {
            Invoke-CryoElement -Element $u
            Invoke-Id $s 'ConfirmUninstallBepInExLoaderButton'
            [void](Wait-Until { (Find-CryoElement -Session $s -AutomationId 'InstallBepInExLoaderButton').Current.IsEnabled } 60 500)
        }
    }
    if ((Get-Variable -Scope Script -Name wasRegistered -ValueOnly -ErrorAction SilentlyContinue) -eq $false) {
        $f = Find-Now $s 'RemoveGamePathButton'
        if ($f -and $f.Current.IsEnabled) { Invoke-CryoElement -Element $f; Start-Sleep -Seconds 2 }
    }
    Write-Step 'Cleanup after the error done through the UI.'
}

$copyTouched = $false

try {
    # 1. Preconditions ----------------------------------------------------------------------------
    if (@(Get-Process -Name 'Launcher.App' -ErrorAction SilentlyContinue).Count) { throw 'A Launcher.App is running; close it first.' }
    if (-not (Test-Path -LiteralPath (Join-Path $CopyRoot 'Inscryption.exe'))) { throw "No test copy at $CopyRoot." }
    $fromCopy = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { try { $_.Path -and $_.Path.StartsWith($CopyRoot + '\', [StringComparison]::OrdinalIgnoreCase) } catch { $false } })
    if ($fromCopy.Count) { throw "A process runs from the copy: $(($fromCopy | ForEach-Object { "$($_.ProcessName) $($_.Id)" }) -join ', ')." }
    if (-not (Test-Path -LiteralPath $SnapshotManifest)) { throw "No snapshot manifest at $SnapshotManifest." }
    New-Item -ItemType Directory -Force -Path $shots, $trees | Out-Null
    $before = Compare-Snapshot
    if (-not $before.Clean) { throw 'The test copies do not match the snapshot before the run.' }
    if (@(Get-TxNames).Count) { throw "$transactionsDir is not empty before the run." }
    $realStampBefore = Get-CryoRealDataStamp
    Write-Step "Real data folder fingerprint: $($realStampBefore.Files) files, $($realStampBefore.Bytes) bytes, newest $(if ($realStampBefore.NewestUtc) { $realStampBefore.NewestUtc.ToString('o') } else { 'n/a' })."
    Write-Step "Isolated profile: $profileRoot; game $gameTitle at $CopyRoot"

    $build = Join-Path $repo "src\Launcher.App\bin\$Configuration\net10.0"
    & robocopy.exe $build $appCopy /E /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy of the build failed ($LASTEXITCODE)." }
    if ((Get-FileHash (Join-Path $build 'Launcher.App.dll')).Hash -ne (Get-FileHash (Join-Path $appCopy 'Launcher.App.dll')).Hash) { throw 'Launcher.App.dll changed during the copy.' }

    # 2. Session 1: setup ---------------------------------------------------------------------------
    $session = Start-Session 'session1'
    $copyTouched = $true
    Open-Overview $session
    $wasRegistered = (Get-OverviewLocation $session) -ieq $CopyRoot
    if (-not $wasRegistered) {
        Invoke-Id $session 'LocateGameButton'
        [void](Select-CryoFolderInPicker -Session $session -FolderPath $CopyRoot -Title 'Select a game folder')
        Start-Sleep -Seconds 2
    }
    Assert-CopyLocation $session
    Write-Step "Location is the test copy (registered before the run: $wasRegistered)."
    $loaderWasInstalled = (Find-CryoElement -Session $session -AutomationId 'UninstallBepInExLoaderButton').Current.IsEnabled
    if (-not $loaderWasInstalled) {
        Assert-CopyLocation $session
        Invoke-Id $session 'InstallBepInExLoaderButton'
        Invoke-Id $session 'ConfirmInstallBepInExLoaderButton' 15
        [void](Wait-Until { (Find-CryoElement -Session $session -AutomationId 'UninstallBepInExLoaderButton').Current.IsEnabled } 240 500)
        Test-Check ((Find-CryoElement -Session $session -AutomationId 'UninstallBepInExLoaderButton').Current.IsEnabled) 'loader installed through the UI'
    }
    if (@(Get-SampleRowVerify $session).Count -eq 1) { throw 'The sample mod is already installed in this profile; the check needs to start without it.' }
    Install-SampleMod $session
    Test-Check (@(Get-LogMatches '"Trust":"Signed"').Count -gt 0) 'session 1: catalog loaded with Trust Signed (log)'
    $pluginHash = (Get-FileHash -LiteralPath $plugin -Algorithm SHA256).Hash
    Write-Step "Plugin installed, SHA-256 $pluginHash."
    New-Profile $session $profileWith
    Uninstall-SampleMod $session
    Test-Check (-not (Test-Path -LiteralPath $plugin)) 'plugin gone after the uninstall'
    New-Profile $session $profileWithout
    if (-not (Test-Path -LiteralPath $pluginsDir -PathType Container)) { throw "$pluginsDir does not exist; the kill watcher has nothing to watch." }
    Shot $session '01-session1-profiles'
    $stop = Stop-CryoLauncher -Session $session
    Write-Step "Session 1 closed normally: PID $($stop.ProcessId) via $($stop.Method)."
    Test-Check ($stop.Method -eq 'CloseMainWindow') 'session 1 closed normally (CloseMainWindow, not killed)'
    $session = $null

    # 3. Session 2: the switch loads the catalog itself (D4), Cancel while loading (I-3) -------------
    Invoke-TestGamesSnapshot 'Check A4 session2 (switch loads the catalog, cancel, interrupt)'
    $loadsAtSession2 = Get-CatalogLoadCount
    $session = Start-Session 'session2'
    Open-Overview $session
    Assert-CopyLocation $session
    Test-Check ((Get-CurrentProfileText $session) -eq "Current mods match: $profileWithout") "session 2 starts at '$profileWithout'"
    Test-Check ((Get-CatalogLoadCount) -eq $loadsAtSession2) 'session 2: no catalog loaded before the switch (Browse Mods never opened)'
    Shot $session '02-session2-start'

    $w1 = Invoke-CancelAttempt $session 'attempt1'
    Add-Summary "D4 captions seen during the first planning (attempt1): $(if ($w1.Captions.Count) { ($w1.Captions | ForEach-Object { "'$_'" }) -join ', ' } else { 'none (too short for the watcher)' }); loading caption from $([math]::Round($w1.FirstLoadingMs, 1)) to $([math]::Round($w1.LastLoadingMs, 1)) ms after Switch"
    if ($null -eq (Find-Now $session 'ProfileSwitchConfirmButton')) {
        # No plan on screen (the cancel landed, or the race closed it): plan again, observing only.
        # D4 loads the catalog again if the cancel stopped the first load.
        $w = Start-WatchedSwitch $session $profileWith $false 'switch-after-cancel'
        Add-Summary "D4 captions seen during the planning after the cancel: $(if ($w.Captions.Count) { ($w.Captions | ForEach-Object { "'$_'" }) -join ', ' } else { 'none (too short for the watcher)' })"
    }
    $loadsAfterPlan = Get-CatalogLoadCount
    Write-Step "Catalog load log lines: at session 2 start $loadsAtSession2, after the planning $loadsAfterPlan"
    Test-Check ($loadsAfterPlan -gt $loadsAtSession2) 'D4: the switch loaded the signed catalog itself (catalog load logged in session 2 without Browse Mods)'
    $confirm = Find-CryoElement -Session $session -AutomationId 'ProfileSwitchConfirmButton' -TimeoutSeconds 5 -AllowMissing
    if ($null -eq $confirm) {
        $blocked = Find-CryoElement -Session $session -ControlType ([System.Windows.Automation.ControlType]::Group) -All -TimeoutSeconds 1 -AllowMissing | Where-Object { $_.Current.Name } | ForEach-Object { "'$($_.Current.Name)': '$($_.Current.HelpText)'" }
        Shot $session '03-no-plan'
        throw "No switch confirmation after the catalog load. Notices: $($blocked -join ' | ')"
    }
    $planNames = Test-PlanNames $session 'D4/D5 session 2'
    Add-Summary "Plan after the D4 load: change rows '$planNames'"
    Shot $session '03-plan-after-catalog-load'
    [void](Invoke-Confirm $session $confirm $profileWith $true)
    Shot $session '04-switched-with'

    # Back to no mods (removal only: no catalog needed)
    $w = Start-WatchedSwitch $session $profileWithout $false 'switch-to-no-mods'
    $confirm = Find-CryoElement -Session $session -AutomationId 'ProfileSwitchConfirmButton' -TimeoutSeconds 5
    [void](Invoke-Confirm $session $confirm $profileWithout $false)

    # 4. Interrupt the switch to "A4 with mod" like A3 ---------------------------------------------
    $w = Start-WatchedSwitch $session $profileWith $false 'switch-to-interrupt'
    $confirm = Find-CryoElement -Session $session -AutomationId 'ProfileSwitchConfirmButton' -TimeoutSeconds 5
    [void](Test-PlanNames $session 'interrupted switch')
    Shot $session '05-switch-to-interrupt'
    Assert-CopyLocation $session
    $txBefore = @(Get-TxNames)
    $current = Get-Process -Id $session.ProcessId
    if ($current.StartTime -ne $session.StartTime -or $current.ProcessName -ne 'Launcher.App' -or -not ($current.Path -ieq $exe)) { throw 'PID identity changed; not arming.' }
    $probe = New-Probe (Get-Launch $session) $session.Process $pluginsDir
    $probe.Arm()
    Invoke-CryoElement -Element $confirm
    $deadline = (Get-Date).AddSeconds(120)
    while (-not $probe.Killed -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 20 }
    [void]$session.Process.WaitForExit(10000)
    $probe.Dispose()
    $probe.Events | ForEach-Object { Write-Step "  fs event: $_" }
    Write-Probe $probe 'Interrupted switch:' 'launch-samples-interrupted.txt'
    if (-not $probe.Killed) { throw 'No Created event in BepInEx\plugins within 120 s; the switch was not interrupted.' }
    Write-Step "Killed PID $($session.ProcessId) at $($probe.KilledAtMs) ms after Switch now."
    $session = $null
    Start-Sleep -Milliseconds 500
    $batchTx = @(@(Get-TxNames) | Where-Object { $txBefore -notcontains $_ })
    Test-Check ($batchTx.Count -eq 1) "one new batch transaction folder after the kill ($($batchTx -join ', '))"
    Write-Step "Plugin present after the kill: $(Test-Path -LiteralPath $plugin)"

    # 5. Session 3: names without the catalog (D5), Recover now, Dismiss -----------------------------
    Invoke-TestGamesSnapshot 'Check A4 session3 (names after restart, recover, cleanup)'
    $loadsAtSession3 = Get-CatalogLoadCount
    $session = Start-Session 'session3'
    Open-Overview $session
    Assert-CopyLocation $session
    $banner = Find-CryoElement -Session $session -AutomationId 'InstallationRecoveryNotice' -TimeoutSeconds 20 -AllowMissing
    Tree $session '10-session3-restart'
    if ($null -eq $banner) { throw 'No InstallationRecoveryNotice after the restart.' }
    Write-Step "Banner: $(Describe $banner)"
    Test-Check ($banner.Current.Name -eq $bannerTitle) "banner title '$($banner.Current.Name)'"
    [void](Wait-Until { (Get-Launch $session).Current.HelpText -eq $launchBlockedHelp } 15)
    $launch = Get-Launch $session
    Test-Check (-not $launch.Current.IsEnabled -and $launch.Current.HelpText -eq $launchBlockedHelp) "Launch disabled with the recovery reason ($(Describe $launch))"
    $checkAgain = Find-Now $session 'InstallationRecoveryCheckAgainButton'
    Write-Step "D2 Check again while a change is recorded: $(Describe $checkAgain)"
    Test-Check ($null -eq $checkAgain) 'D2: no Check again button while the state is known (recorded); it belongs to the could-not-check notice only'
    Test-Check ((Get-CatalogLoadCount) -eq $loadsAtSession3) 'session 3: catalog not loaded when the note is read'
    $note = Find-CryoElement -Session $session -AutomationId 'ProfileOpenSwitch' -TimeoutSeconds 10 -AllowMissing
    Write-Step "Switch note: $(Describe $note)"
    Test-Check ($null -ne $note -and $note.Current.Name -eq $interruptedTitle) "switch note title '$interruptedTitle'"
    $noteHelp = if ($note) { $note.Current.HelpText } else { '' }
    Test-Check ($noteHelp -like "$oneTransactionLead*") 'switch note has the one-transaction text'
    Test-Check ($noteHelp.Contains($keptNameWithId)) "D5: the note names the mod '$keptNameWithId' without the catalog"
    Test-Check (-not ($noteHelp.Replace($keptNameWithId, '').Contains($modId))) "D5: the note shows the ID only next to the kept name"
    $noteTitle = if ($note) { $note.Current.Name } else { '<absent>' }
    Add-Summary "Session 3 note (catalog not loaded): '$noteTitle' / '$noteHelp'"
    $recover = Find-CryoElement -Session $session -AutomationId 'InstallationRecoverButton' -TimeoutSeconds 5
    Test-Check ($recover.Current.IsEnabled) 'Recover now enabled'
    foreach ($id in 'ProfileFinishButton', 'ProfileUndoButton', 'ProfileKeepButton') { Test-Check ($null -eq (Find-Now $session $id)) "$id not offered" }
    Shot $session '06-session3-banner'
    if ($null -ne $note) { Show-Element $note; Shot $session '07-session3-note-names' }

    Assert-CopyLocation $session
    Invoke-CryoElement -Element $recover
    [void](Wait-Until { $null -ne (Find-Now $session 'InstallationRecoveryResult') } 60)
    $recoveryResult = Find-Now $session 'InstallationRecoveryResult'
    Write-Step "Recovery result: $(Describe $recoveryResult)"
    Test-Check ($null -ne $recoveryResult -and $recoveryResult.Current.Name -eq $recoveredTitle) 'Recover now reports the change recovered'
    [void](Wait-Until { (Get-Launch $session).Current.IsEnabled } 15)
    Test-Check ((Get-Launch $session).Current.IsEnabled) 'Launch enabled again after Recover now (not invoked)'
    Test-Check ($null -eq (Find-Now $session 'InstallationRecoveryNotice')) 'banner gone after Recover now'
    $rolledForward = Test-Path -LiteralPath $plugin
    Write-Step "Plugin present after Recover now: $rolledForward ($(if ($rolledForward) { 'the switch was finished' } else { 'the switch was undone' }))."
    if ($rolledForward) { Test-Check (((Get-FileHash -LiteralPath $plugin -Algorithm SHA256).Hash) -eq $pluginHash) 'finished switch: plugin has its original SHA-256' }
    $onDisk = if ($rolledForward) { $profileWith } else { $profileWithout }
    [void](Wait-Until { (Get-CurrentProfileText $session) -eq "Current mods match: $onDisk" } 10)
    Test-Check ((Get-CurrentProfileText $session) -eq "Current mods match: $onDisk") "page matches the files on disk ('$onDisk')"
    $note = Find-CryoElement -Session $session -AutomationId 'ProfileOpenSwitch' -TimeoutSeconds 2 -AllowMissing
    Write-Step "Note after Recover now: $(Describe $note)"
    if ($note) { Test-Check ($note.Current.HelpText.Contains($keptNameWithId)) 'D5: the note still names the mod after Recover now' }
    Shot $session '08-session3-recovered'
    $dismiss = Find-CryoElement -Session $session -AutomationId 'ProfileDismissButton' -TimeoutSeconds 2 -AllowMissing
    Test-Check ($null -ne $dismiss) 'Dismiss offered'
    if ($null -ne $dismiss) {
        $hashesBefore = Get-CopyHashes
        Invoke-CryoElement -Element $dismiss
        [void](Wait-Until { $null -eq (Find-Now $session 'ProfileOpenSwitch') } 15)
        Test-Check ($null -eq (Find-Now $session 'ProfileOpenSwitch')) 'switch note gone after Dismiss'
        $diff = Compare-HashLists $hashesBefore (Get-CopyHashes)
        Test-Check ($diff.Count -eq 0) "Dismiss changed no file of the copy ($($hashesBefore.Count) files; differing: $($diff -join ', '))"
    }

    # Second cancel attempt (catalog still not loaded in this session), or back to no mods.
    if ($rolledForward) {
        $loads = Get-CatalogLoadCount
        $w = Start-WatchedSwitch $session $profileWithout $false 'cleanup-to-no-mods'
        $confirm = Find-CryoElement -Session $session -AutomationId 'ProfileSwitchConfirmButton' -TimeoutSeconds 5
        Test-Check ((Get-CatalogLoadCount) -eq $loads) 'a switch that only removes does not load the catalog'
        [void](Invoke-Confirm $session $confirm $profileWithout $false)
    } elseif (-not $cancelObserved) {
        $w2 = Invoke-CancelAttempt $session 'attempt2'
        if (-not $cancelObserved) {
            if ($null -ne (Find-Now $session 'ProfileSwitchConfirmButton')) { [void](Test-PlanNames $session 'attempt2') }
            foreach ($id in 'ProfileSwitchCancelButton', 'ProfilePlanCloseButton') {
                $b = Find-Now $session $id
                if ($b -and $b.Current.IsEnabled) { Invoke-CryoElement -Element $b; Start-Sleep -Milliseconds 500 }
            }
            Test-Check ($null -eq (Find-Now $session 'ProfileSwitchConfirmButton')) 'attempt2: the plan closed with its Cancel; nothing switched'
            Test-Check (-not (Test-Path -LiteralPath $plugin)) 'attempt2: plugin still absent'
        }
    }
    if (-not $cancelObserved) { Add-Summary "I-3 Cancel not natively observable in $cancelAttempts attempt(s): covered headless (ProfilesUiTests.CancelWhileTheSwitchLoadsTheCatalogChangesNothingAndReleasesTheGame)" }
    Add-Summary 'D2 Check again: no could-not-check state can be produced natively without holding the lock or editing records outside the app; headless only (InstallationRecoveryTests.CheckAgain*, TheCouldNotCheckNoticeHasCheckAgain...)'

    # 6. Cleanup through the UI ---------------------------------------------------------------------
    if (@(Get-SampleRowVerify $session 1).Count) { Uninstall-SampleMod $session }
    if (-not $loaderWasInstalled) {
        Assert-CopyLocation $session
        Invoke-Id $session 'UninstallBepInExLoaderButton'
        Invoke-Id $session 'ConfirmUninstallBepInExLoaderButton'
        [void](Wait-Until { (Find-CryoElement -Session $session -AutomationId 'InstallBepInExLoaderButton').Current.IsEnabled } 60 500)
        Test-Check ((Find-CryoElement -Session $session -AutomationId 'InstallBepInExLoaderButton').Current.IsEnabled) 'loader uninstalled through the UI'
    }
    if (-not $wasRegistered) { Invoke-Id $session 'RemoveGamePathButton'; Start-Sleep -Seconds 2 }
    Shot $session '10-end'
    $exitCode = 0
} catch {
    Write-Step "ERROR: $($_.Exception.Message) (script line $($_.InvocationInfo.ScriptLineNumber): $(([string]$_.InvocationInfo.Line).Trim()))"
    if ($_.ScriptStackTrace) { Write-Step "  stack: $(($_.ScriptStackTrace -split "`r?`n") -join ' <- ')" }
    if ($null -ne $session) { Tree $session '99-error'; Shot $session '99-error' }
    $exitCode = 2
    if ($null -ne $session -and $session.Process.HasExited) {
        Write-Step "The launcher PID $($session.ProcessId) has exited."
        $session = $null
    }
    if ($null -eq $session -and $copyTouched) {
        # The error came while no launcher ran (for example between the kill and session 3): start a
        # cleanup session in the same isolated profile so the copy is put back through the UI.
        try {
            Invoke-TestGamesSnapshot 'Check A4 error cleanup session'
            $session = Start-Session 'cleanup'
            Open-Overview $session
        } catch {
            Write-Step "Cleanup session could not start: $($_.Exception.Message)"
            if ($null -ne $session -and $session.Process.HasExited) { $session = $null }
        }
    }
    if ($null -ne $session -and -not $session.Process.HasExited) {
        try { Invoke-ErrorCleanup $session }
        catch { Write-Step "Cleanup after the error failed: $($_.Exception.Message) (script line $($_.InvocationInfo.ScriptLineNumber))" }
    }
} finally {
    if ($null -ne $session) {
        try { $stop = Stop-CryoLauncher -Session $session; Write-Step "Closed PID $($stop.ProcessId) via $($stop.Method)." }
        catch { Write-Step "ERROR closing the launcher: $($_.Exception.Message)"; $exitCode = 2 }
    }
    $copiesClean = $false
    try {
        $leftTx = @(Get-TxNames)
        if ($leftTx.Count) { Add-Failure "$transactionsDir holds $($leftTx.Count) entries after the run" } else { Write-Step "$transactionsDir is empty." }
        $cmp = Compare-Snapshot
        $copiesClean = $cmp.Clean
        Add-Summary $cmp.Line
        if (-not $copiesClean) { Add-Failure 'the test copies differ from the snapshot after the run' }
    } catch { Write-Step "ERROR comparing the copies: $($_.Exception.Message)" }
    try {
        $pathLines = @(Get-LogMatches '[A-Za-z]:\\\\|\\\\\\\\')
        Test-Check ($pathLines.Count -eq 0) "no drive or UNC path in the run's app logs ($($pathLines.Count) lines)"
        $pathLines | Select-Object -First 5 | ForEach-Object { Write-Step "  path in log: $($_.Line.Substring(0, [math]::Min(200, $_.Line.Length)))" }
        $failedLoads = @(Get-LogMatches 'Loading the signed catalog for a profile switch')
        Write-Step "Log lines 'Loading the signed catalog for a profile switch ... failed': $($failedLoads.Count)"
    } catch { Write-Step "ERROR reading the app logs: $($_.Exception.Message)" }
    if ($null -ne $realStampBefore) {
        try {
            $after = Get-CryoRealDataStamp
            $same = ($after.Files -eq $realStampBefore.Files -and $after.Bytes -eq $realStampBefore.Bytes -and $after.NewestUtc -eq $realStampBefore.NewestUtc)
            if ($same) { Add-Summary "Real data folder unchanged (isolated profile): $($after.Files) files, $($after.Bytes) bytes, newest $(if ($after.NewestUtc) { $after.NewestUtc.ToString('o') } else { 'n/a' })." }
            else { Add-Failure "the real data folder changed during an isolated run ($($realStampBefore.Files)/$($realStampBefore.Bytes) -> $($after.Files)/$($after.Bytes))" }
            if (-not $copiesClean) { Write-Step "Copies not clean: the isolated profile $profileRoot holds the ownership records needed to clean them through the UI."; $exitCode = 2 }
        } catch { Write-Step "ERROR checking the real data folder: $($_.Exception.Message)"; $exitCode = 2 }
    }
    foreach ($sampler in $samplers) {
        try {
            $remaining = [math]::Max(0, $SamplerSeconds - ((Get-Date) - $sampler.Started).TotalSeconds) + 20
            if (-not $sampler.Process.WaitForExit([int]($remaining * 1000))) { Write-Step "Focus sampler '$($sampler.Name)' did not finish."; continue }
            $lines = @(Get-Content -LiteralPath $sampler.Out)
            Add-Summary "Focus sampler '$($sampler.Name)' (from $($sampler.Started.ToString('HH:mm:ss'))): $(($lines | Where-Object { $_ -like 'samples with*' -or $_ -like 'cursor*' }) -join '; ')"
            $lines | Where-Object { $_ -like '*Launcher.App*' -and $_ -notlike 'samples with*' } | ForEach-Object { Write-Step "  $_" }
        } catch { Write-Step "Focus sampler '$($sampler.Name)': $($_.Exception.Message)" }
    }
    if ($exitCode -eq 0 -and $failures.Count) { $exitCode = 1 }
}
Write-Step '--- Summary ---'
$summary | ForEach-Object { Write-Step $_ }
if ($failures.Count) { Write-Step ("Failures: " + ($failures -join ' | ')) }
Write-Step "Result: exit $exitCode; run folder $runDir"
exit $exitCode
