using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Launcher.Infrastructure.Diagnostics;

internal static class CrashReportDocument
{
    internal const int MaximumExceptions = 8;
    internal const int MaximumFrames = 16;
    internal const int MaximumBytes = 32_768;

    private static readonly IReadOnlyDictionary<Type, string> Categories = new Dictionary<Type, string>
    {
        [typeof(Exception)] = "Exception",
        [typeof(InvalidOperationException)] = "InvalidOperation",
        [typeof(ArgumentException)] = "Argument",
        [typeof(ArgumentNullException)] = "ArgumentNull",
        [typeof(ArgumentOutOfRangeException)] = "ArgumentOutOfRange",
        [typeof(IOException)] = "IO",
        [typeof(FileNotFoundException)] = "FileNotFound",
        [typeof(DirectoryNotFoundException)] = "DirectoryNotFound",
        [typeof(UnauthorizedAccessException)] = "AccessDenied",
        [typeof(NullReferenceException)] = "NullReference",
        [typeof(IndexOutOfRangeException)] = "IndexOutOfRange",
        [typeof(ObjectDisposedException)] = "ObjectDisposed",
        [typeof(NotSupportedException)] = "NotSupported",
        [typeof(TimeoutException)] = "Timeout",
        [typeof(OperationCanceledException)] = "OperationCanceled",
        [typeof(TaskCanceledException)] = "TaskCanceled",
        [typeof(AggregateException)] = "Aggregate",
        [typeof(OutOfMemoryException)] = "OutOfMemory",
        [typeof(TypeInitializationException)] = "TypeInitialization"
    };

    internal static byte[] Create(Exception? exception, CrashOrigin origin, Assembly application)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("schemaVersion", 1);
            json.WriteString("createdUtc", DateTimeOffset.UtcNow);
            json.WriteString("origin", origin.ToString());
            json.WriteString("applicationVersion", application.GetName().Version?.ToString());
            json.WriteString("applicationModuleId", application.ManifestModule.ModuleVersionId);
            json.WriteString("runtimeVersion", Environment.Version.ToString());
            json.WriteString("platform", OperatingSystem.IsWindows() ? "Windows" : "Other");
            json.WriteString("architecture", RuntimeInformation.ProcessArchitecture.ToString());
            json.WriteStartArray("exceptions");
            var pending = new Queue<(Exception Error, int Parent)>();
            if (exception is not null)
            {
                pending.Enqueue((exception, -1));
            }

            var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
            var count = 0;
            var truncated = false;
            while (pending.TryDequeue(out var item) && count < MaximumExceptions)
            {
                if (!seen.Add(item.Error))
                {
                    continue;
                }

                var index = count++;
                json.WriteStartObject();
                json.WriteNumber("parent", item.Parent);
                json.WriteString("category", Categories.GetValueOrDefault(item.Error.GetType(), "Other"));
                json.WriteNumber("hresult", item.Error.HResult);
                WriteFrames(json, item.Error);
                json.WriteEndObject();

                IEnumerable<Exception> children = item.Error is AggregateException aggregate
                    ? aggregate.InnerExceptions
                    : item.Error.InnerException is { } inner ? [inner] : Array.Empty<Exception>();
                foreach (var child in children)
                {
                    if (count + pending.Count >= MaximumExceptions)
                    {
                        truncated = true;
                        break;
                    }

                    pending.Enqueue((child, index));
                }
            }

            json.WriteEndArray();
            json.WriteBoolean("exceptionsTruncated", truncated || pending.Count > 0);
            json.WriteEndObject();
        }

        if (buffer.Length > MaximumBytes)
        {
            throw new InvalidDataException("The diagnostic report exceeds its size limit.");
        }

        return buffer.ToArray();
    }

    private static void WriteFrames(Utf8JsonWriter json, Exception exception)
    {
        // Numeric metadata identifies code without exposing paths, method names or custom exception text.
        var trace = new StackTrace(exception, fNeedFileInfo: false);
        json.WriteStartArray("frames");
        var unavailable = 0;
        for (var index = 0; index < Math.Min(trace.FrameCount, MaximumFrames); index++)
        {
            var frame = trace.GetFrame(index);
            var method = frame?.GetMethod();
            if (method is null || method.Module.Assembly.IsDynamic)
            {
                unavailable++;
                continue;
            }

            try
            {
                var token = method.MetadataToken;
                var moduleId = method.Module.ModuleVersionId;
                json.WriteStartObject();
                json.WriteString("moduleId", moduleId);
                json.WriteNumber("methodToken", token);
                json.WriteNumber("ilOffset", frame!.GetILOffset());
                json.WriteEndObject();
            }
            catch (Exception failure) when (failure is InvalidOperationException or NotSupportedException)
            {
                unavailable++;
            }
        }

        json.WriteEndArray();
        json.WriteNumber("unavailableFrames", unavailable);
        json.WriteBoolean("framesTruncated", trace.FrameCount > MaximumFrames);
    }
}
