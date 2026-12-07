using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Launcher.Infrastructure.Diagnostics;

namespace Launcher.Infrastructure.Tests;

public sealed class CrashReportTests
{
    [Fact]
    public void ReportContainsOnlyAllowlistedMetadataAndNeverExceptionText()
    {
        using var directory = new TemporaryDirectory();
        var writer = CreateWriter(directory.Path);
        var exception = CapturePrivateException();
        exception.Data["token"] = new HostileValue();
        exception.Source = "PRIVATE-CANARY";
        exception.HelpLink = "https://private.test/secret";

        Assert.Equal(CrashReportResult.Saved, writer.Write(exception, CrashOrigin.MainLoop));

        var file = Assert.Single(Directory.GetFiles(directory.Path));
        Assert.EndsWith(".json", file, StringComparison.Ordinal);
        var text = File.ReadAllText(file);
        Assert.DoesNotContain("PRIVATE", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private.test", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Users", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Hostile", text, StringComparison.Ordinal);
        Assert.DoesNotContain("CapturePrivate", text, StringComparison.Ordinal);
        Assert.InRange(new FileInfo(file).Length, 1, CrashReportDocument.MaximumBytes);
        using var report = JsonDocument.Parse(text);
        Assert.Equal(
            ["schemaVersion", "createdUtc", "origin", "applicationVersion", "applicationModuleId",
                "runtimeVersion", "platform", "architecture", "exceptions", "exceptionsTruncated"],
            report.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.Equal(1, report.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("MainLoop", report.RootElement.GetProperty("origin").GetString());
        Assert.InRange(report.RootElement.GetProperty("createdUtc").GetDateTimeOffset(),
            DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Equal(typeof(CrashReportTests).Assembly.ManifestModule.ModuleVersionId,
            report.RootElement.GetProperty("applicationModuleId").GetGuid());
        var error = Assert.Single(report.RootElement.GetProperty("exceptions").EnumerateArray());
        Assert.Equal("Other", error.GetProperty("category").GetString());
        Assert.Equal(exception.HResult, error.GetProperty("hresult").GetInt32());
        Assert.Equal(["parent", "category", "hresult", "frames", "unavailableFrames", "framesTruncated"],
            error.EnumerateObject().Select(property => property.Name));
        Assert.NotEmpty(error.GetProperty("frames").EnumerateArray());
        Assert.All(error.GetProperty("frames").EnumerateArray(), frame =>
        {
            Assert.Equal(["moduleId", "methodToken", "ilOffset"], frame.EnumerateObject().Select(property => property.Name));
            Assert.NotEqual(Guid.Empty, frame.GetProperty("moduleId").GetGuid());
            Assert.True(frame.GetProperty("methodToken").GetInt32() > 0);
        });
        Assert.False(writer.IsUnavailable);
    }

    [Fact]
    public void BoundsAggregateChildrenDeepInnerChainsAndFrameCounts()
    {
        var exceptions = Enumerable.Range(0, 1000).Select(_ => CapturePrivateException()).ToArray();
        var bytes = CrashReportDocument.Create(new AggregateException(exceptions), CrashOrigin.UnobservedTask, typeof(CrashReportTests).Assembly);
        Assert.InRange(bytes.Length, 1, CrashReportDocument.MaximumBytes);
        using var report = JsonDocument.Parse(bytes);
        var errors = report.RootElement.GetProperty("exceptions");
        Assert.Equal(CrashReportDocument.MaximumExceptions, errors.GetArrayLength());
        Assert.True(report.RootElement.GetProperty("exceptionsTruncated").GetBoolean());
        Assert.Equal("Aggregate", errors[0].GetProperty("category").GetString());
        Assert.Equal(-1, errors[0].GetProperty("parent").GetInt32());
        Assert.All(errors.EnumerateArray().Skip(1), error => Assert.Equal(0, error.GetProperty("parent").GetInt32()));

        Exception chain = CaptureDeepException(40);
        for (var index = 0; index < 100; index++)
        {
            chain = new Exception("PRIVATE-CANARY", chain);
        }

        using var deep = JsonDocument.Parse(CrashReportDocument.Create(chain, CrashOrigin.MainLoop, typeof(CrashReportTests).Assembly));
        Assert.Equal(8, deep.RootElement.GetProperty("exceptions").GetArrayLength());
        Assert.True(deep.RootElement.GetProperty("exceptionsTruncated").GetBoolean());
        using var frames = JsonDocument.Parse(CrashReportDocument.Create(CaptureDeepException(40), CrashOrigin.MainLoop, typeof(CrashReportTests).Assembly));
        var first = frames.RootElement.GetProperty("exceptions")[0];
        Assert.Equal(16, first.GetProperty("frames").GetArrayLength());
        Assert.True(first.GetProperty("framesTruncated").GetBoolean());
    }

    [Fact]
    public void AcceptsAnUnknownNonExceptionFailureWithoutStringifyingIt()
    {
        using var json = JsonDocument.Parse(CrashReportDocument.Create(null, CrashOrigin.BackgroundThread, typeof(CrashReportTests).Assembly));
        Assert.Empty(json.RootElement.GetProperty("exceptions").EnumerateArray());
        Assert.False(json.RootElement.GetProperty("exceptionsTruncated").GetBoolean());
    }

    [Fact]
    public void ExactFrameworkTypesHaveFixedCategoriesButDerivedTypesDoNot()
    {
        using var report = JsonDocument.Parse(CrashReportDocument.Create(
            new ArgumentException("PRIVATE-CANARY", "private-parameter"), CrashOrigin.MainLoop, typeof(CrashReportTests).Assembly));
        Assert.Equal("Argument", report.RootElement.GetProperty("exceptions")[0].GetProperty("category").GetString());
        Assert.DoesNotContain("PRIVATE", Encoding.UTF8.GetString(CrashReportDocument.Create(
            new PRIVATE_CANARY_Exception(), CrashOrigin.MainLoop, typeof(CrashReportTests).Assembly)), StringComparison.Ordinal);
    }

    [Fact]
    public void RefusesTheTwentyFirstFileWithoutDeletingOrOverwritingAnything()
    {
        using var directory = new TemporaryDirectory();
        var writer = CreateWriter(directory.Path);
        for (var index = 0; index < FileCrashReportWriter.MaximumReports; index++)
        {
            Assert.Equal(CrashReportResult.Saved, writer.Write(new Exception(), CrashOrigin.MainLoop));
        }

        var original = Directory.GetFiles(directory.Path).ToDictionary(path => path, File.ReadAllText);
        Assert.Equal(CrashReportResult.StorageFull, writer.Write(new Exception(), CrashOrigin.MainLoop));
        Assert.True(writer.IsUnavailable);
        Assert.Equal(20, Directory.GetFiles(directory.Path).Length);
        Assert.All(original, entry => Assert.Equal(entry.Value, File.ReadAllText(entry.Key)));
        Assert.True(CreateWriter(directory.Path).IsUnavailable);
    }

    [Fact]
    public void CountsForeignAndIncompleteFilesButNeverRemovesThem()
    {
        using var directory = new TemporaryDirectory();
        for (var index = 0; index < 20; index++)
        {
            File.WriteAllText(Path.Combine(directory.Path, $"unrelated-{index}.tmp"), "preserve");
        }

        var writer = CreateWriter(directory.Path);
        Assert.True(writer.IsUnavailable);
        Assert.Equal(CrashReportResult.StorageFull, writer.Write(new Exception(), CrashOrigin.MainLoop));
        Assert.All(Directory.GetFiles(directory.Path), file => Assert.Equal("preserve", File.ReadAllText(file)));
    }

    [Fact]
    public async Task ConcurrentReportsAreUniqueCompleteAndBounded()
    {
        using var directory = new TemporaryDirectory();
        var writer = CreateWriter(directory.Path);
        var results = await Task.WhenAll(Enumerable.Range(0, 100)
            .Select(_ => Task.Run(() => writer.Write(new Exception(), CrashOrigin.UnobservedTask))));
        Assert.Equal(20, results.Count(result => result == CrashReportResult.Saved));
        Assert.Equal(80, results.Count(result => result == CrashReportResult.StorageFull));
        Assert.Equal(20, Directory.GetFiles(directory.Path).Length);
        Assert.All(Directory.GetFiles(directory.Path), file =>
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(file));
            Assert.Equal(1, json.RootElement.GetProperty("schemaVersion").GetInt32());
        });
    }

    [Fact]
    public void StorageFailureIsVisibleOnceAndNeverDeletesAConflictingFile()
    {
        using var directory = new TemporaryDirectory();
        var reports = Path.Combine(directory.Path, "crashes");
        var writer = CreateWriter(reports);
        var notifications = 0;
        writer.BecameUnavailable += (_, _) => notifications++;
        Directory.Delete(reports);
        File.WriteAllText(reports, "preserve");
        Assert.Equal(CrashReportResult.Unavailable, writer.Write(new Exception(), CrashOrigin.MainLoop));
        Assert.Equal(CrashReportResult.Unavailable, writer.Write(new Exception(), CrashOrigin.MainLoop));
        Assert.True(writer.IsUnavailable);
        Assert.Equal(1, notifications);
        Assert.Equal("preserve", File.ReadAllText(reports));
    }

    [Fact]
    public void MissingStoreAndExistingWriterLeaseFailExplicitly()
    {
        var missing = CreateWriter(null);
        Assert.True(missing.IsUnavailable);
        Assert.Equal(CrashReportResult.Unavailable, missing.Write(new Exception(), CrashOrigin.MainLoop));
        using var directory = new TemporaryDirectory();
        var writer = CreateWriter(directory.Path);
        var leasePath = Path.Combine(directory.Path, ".writer.lock");
        File.WriteAllText(leasePath, "unrelated");
        Assert.Equal(CrashReportResult.Unavailable, writer.Write(new Exception(), CrashOrigin.MainLoop));
        Assert.Equal("unrelated", File.ReadAllText(leasePath));
        Assert.Single(Directory.GetFiles(directory.Path));
    }

    [Fact]
    public void FailingStatusSubscriberCannotPreventTheFailedSaveResult()
    {
        using var directory = new TemporaryDirectory();
        var writer = CreateWriter(directory.Path);
        writer.BecameUnavailable += (_, _) => throw new InvalidOperationException("PRIVATE-CANARY");
        File.WriteAllText(Path.Combine(directory.Path, ".writer.lock"), "preserve");
        Assert.Equal(CrashReportResult.Unavailable, writer.Write(new Exception(), CrashOrigin.MainLoop));
        Assert.True(writer.IsUnavailable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsLinkedDirectoryOrAncestorBeforeCreatingFiles(bool ancestor)
    {
        using var directory = new TemporaryDirectory();
        var outside = Path.Combine(directory.Path, "outside");
        Directory.CreateDirectory(outside);
        var linked = Path.Combine(directory.Path, "linked");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(linked, outside));
        var writer = CreateWriter(ancestor ? Path.Combine(linked, "crashes") : linked);
        Assert.True(writer.IsUnavailable);
        Assert.Equal(CrashReportResult.Unavailable, writer.Write(new Exception(), CrashOrigin.MainLoop));
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [Theory]
    [InlineData("relative")]
    [InlineData(@"\\server\share\reports")]
    [InlineData(@"\\?\C:\reports")]
    public void RejectsNonLocalOrRelativeDirectories(string directory) =>
        Assert.Throws<ArgumentException>(() => CreateWriter(directory));

    [Fact]
    public void RejectsUnknownOriginRatherThanWritingArbitraryText()
    {
        using var directory = new TemporaryDirectory();
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateWriter(directory.Path).Write(new Exception(), (CrashOrigin)100));
        Assert.Empty(Directory.GetFiles(directory.Path));
    }

    [Fact]
    public void LocalDrivePolicyRejectsNetworkUnknownAndUnavailableStorage()
    {
        Assert.All(Enum.GetValues<DriveType>(), type => Assert.Equal(
            type is DriveType.Fixed or DriveType.Removable or DriveType.Ram,
            FileCrashReportWriter.IsLocalWritableDrive(type)));
        Assert.False(FileCrashReportWriter.IsLocalWritableDrive((DriveType)100));
    }

    private static FileCrashReportWriter CreateWriter(string? path) => new(path, typeof(CrashReportTests).Assembly);

    private static Exception CapturePrivateException()
    {
        try
        {
            throw new PRIVATE_CANARY_Exception();
        }
        catch (PRIVATE_CANARY_Exception exception)
        {
            return exception;
        }
    }

    private static Exception CaptureDeepException(int depth)
    {
        try
        {
            ThrowDeep(depth);
            throw new InvalidOperationException("The recursive test must throw.");
        }
        catch (IOException exception)
        {
            return exception;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowDeep(int depth)
    {
        if (depth == 0)
        {
            throw new IOException("PRIVATE-CANARY");
        }

        ThrowDeep(depth - 1);
        GC.KeepAlive(depth);
    }

    private sealed class PRIVATE_CANARY_Exception : Exception
    {
        public override string Message => throw new InvalidOperationException("Never access exception messages.");
        public override string StackTrace => throw new InvalidOperationException("Never access raw stack traces.");
        public override string ToString() => throw new InvalidOperationException("Never stringify exceptions.");
    }

    private sealed class HostileValue
    {
        public override string ToString() => throw new InvalidOperationException("Never stringify exception data.");
    }
}
