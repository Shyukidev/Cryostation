using System.Text.Json;

namespace Launcher.TestProbe;

/// <summary>
/// A harmless stand-in for a game, used only by the launching tests. It records the exact
/// arguments, working directory, and image path it received in <c>probe-results\&lt;pid&gt;.json</c>
/// next to itself, optionally waits, and exits with a configured code. It reads its options from
/// <c>probe-control.json</c> next to itself, never from its arguments, so that every argument
/// can be recorded verbatim. It has no window and never runs longer than two minutes.
/// </summary>
public static class Program
{
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(2);

    public static int Main(string[] args)
    {
        var started = DateTime.UtcNow;
        var directory = AppContext.BaseDirectory;
        var options = ReadOptions(Path.Combine(directory, "probe-control.json"));
        WriteResult(Path.Combine(directory, "probe-results"), args);

        if (options.DelayMilliseconds > 0)
        {
            Thread.Sleep(TimeSpan.FromMilliseconds(Math.Min(options.DelayMilliseconds, MaxLifetime.TotalMilliseconds)));
        }

        if (options.ReleaseFile is not null)
        {
            var releasePath = Path.Combine(directory, options.ReleaseFile);
            while (!File.Exists(releasePath) && DateTime.UtcNow - started < MaxLifetime)
            {
                Thread.Sleep(25);
            }
        }

        return options.ExitCode;
    }

    private static (int ExitCode, int DelayMilliseconds, string? ReleaseFile) ReadOptions(string path)
    {
        if (!File.Exists(path))
        {
            return (0, 0, null);
        }

        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        var exitCode = root.TryGetProperty("exitCode", out var code) ? code.GetInt32() : 0;
        var delay = root.TryGetProperty("delayMs", out var delayValue) ? delayValue.GetInt32() : 0;
        var release = root.TryGetProperty("releaseFile", out var releaseValue) ? Path.GetFileName(releaseValue.GetString()) : null;
        return (exitCode, delay, string.IsNullOrEmpty(release) ? null : release);
    }

    private static void WriteResult(string resultsDirectory, string[] args)
    {
        Directory.CreateDirectory(resultsDirectory);
        var processId = Environment.ProcessId;
        var temporaryPath = Path.Combine(resultsDirectory, $"{processId}.tmp");
        using (var stream = File.Create(temporaryPath))
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("pid", processId);
            writer.WriteString("cwd", Environment.CurrentDirectory);
            writer.WriteString("processPath", Environment.ProcessPath);
            writer.WriteStartArray("args");
            foreach (var argument in args)
            {
                writer.WriteStringValue(argument);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        File.Move(temporaryPath, Path.Combine(resultsDirectory, $"{processId}.json"));
    }
}
