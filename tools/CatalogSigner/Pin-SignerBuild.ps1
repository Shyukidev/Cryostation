<#
.SYNOPSIS
    Builds the catalog signer once into a pinned folder, verifies such a pin, or prints the constants
    the owner-run publishing scripts embed.

.DESCRIPTION
    Security audit 2026-12-07 (M2, H1; V3, M4, L1, L6, L11): the production key must not be decrypted
    by a signer compiled from whatever the working tree holds at signing time. Start it only as

        powershell -NoProfile -ExecutionPolicy Bypass -File tools\CatalogSigner\Pin-SignerBuild.ps1 -Mode <mode> [-PinDir <folder>]

    (it refuses to run without -NoProfile). Modes:

      Pin             Builds from a private copy (fix-round review H1): exactly the source inputs
                      (see below) are read once, written into a new folder
                      <local application data>\cryostation-build-<32 hex> that is created with a
                      protected DACL (owner and full control: you; full control: SYSTEM,
                      Administrators; nothing inherited; verified after creation), and the copy must
                      hash to the same source-tree SHA-256 as the repository. The copy holds no bin\
                      or obj\ folder, so nothing in the shared workspace (obj\*.props/*.targets,
                      stale intermediate DLLs) can enter the build. dotnet restore (locked mode, only
                      the copy's NuGet.Config) and dotnet publish (Release, --no-restore, startup
                      hooks disabled with -p:StartupHookSupport=false, build servers disabled) run in
                      the copy with fresh obj\ and bin\ folders. The published files are read once,
                      hashed and written into artifacts\signer-pinned\<yyyyMMdd-HHmmss>\bin (pin
                      folder created with the same protected DACL); the private folder is deleted.
                      dotnet.exe is the Microsoft-signed Program Files one, started with a minimal
                      allow-listed environment (no DOTNET_*, COREHOST_*, COMPlus_*, CORECLR_*, MSBuild*,
                      NUGET_* or other inherited variable that MSBuild would turn into a property) in
                      the private copy's root (so the copied global.json applies). TEMP and TMP of the
                      build (and of this script while the private folder exists) are <private
                      folder>\tmp, created with the same protected DACL: the user's %TEMP% can be
                      written by other local accounts, and MSBuild passes compiler response files
                      (.rsp) through it (final-batch review H1). NuGet packages come from the user's
                      global packages folder (%USERPROFILE%\.nuget\packages). In locked mode NuGet
                      compares the contentHash recorded in the copied packages.lock.json with the
                      hash stored in each package's .nupkg.metadata file; it does not re-hash the
                      extracted package files, so that folder is trusted as it is (L4).
                      Pin refuses to start while the repository root, or any folder from it down to
                      artifacts\signer-pinned or to a source project, can be written or is owned by
                      another account (run tools\security\Protect-ReleaseFolders.ps1 -Mode Apply
                      first). It holds a handle on the repository root for the whole run that does
                      not share delete access (so neither the root nor a folder above it can be
                      renamed meanwhile) and refuses at the end when the root path no longer
                      resolves to the same volume and file ID (final-batch review M1, L1). Folders
                      above the repository that another account could rename, re-permission or
                      take over are reported as WARNING lines only: changing the workspace ACL is
                      the owner's decision.
                      pin.json records the SHA-256 of every published file and one SHA-256 over the
                      source inputs (sourceHashVersion 2, see below). Review the signer and catalog
                      sources before pinning; record the printed pin.json SHA-256 outside the
                      workspace (password manager or paper) and in PROJECT_STATE.md.
      Verify          -PinDir <folder>: every published file must still match pin.json, the pinned
                      runtimeconfig.json must set System.StartupHookProvider.IsSupported to false, and
                      the current source inputs must hash to the pinned value (a change means: review it,
                      then pin again). Prints the pin.json SHA-256; compare it with your record using
                      certutil -hashfile <pin>\pin.json SHA256 (this script could be edited to print
                      anything). Exit 0 = ok, 1 = mismatch.
      PrintConstants  -PinDir <folder>: checks the published files against pin.json and prints the
                      PowerShell block (pin stamp, pin.json SHA-256, every file's SHA-256) to paste into
                      artifacts\catalog-rev3\Publish-Revision3.ps1 and Recreate-CatalogRepo.ps1. Those
                      scripts hash the pinned files themselves against that inline table; neither this
                      script nor pin.json decides for them. File names must match [A-Za-z0-9._-] path
                      segments and hashes 64 lowercase hex characters, so nothing can break out of the
                      quoted literals. A pin.json without sourceHashVersion 2 or higher (a pin made
                      before the 2026-12-07 fixes) is refused. Exit 0 = block printed, 1 = refused.

    Source inputs (sourceHashVersion 2): every file below tools\CatalogSigner (this script
    included), src\Launcher.Catalog and src\Launcher.Core except each project's own top-level bin\
    and obj\ output folders (a bin or obj folder deeper inside a project IS hashed: the SDK compiles
    .cs files there), plus every MSBuild/NuGet/SDK file that is picked up automatically from the
    folders between each project and the repository root (Directory.Build.props/.targets/.rsp,
    Directory.Packages.props, Directory.Solution.props/.targets, NuGet.Config, global.json).
    Pin and Verify refuse when such a file exists ABOVE the repository root (it would change the
    build without being reviewed), when a reparse point is inside the inputs, and when the
    per-user MSBuild extension folder (%LOCALAPPDATA%\Microsoft\MSBuild) holds any file. Pin also
    refuses such a file (or a .editorconfig/.globalconfig) above the private build folder.

    Residual risk: while the workspace grants Authenticated Users modify rights (run
    tools\security\Protect-ReleaseFolders.ps1 -Mode Apply to close that), another local account can
    change the sources before you review and pin them; the private copy only guarantees that the
    build uses exactly the hashed bytes. The SDK in Program Files and the NuGet global packages
    folder are trusted (both outside the workspace; other local accounts can at most read the
    packages folder, and NuGet does not re-hash the extracted files, see L4 above).
    This script and the sources are also writable by the user that runs it; the certutil hash of
    this script and of pin.json, compared with values recorded outside the workspace, is the
    owner's check. Run from any folder: paths are resolved from this script's location.
#>
[CmdletBinding()]
param(
    [ValidateSet('Pin', 'Verify', 'PrintConstants')][string]$Mode = 'Pin',
    [string]$PinDir
)
$ErrorActionPreference = 'Stop'

# Get-AuthenticodeSignature from the module that ships with this powershell.exe.
Import-Module -Name (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1')

$repo = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..')).TrimEnd('\')
$projectDirs = @('tools\CatalogSigner', 'src\Launcher.Catalog', 'src\Launcher.Core')
# Files MSBuild, NuGet or the dotnet host pick up from a project's folder or any parent folder.
$autoImportNames = @('Directory.Build.props', 'Directory.Build.targets', 'Directory.Build.rsp', 'Directory.Packages.props', 'Directory.Solution.props', 'Directory.Solution.targets', 'NuGet.Config', 'global.json')
$sourceHashVersion = 2
$entryName = 'cryostation-catalog-signer.dll'
$runtimeConfigName = 'cryostation-catalog-signer.runtimeconfig.json'
$startupHookSwitch = 'System.StartupHookProvider.IsSupported'
$DotnetExe = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'dotnet\dotnet.exe'
$PublishTimeoutSeconds = 1800
# The only inherited variables the build process gets (Windows basics and profile folders). TEMP and
# TMP are never inherited: New-CleanDotnetStartInfo sets both to the private build folder's tmp.
$keepVariables = @('SystemRoot', 'SystemDrive', 'windir', 'ComSpec', 'PATHEXT', 'USERPROFILE', 'USERNAME', 'USERDOMAIN', 'HOMEDRIVE', 'HOMEPATH', 'APPDATA', 'LOCALAPPDATA', 'ProgramData', 'ALLUSERSPROFILE', 'PUBLIC', 'ProgramFiles', 'ProgramFiles(x86)', 'ProgramW6432', 'CommonProgramFiles', 'CommonProgramFiles(x86)', 'CommonProgramW6432', 'NUMBER_OF_PROCESSORS', 'PROCESSOR_ARCHITECTURE', 'PROCESSOR_IDENTIFIER', 'PROCESSOR_LEVEL', 'PROCESSOR_REVISION', 'OS', 'COMPUTERNAME')
$allowedSids = @([System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value, 'S-1-5-18', 'S-1-5-32-544')
# Write-capable bits of an allow rule (as tools\security\Protect-ReleaseFolders.ps1).
$writeMask = [int64](0x2 -bor 0x4 -bor 0x10 -bor 0x40 -bor 0x100 -bor 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x10000000 -bor 0x40000000)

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

# SHA-256 through .NET directly (no module command that a module path could shadow).
function Get-Sha([string]$Path) {
    $stream = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
    try {
        $sha = [System.Security.Cryptography.SHA256]::Create()
        try { return ([BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-', '').ToLowerInvariant() } finally { $sha.Dispose() }
    } finally { $stream.Dispose() }
}

function Test-IsLink([string]$Path) {
    return (([System.IO.File]::GetAttributes($Path) -band [System.IO.FileAttributes]::ReparsePoint) -ne 0)
}

# Every file below $Root, walked without descending into a reparse point; reparse points are listed
# in $Links (relative to $Base, default the repository).
function Get-FilesBelow([string]$Root, [System.Collections.Generic.List[string]]$Links, [string]$Base = $repo) {
    $files = New-Object System.Collections.Generic.List[string]
    $pending = New-Object System.Collections.Generic.Stack[string]
    $pending.Push($Root)
    while ($pending.Count -gt 0) {
        $dir = $pending.Pop()
        foreach ($file in [System.IO.Directory]::GetFiles($dir)) {
            if (Test-IsLink $file) { $Links.Add($file.Substring($Base.Length + 1)); continue }
            $files.Add($file)
        }
        foreach ($child in [System.IO.Directory]::GetDirectories($dir)) {
            if (Test-IsLink $child) { $Links.Add($child.Substring($Base.Length + 1)); continue }
            $pending.Push($child)
        }
    }
    return , $files
}

# Auto-imported build files in $Dir (names compared case-insensitively, as Windows does).
function Get-AutoImportFiles([string]$Dir) {
    $found = New-Object System.Collections.Generic.List[string]
    if (-not [System.IO.Directory]::Exists($Dir)) { return , $found }
    foreach ($file in [System.IO.Directory]::GetFiles($Dir)) {
        $name = [System.IO.Path]::GetFileName($file)
        foreach ($wanted in $autoImportNames) { if ($name -ieq $wanted) { $found.Add($file) } }
    }
    return , $found
}

# Problems that must stop Pin and Verify: auto-imported build files above the repository and files
# in the per-user MSBuild extension folder (both would change the build without being hashed).
# $Root defaults to the repository; Pin also checks the folders above its private build copy
# (-Label names it, -AnalyzerConfig also refuses .editorconfig/.globalconfig there, which the
# compiler would read for the copied sources).
function Get-BuildEnvironmentProblems([string]$Root = $repo, [string]$Label = 'the repository', [switch]$AnalyzerConfig) {
    $problems = New-Object System.Collections.Generic.List[string]
    $dir = [System.IO.Path]::GetDirectoryName($Root)
    while (-not [string]::IsNullOrEmpty($dir)) {
        foreach ($file in (Get-AutoImportFiles $dir)) { $problems.Add("auto-imported build file above ${Label}: $([System.IO.Path]::GetFileName($file)) in a parent folder (move or delete it, then pin)") }
        if ($AnalyzerConfig) {
            foreach ($name in @('.editorconfig', '.globalconfig')) {
                if ([System.IO.File]::Exists((Join-Path $dir $name))) { $problems.Add("$name in a folder above $Label (the compiler would read it; move or delete it, then pin)") }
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

# sourceHashVersion 2 (see the header) over the inputs below $Root (the repository, or Pin's private
# copy of it). Returns Hash, Count, Problems (reparse points) and Files (the input files' paths
# relative to $Root, as found on disk: exactly the set the hash covers).
function Get-SourceTreeHash([string]$Root = $repo) {
    $lines = New-Object System.Collections.Generic.List[string]
    $links = New-Object System.Collections.Generic.List[string]
    $relFiles = New-Object System.Collections.Generic.List[string]
    $seenDirs = @{}
    foreach ($project in $projectDirs) {
        $full = Join-Path $Root $project
        if (-not [System.IO.Directory]::Exists($full)) { throw "Input folder $project is missing." }
        $prefix = $project.ToLowerInvariant().Replace('\', '/') + '/'
        foreach ($file in (Get-FilesBelow $full $links $Root)) {
            $rel = $file.Substring($Root.Length + 1).ToLowerInvariant().Replace('\', '/')
            # Only the project's own top-level output folders are excluded.
            if ($rel.StartsWith($prefix + 'bin/', [System.StringComparison]::Ordinal) -or $rel.StartsWith($prefix + 'obj/', [System.StringComparison]::Ordinal)) { continue }
            $lines.Add($rel + ' ' + (Get-Sha $file))
            $relFiles.Add($file.Substring($Root.Length + 1))
        }
        # Auto-imported files from the project's parent folders up to the root.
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
    $problems = New-Object System.Collections.Generic.List[string]
    foreach ($link in $links) { $problems.Add("reparse point (junction or link) in the source inputs: $link") }
    $sorted = @($lines | Sort-Object -Unique)
    $bytes = [System.Text.Encoding]::UTF8.GetBytes(($sorted -join "`n"))
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $hash = ([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-', '').ToLowerInvariant() } finally { $sha.Dispose() }
    return [pscustomobject]@{ Hash = $hash; Count = $sorted.Count; Problems = $problems; Files = $relFiles }
}

# H1 (fix-round review): copies exactly $Files (relative paths) from $From into the empty private
# folder $To. Each file is read once and written with CreateNew; the caller then hashes the copy.
function Copy-SourceInputs([string]$From, [string]$To, $Files) {
    foreach ($rel in $Files) {
        $source = Join-Path $From $rel
        if (Test-IsLink $source) { throw "Source input became a link while copying: $rel" }
        [byte[]]$bytes = [System.IO.File]::ReadAllBytes($source)
        $target = Join-Path $To $rel
        $folder = [System.IO.Path]::GetDirectoryName($target)
        if (-not [System.IO.Directory]::Exists($folder)) { $null = [System.IO.Directory]::CreateDirectory($folder) }
        $stream = New-Object System.IO.FileStream ($target, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
        try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
    }
}

# The projects' top-level bin\ and obj\ folders that exist below $Root (the private copy must have
# none before the build: every intermediate file is then produced by this build).
function Get-OutputFolders([string]$Root) {
    $found = New-Object System.Collections.Generic.List[string]
    foreach ($project in $projectDirs) {
        foreach ($name in @('bin', 'obj')) {
            $path = Join-Path (Join-Path $Root $project) $name
            if ([System.IO.Directory]::Exists($path) -or [System.IO.File]::Exists($path)) { $found.Add("$project\$name") }
        }
    }
    return , $found
}

# Deletes the private build folder: only a folder directly in the local application data folder
# named cryostation-build-<32 hex>. Directory.Delete removes a link itself, never its target.
function Remove-PrivateBuildFolder([string]$Path) {
    if ([string]::IsNullOrEmpty($Path) -or -not [System.IO.Directory]::Exists($Path)) { return }
    $local = ([Environment]::GetFolderPath('LocalApplicationData')).TrimEnd('\')
    if (-not ([System.IO.Path]::GetDirectoryName($Path) -eq $local -and [System.IO.Path]::GetFileName($Path) -match '^cryostation-build-[0-9a-f]{32}$')) {
        Write-Output 'Refused to delete a folder that is not a private build folder.'
        return
    }
    try {
        if (Test-IsLink $Path) { [System.IO.Directory]::Delete($Path) } else { [System.IO.Directory]::Delete($Path, $true) }
    } catch {
        Write-Output "The private build folder $([System.IO.Path]::GetFileName($Path)) could not be deleted: delete it by hand from your local application data folder."
    }
}

# True only when the runtimeconfig.json sets System.StartupHookProvider.IsSupported to the JSON
# value false (published with -p:StartupHookSupport=false): the runtime then ignores
# DOTNET_STARTUP_HOOKS for the signer.
function Test-StartupHooksDisabled([string]$RuntimeConfigPath) {
    if (-not [System.IO.File]::Exists($RuntimeConfigPath)) { return $false }
    try { $config = [System.IO.File]::ReadAllText($RuntimeConfigPath) | ConvertFrom-Json } catch { return $false }
    if ($null -eq $config.runtimeOptions -or $null -eq $config.runtimeOptions.configProperties) { return $false }
    $property = $config.runtimeOptions.configProperties.PSObject.Properties[$startupHookSwitch]
    return ($null -ne $property -and $property.Value -is [bool] -and $property.Value -eq $false)
}

# L11: a published file name may only hold [A-Za-z0-9._-] path segments (no quote of any kind, no
# '..'), and a hash only 64 lowercase hex characters.
function Test-SafeName([string]$Name) {
    return ($Name -cmatch '^[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)*$' -and $Name -notmatch '(^|/)\.{1,2}(/|$)')
}

# Compares every file under <pin>\bin with pin.json. Returns the problems (empty = all files match).
function Get-BinProblems([string]$Root, $Pin) {
    $bin = Join-Path $Root 'bin'
    $problems = New-Object System.Collections.Generic.List[string]
    if (-not [System.IO.Directory]::Exists($bin) -or (Test-IsLink $bin)) { $problems.Add('bin folder missing or a link'); return , $problems }
    $expected = @{}
    foreach ($p in $Pin.files.PSObject.Properties) { $expected[$p.Name] = [string]$p.Value }
    $links = New-Object System.Collections.Generic.List[string]
    $seen = @{}
    foreach ($file in (Get-FilesBelow $bin $links $bin)) {
        $rel = $file.Substring($bin.Length + 1).Replace('\', '/')
        $seen[$rel] = $true
        if (-not $expected.ContainsKey($rel)) { $problems.Add("extra file $rel") }
        elseif ((Get-Sha $file) -ne $expected[$rel]) { $problems.Add("changed $rel") }
    }
    foreach ($link in $links) { $problems.Add("link in bin: $link") }
    foreach ($rel in $expected.Keys) {
        if (-not $seen.ContainsKey($rel)) { $problems.Add("missing $rel") }
        if (-not (Test-SafeName $rel)) { $problems.Add("unsafe file name in pin.json: $rel") }
        if ($expected[$rel] -cnotmatch '^[0-9a-f]{64}$') { $problems.Add("malformed hash in pin.json for $rel") }
    }
    if (-not $expected.ContainsKey($entryName)) { $problems.Add("pin.json does not list $entryName") }
    return , $problems
}

# H1: dotnet.exe from Program Files only, Microsoft-signed, from a 64-bit PowerShell.
function Get-DotnetHostProblems([string]$Path) {
    $problems = New-Object System.Collections.Generic.List[string]
    if (-not [Environment]::Is64BitProcess) { $problems.Add('this is a 32-bit PowerShell: start the 64-bit powershell.exe') }
    if (-not [System.IO.File]::Exists($Path)) { $problems.Add('dotnet.exe was not found in Program Files\dotnet') }
    else {
        $authenticode = Get-AuthenticodeSignature -LiteralPath $Path
        if ($authenticode.Status -ne [System.Management.Automation.SignatureStatus]::Valid -or
            $null -eq $authenticode.SignerCertificate -or
            $authenticode.SignerCertificate.Subject -notmatch '(^|, )O=Microsoft Corporation(,|$)') {
            $problems.Add("dotnet.exe in Program Files\dotnet is not validly signed by Microsoft (status $($authenticode.Status))")
        }
    }
    return , $problems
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

# V3/L1, final-batch review H1: the ProcessStartInfo for the verified dotnet.exe in
# $WorkingDirectory (Pin: the private copy's root, so its global.json applies) with only the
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

# V3/H1: the pin folder and the private build folder get a protected DACL (owner and full control:
# current user; full control: SYSTEM, Administrators; no inheritance) before anything is written
# into them. The folder must not exist yet; afterwards it must be a plain, empty folder with exactly
# that owner and DACL.
function New-ProtectedDirectory([string]$Path) {
    if ([System.IO.Directory]::Exists($Path) -or [System.IO.File]::Exists($Path)) { throw 'The new protected folder already exists; nothing was built.' }
    $user = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
    $security = New-Object System.Security.AccessControl.DirectorySecurity
    $security.SetOwner($user)
    $security.SetAccessRuleProtection($true, $false)
    $inherit = [System.Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    foreach ($sid in @($user.Value, 'S-1-5-18', 'S-1-5-32-544')) {
        $rule = New-Object System.Security.AccessControl.FileSystemAccessRule ((New-Object System.Security.Principal.SecurityIdentifier $sid), [System.Security.AccessControl.FileSystemRights]::FullControl, $inherit, [System.Security.AccessControl.PropagationFlags]::None, [System.Security.AccessControl.AccessControlType]::Allow)
        $security.AddAccessRule($rule)
    }
    $null = [System.IO.Directory]::CreateDirectory($Path, $security)
    $acl = [System.IO.Directory]::GetAccessControl($Path)
    $allowed = @($user.Value, 'S-1-5-18', 'S-1-5-32-544')
    $others = @($acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]) | Where-Object { $allowed -notcontains $_.IdentityReference.Value -or $_.IsInherited })
    $userFull = @($acl.GetAccessRules($true, $false, [System.Security.Principal.SecurityIdentifier]) | Where-Object { $_.IdentityReference.Value -eq $user.Value -and $_.AccessControlType -eq [System.Security.AccessControl.AccessControlType]::Allow -and $_.FileSystemRights -eq [System.Security.AccessControl.FileSystemRights]::FullControl })
    if ($acl.GetOwner([System.Security.Principal.SecurityIdentifier]).Value -ne $user.Value -or -not $acl.AreAccessRulesProtected -or $others.Count -or $userFull.Count -eq 0 -or
        (Test-IsLink $Path) -or @([System.IO.Directory]::GetFileSystemEntries($Path)).Count) {
        throw 'The new folder did not get the protected DACL (or is a link or not empty); nothing pinned.'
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
# or an allow rule (inherited or not) that lets any other principal write (as Publish-Cryostation.ps1).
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

# M1/L1 (final-batch review): the folders from the repository root down to $Folder (those that
# exist) must not be writable or owned by another account (as Publish-Cryostation.ps1).
function Get-PathPrivacyProblems([string]$Folder) {
    $problems = New-Object System.Collections.Generic.List[string]
    $chain = New-Object System.Collections.Generic.List[string]
    $probe = $Folder.TrimEnd('\')
    while ($probe.Length -ge $repo.Length) {
        $chain.Insert(0, $probe)
        if ($probe -eq $repo) { break }
        $probe = [System.IO.Path]::GetDirectoryName($probe)
    }
    foreach ($dir in $chain) {
        if (-not [System.IO.Directory]::Exists($dir)) { break }
        $label = if ($dir -eq $repo) { 'the repository root' } else { $dir.Substring($repo.Length + 1) }
        foreach ($p in (Get-OtherWriterProblems $dir $label)) { $problems.Add($p) }
    }
    return , $problems
}

# Pin's privacy chain: the repository root, the folders down to artifacts\signer-pinned (the pin
# output) and down to each source project (the reviewed sources). Each problem once.
function Get-PinPrivacyProblems {
    $problems = New-Object System.Collections.Generic.List[string]
    $folders = @((Join-Path $repo 'artifacts\signer-pinned')) + @($projectDirs | ForEach-Object { Join-Path $repo $_ })
    foreach ($folder in $folders) {
        foreach ($p in (Get-PathPrivacyProblems $folder)) { if (-not $problems.Contains($p)) { $problems.Add($p) } }
    }
    return , $problems
}

# H1 (fix-round review): hashes the repository's source inputs, copies exactly those files into a
# new protected folder <local application data>\cryostation-build-<32 hex> and hashes the copy. Returns
# Root (the private folder; the caller deletes it) and Source (the hash result), or throws (the
# folder, if created, is deleted). The copy must hash to the repository's value and hold no bin\ or
# obj\ folder; nothing is built here.
function New-PrivateSourceCopy {
    $local = [Environment]::GetFolderPath('LocalApplicationData')
    if ([string]::IsNullOrEmpty($local) -or -not [System.IO.Directory]::Exists($local)) { throw 'The local application data folder was not found; nothing pinned.' }
    $source = Get-SourceTreeHash
    if ($source.Problems.Count) { throw ('The source inputs hold a reparse point: ' + ($source.Problems -join '; ')) }
    $root = Join-Path $local.TrimEnd('\') ('cryostation-build-' + [Guid]::NewGuid().ToString('N'))
    New-ProtectedDirectory $root
    try {
        Copy-SourceInputs $repo $root $source.Files
        $copy = Get-SourceTreeHash $root
        if ($copy.Problems.Count -or $copy.Hash -ne $source.Hash -or $copy.Count -ne $source.Count) {
            throw 'The private copy does not hash to the source inputs (a file changed while it was copied); nothing pinned.'
        }
        $outputs = Get-OutputFolders $root
        if ($outputs.Count) { throw "The private copy holds output folders ($($outputs -join ', ')); nothing pinned." }
    } catch {
        Remove-PrivateBuildFolder $root
        throw
    }
    return [pscustomobject]@{ Root = $root; Source = $source }
}

function Exit-Refused([string]$Text) { Write-Output "Refused: $Text"; exit 1 }

# Dot-sourcing defines the functions without running anything (used by isolated tests).
if ($MyInvocation.InvocationName -eq '.') { return }

if (-not (Test-StartedWithNoProfile ([Environment]::GetCommandLineArgs()))) {
    Exit-Refused "start this script without PowerShell profiles: powershell -NoProfile -ExecutionPolicy Bypass -File tools\CatalogSigner\Pin-SignerBuild.ps1 -Mode $Mode"
}

if ($Mode -eq 'Pin') {
    # M1 (final-batch review): hold the repository root for the whole run (no rename of it or of a
    # folder above it); its file ID is compared with the root path again at the end.
    $rootIdentity = Open-RepositoryRootIdentity $repo
    foreach ($warning in (Get-AncestorControlWarnings $repo)) {
        Write-Output "WARNING: $warning. The handle this run holds on the repository root blocks that rename while it runs; whether to change the workspace permissions is the owner's decision."
    }
    $problems = New-Object System.Collections.Generic.List[string]
    foreach ($p in (Get-DotnetHostProblems $DotnetExe)) { $problems.Add($p) }
    foreach ($p in (Get-BuildEnvironmentProblems)) { $problems.Add($p) }
    # M1/L1: refuse a repository whose root, pin folder chain or source folders other accounts can write.
    $privacy = Get-PinPrivacyProblems
    foreach ($p in $privacy) { $problems.Add($p) }
    if (@($privacy).Count) { $problems.Add('run powershell -NoProfile -ExecutionPolicy Bypass -File tools\security\Protect-ReleaseFolders.ps1 -Mode Apply (not elevated), then pin again') }
    $probe = Get-SourceTreeHash
    foreach ($p in $probe.Problems) { $problems.Add($p) }
    if ($problems.Count) { $problems | ForEach-Object { Write-Output "PIN PROBLEM: $_" }; Exit-Refused 'nothing pinned.' }
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $target = Join-Path $repo "artifacts\signer-pinned\$stamp"
    $bin = Join-Path $target 'bin'
    if ([System.IO.Directory]::Exists($target)) { Exit-Refused 'the pin folder already exists; start again in a second.' }
    $pinnedParent = Join-Path $repo 'artifacts\signer-pinned'
    if (-not [System.IO.Directory]::Exists($pinnedParent)) { $null = [System.IO.Directory]::CreateDirectory($pinnedParent) }
    if (Test-IsLink $pinnedParent) { Exit-Refused 'artifacts\signer-pinned is a junction or link.' }

    # H1: build only from a private, hash-verified copy with fresh obj\ and bin\ folders.
    $copyInfo = New-PrivateSourceCopy
    $buildRoot = $copyInfo.Root
    $source = $copyInfo.Source
    $pinCreated = $false
    try {
        # H1 (final-batch review): the build and this script use <private build folder>\tmp as TEMP/TMP.
        $buildTemp = New-PrivateTempDirectory $buildRoot
        Set-ProcessTemp $buildTemp
        $envProblems =Get-BuildEnvironmentProblems $buildRoot 'the private build folder' -AnalyzerConfig
        if ($envProblems.Count) { $envProblems | ForEach-Object { Write-Output "PIN PROBLEM: $_" }; throw 'The folders above the private build folder hold build files; nothing pinned.' }
        Write-Output "Private build copy: $($source.Count) source inputs copied, copy hash equals the source tree $($source.Hash), no bin\ or obj\ folder, protected DACL verified."
        $project = Join-Path $buildRoot 'tools\CatalogSigner\Launcher.CatalogSigner.csproj'
        $out = Join-Path $buildRoot 'publish-output'
        # Locked restore with only the copied NuGet.Config, never user or machine NuGet settings.
        $exit = Invoke-CleanDotnet @('restore', $project, '--locked-mode', '--configfile', (Join-Path $buildRoot 'NuGet.Config')) $PublishTimeoutSeconds $buildRoot $buildTemp
        if ($exit -ne 0) { throw "dotnet restore --locked-mode failed or timed out (exit $exit); nothing pinned." }
        # StartupHookSupport=false writes System.StartupHookProvider.IsSupported=false into the
        # runtimeconfig.json, so DOTNET_STARTUP_HOOKS cannot load code into the key-handling process.
        $arguments = @('publish', $project, '-c', 'Release', '-o', $out, '--no-restore',
            '-p:StartupHookSupport=false', '--disable-build-servers', '--nologo')
        $exit = Invoke-CleanDotnet $arguments $PublishTimeoutSeconds $buildRoot $buildTemp
        if ($exit -ne 0) { throw "dotnet publish failed or timed out (exit $exit); nothing pinned." }
        $after = Get-SourceTreeHash $buildRoot
        if ($after.Hash -ne $source.Hash -or $after.Problems.Count) { throw 'The private copy of the sources changed during the build; nothing pinned.' }
        if (-not (Test-StartupHooksDisabled (Join-Path $out $runtimeConfigName))) {
            throw "The published $runtimeConfigName does not set $startupHookSwitch to false; nothing pinned."
        }
        $links = New-Object System.Collections.Generic.List[string]
        $published = Get-FilesBelow $out $links $out
        if ($links.Count) { throw 'The publish output contains a junction or link; nothing pinned.' }
        $names = [string[]]@($published | ForEach-Object { $_.Substring($out.Length + 1).Replace('\', '/') })
        [Array]::Sort($names, [StringComparer]::Ordinal)
        foreach ($name in $names) { if (-not (Test-SafeName $name)) { throw "Published file name outside [A-Za-z0-9._-]: $name; nothing pinned." } }

        # The pin folder (protected DACL, verified) gets exactly the bytes that were hashed. Its
        # parent may have been created above: the privacy chain is checked again first.
        $latePrivacy = Get-PinPrivacyProblems
        if (@($latePrivacy).Count) { throw ('The repository or pin folder became writable by another account: ' + ($latePrivacy -join '; ') + '; nothing pinned.') }
        New-ProtectedDirectory $target
        $pinCreated = $true
        $files = [ordered]@{}
        foreach ($name in $names) {
            [byte[]]$bytes = [System.IO.File]::ReadAllBytes((Join-Path $out $name.Replace('/', '\')))
            $sha = [System.Security.Cryptography.SHA256]::Create()
            try { $files[$name] = ([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-', '').ToLowerInvariant() } finally { $sha.Dispose() }
            $destination = Join-Path $bin $name.Replace('/', '\')
            $folder = [System.IO.Path]::GetDirectoryName($destination)
            if (-not [System.IO.Directory]::Exists($folder)) { $null = [System.IO.Directory]::CreateDirectory($folder) }
            $stream = New-Object System.IO.FileStream ($destination, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
            try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
        }
        $pin = [ordered]@{ pinnedAt = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ'); sourceHashVersion = $sourceHashVersion; sourceTreeSha256 = $source.Hash; sourceFiles = $source.Count; buildIsolation = 'private-copy'; entry = $entryName; files = $files }
        $pinJson = Join-Path $target 'pin.json'
        [System.IO.File]::WriteAllText($pinJson, ($pin | ConvertTo-Json -Depth 4), (New-Object System.Text.UTF8Encoding($false)))
        $check = Get-BinProblems $target ([System.IO.File]::ReadAllText($pinJson) | ConvertFrom-Json)
        if ($check.Count) { throw ('The pin folder does not match pin.json after copying: ' + ($check -join '; ') + '; nothing pinned.') }
        if (-not (Test-StartupHooksDisabled (Join-Path $bin $runtimeConfigName))) { throw "The pinned $runtimeConfigName does not set $startupHookSwitch to false; nothing pinned." }
        # M1: the repository root path must still be the folder held since the start.
        if (-not (Test-RepositoryRootIdentity $rootIdentity)) { throw 'The repository root no longer resolves to the folder opened at the start (it was renamed or replaced during the run); nothing pinned.' }
    } catch {
        if ($pinCreated -and [System.IO.Directory]::Exists($target) -and -not (Test-IsLink $target)) { [System.IO.Directory]::Delete($target, $true) }
        throw
    } finally {
        Restore-ProcessTemp
        Remove-PrivateBuildFolder $buildRoot
    }
    Write-Output "Pinned signer: artifacts\signer-pinned\$stamp ($($files.Count) files, source inputs $($source.Count) files, source tree $($source.Hash), built from a private copy)"
    Write-Output "pin.json SHA-256: $(Get-Sha $pinJson)  <- record this value outside the workspace"
    Write-Output "Next: Pin-SignerBuild.ps1 -Mode PrintConstants -PinDir artifacts\signer-pinned\$stamp, and paste the block into both owner-run scripts."
    Close-RepositoryRootIdentity $rootIdentity
    exit 0
}

if (-not $PinDir) { Exit-Refused "$Mode needs -PinDir." }
$PinDir = [System.IO.Path]::GetFullPath($(if ([System.IO.Path]::IsPathRooted($PinDir)) { $PinDir } else { Join-Path (Get-Location).ProviderPath $PinDir })).TrimEnd('\', '/')
if (-not [System.IO.Directory]::Exists($PinDir)) { Exit-Refused 'the pin folder does not exist.' }
if (Test-IsLink $PinDir) { Exit-Refused 'the pin folder is a junction or link.' }
$pinJson = Join-Path $PinDir 'pin.json'
if (-not [System.IO.File]::Exists($pinJson)) { Exit-Refused 'pin.json is missing.' }
$pin = [System.IO.File]::ReadAllText($pinJson) | ConvertFrom-Json
$pinSha = Get-Sha $pinJson
$problems = Get-BinProblems $PinDir $pin
$hooksDisabled = Test-StartupHooksDisabled (Join-Path (Join-Path $PinDir 'bin') $runtimeConfigName)

if ($Mode -eq 'PrintConstants') {
    if ($problems.Count) {
        $problems | ForEach-Object { Write-Output "PIN MISMATCH: $_" }
        Exit-Refused 'the pinned files do not match pin.json (or a name or hash is malformed), so no constants are printed.'
    }
    # M1 (fix-round review): a pin made before the 2026-12-07 fixes is never pasted into the owner scripts.
    $printVersion = 0
    if ($null -ne $pin.PSObject.Properties['sourceHashVersion'] -and [string]$pin.sourceHashVersion -match '^\d{1,9}$') { $printVersion = [int]$pin.sourceHashVersion }
    if ($printVersion -lt 2) { Exit-Refused "pin.json records sourceHashVersion $printVersion (a pin made before the 2026-12-07 fixes); pin again with the current Pin mode." }
    $stamp = Split-Path -Leaf $PinDir
    if ($stamp -notmatch '^\d{8}-\d{6}$') { Exit-Refused "the pin folder name '$stamp' is not a pin stamp (yyyyMMdd-HHmmss)." }
    if ($pinSha -cnotmatch '^[0-9a-f]{64}$') { Exit-Refused 'pin.json SHA-256 is malformed.' }
    $names = [string[]]@($pin.files.PSObject.Properties | ForEach-Object { $_.Name })
    [Array]::Sort($names, [StringComparer]::Ordinal)
    $block = New-Object System.Collections.Generic.List[string]
    $block.Add("# BEGIN pinned signer constants (Pin-SignerBuild.ps1 -Mode PrintConstants, pin $stamp)")
    $block.Add("`$PinStamp = '$stamp'")
    $block.Add("`$ExpectedPinSha = '$pinSha'")
    $block.Add('$PinnedFiles = [ordered]@{')
    foreach ($name in $names) {
        # Get-BinProblems already refused unsafe names and malformed hashes; checked again here.
        $value = [string]$pin.files.$name
        if (-not (Test-SafeName $name) -or $value -cnotmatch '^[0-9a-f]{64}$') { Exit-Refused "unsafe name or malformed hash in pin.json: $name" }
        $block.Add("    '$name' = '$value'")
    }
    $block.Add('}')
    $block.Add('# END pinned signer constants')
    Write-Output 'Paste this block over the one between the BEGIN/END lines in'
    Write-Output 'artifacts\catalog-rev3\Publish-Revision3.ps1 and artifacts\catalog-rev3\Recreate-CatalogRepo.ps1'
    Write-Output '(or paste it into Publish-Revision3.ps1 and run artifacts\catalog-rev3\maintenance\Splice-Recreate.ps1):'
    Write-Output ''
    $block | ForEach-Object { Write-Output $_ }
    Write-Output ''
    Write-Output "pin.json SHA-256: $pinSha (pinned $($pin.pinnedAt)). Compare with your record using certutil -hashfile <pin>\pin.json SHA256."
    if (-not $hooksDisabled) {
        Write-Output "WARNING: this pin's $runtimeConfigName does not set $startupHookSwitch to false."
        Write-Output 'The owner-run scripts refuse such a pin: pin again with the current Pin mode before signing.'
    }
    exit 0
}

if (-not $hooksDisabled) { $problems.Add("$runtimeConfigName does not set $startupHookSwitch to false (pin again: Pin mode publishes with -p:StartupHookSupport=false)") }
foreach ($p in (Get-BuildEnvironmentProblems)) { $problems.Add($p) }
$current = Get-SourceTreeHash
foreach ($p in $current.Problems) { $problems.Add($p) }
$recordedVersion = 0
if ($null -ne $pin.PSObject.Properties['sourceHashVersion']) { $recordedVersion = [int]$pin.sourceHashVersion }
if ($recordedVersion -ne $sourceHashVersion) {
    $problems.Add("pin.json records a source hash made with the earlier rules (sourceHashVersion $recordedVersion, before the 2026-12-07 audit fix), so the sources cannot be compared: review the sources, then pin again")
} elseif ($current.Hash -ne $pin.sourceTreeSha256) {
    $problems.Add('signer/catalog sources or build inputs changed since pinning: review the change, then pin again')
}
Write-Output "pin.json SHA-256: $pinSha (pinned $($pin.pinnedAt)); compare with your record using certutil -hashfile <pin>\pin.json SHA256"
Write-Output "current source inputs: $($current.Count) files, source tree $($current.Hash) (sourceHashVersion $sourceHashVersion)"
if ($problems.Count) { $problems | ForEach-Object { Write-Output "PIN MISMATCH: $_" }; exit 1 }
Write-Output "Pinned signer verified: $($pin.files.PSObject.Properties.Name.Count) files unchanged, startup hooks disabled, sources unchanged."
exit 0
