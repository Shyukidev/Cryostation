using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace Launcher.App.Tests;

/// <summary>
/// Guards the C8 packaging inputs: the readable license notices that ship beside the
/// executable and the defensive shape of the Inno Setup script.
/// </summary>
public sealed class PackagingTests
{
    private const string NoticesFileName = "THIRD-PARTY-NOTICES.txt";

    [Fact]
    public void NoticesContainTheFullMitLicenseVerbatim()
    {
        var root = VisualCatalog.FindRepositoryRoot();
        var notices = ReadNormalized(Path.Combine(root, NoticesFileName));
        var license = ReadNormalized(Path.Combine(root, "LICENSE")).TrimEnd('\n');

        Assert.StartsWith("MIT License\n", license, StringComparison.Ordinal);
        Assert.Contains(license, notices, StringComparison.Ordinal);
    }

    [Fact]
    public void NoticesContainTheFullExo2OpenFontLicenseVerbatim()
    {
        var root = VisualCatalog.FindRepositoryRoot();
        var notices = ReadNormalized(Path.Combine(root, NoticesFileName));
        var ofl = ReadNormalized(Path.Combine(root, "src", "Launcher.App", "Assets", "Fonts", "OFL.txt")).TrimEnd('\n');

        Assert.Contains("SIL OPEN FONT LICENSE Version 1.1 - 26 February 2007", ofl, StringComparison.Ordinal);
        Assert.Contains("DISCLAIMER", ofl, StringComparison.Ordinal);
        Assert.Contains(ofl, notices, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildOutputCarriesTheRepositoryNoticesFile()
    {
        // Launcher.App copies the notices to its output and publish folders; the copy
        // flows into this test project's output through the project reference.
        var root = VisualCatalog.FindRepositoryRoot();
        var copied = Path.Combine(AppContext.BaseDirectory, NoticesFileName);

        Assert.True(File.Exists(copied), $"{NoticesFileName} was not copied to the build output.");
        Assert.Equal(File.ReadAllBytes(Path.Combine(root, NoticesFileName)), File.ReadAllBytes(copied));
    }

    [Fact]
    public void InstallerScriptIsPerUserAndPackagesOnlyThePublishOutput()
    {
        var script = ReadNormalized(Path.Combine(VisualCatalog.FindRepositoryRoot(), "packaging", "Cryostation.iss"));
        var sections = ParseSections(script);

        var setup = sections["Setup"];
        Assert.Contains("PrivilegesRequired=lowest", setup);
        Assert.Contains("DefaultDirName={autopf}\\{#AppName}", setup);
        Assert.Contains("AllowUNCPath=no", setup);
        Assert.Contains("SetupIconFile={#IconFile}", setup);
        Assert.DoesNotContain(setup, line => line.StartsWith("PrivilegesRequiredOverridesAllowed", StringComparison.OrdinalIgnoreCase));

        var files = sections["Files"];
        Assert.NotEmpty(files);
        Assert.All(files, line => Assert.StartsWith("Source: \"{#PublishDir}\\", line, StringComparison.Ordinal));
        Assert.All(files, line => Assert.Contains("Excludes: \"*.pdb", line, StringComparison.Ordinal));
        Assert.Contains("#define IconFile AddBackslash(SourcePath) + \"..\\src\\Launcher.App\\Assets\\Cryostation.ico\"", script, StringComparison.Ordinal);
        Assert.Contains("#if !FileExists(PublishDir + \"\\THIRD-PARTY-NOTICES.txt\")", script, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallerScriptNeverDeletesUserDataOrChangesTheSystem()
    {
        var script = ReadNormalized(Path.Combine(VisualCatalog.FindRepositoryRoot(), "packaging", "Cryostation.iss"));
        var sections = ParseSections(script);

        // Uninstall must keep %LOCALAPPDATA%\UniversalModLauncher (installations.db ownership
        // records) and every game folder; Inno Setup's own log removes only installed files.
        foreach (var forbidden in new[] { "UninstallDelete", "InstallDelete", "Registry", "UninstallRun", "Dirs", "INI" })
        {
            Assert.False(sections.ContainsKey(forbidden), $"The installer script must not contain a [{forbidden}] section.");
        }

        Assert.All(sections["Run"], line =>
        {
            Assert.StartsWith("Filename: \"{app}\\{#AppExeName}\"", line, StringComparison.Ordinal);
            Assert.Contains("skipifsilent", line, StringComparison.Ordinal);
        });
        Assert.DoesNotMatch(new Regex(@"(?im)^\s*[^;\r\n]*\b(ChangesEnvironment|ChangesAssociations)\s*=\s*yes"), script);
        Assert.DoesNotMatch(new Regex(@"(?i)\b(DownloadTemporaryFile|CreateDownloadPage|Exec|ShellExec)\s*\("), script);
    }

    [Fact]
    public void InstallerScriptRefusesToCompileWithoutThePublishManifest()
    {
        var script = ReadNormalized(Path.Combine(VisualCatalog.FindRepositoryRoot(), "packaging", "Cryostation.iss"));

        const string manifestDefine = "#define ManifestFile AddBackslash(SourcePath) + \"..\\artifacts\\publish\\Launcher.App.manifest.json\"";
        Assert.Contains(manifestDefine, script, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"(?m)^#if !FileExists\(ManifestFile\)\n\s*#error [^\n]*Publish-Cryostation\.ps1[^\n]*\n#endif$"), script);

        // Audit L4: PublishDir has no default (the canonical publish folder is unverified when the script
        // is compiled directly); Build-Setup.ps1 must pass its verified staging copy, and an empty value fails.
        Assert.DoesNotMatch(new Regex(@"(?m)^\s*#define\s+PublishDir\b"), script);
        Assert.Matches(new Regex(@"(?m)^#ifndef PublishDir\n\s*#error [^\n]*Build-Setup\.ps1[^\n]*\n#endif$"), script);
        Assert.Matches(new Regex(@"(?m)^#if PublishDir == """"\n\s*#error [^\n]*\n#endif$"), script);
        var undefined = script.IndexOf("#ifndef PublishDir", StringComparison.Ordinal);
        Assert.True(undefined >= 0 && undefined < script.IndexOf("PublishDir +", StringComparison.Ordinal), "PublishDir must be checked before it is used.");

        // The manifest stays in artifacts\publish, beside the canonical folder, never inside the packaged copy.
        Assert.DoesNotContain("PublishDir + \"\\Launcher.App.manifest.json\"", script, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallerScriptOffersNoFolderChoiceAndExcludesStrayLocalFiles()
    {
        var sections = ParseSections(ReadNormalized(Path.Combine(VisualCatalog.FindRepositoryRoot(), "packaging", "Cryostation.iss")));

        var setup = sections["Setup"];
        Assert.Contains("DisableDirPage=yes", setup);
        Assert.DoesNotContain(setup, line => line.StartsWith("UsePreviousAppDir", StringComparison.OrdinalIgnoreCase));

        Assert.All(sections["Files"], line =>
        {
            var excludes = Regex.Match(line, "Excludes: \"([^\"]*)\"").Groups[1].Value.Split(',');
            foreach (var pattern in new[] { "*.pdb", "*.log", "*.env", "*.user", "*.bak", "appsettings.Development.json" })
            {
                Assert.Contains(pattern, excludes);
            }
        });
    }

    [Fact]
    public void InstallerScriptRefusesToRunElevated()
    {
        var script = ReadNormalized(Path.Combine(VisualCatalog.FindRepositoryRoot(), "packaging", "Cryostation.iss"));
        var sections = ParseSections(script);

        // The post-install launch is skipped when setup is elevated ...
        Assert.All(sections["Run"], line => Assert.EndsWith("; Check: not IsAdmin", line, StringComparison.Ordinal));

        // ... and InitializeSetup aborts first, before any other check or prompt.
        var initialize = Regex.Match(script, @"(?s)\nfunction InitializeSetup\(\): Boolean;\nbegin\n(?<body>.*?)\nend;\n");
        Assert.True(initialize.Success, "InitializeSetup was not found.");
        var body = initialize.Groups["body"].Value;
        var guard = Regex.Match(body, @"(?s)^\s*Result := True;\s*(//[^\n]*\n\s*)*if IsAdmin\(\) and not IsAdminInstallMode\(\) then\s*begin(?<inner>.*?)\n\s*end;");
        Assert.True(guard.Success, "InitializeSetup must start with the elevation guard.");
        Assert.Contains("SuppressibleMsgBox(", guard.Groups["inner"].Value, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"Result := False;\s*Exit;\s*$"), guard.Groups["inner"].Value);
        Assert.True(guard.Index + guard.Length <= body.IndexOf("DotNet10RuntimePresent()", StringComparison.Ordinal),
            "The elevation guard must run before the .NET runtime check.");
    }

    [Fact]
    public void PublishScriptProbesWithFileAttributesAndWritesTheManifestOutsideThePublishFolder()
    {
        var script = ReadNormalized(Path.Combine(VisualCatalog.FindRepositoryRoot(), "tools", "packaging", "Publish-Cryostation.ps1"));

        Assert.Contains("[System.IO.File]::GetAttributes($component)", script, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"(?i)Test-Path\s+-LiteralPath\s+\$probe"), script);
        Assert.Contains("$manifestPath = $publishRoot + '.manifest.json'", script, StringComparison.Ordinal);

        // Probe immediately before the delete, immediately before dotnet publish, then the whole output.
        Assert.Contains("Assert-NoReparsePointOnPath $publishRoot\nif ([System.IO.Directory]::Exists($publishRoot)) {", script, StringComparison.Ordinal);
        Assert.Contains("Assert-NoReparsePointOnPath $publishRoot\n$project = ", script, StringComparison.Ordinal);
        var delete = script.IndexOf("[System.IO.Directory]::Delete($publishRoot, $true)", StringComparison.Ordinal);
        // dotnet runs through the verified, clean-environment helper, never a bare `dotnet` lookup.
        Assert.DoesNotContain("& dotnet publish", script, StringComparison.Ordinal);
        Assert.Contains("Assert-NoReparsePointOnPath $publishRoot\n$exitCode = Invoke-CleanDotnet @('publish', $project,", script, StringComparison.Ordinal);
        var publish = script.IndexOf("Invoke-CleanDotnet @('publish'", StringComparison.Ordinal);
        var below = script.IndexOf("\nAssert-NoReparsePointBelow $publishRoot", StringComparison.Ordinal);
        var write = script.IndexOf("[System.IO.File]::WriteAllText($manifestPath", StringComparison.Ordinal);
        Assert.True(delete > 0 && publish > delete && below > publish && write > below, "The publish script steps are out of order.");
    }

    [Theory]
    [InlineData(@"artifacts\publish", false)]
    [InlineData(@"artifacts\publish\Launcher.App", false)]
    [InlineData(@"artifacts\publish\Launcher.App", true)]
    [SupportedOSPlatform("windows")]
    public void PublishScriptRefusesAJunctionOnThePublishPath(string linkPath, bool targetExists)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The publish script and junctions are Windows-only.");

        // Runs a copy of the script in a scratch repository root, never the real artifacts folder.
        // The root is a private folder under %LOCALAPPDATA%, never the shared %TEMP%, where another
        // account could swap the script copy before powershell.exe runs it. Disposal removes the
        // junction itself and never follows it.
        using var scratch = new PrivateScratchDirectory();
        var root = scratch.Path;
        var link = Path.Combine(root, linkPath);

        var scriptCopy = Path.Combine(root, "tools", "packaging", "Publish-Cryostation.ps1");
        Directory.CreateDirectory(Path.GetDirectoryName(scriptCopy)!);
        File.Copy(Path.Combine(VisualCatalog.FindRepositoryRoot(), "tools", "packaging", "Publish-Cryostation.ps1"), scriptCopy);
        File.WriteAllText(Path.Combine(root, "UniversalModLauncher.sln"), string.Empty);

        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var target = Path.Combine(root, "elsewhere");
        Directory.CreateDirectory(target);
        var sentinel = Path.Combine(target, "keep.txt");
        File.WriteAllText(sentinel, "keep");
        Assert.True(CreateJunction(link, target), "mklink /J failed.");
        if (!targetExists)
        {
            Directory.Delete(target, recursive: true);
            Assert.False(Directory.Exists(target), "The junction target should be gone.");
            Assert.Throws<DirectoryNotFoundException>(() => Directory.GetFiles(link));
        }

        var (exitCode, output) = RunPowerShellScript(scriptCopy, root);

        Assert.NotEqual(0, exitCode);
        Assert.Contains($"Refusing to use {link} because it is a junction or symbolic link.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet publish failed", output, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(root, "artifacts", "publish", "Launcher.App.manifest.json")));
        Assert.True(new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint), "The junction itself must be left in place.");
        if (targetExists)
        {
            Assert.Equal("keep", File.ReadAllText(sentinel));
        }
    }

    private static bool CreateJunction(string link, string target)
    {
        // The full system path: a bare "cmd.exe" is searched for in the current folder first.
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/J", link, target })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        return process.WaitForExit(30_000) && process.ExitCode == 0;
    }

    private static (int ExitCode, string Output) RunPowerShellScript(string script, string workingDirectory)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var standardError = process.StandardError.ReadToEndAsync();
        var standardOutput = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(120_000), "The publish script did not finish.");
        // Windows PowerShell wraps long error lines at the console width; join them before matching.
        return (process.ExitCode, Regex.Replace(standardOutput + standardError.Result, @"\r?\n", string.Empty));
    }

    private static string ReadNormalized(string path) =>
        File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>Maps each [Section] name to its non-empty, non-comment lines.</summary>
    private static Dictionary<string, List<string>> ParseSections(string script)
    {
        var sections = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        List<string>? current = null;
        foreach (var raw in script.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']') && !line.Contains(' ', StringComparison.Ordinal))
            {
                current = [];
                sections[line[1..^1]] = current;
                continue;
            }

            current?.Add(line);
        }

        return sections;
    }
}
