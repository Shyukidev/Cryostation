[CmdletBinding()]
param(
    # Publish folder, relative to the repository root. It must stay inside the
    # git-ignored artifacts folder because it is deleted and recreated.
    [string]$OutputPath = 'artifacts\publish\Launcher.App'
)

# Reproducible framework-dependent Release publish of Launcher.App for the
# Inno Setup script (packaging\Cryostation.iss). Start it only as
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\packaging\Publish-Cryostation.ps1
# It runs a locked restore (`dotnet restore --locked-mode`, the repository's
# NuGet.Config only) and then publishes with --no-restore. It does not install,
# sign or upload anything.
#
# Security audit 2026-12-07 (V8, L1): dotnet.exe is only the Microsoft-signed
# Program Files one (64-bit PowerShell), never a PATH lookup. It runs in the
# repository root (so the repository's global.json applies) with a minimal
# allow-listed environment: no DOTNET_*, COREHOST_*, COMPlus_*, CORECLR_*,
# MSBuild*, NUGET_* or any other inherited variable that MSBuild would turn into
# a property (for example CustomBeforeMicrosoftCommonTargets), plus a fixed PATH
# and the telemetry opt-outs. Build servers are disabled; each dotnet call has a
# timeout after which its process tree is killed. Hashes use .NET SHA-256.
#
# Fix-round review 2026-12-07 (H1, M2): the build never runs in the workspace. The
# source inputs (see "Private build copy" below) are copied into a new protected
# folder under the local application data folder, the copy must hash to the
# repository's value, and restore and publish run there with fresh obj\ and bin\
# folders (the dotnet working directory is the copy's root, so its global.json
# applies). The output is copied into artifacts\publish\Launcher.App, created with
# a protected DACL (current user, SYSTEM, Administrators; nothing inherited); the
# manifest records the source-tree SHA-256. The script refuses to start while any
# folder from the repository root down to artifacts\publish can be written or is
# owned by another account (run tools\security\Protect-ReleaseFolders.ps1 -Mode
# Apply first). The private build folder is deleted afterwards, also on failure.
#
# Final-batch review 2026-12-07 (H1, M1, L4): TEMP and TMP of dotnet (and of this
# script while the private build folder exists) are <private build folder>\tmp,
# created with the same protected DACL; the user's %TEMP% can be written by other
# local accounts, and MSBuild passes compiler response files (.rsp) through it.
# The script holds a handle on the repository root from the start that does not
# share delete access (neither the root nor a folder above it can be renamed while
# it runs) and refuses to write the manifest when the root path no longer resolves
# to the same volume and file ID. Folders above the repository that another account
# could rename, re-permission or take over are reported as warnings only: changing
# the workspace ACL is the owner's decision. NuGet in locked mode compares the
# lock file's contentHash with each package's .nupkg.metadata; it does not re-hash
# the extracted package files (see "Private build copy" below).

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Get-AuthenticodeSignature from the module that ships with this powershell.exe.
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
    throw 'Start this script without PowerShell profiles: powershell -NoProfile -ExecutionPolicy Bypass -File tools\packaging\Publish-Cryostation.ps1'
}

$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..')).TrimEnd('\')
if (-not (Test-Path -LiteralPath (Join-Path $repositoryRoot 'UniversalModLauncher.sln') -PathType Leaf)) {
    throw "The repository root was not found at $repositoryRoot."
}

$dotnetExe = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'dotnet\dotnet.exe'
$restoreTimeoutSeconds = 900
$publishTimeoutSeconds = 1800
# The only inherited variables the build process gets (Windows basics and profile folders). TEMP and
# TMP are never inherited: New-CleanDotnetStartInfo sets both to the private build folder's tmp.
$keepVariables = @('SystemRoot', 'SystemDrive', 'windir', 'ComSpec', 'PATHEXT', 'USERPROFILE', 'USERNAME', 'USERDOMAIN', 'HOMEDRIVE', 'HOMEPATH', 'APPDATA', 'LOCALAPPDATA', 'ProgramData', 'ALLUSERSPROFILE', 'PUBLIC', 'ProgramFiles', 'ProgramFiles(x86)', 'ProgramW6432', 'CommonProgramFiles', 'CommonProgramFiles(x86)', 'CommonProgramW6432', 'NUMBER_OF_PROCESSORS', 'PROCESSOR_ARCHITECTURE', 'PROCESSOR_IDENTIFIER', 'PROCESSOR_LEVEL', 'PROCESSOR_REVISION', 'OS', 'COMPUTERNAME')

# dotnet.exe from Program Files only, Microsoft-signed, from a 64-bit PowerShell.
if (-not [Environment]::Is64BitProcess) { throw 'This is a 32-bit PowerShell: start the 64-bit powershell.exe.' }
if (-not [System.IO.File]::Exists($dotnetExe)) { throw 'dotnet.exe was not found in Program Files\dotnet.' }
$authenticode = Get-AuthenticodeSignature -LiteralPath $dotnetExe
if ($authenticode.Status -ne [System.Management.Automation.SignatureStatus]::Valid -or
    $null -eq $authenticode.SignerCertificate -or
    $authenticode.SignerCertificate.Subject -notmatch '(^|, )O=Microsoft Corporation(,|$)') {
    throw "dotnet.exe in Program Files\dotnet is not validly signed by Microsoft (status $($authenticode.Status))."
}

# SHA-256 through .NET directly (no module command that a module path could shadow).
function Get-Sha([string]$Path) {
    $stream = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
    try {
        $sha = [System.Security.Cryptography.SHA256]::Create()
        try { return ([BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-', '').ToLowerInvariant() } finally { $sha.Dispose() }
    } finally { $stream.Dispose() }
}

# One Windows command-line argument per element (the quoting rules dotnet parses with).
function ConvertTo-ArgumentString([string[]]$Arguments) {
    $parts = New-Object System.Collections.Generic.List[string]
    foreach ($argument in $Arguments) {
        $a = [string]$argument
        if ($a.Length -gt 0 -and $a -notmatch '[\s"]') { $parts.Add($a); continue }
        $builder = New-Object System.Text.StringBuilder
        [void]$builder.Append('"')
        $slashes = 0
        foreach ($c in $a.ToCharArray()) {
            if ($c -eq [char]92) { $slashes++; continue }
            if ($c -eq [char]34) { [void]$builder.Append([char]92, 2 * $slashes + 1); [void]$builder.Append([char]34); $slashes = 0; continue }
            if ($slashes) { [void]$builder.Append([char]92, $slashes); $slashes = 0 }
            [void]$builder.Append($c)
        }
        if ($slashes) { [void]$builder.Append([char]92, 2 * $slashes) }
        [void]$builder.Append('"')
        $parts.Add($builder.ToString())
    }
    return ($parts -join ' ')
}

# Final-batch review H1: the ProcessStartInfo for the verified dotnet.exe in $WorkingDirectory
# (the private build copy's root, so its global.json applies) with only the
# allow-listed variables, TEMP and TMP set to $TempDirectory (never the user's %TEMP%, which other
# local accounts can write), a fixed PATH and the telemetry opt-outs. $TempDirectory must be an
# existing folder (not a link) directly inside $WorkingDirectory: New-PrivateTempDirectory's.
function New-CleanDotnetStartInfo([string[]]$Arguments, [string]$WorkingDirectory, [string]$TempDirectory) {
    if ([string]::IsNullOrEmpty($WorkingDirectory) -or [string]::IsNullOrEmpty($TempDirectory)) { throw 'The build temp folder is not set; nothing was built.' }
    $work = [System.IO.Path]::GetFullPath($WorkingDirectory).TrimEnd('\')
    $temp = [System.IO.Path]::GetFullPath($TempDirectory).TrimEnd('\')
    if (-not [System.IO.Directory]::Exists($temp) -or (Test-IsLink $temp) -or -not ([System.IO.Path]::GetDirectoryName($temp) -ieq $work)) {
        throw 'The build temp folder must be an existing folder directly inside the private build folder; nothing was built.'
    }
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $DotnetExe
    $psi.Arguments = ConvertTo-ArgumentString $Arguments
    $psi.UseShellExecute = $false
    $psi.WorkingDirectory = $work
    $psi.EnvironmentVariables.Clear()
    foreach ($name in $keepVariables) {
        if ($name -eq 'TEMP' -or $name -eq 'TMP') { continue }
        $value = [Environment]::GetEnvironmentVariable($name, [EnvironmentVariableTarget]::Process)
        if (-not [string]::IsNullOrEmpty($value)) { $psi.EnvironmentVariables[$name] = $value }
    }
    $psi.EnvironmentVariables['TEMP'] = $temp
    $psi.EnvironmentVariables['TMP'] = $temp
    $system = [Environment]::SystemDirectory
    $psi.EnvironmentVariables['PATH'] = (@([System.IO.Path]::GetDirectoryName($DotnetExe), $system, [Environment]::GetFolderPath('Windows'), (Join-Path $system 'Wbem'), (Join-Path $system 'WindowsPowerShell\v1.0')) -join ';')
    $psi.EnvironmentVariables['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $psi.EnvironmentVariables['DOTNET_NOLOGO'] = '1'
    $psi.EnvironmentVariables['DOTNET_SKIP_FIRST_TIME_EXPERIENCE'] = '1'
    $psi.EnvironmentVariables['DOTNET_ADD_GLOBAL_TOOLS_TO_PATH'] = '0'
    $psi.EnvironmentVariables['DOTNET_GENERATE_ASPNET_CERTIFICATE'] = '0'
    $psi.EnvironmentVariables['AVALONIA_TELEMETRY_OPTOUT'] = '1'
    $psi.EnvironmentVariables['MSBUILDDISABLENODEREUSE'] = '1'
    return $psi
}

# Runs New-CleanDotnetStartInfo's process; kills the process tree after $TimeoutSeconds. Returns
# the exit code (-1 = timed out).
function Invoke-CleanDotnet([string[]]$Arguments, [int]$TimeoutSeconds, [string]$WorkingDirectory, [string]$TempDirectory) {
    $psi = New-CleanDotnetStartInfo $Arguments $WorkingDirectory $TempDirectory
    $system = [Environment]::SystemDirectory
    $process = [System.Diagnostics.Process]::Start($psi)
    try {
        if ($process.WaitForExit($TimeoutSeconds * 1000)) { $process.WaitForExit(); return $process.ExitCode }
        $kill = New-Object System.Diagnostics.ProcessStartInfo
        $kill.FileName = Join-Path $system 'taskkill.exe'
        $kill.Arguments = '/PID ' + $process.Id + ' /T /F'
        $kill.UseShellExecute = $false
        $kill.CreateNoWindow = $true
        $killer = [System.Diagnostics.Process]::Start($kill)
        $null = $killer.WaitForExit(15000)
        $killer.Dispose()
        try { if (-not $process.HasExited) { $process.Kill() } } catch { }
        return -1
    } finally { $process.Dispose() }
}

$artifactsRoot = [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts')).TrimEnd('\') + '\'
$publishRoot = [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot $OutputPath)).TrimEnd('\')
if (-not $publishRoot.StartsWith($artifactsRoot, [System.StringComparison]::OrdinalIgnoreCase) -or
    $publishRoot.Length -le $artifactsRoot.Length) {
    throw "The publish folder must be inside $artifactsRoot (got $publishRoot)."
}

# The manifest lives beside, never inside, the packaged folder:
# artifacts\publish\Launcher.App -> artifacts\publish\Launcher.App.manifest.json.
$manifestPath = $publishRoot + '.manifest.json'

# Throws when any existing component from artifacts\ down to $Path is a junction,
# symbolic link or other reparse point. File.GetAttributes reads the attributes of
# the final component itself, so a dangling link is still seen (Test-Path returns
# False for one in Windows PowerShell 5.1). The walk is top-down: once a component
# is absent, nothing deeper can exist and probing stops.
function Assert-NoReparsePointOnPath([string]$Path) {
    $chain = New-Object System.Collections.Generic.List[string]
    $probe = $Path
    while ($probe.Length -ge ($artifactsRoot.Length - 1)) {
        $chain.Insert(0, $probe)
        $parent = [System.IO.Path]::GetDirectoryName($probe)
        if ([string]::IsNullOrEmpty($parent) -or $parent -eq $probe) { break }
        $probe = $parent
    }
    foreach ($component in $chain) {
        try {
            $attributes = [System.IO.File]::GetAttributes($component)
        } catch [System.IO.FileNotFoundException], [System.IO.DirectoryNotFoundException] {
            return
        }
        if ($attributes -band [System.IO.FileAttributes]::ReparsePoint) {
            throw "Refusing to use $component because it is a junction or symbolic link."
        }
    }
}

# Throws when $Root or anything below it is a reparse point. It never descends
# into one: each directory is checked before it is enumerated.
function Assert-NoReparsePointBelow([string]$Root) {
    $pending = New-Object System.Collections.Generic.Stack[string]
    $pending.Push($Root)
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        if ([System.IO.File]::GetAttributes($directory) -band [System.IO.FileAttributes]::ReparsePoint) {
            throw "Refusing the publish output because $directory is a junction or symbolic link."
        }
        foreach ($file in [System.IO.Directory]::GetFiles($directory)) {
            if ([System.IO.File]::GetAttributes($file) -band [System.IO.FileAttributes]::ReparsePoint) {
                throw "Refusing the publish output because $file is a symbolic link or other reparse point."
            }
        }
        foreach ($child in [System.IO.Directory]::GetDirectories($directory)) {
            $pending.Push($child)
        }
    }
}


# --- Private build copy (fix-round review H1/M2) ----------------------------------------------
# MSBuild imports obj\*.props/*.targets of every project and reuses obj\ and bin\ intermediates,
# and the workspace may be writable by other local accounts. So the build never runs in the
# workspace: exactly the source inputs below are read once, written into a new folder
# <local application data>\cryostation-build-<32 hex> with a protected DACL, the copy must hash to
# the same value as the repository (sourceHashVersion 2 rules, as Pin-SignerBuild.ps1), and restore
# and publish run in the copy with fresh obj\ and bin\ folders. NuGet packages come from the user's
# global packages folder (%USERPROFILE%\.nuget\packages). In locked mode NuGet compares the
# contentHash recorded in the copied packages.lock.json files with the hash stored in each
# package's .nupkg.metadata file; it does not re-hash the extracted package files, so that folder
# (other local accounts can at most read it) is trusted as it is.
#
# Source inputs: every file below the projects Launcher.App builds (each project's own top-level
# bin\ and obj\ excluded), the auto-imported build files from their parent folders up to the
# repository root, and THIRD-PARTY-NOTICES.txt (linked into the output by Launcher.App.csproj).
$projectDirs = @('src\Launcher.App', 'src\Launcher.Core', 'src\Launcher.Infrastructure', 'src\Launcher.Catalog', 'src\Launcher.Installers')
$extraRootFiles = @('THIRD-PARTY-NOTICES.txt')
$autoImportNames = @('Directory.Build.props', 'Directory.Build.targets', 'Directory.Build.rsp', 'Directory.Packages.props', 'Directory.Solution.props', 'Directory.Solution.targets', 'NuGet.Config', 'global.json')
$sourceHashVersion = 2
$buildFolderPrefix = 'cryostation-build-'
$allowedSids = @([System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value, 'S-1-5-18', 'S-1-5-32-544')
# Write-capable bits of an allow rule (as tools\security\Protect-ReleaseFolders.ps1).
$writeMask = [int64](0x2 -bor 0x4 -bor 0x10 -bor 0x40 -bor 0x100 -bor 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x10000000 -bor 0x40000000)

function Test-IsLink([string]$Path) {
    return (([System.IO.File]::GetAttributes($Path) -band [System.IO.FileAttributes]::ReparsePoint) -ne 0)
}

function Get-BytesSha([byte[]]$Bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash($Bytes))).Replace('-', '').ToLowerInvariant() } finally { $sha.Dispose() }
}

# Every file below $Dir, never descending into a reparse point; reparse points go to $Links.
function Get-FilesBelow([string]$Dir, [string]$Base, [System.Collections.Generic.List[string]]$Links) {
    $files = New-Object System.Collections.Generic.List[string]
    $pending = New-Object System.Collections.Generic.Stack[string]
    $pending.Push($Dir)
    while ($pending.Count -gt 0) {
        $current = $pending.Pop()
        foreach ($file in [System.IO.Directory]::GetFiles($current)) {
            if (Test-IsLink $file) { $Links.Add($file.Substring($Base.Length + 1)); continue }
            $files.Add($file)
        }
        foreach ($child in [System.IO.Directory]::GetDirectories($current)) {
            if (Test-IsLink $child) { $Links.Add($child.Substring($Base.Length + 1)); continue }
            $pending.Push($child)
        }
    }
    return , $files
}

function Get-AutoImportFiles([string]$Dir) {
    $found = New-Object System.Collections.Generic.List[string]
    if (-not [System.IO.Directory]::Exists($Dir)) { return , $found }
    foreach ($file in [System.IO.Directory]::GetFiles($Dir)) {
        $name = [System.IO.Path]::GetFileName($file)
        foreach ($wanted in $autoImportNames) { if ($name -ieq $wanted) { $found.Add($file) } }
    }
    return , $found
}

# Auto-imported build files (and, with -AnalyzerConfig, .editorconfig/.globalconfig) in the folders
# above $Root, and files in the per-user MSBuild extension folder: both would change the build
# without being part of the hashed inputs.
function Get-BuildEnvironmentProblems([string]$Root, [string]$Label, [switch]$AnalyzerConfig) {
    $problems = New-Object System.Collections.Generic.List[string]
    $dir = [System.IO.Path]::GetDirectoryName($Root)
    while (-not [string]::IsNullOrEmpty($dir)) {
        foreach ($file in (Get-AutoImportFiles $dir)) { $problems.Add("auto-imported build file above ${Label}: $([System.IO.Path]::GetFileName($file)) in a parent folder") }
        if ($AnalyzerConfig) {
            foreach ($name in @('.editorconfig', '.globalconfig')) {
                if ([System.IO.File]::Exists((Join-Path $dir $name))) { $problems.Add("$name in a folder above $Label") }
            }
        }
        $parent = [System.IO.Path]::GetDirectoryName($dir)
        if ([string]::IsNullOrEmpty($parent) -or $parent -eq $dir) { break }
        $dir = $parent
    }
    $userMsbuild = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Microsoft\MSBuild'
    if ([System.IO.Directory]::Exists($userMsbuild) -and [System.IO.Directory]::GetFiles($userMsbuild, '*', [System.IO.SearchOption]::AllDirectories).Count) {
        $problems.Add('the per-user MSBuild extension folder (local application data\Microsoft\MSBuild) holds files that MSBuild imports')
    }
    return , $problems
}

# sourceHashVersion 2 over the inputs below $Root (the repository or the private copy). Returns
# Hash, Count, Problems (reparse points, missing inputs) and Files (paths relative to $Root).
function Get-SourceTreeHash([string]$Root) {
    $lines = New-Object System.Collections.Generic.List[string]
    $links = New-Object System.Collections.Generic.List[string]
    $relFiles = New-Object System.Collections.Generic.List[string]
    $problems = New-Object System.Collections.Generic.List[string]
    $seenDirs = @{}
    foreach ($projectDir in $projectDirs) {
        $full = Join-Path $Root $projectDir
        if (-not [System.IO.Directory]::Exists($full)) { $problems.Add("input folder $projectDir is missing"); continue }
        $prefix = $projectDir.ToLowerInvariant().Replace('\', '/') + '/'
        foreach ($file in (Get-FilesBelow $full $Root $links)) {
            $rel = $file.Substring($Root.Length + 1).ToLowerInvariant().Replace('\', '/')
            if ($rel.StartsWith($prefix + 'bin/', [System.StringComparison]::Ordinal) -or $rel.StartsWith($prefix + 'obj/', [System.StringComparison]::Ordinal)) { continue }
            $lines.Add($rel + ' ' + (Get-Sha $file))
            $relFiles.Add($file.Substring($Root.Length + 1))
        }
        $dir = [System.IO.Path]::GetDirectoryName($full)
        while ($dir.Length -ge $Root.Length) {
            if (-not $seenDirs.ContainsKey($dir)) {
                $seenDirs[$dir] = $true
                foreach ($file in (Get-AutoImportFiles $dir)) {
                    if (Test-IsLink $file) { $links.Add($file.Substring($Root.Length + 1)); continue }
                    $lines.Add($file.Substring($Root.Length + 1).ToLowerInvariant().Replace('\', '/') + ' ' + (Get-Sha $file))
                    $relFiles.Add($file.Substring($Root.Length + 1))
                }
            }
            if ($dir -eq $Root) { break }
            $dir = [System.IO.Path]::GetDirectoryName($dir)
        }
    }
    foreach ($name in $extraRootFiles) {
        $file = Join-Path $Root $name
        if (-not [System.IO.File]::Exists($file)) { $problems.Add("input file $name is missing"); continue }
        if (Test-IsLink $file) { $links.Add($name); continue }
        $lines.Add($name.ToLowerInvariant().Replace('\', '/') + ' ' + (Get-Sha $file))
        $relFiles.Add($name)
    }
    foreach ($link in $links) { $problems.Add("reparse point (junction or link) in the source inputs: $link") }
    $sorted = @($lines | Sort-Object -Unique)
    $hash = Get-BytesSha ([System.Text.Encoding]::UTF8.GetBytes(($sorted -join "`n")))
    return [pscustomobject]@{ Hash = $hash; Count = $sorted.Count; Problems = $problems; Files = $relFiles }
}

# Every ProjectReference of the listed projects must point to a listed project (otherwise the copy
# would miss sources the build needs, or the build would read them from the workspace).
function Get-ProjectReferenceProblems([string]$Root) {
    $problems = New-Object System.Collections.Generic.List[string]
    $listed = @($projectDirs | ForEach-Object { [System.IO.Path]::GetFullPath((Join-Path $Root $_)).TrimEnd('\') })
    foreach ($projectDir in $projectDirs) {
        $dir = Join-Path $Root $projectDir
        foreach ($csproj in [System.IO.Directory]::GetFiles($dir, '*.csproj')) {
            [xml]$xml = [System.IO.File]::ReadAllText($csproj)
            foreach ($node in @($xml.SelectNodes('//*[local-name()="ProjectReference"]'))) {
                $include = [string]$node.GetAttribute('Include')
                $target = [System.IO.Path]::GetFullPath((Join-Path $dir $include))
                $targetDir = [System.IO.Path]::GetDirectoryName($target).TrimEnd('\')
                if (-not ($listed | Where-Object { $_ -ieq $targetDir })) { $problems.Add("$projectDir references a project outside the copied inputs: $include") }
            }
        }
    }
    return , $problems
}

# Creates $Path (which must not exist) with a protected DACL (owner and full control: the current
# user; full control: SYSTEM and Administrators; nothing inherited) and verifies it: owner, exactly
# those rules, no link, empty. Throws otherwise.
function New-ProtectedDirectory([string]$Path) {
    if ([System.IO.Directory]::Exists($Path) -or [System.IO.File]::Exists($Path)) { throw "$([System.IO.Path]::GetFileName($Path)) already exists; nothing was published." }
    $user = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
    $security = New-Object System.Security.AccessControl.DirectorySecurity
    $security.SetOwner($user)
    $security.SetAccessRuleProtection($true, $false)
    $inherit = [System.Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    foreach ($sid in $allowedSids) {
        $rule = New-Object System.Security.AccessControl.FileSystemAccessRule ((New-Object System.Security.Principal.SecurityIdentifier $sid), [System.Security.AccessControl.FileSystemRights]::FullControl, $inherit, [System.Security.AccessControl.PropagationFlags]::None, [System.Security.AccessControl.AccessControlType]::Allow)
        $security.AddAccessRule($rule)
    }
    $null = [System.IO.Directory]::CreateDirectory($Path, $security)
    $acl = [System.IO.Directory]::GetAccessControl($Path)
    $others = @($acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]) | Where-Object { $allowedSids -notcontains $_.IdentityReference.Value -or $_.IsInherited })
    if ($acl.GetOwner([System.Security.Principal.SecurityIdentifier]).Value -ne $user.Value -or -not $acl.AreAccessRulesProtected -or $others.Count -or
        (Test-IsLink $Path) -or @([System.IO.Directory]::GetFileSystemEntries($Path)).Count) {
        throw "The new folder $([System.IO.Path]::GetFileName($Path)) did not get the protected DACL (or is a link or not empty); nothing was published."
    }
}

# --- Final-batch review H1: private TEMP/TMP --------------------------------------------------
# MSBuild writes compiler response files (.rsp) to %TEMP%\MSBuildTemp<random> and the compiler
# reads them back; NuGet uses %TEMP%\NuGetScratch. The user's %TEMP% can be written by other local
# accounts, so the build gets <private build folder>\tmp instead: created by New-ProtectedDirectory
# (protected DACL: current user, SYSTEM, Administrators; nothing inherited; verified).
function New-PrivateTempDirectory([string]$BuildRoot) {
    $tmp = Join-Path $BuildRoot.TrimEnd('\') 'tmp'
    New-ProtectedDirectory $tmp
    return $tmp
}

# This script's own TEMP/TMP point at the private temp folder while it exists (.NET's GetTempPath
# reads them on every call); Restore-ProcessTemp puts the previous values back.
$script:savedTempValues = $null
function Set-ProcessTemp([string]$TempDirectory) {
    if ($null -eq $script:savedTempValues) { $script:savedTempValues = @{ TEMP = $env:TEMP; TMP = $env:TMP } }
    $env:TEMP = $TempDirectory
    $env:TMP = $TempDirectory
}
function Restore-ProcessTemp {
    if ($null -eq $script:savedTempValues) { return }
    $env:TEMP = $script:savedTempValues['TEMP']
    $env:TMP = $script:savedTempValues['TMP']
    $script:savedTempValues = $null
}

# --- Final-batch review M1: repository root identity ------------------------------------------
# Another account that may rename the repository root or a folder above it could put a different
# tree in place between the checks and the build. The run therefore holds a handle on the root
# (CreateFileW, FILE_FLAG_BACKUP_SEMANTICS, GENERIC_READ, share Read|Write but not Delete): while it
# is open, neither the root nor any folder above it can be renamed or deleted. Its volume serial
# number and file ID (GetFileInformationByHandle) are compared with a fresh open of the root path
# at the end. The P/Invoke is emitted in memory (Reflection.Emit), never compiled through %TEMP%
# as Add-Type would.
$script:directoryHandleApi = $null
function Get-DirectoryHandleApi {
    if ($null -ne $script:directoryHandleApi) { return $script:directoryHandleApi }
    $assemblyName = New-Object System.Reflection.AssemblyName ('CryostationDirectoryHandle' + [Guid]::NewGuid().ToString('N'))
    $assembly = [AppDomain]::CurrentDomain.DefineDynamicAssembly($assemblyName, [System.Reflection.Emit.AssemblyBuilderAccess]::Run)
    $module = $assembly.DefineDynamicModule($assemblyName.Name)
    $type = $module.DefineType('CryostationDirectoryHandle.Native', [System.Reflection.TypeAttributes]'Public, Class, Abstract, Sealed')
    $dllImport = [System.Runtime.InteropServices.DllImportAttribute]
    $fields = [System.Reflection.FieldInfo[]]@($dllImport.GetField('SetLastError'), $dllImport.GetField('CharSet'), $dllImport.GetField('ExactSpelling'))
    $values = [object[]]@($true, [System.Runtime.InteropServices.CharSet]::Unicode, $true)
    $attributes = [System.Reflection.MethodAttributes]'Public, Static, HideBySig, PinvokeImpl'
    $safeHandle = [Microsoft.Win32.SafeHandles.SafeFileHandle]
    $create = $type.DefineMethod('CreateFileW', $attributes, $safeHandle, [Type[]]@([string], [uint32], [uint32], [IntPtr], [uint32], [uint32], [IntPtr]))
    $create.SetCustomAttribute((New-Object System.Reflection.Emit.CustomAttributeBuilder -ArgumentList $dllImport.GetConstructor([Type[]]@([string])), ([object[]]@('kernel32.dll')), $fields, $values))
    $info = $type.DefineMethod('GetFileInformationByHandle', $attributes, [bool], [Type[]]@($safeHandle, [byte[]]))
    $null = $info.DefineParameter(2, [System.Reflection.ParameterAttributes]'In, Out', 'information')
    $info.SetCustomAttribute((New-Object System.Reflection.Emit.CustomAttributeBuilder -ArgumentList $dllImport.GetConstructor([Type[]]@([string])), ([object[]]@('kernel32.dll')), $fields, $values))
    $finalPath = $type.DefineMethod('GetFinalPathNameByHandleW', $attributes, [uint32], [Type[]]@($safeHandle, [System.Text.StringBuilder], [uint32], [uint32]))
    $finalPath.SetCustomAttribute((New-Object System.Reflection.Emit.CustomAttributeBuilder -ArgumentList $dllImport.GetConstructor([Type[]]@([string])), ([object[]]@('kernel32.dll')), $fields, $values))
    $script:directoryHandleApi = $type.CreateType()
    return $script:directoryHandleApi
}

# Opens $Path itself (FILE_FLAG_OPEN_REPARSE_POINT: a junction is opened, not followed). -Hold:
# GENERIC_READ with share Read|Write (no Delete), which blocks a rename of the folder and of every
# folder above it while the handle is open. Without -Hold: attributes only, sharing everything.
function Open-DirectoryIdentityHandle([string]$Path, [switch]$Hold) {
    $api = Get-DirectoryHandleApi
    $access = if ($Hold) { [uint32]2147483648 } else { [uint32]0x80 }
    $share = if ($Hold) { [uint32]3 } else { [uint32]7 }
    $handle = $api::CreateFileW($Path, $access, $share, [IntPtr]::Zero, [uint32]3, [uint32](0x02000000 -bor 0x00200000), [IntPtr]::Zero)
    if ($null -eq $handle -or $handle.IsInvalid) {
        $code = [System.Runtime.InteropServices.Marshal]::GetLastWin32Error()
        if ($null -ne $handle) { $handle.Dispose() }
        throw "The repository root could not be opened (Win32 error $code); close programs that hold it open for deletion and run again."
    }
    return $handle
}

# Attributes, volume serial number and file ID of an open handle (BY_HANDLE_FILE_INFORMATION:
# attributes at 0, volume serial at 28, file index high/low at 44/48).
function Get-DirectoryIdentity($Handle) {
    $api = Get-DirectoryHandleApi
    $buffer = New-Object byte[] 52
    if (-not $api::GetFileInformationByHandle($Handle, $buffer)) {
        throw "The repository root's file ID could not be read (Win32 error $([System.Runtime.InteropServices.Marshal]::GetLastWin32Error()))."
    }
    $volume = [BitConverter]::ToUInt32($buffer, 28)
    $high = [BitConverter]::ToUInt32($buffer, 44)
    $low = [BitConverter]::ToUInt32($buffer, 48)
    return [pscustomobject]@{ Attributes = [BitConverter]::ToUInt32($buffer, 0); Id = ('{0:x8}:{1:x8}{2:x8}' -f $volume, $high, $low) }
}

# The path an open handle resolves to (GetFinalPathNameByHandleW, FILE_NAME_NORMALIZED |
# VOLUME_NAME_DOS), without the \\?\ or \\?\UNC\ prefix. Every junction, symbolic link, 8.3 short
# name and substituted drive on the way to the folder is resolved, not only the last component.
function Get-DirectoryFinalPath($Handle) {
    $api = Get-DirectoryHandleApi
    $buffer = New-Object System.Text.StringBuilder 32768
    $length = $api::GetFinalPathNameByHandleW($Handle, $buffer, [uint32]$buffer.Capacity, [uint32]0)
    if ($length -eq 0 -or $length -ge $buffer.Capacity) {
        throw "The repository root's final path could not be read (Win32 error $([System.Runtime.InteropServices.Marshal]::GetLastWin32Error()))."
    }
    $text = $buffer.ToString()
    if ($text.StartsWith('\\?\UNC\', [System.StringComparison]::Ordinal)) { return '\\' + $text.Substring(8) }
    if ($text.StartsWith('\\?\', [System.StringComparison]::Ordinal)) { return $text.Substring(4) }
    return $text
}

# Opens and holds the repository root for the run. Refuses a root that is not a plain folder, and a
# root whose held handle resolves to another path (a junction or link above it, a short name or a
# substituted drive): FILE_FLAG_OPEN_REPARSE_POINT only stops the last component being followed.
# Returns Path, Handle and Id (volume serial number and file ID).
function Open-RepositoryRootIdentity([string]$Path) {
    $handle = Open-DirectoryIdentityHandle $Path -Hold
    try {
        $final = (Get-DirectoryFinalPath $handle).TrimEnd('\')
        if (-not $final.Equals([System.IO.Path]::GetFullPath($Path).TrimEnd('\'), [System.StringComparison]::OrdinalIgnoreCase)) {
            throw 'The repository root is reached through a junction, link, short name or substituted drive; run the script from its real path. Nothing was done.'
        }
        $identity = Get-DirectoryIdentity $handle
        if (($identity.Attributes -band 0x10) -eq 0 -or ($identity.Attributes -band 0x400) -ne 0) {
            throw 'The repository root is not a plain folder (it is a file, junction or link); nothing was done.'
        }
    } catch {
        $handle.Dispose()
        throw
    }
    return [pscustomobject]@{ Path = $Path; Handle = $handle; Id = $identity.Id }
}

# True when the held handle is still open and the root path still resolves to the folder it holds
# (same volume serial number and file ID).
function Test-RepositoryRootIdentity($Identity) {
    if ($null -eq $Identity -or $null -eq $Identity.Handle -or $Identity.Handle.IsClosed -or $Identity.Handle.IsInvalid) { return $false }
    try {
        $held = Get-DirectoryIdentity $Identity.Handle
        $probe = Open-DirectoryIdentityHandle $Identity.Path
        try { $now = Get-DirectoryIdentity $probe } finally { $probe.Dispose() }
    } catch { return $false }
    return ($held.Id -ceq $Identity.Id -and $now.Id -ceq $Identity.Id -and ($now.Attributes -band 0x400) -eq 0)
}

function Close-RepositoryRootIdentity($Identity) {
    if ($null -ne $Identity -and $null -ne $Identity.Handle) { $Identity.Handle.Dispose() }
}

# The folders above the repository root (up to the drive root) are outside the privacy chain:
# changing the workspace ACL is the owner's decision. Lists, as warnings, each one that another
# principal owns or on which an allow rule that applies to the folder itself gives another
# principal DELETE, DELETE_CHILD (of the folder below), WRITE_DAC, WRITE_OWNER or GENERIC_ALL.
# The held root handle blocks the rename such rights would allow while a run lasts. TrustedInstaller
# (the Windows servicing account that owns the system drive's root) is accepted as an owner here.
function Get-AncestorControlWarnings([string]$Root) {
    $warnings = New-Object System.Collections.Generic.List[string]
    $mask = [int64](0x40 -bor 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x10000000)
    $owners = @($allowedSids) + @('S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
    $sections = [System.Security.AccessControl.AccessControlSections]'Owner, Access'
    $dir = [System.IO.Path]::GetDirectoryName($Root.TrimEnd('\'))
    $level = 1
    while (-not [string]::IsNullOrEmpty($dir)) {
        $label = "the folder $level level(s) above the repository root"
        $acl = $null
        if ([System.IO.Directory]::Exists($dir)) {
            try { $acl = [System.IO.Directory]::GetAccessControl($dir, $sections) } catch { $warnings.Add("the permissions of $label could not be read") }
        }
        if ($null -ne $acl) {
            $owner = $acl.GetOwner([System.Security.Principal.SecurityIdentifier])
            $ownerSid = if ($null -eq $owner) { '' } else { $owner.Value }
            if ($owners -notcontains $ownerSid) { $warnings.Add("$label is owned by another account ($ownerSid)") }
            # A volume root cannot be renamed or deleted, so DELETE on it is harmless; the other rights still count.
            $ruleMask = if ([string]::IsNullOrEmpty([System.IO.Path]::GetDirectoryName($dir))) { $mask -band (-bnot [int64]0x10000) } else { $mask }
            foreach ($rule in $acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier])) {
                if ($rule.AccessControlType -ne [System.Security.AccessControl.AccessControlType]::Allow) { continue }
                if (($rule.PropagationFlags -band [System.Security.AccessControl.PropagationFlags]::InheritOnly) -ne 0) { continue }
                $sid = $rule.IdentityReference.Value
                if ($allowedSids -contains $sid) { continue }
                if (([int64]$rule.FileSystemRights -band $ruleMask) -ne 0) { $warnings.Add("$label lets another principal ($sid) delete or rename it or change its permissions or owner") }
            }
        }
        $parent = [System.IO.Path]::GetDirectoryName($dir)
        if ([string]::IsNullOrEmpty($parent) -or $parent -eq $dir) { break }
        $dir = $parent
        $level++
    }
    return , $warnings
}

# Problems of one existing folder: an owner other than the current user, SYSTEM or Administrators,
# or an allow rule (inherited or not) that lets any other principal write.
function Get-OtherWriterProblems([string]$Path, [string]$Label) {
    $problems = New-Object System.Collections.Generic.List[string]
    $sections = [System.Security.AccessControl.AccessControlSections]'Owner, Access'
    $acl = [System.IO.Directory]::GetAccessControl($Path, $sections)
    $owner = $acl.GetOwner([System.Security.Principal.SecurityIdentifier]).Value
    if ($allowedSids -notcontains $owner) { $problems.Add("$Label is owned by another account ($owner)") }
    foreach ($rule in $acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -ne [System.Security.AccessControl.AccessControlType]::Allow) { continue }
        $sid = $rule.IdentityReference.Value
        if ($allowedSids -contains $sid) { continue }
        if (([int64]$rule.FileSystemRights -band $writeMask) -ne 0) { $problems.Add("$Label lets another principal write ($sid)") }
    }
    return , $problems
}

# M2: the folders from the repository root down to $Folder (those that exist) must not be writable
# or owned by another account: otherwise one could replace the publish output and its manifest
# together, or rename a folder on the way and put its own in place.
function Get-PathPrivacyProblems([string]$Folder) {
    $problems = New-Object System.Collections.Generic.List[string]
    $chain = New-Object System.Collections.Generic.List[string]
    $probe = $Folder.TrimEnd('\')
    while ($probe.Length -ge $repositoryRoot.Length) {
        $chain.Insert(0, $probe)
        if ($probe -eq $repositoryRoot) { break }
        $probe = [System.IO.Path]::GetDirectoryName($probe)
    }
    foreach ($dir in $chain) {
        if (-not [System.IO.Directory]::Exists($dir)) { break }
        $label = if ($dir -eq $repositoryRoot) { 'the repository root' } else { $dir.Substring($repositoryRoot.Length + 1) }
        foreach ($p in (Get-OtherWriterProblems $dir $label)) { $problems.Add($p) }
    }
    return , $problems
}

# Deletes the private build folder: only a folder directly in the local application data folder
# named cryostation-build-<32 hex>. Directory.Delete removes a link itself, never its target.
function Remove-PrivateBuildFolder([string]$Path) {
    if ([string]::IsNullOrEmpty($Path) -or -not [System.IO.Directory]::Exists($Path)) { return }
    $local = ([Environment]::GetFolderPath('LocalApplicationData')).TrimEnd('\')
    if (-not ([System.IO.Path]::GetDirectoryName($Path) -eq $local -and [System.IO.Path]::GetFileName($Path) -match ('^' + [regex]::Escape($buildFolderPrefix) + '[0-9a-f]{32}$'))) {
        Write-Warning 'Refused to delete a folder that is not a private build folder.'
        return
    }
    try {
        if (Test-IsLink $Path) { [System.IO.Directory]::Delete($Path) } else { [System.IO.Directory]::Delete($Path, $true) }
    } catch {
        Write-Warning "The private build folder $([System.IO.Path]::GetFileName($Path)) could not be deleted: delete it by hand from your local application data folder."
    }
}

# Hashes the repository's inputs, copies exactly those files (each read once, written CreateNew)
# into a new protected folder and checks that the copy hashes to the same value and holds no bin\
# or obj\ folder. Returns Root (the caller deletes it) and Source; throws (and deletes the folder).
function New-PrivateSourceCopy {
    $local = [Environment]::GetFolderPath('LocalApplicationData')
    if ([string]::IsNullOrEmpty($local) -or -not [System.IO.Directory]::Exists($local)) { throw 'The local application data folder was not found; nothing was published.' }
    $source = Get-SourceTreeHash $repositoryRoot
    if ($source.Problems.Count) { throw ('The source inputs are incomplete or hold a link: ' + ($source.Problems -join '; ')) }
    $root = Join-Path $local.TrimEnd('\') ($buildFolderPrefix + [Guid]::NewGuid().ToString('N'))
    New-ProtectedDirectory $root
    try {
        foreach ($rel in $source.Files) {
            $from = Join-Path $repositoryRoot $rel
            if (Test-IsLink $from) { throw "Source input became a link while copying: $rel" }
            [byte[]]$bytes = [System.IO.File]::ReadAllBytes($from)
            $to = Join-Path $root $rel
            $folder = [System.IO.Path]::GetDirectoryName($to)
            if (-not [System.IO.Directory]::Exists($folder)) { $null = [System.IO.Directory]::CreateDirectory($folder) }
            $stream = New-Object System.IO.FileStream ($to, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
            try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
        }
        $copy = Get-SourceTreeHash $root
        if ($copy.Problems.Count -or $copy.Hash -ne $source.Hash -or $copy.Count -ne $source.Count) {
            throw 'The private copy does not hash to the source inputs (a file changed while it was copied); nothing was published.'
        }
        foreach ($projectDir in $projectDirs) {
            foreach ($name in @('bin', 'obj')) {
                $output = Join-Path (Join-Path $root $projectDir) $name
                if ([System.IO.Directory]::Exists($output) -or [System.IO.File]::Exists($output)) { throw "The private copy holds $projectDir\$name; nothing was published." }
            }
        }
        $references = Get-ProjectReferenceProblems $root
        if ($references.Count) { throw ($references -join '; ') }
    } catch {
        Remove-PrivateBuildFolder $root
        throw
    }
    return [pscustomobject]@{ Root = $root; Source = $source }
}

# Dot-sourcing defines the functions without publishing anything (used by isolated tests).
if ($MyInvocation.InvocationName -eq '.') { return }

# M1 (final-batch review): hold the repository root from the start (no rename of it or of a
# folder above it while this runs); its file ID is compared with the root path before the manifest
# is written. The handle is released when the script's process ends.
$rootIdentity = Open-RepositoryRootIdentity $repositoryRoot
foreach ($warning in (Get-AncestorControlWarnings $repositoryRoot)) {
    Write-Warning "$warning. The handle this run holds on the repository root blocks that rename while it runs; whether to change the workspace permissions is the owner's decision."
}

Assert-NoReparsePointOnPath $publishRoot
Assert-NoReparsePointOnPath $manifestPath

# M2: the publish output and its manifest are the trust anchor of packaging\Build-Setup.ps1, so
# no other account may be able to write anywhere on their path.
$publishParent = [System.IO.Path]::GetDirectoryName($publishRoot)
$privacy = Get-PathPrivacyProblems $publishParent
if ($privacy.Count) {
    throw ('The publish path is writable by another account (' + (@($privacy | Select-Object -Unique | Select-Object -First 5) -join '; ') + '). Run powershell -NoProfile -ExecutionPolicy Bypass -File tools\security\Protect-ReleaseFolders.ps1 -Mode Apply (not elevated), then publish again.')
}
$environment = Get-BuildEnvironmentProblems $repositoryRoot 'the repository'
if ($environment.Count) { throw ('Build files outside the hashed inputs would change the build: ' + ($environment -join '; ')) }

# H1: the private, hash-verified build copy (fresh obj\ and bin\ folders).
# The trap is this script's finally: when any step throws it restores the script's TEMP/TMP,
# deletes the private folder and then stops the script.
$buildRoot = $null
trap { Restore-ProcessTemp; if ((Get-Variable -Name buildRoot -Scope Script -ErrorAction SilentlyContinue) -and $script:buildRoot) { Remove-PrivateBuildFolder $script:buildRoot }; break }
$copyInfo = New-PrivateSourceCopy
$buildRoot = $copyInfo.Root
$source = $copyInfo.Source
# H1 (final-batch review): dotnet and this script use <private build folder>\tmp as TEMP/TMP
# (protected DACL, verified) until the private folder is deleted.
$buildTemp = New-PrivateTempDirectory $buildRoot
Set-ProcessTemp $buildTemp
$environment = Get-BuildEnvironmentProblems $buildRoot 'the private build folder' -AnalyzerConfig
if ($environment.Count) { throw ('Build files above the private build folder would change the build: ' + ($environment -join '; ')) }
Write-Output "Private build copy: $($source.Count) source inputs, copy hash equals the source tree $($source.Hash), no bin\ or obj\ folder, protected DACL verified."

# Remove the previous manifest first so a failed run never leaves one that
# vouches for a different publish output.
if ([System.IO.File]::Exists($manifestPath)) {
    [System.IO.File]::Delete($manifestPath)
}

# Re-check immediately before the recursive delete.
Assert-NoReparsePointOnPath $publishRoot
if ([System.IO.Directory]::Exists($publishRoot)) {
    # Directory.Delete removes a nested junction or symbolic link itself and never
    # descends into its target (Windows PowerShell 5.1's Remove-Item -Recurse can).
    [System.IO.Directory]::Delete($publishRoot, $true)
}

# Re-check before the build; the build itself only writes into the private copy.
Assert-NoReparsePointOnPath $publishRoot
$project = Join-Path $buildRoot 'src\Launcher.App\Launcher.App.csproj'
$privateOutput = Join-Path $buildRoot 'publish-output'
# Locked restore: every package must match the copied packages.lock.json; only the copied NuGet.Config.
$exitCode = Invoke-CleanDotnet @('restore', $project, '--locked-mode', '--configfile', (Join-Path $buildRoot 'NuGet.Config')) $restoreTimeoutSeconds $buildRoot $buildTemp
if ($exitCode -ne 0) {
    throw "dotnet restore --locked-mode failed or timed out (exit code $exitCode)."
}
Assert-NoReparsePointOnPath $publishRoot
$exitCode = Invoke-CleanDotnet @('publish', $project, '--configuration', 'Release', '--output', $privateOutput, '--no-restore', '--nologo',
    '--disable-build-servers', '-p:SelfContained=false', '-p:PublishReadyToRun=false', '-p:PublishSingleFile=false') $publishTimeoutSeconds $buildRoot $buildTemp
if ($exitCode -ne 0) {
    throw "dotnet publish failed or timed out (exit code $exitCode)."
}
$after = Get-SourceTreeHash $buildRoot
if ($after.Hash -ne $source.Hash -or $after.Problems.Count) { throw 'The private copy of the sources changed during the build; nothing was published.' }
$outputLinks = New-Object System.Collections.Generic.List[string]
$outputFiles = [string[]]@((Get-FilesBelow $privateOutput $privateOutput $outputLinks) | ForEach-Object { $_.Substring($privateOutput.Length + 1) })
if ($outputLinks.Count) { throw 'The publish output contains a junction or symbolic link; nothing was published.' }
[System.Array]::Sort($outputFiles, [System.StringComparer]::Ordinal)

# The publish folder (and, if missing, its parent) gets the protected DACL; it receives exactly
# the bytes that are hashed for the manifest.
Assert-NoReparsePointOnPath $publishRoot
if (-not [System.IO.Directory]::Exists($publishParent)) { New-ProtectedDirectory $publishParent }
$privacy = Get-PathPrivacyProblems $publishParent
if ($privacy.Count) { throw ('The publish path became writable by another account: ' + ($privacy -join '; ')) }
New-ProtectedDirectory $publishRoot
$entries = New-Object System.Collections.Generic.List[object]
$bytes = [long]0
foreach ($relative in $outputFiles) {
    [byte[]]$content = [System.IO.File]::ReadAllBytes((Join-Path $privateOutput $relative))
    $target = Join-Path $publishRoot $relative
    $folder = [System.IO.Path]::GetDirectoryName($target)
    if (-not [System.IO.Directory]::Exists($folder)) { $null = [System.IO.Directory]::CreateDirectory($folder) }
    $stream = New-Object System.IO.FileStream ($target, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
    try { $stream.Write($content, 0, $content.Length) } finally { $stream.Dispose() }
    $bytes += $content.Length
    $entries.Add([ordered]@{
        path   = $relative.Replace('\', '/')
        sha256 = Get-BytesSha $content
        size   = [long]$content.Length
    })
}
Restore-ProcessTemp
Remove-PrivateBuildFolder $buildRoot
$buildRoot = $null

Assert-NoReparsePointOnPath $publishRoot
Assert-NoReparsePointBelow $publishRoot

# The publish folder must hold exactly the copied files with the hashed bytes.
$present = [string[]][System.IO.Directory]::GetFiles($publishRoot, '*', [System.IO.SearchOption]::AllDirectories)
if ($present.Count -ne $entries.Count) { throw "The publish folder holds $($present.Count) files, $($entries.Count) were copied." }
foreach ($entry in $entries) {
    $path = Join-Path $publishRoot ([string]$entry.path).Replace('/', '\')
    if (-not [System.IO.File]::Exists($path) -or (Get-Sha $path) -ne $entry.sha256) { throw "The publish folder file $($entry.path) differs from the built bytes." }
}

$required = @(
    'Launcher.App.exe',
    'Launcher.App.dll',
    'Launcher.App.runtimeconfig.json',
    'Launcher.App.deps.json',
    'THIRD-PARTY-NOTICES.txt'
)
foreach ($name in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $publishRoot $name) -PathType Leaf)) {
        throw "The publish output is missing $name."
    }
}

$notices = Get-Content -LiteralPath (Join-Path $publishRoot 'THIRD-PARTY-NOTICES.txt') -Raw
foreach ($marker in @('MIT License', 'SIL OPEN FONT LICENSE Version 1.1 - 26 February 2007', 'DISCLAIMER')) {
    if (-not $notices.Contains($marker)) {
        throw "THIRD-PARTY-NOTICES.txt in the publish output does not contain '$marker'."
    }
}

# Manifest of exactly what was published and checked. packaging\Cryostation.iss
# refuses to compile without it. sourceInputs records which hashed sources were built.
$manifest = [ordered]@{
    schemaVersion = 1
    project       = 'src/Launcher.App/Launcher.App.csproj'
    configuration = 'Release'
    selfContained = $false
    sourceInputs  = [ordered]@{ hashVersion = $sourceHashVersion; sha256 = $source.Hash; fileCount = $source.Count; build = 'private-copy' }
    fileCount     = $entries.Count
    totalBytes    = $bytes
    files         = $entries.ToArray()
}
Assert-NoReparsePointOnPath $manifestPath
# M1: the repository root path must still be the folder held since the start.
if (-not (Test-RepositoryRootIdentity $rootIdentity)) { throw 'The repository root no longer resolves to the folder opened at the start (it was renamed or replaced during the run); no manifest was written.' }
[System.IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 4), (New-Object System.Text.UTF8Encoding $false))

Write-Output "Published Launcher.App (Release, framework-dependent) to $publishRoot"
Write-Output ("{0} files, {1:N0} bytes; THIRD-PARTY-NOTICES.txt present." -f $entries.Count, $bytes)
Write-Output "Manifest: $manifestPath"
