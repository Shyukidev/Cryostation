using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Tests;

/// <summary>Records every log event as text, including the structured values.</summary>
internal sealed class RecordingLogger<T> : ILogger<T>
{
    private readonly ConcurrentQueue<string> _entries = new();

    public IReadOnlyList<string> Entries => [.. _entries];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var text = new StringBuilder().Append(logLevel).Append(": ").Append(formatter(state, exception));
        if (state is IEnumerable<KeyValuePair<string, object?>> values)
        {
            foreach (var (key, value) in values)
            {
                text.Append(" | ").Append(key).Append('=').Append(value);
            }
        }

        if (exception is not null)
        {
            text.Append(" | ").Append(exception);
        }

        _entries.Enqueue(text.ToString());
    }

    /// <summary>Fails if any event contains one of <paramref name="fragments"/>, ignoring case.</summary>
    public void AssertNoEntryContains(params string[] fragments)
    {
        foreach (var entry in Entries)
        {
            foreach (var fragment in fragments)
            {
                Assert.DoesNotContain(fragment, entry, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}

/// <summary>Records progress synchronously, unlike <see cref="Progress{T}"/>.</summary>
internal sealed class RecordingProgress<T> : IProgress<T>
{
    private readonly Lock _sync = new();
    private readonly List<T> _values = [];

    public IReadOnlyList<T> Values
    {
        get
        {
            lock (_sync)
            {
                return [.. _values];
            }
        }
    }

    public void Report(T value)
    {
        lock (_sync)
        {
            _values.Add(value);
        }
    }
}

internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private readonly Lock _sync = new();
    private DateTimeOffset _now = start;

    public DateTimeOffset Now
    {
        get
        {
            lock (_sync)
            {
                return _now;
            }
        }

        set
        {
            lock (_sync)
            {
                _now = value;
            }
        }
    }

    public override DateTimeOffset GetUtcNow() => Now;
}
