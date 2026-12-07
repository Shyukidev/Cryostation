using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace Launcher.App.Tests;

/// <summary>
/// Guards the final-batch review fixes in the two owner-run build scripts
/// (tools\CatalogSigner\Pin-SignerBuild.ps1 and tools\packaging\Publish-Cryostation.ps1):
/// H1, dotnet and the script get a private TEMP/TMP inside the protected build folder instead of
/// the shared user %TEMP%; M1, the repository root is held open without delete sharing for the
/// whole run and its file ID is checked again at the end, and Pin refuses an unprotected root;
/// L4, the header no longer claims NuGet re-hashes extracted packages.
/// </summary>
public sealed class ScriptTempIsolationTests
{
    private const string PinScript = @"tools\CatalogSigner\Pin-SignerBuild.ps1";
    private const string PublishScript = @"tools\packaging\Publish-Cryostation.ps1";
    private const string SharedBlockStart = "# --- Final-batch review H1: private TEMP/TMP";
    private const string SharedBlockEnd = "# Problems of one existing folder";

    [Theory]
    [InlineData(PinScript)]
    [InlineData(PublishScript)]
    public void BuildEnvironmentNeverInheritsTheUserTemp(string relativePath)
    {
        var script = ReadScript(relativePath);

        var keep = Regex.Match(script, @"(?m)^\$keepVariables = @\((?<list>[^\n]*)\)$");
        Assert.True(keep.Success, "$keepVariables was not found.");
        Assert.DoesNotContain("'TEMP'", keep.Groups["list"].Value, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("'TMP'", keep.Groups["list"].Value, StringComparison.OrdinalIgnoreCase);

        var startInfo = ExtractFunction(script, "New-CleanDotnetStartInfo");
        Assert.Contains("$psi.EnvironmentVariables.Clear()", startInfo, StringComparison.Ordinal);
        Assert.Contains("$psi.EnvironmentVariables['TEMP'] = $temp", startInfo, StringComparison.Ordinal);
        Assert.Contains("$psi.EnvironmentVariables['TMP'] = $temp", startInfo, StringComparison.Ordinal);
        Assert.Contains("-not ([System.IO.Path]::GetDirectoryName($temp) -ieq $work)", startInfo, StringComparison.Ordinal);
        Assert.Contains("(Test-IsLink $temp)", startInfo, StringComparison.Ordinal);

        // Invoke-CleanDotnet builds its process only through the factored start info.
        var invoke = ExtractFunction(script, "Invoke-CleanDotnet");
        Assert.Contains("$psi = New-CleanDotnetStartInfo $Arguments $WorkingDirectory $TempDirectory", invoke, StringComparison.Ordinal);
        Assert.DoesNotContain("EnvironmentVariables", invoke, StringComparison.Ordinal);

        // Every dotnet call passes the private temp folder.
        Assert.DoesNotMatch(new Regex(@"(?im)seconds \$buildRoot\s*$"), script);
        Assert.True(Regex.Matches(script, @"(?i)Seconds \$buildRoot \$buildTemp\n").Count >= 2, "Both dotnet calls must pass $buildTemp.");

        // The private temp folder is the verified protected-directory helper, inside the build root.
        var newTemp = ExtractFunction(script, "New-PrivateTempDirectory");
        Assert.Contains("$tmp = Join-Path $BuildRoot.TrimEnd('\\') 'tmp'", newTemp, StringComparison.Ordinal);
        Assert.Contains("New-ProtectedDirectory $tmp", newTemp, StringComparison.Ordinal);

        // No in-process compilation through %TEMP% (comment lines may mention it).
        Assert.DoesNotMatch(new Regex(@"(?im)^(?!\s*#)[^\n]*\bAdd-Type\b"), script);
    }

    [Theory]
    [InlineData(PinScript)]
    [InlineData(PublishScript)]
    public void ScriptTempIsRedirectedBeforeTheBuildAndRestoredBeforeTheFolderIsDeleted(string relativePath)
    {
        var script = ReadScript(relativePath);

        var created = script.IndexOf("$buildTemp = New-PrivateTempDirectory $buildRoot\n", StringComparison.Ordinal);
        var set = script.IndexOf("Set-ProcessTemp $buildTemp\n", StringComparison.Ordinal);
        var firstDotnet = script.IndexOf("Invoke-CleanDotnet @('restore'", StringComparison.Ordinal);
        Assert.True(created > 0 && set > created && firstDotnet > set, "The private temp folder must be created and set before the first dotnet call.");

        // Restore-ProcessTemp runs right before the private build folder is deleted.
        Assert.Matches(new Regex(@"Restore-ProcessTemp\n\s*Remove-PrivateBuildFolder \$buildRoot\n"), script);
        var restore = ExtractFunction(script, "Restore-ProcessTemp");
        Assert.Contains("$env:TEMP = $script:savedTempValues['TEMP']", restore, StringComparison.Ordinal);
        Assert.Contains("$env:TMP = $script:savedTempValues['TMP']", restore, StringComparison.Ordinal);
    }

    [Fact]
    public void PinRestoresTheTempInFinallyAndPublishInItsTrap()
    {
        var pin = ReadScript(PinScript);
        Assert.Matches(new Regex(@"\} finally \{\n\s*Restore-ProcessTemp\n\s*Remove-PrivateBuildFolder \$buildRoot\n\s*\}"), pin);

        var publish = ReadScript(PublishScript);
        Assert.Matches(new Regex(@"(?m)^trap \{ Restore-ProcessTemp; [^\n]*Remove-PrivateBuildFolder \$script:buildRoot[^\n]*break \}$"), publish);
    }

    [Fact]
    public void BothScriptsShareTheSameIsolationHelpers()
    {
        var pin = ReadScript(PinScript);
        var publish = ReadScript(PublishScript);

        Assert.Equal(Extract(pin, SharedBlockStart, SharedBlockEnd), Extract(publish, SharedBlockStart, SharedBlockEnd));
        Assert.Equal(ExtractFunction(pin, "New-CleanDotnetStartInfo"), ExtractFunction(publish, "New-CleanDotnetStartInfo"));
    }

    [Fact]
    public void RootHandleDoesNotShareDeleteAndIsOpenedThroughEmittedPInvoke()
    {
        var script = ReadScript(PinScript);

        var open = ExtractFunction(script, "Open-DirectoryIdentityHandle");
        // GENERIC_READ (counts for sharing), FILE_SHARE_READ | FILE_SHARE_WRITE (no FILE_SHARE_DELETE),
        // OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT.
        Assert.Contains("$access = if ($Hold) { [uint32]2147483648 }", open, StringComparison.Ordinal);
        Assert.Contains("$share = if ($Hold) { [uint32]3 }", open, StringComparison.Ordinal);
        Assert.Contains("[uint32]3, [uint32](0x02000000 -bor 0x00200000)", open, StringComparison.Ordinal);

        var api = ExtractFunction(script, "Get-DirectoryHandleApi");
        Assert.Contains("DefineDynamicAssembly", api, StringComparison.Ordinal);
        Assert.Contains("[System.Reflection.Emit.AssemblyBuilderAccess]::Run", api, StringComparison.Ordinal);
        Assert.Contains("DefineMethod('CreateFileW'", api, StringComparison.Ordinal);
        Assert.Contains("DefineMethod('GetFileInformationByHandle'", api, StringComparison.Ordinal);

        var root = ExtractFunction(script, "Open-RepositoryRootIdentity");
        Assert.Contains("Open-DirectoryIdentityHandle $Path -Hold", root, StringComparison.Ordinal);
        Assert.Contains("($identity.Attributes -band 0x400) -ne 0", root, StringComparison.Ordinal);

        var check = ExtractFunction(script, "Test-RepositoryRootIdentity");
        Assert.Contains("$now.Id -ceq $Identity.Id", check, StringComparison.Ordinal);
    }

    [Fact]
    public void PinHoldsTheRootRefusesAnUnprotectedRootAndChecksTheIdBeforeFinishing()
    {
        var script = ReadScript(PinScript);

        var pinMode = script.IndexOf("if ($Mode -eq 'Pin') {", StringComparison.Ordinal);
        var open = script.IndexOf("$rootIdentity = Open-RepositoryRootIdentity $repo\n", StringComparison.Ordinal);
        var privacy = script.IndexOf("$privacy = Get-PinPrivacyProblems\n", StringComparison.Ordinal);
        var refused = script.IndexOf("Exit-Refused 'nothing pinned.'", StringComparison.Ordinal);
        var copy = script.IndexOf("$copyInfo = New-PrivateSourceCopy", StringComparison.Ordinal);
        Assert.True(pinMode > 0 && open > pinMode && privacy > open && refused > privacy && copy > refused,
            "Pin must open the root, check its privacy and refuse before the private copy is made.");

        var chain = ExtractFunction(script, "Get-PinPrivacyProblems");
        Assert.Contains("'artifacts\\signer-pinned'", chain, StringComparison.Ordinal);
        Assert.Contains("$projectDirs", chain, StringComparison.Ordinal);
        Assert.Contains("Get-PathPrivacyProblems $folder", chain, StringComparison.Ordinal);
        var walk = ExtractFunction(script, "Get-PathPrivacyProblems");
        Assert.Contains("'the repository root'", walk, StringComparison.Ordinal);

        // The privacy chain is checked again right before the pin folder is created.
        var late = script.IndexOf("$latePrivacy = Get-PinPrivacyProblems", StringComparison.Ordinal);
        var pinFolder = script.IndexOf("New-ProtectedDirectory $target", StringComparison.Ordinal);
        Assert.True(late > copy && pinFolder > late, "The privacy chain must be re-checked before the pin folder is created.");

        // The ID check runs inside the try (a mismatch deletes the pin) after the pin is verified.
        var verified = script.IndexOf("$check = Get-BinProblems $target", StringComparison.Ordinal);
        var idCheck = script.IndexOf("if (-not (Test-RepositoryRootIdentity $rootIdentity)) { throw", StringComparison.Ordinal);
        var catchBlock = script.IndexOf("if ($pinCreated -and", StringComparison.Ordinal);
        Assert.True(verified > 0 && idCheck > verified && catchBlock > idCheck, "The root ID check must run after the pin is verified and inside the try.");
    }

    [Fact]
    public void PublishHoldsTheRootFromTheStartAndChecksTheIdBeforeTheManifest()
    {
        var script = ReadScript(PublishScript);

        var guard = script.IndexOf("if ($MyInvocation.InvocationName -eq '.') { return }", StringComparison.Ordinal);
        var open = script.IndexOf("$rootIdentity = Open-RepositoryRootIdentity $repositoryRoot\n", StringComparison.Ordinal);
        var firstProbe = script.IndexOf("\nAssert-NoReparsePointOnPath $publishRoot\nAssert-NoReparsePointOnPath $manifestPath", StringComparison.Ordinal);
        var privacy = script.IndexOf("$privacy = Get-PathPrivacyProblems $publishParent", StringComparison.Ordinal);
        Assert.True(guard > 0 && open > guard && firstProbe > open && privacy > firstProbe, "Publish must open the root before its first check.");

        var idCheck = script.IndexOf("if (-not (Test-RepositoryRootIdentity $rootIdentity)) { throw", StringComparison.Ordinal);
        var write = script.IndexOf("[System.IO.File]::WriteAllText($manifestPath", StringComparison.Ordinal);
        var below = script.IndexOf("\nAssert-NoReparsePointBelow $publishRoot", StringComparison.Ordinal);
        Assert.True(below > 0 && idCheck > below && write > idCheck, "The root ID check must run right before the manifest is written.");
    }

    [Theory]
    [InlineData(PinScript, "Write-Output \"WARNING: $warning.")]
    [InlineData(PublishScript, "Write-Warning \"$warning.")]
    public void AncestorControlIsAWarningNotARefusal(string relativePath, string warningLine)
    {
        var script = ReadScript(relativePath);

        var loop = Regex.Match(script, @"foreach \(\$warning in \(Get-AncestorControlWarnings \$(repo|repositoryRoot)\)\) \{\n(?<body>[^\n]*)\n\s*\}");
        Assert.True(loop.Success, "The ancestor warning loop was not found.");
        Assert.Contains(warningLine, loop.Groups["body"].Value, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"\b(throw|Exit-Refused|exit)\b"), loop.Groups["body"].Value);

        var check = ExtractFunction(script, "Get-AncestorControlWarnings");
        // DELETE_CHILD, DELETE, WRITE_DAC, WRITE_OWNER, GENERIC_ALL; inherit-only rules do not apply to the folder.
        Assert.Contains("$mask = [int64](0x40 -bor 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x10000000)", check, StringComparison.Ordinal);
        Assert.Contains("PropagationFlags]::InheritOnly", check, StringComparison.Ordinal);
        Assert.Contains("is owned by another account", check, StringComparison.Ordinal);
        // A volume root cannot be renamed, so DELETE alone is not reported there.
        Assert.Contains("$mask -band (-bnot [int64]0x10000)", check, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(PinScript)]
    [InlineData(PublishScript)]
    public void HeaderDescribesWhatNuGetLockedModeActuallyChecks(string relativePath)
    {
        var script = ReadScript(relativePath);

        Assert.DoesNotContain("checks each package against the contentHash", script, StringComparison.Ordinal);
        Assert.DoesNotContain("NuGet checks each one against the", script, StringComparison.Ordinal);
        Assert.Contains(".nupkg.metadata", script, StringComparison.Ordinal);
        Assert.Contains("does not re-hash", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(PinScript)]
    [InlineData(PublishScript)]
    public void RootIdentityResolvesTheWholePathThroughTheFinalPathName(string relativePath)
    {
        var script = ReadScript(relativePath);

        var api = ExtractFunction(script, "Get-DirectoryHandleApi");
        Assert.Contains("DefineMethod('GetFinalPathNameByHandleW'", api, StringComparison.Ordinal);

        var finalPath = ExtractFunction(script, "Get-DirectoryFinalPath");
        Assert.Contains("$api::GetFinalPathNameByHandleW($Handle, $buffer, [uint32]$buffer.Capacity, [uint32]0)", finalPath, StringComparison.Ordinal);
        Assert.Contains("if ($text.StartsWith('\\\\?\\', [System.StringComparison]::Ordinal)) { return $text.Substring(4) }", finalPath, StringComparison.Ordinal);

        // The held handle's final path is compared right after the open, before anything else.
        var root = ExtractFunction(script, "Open-RepositoryRootIdentity");
        var open = root.IndexOf("$handle = Open-DirectoryIdentityHandle $Path -Hold", StringComparison.Ordinal);
        var final = root.IndexOf("$final = (Get-DirectoryFinalPath $handle).TrimEnd('\\')", StringComparison.Ordinal);
        var compare = root.IndexOf("$final.Equals([System.IO.Path]::GetFullPath($Path).TrimEnd('\\'), [System.StringComparison]::OrdinalIgnoreCase)", StringComparison.Ordinal);
        var identity = root.IndexOf("$identity = Get-DirectoryIdentity $handle", StringComparison.Ordinal);
        Assert.True(open >= 0 && final > open && compare > final && identity > compare, "The final path must be compared right after the root is opened.");
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void PrivateScratchDirectoryHasAProtectedDaclForTheOwnerSystemAndAdministratorsOnly()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DACLs are Windows-only.");

        string path;
        using (var scratch = new PrivateScratchDirectory())
        {
            path = scratch.Path;
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            Assert.Equal(Path.GetFullPath(localAppData).TrimEnd('\\'), Path.GetDirectoryName(path), ignoreCase: true);
            Assert.StartsWith(PrivateScratchDirectory.NamePrefix, Path.GetFileName(path), StringComparison.Ordinal);
            Assert.Empty(PrivateScratchDirectory.DescribeProblems(path));

            var security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            using var me = WindowsIdentity.GetCurrent();
            Assert.Equal(me.User!.Value, security.GetOwner(typeof(SecurityIdentifier))?.Value);
            Assert.True(security.AreAccessRulesProtected);
            var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .ToList();
            Assert.All(rules, rule =>
            {
                Assert.False(rule.IsInherited);
                Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
                Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights & FileSystemRights.FullControl);
                Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, rule.InheritanceFlags);
            });
            var sids = rules.Select(rule => rule.IdentityReference.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
            Assert.Equal(PrivateScratchDirectory.AllowedSids.Order(StringComparer.Ordinal), sids);
            Assert.Equal(3, PrivateScratchDirectory.AllowedSids.Count);
            Assert.Contains(me.User.Value, PrivateScratchDirectory.AllowedSids);

            // A file written inside inherits only those rules.
            var file = Path.Combine(path, "probe.txt");
            File.WriteAllText(file, "probe");
            var fileSids = new FileInfo(file).GetAccessControl()
                .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Select(rule => rule.IdentityReference.Value)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal);
            Assert.Equal(PrivateScratchDirectory.AllowedSids.Order(StringComparer.Ordinal), fileSids);

            // The check is not a rubber stamp: a plain subfolder (unprotected, inherited rules) fails it.
            var inheriting = Directory.CreateDirectory(Path.Combine(path, "inheriting"));
            var inheritingProblems = PrivateScratchDirectory.DescribeProblems(inheriting.FullName);
            Assert.Contains("the DACL is not protected", inheritingProblems);
            Assert.Contains(inheritingProblems, problem => problem.StartsWith("an inherited rule for ", StringComparison.Ordinal));
        }

        Assert.False(Directory.Exists(path), "The scratch folder must be deleted on dispose.");
    }

    [Theory]
    [InlineData(PinScript)]
    [InlineData(PublishScript)]
    [SupportedOSPlatform("windows")]
    public void HelpersIsolateTempAndHoldTheRootAtRuntime(string relativePath)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The scripts, DACLs and directory handles are Windows-only.");

        // Dot-sourcing defines the functions only (both scripts return before doing anything);
        // everything the helper creates stays in a private scratch folder (never the shared %TEMP%,
        // where another account could swap the helper script before it runs).
        using var scratch = new PrivateScratchDirectory();
        var work = Path.Combine(scratch.Path, "work");
        Directory.CreateDirectory(work);
        var helper = Path.Combine(scratch.Path, "exercise.ps1");
        File.WriteAllText(helper, RuntimeHelper);

        var script = Path.Combine(VisualCatalog.FindRepositoryRoot(), relativePath);
        var (exitCode, output) = RunPowerShell(helper, "-Script", script, "-Scratch", work);

        if (exitCode != 0)
        {
            Assert.Fail($"The helper script exited with {exitCode}.\n{output}");
        }

        var results = Regex.Matches(output, @"(?m)^RESULT (?<name>\w+)=(?<value>\w+)\r?$")
            .ToDictionary(m => m.Groups["name"].Value, m => m.Groups["value"].Value, StringComparer.Ordinal);
        foreach (var name in new[]
        {
            "TempInsideBuildRoot", "TempPrivate", "StartInfoTemp", "StartInfoHasNoUserTemp", "StartInfoRefusesOutsideTemp",
            "StartInfoRefusesEmptyTemp", "ProcessTempSet", "ProcessTempRestored", "IdentityMatches", "RootRenameBlocked",
            "ParentRenameBlocked", "ClosedHandleFails", "ParentRenameWorksAfterClose", "ReplacementDetected", "JunctionRootRefused",
            "RealPathAccepted", "JunctionAboveRootRefused"
        })
        {
            Assert.True(results.TryGetValue(name, out var value), $"{name} was not reported.\n{output}");
            if (!string.Equals(value, "True", StringComparison.Ordinal))
            {
                Assert.Fail($"{name} = {value}\n{output}");
            }
        }
    }

    private const string RuntimeHelper = """
        param([string]$Script, [string]$Scratch)
        $ErrorActionPreference = 'Stop'
        . $Script
        function Out-Result([string]$Name, [bool]$Value) { Write-Output ('RESULT ' + $Name + '=' + $Value) }

        # H1: private temp folder directly inside a protected build folder.
        $buildRoot = Join-Path $Scratch 'build'
        New-ProtectedDirectory $buildRoot
        $tmp = New-PrivateTempDirectory $buildRoot
        Out-Result 'TempInsideBuildRoot' ([System.IO.Path]::GetDirectoryName($tmp) -eq $buildRoot)
        $me = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        $acl = [System.IO.Directory]::GetAccessControl($tmp)
        $others = @($acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]) | Where-Object { @($me, 'S-1-5-18', 'S-1-5-32-544') -notcontains $_.IdentityReference.Value -or $_.IsInherited })
        Out-Result 'TempPrivate' ($acl.AreAccessRulesProtected -and $others.Count -eq 0 -and $acl.GetOwner([System.Security.Principal.SecurityIdentifier]).Value -eq $me)
        $userTemp = $env:TEMP
        $psi = New-CleanDotnetStartInfo @('--info') $buildRoot $tmp
        Out-Result 'StartInfoTemp' ($psi.EnvironmentVariables['TEMP'] -eq $tmp -and $psi.EnvironmentVariables['TMP'] -eq $tmp -and $psi.WorkingDirectory -eq $buildRoot)
        Out-Result 'StartInfoHasNoUserTemp' (@($psi.EnvironmentVariables.Values) -notcontains $userTemp)
        $refused = $false
        try { $null = New-CleanDotnetStartInfo @('--info') $buildRoot $userTemp } catch { $refused = $true }
        Out-Result 'StartInfoRefusesOutsideTemp' $refused
        $refused = $false
        try { $null = New-CleanDotnetStartInfo @('--info') $buildRoot '' } catch { $refused = $true }
        Out-Result 'StartInfoRefusesEmptyTemp' $refused
        Set-ProcessTemp $tmp
        Out-Result 'ProcessTempSet' ($env:TEMP -eq $tmp -and $env:TMP -eq $tmp -and [System.IO.Path]::GetTempPath().TrimEnd('\') -eq $tmp)
        Restore-ProcessTemp
        Out-Result 'ProcessTempRestored' ($env:TEMP -eq $userTemp)

        # M1: the held root handle blocks renaming the root and its parent; the ID check sees a swap.
        $parent = Join-Path $Scratch 'parent'
        $root = Join-Path $parent 'repo'
        $null = [System.IO.Directory]::CreateDirectory($root)
        $identity = Open-RepositoryRootIdentity $root
        Out-Result 'IdentityMatches' (Test-RepositoryRootIdentity $identity)
        $blocked = $false
        try { [System.IO.Directory]::Move($root, (Join-Path $parent 'repo-renamed')) } catch { $blocked = $true }
        Out-Result 'RootRenameBlocked' $blocked
        $blocked = $false
        try { [System.IO.Directory]::Move($parent, (Join-Path $Scratch 'parent-renamed')) } catch { $blocked = $true }
        Out-Result 'ParentRenameBlocked' $blocked
        Close-RepositoryRootIdentity $identity
        Out-Result 'ClosedHandleFails' (-not (Test-RepositoryRootIdentity $identity))
        [System.IO.Directory]::Move($parent, (Join-Path $Scratch 'parent-renamed'))
        [System.IO.Directory]::Move((Join-Path $Scratch 'parent-renamed'), $parent)
        Out-Result 'ParentRenameWorksAfterClose' ([System.IO.Directory]::Exists($root))
        [System.IO.Directory]::Move($root, (Join-Path $parent 'repo-moved'))
        $null = [System.IO.Directory]::CreateDirectory($root)
        $fresh = Open-DirectoryIdentityHandle $root -Hold
        try { Out-Result 'ReplacementDetected' (-not (Test-RepositoryRootIdentity ([pscustomobject]@{ Path = $root; Handle = $fresh; Id = $identity.Id }))) } finally { $fresh.Dispose() }
        $junction = Join-Path $parent 'junction'
        $null = & (Join-Path ([Environment]::SystemDirectory) 'cmd.exe') /d /c mklink /J $junction (Join-Path $parent 'repo-moved')
        $refused = $false
        try { $linked = Open-RepositoryRootIdentity $junction; Close-RepositoryRootIdentity $linked } catch { $refused = $true }
        Out-Result 'JunctionRootRefused' ($refused -and [System.IO.Directory]::Exists($junction))
        if ([System.IO.Directory]::Exists($junction)) { [System.IO.Directory]::Delete($junction) }

        # The final path of the held handle must be the root path itself: parent\link -> parent\real
        # makes parent\link\repo a plain folder whose path runs through a junction above it.
        $real = Join-Path $parent 'real'
        $null = [System.IO.Directory]::CreateDirectory((Join-Path $real 'repo'))
        $accepted = $false
        try { $direct = Open-RepositoryRootIdentity (Join-Path $real 'repo'); $accepted = Test-RepositoryRootIdentity $direct; Close-RepositoryRootIdentity $direct } catch { $accepted = $false }
        Out-Result 'RealPathAccepted' $accepted
        $aboveLink = Join-Path $parent 'link'
        $null = & (Join-Path ([Environment]::SystemDirectory) 'cmd.exe') /d /c mklink /J $aboveLink $real
        $linked = ([System.IO.File]::GetAttributes($aboveLink) -band [System.IO.FileAttributes]::ReparsePoint) -ne 0
        $refusedMessage = ''
        try { $viaLink = Open-RepositoryRootIdentity (Join-Path $aboveLink 'repo'); Close-RepositoryRootIdentity $viaLink } catch { $refusedMessage = $_.Exception.Message }
        Out-Result 'JunctionAboveRootRefused' ($linked -and $refusedMessage -like '*reached through a junction, link, short name or substituted drive*')
        if ([System.IO.Directory]::Exists($aboveLink)) { [System.IO.Directory]::Delete($aboveLink) }
        """;

    private static (int ExitCode, string Output) RunPowerShell(string script, params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script }.Concat(arguments))
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var standardError = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        var standardOutput = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(120_000), "The helper script did not finish.");
        return (process.ExitCode, standardOutput + standardError.Result);
    }

    private static string ReadScript(string relativePath) =>
        File.ReadAllText(Path.Combine(VisualCatalog.FindRepositoryRoot(), relativePath)).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string Extract(string script, string start, string end)
    {
        var from = script.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"'{start}' was not found.");
        var to = script.IndexOf(end, from, StringComparison.Ordinal);
        Assert.True(to > from, $"'{end}' was not found after '{start}'.");
        return script[from..to];
    }

    /// <summary>The text of a top-level PowerShell function, from its declaration to its closing brace.</summary>
    private static string ExtractFunction(string script, string name)
    {
        var match = Regex.Match(script, @"(?ms)^function " + Regex.Escape(name) + @"\b.*?^\}$");
        Assert.True(match.Success, $"function {name} was not found.");
        return match.Value;
    }
}
