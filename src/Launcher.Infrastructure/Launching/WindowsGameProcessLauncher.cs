using System.ComponentModel;
using System.Diagnostics;
using Launcher.Core.Launching;

namespace Launcher.Infrastructure.Launching;

/// <summary>
/// Starts a planned executable directly, without a shell. Each argument is passed through
/// <see cref="ProcessStartInfo.ArgumentList"/>, so nothing is parsed, expanded, or concatenated
/// into a command string by the launcher. No verb is used, so no elevation is requested. The game
/// inherits the launcher's environment without the variables that make a runtime load extra code
/// (<see cref="IsInjectionVariable"/>): a mod loader is configured only through its files in the game
/// folder (Doorstop on Windows reads <c>doorstop_config.ini</c> and its command-line switches).
/// </summary>
public sealed class WindowsGameProcessLauncher : IGameProcessLauncher
{
    private readonly Func<ProcessStartInfo, Process?> _start;

    public WindowsGameProcessLauncher()
        : this(Process.Start)
    {
    }

    internal WindowsGameProcessLauncher(Func<ProcessStartInfo, Process?> start)
    {
        _start = start;
    }

    public IGameProcess Start(GameLaunchPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        Process? process;
        try
        {
            process = _start(CreateStartInfo(plan));
        }
        catch (Win32Exception exception)
        {
            throw new GameLaunchException(GameLaunchErrors.FromNativeStartError(exception.NativeErrorCode));
        }

        return process is null
            ? throw new GameLaunchException(GameLaunchError.StartFailed)
            : new WindowsGameProcess(process);
    }

    internal static ProcessStartInfo CreateStartInfo(GameLaunchPlan plan)
    {
        var startInfo = new ProcessStartInfo(plan.ResolvedExecutablePath)
        {
            UseShellExecute = false,
            WorkingDirectory = plan.WorkingDirectory,
            ErrorDialog = false
        };
        foreach (var argument in plan.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        // Environment is filled from the launcher's own environment on first access.
        foreach (var name in startInfo.Environment.Keys.Where(IsInjectionVariable).ToArray())
        {
            startInfo.Environment.Remove(name);
        }

        return startInfo;
    }

    private static readonly string[] InjectionPrefixes =
    [
        "DOORSTOP_",
        "COR_PROFILER",
        "CORECLR_",
        "MONO_",
        // DOTNET_ROOT, DOTNET_ROOT(x86), DOTNET_ROOT_X64, DOTNET_ROOT_X86, DOTNET_ROOT_ARM64: which
        // .NET runtime a framework-dependent apphost loads. Unity games (Mono or IL2CPP) never read
        // them, and a self-contained .NET game ignores them; a framework-dependent .NET game falls
        // back to the registered machine-wide runtime, which is the one it was installed for.
        "DOTNET_ROOT"
    ];

    private static readonly string[] InjectionNames =
    [
        "DOTNET_STARTUP_HOOKS",
        // Extra deps.json files and a runtime package store: both add assemblies the .NET host loads.
        "DOTNET_ADDITIONAL_DEPS",
        "DOTNET_SHARED_STORE",
        "COR_ENABLE_PROFILING"
    ];

    /// <summary>
    /// True for a variable that can make the game's runtime load code the launcher did not check:
    /// Unity Doorstop overrides, .NET startup hooks, extra .NET dependency files and package stores,
    /// .NET runtime location overrides (<c>DOTNET_ROOT*</c>), .NET Framework and CoreCLR profilers,
    /// and Mono options (<c>MONO_ENV_OPTIONS</c>, <c>MONO_PATH</c> and the rest). Names compare
    /// without case, as Windows does. <c>UNITY_*</c> variables are kept: no documented one makes the
    /// Windows player load code (Mono and Doorstop are covered above), and some are legitimate
    /// diagnostics such as <c>UNITY_MIXED_CALLSTACK</c>.
    /// </summary>
    internal static bool IsInjectionVariable(string name) =>
        InjectionNames.Contains(name, StringComparer.OrdinalIgnoreCase)
        || InjectionPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Observes a started process. Disposing releases the handle and never terminates the process.</summary>
internal sealed class WindowsGameProcess(Process process) : IGameProcess
{
    public bool HasExited => process.HasExited;

    public async Task<int?> WaitForExitAsync(CancellationToken cancellationToken)
    {
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return process.ExitCode;
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    public void Dispose() => process.Dispose();
}
