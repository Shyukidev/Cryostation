<#
.SYNOPSIS
    Checks or applies a protected DACL on the fixed list of release and signing folders.

.DESCRIPTION
    Security audit 2026-12-07 (V16, V1 environment): the workspace grants Authenticated Users modify
    rights by inheritance, so another local account could swap the pinned signer, the prepared
    catalog files, the installer output or the UIA real-data backups between a check and its use.

    Fixed list (nothing else is ever touched; a folder that does not exist is skipped), in this order:
      UniversalModLauncher (repository root)         the whole repository: src\, tools\, tests\,
                                                     packaging\, every obj\ and bin\ folder, .git
                                                     (fix-round review H1/M2: build inputs and
                                                     intermediates are no longer writable by other
                                                     accounts); handled first, so the folders below
                                                     are protected again on their own afterwards
      UniversalModLauncher\artifacts\signer-pinned   pinned catalog signer builds
      UniversalModLauncher\artifacts\catalog-rev3    owner-run scripts, catalog, signature, packages
      UniversalModLauncher\artifacts\catalog-recreate  local commits and snapshots of catalog repo recreations
      UniversalModLauncher\artifacts\installer       setup output and records
      UniversalModLauncher\artifacts\publish         Launcher.App publish output and its manifest
                                                     (the trust anchor of packaging\Build-Setup.ps1)
      UniversalModLauncher\.claude\visual\native     UIA/native check run folders (RunDir default),
                                                     including realdata-backup copies of the
                                                     launcher's private data folder
      E:\CryostationCatalog                          local mirror of the published catalog

    -Mode Check  Reads owner and DACL of each folder and everything below it (never following a
                 junction or symbolic link). Reports any principal other than the current user,
                 SYSTEM (S-1-5-18) and Administrators (S-1-5-32-544) that has write rights (write
                 data, append, write attributes, delete, change permissions, take ownership or the
                 generic write/all bits) in an allow rule, any owner outside those three, any
                 unreadable entry and any reparse point. Exit 0 = clean, 1 = findings.
    -Mode Apply  Refuses to run elevated (an elevated icacls could change system files through a
                 link planted during the run), and refuses a folder that is or contains a reparse
                 point (junctions are listed; nothing is changed). Otherwise, with SIDs only, in
                 this order (fix-round review L1):
                   1. the folder itself (icacls /setowner without /T, then its whole DACL replaced
                      through .NET): owner the current user, protected (no inheritance) with full
                      control for the current user, SYSTEM and Administrators, inherited by
                      everything below; explicit rules of other principals on the folder go. From
                      here on no other account gains rights through inheritance;
                   2. the whole tree is scanned for reparse points again; one found stops the
                      folder (it stays protected, its children are not reset);
                   3. every entry BELOW the folder back to inherited permissions
                      (icacls <folder>\* /reset /T: explicit rules, including other principals,
                      go; the folder keeps its protection);
                   4. the current user as owner of the folder and everything below (/setowner /T);
                   5. the tree is scanned again (after summary: owners, writers, reparse points).
                 icacls /T descends into a junction (checked 2026-12-07 on a scratch folder), which
                 is why the scans come first and between the steps. Prints a before and after
                 summary per folder. Exit 0 = all folders clean.

    After Apply (final-batch review L2): a DACL change does not revoke handles that were opened
    before it. A process of another account (for example a Codex sandbox session) that already
    held a file or folder open keeps the access it was granted. Sign out the other accounts'
    sessions (or reboot), then run -Mode Check before any signing, publishing or setup build.

    Output names folders only by the relative names above; the current user appears as
    <current user>, other non-builtin accounts as SIDs. No user paths are printed or logged.
    Run in a 64-bit Windows PowerShell:
        powershell -NoProfile -ExecutionPolicy Bypass -File tools\security\Protect-ReleaseFolders.ps1 -Mode Check
    Dot-sourcing the script defines the functions without running anything (used by tests).
#>
[CmdletBinding()]
param(
    [ValidateSet('Check', 'Apply')][string]$Mode
)
$ErrorActionPreference = 'Stop'

$IcaclsExe = Join-Path ([Environment]::SystemDirectory) 'icacls.exe'
$IcaclsTimeoutSeconds = 900
# Write-capable bits of an allow rule (FileSystemRights plus GENERIC_ALL and GENERIC_WRITE, which
# appear in inherit-only rules).
$WriteMask = [int64](0x2 -bor 0x4 -bor 0x10 -bor 0x40 -bor 0x100 -bor 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x10000000 -bor 0x40000000)

function Get-AllowedSids {
    return @([System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value, 'S-1-5-18', 'S-1-5-32-544')
}

# The fixed folder list: label (printed) and full path (never printed).
function Get-ReleaseFolderTargets {
    $repo = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..')).TrimEnd('\')
    if (-not [System.IO.File]::Exists((Join-Path $repo 'UniversalModLauncher.sln'))) { throw 'The repository root was not found next to this script.' }
    $targets = New-Object System.Collections.Generic.List[object]
    # The repository root first: its Apply resets everything below it to inherited permissions, and
    # the folders after it are then protected again on their own.
    $targets.Add([pscustomobject]@{ Label = 'UniversalModLauncher (repository root)'; Path = $repo })
    foreach ($rel in @('artifacts\signer-pinned', 'artifacts\catalog-rev3', 'artifacts\catalog-recreate', 'artifacts\installer', 'artifacts\publish', '.claude\visual\native')) {
        $targets.Add([pscustomobject]@{ Label = "UniversalModLauncher\$rel"; Path = (Join-Path $repo $rel) })
    }
    $targets.Add([pscustomobject]@{ Label = 'E:\CryostationCatalog'; Path = 'E:\CryostationCatalog' })
    return , $targets
}

# True when this process runs with an elevated (administrator) token. With UAC, a filtered token
# holds the Administrators SID only for deny, so IsInRole is false there.
function Test-IsElevated {
    $principal = New-Object System.Security.Principal.WindowsPrincipal ([System.Security.Principal.WindowsIdentity]::GetCurrent())
    return $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Test-IsReparsePoint([string]$Path) {
    return (([System.IO.File]::GetAttributes($Path) -band [System.IO.FileAttributes]::ReparsePoint) -ne 0)
}

# Every entry below $Root (files and folders), walked without descending into a reparse point.
# Returns @{ Entries = <full paths>; ReparsePoints = <relative names> }.
function Get-TreeEntries([string]$Root) {
    $entries = New-Object System.Collections.Generic.List[string]
    $links = New-Object System.Collections.Generic.List[string]
    $pending = New-Object System.Collections.Generic.Stack[string]
    $pending.Push($Root)
    while ($pending.Count -gt 0) {
        $dir = $pending.Pop()
        foreach ($file in [System.IO.Directory]::GetFiles($dir)) {
            $entries.Add($file)
            if (Test-IsReparsePoint $file) { $links.Add($file.Substring($Root.Length + 1)) }
        }
        foreach ($child in [System.IO.Directory]::GetDirectories($dir)) {
            $entries.Add($child)
            if (Test-IsReparsePoint $child) { $links.Add($child.Substring($Root.Length + 1)); continue }
            $pending.Push($child)
        }
    }
    return @{ Entries = $entries; ReparsePoints = $links }
}

# A principal for output: <current user>, a builtin or well-known name, or the bare SID.
function Format-Principal([string]$Sid) {
    if ($Sid -eq [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value) { return '<current user>' }
    if ($Sid -match '^S-1-(0|1|2|3|5-(1[0-9]|[0-9]|32-\d+|80-0|113|114))$' -or $Sid -match '^S-1-5-32-\d+$') {
        try { return (New-Object System.Security.Principal.SecurityIdentifier $Sid).Translate([System.Security.Principal.NTAccount]).Value } catch { return $Sid }
    }
    return $Sid
}

# Owner and DACL findings for $Root and everything below it.
function Get-FolderReport([string]$Root) {
    $allowed = Get-AllowedSids
    $sidType = [System.Security.Principal.SecurityIdentifier]
    $sections = [System.Security.AccessControl.AccessControlSections]'Owner, Access'
    $owners = @{}
    $writers = @{}
    $badOwners = @{}
    $unreadable = 0
    $tree = Get-TreeEntries $Root
    $all = @($Root) + @($tree.Entries)
    $rootProtected = $null
    foreach ($entry in $all) {
        try {
            $isDir = [System.IO.Directory]::Exists($entry)
            $acl = if ($isDir) { [System.IO.Directory]::GetAccessControl($entry, $sections) } else { [System.IO.File]::GetAccessControl($entry, $sections) }
            if ($entry -eq $Root) { $rootProtected = $acl.AreAccessRulesProtected }
            $owner = $acl.GetOwner($sidType).Value
            $owners[$owner] = 1 + [int]$owners[$owner]
            if ($allowed -notcontains $owner) { $badOwners[$owner] = 1 + [int]$badOwners[$owner] }
            # Counted once per entry, however many rules name the principal.
            $entryWriters = @{}
            foreach ($rule in $acl.GetAccessRules($true, $true, $sidType)) {
                if ($rule.AccessControlType -ne [System.Security.AccessControl.AccessControlType]::Allow) { continue }
                $sid = $rule.IdentityReference.Value
                if ($allowed -contains $sid) { continue }
                if (([int64]$rule.FileSystemRights -band $WriteMask) -ne 0) { $entryWriters[$sid] = $true }
            }
            foreach ($sid in $entryWriters.Keys) { $writers[$sid] = 1 + [int]$writers[$sid] }
        } catch { $unreadable++ }
    }
    return [pscustomobject]@{
        Entries       = $all.Count
        RootProtected = $rootProtected
        Owners        = $owners
        BadOwners     = $badOwners
        Writers       = $writers
        Unreadable    = $unreadable
        ReparsePoints = @($tree.ReparsePoints)
    }
}

function Format-Counts([hashtable]$Map) {
    if ($Map.Count -eq 0) { return 'none' }
    return (@($Map.Keys | Sort-Object | ForEach-Object { "$(Format-Principal $_) ($($Map[$_]))" }) -join ', ')
}

function Write-FolderReport([string]$Label, [string]$When, $Report) {
    $inherit = if ($null -eq $Report.RootProtected) { 'unknown' } elseif ($Report.RootProtected) { 'no (protected)' } else { 'yes' }
    Write-Host ("[{0}] {1}: {2} entries; folder inherits permissions: {3}; owners: {4}" -f $Label, $When, $Report.Entries, $inherit, (Format-Counts $Report.Owners))
    Write-Host ("[{0}] {1}: other principals with write rights (entries): {2}" -f $Label, $When, (Format-Counts $Report.Writers))
    if ($Report.BadOwners.Count) { Write-Host ("[{0}] {1}: owners outside current user/SYSTEM/Administrators: {2}" -f $Label, $When, (Format-Counts $Report.BadOwners)) }
    if ($Report.Unreadable) { Write-Host ("[{0}] {1}: entries whose owner or DACL could not be read: {2}" -f $Label, $When, $Report.Unreadable) }
    if ($Report.ReparsePoints.Count) { Write-Host ("[{0}] {1}: reparse points (junctions/links): {2}" -f $Label, $When, ($Report.ReparsePoints -join ', ')) }
}

function Get-ReportProblemCount($Report) {
    return ($Report.Writers.Count + $Report.BadOwners.Count + $Report.Unreadable + $Report.ReparsePoints.Count)
}

# Runs icacls.exe (System32) with an overall timeout; output is not printed (it holds full paths).
function Invoke-Icacls([string[]]$Arguments) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $IcaclsExe
    $quoted = foreach ($a in $Arguments) { if ($a -match '[\s"]') { '"' + $a.TrimEnd('\') + '"' } else { $a } }
    $psi.Arguments = ($quoted -join ' ')
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $process = [System.Diagnostics.Process]::Start($psi)
    try {
        $out = $process.StandardOutput.ReadToEndAsync()
        $err = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($IcaclsTimeoutSeconds * 1000)) {
            try { $process.Kill() } catch { }
            return -1
        }
        $process.WaitForExit()
        $null = $out.Wait(10000); $null = $err.Wait(10000)
        return $process.ExitCode
    } finally { $process.Dispose() }
}

# Apply for one folder. Returns $true when the folder was changed and checks clean afterwards.
function Protect-ReleaseFolder([string]$Root, [string]$Label) {
    $before = Get-FolderReport $Root
    Write-FolderReport $Label 'before' $before
    if ((Test-IsReparsePoint $Root) -or $before.ReparsePoints.Count) {
        Write-Host "[$Label] REFUSED: the folder is or contains a reparse point; nothing was changed."
        return $false
    }
    $user = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    # icacls treats a path ending in a backslash differently: pass the folder without one.
    $path = $Root.TrimEnd('\')
    $failed = 0
    # 1 the folder itself first (no /T): owner, then protected with full control for the three
    #   principals, inherited below. Other accounts lose every inherited right at once.
    $code = Invoke-Icacls @($path, '/setowner', "*$user", '/C', '/Q')
    if ($code -ne 0) { Write-Host "[$Label] icacls /setowner (folder) reported errors (exit $code)"; $failed++ }
    #   The folder's DACL is replaced as a whole (explicit rules of other principals on the folder
    #   itself go too; icacls /inheritance:r /grant:r would keep them).
    try {
        $security = New-Object System.Security.AccessControl.DirectorySecurity
        $security.SetSecurityDescriptorSddlForm("D:P(A;OICI;FA;;;$user)(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)", [System.Security.AccessControl.AccessControlSections]::Access)
        [System.IO.Directory]::SetAccessControl($path, $security)
    } catch {
        Write-Host "[$Label] the protected DACL could not be set on the folder ($($_.Exception.GetType().Name)); the entries below were not reset."
        return $false
    }
    # 2 re-scan: a link planted before step 1 took effect stops here (icacls /T follows junctions).
    $middle = Get-FolderReport $Root
    if ((Test-IsReparsePoint $Root) -or $middle.ReparsePoints.Count) {
        Write-FolderReport $Label 'after protecting the folder' $middle
        Write-Host "[$Label] REFUSED: a reparse point appeared while the folder was protected; the folder is protected, the entries below were NOT reset."
        return $false
    }
    if ($middle.Writers.Count) {
        Write-Host ("[{0}] entries whose own rules still let other principals write (reset next): {1}" -f $Label, (Format-Counts $middle.Writers))
    }
    # 3 every entry below the folder back to inherited-only permissions (explicit rules, including
    #   other principals, go). The wildcard leaves the folder's own protection in place.
    if (@([System.IO.Directory]::GetFileSystemEntries($path)).Count) {
        $code = Invoke-Icacls @((Join-Path $path '*'), '/reset', '/T', '/C', '/Q')
        if ($code -ne 0) { Write-Host "[$Label] icacls /reset (entries below) reported errors (exit $code)"; $failed++ }
    }
    # 4 owner: the current user, for the folder and everything below.
    $code = Invoke-Icacls @($path, '/setowner', "*$user", '/T', '/C', '/Q')
    if ($code -ne 0) { Write-Host "[$Label] icacls /setowner reported errors (exit $code)"; $failed++ }
    # 5 scanned again (owners, writers, reparse points).
    $after = Get-FolderReport $Root
    Write-FolderReport $Label 'after' $after
    $clean = ($failed -eq 0 -and (Get-ReportProblemCount $after) -eq 0 -and $after.RootProtected -eq $true)
    Write-Host ("[{0}] {1}" -f $Label, $(if ($clean) { 'protected' } else { 'NOT fully protected (see above)' }))
    return $clean
}

# Runs Check or Apply over $Targets (objects with Label and Path). Returns the exit code.
function Invoke-ReleaseFolderMode([string]$RunMode, $Targets) {
    if (-not [Environment]::Is64BitProcess) { Write-Host 'Refused: start the 64-bit Windows PowerShell.'; return 1 }
    if ($RunMode -eq 'Apply' -and (Test-IsElevated)) {
        Write-Host 'Refused: Apply does not run elevated. Start a normal (not "Run as administrator") Windows PowerShell; nothing was changed.'
        return 1
    }
    $problems = 0
    foreach ($target in $Targets) {
        if (-not [System.IO.Directory]::Exists($target.Path)) {
            if ([System.IO.File]::Exists($target.Path)) { Write-Host "[$($target.Label)] is a file, not a folder"; $problems++ }
            else { Write-Host "[$($target.Label)] not present (skipped)" }
            continue
        }
        if ($RunMode -eq 'Apply') {
            if (-not (Protect-ReleaseFolder $target.Path $target.Label)) { $problems++ }
        } else {
            $report = Get-FolderReport $target.Path
            Write-FolderReport $target.Label 'check' $report
            $count = Get-ReportProblemCount $report
            Write-Host ("[{0}] {1}" -f $target.Label, $(if ($count) { "FINDINGS: $count" } else { 'ok' }))
            if ($count) { $problems++ }
        }
    }
    Write-Host ("RESULT ({0}): {1}" -f $RunMode, $(if ($problems) { "$problems folder(s) with findings" } else { 'all present folders ok' }))
    if ($problems) { return 1 }
    return 0
}

if ($MyInvocation.InvocationName -eq '.') { return }
if (-not $Mode) { Write-Host 'Usage: Protect-ReleaseFolders.ps1 -Mode Check|Apply'; exit 2 }
exit (Invoke-ReleaseFolderMode $Mode (Get-ReleaseFolderTargets))
