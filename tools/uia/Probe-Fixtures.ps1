#Requires -Version 5.1
<#
.SYNOPSIS
    Safe native UIA probe of Cryostation in development-fixture mode.

.DESCRIPTION
    1. Requires >= 6 GB free physical memory.
    2. Copies the Debug build output to the run folder (so the running app never locks the files a
       build replaces) and starts that copy with the development fixture catalog and the
       installed-state preview, in an isolated profile (USERPROFILE/LOCALAPPDATA/APPDATA/TEMP point
       into the run folder for the child process only). Fixture mode cannot authorize game changes.
    3. Opens a game overview (GameShortcutList item, or a LibraryGrid tile if the shortcut list has
       no item with that title), dumps the UIA tree, checks the AutomationIds below, takes a
       screenshot, and closes only the started process.
    4. Proves isolation: the app's data folder must appear in the isolated profile, and the real
       %LOCALAPPDATA%\UniversalModLauncher fingerprint (file count, bytes, newest write) must be
       unchanged after the run.

    The probe never invokes Launch, Verify, Repair, Install or any other action; it only selects a
    game in the navigation. Note: on start the app performs its normal read-only Steam discovery
    (registry and Steam library manifests); nothing is written there.

    Exit code 0 = all required checks passed; 1 = a check failed; 2 = the probe could not run.
#>
[CmdletBinding()]
param(
    [string]$ScratchRoot = 'C:\Users\luche\AppData\Local\Temp\claude\s\763810988776\scratchpad\uia-probe',
    [string]$Configuration = 'Debug',
    [string]$GameTitle = 'Inscryption',
    [switch]$KeepAppCopy
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).ProviderPath
Import-Module (Join-Path $PSScriptRoot 'CryoUia.psm1') -Force

function Write-Step([string]$Text) { Write-Host "[probe] $Text" }

$session = $null
$failures = New-Object System.Collections.Generic.List[string]
$exitCode = 2
$runDir = $null
$appCopy = $null
try {
    $freeGb = Assert-CryoFreeMemory -MinimumGB 6
    Write-Step "Free memory: $freeGb GB (>= 6 GB required)."

    $buildDir = Join-Path $repo "src\Launcher.App\bin\$Configuration\net10.0"
    $fixtureDir = Join-Path $repo 'catalog\fixtures\development'
    $installedState = Join-Path $fixtureDir 'installed-state.json'
    foreach ($required in @((Join-Path $buildDir 'Launcher.App.exe'), (Join-Path $buildDir 'Launcher.App.dll'),
            (Join-Path $fixtureDir 'catalog.json'), $installedState)) {
        if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "Missing input: $required" }
    }
    $dllTime = (Get-Item -LiteralPath (Join-Path $buildDir 'Launcher.App.dll')).LastWriteTime
    Write-Step "Build: $buildDir (Launcher.App.dll written $($dllTime.ToString('yyyy-MM-dd HH:mm:ss')))."

    $runDir = Join-Path $ScratchRoot ('run-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    $appCopy = Join-Path $runDir 'app'
    $profileRoot = Join-Path $runDir 'profile'
    $outDir = Join-Path $runDir 'out'
    New-Item -ItemType Directory -Force -Path $appCopy, $outDir | Out-Null

    Write-Step "Copying the build output to $appCopy ..."
    & robocopy.exe $buildDir $appCopy /E /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed with exit code $LASTEXITCODE." }
    $sourceHash = (Get-FileHash -LiteralPath (Join-Path $buildDir 'Launcher.App.dll') -Algorithm SHA256).Hash
    $copyHash = (Get-FileHash -LiteralPath (Join-Path $appCopy 'Launcher.App.dll') -Algorithm SHA256).Hash
    if ($sourceHash -ne $copyHash) { throw 'Launcher.App.dll changed during the copy (a build is probably running); retry later.' }

    $realBefore = Get-CryoRealDataStamp

    $arguments = @('--dev-fixture-catalog', $fixtureDir, '--dev-installed-state', $installedState)
    Write-Step "Starting the copy in fixture mode with profile $profileRoot ..."
    $session = Start-CryoLauncher -ExePath (Join-Path $appCopy 'Launcher.App.exe') -Arguments $arguments -ProfileRoot $profileRoot
    Write-Step "Started PID $($session.ProcessId); window handle $($session.WindowHandle); isolated data folder present: $($session.DataDirectory)"

    # Navigate to the game overview.
    [void](Find-CryoElement -Session $session -AutomationId 'NavigationList' -TimeoutSeconds 30)
    $shortcutList = Find-CryoElement -Session $session -AutomationId 'GameShortcutList' -TimeoutSeconds 15
    $items = @($shortcutList.FindAll([System.Windows.Automation.TreeScope]::Children,
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                [System.Windows.Automation.ControlType]::ListItem))) | ForEach-Object { $_ })
    $labels = @($items | ForEach-Object { Get-CryoItemLabel -Item $_ })
    Write-Step ("GameShortcutList items: " + $(if ($labels.Count) { ($labels | ForEach-Object { "'$_'" }) -join ', ' } else { '(none)' }))
    $target = $null
    for ($i = 0; $i -lt $items.Count; $i++) { if ($labels[$i] -like "*$GameTitle*") { $target = $items[$i]; break } }
    if ($null -ne $target) {
        Select-CryoItem -Item $target
        Write-Step "Navigation: selected GameShortcutList item '$(Get-CryoItemLabel -Item $target)'."
    } else {
        Write-Step "GameShortcutList has no item for '$GameTitle'; using the LibraryGrid tile instead."
        $grid = Find-CryoElement -Session $session -AutomationId 'LibraryGrid' -TimeoutSeconds 15
        $tile = Find-CryoElement -Root $grid -Name $GameTitle -ControlType ([System.Windows.Automation.ControlType]::Button) -TimeoutSeconds 10
        Invoke-CryoElement -Element $tile
        Write-Step "Navigation: invoked LibraryGrid tile '$GameTitle'."
    }
    [void](Find-CryoElement -Session $session -AutomationId 'BackButton' -TimeoutSeconds 20)
    Start-Sleep -Seconds 2   # let background option and status loads settle before the dump

    $treePath = Join-Path $outDir 'uia-tree.txt'
    # @(): the returned array is unrolled; under StrictMode 2 a one-node result has no Count.
    $nodes = @(Get-CryoTree -Session $session -Path $treePath)
    Write-Step "UIA tree: $($nodes.Count) nodes -> $treePath"

    # Expected IDs. Required = must be present in fixture mode on this overview. Conditional = shown
    # only in a state the probe does not create; absence is reported, not failed. When present,
    # control type and patterns are always checked.
    $specs = @(
        @{ Id = 'NavigationList';                 Type = 'List';     Patterns = @('Selection'); Required = $true;  When = '' }
        @{ Id = 'GameShortcutList';               Type = 'List';     Patterns = @('Selection'); Required = $true;  When = '' }
        @{ Id = 'BackButton';                     Type = 'Button';   Patterns = @('Invoke');    Required = $true;  When = '' }
        @{ Id = 'LaunchButton';                   Type = 'Button';   Patterns = @('Invoke');    Required = $true;  When = '' }
        @{ Id = 'DevelopmentPreviewBar';          Type = $null;      Patterns = @();            Required = $true;  When = '' }
        @{ Id = 'InstalledModVerifyButton';       Type = 'Button';   Patterns = @('Invoke');    Required = $true;  When = '' }
        @{ Id = 'RunStatusBadge';                 Type = 'Text';     Patterns = @();            Required = $false; When = 'when launching is supported (game detected)' }
        @{ Id = 'LaunchArgumentsBox';             Type = 'Edit';     Patterns = @('Value');     Required = $false; When = 'when launching is supported (game detected)' }
        @{ Id = 'LaunchThroughSteamCheckBox';     Type = 'CheckBox'; Patterns = @('Toggle');    Required = $false; When = 'when launching is supported and the game is Steam-registered' }
        @{ Id = 'SaveLaunchOptionsButton';        Type = 'Button';   Patterns = @('Invoke');    Required = $false; When = 'when launching is supported (game detected)' }
        @{ Id = 'ModIntegrityPanel';              Type = $null;      Patterns = @();            Required = $false; When = 'after Verify files' }
        @{ Id = 'ModIntegrityProgress';           Type = 'Text';     Patterns = @();            Required = $false; When = 'while a verify or repair runs' }
        @{ Id = 'ModRepairButton';                Type = 'Button';   Patterns = @('Invoke');    Required = $false; When = 'after Verify files finds damage' }
        @{ Id = 'ModRepairConfirmButton';         Type = 'Button';   Patterns = @('Invoke');    Required = $false; When = 'after Repair is clicked' }
        @{ Id = 'InterruptedRepairNotice';        Type = 'Group';    Patterns = @();            Required = $false; When = 'when a repair note exists in the profile' }
        @{ Id = 'InterruptedRepairVerifyButton';  Type = 'Button';   Patterns = @('Invoke');    Required = $false; When = 'when a repair note exists in the profile' }
        @{ Id = 'InterruptedRepairDismissButton'; Type = 'Button';   Patterns = @('Invoke');    Required = $false; When = 'when a repair note exists in the profile' }
    )
    Write-Step 'AutomationId checks:'
    foreach ($spec in $specs) {
        $hits = @($nodes | Where-Object { $_.AutomationId -eq $spec.Id })
        if ($hits.Count -eq 0) {
            if ($spec.Required) {
                $failures.Add("$($spec.Id): missing (required in fixture mode)")
                Write-Host ("  FAIL    {0,-32} missing" -f $spec.Id)
            } else {
                Write-Host ("  ABSENT  {0,-32} (shown only {1})" -f $spec.Id, $spec.When)
            }
            continue
        }
        foreach ($node in $hits) {
            $problems = @()
            if ($spec.Type -and $node.ControlType -ne $spec.Type) { $problems += "type $($node.ControlType), expected $($spec.Type)" }
            foreach ($pattern in $spec.Patterns) { if ($node.Patterns -notcontains $pattern) { $problems += "no $pattern pattern" } }
            $detail = "type=$($node.ControlType) patterns=[$($node.Patterns -join ',')] enabled=$($node.IsEnabled) name='$($node.Name)'" +
                $(if ($node.HelpText) { " help='$($node.HelpText)'" } else { '' })
            if ($problems.Count) {
                $failures.Add("$($spec.Id): " + ($problems -join '; '))
                Write-Host ("  FAIL    {0,-32} {1} -- {2}" -f $spec.Id, $detail, ($problems -join '; '))
            } else {
                Write-Host ("  OK      {0,-32} {1}" -f $spec.Id, $detail)
            }
        }
    }

    $shot = Save-CryoScreenshot -Session $session -Path (Join-Path $outDir 'overview.png')
    Write-Step "Screenshot: $($shot.Path) ($($shot.Width) x $($shot.Height), $($shot.Method), window DPI $($shot.WindowDpi), frame $($shot.Frame))"

    $exitCode = if ($failures.Count) { 1 } else { 0 }
} catch {
    Write-Host "[probe] ERROR: $($_.Exception.Message)"
    $exitCode = 2
} finally {
    if ($null -ne $session) {
        try {
            $stop = Stop-CryoLauncher -Session $session
            Write-Step "Stopped PID $($stop.ProcessId) via $($stop.Method) (exit code $($stop.ExitCode))."
        } catch {
            Write-Host "[probe] ERROR stopping PID $($session.ProcessId): $($_.Exception.Message)"
            $exitCode = 2
        }
        try {
            $realAfter = Get-CryoRealDataStamp
            if ($realBefore.Exists -ne $realAfter.Exists -or $realBefore.Files -ne $realAfter.Files -or
                $realBefore.Bytes -ne $realAfter.Bytes -or $realBefore.NewestUtc -ne $realAfter.NewestUtc) {
                Write-Host "[probe] FAIL: the real launcher data folder changed during the run (before: $($realBefore.Files) files/$($realBefore.Bytes) B/$($realBefore.NewestUtc); after: $($realAfter.Files)/$($realAfter.Bytes)/$($realAfter.NewestUtc)). Another Cryostation instance may be running."
                $failures.Add('real data folder changed')
                if ($exitCode -eq 0) { $exitCode = 1 }
            } else {
                Write-Step "Real launcher data folder unchanged ($($realAfter.Files) files, $($realAfter.Bytes) bytes, exists=$($realAfter.Exists))."
            }
        } catch {
            Write-Host "[probe] ERROR checking the real data folder: $($_.Exception.Message)"
            $exitCode = 2
        }
    }
    if ($null -ne $appCopy -and -not $KeepAppCopy -and (Test-Path -LiteralPath $appCopy)) {
        Remove-Item -LiteralPath $appCopy -Recurse -Force
        Write-Step 'Removed the app copy (use -KeepAppCopy to keep it).'
    }
}
if ($failures.Count) { Write-Host "[probe] Failures: $($failures -join ' | ')" }
Write-Step "Result: exit $exitCode; run folder $runDir"
exit $exitCode
