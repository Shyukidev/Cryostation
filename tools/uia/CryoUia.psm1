#Requires -Version 5.1
<#
.SYNOPSIS
    Native UI Automation driver for Cryostation (Launcher.App) runtime checks.

.DESCRIPTION
    Starts the launcher as a child process with an isolated profile (USERPROFILE, LOCALAPPDATA and
    APPDATA point into a caller-supplied folder for the child only), finds elements by
    AutomationId, invokes, toggles, selects, reads text, dumps the UIA tree and takes DPI-aware
    screenshots. Every function fails with a clear error instead of guessing; nothing falls back
    silently to another method.

    Windows PowerShell 5.1 (.NET Framework UIAutomationClient). See README.md in this folder.
#>

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing

if (-not ('CryoUia.Native' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace CryoUia
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    public static class Native
    {
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hwnd);

        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);

        public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        public const uint PW_RENDERFULLCONTENT = 2;
        // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
        public static readonly IntPtr PerMonitorAwareV2 = new IntPtr(-4);
    }
}
'@
}

if (-not ('CryoUia.DialogNative' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace CryoUia
{
    // Win32 fallback for common-dialog controls that the managed UIA client exposes only as
    // plain panes (no Value/Invoke pattern): text by WM_SETTEXT/WM_GETTEXT, button by BM_CLICK.
    public static class DialogNative
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, string lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, StringBuilder lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string title);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        public const uint WM_SETTEXT = 0x000C;
        public const uint WM_GETTEXT = 0x000D;
        public const uint BM_CLICK = 0x00F5;

        public static string ClassOf(IntPtr hwnd) { var b = new StringBuilder(256); GetClassName(hwnd, b, b.Capacity); return b.ToString(); }
        public static string TextOf(IntPtr hwnd) { var b = new StringBuilder(1024); SendMessage(hwnd, WM_GETTEXT, (IntPtr)b.Capacity, b); return b.ToString(); }
        public static uint ProcessOf(IntPtr hwnd) { uint id; GetWindowThreadProcessId(hwnd, out id); return id; }

        // The Edit that receives the text: the handle itself, or the Edit inside a ComboBoxEx32/ComboBox.
        public static IntPtr FindEdit(IntPtr hwnd)
        {
            if (ClassOf(hwnd) == "Edit") return hwnd;
            var combo = FindWindowEx(hwnd, IntPtr.Zero, "ComboBox", null);
            var parent = combo != IntPtr.Zero ? combo : hwnd;
            return FindWindowEx(parent, IntPtr.Zero, "Edit", null);
        }
    }
}
'@
}

if (-not ('CryoUia.MonitorNative' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace CryoUia
{
    // Read-only: which monitor a window is on. Moves and activates nothing.
    public static class MonitorNative
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct MRECT { public int Left; public int Top; public int Right; public int Bottom; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct MONITORINFOEX
        {
            public int cbSize; public MRECT rcMonitor; public MRECT rcWork; public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
        }

        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        public static string DeviceOf(IntPtr hwnd)
        {
            var monitor = MonitorFromWindow(hwnd, 2); // MONITOR_DEFAULTTONEAREST
            var info = new MONITORINFOEX(); info.cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));
            return GetMonitorInfo(monitor, ref info) ? info.szDevice : null;
        }

        public static uint ForegroundProcessId()
        {
            uint id; GetWindowThreadProcessId(GetForegroundWindow(), out id); return id;
        }
    }
}
'@
}

$script:Uia = [System.Windows.Automation.AutomationElement]

function Assert-CryoFreeMemory {
    <# Throws unless at least MinimumGB of physical memory is free. Returns the free GB. #>
    [CmdletBinding()]
    param([double]$MinimumGB = 6)
    $os = Get-CimInstance -ClassName Win32_OperatingSystem
    $freeGb = [math]::Round(([double]$os.FreePhysicalMemory) / 1MB, 2)
    if ($freeGb -lt $MinimumGB) {
        throw "Free physical memory is $freeGb GB, below the required $MinimumGB GB. Close other work and retry."
    }
    return $freeGb
}

function ConvertTo-CryoArgumentString {
    <# Quotes arguments for a Windows command line (CommandLineToArgvW rules). #>
    [CmdletBinding()]
    param([string[]]$Arguments)
    if (-not $Arguments) { return '' }
    $parts = foreach ($argument in $Arguments) {
        if ($null -eq $argument) { throw 'Arguments must not contain $null.' }
        if ($argument.Length -gt 0 -and $argument -notmatch '[\s"]') { $argument; continue }
        $builder = New-Object System.Text.StringBuilder
        [void]$builder.Append('"')
        $backslashes = 0
        foreach ($ch in $argument.ToCharArray()) {
            if ($ch -eq '\') { $backslashes++; continue }
            if ($ch -eq '"') {
                [void]$builder.Append('\', 2 * $backslashes + 1)
            } elseif ($backslashes -gt 0) {
                [void]$builder.Append('\', $backslashes)
            }
            $backslashes = 0
            [void]$builder.Append($ch)
        }
        if ($backslashes -gt 0) { [void]$builder.Append('\', 2 * $backslashes) }
        [void]$builder.Append('"')
        $builder.ToString()
    }
    return ($parts -join ' ')
}

function Get-CryoRealDataStamp {
    <#
        Read-only fingerprint (file count, total size, newest write time) of the real
        %LOCALAPPDATA%\UniversalModLauncher of the current user, taken from this PowerShell
        process's own environment. Used to prove an isolated run wrote nothing there.
    #>
    [CmdletBinding()]
    param()
    $root = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'UniversalModLauncher'
    if (-not (Test-Path -LiteralPath $root -PathType Container)) {
        return [pscustomobject]@{ Path = $root; Exists = $false; Files = 0; Bytes = 0; NewestUtc = $null }
    }
    $files = @(Get-ChildItem -LiteralPath $root -Recurse -Force -File -ErrorAction Stop)
    $newest = $null
    $bytes = [long]0
    foreach ($file in $files) {
        $bytes += $file.Length
        if ($null -eq $newest -or $file.LastWriteTimeUtc -gt $newest) { $newest = $file.LastWriteTimeUtc }
    }
    return [pscustomobject]@{ Path = $root; Exists = $true; Files = $files.Count; Bytes = $bytes; NewestUtc = $newest }
}

function Assert-CryoIsolatedProfileRoot {
    param([Parameter(Mandatory)][string]$ProfileRoot)
    $full = [System.IO.Path]::GetFullPath($ProfileRoot).TrimEnd('\')
    $realProfile = [Environment]::GetFolderPath('UserProfile').TrimEnd('\')
    $realLocal = [Environment]::GetFolderPath('LocalApplicationData').TrimEnd('\')
    $realRoaming = [Environment]::GetFolderPath('ApplicationData').TrimEnd('\')
    $realData = Join-Path $realLocal 'UniversalModLauncher'
    foreach ($forbidden in @($realProfile, $realLocal, $realRoaming)) {
        if ($full -ieq $forbidden) { throw "ProfileRoot '$full' is a real profile folder; use a dedicated empty folder." }
    }
    if ($full.StartsWith($realData, [StringComparison]::OrdinalIgnoreCase)) {
        throw "ProfileRoot '$full' lies inside the real launcher data folder '$realData'."
    }
    if ($full -match '\\Steam(\\|$)' -or $full -imatch '^E:\\CryostationTestGames(\\|$)') {
        throw "ProfileRoot '$full' lies inside a Steam or test-game folder."
    }
    $marker = Join-Path $full '.cryo-uia-profile'
    if (Test-Path -LiteralPath $full) {
        $entries = @(Get-ChildItem -LiteralPath $full -Force)
        if ($entries.Count -gt 0 -and -not (Test-Path -LiteralPath $marker)) {
            throw "ProfileRoot '$full' is not empty and was not created by CryoUia (no .cryo-uia-profile marker)."
        }
    } else {
        New-Item -ItemType Directory -Path $full | Out-Null
    }
    if (-not (Test-Path -LiteralPath $marker)) {
        Set-Content -LiteralPath $marker -Value 'Isolated profile created by tools/uia/CryoUia.psm1' -Encoding UTF8
    }
    return $full
}

function Get-CryoTestMonitorOrigin {
    <#
    .SYNOPSIS
        Returns the top-left point (physical pixels) where the launcher window opens on the owner's
        test monitor (PHL 346B1C), from Move-GameWindowToMonitor.ps1 -Query. Throws when the monitor is
        not connected: the owner's rule is not to test on another screen.
    #>
    [CmdletBinding()]
    param(
        [int]$Margin = 24,
        # Right (default) keeps the launcher clear of game test windows, which tile from the left
        # (Move-GameWindowToMonitor.ps1 slots); Left puts it at the top-left corner.
        [ValidateSet('Right', 'Left')][string]$Placement = 'Right',
        # Room reserved for the window at the right edge, in physical pixels (1280 x 800 at up to
        # 125 % scaling plus the frame).
        [int]$ReservedWidth = 1700
    )
    $moveScript = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..\.claude\scripts\Move-GameWindowToMonitor.ps1'))
    if (-not (Test-Path -LiteralPath $moveScript)) { throw "Move-GameWindowToMonitor.ps1 not found at '$moveScript'." }
    $output = @(& powershell -NoProfile -ExecutionPolicy Bypass -File $moveScript -Query 2>&1 | ForEach-Object { "$_" })
    $exit = $LASTEXITCODE
    if ($exit -eq 1) { throw 'No allowed test screen (PHL 346B1C or an owner-approved fallback) is on the desktop; the launcher is not started on another screen.' }
    if ($exit -ne 0) { throw "Move-GameWindowToMonitor.ps1 -Query failed with exit $exit." }
    $match = [regex]::Match(($output -join ' '), 'work area (-?\d+),(-?\d+) (\d+)x(\d+)')
    if (-not $match.Success) { throw "Could not read the test monitor's work area from: $($output -join ' ')" }
    $device = [regex]::Match(($output -join ' '), '\\\\\.\\DISPLAY\d+').Value
    if (-not $device) { throw "Could not read the test monitor's device name from: $($output -join ' ')" }
    $left = [int]$match.Groups[1].Value; $top = [int]$match.Groups[2].Value; $width = [int]$match.Groups[3].Value
    $x = $left + $Margin
    if ($Placement -eq 'Right') { $x = [math]::Max($left + $Margin, $left + $width - $ReservedWidth - $Margin) }
    return [pscustomobject]@{
        X = $x; Y = $top + $Margin
        Device = $device; MoveScript = $moveScript
    }
}

function Start-CryoLauncher {
    <#
    .SYNOPSIS
        Starts Launcher.App with an isolated profile and returns a session object.
    .DESCRIPTION
        The window opens directly on the owner's test monitor (PHL 346B1C) and without activation
        (--test-window-position), so the run never takes focus, keyboard or mouse from the program the
        owner is using; this driver only uses UI Automation patterns and window messages, never the
        cursor or SendInput. Refuses to start when the test monitor is not connected.
    .OUTPUTS
        [pscustomobject] with Process, ProcessId, StartTime, WindowHandle, Root (AutomationElement),
        ProfileRoot, LocalAppData, DataDirectory, ExePath.
    #>
    [CmdletBinding(DefaultParameterSetName = 'Isolated')]
    param(
        [Parameter(Mandatory)][string]$ExePath,
        [string[]]$Arguments = @(),
        [Parameter(Mandatory, ParameterSetName = 'Isolated')][string]$ProfileRoot,
        # Explicit opt-in: run in the current user's real profile (%LOCALAPPDATA%\UniversalModLauncher),
        # as the queued runtime checks in .claude\autodev\STATE.md describe. The caller must back up
        # that folder first. Refused while any other Launcher.App runs (it would share the data folder).
        [Parameter(Mandatory, ParameterSetName = 'RealProfile')][switch]$UseRealProfile,
        [int]$WindowTimeoutSeconds = 60,
        [int]$DataDirectoryTimeoutSeconds = 30,
        [ValidateSet('Right', 'Left')][string]$Placement = 'Right'
    )
    $exe = (Resolve-Path -LiteralPath $ExePath -ErrorAction Stop).ProviderPath
    if ([System.IO.Path]::GetFileName($exe) -ne 'Launcher.App.exe') {
        throw "ExePath must point to Launcher.App.exe, got '$exe'."
    }
    if (@($Arguments | Where-Object { $_ -ieq '--test-window-position' }).Count -gt 0) {
        throw 'Do not pass --test-window-position; Start-CryoLauncher sets it for the test monitor.'
    }
    $origin = Get-CryoTestMonitorOrigin -Placement $Placement
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = $exe
    $info.Arguments = ConvertTo-CryoArgumentString -Arguments (@($Arguments) + @('--test-window-position', "$($origin.X),$($origin.Y)"))
    $info.WorkingDirectory = [System.IO.Path]::GetDirectoryName($exe)
    $info.UseShellExecute = $false
    if ($UseRealProfile) {
        $others = @(Get-Process -Name 'Launcher.App' -ErrorAction SilentlyContinue)
        if ($others.Count -gt 0) {
            throw "Another Launcher.App is running (PID $(($others | ForEach-Object { $_.Id }) -join ', ')); it would share the real data folder. Close it first."
        }
        $profileFull = [Environment]::GetFolderPath('UserProfile').TrimEnd('\')
        $local = [Environment]::GetFolderPath('LocalApplicationData').TrimEnd('\')
        # The child inherits this process's real USERPROFILE/LOCALAPPDATA/APPDATA/TEMP unchanged.
    } else {
        $profileFull = Assert-CryoIsolatedProfileRoot -ProfileRoot $ProfileRoot
        $local = Join-Path $profileFull 'AppData\Local'
        $roaming = Join-Path $profileFull 'AppData\Roaming'
        $temp = Join-Path $local 'Temp'
        # Desktop/Documents/Downloads: the common file dialog navigates to the profile's Desktop first and
        # is disabled by a modal "Location is not available" box when it is missing (q65, 2026-12-07).
        $knownFolders = @('Desktop', 'Documents', 'Downloads') | ForEach-Object { Join-Path $profileFull $_ }
        foreach ($dir in @($local, $roaming, $temp) + $knownFolders) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
        # Child-only environment: the known-folder lookup expands %USERPROFILE%, so USERPROFILE and
        # LOCALAPPDATA must both move (PROJECT_STATE.md: LOCALAPPDATA alone resolved the real profile).
        $info.EnvironmentVariables['USERPROFILE'] = $profileFull
        $info.EnvironmentVariables['LOCALAPPDATA'] = $local
        $info.EnvironmentVariables['APPDATA'] = $roaming
        $info.EnvironmentVariables['TEMP'] = $temp
        $info.EnvironmentVariables['TMP'] = $temp
    }
    $info.EnvironmentVariables['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $info.EnvironmentVariables['AVALONIA_TELEMETRY_OPTOUT'] = '1'

    $process = [System.Diagnostics.Process]::Start($info)
    if ($null -eq $process) { throw "Process.Start returned no process for '$exe'." }
    $startTime = $process.StartTime
    $session = [pscustomobject]@{
        Process = $process; ProcessId = $process.Id; StartTime = $startTime
        WindowHandle = [IntPtr]::Zero; Root = $null
        ProfileRoot = $profileFull; LocalAppData = $local
        DataDirectory = (Join-Path $local 'UniversalModLauncher'); ExePath = $exe
        UsesRealProfile = [bool]$UseRealProfile
    }
    try {
        $deadline = [DateTime]::UtcNow.AddSeconds($WindowTimeoutSeconds)
        while ($true) {
            if ($process.HasExited) { throw "Launcher exited with code $($process.ExitCode) before showing a window." }
            $process.Refresh()
            if ($process.MainWindowHandle -ne [IntPtr]::Zero) { break }
            if ([DateTime]::UtcNow -gt $deadline) { throw "No main window within $WindowTimeoutSeconds s (PID $($process.Id))." }
            Start-Sleep -Milliseconds 250
        }
        $session.WindowHandle = $process.MainWindowHandle
        # Confirm the placement read-only (nothing is moved or activated).
        $onDevice = [CryoUia.MonitorNative]::DeviceOf($process.MainWindowHandle)
        if ($onDevice -ne $origin.Device) {
            throw "The launcher window opened on '$onDevice', not on the test monitor '$($origin.Device)'."
        }
        $session | Add-Member -NotePropertyName MonitorDevice -NotePropertyValue $onDevice
        $session.Root = $script:Uia::FromHandle($session.WindowHandle)
        if ($session.Root.Current.ProcessId -ne $process.Id) {
            throw "UIA root belongs to PID $($session.Root.Current.ProcessId), not the started PID $($process.Id)."
        }
        # Positive isolation proof: the app must create its data folder inside the isolated profile.
        $deadline = [DateTime]::UtcNow.AddSeconds($DataDirectoryTimeoutSeconds)
        while (-not (Test-Path -LiteralPath $session.DataDirectory -PathType Container)) {
            if ([DateTime]::UtcNow -gt $deadline) {
                throw "The launcher did not create '$($session.DataDirectory)' within $DataDirectoryTimeoutSeconds s; isolation is unproven, so the run is stopped."
            }
            Start-Sleep -Milliseconds 250
        }
    } catch {
        $message = $_.Exception.Message
        try { Stop-CryoLauncher -Session $session | Out-Null } catch { $message += " (stop also failed: $($_.Exception.Message))" }
        throw "Start-CryoLauncher failed: $message"
    }
    return $session
}

function Connect-CryoLauncher {
    <#
    .SYNOPSIS
        Rebuilds a session for a Launcher.App this module started earlier (for step-by-step runs
        across PowerShell processes). The PID must still be Launcher.App, run ExpectedExePath and,
        when given, have the recorded start time. Stop-CryoLauncher then works as usual.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][int]$ProcessId,
        [Parameter(Mandatory)][string]$ExpectedExePath,
        [Nullable[DateTime]]$ExpectedStartTime,
        [string]$DataDirectory
    )
    $process = Get-Process -Id $ProcessId -ErrorAction Stop
    if ($process.ProcessName -ne 'Launcher.App') { throw "PID $ProcessId is '$($process.ProcessName)', not Launcher.App." }
    $expected = [System.IO.Path]::GetFullPath($ExpectedExePath)
    if (-not $process.Path -or -not ($process.Path -ieq $expected)) { throw "PID $ProcessId runs '$($process.Path)', not '$expected'." }
    if ($null -ne $ExpectedStartTime -and $process.StartTime -ne $ExpectedStartTime) {
        throw "PID $ProcessId started at $($process.StartTime), not at the recorded $ExpectedStartTime."
    }
    if ($process.MainWindowHandle -eq [IntPtr]::Zero) { throw "PID $ProcessId has no main window." }
    $root = $script:Uia::FromHandle($process.MainWindowHandle)
    if ($root.Current.ProcessId -ne $ProcessId) { throw "UIA root belongs to PID $($root.Current.ProcessId)." }
    return [pscustomobject]@{
        Process = $process; ProcessId = $process.Id; StartTime = $process.StartTime
        WindowHandle = $process.MainWindowHandle; Root = $root
        ProfileRoot = $null; LocalAppData = $null; DataDirectory = $DataDirectory; ExePath = $expected
        UsesRealProfile = $null
    }
}

function Select-CryoFolderInPicker {
    <#
    .SYNOPSIS
        Completes the native Windows folder picker that the session's window opened: types the
        folder into its "Folder" box and presses its "Select Folder" button (both found by UIA).
    .DESCRIPTION
        The dialog must belong to the session's PID and, when -Title is given, carry that exact
        title. Throws when the dialog, the box or the button cannot be found; it never clicks by
        coordinates. Returns after the dialog has closed.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]$Session,
        [Parameter(Mandatory)][string]$FolderPath,
        [string]$Title,
        [double]$TimeoutSeconds = 15
    )
    if (-not (Test-Path -LiteralPath $FolderPath -PathType Container)) { throw "Folder '$FolderPath' does not exist." }
    $condition = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition($script:Uia::ControlTypeProperty, [System.Windows.Automation.ControlType]::Window)),
        (New-Object System.Windows.Automation.PropertyCondition($script:Uia::ProcessIdProperty, $Session.ProcessId)))
    $dialog = $null
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ($null -eq $dialog) {
        $candidates = @($Session.Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) | ForEach-Object { $_ }) +
            @($script:Uia::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $condition) | ForEach-Object { $_ })
        foreach ($candidate in $candidates) {
            if ($candidate.Current.ClassName -ne '#32770') { continue }
            if ($Title -and $candidate.Current.Name -ne $Title) { continue }
            $dialog = $candidate; break
        }
        if ($null -ne $dialog) { break }
        if ([DateTime]::UtcNow -gt $deadline) { throw "No folder picker (#32770) of PID $($Session.ProcessId)$(if ($Title) { " titled '$Title'" }) within $TimeoutSeconds s." }
        Start-Sleep -Milliseconds 250
    }
    # The "Folder:" box of the common item dialog is control ID 1152 and "Select Folder" is ID 1
    # (IDOK), both direct children of the dialog. The managed UIA client may expose them as plain
    # panes without patterns; then the Win32 handle is used (same PID checked).
    $idCondition = { param($id) New-Object System.Windows.Automation.PropertyCondition($script:Uia::AutomationIdProperty, $id) }
    $box = $dialog.FindFirst([System.Windows.Automation.TreeScope]::Children, (& $idCondition '1152'))
    if ($null -eq $box) { throw 'The folder picker has no child with AutomationId 1152 (Folder box).' }
    $button = $dialog.FindFirst([System.Windows.Automation.TreeScope]::Children, (& $idCondition '1'))
    if ($null -eq $button) { throw 'The folder picker has no child with AutomationId 1 (Select Folder).' }
    $object = $null
    if ($box.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$object)) {
        Set-CryoValue -Element $box -Value $FolderPath
    } else {
        $handle = [IntPtr]$box.Current.NativeWindowHandle
        if ($handle -eq [IntPtr]::Zero) { throw 'The Folder box has neither a Value pattern nor a window handle.' }
        if ([CryoUia.DialogNative]::ProcessOf($handle) -ne $Session.ProcessId) { throw 'The Folder box window belongs to another process.' }
        $edit = [CryoUia.DialogNative]::FindEdit($handle)
        if ($edit -eq [IntPtr]::Zero) { throw "No Edit window in the Folder box (class $([CryoUia.DialogNative]::ClassOf($handle)))." }
        [void][CryoUia.DialogNative]::SendMessage($edit, [CryoUia.DialogNative]::WM_SETTEXT, [IntPtr]::Zero, $FolderPath)
        $read = [CryoUia.DialogNative]::TextOf($edit)
        if ($read -ne $FolderPath) { throw "The Folder box reads '$read' after WM_SETTEXT." }
    }
    $buttonName = $button.Current.Name
    if ($buttonName -ne 'Select Folder') { throw "The picker's button 1 is named '$buttonName', expected 'Select Folder'." }
    $dialogName = $dialog.Current.Name
    $object = $null
    if ($button.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$object)) {
        Invoke-CryoElement -Element $button
    } else {
        $handle = [IntPtr]$button.Current.NativeWindowHandle
        if ($handle -eq [IntPtr]::Zero) { throw 'Select Folder has neither an Invoke pattern nor a window handle.' }
        if ([CryoUia.DialogNative]::ProcessOf($handle) -ne $Session.ProcessId) { throw 'Select Folder belongs to another process.' }
        if (-not [CryoUia.DialogNative]::PostMessage($handle, [CryoUia.DialogNative]::BM_CLICK, [IntPtr]::Zero, [IntPtr]::Zero)) { throw 'PostMessage(BM_CLICK) failed.' }
    }
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ($true) {
        $open = $false
        try { $open = -not $dialog.Current.IsOffscreen -and $null -ne $dialog.Current.ClassName } catch { $open = $false }
        if (-not $open) { break }
        if ([DateTime]::UtcNow -gt $deadline) { throw "The folder picker '$dialogName' did not close after Select Folder." }
        Start-Sleep -Milliseconds 200
    }
    return [pscustomobject]@{ DialogTitle = $dialogName; FolderPath = $FolderPath }
}

if (-not ('CryoUia.DialogTree' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace CryoUia
{
    public static class DialogTree
    {
        [DllImport("user32.dll")] public static extern bool IsChild(IntPtr parent, IntPtr child);
    }
}
'@
}

function Select-CryoFileInPicker {
    <#
    .SYNOPSIS
        Completes or cancels the native common file dialog (Open) that the session's window opened.
    .DESCRIPTION
        The managed UIA client exposes the dialog's file-name box (ID 1148), Open (ID 1) and Cancel (ID 2)
        only as panes without patterns, so, like Select-CryoFolderInPicker, it uses window messages:
        WM_SETTEXT on the Edit inside the file-name box (read back), then BM_CLICK on Open, or on Cancel
        with -Cancel. Every target window must belong to the session's PID and be a child of the dialog
        (#32770, exact -Title). No keystrokes, no WM_CHAR, no cursor, no focus change. Returns after the
        dialog has closed.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]$Session,
        [Parameter(Mandatory)][string]$Title,
        [AllowEmptyString()][string]$FileName = '',
        [switch]$Cancel,
        [double]$TimeoutSeconds = 15
    )
    if (-not $Cancel -and -not $FileName) { throw 'Give -FileName, or -Cancel.' }
    $condition = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition($script:Uia::ControlTypeProperty, [System.Windows.Automation.ControlType]::Window)),
        (New-Object System.Windows.Automation.PropertyCondition($script:Uia::ProcessIdProperty, $Session.ProcessId)))
    $dialog = $null
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ($null -eq $dialog) {
        $candidates = @($Session.Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) | ForEach-Object { $_ }) +
            @($script:Uia::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $condition) | ForEach-Object { $_ })
        foreach ($candidate in $candidates) {
            if ($candidate.Current.ClassName -eq '#32770' -and $candidate.Current.Name -eq $Title) { $dialog = $candidate; break }
        }
        if ($null -ne $dialog) { break }
        if ([DateTime]::UtcNow -gt $deadline) { throw "No file dialog (#32770) of PID $($Session.ProcessId) titled '$Title' within $TimeoutSeconds s." }
        Start-Sleep -Milliseconds 250
    }
    $dialogHandle = [IntPtr]$dialog.Current.NativeWindowHandle
    if ($dialogHandle -eq [IntPtr]::Zero) { throw 'The file dialog has no window handle.' }
    if ([CryoUia.DialogNative]::ProcessOf($dialogHandle) -ne $Session.ProcessId) { throw 'The file dialog belongs to another process.' }
    if (-not $dialog.Current.IsEnabled) { throw "The file dialog '$Title' is disabled (a modal box is open on top of it)." }
    $assertOwn = {
        param([IntPtr]$Handle, [string]$What)
        if ($Handle -eq [IntPtr]::Zero) { throw "$What has no window handle." }
        if ([CryoUia.DialogNative]::ProcessOf($Handle) -ne $Session.ProcessId) { throw "$What belongs to another process." }
        if (-not [CryoUia.DialogTree]::IsChild($dialogHandle, $Handle)) { throw "$What is not a child window of the file dialog." }
    }
    $idCondition = { param($id) New-Object System.Windows.Automation.PropertyCondition($script:Uia::AutomationIdProperty, $id) }
    if ($FileName) {
        $box = $dialog.FindFirst([System.Windows.Automation.TreeScope]::Children, (& $idCondition '1148'))
        if ($null -eq $box) { throw 'The file dialog has no child with AutomationId 1148 (File name box).' }
        $boxHandle = [IntPtr]$box.Current.NativeWindowHandle
        & $assertOwn $boxHandle 'The File name box'
        $edit = [CryoUia.DialogNative]::FindEdit($boxHandle)
        if ($edit -eq [IntPtr]::Zero) { $inner = [CryoUia.DialogNative]::FindWindowEx($boxHandle, [IntPtr]::Zero, 'ComboBox', $null); if ($inner -ne [IntPtr]::Zero) { $edit = [CryoUia.DialogNative]::FindEdit($inner) } }
        & $assertOwn $edit 'The File name Edit'
        if ([CryoUia.DialogNative]::ClassOf($edit) -ne 'Edit') { throw "The File name window is class '$([CryoUia.DialogNative]::ClassOf($edit))', not Edit." }
        [void][CryoUia.DialogNative]::SendMessage($edit, [CryoUia.DialogNative]::WM_SETTEXT, [IntPtr]::Zero, $FileName)
        $read = [CryoUia.DialogNative]::TextOf($edit)
        if ($read -ne $FileName) { throw "The File name box reads '$read' after WM_SETTEXT." }
    }
    $buttonId = if ($Cancel) { '2' } else { '1' }
    $expectedName = if ($Cancel) { 'Cancel' } else { 'Open' }
    $button = $dialog.FindFirst([System.Windows.Automation.TreeScope]::Children, (& $idCondition $buttonId))
    if ($null -eq $button) { throw "The file dialog has no child with AutomationId $buttonId ($expectedName)." }
    $buttonName = $button.Current.Name
    if ($buttonName -ne $expectedName) { throw "The file dialog's button $buttonId is named '$buttonName', expected '$expectedName'." }
    $buttonHandle = [IntPtr]$button.Current.NativeWindowHandle
    & $assertOwn $buttonHandle "The $expectedName button"
    if (-not [CryoUia.DialogNative]::PostMessage($buttonHandle, [CryoUia.DialogNative]::BM_CLICK, [IntPtr]::Zero, [IntPtr]::Zero)) { throw 'PostMessage(BM_CLICK) failed.' }
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ($true) {
        $open = $false
        try { $open = -not $dialog.Current.IsOffscreen -and $null -ne $dialog.Current.ClassName } catch { $open = $false }
        if (-not $open) { break }
        if ([DateTime]::UtcNow -gt $deadline) { throw "The file dialog '$Title' did not close after $expectedName (it may show its own message)." }
        Start-Sleep -Milliseconds 200
    }
    return [pscustomobject]@{ DialogTitle = $Title; FileName = $FileName; Cancelled = [bool]$Cancel }
}

function Stop-CryoLauncher {
    <# Closes only the process this module started (PID and start time must match). #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]$Session,
        [int]$CloseTimeoutSeconds = 10,
        # Ends the process at once without CloseMainWindow (the interrupted-repair check needs a hard stop).
        [switch]$Immediate
    )
    $process = $Session.Process
    if ($null -eq $process) { throw 'Session has no process.' }
    if ($process.HasExited) {
        return [pscustomobject]@{ ProcessId = $Session.ProcessId; Method = 'AlreadyExited'; ExitCode = $process.ExitCode }
    }
    $current = Get-Process -Id $Session.ProcessId -ErrorAction Stop
    if ($current.StartTime -ne $Session.StartTime -or $current.ProcessName -ne 'Launcher.App') {
        throw "PID $($Session.ProcessId) is no longer the launcher this session started; refusing to stop it."
    }
    if ($Immediate) {
        $process.Kill()
        if (-not $process.WaitForExit(10000)) { throw "PID $($Session.ProcessId) did not exit after Kill." }
        return [pscustomobject]@{ ProcessId = $Session.ProcessId; Method = 'ImmediateKill'; ExitCode = $process.ExitCode }
    }
    $method = 'CloseMainWindow'
    [void]$process.CloseMainWindow()
    if (-not $process.WaitForExit($CloseTimeoutSeconds * 1000)) {
        $method = 'Kill'
        $process.Kill()
        if (-not $process.WaitForExit(10000)) { throw "PID $($Session.ProcessId) did not exit after Kill." }
    }
    return [pscustomobject]@{ ProcessId = $Session.ProcessId; Method = $method; ExitCode = $process.ExitCode }
}

function Get-CryoRoot {
    param($Session, $Root)
    if ($null -ne $Root) { return $Root }
    if ($null -ne $Session -and $null -ne $Session.Root) { return $Session.Root }
    throw 'Pass -Session (from Start-CryoLauncher) or -Root (an AutomationElement).'
}

function Find-CryoElement {
    <#
    .SYNOPSIS
        Finds descendant elements by AutomationId (and optional Name / ControlType), polling until
        found or the timeout passes. Throws when nothing is found unless -AllowMissing is given,
        in which case it returns $null (or an empty array with -All).
    #>
    [CmdletBinding()]
    param(
        $Session,
        [System.Windows.Automation.AutomationElement]$Root,
        [string]$AutomationId,
        [string]$Name,
        [System.Windows.Automation.ControlType]$ControlType,
        [double]$TimeoutSeconds = 10,
        [switch]$All,
        [switch]$AllowMissing,
        [ValidateSet('Descendants', 'Children')][string]$Scope = 'Descendants'
    )
    $searchRoot = Get-CryoRoot -Session $Session -Root $Root
    $conditions = New-Object System.Collections.Generic.List[System.Windows.Automation.Condition]
    if ($AutomationId) { $conditions.Add((New-Object System.Windows.Automation.PropertyCondition($script:Uia::AutomationIdProperty, $AutomationId))) }
    if ($PSBoundParameters.ContainsKey('Name')) { $conditions.Add((New-Object System.Windows.Automation.PropertyCondition($script:Uia::NameProperty, $Name))) }
    if ($ControlType) { $conditions.Add((New-Object System.Windows.Automation.PropertyCondition($script:Uia::ControlTypeProperty, $ControlType))) }
    if ($conditions.Count -eq 0) { throw 'Give at least one of -AutomationId, -Name or -ControlType.' }
    $condition = if ($conditions.Count -eq 1) { $conditions[0] } else { New-Object System.Windows.Automation.AndCondition(, $conditions.ToArray()) }
    $treeScope = [System.Windows.Automation.TreeScope]::$Scope
    $describe = "AutomationId='$AutomationId'" + $(if ($PSBoundParameters.ContainsKey('Name')) { " Name='$Name'" } else { '' }) +
        $(if ($ControlType) { " ControlType=$($ControlType.ProgrammaticName)" } else { '' })

    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    $lastError = $null
    while ($true) {
        try {
            if ($All) {
                $found = $searchRoot.FindAll($treeScope, $condition)
                if ($found.Count -gt 0) { return @($found | ForEach-Object { $_ }) }
            } else {
                $found = $searchRoot.FindFirst($treeScope, $condition)
                if ($null -ne $found) { return $found }
            }
        } catch {
            # The tree changes during page transitions (E_FAIL, vanished element): poll again.
            # PowerShell wraps .NET exceptions in MethodInvocationException, so look at the inner one.
            $inner = $_.Exception
            while ($inner -is [System.Management.Automation.MethodInvocationException] -and $null -ne $inner.InnerException) { $inner = $inner.InnerException }
            if (-not ($inner -is [System.Runtime.InteropServices.COMException] -or $inner -is [System.Windows.Automation.ElementNotAvailableException])) { throw }
            $lastError = $inner.Message
        }
        if ([DateTime]::UtcNow -gt $deadline) {
            if ($null -ne $lastError -and -not $AllowMissing) { throw "UIA search failed within $TimeoutSeconds s: $describe ($lastError)." }
            break
        }
        Start-Sleep -Milliseconds 250
    }
    if ($AllowMissing) { if ($All) { return @() } else { return $null } }
    throw "UIA element not found within $TimeoutSeconds s: $describe."
}

function Get-CryoPatternNames {
    <# Short names of the patterns an element supports, e.g. Invoke, Toggle, Value. #>
    param([Parameter(Mandatory)][System.Windows.Automation.AutomationElement]$Element)
    return @($Element.GetSupportedPatterns() | ForEach-Object {
            ($_.ProgrammaticName -replace 'PatternIdentifiers\.Pattern$', '') -replace 'Identifiers\.Pattern$', ''
        } | Sort-Object)
}

function Get-CryoPattern {
    param(
        [Parameter(Mandatory)][System.Windows.Automation.AutomationElement]$Element,
        [Parameter(Mandatory)][System.Windows.Automation.AutomationPattern]$Pattern,
        [Parameter(Mandatory)][string]$What
    )
    $object = $null
    if (-not $Element.TryGetCurrentPattern($Pattern, [ref]$object)) {
        $c = $Element.Current
        throw "Element '$($c.AutomationId)' ('$($c.Name)', $($c.ControlType.ProgrammaticName)) does not support $What. Supported: $((Get-CryoPatternNames $Element) -join ', ')."
    }
    return $object
}

function Assert-CryoEnabled {
    param([Parameter(Mandatory)][System.Windows.Automation.AutomationElement]$Element, [string]$Action)
    $c = $Element.Current
    if (-not $c.IsEnabled) {
        throw "Cannot $Action '$($c.AutomationId)' ('$($c.Name)'): it is disabled. HelpText: '$($c.HelpText)'."
    }
}

function Invoke-CryoElement {
    <# Invokes a button-like element through InvokePattern. Throws if disabled (includes HelpText). #>
    [CmdletBinding()]
    param([Parameter(Mandatory, ValueFromPipeline)][System.Windows.Automation.AutomationElement]$Element)
    process {
        Assert-CryoEnabled -Element $Element -Action 'invoke'
        $pattern = Get-CryoPattern -Element $Element -Pattern ([System.Windows.Automation.InvokePattern]::Pattern) -What 'InvokePattern'
        $pattern.Invoke()
    }
}

function Set-CryoToggle {
    <# Sets a check box to On or Off through TogglePattern and verifies the new state. #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][System.Windows.Automation.AutomationElement]$Element,
        [Parameter(Mandatory)][ValidateSet('On', 'Off')][string]$State,
        [double]$TimeoutSeconds = 3
    )
    $pattern = Get-CryoPattern -Element $Element -Pattern ([System.Windows.Automation.TogglePattern]::Pattern) -What 'TogglePattern'
    $wanted = [System.Windows.Automation.ToggleState]::$State
    if ($pattern.Current.ToggleState -eq $wanted) { return $wanted }
    Assert-CryoEnabled -Element $Element -Action 'toggle'
    $attempts = 0
    while ($pattern.Current.ToggleState -ne $wanted) {
        if ($attempts -ge 3) { throw "Toggle of '$($Element.Current.AutomationId)' did not reach $State after 3 toggles (now $($pattern.Current.ToggleState))." }
        $pattern.Toggle()
        $attempts++
        $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
        while ($pattern.Current.ToggleState -ne $wanted -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
    }
    return $pattern.Current.ToggleState
}

function Set-CryoValue {
    <# Sets the text of an editable element through ValuePattern and verifies it. #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][System.Windows.Automation.AutomationElement]$Element,
        [Parameter(Mandatory)][AllowEmptyString()][string]$Value
    )
    Assert-CryoEnabled -Element $Element -Action 'set the value of'
    $pattern = Get-CryoPattern -Element $Element -Pattern ([System.Windows.Automation.ValuePattern]::Pattern) -What 'ValuePattern'
    if ($pattern.Current.IsReadOnly) { throw "'$($Element.Current.AutomationId)' is read-only." }
    $pattern.SetValue($Value)
    if ($pattern.Current.Value -ne $Value) {
        throw "'$($Element.Current.AutomationId)' reads '$($pattern.Current.Value)' after SetValue('$Value')."
    }
}

function Get-CryoText {
    <# Name, HelpText, ItemStatus, enabled state and (when supported) Value / RangeValue / ToggleState. #>
    [CmdletBinding()]
    param([Parameter(Mandatory, ValueFromPipeline)][System.Windows.Automation.AutomationElement]$Element)
    process {
        $c = $Element.Current
        $value = $null; $range = $null; $toggle = $null; $object = $null
        if ($Element.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$object)) { $value = $object.Current.Value }
        $object = $null
        if ($Element.TryGetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern, [ref]$object)) { $range = $object.Current.Value }
        $object = $null
        if ($Element.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$object)) { $toggle = [string]$object.Current.ToggleState }
        [pscustomobject]@{
            AutomationId = $c.AutomationId; ControlType = $c.ControlType.ProgrammaticName -replace '^ControlType\.', ''
            Name = $c.Name; HelpText = $c.HelpText; ItemStatus = $c.ItemStatus
            Value = $value; RangeValue = $range; ToggleState = $toggle
            IsEnabled = $c.IsEnabled; IsOffscreen = $c.IsOffscreen
        }
    }
}

function Select-CryoItem {
    <# Scrolls a list item into view (if ScrollItemPattern exists) and selects it; verifies IsSelected. #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][System.Windows.Automation.AutomationElement]$Item)
    Assert-CryoEnabled -Element $Item -Action 'select'
    $scroll = $null
    if ($Item.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref]$scroll)) { $scroll.ScrollIntoView() }
    $selection = Get-CryoPattern -Element $Item -Pattern ([System.Windows.Automation.SelectionItemPattern]::Pattern) -What 'SelectionItemPattern'
    $selection.Select()
    $deadline = [DateTime]::UtcNow.AddSeconds(3)
    while (-not $selection.Current.IsSelected) {
        if ([DateTime]::UtcNow -gt $deadline) { throw "Item '$($Item.Current.Name)' is not selected after Select()." }
        Start-Sleep -Milliseconds 100
    }
}

function Get-CryoItemLabel {
    <#
        The visible label of a list item: the first non-empty Text descendant's Name, else the
        item's own Name. Visible text comes first because Avalonia ListBoxItems without an explicit
        AutomationProperties.Name expose the view model's ToString() (a type name) as their Name.
    #>
    param([Parameter(Mandatory)][System.Windows.Automation.AutomationElement]$Item)
    $texts = $Item.FindAll([System.Windows.Automation.TreeScope]::Descendants,
        (New-Object System.Windows.Automation.PropertyCondition($script:Uia::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)))
    foreach ($t in $texts) { if ($t.Current.Name) { return $t.Current.Name } }
    return $Item.Current.Name
}

function Get-CryoTree {
    <#
    .SYNOPSIS
        Walks the control view under Root, writes an indented dump to Path (UTF-8) and returns one
        object per node (Depth, AutomationId, ControlType, Name, HelpText, IsEnabled, IsOffscreen, Patterns).
    #>
    [CmdletBinding()]
    param(
        $Session,
        [System.Windows.Automation.AutomationElement]$Root,
        [Parameter(Mandatory)][string]$Path,
        [int]$MaxDepth = 60,
        [int]$MaxNodes = 10000
    )
    $start = Get-CryoRoot -Session $Session -Root $Root
    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    $nodes = New-Object System.Collections.Generic.List[object]
    $lines = New-Object System.Collections.Generic.List[string]
    $stack = New-Object System.Collections.Generic.Stack[object]
    $stack.Push(@($start, 0))
    while ($stack.Count -gt 0) {
        if ($nodes.Count -ge $MaxNodes) { throw "UIA tree has more than $MaxNodes nodes; raise -MaxNodes." }
        $entry = $stack.Pop(); $element = $entry[0]; $depth = $entry[1]
        $c = $element.Current
        $patterns = Get-CryoPatternNames -Element $element
        $node = [pscustomobject]@{
            Depth = $depth; AutomationId = $c.AutomationId
            ControlType = $c.ControlType.ProgrammaticName -replace '^ControlType\.', ''
            Name = $c.Name; HelpText = $c.HelpText; IsEnabled = $c.IsEnabled; IsOffscreen = $c.IsOffscreen
            Patterns = $patterns; Element = $element
        }
        $nodes.Add($node)
        $name = if ($c.Name.Length -gt 140) { $c.Name.Substring(0, 140) + '...' } else { $c.Name }
        $help = if ($c.HelpText) { " help='" + $(if ($c.HelpText.Length -gt 100) { $c.HelpText.Substring(0, 100) + '...' } else { $c.HelpText }) + "'" } else { '' }
        $lines.Add(('{0}{1} id=''{2}'' name=''{3}''{4} enabled={5} offscreen={6} patterns=[{7}]' -f
                ('  ' * $depth), $node.ControlType, $c.AutomationId, ($name -replace '\r?\n', ' '), ($help -replace '\r?\n', ' '),
                $c.IsEnabled, $c.IsOffscreen, ($patterns -join ',')))
        if ($depth -ge $MaxDepth) { continue }
        $children = New-Object System.Collections.Generic.List[object]
        $child = $walker.GetFirstChild($element)
        while ($null -ne $child) { $children.Add($child); $child = $walker.GetNextSibling($child) }
        for ($i = $children.Count - 1; $i -ge 0; $i--) { $stack.Push(@($children[$i], ($depth + 1))) }
    }
    $directory = [System.IO.Path]::GetDirectoryName([System.IO.Path]::GetFullPath($Path))
    if (-not (Test-Path -LiteralPath $directory)) { New-Item -ItemType Directory -Force -Path $directory | Out-Null }
    [System.IO.File]::WriteAllLines([System.IO.Path]::GetFullPath($Path), $lines, (New-Object System.Text.UTF8Encoding($false)))
    return $nodes.ToArray()
}

function Save-CryoScreenshot {
    <#
    .SYNOPSIS
        Saves a PNG of the launcher window (or of one element) at physical pixel resolution.
    .DESCRIPTION
        Runs with a per-monitor-v2 DPI thread context, so window rectangles are physical pixels.
        Method PrintWindow (default) asks the window to render itself (PW_RENDERFULLCONTENT) and
        works when the window is covered; Method Screen copies the screen area, so the window must
        be visible and on top. The image is cropped to the DWM frame (no invisible resize border).
        With -Element the window capture is cropped to the element's UIA bounding rectangle,
        scaled by window-pixels / window-UIA-width, so the crop is right at any DPI.
        A capture whose sampled pixels are all identical is rejected as blank.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]$Session,
        [Parameter(Mandatory)][string]$Path,
        [System.Windows.Automation.AutomationElement]$Element,
        [ValidateSet('PrintWindow', 'Screen')][string]$Method = 'PrintWindow'
    )
    $hwnd = [IntPtr]$Session.WindowHandle
    if (-not [CryoUia.Native]::IsWindow($hwnd)) { throw 'The session window no longer exists.' }
    if ([CryoUia.Native]::IsIconic($hwnd)) { throw 'The window is minimized; restore it before taking a screenshot.' }
    $previous = [CryoUia.Native]::SetThreadDpiAwarenessContext([CryoUia.Native]::PerMonitorAwareV2)
    if ($previous -eq [IntPtr]::Zero) { throw 'SetThreadDpiAwarenessContext(PER_MONITOR_AWARE_V2) failed.' }
    try {
        $windowRect = New-Object CryoUia.RECT
        if (-not [CryoUia.Native]::GetWindowRect($hwnd, [ref]$windowRect)) { throw 'GetWindowRect failed.' }
        $frame = New-Object CryoUia.RECT
        $hr = [CryoUia.Native]::DwmGetWindowAttribute($hwnd, [CryoUia.Native]::DWMWA_EXTENDED_FRAME_BOUNDS, [ref]$frame, 16)
        if ($hr -ne 0) { throw ('DwmGetWindowAttribute(EXTENDED_FRAME_BOUNDS) failed: 0x{0:X8}.' -f $hr) }
        $frameWidth = $frame.Right - $frame.Left; $frameHeight = $frame.Bottom - $frame.Top
        if ($frameWidth -le 0 -or $frameHeight -le 0) { throw "The window frame is empty ($frameWidth x $frameHeight)." }

        if ($Method -eq 'PrintWindow') {
            $fullWidth = $windowRect.Right - $windowRect.Left; $fullHeight = $windowRect.Bottom - $windowRect.Top
            $full = New-Object System.Drawing.Bitmap($fullWidth, $fullHeight, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
            $graphics = [System.Drawing.Graphics]::FromImage($full)
            $hdc = $graphics.GetHdc()
            try { $ok = [CryoUia.Native]::PrintWindow($hwnd, $hdc, [CryoUia.Native]::PW_RENDERFULLCONTENT) }
            finally { $graphics.ReleaseHdc($hdc); $graphics.Dispose() }
            if (-not $ok) { $full.Dispose(); throw 'PrintWindow failed; try -Method Screen with the window visible.' }
            $cropRect = New-Object System.Drawing.Rectangle(($frame.Left - $windowRect.Left), ($frame.Top - $windowRect.Top), $frameWidth, $frameHeight)
            $bitmap = $full.Clone($cropRect, $full.PixelFormat)
            $full.Dispose()
        } else {
            $bitmap = New-Object System.Drawing.Bitmap($frameWidth, $frameHeight, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
            $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
            try { $graphics.CopyFromScreen($frame.Left, $frame.Top, 0, 0, (New-Object System.Drawing.Size($frameWidth, $frameHeight))) }
            finally { $graphics.Dispose() }
        }

        if ($null -ne $Element) {
            $windowUia = $Session.Root.Current.BoundingRectangle
            $elementUia = $Element.Current.BoundingRectangle
            if ($elementUia.IsEmpty -or $windowUia.Width -le 0) { $bitmap.Dispose(); throw "Element '$($Element.Current.AutomationId)' has no bounding rectangle (offscreen?)." }
            $scale = $frameWidth / $windowUia.Width
            $x = [int][math]::Floor(($elementUia.X - $windowUia.X) * $scale); $y = [int][math]::Floor(($elementUia.Y - $windowUia.Y) * $scale)
            $w = [int][math]::Ceiling($elementUia.Width * $scale); $h = [int][math]::Ceiling($elementUia.Height * $scale)
            $x = [math]::Max(0, $x); $y = [math]::Max(0, $y)
            $w = [math]::Min($w, $bitmap.Width - $x); $h = [math]::Min($h, $bitmap.Height - $y)
            if ($w -le 0 -or $h -le 0) { $bitmap.Dispose(); throw "Element '$($Element.Current.AutomationId)' lies outside the visible window." }
            $crop = $bitmap.Clone((New-Object System.Drawing.Rectangle($x, $y, $w, $h)), $bitmap.PixelFormat)
            $bitmap.Dispose(); $bitmap = $crop
        }

        # Blank check on a 16 x 16 sample grid.
        $first = $null; $distinct = $false
        for ($i = 0; $i -lt 16 -and -not $distinct; $i++) {
            for ($j = 0; $j -lt 16; $j++) {
                $pixel = $bitmap.GetPixel([int](($bitmap.Width - 1) * $i / 15), [int](($bitmap.Height - 1) * $j / 15)).ToArgb()
                if ($null -eq $first) { $first = $pixel } elseif ($pixel -ne $first) { $distinct = $true; break }
            }
        }
        if (-not $distinct) { $bitmap.Dispose(); throw "The $Method capture is blank (all sampled pixels equal); not saved." }

        $full = [System.IO.Path]::GetFullPath($Path)
        $directory = [System.IO.Path]::GetDirectoryName($full)
        if (-not (Test-Path -LiteralPath $directory)) { New-Item -ItemType Directory -Force -Path $directory | Out-Null }
        $bitmap.Save($full, [System.Drawing.Imaging.ImageFormat]::Png)
        $result = [pscustomobject]@{
            Path = $full; Width = $bitmap.Width; Height = $bitmap.Height; Method = $Method
            WindowDpi = [CryoUia.Native]::GetDpiForWindow($hwnd)
            Frame = ('{0},{1} {2}x{3}' -f $frame.Left, $frame.Top, $frameWidth, $frameHeight)
        }
        $bitmap.Dispose()
        return $result
    } finally {
        [void][CryoUia.Native]::SetThreadDpiAwarenessContext($previous)
    }
}

Export-ModuleMember -Function Assert-CryoFreeMemory, ConvertTo-CryoArgumentString, Get-CryoRealDataStamp, Get-CryoTestMonitorOrigin,
    Start-CryoLauncher, Connect-CryoLauncher, Select-CryoFolderInPicker, Select-CryoFileInPicker, Stop-CryoLauncher, Find-CryoElement, Get-CryoPatternNames, Invoke-CryoElement,
    Set-CryoToggle, Set-CryoValue, Get-CryoText, Select-CryoItem, Get-CryoItemLabel, Get-CryoTree,
    Save-CryoScreenshot
