#Requires -Version 5.1
<#
.SYNOPSIS
    Runtime check A3 (UML-F6, ADR 0013 phase 3 and item 32): a profile switch on the Inscryption TEST
    COPY is interrupted while its one batch transaction applies, and recovered after a restart.
    Scripted through native UI Automation. Never presses Launch.

.DESCRIPTION
    Phase 3 makes a profile switch one batch transaction; an open one-transaction switch record offers
    only Dismiss, and the "An interrupted change is recorded" banner with Recover now handles the
    files. Item 32: every operation of this window on a game (switch planning, the switch) disables
    that game's Launch. Steps:

     1. Preconditions: no Launcher.App running, no process running from the copy, no other window on
        the right half of the test monitor, >= 6 GB free, the copies match -SnapshotManifest, the
        workspace transactions folder empty. The launcher runs in an ISOLATED profile (<run>\profile);
        the real %LOCALAPPDATA%\UniversalModLauncher is only fingerprinted and must be unchanged.
     2. Copies the Debug build (never builds) and starts it with the signed catalog URL via
        Start-CryoLauncher -Placement Right (test monitor, opens without activation).
     3. Opens the game's overview and registers the copy (Locate Game + folder picker) if needed.
        Before EVERY game-changing click the overview Location must be the copy.
     4. Installs the BepInEx loader and the sample mod through the UI; saves the profile "A3 with mod";
        uninstalls the sample mod through the UI; saves the profile "A3 no mods".
     5. Switch to "A3 with mod" -> Switch now, with a FileSystemWatcher on the copy's BepInEx\plugins
        that kills ONLY the launcher PID on the first Created event (the batch stages in
        <volume>\.cryostation first and touches plugins only while applying), and a background
        poller that samples Launch every ~10 ms from the click (item 32). Each property is a live
        read on the app's UI thread, so one sample reads IsEnabled, HelpText and IsEnabled again: a
        sample is "disabled" when the later IsEnabled read is false, and no sample may read enabled
        twice while its HelpText gives the switch or operation reason. Every sample is written to
        <run>\launch-samples-*.txt.
     6. Restarts. Expects: the recovery banner, Launch disabled with the recovery reason, Recover now
        enabled, the switch note "The switch to "A3 with mod" was interrupted" with the one-transaction
        text and only Dismiss (no Finish, Undo or Keep). Recover now -> recovered, banner gone, Launch
        enabled; the profile the page reports must match the files on disk (plugin absent and "A3 no
        mods", or plugin with its original SHA-256 and "A3 with mod"). Dismiss closes the note and
        changes no file of the copy (SHA-256 list before and after).
     7. Opens Browse Mods once (a new session loads the signed catalog there; without it the plan
        reads "This switch cannot start"). Item 32 again on uninterrupted switches (Launch sampled
        during each): back to "A3 with mod" if
        the recovery undid the switch (plugin back, original SHA-256), then to "A3 no mods" (plugin
        gone). Each must report "Switched to ..." and the page must match the files.
     8. Cleanup through the UI: uninstall the loader if it was not installed at the start, forget the
        path if it was not registered; close; the transactions folder must be as before and the
        copies SHA-256 equal to the snapshot; the real data folder unchanged.

    Never starts a game or Steam; never invokes LaunchButton. Exit 0 = every check passed,
    1 = a check failed, 2 = the run could not complete. Evidence goes to the run folder.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ScratchRoot,
    [Parameter(Mandatory)][string]$SnapshotManifest,
    [string]$Configuration = 'Debug',
    [string]$CatalogUrl = 'https://shyukidev.github.io/cryostation-catalog/catalog.json',
    # Inscryption is the copy check A2 uses; Skul is supported by the sample mod as well.
    [ValidateSet('Inscryption', 'Skul')][string]$Game = 'Inscryption',
    # Optional: path of a foreground sampler script (-Seconds <n> -Out <file>), started hidden for each session.
    [string]$FocusSampler,
    [int]$SamplerSeconds = 300
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).ProviderPath
Import-Module (Join-Path $PSScriptRoot 'CryoUia.psm1') -Force

$games = @{
    Inscryption = @{ Title = 'Inscryption'; Exe = 'Inscryption.exe'; Copy = 'E:\CryostationTestGames\Inscryption'; Processes = @('Inscryption') }
    Skul        = @{ Title = 'Skul: The Hero Slayer'; Exe = 'Skul.exe'; Copy = 'E:\CryostationTestGames\Skul'; Processes = @('Skul') }
}
$gameTitle = $games[$Game].Title
$CopyRoot = $games[$Game].Copy
$testGamesRoot = 'E:\CryostationTestGames'
# Processes of other games that could share the test monitor (other sessions' sandboxes).
$otherGameProcesses = @('Inscryption', 'Skul', 'CloverPit', 'Lunacid', 'pcsx2', 'pcsx2-qt', 'Godot', 'INCUBRIS')
$modName = 'Cryostation Sample Mod'
$pluginRelative = 'BepInEx\plugins\CryostationSampleMod\Cryostation.SampleMod.dll'
$profileWith = 'A3 with mod'
$profileWithout = 'A3 no mods'
$bannerTitle = 'An interrupted change is recorded'
$launchBlockedHelp = "An interrupted change of this game's mods is recorded. Recover it on this page before launching."
$switchBlockedHelp = 'A profile switch of this game is running. Launch the game when the switch has finished.'
$operationBlockedHelp = 'Cryostation is changing or checking the mods of this game in this window. Launch the game when that has finished.'
$recoveredTitle = 'The interrupted change was recovered'
$interruptedTitle = "The switch to `"$profileWith`" was interrupted"
$oneTransactionLead = 'The switch is one change, so the game is never left half switched'
$realData = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'UniversalModLauncher'
$runStarted = Get-Date
$runDir = Join-Path $ScratchRoot ('check-a3-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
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
$session = $null
$realStampBefore = $null
$txBefore = @()
$exitCode = 2

function Write-Step([string]$Text) { Write-Host ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss.fff'), $Text) }
function Add-Failure([string]$Text) { $failures.Add($Text); Write-Step "FAIL: $Text" }
function Test-Check([bool]$Condition, [string]$Text) { if ($Condition) { Write-Step "OK: $Text" } else { Add-Failure $Text } }
function Shot($s, [string]$name) {
    try { $r = Save-CryoScreenshot -Session $s -Path (Join-Path $shots "$name.png"); Write-Step "screenshot $($r.Path) ($($r.Width)x$($r.Height), dpi $($r.WindowDpi))" }
    catch { Write-Step "screenshot $name failed: $($_.Exception.Message)" }
}
function Tree($s, [string]$name) {
    try { [void](Get-CryoTree -Session $s -Path (Join-Path $trees "$name.txt")) } catch { Write-Step "tree $name failed: $($_.Exception.Message)" }
}
function Describe($element) { if ($null -eq $element) { return '<absent>' }; $c = $element.Current; return "name='$($c.Name)' enabled=$($c.IsEnabled) help='$($c.HelpText)'" }

function Get-Texts($s) {
    # The tree changes during page transitions; UIA then fails with E_FAIL or a vanished element.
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
    Write-Step "Save as new profile: $(Describe $create)"
    Invoke-CryoElement -Element $create
    Set-CryoValue -Element (Find-CryoElement -Session $s -AutomationId 'ProfileNameBox' -TimeoutSeconds 10) -Value $name
    Invoke-Id $s 'ProfileCreateSaveButton'
    $expected = "Current mods match: $name"
    [void](Wait-Until { (Get-CurrentProfileText $s) -eq $expected } 15)
    $current = Get-CurrentProfileText $s
    $edit = Find-CryoElement -Session $s -AutomationId 'ProfileEditResult' -TimeoutSeconds 1 -AllowMissing
    Write-Step "Profile '$name' saved: current='$current'; edit result: $(Describe $edit)"
    if ($current -ne $expected) { throw "After saving '$name' the page reads '$current'." }
}

function Get-SwitchButton($s, [string]$name) {
    return Find-CryoElement -Session $s -AutomationId 'ProfileSwitchButton' -Name "Switch to $name" -TimeoutSeconds 10
}

function Get-CopyHashes { return Get-HashList $CopyRoot }

function Compare-HashLists($a, $b) {
    $diff = @($a.Keys | Where-Object { -not $b.ContainsKey($_) -or $b[$_] -ne $a[$_] }) + @($b.Keys | Where-Object { -not $a.ContainsKey($_) })
    return , $diff
}

function Get-HashList([string]$Root) {
    $list = @{}
    foreach ($file in Get-ChildItem -LiteralPath $Root -Recurse -Force -File) {
        $list[$file.FullName.Substring($Root.Length).TrimStart('\')] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    }
    return $list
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
    Write-Step "Test copies vs snapshot: expected $($expected.Count), actual $($actual.Count), SHA-256 equal $same/$($expected.Count), added $($added.Count), missing $($missing.Count), changed $($changed.Count)"
    foreach ($p in ($added + $missing + $changed)) { Write-Step "  differs: $p" }
    return ($added.Count + $missing.Count + $changed.Count) -eq 0
}

function Assert-TestMonitorFree {
    # One game or app at a time on the test monitor: refuse when a game process runs anywhere, or a
    # visible window of another process lies on the right half of the test monitor (where the launcher opens).
    $running = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $otherGameProcesses -contains $_.ProcessName })
    if ($running.Count) { throw "A game or emulator is running: $(($running | ForEach-Object { "$($_.ProcessName) $($_.Id)" }) -join ', '); stopping." }
    $moveScript = [System.IO.Path]::GetFullPath((Join-Path $repo '..\.claude\scripts\Move-GameWindowToMonitor.ps1'))
    $output = @(& powershell -NoProfile -ExecutionPolicy Bypass -File $moveScript -Query 2>&1 | ForEach-Object { "$_" })
    if ($LASTEXITCODE -eq 1) { throw 'The test monitor (PHL 346B1C) is not connected; stopping.' }
    $m = [regex]::Match(($output -join ' '), 'work area (-?\d+),(-?\d+) (\d+)x(\d+)')
    $device = [regex]::Match(($output -join ' '), '\\\\\.\\DISPLAY\d+').Value
    if (-not $m.Success -or -not $device) { throw "Could not read the test monitor from: $($output -join ' ')" }
    $left = [int]$m.Groups[1].Value; $width = [int]$m.Groups[3].Value
    $mid = $left + [int]($width / 2); $right = $left + $width
    $busy = New-Object System.Collections.Generic.List[string]
    foreach ($p in Get-Process -ErrorAction SilentlyContinue) {
        $h = $p.MainWindowHandle
        if ($h -eq [IntPtr]::Zero -or [CryoUia.Native]::IsIconic($h)) { continue }
        if ([CryoUia.MonitorNative]::DeviceOf($h) -ne $device) { continue }
        $r = New-Object CryoUia.RECT
        if (-not [CryoUia.Native]::GetWindowRect($h, [ref]$r)) { continue }
        if ($r.Right -gt $mid -and $r.Left -lt $right) { $busy.Add("$($p.ProcessName) $($p.Id) '$($p.MainWindowTitle)'") }
    }
    if ($busy.Count) { throw "Windows on the right half of the test monitor ($device): $($busy -join '; '); stopping." }
    Write-Step "Test monitor $device right half is free; no game process runs."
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
    Assert-TestMonitorFree
    Write-Step "Free memory $(Assert-CryoFreeMemory -MinimumGB 6) GB."
    Start-Sampler $Name
    $s = Start-CryoLauncher -ExePath $exe -ProfileRoot $profileRoot -Arguments @('--catalog-url', $CatalogUrl) -Placement Right
    Write-Step "Session '$Name': started PID $($s.ProcessId) on $($s.MonitorDevice); data folder $($s.DataDirectory)."
    if (-not ($s.DataDirectory -ieq $dataDir)) { throw "Data folder '$($s.DataDirectory)' is not the expected '$dataDir'." }
    return $s
}

function Get-RunLogs { return @(Get-ChildItem -LiteralPath (Join-Path $dataDir 'logs') -Filter 'launcher-*.jsonl' -File -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -ge $runStarted.AddMinutes(-1) }) }

function Get-TxNames { return @(Get-ChildItem -LiteralPath $transactionsDir -Force -ErrorAction SilentlyContinue | ForEach-Object { $_.Name }) }

Add-Type -AssemblyName WindowsBase
if (-not ('CryoUia.CheckA3Probe' -as [type])) {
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
    // Samples Launch (IsEnabled, HelpText) every ~10 ms on a background thread and, when a process
    // and folder are given, kills that one process on the first matching file-system event. Both
    // share one clock that starts at Arm().
    public sealed class CheckA3Probe : IDisposable
    {
        private readonly Process process;
        private readonly FileSystemWatcher watcher;
        private readonly AutomationElement launch;
        private readonly Stopwatch clock = new Stopwatch();
        private readonly object gate = new object();
        private readonly bool onlyCreated;
        private Thread poller;
        private volatile bool stop;
        public readonly List<string> Events = new List<string>();
        public readonly List<string> LaunchChanges = new List<string>();
        public readonly List<string> AllSamples = new List<string>();
        public int Samples, DisabledSamples, SwitchReasonSamples, OperationReasonSamples, StraddlingSamples, EnabledWithBlockingReasonSamples;
        public string LastLaunch = "";
        public bool Killed;
        public double KilledAtMs = -1, FirstDisabledMs = -1, LastDisabledMs = -1;
        public CheckA3Probe(AutomationElement launch, Process process, string folder, bool onlyCreated)
        {
            this.launch = launch;
            this.process = process;
            this.onlyCreated = onlyCreated;
            if (process != null)
            {
                watcher = new FileSystemWatcher(folder);
                watcher.IncludeSubdirectories = true;
                watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName;
                watcher.InternalBufferSize = 65536;
                watcher.Created += OnEvent; watcher.Deleted += OnEvent; watcher.Renamed += OnEvent;
            }
        }
        public string SwitchReason = "", OperationReason = "";
        public void Arm()
        {
            clock.Restart();
            if (watcher != null) watcher.EnableRaisingEvents = true;
            poller = new Thread(Poll); poller.IsBackground = true; poller.Start();
        }
        public double ElapsedMs { get { return clock.Elapsed.TotalMilliseconds; } }
        private void Poll()
        {
            while (!stop)
            {
                try
                {
                    // Each property is a separate live read on the app's UI thread, so a sample can
                    // straddle a change: IsEnabled is read before and after HelpText, and a sample
                    // counts as consistent only when both IsEnabled reads agree.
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
                        // Disabled when the IsEnabled read taken after the HelpText read is false.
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
                if (Killed || (onlyCreated && e.ChangeType != WatcherChangeTypes.Created)) return;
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
}
'@
}

function New-Probe($launch, $process, [string]$folder) {
    $probe = New-Object CryoUia.CheckA3Probe($launch, $process, $folder, $true)
    $probe.SwitchReason = $switchBlockedHelp
    $probe.OperationReason = $operationBlockedHelp
    return $probe
}

function Write-Probe($probe, [string]$label, [string]$file) {
    Write-Step "$label Launch samples: $($probe.Samples), disabled $($probe.DisabledSamples) (switch reason $($probe.SwitchReasonSamples), operation reason $($probe.OperationReasonSamples)), straddling a change $($probe.StraddlingSamples), enabled with a blocking reason $($probe.EnabledWithBlockingReasonSamples), first disabled at $($probe.FirstDisabledMs) ms, last disabled at $($probe.LastDisabledMs) ms; every sample in $file"
    $probe.LaunchChanges | ForEach-Object { Write-Step "  launch: $_" }
    $probe.AllSamples | Set-Content -LiteralPath (Join-Path $runDir $file) -Encoding UTF8
    # Launch must never read as enabled (both reads of one sample) while it gives a blocking reason.
    Test-Check ($probe.EnabledWithBlockingReasonSamples -eq 0) "$label Launch never enabled while its HelpText gives the switch or operation reason ($($probe.EnabledWithBlockingReasonSamples) samples)"
}

function Open-SwitchPlan($s, [string]$name) {
    # Switch to <name>: waits for the confirmation listing the changes; returns the confirm button.
    Assert-CopyLocation $s
    Invoke-CryoElement -Element (Get-SwitchButton $s $name)
    # The confirmation and blocked areas are StackPanels without a UIA peer; their buttons are in the tree.
    [void](Wait-Until { $null -ne (Find-CryoElement -Session $s -AutomationId 'ProfileSwitchConfirmButton' -TimeoutSeconds 0 -AllowMissing) -or
            $null -ne (Find-CryoElement -Session $s -AutomationId 'ProfilePlanCloseButton' -TimeoutSeconds 0 -AllowMissing) } 120)
    $confirm = Find-CryoElement -Session $s -AutomationId 'ProfileSwitchConfirmButton' -TimeoutSeconds 0 -AllowMissing
    $title = Find-CryoElement -Session $s -Name "Switch $gameTitle to `"$name`"?" -TimeoutSeconds 0 -AllowMissing
    if ($null -eq $confirm) {
        $result = Find-CryoElement -Session $s -AutomationId 'ProfileSwitchResult' -TimeoutSeconds 1 -AllowMissing
        $groups = @(Find-CryoElement -Session $s -ControlType ([System.Windows.Automation.ControlType]::Group) -All -TimeoutSeconds 1 -AllowMissing |
                Where-Object { $_.Current.Name } | ForEach-Object { "'$($_.Current.Name)': '$($_.Current.HelpText)'" })
        throw "No switch confirmation for '$name'. Result: $(Describe $result); notices: $($groups -join ' | ')."
    }
    $rows = Find-CryoElement -Session $s -AutomationId 'ProfileChangeRows' -TimeoutSeconds 2 -AllowMissing
    $changes = if ($rows) { @($rows.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name } | Where-Object { $_ }) } else { @() }
    Write-Step "Switch plan for '$name': $(Describe $title); changes: $($changes -join ' | ')"
    Test-Check ($null -ne $title) "the confirmation reads 'Switch $gameTitle to `"$name`"?'"
    return $confirm
}

function Invoke-CleanSwitch($s, [string]$name, [bool]$expectPlugin) {
    # An uninterrupted switch with Launch sampled throughout (item 32); checks the result and the files.
    $confirm = Open-SwitchPlan $s $name
    Write-Step "Launch while the plan is shown: $(Describe (Get-Launch $s))"
    Assert-CopyLocation $s
    $probe = New-Probe (Get-Launch $s) $null $null
    $probe.Arm()
    Invoke-CryoElement -Element $confirm
    $expectedTitle = "Switched to `"$name`""
    [void](Wait-Until { $r = Find-CryoElement -Session $s -AutomationId 'ProfileSwitchResult' -TimeoutSeconds 0 -AllowMissing; $null -ne $r -and $r.Current.Name } 120 100)
    Start-Sleep -Milliseconds 500
    $probe.Dispose()
    $result = Find-CryoElement -Session $s -AutomationId 'ProfileSwitchResult' -TimeoutSeconds 1 -AllowMissing
    Write-Step "Switch to '$name' result: $(Describe $result)"
    Write-Probe $probe "Switch to '$name':" ("launch-samples-switch-" + ($name -replace '\s', '-') + '.txt')
    Test-Check ($null -ne $result -and $result.Current.Name -like "$expectedTitle*") "switch to '$name' reports '$expectedTitle'"
    Test-Check ($probe.SwitchReasonSamples -gt 0) "item 32: Launch disabled with the switch reason while the switch to '$name' ran"
    Test-Check ($probe.LastLaunch -like 'enabled=True/True*') "Launch enabled again after the switch to '$name' (not invoked)"
    $present = Test-Path -LiteralPath $plugin
    Test-Check ($present -eq $expectPlugin) "plugin present=$present after the switch to '$name' (expected $expectPlugin)"
    if ($expectPlugin -and $present) { Test-Check (((Get-FileHash -LiteralPath $plugin -Algorithm SHA256).Hash) -eq $pluginHash) "plugin has its original SHA-256 after the switch to '$name'" }
    $current = Get-CurrentProfileText $s
    Test-Check ($current -eq "Current mods match: $name") "page reports '$current' after the switch to '$name'"
    $close = Find-CryoElement -Session $s -AutomationId 'ProfileResultCloseButton' -TimeoutSeconds 1 -AllowMissing
    return $close
}

try {
    # 1. Preconditions ----------------------------------------------------------------------------
    if (@(Get-Process -Name 'Launcher.App' -ErrorAction SilentlyContinue).Count) { throw 'A Launcher.App is running; close it first.' }
    if (-not ($CopyRoot -like "$testGamesRoot\*")) { throw "CopyRoot must lie under $testGamesRoot." }
    if (-not (Test-Path -LiteralPath (Join-Path $CopyRoot $games[$Game].Exe))) { throw "No test copy at $CopyRoot." }
    $fromCopy = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { try { $_.Path -and $_.Path.StartsWith($CopyRoot + '\', [StringComparison]::OrdinalIgnoreCase) } catch { $false } })
    if ($fromCopy.Count) { throw "A process runs from the copy: $(($fromCopy | ForEach-Object { "$($_.ProcessName) $($_.Id)" }) -join ', ')." }
    if (-not (Test-Path -LiteralPath $SnapshotManifest)) { throw "No snapshot manifest at $SnapshotManifest." }
    New-Item -ItemType Directory -Force -Path $shots, $trees | Out-Null
    if (-not (Compare-Snapshot)) { throw 'The test copies do not match the snapshot before the run.' }
    $pendingBefore = @(Get-TxNames)
    if ($pendingBefore.Count) { throw "$transactionsDir is not empty before the run ($($pendingBefore.Count) entries)." }
    $realStampBefore = Get-CryoRealDataStamp
    Write-Step "Real data folder fingerprint: $($realStampBefore.Files) files, $($realStampBefore.Bytes) bytes, newest $(if ($realStampBefore.NewestUtc) { $realStampBefore.NewestUtc.ToString('o') } else { 'n/a' })."
    Write-Step "Isolated profile: $profileRoot; game $gameTitle at $CopyRoot"

    # 2. App copy and first session ------------------------------------------------------------------
    $build = Join-Path $repo "src\Launcher.App\bin\$Configuration\net10.0"
    & robocopy.exe $build $appCopy /E /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy of the build failed ($LASTEXITCODE)." }
    if ((Get-FileHash (Join-Path $build 'Launcher.App.dll')).Hash -ne (Get-FileHash (Join-Path $appCopy 'Launcher.App.dll')).Hash) { throw 'Launcher.App.dll changed during the copy.' }
    $session = Start-Session 'session1'

    # 3. Overview and registration -------------------------------------------------------------------
    Open-Overview $session
    $wasRegistered = (Get-OverviewLocation $session) -ieq $CopyRoot
    if (-not $wasRegistered) {
        Invoke-Id $session 'LocateGameButton'
        [void](Select-CryoFolderInPicker -Session $session -FolderPath $CopyRoot -Title 'Select a game folder')
        Start-Sleep -Seconds 2
    }
    Assert-CopyLocation $session
    Write-Step "Location is the test copy (registered before the run: $wasRegistered)."
    Write-Step "Launch at start: $(Describe (Get-Launch $session))"
    Shot $session '01-overview'

    # 4. Loader, mod, two profiles -------------------------------------------------------------------
    $loaderWasInstalled = (Find-CryoElement -Session $session -AutomationId 'UninstallBepInExLoaderButton').Current.IsEnabled
    if (-not $loaderWasInstalled) {
        Assert-CopyLocation $session
        Invoke-Id $session 'InstallBepInExLoaderButton'
        Invoke-Id $session 'ConfirmInstallBepInExLoaderButton' 15
        [void](Wait-Until { (Find-CryoElement -Session $session -AutomationId 'UninstallBepInExLoaderButton').Current.IsEnabled } 240 500)
        Test-Check ((Find-CryoElement -Session $session -AutomationId 'UninstallBepInExLoaderButton').Current.IsEnabled) 'loader installed through the UI'
    }
    $modWasInstalled = @(Get-SampleRowVerify $session).Count -eq 1
    if ($modWasInstalled) { throw 'The sample mod is already installed in this profile; the check needs to start without it.' }
    Install-SampleMod $session
    Test-Check ([bool](Get-RunLogs | Select-String -Pattern '"Trust":"Signed"' -Quiet)) 'catalog loaded with Trust Signed (log)'
    $pluginHash = (Get-FileHash -LiteralPath $plugin -Algorithm SHA256).Hash
    Write-Step "Plugin installed, SHA-256 $pluginHash."
    New-Profile $session $profileWith
    Uninstall-SampleMod $session
    Test-Check (-not (Test-Path -LiteralPath $plugin)) 'plugin gone after the uninstall'
    Test-Check ((Get-CurrentProfileText $session) -eq 'Current mods match no profile') "page reads 'Current mods match no profile' after the uninstall"
    New-Profile $session $profileWithout
    if (-not (Test-Path -LiteralPath $pluginsDir -PathType Container)) { throw "$pluginsDir does not exist; the kill watcher has nothing to watch." }
    Shot $session '02-profiles'

    # 5. Switch and interrupt ------------------------------------------------------------------------
    $confirm = Open-SwitchPlan $session $profileWith
    $launchBefore = Get-Launch $session
    Write-Step "Launch while the plan is shown: $(Describe $launchBefore)"
    Shot $session '03-switch-confirm'
    Assert-CopyLocation $session
    # The workspace may already hold folders that are not this switch's (the loader keeps its backups
    # of the game's original files there while it is installed); only new folders are the batch's.
    $txBefore = @(Get-TxNames)
    Write-Step "Transaction folders before the switch: $($txBefore.Count) ($($txBefore -join ', '))"
    $current = Get-Process -Id $session.ProcessId
    if ($current.StartTime -ne $session.StartTime -or $current.ProcessName -ne 'Launcher.App' -or -not ($current.Path -ieq $exe)) { throw 'PID identity changed; not arming.' }
    $probe = New-Probe $launchBefore $session.Process $pluginsDir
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
    Test-Check ($probe.DisabledSamples -gt 0 -and ($probe.SwitchReasonSamples + $probe.OperationReasonSamples) -eq $probe.DisabledSamples) 'item 32: Launch disabled with the switch or operation reason while the interrupted switch ran'
    $session = $null

    # State after the kill
    Start-Sleep -Milliseconds 500
    $txAfterKill = @(Get-TxNames)
    $batchTx = @($txAfterKill | Where-Object { $txBefore -notcontains $_ })
    Write-Step "Transaction folders after the kill: $($txAfterKill -join ', '); new (the switch batch): $($batchTx -join ', ')"
    Test-Check ($batchTx.Count -eq 1) 'one new batch transaction folder (the switch was applying when it was killed)'
    $evidence = Join-Path $runDir 'after-kill'
    New-Item -ItemType Directory -Force -Path $evidence | Out-Null
    Get-ChildItem -LiteralPath $transactionsDir -Recurse -Force -ErrorAction SilentlyContinue |
        ForEach-Object { "{0}`t{1}" -f $_.FullName.Substring($transactionsDir.Length), $(if ($_.PSIsContainer) { '<dir>' } else { $_.Length }) } |
        Set-Content -LiteralPath (Join-Path $evidence 'transactions-listing.txt') -Encoding UTF8
    Get-ChildItem -LiteralPath $dataDir -Force -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -like 'profiles.db*' } |
        ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $evidence }
    Write-Step "Plugin present after the kill: $(Test-Path -LiteralPath $plugin)"

    # 6. Restart: banner, switch note with Dismiss only, Launch blocked -------------------------------
    $session = Start-Session 'session2'
    Open-Overview $session
    Assert-CopyLocation $session
    $banner = Find-CryoElement -Session $session -AutomationId 'InstallationRecoveryNotice' -TimeoutSeconds 20 -AllowMissing
    Tree $session '10-after-restart'
    if ($null -eq $banner) { throw 'No InstallationRecoveryNotice after the restart.' }
    Write-Step "Banner: $(Describe $banner)"
    Test-Check ($banner.Current.Name -eq $bannerTitle) "banner title '$($banner.Current.Name)'"
    Test-Check ($banner.Current.HelpText -like "*$gameTitle*") 'banner message names the game'
    [void](Wait-Until { (Get-Launch $session).Current.HelpText -eq $launchBlockedHelp } 15)
    $launch = Get-Launch $session
    Write-Step "Launch while recorded: $(Describe $launch)"
    Test-Check (-not $launch.Current.IsEnabled) 'Launch disabled while the change is recorded'
    Test-Check ($launch.Current.HelpText -eq $launchBlockedHelp) 'Launch HelpText gives the recovery reason'
    $recover = Find-CryoElement -Session $session -AutomationId 'InstallationRecoverButton' -TimeoutSeconds 5
    Write-Step "Recover now: $(Describe $recover)"
    Test-Check ($recover.Current.IsEnabled) 'Recover now enabled'
    $note = Find-CryoElement -Session $session -AutomationId 'ProfileOpenSwitch' -TimeoutSeconds 10 -AllowMissing
    Write-Step "Switch note: $(Describe $note)"
    Test-Check ($null -ne $note -and $note.Current.Name -eq $interruptedTitle) "switch note title '$interruptedTitle'"
    Test-Check ($null -ne $note -and $note.Current.HelpText -like "$oneTransactionLead*") 'switch note has the one-transaction text'
    $dismiss = Find-CryoElement -Session $session -AutomationId 'ProfileDismissButton' -TimeoutSeconds 5 -AllowMissing
    Write-Step "Dismiss before recovery: $(Describe $dismiss)"
    Test-Check ($null -ne $dismiss) 'Dismiss offered for the one-transaction switch'
    foreach ($id in 'ProfileFinishButton', 'ProfileUndoButton', 'ProfileKeepButton') {
        Test-Check ($null -eq (Find-CryoElement -Session $session -AutomationId $id -TimeoutSeconds 0 -AllowMissing)) "$id not offered"
    }
    Write-Step "Page reports before recovery: '$(Get-CurrentProfileText $session)'"
    Test-Check (-not (Get-RunLogs | Select-String -Pattern 'SqliteException' -Quiet)) 'no SqliteException in the log'
    Shot $session '04-banner-recorded'
    if ($null -ne $note) { Show-Element $note; Shot $session '05-switch-note' }

    # Recover now
    Assert-CopyLocation $session
    Invoke-CryoElement -Element $recover
    [void](Wait-Until { $null -ne (Find-CryoElement -Session $session -AutomationId 'InstallationRecoveryResult' -TimeoutSeconds 0 -AllowMissing) } 60)
    $recoveryResult = Find-CryoElement -Session $session -AutomationId 'InstallationRecoveryResult' -TimeoutSeconds 1 -AllowMissing
    Write-Step "Recovery result: $(Describe $recoveryResult)"
    Test-Check ($null -ne $recoveryResult -and $recoveryResult.Current.Name -eq $recoveredTitle) 'Recover now reports the change recovered'
    [void](Wait-Until { (Get-Launch $session).Current.IsEnabled } 15)
    $launch = Get-Launch $session
    Write-Step "Launch after Recover now: $(Describe $launch)"
    Test-Check ($launch.Current.IsEnabled) 'Launch enabled again after Recover now (not invoked)'
    Test-Check ($null -eq (Find-CryoElement -Session $session -AutomationId 'InstallationRecoveryNotice' -TimeoutSeconds 0 -AllowMissing)) 'banner gone after Recover now'
    $txAfterRecover = @(Get-TxNames)
    $extra = @($txAfterRecover | Where-Object { $txBefore -notcontains $_ })
    $gone = @($txBefore | Where-Object { $txAfterRecover -notcontains $_ })
    Write-Step "Transaction folders after Recover now: $($txAfterRecover -join ', ')"
    Test-Check ($extra.Count -eq 0 -and $gone.Count -eq 0) "Recover now removed the batch folder and left the others (new: $($extra -join ', '); gone: $($gone -join ', '))"
    $rolledForward = Test-Path -LiteralPath $plugin
    Write-Step "Plugin present after Recover now: $rolledForward ($(if ($rolledForward) { 'the switch was finished' } else { 'the switch was undone' }))."
    if ($rolledForward) { Test-Check (((Get-FileHash -LiteralPath $plugin -Algorithm SHA256).Hash) -eq $pluginHash) 'finished switch: plugin has its original SHA-256' }
    $onDisk = if ($rolledForward) { $profileWith } else { $profileWithout }
    [void](Wait-Until { (Get-CurrentProfileText $session) -eq "Current mods match: $onDisk" } 10)
    $current = Get-CurrentProfileText $session
    Test-Check ($current -eq "Current mods match: $onDisk") "page reports '$current', which matches the files on disk ('$onDisk')"
    $note = Find-CryoElement -Session $session -AutomationId 'ProfileOpenSwitch' -TimeoutSeconds 2 -AllowMissing
    $dismiss = Find-CryoElement -Session $session -AutomationId 'ProfileDismissButton' -TimeoutSeconds 2 -AllowMissing
    Write-Step "After Recover now: switch note $(Describe $note); Dismiss $(Describe $dismiss)"
    foreach ($id in 'ProfileFinishButton', 'ProfileUndoButton', 'ProfileKeepButton') {
        Test-Check ($null -eq (Find-CryoElement -Session $session -AutomationId $id -TimeoutSeconds 0 -AllowMissing)) "$id not offered after recovery"
    }
    Tree $session '11-after-recover'
    Shot $session '06-after-recover-now'

    # Dismiss: closes the note, changes no file
    if ($null -ne $dismiss) {
        Test-Check ($dismiss.Current.IsEnabled) 'Dismiss enabled after recovery'
        $hashesBefore = Get-CopyHashes
        Invoke-CryoElement -Element $dismiss
        [void](Wait-Until { $null -eq (Find-CryoElement -Session $session -AutomationId 'ProfileOpenSwitch' -TimeoutSeconds 0 -AllowMissing) } 15)
        Test-Check ($null -eq (Find-CryoElement -Session $session -AutomationId 'ProfileOpenSwitch' -TimeoutSeconds 0 -AllowMissing)) 'switch note gone after Dismiss'
        $diff = Compare-HashLists $hashesBefore (Get-CopyHashes)
        Test-Check ($diff.Count -eq 0) "Dismiss changed no file of the copy ($($hashesBefore.Count) files compared by SHA-256; differing: $($diff -join ', '))"
        $current = Get-CurrentProfileText $session
        Test-Check ($current -eq "Current mods match: $onDisk") "page still reports '$current' after Dismiss"
        $launch = Get-Launch $session
        Write-Step "Launch after Dismiss: $(Describe $launch)"
        Test-Check ($launch.Current.IsEnabled) 'Launch enabled after Dismiss (not invoked)'
        Shot $session '07-after-dismiss'
    }

    # 7. Uninterrupted switches (item 32) and back to no mods ----------------------------------------
    # A switch needs the signed catalog, which a new session loads when Browse Mods opens.
    Invoke-Id $session 'BrowseModsButton'
    [void](Find-CryoElement -Session $session -Name "Show details for $modName" -ControlType ([System.Windows.Automation.ControlType]::Button) -TimeoutSeconds 60)
    Write-Step 'Signed catalog loaded through Browse Mods.'
    Open-Overview $session
    Assert-CopyLocation $session
    if (-not $rolledForward) {
        $close = Invoke-CleanSwitch $session $profileWith $true
        Shot $session '08-switched-with'
        if ($close) { Invoke-CryoElement -Element $close }
    }
    $close = Invoke-CleanSwitch $session $profileWithout $false
    Shot $session '09-switched-without'
    if ($close) { Invoke-CryoElement -Element $close }

    # 8. Back to the earlier state through the UI ---------------------------------------------------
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
    Write-Step "ERROR: $($_.Exception.Message)"
    if ($null -ne $session) { Tree $session '99-error'; Shot $session '99-error' }
    $exitCode = 2
    # Best effort: put the copy back through the UI (only when the Location is the copy).
    if ($null -ne $session -and -not $session.Process.HasExited) {
        try {
            foreach ($id in 'ProfileSwitchCancelButton', 'ProfilePlanCloseButton', 'ProfileResultCloseButton') {
                $b = Find-CryoElement -Session $session -AutomationId $id -TimeoutSeconds 0 -AllowMissing
                if ($b -and $b.Current.IsEnabled) { Invoke-CryoElement -Element $b; Start-Sleep -Milliseconds 500 }
            }
            if (@(Get-SampleRowVerify $session 1).Count) { Uninstall-SampleMod $session }
            if ((Get-Variable -Name loaderWasInstalled -ValueOnly -ErrorAction SilentlyContinue) -eq $false) {
                Assert-CopyLocation $session
                $u = Find-CryoElement -Session $session -AutomationId 'UninstallBepInExLoaderButton' -TimeoutSeconds 2 -AllowMissing
                if ($u -and $u.Current.IsEnabled) {
                    Invoke-CryoElement -Element $u
                    Invoke-Id $session 'ConfirmUninstallBepInExLoaderButton'
                    [void](Wait-Until { (Find-CryoElement -Session $session -AutomationId 'InstallBepInExLoaderButton').Current.IsEnabled } 60 500)
                }
            }
            if ((Get-Variable -Name wasRegistered -ValueOnly -ErrorAction SilentlyContinue) -eq $false) { Invoke-Id $session 'RemoveGamePathButton'; Start-Sleep -Seconds 2 }
            Write-Step 'Cleanup after the error done through the UI.'
        } catch { Write-Step "Cleanup after the error failed: $($_.Exception.Message)" }
    }
} finally {
    if ($null -ne $session) {
        try { $stop = Stop-CryoLauncher -Session $session; Write-Step "Closed PID $($stop.ProcessId) via $($stop.Method)." }
        catch { Write-Step "ERROR closing the launcher: $($_.Exception.Message)"; $exitCode = 2 }
    }
    # Compare the copies; then the real data folder ---------------------------------------------------
    $copiesClean = $false
    try {
        $leftTx = @(Get-TxNames)
        if ($leftTx.Count) { Add-Failure "$transactionsDir holds $($leftTx.Count) entries after the run" } else { Write-Step "$transactionsDir is empty." }
        $copiesClean = Compare-Snapshot
        if (-not $copiesClean) { Add-Failure 'the test copies differ from the snapshot after the run' }
    } catch { Write-Step "ERROR comparing the copies: $($_.Exception.Message)" }
    if ($null -ne $realStampBefore) {
        try {
            $after = Get-CryoRealDataStamp
            $same = ($after.Files -eq $realStampBefore.Files -and $after.Bytes -eq $realStampBefore.Bytes -and $after.NewestUtc -eq $realStampBefore.NewestUtc)
            if ($same) { Write-Step "Real data folder unchanged (isolated profile): $($after.Files) files, $($after.Bytes) bytes, newest $(if ($after.NewestUtc) { $after.NewestUtc.ToString('o') } else { 'n/a' })." }
            else { Add-Failure "the real data folder changed during an isolated run ($($realStampBefore.Files)/$($realStampBefore.Bytes) -> $($after.Files)/$($after.Bytes))" }
            if (-not $copiesClean) { Write-Step "Copies not clean: the isolated profile $profileRoot holds the ownership records needed to clean them through the UI."; $exitCode = 2 }
        } catch { Write-Step "ERROR checking the real data folder: $($_.Exception.Message)"; $exitCode = 2 }
    }
    foreach ($sampler in $samplers) {
        try {
            $remaining = [math]::Max(0, $SamplerSeconds - ((Get-Date) - $sampler.Started).TotalSeconds) + 20
            if (-not $sampler.Process.WaitForExit([int]($remaining * 1000))) { Write-Step "Focus sampler '$($sampler.Name)' did not finish."; continue }
            $lines = @(Get-Content -LiteralPath $sampler.Out)
            Write-Step "Focus sampler '$($sampler.Name)' (from $($sampler.Started.ToString('HH:mm:ss'))): $(($lines | Where-Object { $_ -like 'samples with*' -or $_ -like 'cursor*' }) -join '; ')"
            $lines | Where-Object { $_ -like '*Launcher.App*' -and $_ -notlike 'samples with*' } | ForEach-Object { Write-Step "  $_" }
        } catch { Write-Step "Focus sampler '$($sampler.Name)': $($_.Exception.Message)" }
    }
    if ($exitCode -eq 0 -and $failures.Count) { $exitCode = 1 }
}
if ($failures.Count) { Write-Step ("Failures: " + ($failures -join ' | ')) }
Write-Step "Result: exit $exitCode; run folder $runDir"
exit $exitCode
