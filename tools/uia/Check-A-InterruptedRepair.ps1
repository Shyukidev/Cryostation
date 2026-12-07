#Requires -Version 5.1
<#
.SYNOPSIS
    Queued runtime check A (UML-F5a): one interrupted repair of the sample mod on the Inscryption
    TEST COPY, scripted through native UI Automation.

.DESCRIPTION
    Owner-authorised procedure from .claude\autodev\STATE.md ("Queued runtime checks", A). It runs in
    the REAL launcher profile (%LOCALAPPDATA%\UniversalModLauncher), as the procedure says, and puts
    that folder back afterwards:

     1. Preconditions: no Launcher.App running, >= 6 GB free, the copy folder exists. Backs up the
        real data folder (copy + SHA-256 list) into the run folder and optionally compares the test
        copies with a claude_backup snapshot manifest (-SnapshotManifest).
     2. Copies the Debug build (never builds) and starts it with -UseRealProfile and the signed
        catalog URL (no fixture catalog, no installed-state preview).
     3. Opens the Inscryption overview; registers the copy with Locate Game + the native folder
        picker if needed. Before EVERY game-changing click the overview Location must lie under
        E:\CryostationTestGames, otherwise the run stops.
     4. Installs the BepInEx loader and the sample mod through the UI if they are missing (Browse
        Mods -> Details -> Download -> Install -> Confirm). The catalog must load as Signed (log).
     5. Deletes the sample plugin DLL (path and SHA-256 recorded), runs Verify files (must report it).
     6. Repair -> Repair now with a FileSystemWatcher on the copy's BepInEx\plugins that kills ONLY the
        launcher PID on the first Created event (the repair's install recreating the mod folder:
        the "Installing" point) or, with -KillPoint Uninstall, on the first event of any kind
        (right after the uninstall removed the folder). UI polling cannot do this: the whole repair
        takes about 50-65 ms.
     7. Records: note file(s) in the profile's repairs folder (must be 1), *.repair under the copy
        (must be 0), the store's journal size.
     8. Restarts: the notice must name the mod and version; its Verify must be enabled; clicking it
        shows the real state. If that state is "interrupted operation recorded", the mod is
        installed again through Details (which completes or rolls back the open transaction), then
        the notice's Verify must report intact and the note file must be gone. A row Verify must
        report intact.
     9. Returns the copy to its earlier state through the UI: uninstalls the mod and the loader if
        they were not installed at the start, and forgets the path if it was not registered.
    10. Closes the launcher and compares the copies with -SnapshotManifest. Only if they match (or,
        without a manifest, the run completed) it keeps the run's real data folder as evidence,
        restores the backup and verifies every file by SHA-256; otherwise it leaves the live data
        (its ownership records are needed to clean the copy through the UI) and exits 2.

    Never starts a game or Steam. Never touches the Steam installation (the Location check refuses).
    Exit code 0 = every check passed, 1 = a check failed, 2 = the run could not complete.
    Evidence (screenshots, UIA trees, log summary, note copy, store copy) goes to the run folder.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ScratchRoot,
    [string]$Configuration = 'Debug',
    [string]$CatalogUrl = 'https://shyukidev.github.io/cryostation-catalog/catalog.json',
    [string]$CopyRoot = 'E:\CryostationTestGames\Inscryption',
    [ValidateSet('Install', 'Uninstall')][string]$KillPoint = 'Install',
    # manifest.tsv of a claude_backup snapshot of E:\CryostationTestGames (path, size, mtime, sha256).
    [string]$SnapshotManifest
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).ProviderPath
Import-Module (Join-Path $PSScriptRoot 'CryoUia.psm1') -Force

$testGamesRoot = 'E:\CryostationTestGames'
$modName = 'Cryostation Sample Mod'
$pluginRelative = 'BepInEx\plugins\CryostationSampleMod\Cryostation.SampleMod.dll'
$realData = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'UniversalModLauncher'
$runDir = Join-Path $ScratchRoot ('check-a-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$shots = Join-Path $runDir 'shots'
$appCopy = Join-Path $runDir 'app'
$exe = Join-Path $appCopy 'Launcher.App.exe'
$backup = Join-Path $runDir 'realdata-backup'
$failures = New-Object System.Collections.Generic.List[string]
$session = $null
$backupTaken = $false
$exitCode = 2

function Write-Step([string]$Text) { Write-Host ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss.fff'), $Text) }
function Add-Failure([string]$Text) { $failures.Add($Text); Write-Step "FAIL: $Text" }
function Test-Check([bool]$Condition, [string]$Text) { if ($Condition) { Write-Step "OK: $Text" } else { Add-Failure $Text } }
function Shot($s, [string]$name) { try { [void](Save-CryoScreenshot -Session $s -Path (Join-Path $shots "$name.png")) } catch { Write-Step "screenshot $name failed: $($_.Exception.Message)" } }

function Get-Texts($s) {
    # The tree changes during page transitions; UIA then fails with E_FAIL or a vanished element.
    # Retry a few times instead of failing the run on a transient error.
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
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline -and -not ((Get-Texts $s) -contains 'The mod was installed.')) { Start-Sleep -Milliseconds 500 }
    if (-not ((Get-Texts $s) -contains 'The mod was installed.')) { throw 'No "The mod was installed." result.' }
    Write-Step 'Sample mod installed through Details.'
    Open-Overview $s
    Assert-CopyLocation $s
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
    if (-not $SnapshotManifest) { return $true }
    $expected = @{}
    foreach ($line in (Get-Content -LiteralPath $SnapshotManifest | Select-Object -Skip 1)) {
        $parts = $line -split "`t"
        if ($parts.Count -ge 4) { $expected[$parts[0]] = $parts[3].ToUpperInvariant() }
    }
    $actual = Get-HashList $testGamesRoot
    $added = @($actual.Keys | Where-Object { -not $expected.ContainsKey($_) })
    $missing = @($expected.Keys | Where-Object { -not $actual.ContainsKey($_) })
    $changed = @($actual.Keys | Where-Object { $expected.ContainsKey($_) -and $expected[$_] -ne $actual[$_] })
    Write-Step "Test copies vs snapshot: expected $($expected.Count), actual $($actual.Count), added $($added.Count), missing $($missing.Count), changed $($changed.Count)"
    foreach ($p in ($added + $missing + $changed)) { Write-Step "  differs: $p" }
    return ($added.Count + $missing.Count + $changed.Count) -eq 0
}

try {
    # 1. Preconditions and backup ----------------------------------------------------------------
    if (@(Get-Process -Name 'Launcher.App' -ErrorAction SilentlyContinue).Count) { throw 'A Launcher.App is running; close it first.' }
    if (-not (Test-Path -LiteralPath (Join-Path $CopyRoot 'Inscryption.exe'))) { throw "No test copy at $CopyRoot." }
    if (-not ($CopyRoot -like "$testGamesRoot\*")) { throw "CopyRoot must lie under $testGamesRoot." }
    New-Item -ItemType Directory -Force -Path $shots | Out-Null
    if (-not (Compare-Snapshot)) { throw 'The test copies do not match the snapshot before the run.' }
    Save-RealData $backup
    $backupHashes = Get-HashList $backup
    $liveHashes = Get-HashList $realData
    if ($backupHashes.Count -ne $liveHashes.Count -or @($liveHashes.Keys | Where-Object { $backupHashes[$_] -ne $liveHashes[$_] }).Count) { throw 'The real data backup does not match the live folder.' }
    $backupTaken = $true
    Write-Step "Real data folder backed up: $($backupHashes.Count) files -> $backup"

    # 2. App copy and start ------------------------------------------------------------------------
    $build = Join-Path $repo "src\Launcher.App\bin\$Configuration\net10.0"
    & robocopy.exe $build $appCopy /E /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy of the build failed ($LASTEXITCODE)." }
    if ((Get-FileHash (Join-Path $build 'Launcher.App.dll')).Hash -ne (Get-FileHash (Join-Path $appCopy 'Launcher.App.dll')).Hash) { throw 'Launcher.App.dll changed during the copy.' }
    $startArgs = @('--catalog-url', $CatalogUrl)
    Write-Step "Free memory $(Assert-CryoFreeMemory -MinimumGB 6) GB."
    $session = Start-CryoLauncher -ExePath $exe -UseRealProfile -Arguments $startArgs
    Write-Step "Started PID $($session.ProcessId)."

    # 3. Overview and registration -----------------------------------------------------------------
    Open-Overview $session
    $wasRegistered = (Get-OverviewLocation $session) -ieq $CopyRoot
    if (-not $wasRegistered) {
        Invoke-Id $session 'LocateGameButton'
        [void](Select-CryoFolderInPicker -Session $session -FolderPath $CopyRoot -Title 'Select a game folder')
        Start-Sleep -Seconds 2
    }
    Assert-CopyLocation $session
    Write-Step "Location is the test copy (registered before the run: $wasRegistered)."
    Shot $session '01-overview'

    # 4. Loader and mod ----------------------------------------------------------------------------
    $loaderWasInstalled = (Find-CryoElement -Session $session -AutomationId 'UninstallBepInExLoaderButton').Current.IsEnabled
    if (-not $loaderWasInstalled) {
        Assert-CopyLocation $session
        Invoke-Id $session 'InstallBepInExLoaderButton'
        Invoke-Id $session 'ConfirmInstallBepInExLoaderButton' 15
        $deadline = (Get-Date).AddSeconds(240)
        while ((Get-Date) -lt $deadline -and -not (Find-CryoElement -Session $session -AutomationId 'UninstallBepInExLoaderButton').Current.IsEnabled) { Start-Sleep -Milliseconds 500 }
        Test-Check ((Find-CryoElement -Session $session -AutomationId 'UninstallBepInExLoaderButton').Current.IsEnabled) 'loader installed through the UI'
    }
    $modWasInstalled = @(Get-SampleRowVerify $session).Count -eq 1
    if (-not $modWasInstalled) { Install-SampleMod $session }
    Write-Step "At start: loader installed=$loaderWasInstalled, mod installed=$modWasInstalled."
    $log = Join-Path $realData ('logs\launcher-' + (Get-Date -Format 'yyyyMMdd') + '.jsonl')
    Test-Check ([bool](Select-String -LiteralPath $log -Pattern '"Trust":"Signed"' -Quiet)) 'catalog loaded with Trust Signed (log)'

    # 5. Damage and verify -------------------------------------------------------------------------
    $plugin = Join-Path $CopyRoot $pluginRelative
    $pluginHash = (Get-FileHash -LiteralPath $plugin -Algorithm SHA256).Hash
    Write-Step "Deleting $pluginRelative (SHA-256 $pluginHash)."
    Remove-Item -LiteralPath $plugin
    Invoke-CryoElement -Element (@(Get-SampleRowVerify $session 10)[0])
    $result = Find-CryoElement -Session $session -AutomationId 'VerificationResult' -TimeoutSeconds 30
    $findings = @((Find-CryoElement -Session $session -AutomationId 'VerificationFindings').FindAll([System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name })
    Write-Step "Verify: '$($result.Current.Name)' / '$($result.Current.HelpText)'; findings: $($findings -join ', ')"
    Test-Check ($findings -contains 'CryostationSampleMod/Cryostation.SampleMod.dll') 'Verify lists the deleted plugin'
    Show-Element $result; Shot $session '02-verify-missing'

    # 6. Repair and interrupt ----------------------------------------------------------------------
    Invoke-Id $session 'ModRepairButton'
    $confirm = Find-CryoElement -Session $session -AutomationId 'ModRepairConfirmButton' -TimeoutSeconds 10
    Shot $session '03-repair-confirm'
    Assert-CopyLocation $session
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

    # 7. State after the kill ----------------------------------------------------------------------
    Start-Sleep -Milliseconds 500
    $repairs = Join-Path $realData 'repairs'
    $notes = @(if (Test-Path -LiteralPath $repairs) { Get-ChildItem -LiteralPath $repairs -Force -File -Filter '*.repair' })
    Test-Check ($notes.Count -eq 1) "one repair note in the profile (found $($notes.Count))"
    $inCopy = @(Get-ChildItem -LiteralPath $CopyRoot -Recurse -Force -Filter '*.repair')
    Test-Check ($inCopy.Count -eq 0) "no *.repair under the copy (found $($inCopy.Count))"
    $evidence = Join-Path $runDir 'after-kill'
    New-Item -ItemType Directory -Force -Path $evidence | Out-Null
    foreach ($note in $notes) { Copy-Item -LiteralPath $note.FullName -Destination $evidence }
    Copy-Item -LiteralPath (Join-Path $realData 'installations') -Destination $evidence -Recurse
    $journal = Get-Item -LiteralPath (Join-Path $realData 'installations\installations.db-journal') -ErrorAction SilentlyContinue
    Write-Step "Store journal after the kill: $(if ($journal) { "$($journal.Length) bytes" } else { 'absent' })"

    # 8. Restart, notice, verify -------------------------------------------------------------------
    Write-Step "Free memory $(Assert-CryoFreeMemory -MinimumGB 6) GB."
    $session = Start-CryoLauncher -ExePath $exe -UseRealProfile -Arguments $startArgs
    Open-Overview $session
    Assert-CopyLocation $session
    $notice = Find-CryoElement -Session $session -AutomationId 'InterruptedRepairNotice' -TimeoutSeconds 15 -AllowMissing
    if ($null -eq $notice) { throw 'No InterruptedRepairNotice after the restart.' }
    Write-Step "Notice: '$($notice.Current.Name)' / '$($notice.Current.HelpText)'"
    Test-Check ($notice.Current.HelpText -like "*$modName 1.0.0*") 'notice names the mod and version'
    Show-Element $notice; Shot $session '04-notice'
    $noticeVerify = Find-CryoElement -Session $session -AutomationId 'InterruptedRepairVerifyButton'
    Test-Check ($noticeVerify.Current.IsEnabled) "notice Verify enabled ('$($noticeVerify.Current.HelpText)')"
    Test-Check (-not (Select-String -LiteralPath $log -Pattern 'SqliteException' -Quiet)) 'no SqliteException in the log'
    Invoke-CryoElement -Element $noticeVerify
    Start-Sleep -Seconds 2
    $result = Find-CryoElement -Session $session -AutomationId 'VerificationResult' -TimeoutSeconds 15
    Write-Step "Notice Verify: '$($result.Current.Name)' / '$($result.Current.HelpText)'"
    Show-Element $result; Shot $session '05-notice-verify'
    if (Find-CryoElement -Session $session -AutomationId 'InterruptedRepairNotice' -TimeoutSeconds 0 -AllowMissing) {
        Write-Step 'The note is kept (state not definitive); installing the mod again through Details.'
        Install-SampleMod $session
        $noticeVerify = Find-CryoElement -Session $session -AutomationId 'InterruptedRepairVerifyButton'
        Invoke-CryoElement -Element $noticeVerify
        Start-Sleep -Seconds 2
        $result = Find-CryoElement -Session $session -AutomationId 'VerificationResult' -TimeoutSeconds 15
        Write-Step "Notice Verify after reinstall: '$($result.Current.Name)' / '$($result.Current.HelpText)'"
        Show-Element $result; Shot $session '06-notice-verify-after-reinstall'
    }
    Test-Check ($result.Current.Name -eq 'All files are intact') 'Verify reports intact'
    Test-Check ($null -eq (Find-CryoElement -Session $session -AutomationId 'InterruptedRepairNotice' -TimeoutSeconds 0 -AllowMissing)) 'notice gone'
    $left = @(if (Test-Path -LiteralPath $repairs) { Get-ChildItem -LiteralPath $repairs -Force -File })
    Test-Check ($left.Count -eq 0) "note file removed (left: $($left.Count))"
    Test-Check (((Get-FileHash -LiteralPath $plugin -Algorithm SHA256).Hash) -eq $pluginHash) 'plugin back with its original SHA-256'
    Invoke-CryoElement -Element (@(Get-SampleRowVerify $session 10)[0])
    Start-Sleep -Seconds 2
    $result = Find-CryoElement -Session $session -AutomationId 'VerificationResult' -TimeoutSeconds 15
    Test-Check ($result.Current.Name -eq 'All files are intact') "row Verify: '$($result.Current.Name)'"
    Shot $session '07-row-verify'

    # 9. Back to the earlier state through the UI --------------------------------------------------
    $close = Find-CryoElement -Session $session -AutomationId 'ModIntegrityCloseButton' -TimeoutSeconds 1 -AllowMissing
    if ($close) { Invoke-CryoElement -Element $close }
    if (-not $modWasInstalled) {
        Assert-CopyLocation $session
        Invoke-Id $session 'InstalledModUninstallButton'
        Invoke-Id $session 'InstalledModConfirmUninstallButton'
        $deadline = (Get-Date).AddSeconds(60)
        while ((Get-Date) -lt $deadline -and @(Get-SampleRowVerify $session 0).Count) { Start-Sleep -Milliseconds 500 }
        Test-Check (@(Get-SampleRowVerify $session 0).Count -eq 0) 'mod uninstalled through the UI'
    }
    if (-not $loaderWasInstalled) {
        Assert-CopyLocation $session
        Invoke-Id $session 'UninstallBepInExLoaderButton'
        Invoke-Id $session 'ConfirmUninstallBepInExLoaderButton'
        $deadline = (Get-Date).AddSeconds(60)
        while ((Get-Date) -lt $deadline -and -not (Find-CryoElement -Session $session -AutomationId 'InstallBepInExLoaderButton').Current.IsEnabled) { Start-Sleep -Milliseconds 500 }
        Test-Check ((Find-CryoElement -Session $session -AutomationId 'InstallBepInExLoaderButton').Current.IsEnabled) 'loader uninstalled through the UI'
    }
    if (-not $wasRegistered) { Invoke-Id $session 'RemoveGamePathButton'; Start-Sleep -Seconds 2 }
    Shot $session '08-end'
    $exitCode = 0
} catch {
    Write-Step "ERROR: $($_.Exception.Message)"
    $exitCode = 2
} finally {
    if ($null -ne $session) {
        try { $stop = Stop-CryoLauncher -Session $session; Write-Step "Closed PID $($stop.ProcessId) via $($stop.Method)." }
        catch { Write-Step "ERROR closing the launcher: $($_.Exception.Message)"; $exitCode = 2 }
    }
    # 10. Compare the copies, then put the real data folder back ---------------------------------
    # The real data folder holds the ownership records of whatever Cryostation installed. It is
    # restored only when the copies are back at the snapshot (or, without a manifest, when the run
    # completed), so records of files still on the copy are never thrown away.
    $copiesClean = $false
    try {
        $copiesClean = Compare-Snapshot
        if (-not $copiesClean) { Add-Failure 'the test copies differ from the snapshot after the run' }
        if (-not $SnapshotManifest) { $copiesClean = ($exitCode -eq 0) }
    } catch { Write-Step "ERROR comparing the copies: $($_.Exception.Message)" }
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
    if ($exitCode -eq 0 -and $failures.Count) { $exitCode = 1 }
}
if ($failures.Count) { Write-Step ("Failures: " + ($failures -join ' | ')) }
Write-Step "Result: exit $exitCode; run folder $runDir"
exit $exitCode
