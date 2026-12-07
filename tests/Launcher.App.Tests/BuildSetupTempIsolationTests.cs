using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace Launcher.App.Tests;

/// <summary>
/// Guards packaging\Build-Setup.ps1 against the final-batch review findings H1 (CodeDom and ISCC
/// used the shared %TEMP%), L3 (custom output folder unchecked, ISCC got the full environment)
/// and M1 (the repository root could be renamed and replaced during a build).
/// </summary>
public sealed class BuildSetupTempIsolationTests
{
    // The fixed part of ISCC's environment; the profile folders and PROCESSOR_* are added after it.
    private static readonly string[] FixedIsccEnvironmentKeys = ["SystemRoot", "windir", "PATH", "TEMP", "TMP", "OS", "NUMBER_OF_PROCESSORS"];

    private static string ReadScript() =>
        File.ReadAllText(Path.Combine(VisualCatalog.FindRepositoryRoot(), "packaging", "Build-Setup.ps1"))
            .Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string MainBlock(string script)
    {
        var start = script.IndexOf("\n$stagingDir = $null\n", StringComparison.Ordinal);
        Assert.True(start > 0, "The main block of Build-Setup.ps1 was not found.");
        return script[start..];
    }

    private static string FunctionBody(string script, string name)
    {
        var match = Regex.Match(script, @"(?ms)^function " + Regex.Escape(name) + @"\b.*?^}$");
        Assert.True(match.Success, $"Function {name} was not found.");
        return match.Value;
    }

    private static int IndexOrFail(string text, string value)
    {
        var index = text.IndexOf(value, StringComparison.Ordinal);
        Assert.True(index >= 0, $"Expected text not found: {value}");
        return index;
    }

    [Fact]
    public void AddTypeRunsOnlyInsideTheLoaderAfterThePrivateTempCheck()
    {
        var script = ReadScript();

        Assert.Single(Regex.Matches(script, @"(?m)^\s*Add-Type\b"));
        var loader = FunctionBody(script, "Add-BuildNativeTypes");
        Assert.True(IndexOrFail(loader, "Assert-PrivateTempPath $privateTempDir") < IndexOrFail(loader, "Add-Type -TypeDefinition"),
            "The private temporary folder must be verified before Add-Type compiles.");
        Assert.Contains("Add-BuildNativeTypes", FunctionBody(script, "Get-FinalPath"), StringComparison.Ordinal);

        // The check compares Path.GetTempPath() (what CodeDom uses) and the folder's private DACL.
        var check = FunctionBody(script, "Assert-PrivateTempPath");
        Assert.Contains("[System.IO.Path]::GetTempPath()", check, StringComparison.Ordinal);
        Assert.Contains("Assert-PrivateDirectory $expected", check, StringComparison.Ordinal);
        Assert.Contains("Assert-NoReparsePointOnPath $expected", check, StringComparison.Ordinal);
    }

    [Fact]
    public void PrivateTempIsCreatedAndSetBeforeAnythingElseAndRestoredInFinally()
    {
        var main = MainBlock(ReadScript());

        var create = IndexOrFail(main, "New-PrivateDirectory $tempCandidate");
        var setTemp = IndexOrFail(main, "[Environment]::SetEnvironmentVariable('TEMP', $privateTempDir, 'Process')");
        var setTmp = IndexOrFail(main, "[Environment]::SetEnvironmentVariable('TMP', $privateTempDir, 'Process')");
        var verify = IndexOrFail(main, "Assert-PrivateTempPath $privateTempDir");
        var verifyOnly = IndexOrFail(main, "if ($VerifyOnly) {");
        var guard = IndexOrFail(main, "$rootGuard = Open-RepositoryRootGuard");
        var inno = IndexOrFail(main, "Open-VerifiedInnoSetup $IsccPath");
        Assert.True(create < setTemp && setTemp < setTmp && setTmp < verify && verify < verifyOnly && verifyOnly < guard && guard < inno,
            "The private temporary folder must be created, set and verified before any other step.");
        Assert.Contains("$tempCandidate = Join-Path $stagingParent ($privateTempPrefix + [Guid]::NewGuid().ToString('N'))", main, StringComparison.Ordinal);
        Assert.Contains("$privateTempPrefix = 'cryostation-setup-tmp-'", ReadScript(), StringComparison.Ordinal);

        // finally: the caller's values come back before the folder is deleted.
        var finallyBlock = main[IndexOrFail(main, "} finally {")..];
        var restoreTemp = IndexOrFail(finallyBlock, "[Environment]::SetEnvironmentVariable('TEMP', $originalTemp, 'Process')");
        var restoreTmp = IndexOrFail(finallyBlock, "[Environment]::SetEnvironmentVariable('TMP', $originalTmp, 'Process')");
        var remove = IndexOrFail(finallyBlock, "Remove-TreeWithoutFollowingLinks $privateTempDir");
        Assert.True(restoreTemp < remove && restoreTmp < remove, "TEMP/TMP must be restored before the private folder is deleted.");
        Assert.Contains("$rootGuard.Handle.Dispose()", finallyBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void IsccStartsWithAnAllowListedEnvironmentAndThePrivateTemp()
    {
        var script = ReadScript();
        var main = MainBlock(script);

        Assert.DoesNotMatch(new Regex(@"&\s*\$isccPathVerified"), script);
        var invoke = IndexOrFail(main, "Invoke-IsccProcess $isccPathVerified $isccArguments $isccEnvironment $privateTempDir");
        Assert.True(IndexOrFail(main, "$isccEnvironment = Get-IsccEnvironment $privateTempDir") < invoke);
        Assert.Contains("if ($isccExit -ne 0) { throw \"ISCC failed with exit code $isccExit.\" }", main, StringComparison.Ordinal);

        var process = FunctionBody(script, "Invoke-IsccProcess");
        Assert.Contains("$start.UseShellExecute = $false", process, StringComparison.Ordinal);
        Assert.Contains("$start.EnvironmentVariables.Clear()", process, StringComparison.Ordinal);
        Assert.Contains("$start.WorkingDirectory = $WorkingDirectory", process, StringComparison.Ordinal);
        Assert.Contains("$process.WaitForExit($TimeoutMilliseconds)", process, StringComparison.Ordinal);
        Assert.True(IndexOrFail(process, "EnvironmentVariables.Clear()") < IndexOrFail(process, "[System.Diagnostics.Process]::Start($start)"));

        var environment = FunctionBody(script, "Get-IsccEnvironment");
        var keys = Regex.Matches(environment, @"(?m)^\s{8}([A-Za-z_]+)\s+=").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(FixedIsccEnvironmentKeys, keys);
        Assert.Contains("PATH                 = $system32", environment, StringComparison.Ordinal);
        Assert.Contains("TEMP                 = $TempFolder", environment, StringComparison.Ordinal);
        Assert.Contains("TMP                  = $TempFolder", environment, StringComparison.Ordinal);
        Assert.Contains("'^PROCESSOR_(ARCHITECTURE|ARCHITEW6432|IDENTIFIER|LEVEL|REVISION)$'", environment, StringComparison.Ordinal);
    }

    [Fact]
    public void OutputFolderPrivacyIsCheckedBeforeStagingAndIsccAndRefusedForReleaseBuilds()
    {
        var script = ReadScript();
        var main = MainBlock(script);

        var create = IndexOrFail(main, "[void][System.IO.Directory]::CreateDirectory($outputFull)");
        var check = IndexOrFail(main, "$outputPrivacy = Get-OutputPrivacyProblems $outputFull");
        var staging = IndexOrFail(main, "New-PrivateDirectory $stagingCandidate");
        var iscc = IndexOrFail(main, "Invoke-IsccProcess $isccPathVerified");
        Assert.True(create < check && check < staging && staging < iscc, "The output folder must be checked after it exists and before staging and ISCC.");
        Assert.Contains("Assert-NoReparsePointOnPath $outputFull", main, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"if \(\$outputPrivacy\.Count\) \{\n[^\n]*\n\s*if \(-not \$AllowVersionMismatchForCompileTest\) \{\n\s*throw "), main);

        // Inside the repository the chain from the root down; outside it every folder up to the volume root.
        var output = FunctionBody(script, "Get-OutputPrivacyProblems");
        Assert.Contains("if (Test-PathWithin $full $repositoryRoot) { return , (Get-PathPrivacyProblems $full) }", output, StringComparison.Ordinal);
        Assert.Contains("Add-FolderWriteProblems $probe $label $problems", output, StringComparison.Ordinal);

        // The output folder may not sit in a staging or private temporary folder.
        Assert.Contains("[regex]::Escape($privateTempPrefix)", main, StringComparison.Ordinal);
    }

    [Fact]
    public void RepositoryRootIsHeldWithoutDeleteSharingAndItsFileIdComparedAtTheEnd()
    {
        var script = ReadScript();
        var main = MainBlock(script);

        // FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES | SYNCHRONIZE, share Read|Write only, backup semantics.
        Assert.Contains("CreateFileW(path, 0x00100081, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero)", script, StringComparison.Ordinal);
        Assert.Contains("GetFileInformationByHandleEx(handle, 18, out info", script, StringComparison.Ordinal);
        var open = FunctionBody(script, "Open-RepositoryRootGuard");
        Assert.Contains("[CryostationBuild.FinalPath]::OfHandle($handle)", open, StringComparison.Ordinal);

        var guard = IndexOrFail(main, "$rootGuard = Open-RepositoryRootGuard");
        var firstCompare = IndexOrFail(main, "Assert-RepositoryRootUnchanged $rootGuard\n    # Only now");
        var move = IndexOrFail(main, "[System.IO.File]::Move($pair[0], $pair[1])");
        var lastCompare = main.LastIndexOf("Assert-RepositoryRootUnchanged $rootGuard\n    $exitCode = 0", StringComparison.Ordinal);
        Assert.True(guard < firstCompare && firstCompare < move && move < lastCompare, "The root file ID must be compared before the move and at the end.");

        // Ancestors only warn: DELETE, DELETE_CHILD, WRITE_DAC, WRITE_OWNER, GENERIC_ALL; inherit-only rules skipped.
        var ancestors = FunctionBody(script, "Get-RepositoryAncestorWarnings");
        Assert.Contains("PropagationFlags]::InheritOnly) { continue }", ancestors, StringComparison.Ordinal);
        Assert.Contains("$renameMask = [int64](0x40 -bor 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x10000000)", script, StringComparison.Ordinal);
        Assert.DoesNotContain("throw", ancestors, StringComparison.Ordinal);
        Assert.Contains("$renameMask -band (-bnot [int64]0x10000)", ancestors, StringComparison.Ordinal);
        Assert.Contains("Write-Warning \"A folder above the repository root", main, StringComparison.Ordinal);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ScriptCopyHoldsTheRootAndCleansThePrivateTempWhenItRefusesBeforeIscc()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Build-Setup.ps1 is Windows-only.");

        // A copy of the script in a scratch repository root. An invalid -CompileTestVersion refuses
        // after the private temp, the native helpers (Add-Type) and the root guard, before ISCC.
        // The scratch root is a private folder under %LOCALAPPDATA%, never the shared %TEMP%, where
        // another account could swap the script copy before powershell.exe runs it.
        using var scratch = new PrivateScratchDirectory();
        var root = scratch.Path;
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var before = Directory.GetDirectories(localAppData, "cryostation-setup-tmp-*").ToHashSet(StringComparer.OrdinalIgnoreCase);

        var scriptCopy = Path.Combine(root, "packaging", "Build-Setup.ps1");
        Directory.CreateDirectory(Path.GetDirectoryName(scriptCopy)!);
        File.Copy(Path.Combine(VisualCatalog.FindRepositoryRoot(), "packaging", "Build-Setup.ps1"), scriptCopy);
        File.WriteAllText(Path.Combine(root, "UniversalModLauncher.sln"), string.Empty);
        File.WriteAllText(Path.Combine(root, "Directory.Build.props"), "<Project><PropertyGroup><Version>1.2.3</Version></PropertyGroup></Project>");

        var (exitCode, output) = RunBuildSetup(scriptCopy, root, "-CompileTestVersion", "not-a-version");

        Assert.Equal(1, exitCode);
        Assert.Contains("Repository root held open without delete sharing (file ID recorded).", output, StringComparison.Ordinal);
        Assert.Contains("Build-Setup refused: -CompileTestVersion 'not-a-version' is not MAJOR.MINOR.PATCH", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Could not delete", output, StringComparison.Ordinal);
        Assert.DoesNotContain("System.Collections.Generic.List", output, StringComparison.Ordinal);
        var after = Directory.GetDirectories(localAppData, "cryostation-setup-tmp-*");
        Assert.All(after, folder => Assert.Contains(folder, before));
    }

    private static (int ExitCode, string Output) RunBuildSetup(string script, string workingDirectory, params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script }.Concat(arguments))
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var standardError = process.StandardError.ReadToEndAsync();
        var standardOutput = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(120_000), "Build-Setup.ps1 did not finish.");
        // Windows PowerShell wraps long lines at the console width; join them before matching.
        return (process.ExitCode, Regex.Replace(standardOutput + standardError.Result, @"\r?\n", string.Empty));
    }
}
