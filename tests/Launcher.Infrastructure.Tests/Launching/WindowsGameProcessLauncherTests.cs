using System.ComponentModel;
using System.Diagnostics;
using Launcher.Core.Launching;
using Launcher.Infrastructure.Launching;

namespace Launcher.Infrastructure.Tests.Launching;

public sealed class WindowsGameProcessLauncherTests : IDisposable
{
    /// <summary>Arguments that a shell or naive quoting would alter, split, or expand.</summary>
    public static readonly string[] HostileArguments =
    [
        "",
        "with space",
        "  leading and trailing  ",
        "\"quoted\"",
        "a\"b",
        "\"",
        "\\\"",
        "trailing\\",
        "trailing space \\",
        "two\\\\",
        "C:\\Path With Spaces\\",
        "back\\\\slashes\\\\in\\\\middle",
        "ünïcödé ✓ 日本語 😀",
        "&", "&&", "^", "^^", ">", ">>", "<", "|", "||",
        "%PATH%", "%%", "!PATH!",
        "$()", "$(whoami)", "${env:PATH}", "`whoami`",
        "& calc.exe", "a & b | c > d",
        "'single quoted'",
        "tab\tinside",
        "--option=value with spaces"
    ];

    private readonly ProbeGame _game = new();

    public void Dispose() => _game.Dispose();

    [Fact]
    public void TheStartInfoUsesNoShellAndPassesEachArgumentSeparately()
    {
        using var plan = new GameLaunchPlan(_game.ExecutablePath, _game.ExecutablePath, HostileArguments, _game.Root);
        var start = WindowsGameProcessLauncher.CreateStartInfo(plan);

        Assert.False(start.UseShellExecute);
        Assert.False(start.ErrorDialog);
        Assert.Equal(string.Empty, start.Verb);
        Assert.Equal(string.Empty, start.Arguments);
        Assert.Equal(_game.ExecutablePath, start.FileName);
        Assert.Equal(_game.Root, start.WorkingDirectory);
        Assert.Equal(HostileArguments, start.ArgumentList);
        Assert.False(start.RedirectStandardInput || start.RedirectStandardOutput || start.RedirectStandardError);
    }

    [Theory]
    [InlineData("DOORSTOP_ENABLED", true)]
    [InlineData("doorstop_target_assembly", true)]
    [InlineData("DOORSTOP_DISABLE", true)]
    [InlineData("DOTNET_STARTUP_HOOKS", true)]
    [InlineData("dotnet_startup_hooks", true)]
    [InlineData("COR_ENABLE_PROFILING", true)]
    [InlineData("COR_PROFILER", true)]
    [InlineData("COR_PROFILER_PATH_64", true)]
    [InlineData("CORECLR_ENABLE_PROFILING", true)]
    [InlineData("CORECLR_PROFILER_PATH", true)]
    [InlineData("MONO_ENV_OPTIONS", true)]
    [InlineData("MONO_PATH", true)]
    [InlineData("Mono_Config", true)]
    [InlineData("DOTNET_ADDITIONAL_DEPS", true)]
    [InlineData("dotnet_additional_deps", true)]
    [InlineData("DOTNET_SHARED_STORE", true)]
    [InlineData("DOTNET_ROOT", true)]
    [InlineData("DOTNET_ROOT(x86)", true)]
    [InlineData("DOTNET_ROOT_X64", true)]
    [InlineData("DOTNET_ROOT_X86", true)]
    [InlineData("dotnet_root_arm64", true)]
    [InlineData("PATH", false)]
    [InlineData("SystemRoot", false)]
    [InlineData("TEMP", false)]
    [InlineData("DOTNET_CLI_TELEMETRY_OPTOUT", false)]
    [InlineData("DOTNET_gcServer", false)]
    [InlineData("DOTNET_ADDITIONAL_DEPSX", false)]
    [InlineData("DOTNET_SHARED_STOREX", false)]
    [InlineData("UNITY_MIXED_CALLSTACK", false)]
    [InlineData("COR_ENABLE_PROFILINGX", false)]
    [InlineData("DOORSTOP", false)]
    [InlineData("MONOGAME_SETTING", false)]
    [InlineData("SteamAppId", false)]
    public void OnlyCodeInjectionVariablesAreRecognized(string name, bool injection) =>
        Assert.Equal(injection, WindowsGameProcessLauncher.IsInjectionVariable(name));

    [Fact]
    public void TheGameInheritsTheEnvironmentWithoutCodeInjectionVariables()
    {
        // Unique names, so tests running at the same time are not affected.
        var suffix = Guid.NewGuid().ToString("N");
        var injected = "DOORSTOP_CRYO_TEST_" + suffix;
        var profiler = "CORECLR_CRYO_TEST_" + suffix;
        var kept = "CRYO_TEST_KEEP_" + suffix;
        var runtimeRoot = "DOTNET_ROOT_CRYO_TEST_" + suffix;
        Environment.SetEnvironmentVariable(injected, "evil.dll");
        Environment.SetEnvironmentVariable(profiler, "1");
        Environment.SetEnvironmentVariable(kept, "value");
        Environment.SetEnvironmentVariable(runtimeRoot, @"C:\evil-runtime");
        try
        {
            using var plan = new GameLaunchPlan(_game.ExecutablePath, _game.ExecutablePath, [], _game.Root);
            var start = WindowsGameProcessLauncher.CreateStartInfo(plan);

            Assert.False(start.Environment.ContainsKey(injected));
            Assert.False(start.Environment.ContainsKey(profiler));
            Assert.False(start.Environment.ContainsKey(runtimeRoot));
            Assert.Equal("value", start.Environment[kept]);
            Assert.DoesNotContain(start.Environment.Keys, WindowsGameProcessLauncher.IsInjectionVariable);
            Assert.True(start.Environment.ContainsKey("PATH"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(injected, null);
            Environment.SetEnvironmentVariable(profiler, null);
            Environment.SetEnvironmentVariable(kept, null);
            Environment.SetEnvironmentVariable(runtimeRoot, null);
        }
    }

    [Fact]
    public void TheGameReceivesTheExactArgumentVectorAndWorkingDirectory()
    {
        using var plan = new GameLaunchPlan(_game.ExecutablePath, _game.ExecutablePath, HostileArguments, _game.Root);
        using var process = new WindowsGameProcessLauncher().Start(plan);

        var result = Assert.Single(_game.WaitForResults(1));
        Assert.Equal(HostileArguments, result.Arguments);
        Assert.Equal(_game.Root, result.WorkingDirectory.TrimEnd('\\'), ignoreCase: true);
        Assert.Equal(_game.ExecutablePath, result.ProcessPath, ignoreCase: true);
    }

    [Fact]
    public async Task NoArgumentsMeansAnEmptyArgumentVector()
    {
        using var plan = new GameLaunchPlan(_game.ExecutablePath, _game.ExecutablePath, [], _game.ExecutableDirectory);
        using var process = new WindowsGameProcessLauncher().Start(plan);

        Assert.Equal(0, await process.WaitForExitAsync(TestContext.Current.CancellationToken));
        Assert.Empty(Assert.Single(_game.WaitForResults(1)).Arguments);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(42, 0)]
    [InlineData(-1, 0)]
    [InlineData(-1073741819, 0)]
    [InlineData(7, 1500)]
    public async Task ImmediateAndDelayedExitCodesAreReported(int exitCode, int delayMilliseconds)
    {
        _game.Configure(exitCode, delayMilliseconds);
        using var plan = new GameLaunchPlan(_game.ExecutablePath, _game.ExecutablePath, [], _game.ExecutableDirectory);
        var watch = Stopwatch.StartNew();
        using var process = new WindowsGameProcessLauncher().Start(plan);

        Assert.Equal(exitCode, await process.WaitForExitAsync(TestContext.Current.CancellationToken));
        Assert.True(process.HasExited);
        Assert.True(watch.ElapsedMilliseconds >= delayMilliseconds);
    }

    [Fact]
    public async Task DisposingTheProcessOrCancellingTheWaitLeavesTheGameRunning()
    {
        _game.Configure(exitCode: 5, waitForRelease: true);
        using var plan = new GameLaunchPlan(_game.ExecutablePath, _game.ExecutablePath, [], _game.ExecutableDirectory);
        var launched = new WindowsGameProcessLauncher().Start(plan);
        var processId = Assert.Single(_game.WaitForResults(1)).ProcessId;
        using var observer = Process.GetProcessById(processId);

        using (var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => launched.WaitForExitAsync(cancellation.Token));
        }

        launched.Dispose();
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(observer.HasExited);

        _game.Release();
        await observer.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(5, observer.ExitCode);
    }

    [Fact]
    public void AFileThatIsNotAProgramIsReportedAsABadFormat()
    {
        var fake = Path.Combine(_game.ExecutableDirectory, "Not A Program.exe");
        File.WriteAllText(fake, "echo this is text, not a program");
        using var plan = new GameLaunchPlan(fake, fake, ["& echo injected"], _game.ExecutableDirectory);

        var exception = Assert.Throws<GameLaunchException>(() => new WindowsGameProcessLauncher().Start(plan));
        Assert.Equal(GameLaunchError.BadExecutableFormat, exception.Error);
    }

    [Fact]
    public void AMissingExecutableOrWorkingDirectoryIsReported()
    {
        var missing = Path.Combine(_game.ExecutableDirectory, "Missing.exe");
        using (var plan = new GameLaunchPlan(missing, missing, [], _game.ExecutableDirectory))
        {
            Assert.Equal(GameLaunchError.ExecutableNotFound, Assert.Throws<GameLaunchException>(() => new WindowsGameProcessLauncher().Start(plan)).Error);
        }

        using (var plan = new GameLaunchPlan(_game.ExecutablePath, _game.ExecutablePath, [], Path.Combine(_game.Root, "Missing")))
        {
            Assert.Equal(GameLaunchError.WorkingDirectoryNotFound, Assert.Throws<GameLaunchException>(() => new WindowsGameProcessLauncher().Start(plan)).Error);
        }

        Assert.Equal(0, _game.CountResults());
    }

    [Theory]
    [InlineData(740, GameLaunchError.ElevationRequired)]
    [InlineData(1260, GameLaunchError.BlockedByPolicy)]
    [InlineData(5, GameLaunchError.AccessDenied)]
    [InlineData(1450, GameLaunchError.StartFailed)]
    public void NativeStartErrorsAreMappedWithoutTheirMessages(int nativeError, GameLaunchError expected)
    {
        using var plan = new GameLaunchPlan(_game.ExecutablePath, _game.ExecutablePath, [], _game.Root);
        var launcher = new WindowsGameProcessLauncher(_ => throw new Win32Exception(nativeError, _game.ExecutablePath));

        var exception = Assert.Throws<GameLaunchException>(() => launcher.Start(plan));
        Assert.Equal(expected, exception.Error);
        Assert.DoesNotContain(_game.Root, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(exception.InnerException);
    }

    [Fact]
    public void AStartThatReturnsNoProcessIsAFailure()
    {
        using var plan = new GameLaunchPlan(_game.ExecutablePath, _game.ExecutablePath, [], _game.Root);
        var launcher = new WindowsGameProcessLauncher(_ => null);

        Assert.Equal(GameLaunchError.StartFailed, Assert.Throws<GameLaunchException>(() => launcher.Start(plan)).Error);
    }
}
