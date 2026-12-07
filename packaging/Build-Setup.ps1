#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the Cryostation setup from a verified copy of the publish output and records its SHA-256.

.DESCRIPTION
    1. Reads the release version (SemVer MAJOR.MINOR.PATCH) from <Version> in
       Directory.Build.props.
    2. Verifies the publish folder (artifacts\publish\Launcher.App) against the publish
       manifest that tools\packaging\Publish-Cryostation.ps1 wrote beside it: every file's
       size and SHA-256, no missing and no extra file, no junction or symbolic link.
    3. Checks that Launcher.App.dll carries the same version.
    4. Copies exactly the manifest's files into a fresh staging folder
       (<local application data>\cryostation-setup-staging-<32 hex>\app) and verifies the copy
       against the manifest the same way. Cryostation.iss, the brand icon and the manifest are
       read once, hashed, and exactly those bytes are written into the same staging folder and
       verified (fix-round review M2). ISCC reads only these copies, so a later change to
       artifacts\publish, packaging\ or the icon cannot reach the setup. The staging folder is
       created with a protected DACL (owner and full control: the current user; full control:
       SYSTEM and Administrators; nothing inherited), and its owner, DACL and emptiness are
       verified before anything is copied into it, so other accounts cannot change the copy
       while ISCC reads it. The .iss may read no other file: #include, LicenseFile,
       InfoBefore/AfterFile, wizard images and [Files] sources outside {#PublishDir} are refused.
       A real build also refuses while any folder from the repository root down to the publish
       folder is writable or owned by another account (run
       tools\security\Protect-ReleaseFolders.ps1 -Mode Apply); a compile test only warns.
    5. Compiles the staged Cryostation.iss with ISCC, passing /DPublishDir=<staged copy>,
       /DIconFile=<staged icon>, /DManifestFile=<staged manifest> and /DAppVersion=<version>,
       into a temporary file name in the output folder.
       ISCC.exe is taken from Program Files (x86), then Program Files, then the per-user
       %LOCALAPPDATA%\Programs (first folder that has an Inno Setup 6\ISCC.exe), or from
       -IsccPath. Whichever is used, before it runs:
         - no part of its path may be a junction or symbolic link, and the path Windows
           resolves must be the given one;
         - every file at the top of its folder is opened and held with read-only sharing until
           ISCC exits (nobody can replace it meanwhile) and its SHA-256 is recorded;
         - every .exe and .dll there must carry a valid Authenticode signature by an Inno Setup
           publisher (ISCC.exe, ISCmplr.dll and ISPP.dll: Pyrsys B.V.) whose root certificate
           is in the machine's Trusted Root store;
         - every unsigned .e32/.e64 (Setup.e32, SetupLdr.e32, ...) must have its .issig file
           with the same name, size and SHA-256; ISCC verifies the ECDSA signature of these
           files itself, which is why the .iss may not set DisablePrecompiledFileVerifications.
    6. Verifies the staged publish copy, manifest, Cryostation.iss and brand icon again
       (nothing may change while ISCC reads them); on any difference the new setup is deleted.
    7. Writes the record, then moves the setup and the record to their final names
       (Cryostation-Setup-<version>.exe / .record.json). With -Force an existing setup and
       record of the same version are replaced only at this point, after every check passed;
       any earlier failure leaves them untouched.
    8. Deletes the staging folder (always, also after a failure), without following links.

    Before step 1 (final-batch review H1), the process TEMP and TMP are pointed at a new private
    folder (<local application data>\cryostation-setup-tmp-<32 hex>, the same protected DACL as
    the staging folder, verified), because %TEMP% is shared with other accounts and Add-Type
    compiles through files there. No Add-Type runs before that folder is verified. ISCC starts
    through ProcessStartInfo with only an allow-listed environment (SystemRoot, windir, PATH =
    System32, TEMP/TMP = that folder, USERPROFILE, LOCALAPPDATA, APPDATA, OS,
    NUMBER_OF_PROCESSORS, PROCESSOR_*), that folder as working directory and a 30-minute timeout.
    The caller's TEMP/TMP are restored and the folder deleted in finally.
    A build (M1) holds the repository root open without delete sharing until it ends, so the
    root and the folders above it cannot be renamed and replaced meanwhile, and compares its
    file ID before the setup gets its final name and at the end. Folders above the repository
    root that grant another account DELETE, DELETE_CHILD, WRITE_DAC, WRITE_OWNER or GENERIC_ALL
    only cause a warning.

    The record holds file name, SHA-256, size, version, UTC timestamp, manifest SHA-256 and
    file count, the SHA-256 of ISCC.exe, Cryostation.iss and the brand icon, the kind of
    Inno Setup location, the ISCC signer, and name, size, SHA-256 and check of every file at
    the top of the Inno Setup folder. No paths.
    The record is an integrity note for the person who built the setup: it lets a later check
    see whether a setup file is the one this script produced from that manifest. It is not a
    signature and authenticates nothing: anyone who can replace the setup can rewrite the
    record beside it.

    -VerifyOnly runs step 2 alone, for any publish folder and manifest (for example a copy
    under a temporary folder), and compiles nothing.

    It never runs the setup, signs, uploads or publishes anything. It refuses to run without
    -NoProfile and loads Get-AuthenticodeSignature from the module in $PSHOME (L5).

.PARAMETER OutputDir
    Folder for the setup and its record. Default: artifacts\installer. Relative paths are
    resolved from the repository root. It must not be inside the publish folder, and no part of
    its path may be a junction or symbolic link. A build refuses while the output folder or a
    folder above it (inside the repository: from the repository root down; outside it: up to
    the volume root) is writable or owned by another account (final-batch review L3); a compile
    test only warns.

.PARAMETER Force
    Replace an existing setup (and record) of the same version in OutputDir, once the new one
    passed every check. Without it the script refuses, so published bytes are never silently
    replaced.

.PARAMETER AllowVersionMismatchForCompileTest
    Compile even though Launcher.App.dll has another version than Directory.Build.props.
    Only for a compile test into a folder outside artifacts\ (checked on the given path and on
    the path after resolving junctions and links); the record then says
    "compileTestOnly": true. Never use it for a setup that is shared.

.PARAMETER CompileTestVersion
    Build the setup with this MAJOR.MINOR.PATCH instead of the version in
    Directory.Build.props (for example the C8 check's downgrade probe). Implies
    -AllowVersionMismatchForCompileTest with all its restrictions; the record says
    "compileTestOnly": true.

.PARAMETER IsccPath
    An ISCC.exe to use instead of the standard locations. It gets the same checks.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File packaging\Build-Setup.ps1
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File packaging\Build-Setup.ps1 -VerifyOnly -PublishDir <copy> -ManifestPath <copy>.manifest.json

    Exit codes: 0 success, 1 refused or failed.
#>
[CmdletBinding()]
param(
    [string]$OutputDir = 'artifacts\installer',
    [string]$IsccPath = '',
    [switch]$Force,
    [switch]$AllowVersionMismatchForCompileTest,
    [string]$CompileTestVersion = '',
    [switch]$VerifyOnly,
    [string]$PublishDir = '',
    [string]$ManifestPath = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# L5 (fix-round review): Get-AuthenticodeSignature decides whether ISCC and its DLLs are trusted,
# so it comes from the module that ships with this powershell.exe, and no profile may have run.
Import-Module -Name (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1')

# True when powershell.exe was started with -NoProfile (or an accepted abbreviation such as -nop)
# before -File/-Command: anything after -File belongs to the script, not to PowerShell.
function Test-StartedWithNoProfile([string[]]$CommandLine) {
    for ($i = 1; $i -lt $CommandLine.Count; $i++) {
        $arg = $CommandLine[$i]
        if ($arg -match '^[-/](file|f|command|c|encodedcommand|ec|e)$') { break }
        if ($arg -match '^[-/]nop(r(o(f(i(l(e)?)?)?)?)?)?$') { return $true }
    }
    return $false
}
if (-not (Test-StartedWithNoProfile ([Environment]::GetCommandLineArgs()))) {
    Write-Host 'Build-Setup refused: start this script without PowerShell profiles: powershell -NoProfile -ExecutionPolicy Bypass -File packaging\Build-Setup.ps1' -ForegroundColor Red
    exit 1
}

$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (-not [System.IO.File]::Exists((Join-Path $repositoryRoot 'UniversalModLauncher.sln'))) {
    throw 'The repository root was not found next to the packaging folder.'
}
$canonicalPublish = [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts\publish\Launcher.App'))
$canonicalManifest = $canonicalPublish + '.manifest.json'
$issPath = Join-Path $repositoryRoot 'packaging\Cryostation.iss'
$iconPath = Join-Path $repositoryRoot 'src\Launcher.App\Assets\Cryostation.ico'
$artifactsRoot = [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts'))
# M2 (fix-round review): the staging folder lives directly in the local application data folder
# (private to the profile), not in the shared artifacts tree, where another account could rename a
# folder on its path and put its own in place.
$stagingPrefix = 'cryostation-setup-staging-'
$stagingParent = ([Environment]::GetFolderPath('LocalApplicationData')).TrimEnd('\')
# Names of the build inputs inside the staging folder (the publish copy goes to app\).
$stagedIssName = 'Cryostation.iss'
$stagedIconName = 'Cryostation.ico'
$stagedManifestName = 'Launcher.App.manifest.json'

# Shown paths are relative to the repository root, or reduced to the leaf name, so the
# console output and the record never carry a user path.
function Format-Path([string]$Path) {
    $full = [System.IO.Path]::GetFullPath($Path)
    $root = $repositoryRoot.TrimEnd('\') + '\'
    if ($full.StartsWith($root, [System.StringComparison]::OrdinalIgnoreCase)) { return $full.Substring($root.Length) }
    return '<outside the repository>\' + [System.IO.Path]::GetFileName($full.TrimEnd('\'))
}

function Resolve-RepositoryPath([string]$Path) {
    if ([System.IO.Path]::IsPathRooted($Path)) { return [System.IO.Path]::GetFullPath($Path) }
    return [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot $Path))
}

function Test-ReparsePoint([string]$Path) {
    return [bool]([System.IO.File]::GetAttributes($Path) -band [System.IO.FileAttributes]::ReparsePoint)
}

# True when $Path equals $Folder or lies below it (both full paths, case-insensitive).
function Test-PathWithin([string]$Path, [string]$Folder) {
    $p = $Path.TrimEnd('\')
    $f = $Folder.TrimEnd('\')
    return $p.Equals($f, [System.StringComparison]::OrdinalIgnoreCase) -or
        $p.StartsWith($f + '\', [System.StringComparison]::OrdinalIgnoreCase)
}

# --- Private temporary folder (final-batch review H1) ---------------------------------------
# %TEMP% is shared with other accounts on this machine (sandbox accounts hold Modify on it).
# Add-Type compiles through CodeDom, which writes its .cs, .cmdline and DLL files to
# Path.GetTempPath() and starts csc.exe on them, and ISCC writes its own temporary files there.
# So before the first Add-Type the process TEMP and TMP point to a new protected private folder
# (<local application data>\cryostation-setup-tmp-<32 hex>), ISCC gets the same values, and the
# folder is deleted with the staging folder in finally.
$privateTempPrefix = 'cryostation-setup-tmp-'

# Throws unless Path.GetTempPath() (what CodeDom and the C runtime use) is exactly $Folder and
# $Folder is a private folder: owned by the current user, protected DACL, no other principal.
function Assert-PrivateTempPath([string]$Folder) {
    if ([string]::IsNullOrEmpty($Folder)) { throw 'No private temporary folder was set up before compiling.' }
    $expected = [System.IO.Path]::GetFullPath($Folder).TrimEnd('\')
    $actual = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath()).TrimEnd('\')
    if (-not $actual.Equals($expected, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'The temporary folder of this process is not the private one; nothing is compiled with a shared %TEMP%.'
    }
    Assert-NoReparsePointOnPath $expected
    Assert-PrivateDirectory $expected
}

# Loads the native helpers (Add-Type compiles C# through CodeDom). Refuses unless TEMP/TMP point
# to the verified private temporary folder ($privateTempDir, set in the main block).
function Add-BuildNativeTypes {
    if ('CryostationBuild.FinalPath' -as [type]) { return }
    Assert-PrivateTempPath $privateTempDir
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
namespace CryostationBuild {
    public static class FinalPath {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder buffer, uint length, uint flags);
        public static string Get(string path) {
            // No access rights, share everything, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS (folders).
            using (SafeFileHandle handle = CreateFileW(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero)) {
                if (handle.IsInvalid) { throw new Win32Exception(); }
                return OfHandle(handle);
            }
        }
        public static string OfHandle(SafeFileHandle handle) {
            StringBuilder buffer = new StringBuilder(32768);
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0 || length >= buffer.Capacity) { throw new Win32Exception(); }
            string text = buffer.ToString();
            if (text.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) { return @"\\" + text.Substring(8); }
            if (text.StartsWith(@"\\?\", StringComparison.Ordinal)) { return text.Substring(4); }
            return text;
        }
    }
    // Final-batch review M1: a handle on the repository root that does not share delete access,
    // so neither the root nor any folder above it can be renamed or deleted while it is open
    // (Windows refuses to rename a folder with an open handle below it), plus its file ID.
    public static class DirectoryGuard {
        [StructLayout(LayoutKind.Sequential)]
        private struct FileIdInfo { public ulong VolumeSerialNumber; public ulong FileIdLow; public ulong FileIdHigh; }
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out FileIdInfo information, uint size);
        public static SafeFileHandle OpenWithoutDeleteSharing(string path) {
            // FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES | SYNCHRONIZE (a data access right, so the
            // share check applies), FILE_SHARE_READ | FILE_SHARE_WRITE (no FILE_SHARE_DELETE),
            // OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS.
            SafeFileHandle handle = FinalPath.CreateFileW(path, 0x00100081, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
            if (handle.IsInvalid) { throw new Win32Exception(); }
            return handle;
        }
        public static string IdOfHandle(SafeFileHandle handle) {
            FileIdInfo info;
            // FileIdInfo = 18.
            if (!GetFileInformationByHandleEx(handle, 18, out info, (uint)Marshal.SizeOf(typeof(FileIdInfo)))) { throw new Win32Exception(); }
            return info.VolumeSerialNumber.ToString("x16") + ":" + info.FileIdHigh.ToString("x16") + info.FileIdLow.ToString("x16");
        }
        public static string IdOfPath(string path) {
            // FILE_READ_ATTRIBUTES, share everything (does not conflict with the held handle).
            using (SafeFileHandle handle = FinalPath.CreateFileW(path, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero)) {
                if (handle.IsInvalid) { throw new Win32Exception(); }
                return IdOfHandle(handle);
            }
        }
    }
}
'@
}

# The path Windows really opens: junctions, symbolic links, 8.3 short names and
# subst/mapped drives resolved by GetFinalPathNameByHandle. For a path that does not exist
# yet, the deepest existing ancestor is resolved and the rest appended.
function Get-FinalPath([string]$Path) {
    Add-BuildNativeTypes
    $full = [System.IO.Path]::GetFullPath($Path).TrimEnd('\')
    $tail = New-Object 'System.Collections.Generic.List[string]'
    $existing = $full
    while (-not ([System.IO.Directory]::Exists($existing) -or [System.IO.File]::Exists($existing))) {
        $parent = [System.IO.Path]::GetDirectoryName($existing)
        if ([string]::IsNullOrEmpty($parent)) { throw 'No part of the output path exists.' }
        $tail.Insert(0, [System.IO.Path]::GetFileName($existing))
        $existing = $parent
    }
    $result = [CryostationBuild.FinalPath]::Get($existing).TrimEnd('\')
    foreach ($part in $tail) { $result = $result + '\' + $part }
    return $result
}

# Throws if $Path or any existing folder above it (up to the drive root) is a reparse point.
function Assert-NoReparsePointOnPath([string]$Path) {
    $current = [System.IO.Path]::GetFullPath($Path).TrimEnd('\')
    while (-not [string]::IsNullOrEmpty($current)) {
        if (([System.IO.Directory]::Exists($current) -or [System.IO.File]::Exists($current)) -and
            [System.IO.Path]::GetPathRoot($current).TrimEnd('\') -ne $current -and (Test-ReparsePoint $current)) {
            throw "$(Format-Path $current) is a junction or symbolic link."
        }
        $current = [System.IO.Path]::GetDirectoryName($current)
    }
}

# Deletes a folder tree without ever following a link: a junction or symbolic link is
# removed as a link, its target is never entered.
function Remove-TreeWithoutFollowingLinks([string]$Path) {
    if (-not [System.IO.Directory]::Exists($Path)) { return }
    if (Test-ReparsePoint $Path) { [System.IO.Directory]::Delete($Path, $false); return }
    foreach ($child in [System.IO.Directory]::GetDirectories($Path)) { Remove-TreeWithoutFollowingLinks $child }
    foreach ($file in [System.IO.Directory]::GetFiles($Path)) {
        [System.IO.File]::SetAttributes($file, [System.IO.FileAttributes]::Normal)
        [System.IO.File]::Delete($file)
    }
    [System.IO.Directory]::Delete($Path, $false)
}

function Get-Sha256([string]$Path) {
    $stream = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
    try {
        $sha = [System.Security.Cryptography.SHA256]::Create()
        try { return ([System.BitConverter]::ToString($sha.ComputeHash($stream)) -replace '-', '').ToLowerInvariant() }
        finally { $sha.Dispose() }
    } finally { $stream.Dispose() }
}

# Reads the single <Version> of Directory.Build.props and checks it is MAJOR.MINOR.PATCH
# with parts that also fit a Windows file version (0..65534).
function Get-ReleaseVersion {
    $propsPath = Join-Path $repositoryRoot 'Directory.Build.props'
    [xml]$props = [System.IO.File]::ReadAllText($propsPath)
    $nodes = @($props.SelectNodes('/Project/PropertyGroup/Version'))
    if ($nodes.Count -ne 1) { throw "Directory.Build.props must define exactly one <Version> (found $($nodes.Count))." }
    $version = $nodes[0].InnerText.Trim()
    if ($version -notmatch '^(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})$') {
        throw "The <Version> '$version' in Directory.Build.props is not MAJOR.MINOR.PATCH (digits only)."
    }
    foreach ($part in $version.Split('.')) {
        if ([int]$part -gt 65534) { throw "The <Version> part $part is larger than 65534 and cannot be a file version." }
    }
    return $version
}

# Verifies $Root against $Manifest. Returns the manifest's SHA-256 and the relative paths of
# its files; throws on any problem.
function Assert-PublishMatchesManifest([string]$Root, [string]$Manifest) {
    $Root = [System.IO.Path]::GetFullPath($Root).TrimEnd('\')
    $Manifest = [System.IO.Path]::GetFullPath($Manifest)
    if (-not [System.IO.Directory]::Exists($Root)) { throw "The publish folder $(Format-Path $Root) does not exist." }
    if (-not [System.IO.File]::Exists($Manifest)) { throw "The publish manifest $(Format-Path $Manifest) does not exist. Run tools\packaging\Publish-Cryostation.ps1." }
    if (Test-ReparsePoint $Manifest) { throw 'The publish manifest is a symbolic link or other reparse point.' }
    if ($Manifest.StartsWith($Root + '\', [System.StringComparison]::OrdinalIgnoreCase)) { throw 'The publish manifest must not be inside the publish folder.' }

    $manifestHash = Get-Sha256 $Manifest
    $document = [System.IO.File]::ReadAllText($Manifest) | ConvertFrom-Json
    if ($document.schemaVersion -ne 1) { throw "Unsupported manifest schemaVersion '$($document.schemaVersion)'." }
    if ($document.configuration -ne 'Release') { throw "The manifest describes a '$($document.configuration)' publish, not Release." }
    if ($document.selfContained -ne $false) { throw 'The manifest describes a self-contained publish; the setup packages a framework-dependent one.' }

    # Expected files: relative path (backslashes, case-insensitive key) -> size and hash.
    $expected = New-Object 'System.Collections.Generic.Dictionary[string,object]' ([System.StringComparer]::OrdinalIgnoreCase)
    [long]$sum = 0
    foreach ($entry in @($document.files)) {
        $relative = ([string]$entry.path).Replace('/', '\')
        if ([string]::IsNullOrWhiteSpace($relative) -or [System.IO.Path]::IsPathRooted($relative) -or
            $relative.StartsWith('\') -or $relative.Contains(':') -or
            @($relative.Split('\') | Where-Object { $_ -eq '' -or $_ -eq '.' -or $_ -eq '..' -or $_.EndsWith('.') -or $_.EndsWith(' ') }).Count -gt 0) {
            throw "The manifest holds an invalid path '$($entry.path)'."
        }
        if ([string]$entry.sha256 -notmatch '^[0-9a-fA-F]{64}$') { throw "The manifest entry $relative has no valid SHA-256." }
        if ($expected.ContainsKey($relative)) { throw "The manifest lists $relative twice." }
        $expected[$relative] = $entry
        $sum += [long]$entry.size
    }
    if ($expected.Count -eq 0) { throw 'The manifest lists no files.' }
    if ([int]$document.fileCount -ne $expected.Count) { throw "The manifest fileCount $($document.fileCount) does not match its $($expected.Count) entries." }
    if ([long]$document.totalBytes -ne $sum) { throw "The manifest totalBytes $($document.totalBytes) does not match the sum of its entries ($sum)." }

    # Actual files, without ever entering a link.
    if (Test-ReparsePoint $Root) { throw 'The publish folder is a junction or symbolic link.' }
    $actual = New-Object 'System.Collections.Generic.List[string]'
    $pending = New-Object 'System.Collections.Generic.Stack[string]'
    $pending.Push($Root)
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        foreach ($child in [System.IO.Directory]::GetDirectories($directory)) {
            if (Test-ReparsePoint $child) { throw "The publish folder contains a junction or symbolic link: $($child.Substring($Root.Length + 1))." }
            $pending.Push($child)
        }
        foreach ($file in [System.IO.Directory]::GetFiles($directory)) {
            if (Test-ReparsePoint $file) { throw "The publish folder contains a symbolic link: $($file.Substring($Root.Length + 1))." }
            $actual.Add($file)
        }
    }

    $problems = New-Object 'System.Collections.Generic.List[string]'
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $actual) {
        $relative = $file.Substring($Root.Length + 1)
        [void]$seen.Add($relative)
        if (-not $expected.ContainsKey($relative)) { $problems.Add("extra file $relative"); continue }
        $entry = $expected[$relative]
        $length = (New-Object System.IO.FileInfo $file).Length
        if ($length -ne [long]$entry.size) { $problems.Add("size differs: $relative"); continue }
        if ((Get-Sha256 $file) -ne ([string]$entry.sha256).ToLowerInvariant()) { $problems.Add("SHA-256 differs: $relative") }
    }
    foreach ($relative in $expected.Keys) {
        if (-not $seen.Contains($relative)) { $problems.Add("missing file $relative") }
    }
    if ($problems.Count -gt 0) {
        $shown = @($problems | Select-Object -First 20) -join '; '
        throw "The publish folder $(Format-Path $Root) does not match its manifest ($($problems.Count) problem(s)): $shown"
    }
    if ((Get-Sha256 $Manifest) -ne $manifestHash) { throw 'The publish manifest changed during verification.' }
    Write-Host "Verified $(Format-Path $Root): $($expected.Count) files, $sum bytes, every size and SHA-256 matches the manifest (manifest SHA-256 $manifestHash)."
    return [pscustomobject]@{ Hash = $manifestHash; Files = @($expected.Keys) }
}

# Copies exactly the manifest's files from $Source into the new, empty folder $Target.
function Copy-ManifestFiles([string]$Source, [string]$Target, [string[]]$Files) {
    foreach ($relative in $Files) {
        $destination = Join-Path $Target $relative
        [void][System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($destination))
        [System.IO.File]::Copy((Join-Path $Source $relative), $destination, $false)
    }
}

# --- Private folders (audit V5) -------------------------------------------------------------
# Owner and full control: the current user; full control: SYSTEM and Administrators; protected
# (nothing inherited from the shared artifacts folder). The same SDDL as
# WindowsInstallationWorkspaceProvider.PrivateSecurityDescriptor.
$currentUserSid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
$privateSddl = "O:$($currentUserSid.Value)D:P(A;OICI;FA;;;$($currentUserSid.Value))(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)"

# Throws unless $Path is a plain folder owned by the current user whose DACL is exactly the
# protected private one, and (with -Empty) holds nothing.
function Assert-PrivateDirectory([string]$Path, [switch]$Empty) {
    if (-not [System.IO.Directory]::Exists($Path)) { throw "The private folder $(Format-Path $Path) does not exist." }
    if (Test-ReparsePoint $Path) { throw "The private folder $(Format-Path $Path) is a junction or symbolic link." }
    $sections = [System.Security.AccessControl.AccessControlSections]::Owner -bor [System.Security.AccessControl.AccessControlSections]::Access
    $acl = [System.IO.Directory]::GetAccessControl($Path, $sections)
    $owner = $acl.GetOwner([System.Security.Principal.SecurityIdentifier])
    if ($null -eq $owner -or $owner.Value -ne $currentUserSid.Value) { throw "The private folder $(Format-Path $Path) is not owned by the current user." }
    if (-not $acl.AreAccessRulesProtected) { throw "The private folder $(Format-Path $Path) inherits permissions." }
    $expected = @($currentUserSid.Value, 'S-1-5-18', 'S-1-5-32-544')
    $inherit = [System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [System.Security.AccessControl.InheritanceFlags]::ObjectInherit
    $seen = New-Object 'System.Collections.Generic.HashSet[string]'
    foreach ($rule in @($acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]))) {
        $sid = $rule.IdentityReference.Value
        if ($rule.IsInherited -or $rule.AccessControlType -ne [System.Security.AccessControl.AccessControlType]::Allow -or
            $rule.FileSystemRights -ne [System.Security.AccessControl.FileSystemRights]::FullControl -or
            $rule.InheritanceFlags -ne $inherit -or $rule.PropagationFlags -ne [System.Security.AccessControl.PropagationFlags]::None -or
            $expected -notcontains $sid -or -not $seen.Add($sid)) {
            throw "The private folder $(Format-Path $Path) has an unexpected access rule ($sid)."
        }
    }
    if ($seen.Count -ne $expected.Count) { throw "The private folder $(Format-Path $Path) lacks an expected access rule." }
    if ($Empty -and @([System.IO.Directory]::GetFileSystemEntries($Path)).Count -ne 0) { throw "The new private folder $(Format-Path $Path) is not empty." }
}

# Creates $Path (which must not exist) with the private DACL and verifies it.
function New-PrivateDirectory([string]$Path) {
    if ([System.IO.Directory]::Exists($Path) -or [System.IO.File]::Exists($Path)) { throw "$(Format-Path $Path) already exists." }
    $security = New-Object System.Security.AccessControl.DirectorySecurity
    $security.SetSecurityDescriptorSddlForm($privateSddl)
    [void][System.IO.Directory]::CreateDirectory($Path, $security)
    Assert-PrivateDirectory $Path -Empty
}

function Get-BytesSha256([byte[]]$Bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ([System.BitConverter]::ToString($sha.ComputeHash($Bytes)) -replace '-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

# Writes $Bytes to the new file $Path (CreateNew: never into an existing file or link).
function Write-NewFile([string]$Path, [byte[]]$Bytes) {
    $stream = New-Object System.IO.FileStream ($Path, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
    try { $stream.Write($Bytes, 0, $Bytes.Length) } finally { $stream.Dispose() }
}

# Reads a repository file once (no link); returns Bytes and Sha256.
function Read-InputFile([string]$Path, [string]$Label) {
    if (-not [System.IO.File]::Exists($Path)) { throw "$Label is missing." }
    if (Test-ReparsePoint $Path) { throw "$Label is a symbolic link or other reparse point." }
    [byte[]]$bytes = [System.IO.File]::ReadAllBytes($Path)
    return [pscustomobject]@{ Bytes = $bytes; Sha256 = (Get-BytesSha256 $bytes) }
}

# M2: problems of the folders from the repository root down to $Folder (those that exist): an owner
# other than the current user, SYSTEM or Administrators, or an allow rule that lets another
# principal write. Such a folder lets another account replace the publish output together with
# its manifest (or rename a folder on the way and put its own in place).
$writeMask = [int64](0x2 -bor 0x4 -bor 0x10 -bor 0x40 -bor 0x100 -bor 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x10000000 -bor 0x40000000)
function Get-PathPrivacyProblems([string]$Folder) {
    $problems = New-Object 'System.Collections.Generic.List[string]'
    $root = $repositoryRoot.TrimEnd('\')
    $chain = New-Object 'System.Collections.Generic.List[string]'
    $probe = [System.IO.Path]::GetFullPath($Folder).TrimEnd('\')
    while ($probe.Length -ge $root.Length) {
        $chain.Insert(0, $probe)
        if ($probe -eq $root) { break }
        $probe = [System.IO.Path]::GetDirectoryName($probe)
    }
    foreach ($dir in $chain) {
        if (-not [System.IO.Directory]::Exists($dir)) { break }
        $label = Format-Path $dir
        if ($dir -eq $root) { $label = 'the repository root' }
        Add-FolderWriteProblems $dir $label $problems
    }
    return , $problems
}

# Adds to $Problems when $Directory is owned by another account or grants another principal a
# write right ($writeMask). Shared by the publish-path and output-folder checks.
function Add-FolderWriteProblems([string]$Directory, [string]$Label, [System.Collections.Generic.List[string]]$Problems) {
    $allowed = @($currentUserSid.Value, 'S-1-5-18', 'S-1-5-32-544')
    $sections = [System.Security.AccessControl.AccessControlSections]::Owner -bor [System.Security.AccessControl.AccessControlSections]::Access
    $acl = [System.IO.Directory]::GetAccessControl($Directory, $sections)
    $owner = $acl.GetOwner([System.Security.Principal.SecurityIdentifier]).Value
    if ($allowed -notcontains $owner) { $Problems.Add("$Label is owned by another account ($owner)") }
    foreach ($rule in @($acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]))) {
        if ($rule.AccessControlType -ne [System.Security.AccessControl.AccessControlType]::Allow) { continue }
        $sid = $rule.IdentityReference.Value
        if ($allowed -contains $sid) { continue }
        if (([int64]$rule.FileSystemRights -band $writeMask) -ne 0) { $Problems.Add("$Label lets another principal write ($sid)") }
    }
}

# L3 (final-batch review): problems of the output folder and the folders above it. Inside the
# repository the chain from the repository root down (as for the publish path); outside it every
# existing folder from the output folder up to, not including, the volume root, and then the volume
# root itself for rename rights only (Add-VolumeRootRenameProblems: a volume root normally lets every
# user add folders and often grants Modify, which is accepted). Another account that can write
# there could swap the setup or its record after they were checked.
function Get-OutputPrivacyProblems([string]$Folder) {
    $full = [System.IO.Path]::GetFullPath($Folder).TrimEnd('\')
    if (Test-PathWithin $full $repositoryRoot) { return , (Get-PathPrivacyProblems $full) }
    $problems = New-Object 'System.Collections.Generic.List[string]'
    $volumeRoot = [System.IO.Path]::GetPathRoot($full).TrimEnd('\')
    $probe = $full
    while (-not [string]::IsNullOrEmpty($probe) -and -not $probe.TrimEnd('\').Equals($volumeRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
        if ([System.IO.Directory]::Exists($probe)) {
            $label = if ($probe -eq $full) { 'the output folder' } else { 'a folder above the output folder (' + (Format-Path $probe) + ')' }
            Add-FolderWriteProblems $probe $label $problems
        }
        $probe = [System.IO.Path]::GetDirectoryName($probe)
    }
    Add-VolumeRootRenameProblems ([System.IO.Path]::GetPathRoot($full)) $problems
    return , $problems
}

# L3 (security re-review): the volume root above a custom output folder may not grant another
# principal a right that renames or re-permissions the folders below it: FILE_DELETE_CHILD (renames
# or deletes a child folder), WRITE_DAC, WRITE_OWNER or GENERIC_ALL. Plain Modify (add folders and
# files, delete the root itself) is accepted. Inherit-only rules are skipped (they do not apply to
# the root itself; the folders below are checked on their own).
$volumeRootRenameMask = [int64](0x40 -bor 0x40000 -bor 0x80000 -bor 0x10000000)
function Add-VolumeRootRenameProblems([string]$VolumeRoot, [System.Collections.Generic.List[string]]$Problems) {
    if ([string]::IsNullOrEmpty($VolumeRoot) -or -not [System.IO.Directory]::Exists($VolumeRoot)) { return }
    $allowed = @($currentUserSid.Value, 'S-1-5-18', 'S-1-5-32-544')
    $names = @(@(0x40, 'DELETE_CHILD'), @(0x40000, 'WRITE_DAC'), @(0x80000, 'WRITE_OWNER'), @(0x10000000, 'GENERIC_ALL'))
    $acl = [System.IO.Directory]::GetAccessControl($VolumeRoot, [System.Security.AccessControl.AccessControlSections]::Access)
    foreach ($rule in @($acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]))) {
        if ($rule.AccessControlType -ne [System.Security.AccessControl.AccessControlType]::Allow) { continue }
        if ($rule.PropagationFlags -band [System.Security.AccessControl.PropagationFlags]::InheritOnly) { continue }
        $sid = $rule.IdentityReference.Value
        if ($allowed -contains $sid) { continue }
        $rights = [int64]$rule.FileSystemRights
        if (($rights -band $volumeRootRenameMask) -eq 0) { continue }
        $granted = @($names | Where-Object { ($rights -band [int64]$_[0]) -ne 0 } | ForEach-Object { $_[1] }) -join ', '
        $Problems.Add("the volume root of the output folder grants $sid $granted")
    }
}

# M1 (final-batch review): folders above the repository root that let another principal rename
# or replace a folder on the way (DELETE, WRITE_DAC, WRITE_OWNER, GENERIC_ALL, or FILE_DELETE_CHILD,
# which renames a child). Only a warning: the held root handle blocks the rename for this run,
# and changing the workspace ACL is the owner's decision. Inherit-only rules are skipped (they
# do not apply to the folder itself).
$renameMask = [int64](0x40 -bor 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x10000000)
function Get-RepositoryAncestorWarnings {
    $warnings = New-Object 'System.Collections.Generic.List[string]'
    $allowed = @($currentUserSid.Value, 'S-1-5-18', 'S-1-5-32-544')
    $names = @(@(0x40, 'DELETE_CHILD'), @(0x10000, 'DELETE'), @(0x40000, 'WRITE_DAC'), @(0x80000, 'WRITE_OWNER'), @(0x10000000, 'GENERIC_ALL'))
    $level = 0
    $probe = [System.IO.Path]::GetDirectoryName($repositoryRoot.TrimEnd('\'))
    while (-not [string]::IsNullOrEmpty($probe)) {
        $level++
        if ([System.IO.Directory]::Exists($probe)) {
            $acl = [System.IO.Directory]::GetAccessControl($probe, [System.Security.AccessControl.AccessControlSections]::Access)
            # A volume root cannot be renamed or deleted, so DELETE on it is harmless; the other rights still count.
            $folderMask = if ([string]::IsNullOrEmpty([System.IO.Path]::GetDirectoryName($probe))) { $renameMask -band (-bnot [int64]0x10000) } else { $renameMask }
            foreach ($rule in @($acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]))) {
                if ($rule.AccessControlType -ne [System.Security.AccessControl.AccessControlType]::Allow) { continue }
                if ($rule.PropagationFlags -band [System.Security.AccessControl.PropagationFlags]::InheritOnly) { continue }
                $sid = $rule.IdentityReference.Value
                if ($allowed -contains $sid) { continue }
                $rights = [int64]$rule.FileSystemRights
                if (($rights -band $folderMask) -eq 0) { continue }
                $granted = @($names | Where-Object { ($rights -band $folderMask -band [int64]$_[0]) -ne 0 } | ForEach-Object { $_[1] }) -join ', '
                $warnings.Add("the folder $level level(s) above the repository root grants $sid $granted")
            }
        }
        $probe = [System.IO.Path]::GetDirectoryName($probe)
    }
    return , $warnings
}

# M1: opens the repository root without delete sharing and records its file ID. The handle must
# resolve to the repository root itself (no junction, short name or substituted drive).
function Open-RepositoryRootGuard {
    Add-BuildNativeTypes
    $handle = [CryostationBuild.DirectoryGuard]::OpenWithoutDeleteSharing($repositoryRoot)
    try {
        $final = [CryostationBuild.FinalPath]::OfHandle($handle).TrimEnd('\')
        if (-not $final.Equals($repositoryRoot.TrimEnd('\'), [System.StringComparison]::OrdinalIgnoreCase)) {
            throw 'The repository root is reached through a link, short name or substituted drive; run the script from its real path.'
        }
        $id = [CryostationBuild.DirectoryGuard]::IdOfHandle($handle)
        if ([CryostationBuild.DirectoryGuard]::IdOfPath($repositoryRoot) -ne $id) { throw 'The repository root changed while it was opened.' }
        return [pscustomobject]@{ Handle = $handle; Id = $id }
    } catch {
        $handle.Dispose()
        throw
    }
}

# M1: the repository root path must still name the folder whose handle is held.
function Assert-RepositoryRootUnchanged($Guard) {
    if ($null -eq $Guard -or $Guard.Handle.IsClosed) { throw 'The repository root handle is not held.' }
    if ([CryostationBuild.DirectoryGuard]::IdOfHandle($Guard.Handle) -ne $Guard.Id -or
        [CryostationBuild.DirectoryGuard]::IdOfPath($repositoryRoot) -ne $Guard.Id) {
        throw 'The repository root was replaced during the build (its file ID changed).'
    }
}

# --- ISCC process with an explicit environment (final-batch review H1, L3) -------------------
# Minimal allow-list: Windows folders, PATH reduced to System32, the private TEMP/TMP, the
# profile folders and the processor description. Nothing else from this process reaches ISCC.
function Get-IsccEnvironment([string]$TempFolder) {
    $windows = ([Environment]::GetFolderPath('Windows')).TrimEnd('\')
    $system32 = ([Environment]::SystemDirectory).TrimEnd('\')
    if (-not $windows -or -not [System.IO.Path]::IsPathRooted($windows) -or -not $system32) { throw 'The Windows folder is unknown.' }
    $environment = [ordered]@{
        SystemRoot           = $windows
        windir               = $windows
        PATH                 = $system32
        TEMP                 = $TempFolder
        TMP                  = $TempFolder
        OS                   = 'Windows_NT'
        NUMBER_OF_PROCESSORS = [string][Environment]::ProcessorCount
    }
    foreach ($pair in @(@('USERPROFILE', 'UserProfile'), @('LOCALAPPDATA', 'LocalApplicationData'), @('APPDATA', 'ApplicationData'))) {
        $value = ([Environment]::GetFolderPath($pair[1])).TrimEnd('\')
        if ($value) { $environment[$pair[0]] = $value }
    }
    $current = [Environment]::GetEnvironmentVariables('Process')
    foreach ($name in @($current.Keys | Sort-Object)) {
        if ([string]$name -match '^PROCESSOR_(ARCHITECTURE|ARCHITEW6432|IDENTIFIER|LEVEL|REVISION)$') { $environment[[string]$name] = [string]$current[$name] }
    }
    return $environment
}

# One argument for a Windows command line. Double quotes are refused (no path contains them),
# and a quoted value may not end in a backslash (it would escape the closing quote).
function ConvertTo-CommandLineArgument([string]$Value) {
    if ([string]::IsNullOrEmpty($Value)) { throw 'An ISCC argument is empty.' }
    if ($Value.Contains('"')) { throw 'An ISCC argument contains a double quote.' }
    if ($Value -notmatch '\s') { return $Value }
    if ($Value.EndsWith('\')) { throw 'An ISCC argument with spaces ends in a backslash.' }
    return '"' + $Value + '"'
}

# Runs ISCC with exactly $Environment, the private temporary folder as working directory and a
# timeout. Returns ExitCode, StandardOutput and StandardError (both read asynchronously).
function Invoke-IsccProcess([string]$Exe, [string[]]$Arguments, $Environment, [string]$WorkingDirectory, [int]$TimeoutMilliseconds) {
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = $Exe
    $start.Arguments = @($Arguments | ForEach-Object { ConvertTo-CommandLineArgument $_ }) -join ' '
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.WorkingDirectory = $WorkingDirectory
    $start.EnvironmentVariables.Clear()
    foreach ($name in $Environment.Keys) { $start.EnvironmentVariables[[string]$name] = [string]$Environment[$name] }
    $process = [System.Diagnostics.Process]::Start($start)
    try {
        $standardOutput = $process.StandardOutput.ReadToEndAsync()
        $standardError = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($TimeoutMilliseconds)) {
            try { $process.Kill() } catch { }
            [void]$process.WaitForExit(30000)
            throw "ISCC did not finish within $([int]($TimeoutMilliseconds / 60000)) minutes and was stopped."
        }
        $process.WaitForExit()
        return [pscustomobject]@{ ExitCode = $process.ExitCode; StandardOutput = $standardOutput.Result; StandardError = $standardError.Result }
    } finally {
        $process.Dispose()
    }
}

# --- Inno Setup compiler verification (audit M1, V7, L8, supply-chain L2) -------------------
# Authenticode subjects of Inno Setup's publisher: Pyrsys B.V. signs ISCC and the compiler
# DLLs; some compression DLLs still carry the author's older open-source certificate.
$innoPublisherSubject = 'CN=Pyrsys B.V., O=Pyrsys B.V., S=Noord-Holland, C=NL'
$innoAllowedSubjects = @(
    $innoPublisherSubject,
    'E=mlaan@jrsoftware.org, CN="Open Source Developer, Martijn Laan", O=Open Source Developer, L=Aalsmeer, S=Noord-Holland, C=NL')
# Files that must be present and, if code, signed by Pyrsys B.V.
$innoCoreFiles = @('ISCC.exe', 'ISCmplr.dll', 'ISPP.dll')
$innoRequiredFiles = @('ISCC.exe', 'ISCmplr.dll', 'ISPP.dll', 'Setup.e32', 'SetupLdr.e32', 'Default.isl', 'ISPPBuiltins.iss')
# Unsigned compiler inputs that ISCC reads as source (ISPPBuiltins.iss is preprocessor code
# included in every compile; Default.isl holds the messages). They carry no signature, so
# their SHA-256 is pinned per reviewed Inno Setup release. Add a release's values only after
# checking the installer's Authenticode signature and its GitHub release digest.
$innoPinnedInputs = @{
    # Inno Setup 6.7.4 (installer SHA-256 a549929319f9120716677c685535ca4671e4b937b5fdc87e2585f32d8eb30e8c, 2026-12-07)
    'ISPPBuiltins.iss' = @('bc765e1121a95dc602ca1248b484418cecc6db9d4b6f4dae58e9a2c35262527c')
    'Default.isl'      = @('42a5f6f7dbbddf26cc278f67db5d894235ce1d126a6856702e31bd02023a1316')
}

function Get-StreamSha256([System.IO.Stream]$Stream) {
    $Stream.Position = 0
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ([System.BitConverter]::ToString($sha.ComputeHash($Stream)) -replace '-', '').ToLowerInvariant() }
    finally { $sha.Dispose(); $Stream.Position = 0 }
}

# True when the chain of $Certificate ends in a self-signed root that the machine's Trusted
# Root store holds. A root the user added to the per-user store alone is not enough.
function Test-MachineTrustedRoot([System.Security.Cryptography.X509Certificates.X509Certificate2]$Certificate) {
    $chain = New-Object System.Security.Cryptography.X509Certificates.X509Chain
    try {
        $chain.ChainPolicy.RevocationMode = [System.Security.Cryptography.X509Certificates.X509RevocationMode]::NoCheck
        # The signatures are time-stamped, so an expired signing certificate is still fine;
        # Get-AuthenticodeSignature has already judged the signature itself.
        $chain.ChainPolicy.VerificationFlags = [System.Security.Cryptography.X509Certificates.X509VerificationFlags]::IgnoreNotTimeValid
        [void]$chain.Build($Certificate)
        $count = $chain.ChainElements.Count
        if ($count -lt 2) { return $false }
        $root = $chain.ChainElements[$count - 1].Certificate
        if ($root.Subject -ne $root.Issuer) { return $false }
        $store = New-Object System.Security.Cryptography.X509Certificates.X509Store 'Root', 'LocalMachine'
        $store.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadOnly -bor [System.Security.Cryptography.X509Certificates.OpenFlags]::OpenExistingOnly)
        try { return @($store.Certificates.Find([System.Security.Cryptography.X509Certificates.X509FindType]::FindByThumbprint, $root.Thumbprint, $false)).Count -gt 0 }
        finally { $store.Close() }
    } finally {
        if ($chain -is [System.IDisposable]) { $chain.Dispose() } else { $chain.Reset() }
    }
}

# Checks the Authenticode signature of one held file; returns the signer subject or throws.
function Assert-InnoAuthenticode([string]$Path, [string]$Name) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne [System.Management.Automation.SignatureStatus]::Valid -or $null -eq $signature.SignerCertificate) {
        throw "Inno Setup file $Name has no valid Authenticode signature (status $($signature.Status))."
    }
    $subject = $signature.SignerCertificate.Subject
    if ($innoAllowedSubjects -cnotcontains $subject) { throw "Inno Setup file $Name is signed by '$subject', not by the Inno Setup publisher." }
    if (($innoCoreFiles -contains $Name) -and $subject -cne $innoPublisherSubject) { throw "Inno Setup file $Name must be signed by Pyrsys B.V., not '$subject'." }
    if (-not (Test-MachineTrustedRoot $signature.SignerCertificate)) { throw "The signing certificate of $Name does not chain to a root in the machine's Trusted Root store." }
    return $subject
}

# Opens every file at the top of the Inno Setup folder of $IsccExe with read-only sharing,
# verifies it and returns the open streams (keep them open while ISCC runs) and a list of
# { name, size, sha256, check } entries. Throws on any problem; streams opened so far are closed.
function Open-VerifiedInnoSetup([string]$IsccExe) {
    $full = [System.IO.Path]::GetFullPath($IsccExe)
    if ($full.StartsWith('\\')) { throw 'ISCC.exe on a network or device path is refused.' }
    if (-not [System.IO.Path]::GetFileName($full).Equals('ISCC.exe', [System.StringComparison]::OrdinalIgnoreCase)) { throw 'The given compiler is not named ISCC.exe.' }
    if (-not [System.IO.File]::Exists($full)) { throw 'The given ISCC.exe does not exist.' }
    $folder = [System.IO.Path]::GetDirectoryName($full).TrimEnd('\')
    Assert-NoReparsePointOnPath $full
    if (-not (Get-FinalPath $folder).Equals($folder, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'The Inno Setup folder is reached through a link, short name or substituted drive; give its real path.'
    }
    $streams = New-Object 'System.Collections.Generic.List[System.IO.FileStream]'
    try {
        $entries = New-Object 'System.Collections.Generic.List[object]'
        $byName = New-Object 'System.Collections.Generic.Dictionary[string,object]' ([System.StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in @([System.IO.Directory]::GetFileSystemEntries($folder) | Sort-Object)) {
            $name = [System.IO.Path]::GetFileName($entry)
            if (Test-ReparsePoint $entry) { throw "The Inno Setup folder contains a junction or symbolic link ($name)." }
            if ([System.IO.Directory]::Exists($entry)) { continue }
            # Read-only sharing: this fails while anyone holds the file open for writing, and
            # nobody can write, rename or delete it while the stream stays open.
            $stream = New-Object System.IO.FileStream $entry, ([System.IO.FileMode]::Open), ([System.IO.FileAccess]::Read), ([System.IO.FileShare]::Read)
            $streams.Add($stream)
            $info = [ordered]@{ name = $name; size = $stream.Length; sha256 = (Get-StreamSha256 $stream); check = 'recorded' }
            $entries.Add($info)
            $byName[$name] = $info
        }
        foreach ($required in $innoRequiredFiles) {
            if (-not $byName.ContainsKey($required)) { throw "The Inno Setup folder lacks $required." }
        }
        foreach ($info in $entries) {
            $name = $info.name
            $extension = [System.IO.Path]::GetExtension($name).ToLowerInvariant()
            $path = Join-Path $folder $name
            if ($innoPinnedInputs.ContainsKey($name)) {
                if ($innoPinnedInputs[$name] -cnotcontains $info.sha256) {
                    throw "Inno Setup file $name differs from every reviewed release (SHA-256 $($info.sha256)); review it and add the value to `$innoPinnedInputs in Build-Setup.ps1."
                }
                $info.check = 'pinned sha256'
                continue
            }
            if ($extension -eq '.exe' -or $extension -eq '.dll') {
                $info.check = 'authenticode: ' + (Assert-InnoAuthenticode $path $name)
            } elseif ($extension -eq '.e32' -or $extension -eq '.e64') {
                $status = (Get-AuthenticodeSignature -LiteralPath $path).Status
                if ($status -eq [System.Management.Automation.SignatureStatus]::Valid) {
                    $info.check = 'authenticode: ' + (Assert-InnoAuthenticode $path $name)
                    continue
                }
                if ($status -ne [System.Management.Automation.SignatureStatus]::NotSigned) { throw "Inno Setup file $name has a broken Authenticode signature (status $status)." }
                # Unsigned precompiled Setup files: ISCC verifies their ECDSA .issig signature
                # with its built-in key; here the .issig (held as well) must describe exactly
                # the held bytes.
                $signatureName = $name + '.issig'
                if (-not $byName.ContainsKey($signatureName)) { throw "Inno Setup file $name is unsigned and has no $signatureName." }
                $index = -1
                for ($i = 0; $i -lt $entries.Count; $i++) { if ($entries[$i].name -ieq $signatureName) { $index = $i } }
                $signatureStream = $streams[$index]
                $signatureStream.Position = 0
                $reader = New-Object System.IO.StreamReader($signatureStream, (New-Object System.Text.UTF8Encoding $false), $false, 4096, $true)
                try { $text = $reader.ReadToEnd() } finally { $reader.Dispose(); $signatureStream.Position = 0 }
                $fields = @{}
                foreach ($line in ($text -split "`r?`n")) {
                    if ($line -match '^(format|file-name|file-size|file-hash|key-id) (.+)$') { $fields[$Matches[1]] = $Matches[2].Trim() }
                }
                if (-not $fields.ContainsKey('format') -or $fields['format'] -notmatch '^issig-v[0-9]+$' -or
                    $fields['file-name'] -ne ('"' + $name + '"') -or $fields['file-size'] -ne [string]$info.size -or
                    $fields['file-hash'] -cne $info.sha256) {
                    throw "$signatureName does not describe the present $name (name, size or SHA-256 differ)."
                }
                $info.check = "issig (size and SHA-256 match; key-id $($fields['key-id'])); ECDSA verified by ISCC"
            }
        }
        return [pscustomobject]@{ Streams = $streams; Files = $entries; IsccSha256 = $byName['ISCC.exe'].sha256; Signer = $byName['ISCC.exe'].check.Substring(14) }
    } catch {
        foreach ($s in $streams) { $s.Dispose() }
        throw
    }
}

$stagingDir = $null
$privateTempDir = $null
$rootGuard = $null
$originalTemp = [Environment]::GetEnvironmentVariable('TEMP', 'Process')
$originalTmp = [Environment]::GetEnvironmentVariable('TMP', 'Process')
$innoStreams = $null
$temporarySetup = $null
$temporaryRecord = $null
$exitCode = 1
try {
    # H1 (final-batch review): before anything can compile (Add-Type) or ISCC runs, TEMP and TMP
    # of this process point to a new, verified private folder. Only after New-PrivateDirectory
    # succeeded is the folder ours to delete in finally.
    if (-not [System.IO.Directory]::Exists($stagingParent)) { throw 'The local application data folder was not found.' }
    Assert-NoReparsePointOnPath $stagingParent
    $tempCandidate = Join-Path $stagingParent ($privateTempPrefix + [Guid]::NewGuid().ToString('N'))
    New-PrivateDirectory $tempCandidate
    $privateTempDir = $tempCandidate
    [Environment]::SetEnvironmentVariable('TEMP', $privateTempDir, 'Process')
    [Environment]::SetEnvironmentVariable('TMP', $privateTempDir, 'Process')
    Assert-PrivateTempPath $privateTempDir

    if ($VerifyOnly) {
        $root = if ($PublishDir) { Resolve-RepositoryPath $PublishDir } else { $canonicalPublish }
        $manifest = if ($ManifestPath) { Resolve-RepositoryPath $ManifestPath } else { $root.TrimEnd('\') + '.manifest.json' }
        [void](Assert-PublishMatchesManifest $root $manifest)
        exit 0
    }
    # A build always packages the canonical folder (through a verified staging copy).
    if ($PublishDir -or $ManifestPath) { throw '-PublishDir and -ManifestPath are only allowed with -VerifyOnly; the setup always packages artifacts\publish\Launcher.App.' }

    # M1 (final-batch review): hold the repository root open without delete sharing for the whole
    # run, so it (and every folder above it) cannot be renamed and replaced; its file ID is
    # compared again before the setup is moved to its final name and at the end.
    $rootGuard = Open-RepositoryRootGuard
    Write-Output 'Repository root held open without delete sharing (file ID recorded).'
    # The function returns its List as one object; iterate the List itself.
    $ancestorWarnings = Get-RepositoryAncestorWarnings
    foreach ($warning in $ancestorWarnings) {
        Write-Warning "A folder above the repository root lets another account rename or re-permission it: $warning. This run is protected by the held handle; protecting that folder is the owner's decision."
    }

    $releaseVersion = Get-ReleaseVersion
    $version = $releaseVersion
    if ($CompileTestVersion) {
        # The same format and range rules as <Version>.
        if ($CompileTestVersion -notmatch '^(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})$' -or
            @($CompileTestVersion.Split('.') | Where-Object { [int]$_ -gt 65534 }).Count -gt 0) {
            throw "-CompileTestVersion '$CompileTestVersion' is not MAJOR.MINOR.PATCH with parts up to 65534."
        }
        $version = $CompileTestVersion
        $AllowVersionMismatchForCompileTest = [switch]$true
        Write-Warning "Compile test only: the setup says $version instead of the release version $releaseVersion. Do not share this setup."
    }
    $fileVersion = "$version.0"
    Write-Output "Setup version: $version (file version $fileVersion; Directory.Build.props says $releaseVersion)."

    # M2: Cryostation.iss and the brand icon are read once; ISCC later compiles verified copies of
    # exactly these bytes from the private staging folder, never the repository files.
    $issInput = Read-InputFile $issPath 'packaging\Cryostation.iss'
    $iconInput = Read-InputFile $iconPath 'The brand icon (src\Launcher.App\Assets\Cryostation.ico)'
    $issText = (New-Object System.Text.UTF8Encoding $false).GetString($issInput.Bytes)
    # ISCC verifies Setup.e32 and SetupLdr.e32 itself unless the script turns that off.
    if ($issText -match '(?im)^\s*DisablePrecompiledFileVerifications\s*=') {
        throw 'Cryostation.iss sets DisablePrecompiledFileVerifications; ISCC must verify its precompiled Setup files.'
    }
    # The staged copy may read no other file from the repository: no #include, no license, info or
    # wizard image file, and every [Files] source is the verified publish copy.
    if ($issText -match '(?im)^\s*(#\s*include|LicenseFile|InfoBeforeFile|InfoAfterFile|WizardImageFile|WizardSmallImageFile)\b') {
        throw 'Cryostation.iss reads another file (#include, LicenseFile, InfoBefore/AfterFile or a wizard image); stage that file in Build-Setup.ps1 first.'
    }
    foreach ($line in ($issText -split "`r?`n")) {
        if ($line -match '^\s*Source\s*:' -and $line -notmatch '^\s*Source\s*:\s*"\{#PublishDir\}\\') {
            throw 'Cryostation.iss has a [Files] source outside {#PublishDir}; only the verified publish copy may be packaged.'
        }
    }

    # Program Files first (writable only with administrator rights), the per-user install last.
    $isccLocation = 'Custom'
    if ($IsccPath) {
        $IsccPath = Resolve-RepositoryPath $IsccPath
    } else {
        $candidates = @(
            @('ProgramFilesX86', [Environment]::GetFolderPath('ProgramFilesX86')),
            @('ProgramFiles', [Environment]::GetFolderPath('ProgramFiles')),
            @('LocalAppDataPrograms', (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs')))
        foreach ($candidate in $candidates) {
            if (-not $candidate[1] -or -not [System.IO.Path]::IsPathRooted($candidate[1])) { continue }
            $probe = Join-Path $candidate[1] 'Inno Setup 6\ISCC.exe'
            if ([System.IO.File]::Exists($probe)) { $IsccPath = $probe; $isccLocation = $candidate[0]; break }
        }
        if (-not $IsccPath) { throw 'ISCC.exe (Inno Setup 6) was not found. Installing Inno Setup needs the owner''s approval.' }
    }
    # Held open (read-only sharing) until ISCC has finished; closed in finally.
    $inno = Open-VerifiedInnoSetup $IsccPath
    $innoStreams = $inno.Streams
    # ISCC.exe carries no version resource, so the record names the compiler by its SHA-256.
    $isccHash = $inno.IsccSha256
    $isccPathVerified = [System.IO.Path]::GetFullPath($IsccPath)
    foreach ($file in $inno.Files) { Write-Output ('  Inno Setup {0}: {1}' -f $file.name, $file.check) }
    Write-Output "Inno Setup compiler verified ($isccLocation, $($inno.Files.Count) files held open, ISCC.exe SHA-256 $isccHash, signer $($inno.Signer))."

    $outputFull = (Resolve-RepositoryPath $OutputDir).TrimEnd('\')
    $defaultOutput = [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts\installer'))
    $publishParent = [System.IO.Path]::GetDirectoryName($canonicalPublish)
    if ((Test-PathWithin $outputFull $canonicalPublish) -or
        $outputFull.Equals($publishParent, [System.StringComparison]::OrdinalIgnoreCase) -or
        @($outputFull.Split('\') | Where-Object { $_ -match ('^(' + [regex]::Escape($stagingPrefix) + '|' + [regex]::Escape($privateTempPrefix) + ')') }).Count -gt 0) {
        throw 'The output folder must not be the publish folder, inside it, beside the manifest, or in a staging or temporary folder.'
    }

    # M2: the publish output and its manifest are the trust anchor of the staging check. Another
    # account that can write on their path could replace both together.
    $privacy = Get-PathPrivacyProblems $canonicalPublish
    if ($privacy.Count) {
        $shownPrivacy = @($privacy | Select-Object -Unique | Select-Object -First 5) -join '; '
        if (-not $AllowVersionMismatchForCompileTest) {
            throw "The publish path is writable or owned by another account ($shownPrivacy). Run powershell -NoProfile -ExecutionPolicy Bypass -File tools\security\Protect-ReleaseFolders.ps1 -Mode Apply (not elevated), publish again, then build the setup."
        }
        Write-Warning "Compile test only: the publish path is writable or owned by another account ($shownPrivacy). A shared setup is refused until tools\security\Protect-ReleaseFolders.ps1 -Mode Apply has run."
    }

    # A compile test never writes into artifacts\, neither by its given path nor by the path
    # Windows resolves it to (junction, symbolic link, short name, subst drive).
    if ($AllowVersionMismatchForCompileTest) {
        $outputResolved = Get-FinalPath $outputFull
        $artifactsResolved = if ([System.IO.Directory]::Exists($artifactsRoot)) { Get-FinalPath $artifactsRoot } else { $artifactsRoot }
        if ((Test-PathWithin $outputFull $artifactsRoot) -or (Test-PathWithin $outputResolved $artifactsRoot) -or
            (Test-PathWithin $outputResolved $artifactsResolved)) {
            throw '-AllowVersionMismatchForCompileTest is refused for any output folder in artifacts\ (also through a link or alias); give a scratch -OutputDir outside the repository''s artifacts folder.'
        }
    }

    # The binaries must carry the version the setup announces.
    $dll = Join-Path $canonicalPublish 'Launcher.App.dll'
    if (-not [System.IO.File]::Exists($dll)) { throw 'Launcher.App.dll is missing from the publish folder.' }
    $binaryVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($dll).FileVersion
    $compileTestOnly = [bool]$AllowVersionMismatchForCompileTest
    if ($binaryVersion -ne $fileVersion) {
        if (-not $AllowVersionMismatchForCompileTest) {
            throw "Launcher.App.dll has file version $binaryVersion, but the setup would say $version. Publish again (tools\packaging\Publish-Cryostation.ps1)."
        }
        Write-Warning "Compile test only: Launcher.App.dll is $binaryVersion, the setup says $version. Do not share this setup."
    } elseif ($compileTestOnly) {
        Write-Warning 'Compile test only (-AllowVersionMismatchForCompileTest): the record says compileTestOnly. Do not share this setup.'
    }

    $setupName = "Cryostation-Setup-$version.exe"
    $recordName = "Cryostation-Setup-$version.record.json"
    $setupPath = Join-Path $outputFull $setupName
    $recordPath = Join-Path $outputFull $recordName
    # L3 (security re-review): no link on the existing part of the path before anything is created
    # (CreateDirectory would follow a junction above the output folder), and again after.
    Assert-NoReparsePointOnPath $outputFull
    [void][System.IO.Directory]::CreateDirectory($outputFull)
    if (Test-ReparsePoint $outputFull) { throw 'The output folder is a junction or symbolic link.' }
    Assert-NoReparsePointOnPath $outputFull
    # L3 (final-batch review): the setup and its record must not be writable by another account,
    # also for a custom -OutputDir. A release build refuses; a compile test (never shared) warns,
    # as for the publish path. The default artifacts\installer and the C8 probe folder (a private
    # folder inside the repository) pass once Protect-ReleaseFolders -Mode Apply has run.
    $outputPrivacy = Get-OutputPrivacyProblems $outputFull
    if ($outputPrivacy.Count) {
        $shownOutput = @($outputPrivacy | Select-Object -Unique | Select-Object -First 5) -join '; '
        if (-not $AllowVersionMismatchForCompileTest) {
            throw "The output folder is writable or owned by another account ($shownOutput). Use the default artifacts\installer after tools\security\Protect-ReleaseFolders.ps1 -Mode Apply, or a private -OutputDir."
        }
        Write-Warning "Compile test only: the output folder is writable or owned by another account ($shownOutput). A shared setup is refused there."
    }
    foreach ($existing in @($setupPath, $recordPath)) {
        if ([System.IO.File]::Exists($existing) -and -not $Force) {
            throw "$([System.IO.Path]::GetFileName($existing)) already exists in the output folder. A released version never gets new bytes; use -Force only for an unreleased build."
        }
    }

    # Verify the publish folder, then stage a copy of exactly its manifest files and verify
    # the copy. ISCC reads only the copy.
    $verified = Assert-PublishMatchesManifest $canonicalPublish $canonicalManifest
    $manifestHash = $verified.Hash
    # The manifest is read once; these bytes (equal to the verified ones) are what the staging copy
    # is checked against from here on.
    $manifestInput = Read-InputFile $canonicalManifest 'The publish manifest'
    if ($manifestInput.Sha256 -ne $manifestHash) { throw 'The publish manifest changed after it was verified.' }
    if (-not [System.IO.Directory]::Exists($stagingParent)) { throw 'The local application data folder was not found.' }
    Assert-NoReparsePointOnPath $stagingParent
    $stagingCandidate = Join-Path $stagingParent ($stagingPrefix + [Guid]::NewGuid().ToString('N'))
    # Private DACL, verified (owner, rules, empty) before anything is copied into it. Only
    # after New-PrivateDirectory succeeded is the folder ours to delete in finally.
    New-PrivateDirectory $stagingCandidate
    $stagingDir = $stagingCandidate
    $stagingApp = Join-Path $stagingDir 'app'
    $stagedIss = Join-Path $stagingDir $stagedIssName
    $stagedIcon = Join-Path $stagingDir $stagedIconName
    $stagedManifest = Join-Path $stagingDir $stagedManifestName
    Write-Output "Staging folder $(Format-Path $stagingDir) created with a protected private DACL (owner and DACL verified)."
    # M2: Cryostation.iss, the icon and the manifest: exactly the bytes read and hashed above.
    Write-NewFile $stagedIss $issInput.Bytes
    Write-NewFile $stagedIcon $iconInput.Bytes
    Write-NewFile $stagedManifest $manifestInput.Bytes
    [void][System.IO.Directory]::CreateDirectory($stagingApp)
    Copy-ManifestFiles $canonicalPublish $stagingApp $verified.Files
    Assert-PrivateDirectory $stagingDir
    $staged = Assert-PublishMatchesManifest $stagingApp $stagedManifest
    if ($staged.Hash -ne $manifestHash) { throw 'The staged publish manifest differs from the verified one.' }
    $stagedInputs = @(@($stagedIss, $issInput.Sha256, 'Cryostation.iss'), @($stagedIcon, $iconInput.Sha256, 'the brand icon'), @($stagedManifest, $manifestHash, 'the publish manifest'))
    foreach ($item in $stagedInputs) {
        if ((Get-Sha256 $item[0]) -ne $item[1]) { throw "The staged copy of $($item[2]) differs from the bytes read from the repository." }
    }
    $stagedVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $stagingApp 'Launcher.App.dll')).FileVersion
    if ($stagedVersion -ne $binaryVersion) { throw "The staged Launcher.App.dll has file version $stagedVersion, the checked one $binaryVersion." }
    Write-Output "Staged and verified: Cryostation.iss (SHA-256 $($issInput.Sha256)), brand icon (SHA-256 $($iconInput.Sha256)), manifest and $(@($verified.Files).Count) publish files."

    $issHash = $issInput.Sha256
    $iconHash = $iconInput.Sha256
    $temporaryBase = "Cryostation-Setup-$version.partial-$([Guid]::NewGuid().ToString('N').Substring(0, 12))"
    $temporarySetup = Join-Path $outputFull "$temporaryBase.exe"
    $temporaryRecord = Join-Path $outputFull "$temporaryBase.record.json"
    Write-Output "Compiling $setupName from $(Format-Path $stagingDir) with ISCC (SHA-256 $isccHash) ..."
    # /Q: errors only, so the console shows no output path. ISCC reads the staged .iss, icon and
    # publish copy only (IconFile and ManifestFile are passed, so nothing is found relative to the
    # repository).
    # H1/L3 (final-batch review): ISCC starts with an explicit allow-listed environment whose
    # TEMP/TMP are the verified private folder, never this process's environment.
    Assert-PrivateTempPath $privateTempDir
    $isccEnvironment = Get-IsccEnvironment $privateTempDir
    $isccArguments = @('/Q', "/DAppVersion=$version", "/DPublishDir=$stagingApp", "/DIconFile=$stagedIcon", "/DManifestFile=$stagedManifest", "/O$outputFull", "/F$temporaryBase", $stagedIss)
    $iscc = Invoke-IsccProcess $isccPathVerified $isccArguments $isccEnvironment $privateTempDir (30 * 60 * 1000)
    if ($iscc.StandardOutput) { Write-Output $iscc.StandardOutput.TrimEnd() }
    if ($iscc.StandardError) { [Console]::Error.WriteLine($iscc.StandardError.TrimEnd()) }
    $isccExit = $iscc.ExitCode
    if ($isccExit -ne 0) { throw "ISCC failed with exit code $isccExit." }
    if (-not [System.IO.File]::Exists($temporarySetup)) { throw "ISCC did not produce $setupName." }

    # Everything ISCC read must still be what was verified before it ran.
    Assert-PrivateDirectory $stagingDir
    $stagedAfter = Assert-PublishMatchesManifest $stagingApp $stagedManifest
    if ($stagedAfter.Hash -ne $manifestHash) { throw 'The staged publish manifest changed while ISCC ran.' }
    foreach ($item in $stagedInputs) {
        if ((Get-Sha256 $item[0]) -ne $item[1]) { throw "The staged copy of $($item[2]) changed while ISCC ran." }
    }

    $setupInfo = New-Object System.IO.FileInfo $temporarySetup
    $record = [ordered]@{
        schemaVersion         = 1
        setupFile             = $setupName
        version               = $version
        fileVersion           = $fileVersion
        sha256                = Get-Sha256 $temporarySetup
        size                  = $setupInfo.Length
        builtUtc              = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture)
        manifestSha256        = $manifestHash
        manifestFileCount     = @($verified.Files).Count
        launcherAppDllVersion = $binaryVersion
        compileTestOnly       = $compileTestOnly
        releaseVersion        = $releaseVersion
        isccSha256            = $isccHash
        isccLocation          = $isccLocation
        isccSigner            = $inno.Signer
        isccFolderFiles       = $inno.Files.ToArray()
        issSha256             = $issHash
        iconSha256            = $iconHash
        compiledFromStaging   = 'iss, icon, manifest and publish files copied into a private staging folder and verified'
    }
    [System.IO.File]::WriteAllText($temporaryRecord, ($record | ConvertTo-Json -Depth 3), (New-Object System.Text.UTF8Encoding $false))

    # M1: the output must still land in the repository whose root was held from the start.
    Assert-RepositoryRootUnchanged $rootGuard
    # Only now, with every check passed, may an existing setup of this version be replaced.
    foreach ($pair in @(@($temporarySetup, $setupPath), @($temporaryRecord, $recordPath))) {
        if ([System.IO.File]::Exists($pair[1])) {
            if (-not $Force) { throw "$([System.IO.Path]::GetFileName($pair[1])) appeared in the output folder during the build." }
            [System.IO.File]::Replace($pair[0], $pair[1], [NullString]::Value)
        } else {
            [System.IO.File]::Move($pair[0], $pair[1])
        }
    }
    $temporarySetup = $null
    $temporaryRecord = $null
    if ((Get-Sha256 $setupPath) -ne $record.sha256) { throw "$setupName does not match its record after the move." }
    Write-Output "Setup: $(Format-Path $setupPath) ($($record.size) bytes, SHA-256 $($record.sha256))"
    Write-Output "Record: $(Format-Path $recordPath)"
    Assert-RepositoryRootUnchanged $rootGuard
    $exitCode = 0
} catch {
    Write-Host "Build-Setup refused: $($_.Exception.Message) (script line $($_.InvocationInfo.ScriptLineNumber))" -ForegroundColor Red
    $exitCode = 1
} finally {
    foreach ($stream in @($innoStreams)) { if ($stream) { $stream.Dispose() } }
    foreach ($leftover in @($temporarySetup, $temporaryRecord)) {
        if ($leftover -and [System.IO.File]::Exists($leftover)) {
            try { [System.IO.File]::Delete($leftover) } catch { Write-Host "Could not delete $(Format-Path $leftover): $($_.Exception.Message)" -ForegroundColor Red; $exitCode = 1 }
        }
    }
    if ($stagingDir) {
        try {
            Remove-TreeWithoutFollowingLinks $stagingDir
        } catch {
            Write-Host "Could not delete the staging folder $(Format-Path $stagingDir): $($_.Exception.Message)" -ForegroundColor Red
            $exitCode = 1
        }
    }
    if ($rootGuard) { $rootGuard.Handle.Dispose() }
    # H1: the caller's TEMP/TMP come back before the private temporary folder is deleted.
    [Environment]::SetEnvironmentVariable('TEMP', $originalTemp, 'Process')
    [Environment]::SetEnvironmentVariable('TMP', $originalTmp, 'Process')
    if ($privateTempDir) {
        try {
            Remove-TreeWithoutFollowingLinks $privateTempDir
        } catch {
            Write-Host "Could not delete the private temporary folder $(Format-Path $privateTempDir): $($_.Exception.Message)" -ForegroundColor Red
            $exitCode = 1
        }
    }
}
exit $exitCode
