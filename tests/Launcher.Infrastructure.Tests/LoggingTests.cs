using System.Text;
using System.Text.Json;
using Launcher.Infrastructure.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Tests;

public sealed class LoggingTests
{
    [Fact]
    public void WritesStructuredJsonEventsThroughDependencyInjection()
    {
        using var directory = new TemporaryDirectory();
        using (var services = CreateServices(directory.Path))
        {
            var logger = services.GetRequiredService<ILogger<LoggingTests>>();
            logger.LogInformation("Navigation changed to {PageId}", "catalog");
            Assert.False(services.GetRequiredService<ILoggingStatus>().IsUnavailable);
        }

        var logFile = Assert.Single(Directory.GetFiles(directory.Path, "launcher-*.jsonl"));
        using var json = JsonDocument.Parse(File.ReadAllText(logFile).Trim());
        var root = json.RootElement;
        Assert.Equal("Information", root.GetProperty("Level").GetString());
        Assert.Equal("Navigation changed to {PageId}", root.GetProperty("MessageTemplate").GetString());
        Assert.Equal("catalog", root.GetProperty("Properties").GetProperty("PageId").GetString());
        Assert.True(root.TryGetProperty("Timestamp", out _));
    }

    [Fact]
    public void ReportsAnUnavailableDirectoryInsteadOfHidingTheFailure()
    {
        using var directory = new TemporaryDirectory();
        var existingFile = Path.Combine(directory.Path, "not-a-directory");
        File.WriteAllText(existingFile, "test");

        using var services = CreateServices(Path.Combine(existingFile, "logs"));

        Assert.True(services.GetRequiredService<ILoggingStatus>().IsUnavailable);
        services.GetRequiredService<ILogger<LoggingTests>>().LogInformation("Logging is unavailable");
    }

    [Fact]
    public void ReportsARealFileSinkFailureAfterInitialization()
    {
        using var directory = new TemporaryDirectory();
        var logs = Path.Combine(directory.Path, "logs");
        using var services = CreateServices(logs);
        var status = services.GetRequiredService<ILoggingStatus>();
        var logger = services.GetRequiredService<ILogger<LoggingTests>>();
        var notifications = 0;
        status.BecameUnavailable += (_, _) => notifications++;
        Assert.False(status.IsUnavailable);

        Directory.Move(logs, Path.Combine(directory.Path, "moved-logs"));
        File.WriteAllText(logs, "blocks the log directory");
        logger.LogInformation("A write to the log sink should fail");
        logger.LogInformation("Another failed write should not repeat the notification");

        Assert.True(status.IsUnavailable);
        Assert.Equal(1, notifications);
    }

    [Fact]
    public void SizeRollingRetainsSevenFilesAndRollsAfterTheThreshold()
    {
        using var directory = new TemporaryDirectory();
        using (var services = CreateServices(directory.Path))
        {
            var logger = services.GetRequiredService<ILogger<LoggingTests>>();
            var payload = new string('x', 600_000);
            for (var index = 0; index < 18; index++)
            {
                logger.LogInformation("Test payload {Payload}", payload);
            }

            Assert.False(services.GetRequiredService<ILoggingStatus>().IsUnavailable);
        }

        var files = Directory.GetFiles(directory.Path, "launcher-*.jsonl");
        Assert.Equal(7, files.Length);
        Assert.All(files, file =>
        {
            var lines = File.ReadAllLines(file);
            var lastEventBytes = Encoding.UTF8.GetByteCount(lines[^1]) + Encoding.UTF8.GetByteCount(Environment.NewLine);
            var length = new FileInfo(file).Length;
            Assert.True(length - lastEventBytes < 1_048_576);
            Assert.InRange(length, 1, 1_048_576 + lastEventBytes);
        });
    }

    [Fact]
    public void RejectsRelativeLogDirectories()
    {
        Assert.Throws<ArgumentException>(() => new LauncherLog("relative-logs"));
    }

    private static ServiceProvider CreateServices(string? path)
    {
        var services = new ServiceCollection();
        services.AddLauncherLogging(path);
        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
    }
}
