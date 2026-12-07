#Requires -Version 5.1
<#
.SYNOPSIS
    Runtime check A2 (UML-F6, ADR 0013 phase 2): a repair of the sample mod on the Inscryption TEST
    COPY is interrupted after its batch journal is written, and "Recover now" recovers it. Scripted
    through native UI Automation. Never presses Launch.

.DESCRIPTION
    Phase 2 makes a repair one batch transaction and adds the "An interrupted change is recorded"
    banner with "Recover now"; Launch of the game waits while a change is recorded. Steps:

     1. Preconditions: no Launcher.App running, no game process running from the copy, >= 6 GB free,
        the copy matches -SnapshotManifest. By default the launcher runs in an ISOLATED profile
        (<run>\profile; the real %LOCALAPPDATA%\UniversalModLauncher must stay byte-for-byte
        unchanged, checked by fingerprint). With -UseRealProfile it runs in the real data folder,
        which is backed up first and restored and verified by SHA-256 at the end (as check A).
     2. Copies the Debug build (never builds) and starts it with the signed catalog URL. When
        -FocusSampler is given, a hidden foreground sampler runs for each launcher session.
     3. Opens the Inscryption overview and registers the copy (Locate Game + folder picker) if
        needed. Before EVERY game-changing click the overview Location must be the copy.
     4. Installs the BepInEx loader and the sample mod through the UI if they are missing.
     5. Deletes the sample plugin DLL, runs Verify files (must report it).
     6. Repair -> Repair now with a FileSystemWatcher on the copy's BepInEx\plugins that kills ONLY
        the launcher PID on the first Created event (-KillPoint Install, default) or the first event
        of any kind (-KillPoint Uninstall). Both fire after the batch journal was written: the
        batch stages in <volume>\.cryostation first and touches the plugins folder only in its
        Applying state. Evidence: the repair note, the transaction folder in .cryostation.
     7. Restarts. Expects: the "An interrupted change is recorded" banner, Launch disabled with the
        recovery reason as HelpText, "Recover now" enabled, the "Repair interrupted" notice with
        the one-transaction text. Screenshot 04-banner-recorded.
     8. Invokes Recover now. Expects the result "The interrupted change was recovered", the banner
        gone and Launch enabled (only IsEnabled and HelpText are read). Screenshot 05.
     9. The notice's Verify files shows the real state and removes the note. A rollback leaves the
        DLL missing (the repair is undone as one change), so the mod is repaired again through the
        UI without an interrupt; then Verify files must report intact and the DLL must have its
        original SHA-256. Screenshot 06/07.
    10. Returns the copy to its earlier state through the UI (uninstall the mod and the loader if
        they were not installed at the start, forget the path if it was not registered), closes
        the launcher, checks .cryostation\transactions is empty and compares the copies with the
        snapshot manifest. Real profile: restores the data folder only when the copies are clean.

    Never starts a game or Steam; never invokes LaunchButton. Exit 0 = every check passed,
    1 = a check failed, 2 = the run could not complete. Evidence goes to the run folder.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ScratchRoot,
    [Parameter(Mandatory)][string]$SnapshotManifest,
    [string]$Configuration = 'Debug',
    [string]$CatalogUrl = 'https://shyukidev.github.io/cryostation-catalog/catalog.json',
    [string]$CopyRoot = 'E:\CryostationTestGames\Inscryption',
    [ValidateSet('Install', 'Uninstall')][string]$KillPoint = 'Install',
    [switch]$UseRealProfile,
    # Optional: path of a foreground sampler script (-Seconds <n> -Out <file>), started hidden for each session.
    [string]$FocusSampler,
    [int]$SamplerSeconds = 300
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).ProviderPath
Import-Module (Join-Path $PSScriptRoot 'CryoUia.psm1') -Force

$testGamesRoot = 'E:\CryostationTestGames'
$modName = 'Cryostation Sample Mod'
$pluginRelative = 'BepInEx\plugins\CryostationSampleMod\Cryostation.SampleMod.dll'
$bannerTitle = 'An interrupted change is recorded'
$launchBlockedHelp = "An interrupted change of this game's mods is recorded. Recover it on this page before launching."
$recoveredTitle = 'The interrupted change was recovered'
$intactTitle = 'All files are intact'
$repairedTitle = 'The mod was repaired'
$realData = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'UniversalModLauncher'
$runStarted = Get-Date
$runDir = Join-Path $ScratchRoot ('check-a2-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$shots = Join-Path $runDir 'shots'
$trees = Join-Path $runDir 'trees'
$appCopy = Join-Path $runDir 'app'
$exe = Join-Path $appCopy 'Launcher.App.exe'
$profileRoot = Join-Path $runDir 'profile'
$backup = Join-Path $runDir 'realdata-backup'
$dataDir = if ($UseRealProfile) { $realData } else { Join-Path $profileRoot 'AppData\Local\UniversalModLauncher' }
$transactionsDir = Join-Path ([System.IO.Path]::GetPathRoot($CopyRoot)) '.cryostation\transactions'
$failures = New-Object System.Collections.Generic.List[string]
$samplers = New-Object System.Collections.Generic.List[object]
$session = $null
$backupTaken = $false
$realStampBefore = $null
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
    $target = $items | Where-Object { (Get-CryoItemLabel -Item $_) -eq 'Inscryption' } | Select-Object -First 1
    if ($null -eq $target) { throw 'GameShortcutList has no Inscryption item.' }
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

function Install-SampleMod($s) {
    Assert-CopyLocation $s
    Invoke-Id $s 'BrowseModsButton'
    $details = Find-CryoElement -Session $s -Name "Show details for $modName" -ControlType ([System.Windows.Automation.ControlType]::Button) -TimeoutSeconds 30
    Invoke-CryoElement -Element $details
    $title = (Find-CryoElement -Session $s -AutomationId 'ModDetailsTitle' -TimeoutSeconds 15).Current.Name
    if ($title -ne $modName) { throw "Details page shows '$title'." }
    [void](Find-CryoElement -Session $s -Name 'Target game: Inscryption' -ControlType ([System.Windows.Automation.ControlType]::Text))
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

function Get-Verification($s, [double]$timeout = 30) {
    # Waits for a finished verification (the progress caption gone) and returns its result element.
    [void](Wait-Until { $null -eq (Find-CryoElement -Session $s -AutomationId 'ModIntegrityProgress' -TimeoutSeconds 0 -AllowMissing) } $timeout)
    return Find-CryoElement -Session $s -AutomationId 'VerificationResult' -TimeoutSeconds $timeout
}

function Get-Findings($s) {
    $list = Find-CryoElement -Session $s -AutomationId 'VerificationFindings' -TimeoutSeconds 2 -AllowMissing
    if ($null -eq $list) { return @() }
    return @($list.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name })
}

function Save-RealData([string]$Destination) {
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    & robocopy.exe $realData $Destination /E /COPY:DAT /DCOPY:DAT /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy of the real data folder failed ($LASTEXITCODE)." }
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
    Write-Step "Free memory $(Assert-CryoFreeMemory -MinimumGB 6) GB."
    Start-Sampler $Name
    $startArgs = @('--catalog-url', $CatalogUrl)
    if ($UseRealProfile) { $s = Start-CryoLauncher -ExePath $exe -UseRealProfile -Arguments $startArgs }
    else { $s = Start-CryoLauncher -ExePath $exe -ProfileRoot $profileRoot -Arguments $startArgs }
    Write-Step "Session '$Name': started PID $($s.ProcessId) on $($s.MonitorDevice); data folder $($s.DataDirectory)."
    if (-not ($s.DataDirectory -ieq $dataDir)) { throw "Data folder '$($s.DataDirectory)' is not the expected '$dataDir'." }
    return $s
}

function Get-RunLogs { return @(Get-ChildItem -LiteralPath (Join-Path $dataDir 'logs') -Filter 'launcher-*.jsonl' -File -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -ge $runStarted.AddMinutes(-1) }) }

try {
    # 1. Preconditions ----------------------------------------------------------------------------
    if (@(Get-Process -Name 'Launcher.App' -ErrorAction SilentlyContinue).Count) { throw 'A Launcher.App is running; close it first.' }
    if (-not ($CopyRoot -like "$testGamesRoot\*")) { throw "CopyRoot must lie under $testGamesRoot." }
    if (-not (Test-Path -LiteralPath (Join-Path $CopyRoot 'Inscryption.exe'))) { throw "No test copy at $CopyRoot." }
    $fromCopy = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { try { $_.Path -and $_.Path.StartsWith($CopyRoot + '\', [StringComparison]::OrdinalIgnoreCase) } catch { $false } })
    if ($fromCopy.Count) { throw "A process runs from the copy: $(($fromCopy | ForEach-Object { "$($_.ProcessName) $($_.Id)" }) -join ', ')." }
    if (-not (Test-Path -LiteralPath $SnapshotManifest)) { throw "No snapshot manifest at $SnapshotManifest." }
    New-Item -ItemType Directory -Force -Path $shots, $trees | Out-Null
    if (-not (Compare-Snapshot)) { throw 'The test copies do not match the snapshot before the run.' }
    $pendingBefore = @(Get-ChildItem -LiteralPath $transactionsDir -Force -ErrorAction SilentlyContinue)
    if ($pendingBefore.Count) { throw "$transactionsDir is not empty before the run ($($pendingBefore.Count) entries)." }
    $realStampBefore = Get-CryoRealDataStamp
    Write-Step "Real data folder fingerprint: $($realStampBefore.Files) files, $($realStampBefore.Bytes) bytes, newest $(if ($realStampBefore.NewestUtc) { $realStampBefore.NewestUtc.ToString('o') } else { 'n/a' })."
    if ($UseRealProfile) {
        Save-RealData $backup
        $backupHashes = Get-HashList $backup
        $liveHashes = Get-HashList $realData
        if ($backupHashes.Count -ne $liveHashes.Count -or @($liveHashes.Keys | Where-Object { $backupHashes[$_] -ne $liveHashes[$_] }).Count) { throw 'The real data backup does not match the live folder.' }
        $backupTaken = $true
        Write-Step "Real data folder backed up: $($backupHashes.Count) files -> $backup"
    } else {
        Write-Step "Isolated profile: $profileRoot"
    }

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

    # 4. Loader and mod ------------------------------------------------------------------------------
    $loaderWasInstalled = (Find-CryoElement -Session $session -AutomationId 'UninstallBepInExLoaderButton').Current.IsEnabled
    if (-not $loaderWasInstalled) {
        Assert-CopyLocation $session
        Invoke-Id $session 'InstallBepInExLoaderButton'
        Invoke-Id $session 'ConfirmInstallBepInExLoaderButton' 15
        [void](Wait-Until { (Find-CryoElement -Session $session -AutomationId 'UninstallBepInExLoaderButton').Current.IsEnabled } 240 500)
        Test-Check ((Find-CryoElement -Session $session -AutomationId 'UninstallBepInExLoaderButton').Current.IsEnabled) 'loader installed through the UI'
    }
    $modWasInstalled = @(Get-SampleRowVerify $session).Count -eq 1
    if (-not $modWasInstalled) { Install-SampleMod $session }
    Write-Step "At start: loader installed=$loaderWasInstalled, mod installed=$modWasInstalled."
    Test-Check ([bool](Get-RunLogs | Select-String -Pattern '"Trust":"Signed"' -Quiet)) 'catalog loaded with Trust Signed (log)'

    # 5. Damage and verify ---------------------------------------------------------------------------
    $plugin = Join-Path $CopyRoot $pluginRelative
    $pluginHash = (Get-FileHash -LiteralPath $plugin -Algorithm SHA256).Hash
    Write-Step "Deleting $pluginRelative (SHA-256 $pluginHash)."
    Remove-Item -LiteralPath $plugin
    Invoke-CryoElement -Element (@(Get-SampleRowVerify $session 10)[0])
    $result = Get-Verification $session
    $findings = Get-Findings $session
    Write-Step "Verify: '$($result.Current.Name)' / '$($result.Current.HelpText)'; findings: $($findings -join ', ')"
    Test-Check ($findings -contains 'CryostationSampleMod/Cryostation.SampleMod.dll') 'Verify lists the deleted plugin'
    Show-Element $result; Shot $session '02-verify-missing'

    # 6. Repair and interrupt ------------------------------------------------------------------------
    Invoke-Id $session 'ModRepairButton'
    $confirm = Find-CryoElement -Session $session -AutomationId 'ModRepairConfirmButton' -TimeoutSeconds 10
    Write-Step "Repair confirmation: '$((Find-CryoElement -Session $session -AutomationId 'ModRepairConfirmation').Current.Name)'"
    Shot $session '03-repair-confirm'
    Assert-CopyLocation $session
    # The workspace may already hold folders that are not this repair's (the loader keeps its backups
    # of the game's original files there while it is installed); only new folders are the batch's.
    $txBefore = @(Get-ChildItem -LiteralPath $transactionsDir -Force -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
    Write-Step "Transaction folders before the repair: $($txBefore.Count) ($($txBefore -join ', '))"
    if (-not ('CryoUia.CheckAKiller' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
namespace CryoUia
{
    // Kills one identified process on the first matching file-system event under a folder.
    public sealed class CheckAKiller : IDisposable
    {
        private readonly Process process;
        private readonly FileSystemWatcher watcher;
        private readonly Stopwatch clock = new Stopwatch();
        private readonly object gate = new object();
        private readonly bool onlyCreated;
        public readonly List<string> Events = new List<string>();
        public bool Killed;
        public double KilledAtMs = -1;
        public CheckAKiller(Process process, string folder, bool onlyCreated)
        {
            this.process = process;
            this.onlyCreated = onlyCreated;
            watcher = new FileSystemWatcher(folder);
            watcher.IncludeSubdirectories = true;
            watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName;
            watcher.InternalBufferSize = 65536;
            watcher.Created += OnEvent; watcher.Deleted += OnEvent; watcher.Renamed += OnEvent;
        }
        public void Arm() { clock.Restart(); watcher.EnableRaisingEvents = true; }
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
        public void Dispose() { watcher.EnableRaisingEvents = false; watcher.Dispose(); }
    }
}
'@
    }
    $current = Get-Process -Id $session.ProcessId
    if ($current.StartTime -ne $session.StartTime -or $current.ProcessName -ne 'Launcher.App' -or -not ($current.Path -ieq $exe)) { throw 'PID identity changed; not arming.' }
    $killer = New-Object CryoUia.CheckAKiller($session.Process, (Join-Path $CopyRoot 'BepInEx\plugins'), ($KillPoint -eq 'Install'))
    $killer.Arm()
    Invoke-CryoElement -Element $confirm
    $deadline = (Get-Date).AddSeconds(60)
    while (-not $killer.Killed -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 20 }
    [void]$session.Process.WaitForExit(10000)
    $killer.Dispose()
    $killer.Events | ForEach-Object { Write-Step "  fs event: $_" }
    if (-not $killer.Killed) { throw "No $KillPoint event within 60 s; the repair was not interrupted." }
    Write-Step "Killed PID $($session.ProcessId) at $($killer.KilledAtMs) ms (kill point $KillPoint)."
    $session = $null

    # 7. State after the kill ------------------------------------------------------------------------
    Start-Sleep -Milliseconds 500
    $repairs = Join-Path $dataDir 'repairs'
    $notes = @(if (Test-Path -LiteralPath $repairs) { Get-ChildItem -LiteralPath $repairs -Force -File -Filter '*.repair' })
    Test-Check ($notes.Count -eq 1) "one repair note in the profile (found $($notes.Count))"
    $inCopy = @(Get-ChildItem -LiteralPath $CopyRoot -Recurse -Force -Filter '*.repair')
    Test-Check ($inCopy.Count -eq 0) "no *.repair under the copy (found $($inCopy.Count))"
    $txAfterKill = @(Get-ChildItem -LiteralPath $transactionsDir -Force -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
    $batchTx = @($txAfterKill | Where-Object { $txBefore -notcontains $_ })
    Write-Step "Transaction folders after the kill: $($txAfterKill -join ', '); new (the repair batch): $($batchTx -join ', ')"
    Test-Check ($batchTx.Count -eq 1) 'one new batch transaction folder (the repair was applying when it was killed)'
    $evidence = Join-Path $runDir 'after-kill'
    New-Item -ItemType Directory -Force -Path $evidence | Out-Null
    foreach ($note in $notes) { Copy-Item -LiteralPath $note.FullName -Destination $evidence }
    Copy-Item -LiteralPath (Join-Path $dataDir 'installations') -Destination $evidence -Recurse
    Get-ChildItem -LiteralPath $transactionsDir -Recurse -Force -ErrorAction SilentlyContinue |
        ForEach-Object { "{0}`t{1}" -f $_.FullName.Substring($transactionsDir.Length), $(if ($_.PSIsContainer) { '<dir>' } else { $_.Length }) } |
        Set-Content -LiteralPath (Join-Path $evidence 'transactions-listing.txt') -Encoding UTF8
    Write-Step "Plugin present after the kill: $(Test-Path -LiteralPath $plugin)"

    # 8. Restart: banner, Launch blocked, Recover now enabled -----------------------------------------
    $session = Start-Session 'session2'
    Open-Overview $session
    Assert-CopyLocation $session
    $banner = Find-CryoElement -Session $session -AutomationId 'InstallationRecoveryNotice' -TimeoutSeconds 20 -AllowMissing
    Tree $session '10-after-restart'
    if ($null -eq $banner) { throw 'No InstallationRecoveryNotice after the restart.' }
    Write-Step "Banner: $(Describe $banner)"
    Test-Check ($banner.Current.Name -eq $bannerTitle) "banner title '$($banner.Current.Name)'"
    Test-Check ($banner.Current.HelpText -like '*Inscryption*') 'banner message names the game'
    [void](Wait-Until { (Get-Launch $session).Current.HelpText -eq $launchBlockedHelp } 15)
    $launch = Get-Launch $session
    Write-Step "Launch while recorded: $(Describe $launch)"
    Test-Check (-not $launch.Current.IsEnabled) 'Launch disabled while the change is recorded'
    Test-Check ($launch.Current.HelpText -eq $launchBlockedHelp) 'Launch HelpText gives the recovery reason'
    $recover = Find-CryoElement -Session $session -AutomationId 'InstallationRecoverButton' -TimeoutSeconds 5
    Write-Step "Recover now: $(Describe $recover)"
    Test-Check ($recover.Current.IsEnabled) 'Recover now enabled'
    $notice = Find-CryoElement -Session $session -AutomationId 'InterruptedRepairNotice' -TimeoutSeconds 5 -AllowMissing
    Write-Step "Repair notice: $(Describe $notice)"
    Test-Check ($null -ne $notice -and $notice.Current.HelpText -like "*$modName 1.0.0*" -and $notice.Current.HelpText -like '*one change*') 'repair notice names the mod and version, one-transaction text'
    Test-Check (-not (Get-RunLogs | Select-String -Pattern 'SqliteException' -Quiet)) 'no SqliteException in the log'
    Shot $session '04-banner-recorded'

    # 9. Recover now --------------------------------------------------------------------------------
    Assert-CopyLocation $session
    Invoke-CryoElement -Element $recover
    $recoveryResult = $null
    [void](Wait-Until { $null -ne (Find-CryoElement -Session $session -AutomationId 'InstallationRecoveryResult' -TimeoutSeconds 0 -AllowMissing) } 60)
    $recoveryResult = Find-CryoElement -Session $session -AutomationId 'InstallationRecoveryResult' -TimeoutSeconds 1 -AllowMissing
    Write-Step "Recovery result: $(Describe $recoveryResult)"
    Test-Check ($null -ne $recoveryResult -and $recoveryResult.Current.Name -eq $recoveredTitle) 'Recover now reports the change recovered'
    [void](Wait-Until { (Get-Launch $session).Current.IsEnabled } 15)
    $launch = Get-Launch $session
    Write-Step "Launch after Recover now: $(Describe $launch)"
    Test-Check ($launch.Current.IsEnabled) 'Launch enabled again after Recover now (not invoked)'
    Test-Check ($null -eq (Find-CryoElement -Session $session -AutomationId 'InstallationRecoveryNotice' -TimeoutSeconds 0 -AllowMissing)) 'banner gone after Recover now'
    $txAfterRecover = @(Get-ChildItem -LiteralPath $transactionsDir -Force -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
    $extra = @($txAfterRecover | Where-Object { $txBefore -notcontains $_ })
    $gone = @($txBefore | Where-Object { $txAfterRecover -notcontains $_ })
    Write-Step "Transaction folders after Recover now: $($txAfterRecover -join ', ')"
    Test-Check ($extra.Count -eq 0 -and $gone.Count -eq 0) "Recover now removed the batch folder and left the others (new: $($extra -join ', '); gone: $($gone -join ', '))"
    Write-Step "Plugin present after Recover now: $(Test-Path -LiteralPath $plugin)"
    Tree $session '11-after-recover'
    Shot $session '05-after-recover-now'

    # 10. Verify from the notice, repair again if the change was undone, verify intact ---------------
    $noticeVerify = Find-CryoElement -Session $session -AutomationId 'InterruptedRepairVerifyButton' -TimeoutSeconds 5
    Write-Step "Notice Verify: $(Describe $noticeVerify)"
    Invoke-CryoElement -Element $noticeVerify
    $result = Get-Verification $session
    $findings = Get-Findings $session
    Write-Step "Notice Verify result: '$($result.Current.Name)' / '$($result.Current.HelpText)'; findings: $($findings -join ', ')"
    Test-Check ($null -eq (Find-CryoElement -Session $session -AutomationId 'InterruptedRepairNotice' -TimeoutSeconds 2 -AllowMissing)) 'repair notice gone after its Verify'
    $left = @(if (Test-Path -LiteralPath $repairs) { Get-ChildItem -LiteralPath $repairs -Force -File })
    Test-Check ($left.Count -eq 0) "repair note file removed (left: $($left.Count))"
    Show-Element $result; Tree $session '12-after-notice-verify'; Shot $session '06-after-verify'
    if ($result.Current.Name -ne $intactTitle) {
        Test-Check ($findings -contains 'CryostationSampleMod/Cryostation.SampleMod.dll' -and -not (Test-Path -LiteralPath $plugin)) 'recovery undid the repair as one change (plugin missing as before the repair)'
        Write-Step 'Repairing again without an interrupt.'
        Assert-CopyLocation $session
        Invoke-Id $session 'ModRepairButton'
        Assert-CopyLocation $session
        Invoke-Id $session 'ModRepairConfirmButton' 10
        [void](Wait-Until { (Find-CryoElement -Session $session -AutomationId 'ModRepairResult' -TimeoutSeconds 0 -AllowMissing) -ne $null } 90 300)
        $repairResult = Find-CryoElement -Session $session -AutomationId 'ModRepairResult' -TimeoutSeconds 1 -AllowMissing
        Write-Step "Repair result: $(Describe $repairResult)"
        Test-Check ($null -ne $repairResult -and $repairResult.Current.Name -eq $repairedTitle) 'second repair completed'
        Invoke-CryoElement -Element (@(Get-SampleRowVerify $session 10)[0])
        $result = Get-Verification $session
        Write-Step "Row Verify: '$($result.Current.Name)' / '$($result.Current.HelpText)'"
    }
    Test-Check ($result.Current.Name -eq $intactTitle) 'Verify files reports intact'
    Test-Check (((Get-FileHash -LiteralPath $plugin -Algorithm SHA256).Hash) -eq $pluginHash) 'plugin back with its original SHA-256'
    $launch = Get-Launch $session
    Write-Step "Launch after Verify: $(Describe $launch)"
    Test-Check ($launch.Current.IsEnabled) 'Launch enabled after Verify (not invoked)'
    Show-Element $result; Shot $session '07-verify-intact'

    # 11. Back to the earlier state through the UI ---------------------------------------------------
    $close = Find-CryoElement -Session $session -AutomationId 'ModIntegrityCloseButton' -TimeoutSeconds 1 -AllowMissing
    if ($close) { Invoke-CryoElement -Element $close }
    if (-not $modWasInstalled) {
        Assert-CopyLocation $session
        Invoke-Id $session 'InstalledModUninstallButton'
        Invoke-Id $session 'InstalledModConfirmUninstallButton'
        [void](Wait-Until { @(Get-SampleRowVerify $session 0).Count -eq 0 } 60 500)
        Test-Check (@(Get-SampleRowVerify $session 0).Count -eq 0) 'mod uninstalled through the UI'
    }
    if (-not $loaderWasInstalled) {
        Assert-CopyLocation $session
        Invoke-Id $session 'UninstallBepInExLoaderButton'
        Invoke-Id $session 'ConfirmUninstallBepInExLoaderButton'
        [void](Wait-Until { (Find-CryoElement -Session $session -AutomationId 'InstallBepInExLoaderButton').Current.IsEnabled } 60 500)
        Test-Check ((Find-CryoElement -Session $session -AutomationId 'InstallBepInExLoaderButton').Current.IsEnabled) 'loader uninstalled through the UI'
    }
    if (-not $wasRegistered) { Invoke-Id $session 'RemoveGamePathButton'; Start-Sleep -Seconds 2 }
    Shot $session '08-end'
    $exitCode = 0
} catch {
    Write-Step "ERROR: $($_.Exception.Message)"
    if ($null -ne $session) { Tree $session '99-error' }
    $exitCode = 2
} finally {
    if ($null -ne $session) {
        try { $stop = Stop-CryoLauncher -Session $session; Write-Step "Closed PID $($stop.ProcessId) via $($stop.Method)." }
        catch { Write-Step "ERROR closing the launcher: $($_.Exception.Message)"; $exitCode = 2 }
    }
    # 12. Compare the copies; then the data folder ------------------------------------------------------
    $copiesClean = $false
    try {
        $leftTx = @(Get-ChildItem -LiteralPath $transactionsDir -Force -ErrorAction SilentlyContinue)
        if ($leftTx.Count) { Add-Failure "$transactionsDir holds $($leftTx.Count) entries after the run" } else { Write-Step "$transactionsDir is empty." }
        $copiesClean = Compare-Snapshot
        if (-not $copiesClean) { Add-Failure 'the test copies differ from the snapshot after the run' }
    } catch { Write-Step "ERROR comparing the copies: $($_.Exception.Message)" }
    if ($UseRealProfile) {
        if ($backupTaken -and -not $copiesClean) {
            Write-Step "The real data folder was NOT restored: the copies are not back at their earlier state, and its records are needed to uninstall through the UI. Backup: $backup"
            $exitCode = 2
        } elseif ($backupTaken -and -not @(Get-Process -Name 'Launcher.App' -ErrorAction SilentlyContinue).Count) {
            try {
                Save-RealData (Join-Path $runDir 'realdata-after-run')
                Get-ChildItem -LiteralPath $realData -Force | Remove-Item -Recurse -Force
                & robocopy.exe $backup $realData /E /COPY:DAT /DCOPY:DAT /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
                if ($LASTEXITCODE -ge 8) { throw "robocopy restore failed ($LASTEXITCODE)." }
                $restored = Get-HashList $realData
                $bad = @($backupHashes.Keys | Where-Object { $restored[$_] -ne $backupHashes[$_] }) + @($restored.Keys | Where-Object { -not $backupHashes.ContainsKey($_) })
                if ($bad.Count) { Add-Failure "real data folder restore differs: $($bad -join ', ')" } else { Write-Step "Real data folder restored: $($restored.Count)/$($backupHashes.Count) files match by SHA-256." }
            } catch { Write-Step "ERROR restoring the real data folder (backup kept at $backup): $($_.Exception.Message)"; $exitCode = 2 }
        } elseif ($backupTaken) { Write-Step "ERROR: a Launcher.App is still running; the real data folder was NOT restored (backup at $backup)."; $exitCode = 2 }
    } elseif ($null -ne $realStampBefore) {
        try {
            $after = Get-CryoRealDataStamp
            $same = ($after.Files -eq $realStampBefore.Files -and $after.Bytes -eq $realStampBefore.Bytes -and $after.NewestUtc -eq $realStampBefore.NewestUtc)
            if ($same) { Write-Step "Real data folder unchanged (isolated profile): $($after.Files) files, $($after.Bytes) bytes." }
            else { Add-Failure "the real data folder changed during an isolated run ($($realStampBefore.Files)/$($realStampBefore.Bytes) -> $($after.Files)/$($after.Bytes))" }
            if (-not $copiesClean) { Write-Step "Copies not clean: the isolated profile $profileRoot holds the ownership records needed to clean them through the UI."; $exitCode = 2 }
        } catch { Write-Step "ERROR checking the real data folder: $($_.Exception.Message)"; $exitCode = 2 }
    }
    # Focus samplers: wait for each to write its file.
    foreach ($sampler in $samplers) {
        try {
            $remaining = [math]::Max(0, $SamplerSeconds - ((Get-Date) - $sampler.Started).TotalSeconds) + 20
            if (-not $sampler.Process.WaitForExit([int]($remaining * 1000))) { Write-Step "Focus sampler '$($sampler.Name)' did not finish." ; continue }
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
