namespace Launcher.Infrastructure.Http;

/// <summary>
/// The network policy for catalog and package transfers. <see cref="Default"/> holds the
/// v1 engineering values recorded in ADR 0005. Security review 2026-12-07 (sharp-edges L1): every value
/// is checked against an explicit range by <see cref="Validate"/>, which <see cref="SecureHttpClient"/>
/// calls, and the delay and jitter hooks that remove back-off are internal (tests only).
/// </summary>
public sealed record HttpTransferOptions
{
    /// <summary>The longest connect, header, inactivity, retry-delay and <c>Retry-After</c> value accepted.</summary>
    public static TimeSpan MaxStepTimeout { get; } = TimeSpan.FromMinutes(5);

    /// <summary>The longest <see cref="CatalogTotalTimeout"/> accepted.</summary>
    public static TimeSpan MaxCatalogTotalTimeout { get; } = TimeSpan.FromMinutes(30);

    public const int MaxAttemptsLimit = 10;
    public const int MaxRedirectsLimit = 10;
    public const int MaxRetryDelayCount = 10;

    /// <summary>The highest <see cref="MinTransferBytesPerSecond"/> accepted (1 GiB/s).</summary>
    public const long MaxMinTransferBytesPerSecond = 1024L * 1024 * 1024;

    public static HttpTransferOptions Default { get; } = new();

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan ResponseHeadersTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The longest wait for the next body bytes; the timer restarts after every read.</summary>
    public TimeSpan BodyInactivityTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The limit for one whole catalog load, including retries.</summary>
    public TimeSpan CatalogTotalTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The shortest overall deadline of one transfer attempt (headers, redirects and the whole body).
    /// The inactivity timeout alone would let a server drip one byte every few seconds for ever.
    /// </summary>
    public TimeSpan MinAttemptDeadline { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The slowest average rate an attempt may need: a larger transfer gets
    /// <c>size / MinTransferBytesPerSecond</c> when that is longer than <see cref="MinAttemptDeadline"/>.
    /// 16 KiB/s (about 0.13 Mbit/s; differential review 2026-12-07, L3): with the 10-minute minimum, a
    /// package of up to about 9.4 MiB always gets 10 minutes, a 1 GiB package about 18 hours, and the
    /// 7-day cap is reached only above about 9.2 GiB, far beyond the package limits.
    /// </summary>
    public long MinTransferBytesPerSecond { get; init; } = 16 * 1024;

    /// <summary>The longest deadline <see cref="AttemptDeadlineFor"/> returns, whatever the size.</summary>
    public static TimeSpan MaxAttemptDeadline { get; } = TimeSpan.FromDays(7);

    public int MaxRedirects { get; init; } = 5;

    public int MaxAttempts { get; init; } = 3;

    /// <summary>The base delay before the second, third, ... attempt; the last value repeats.</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

    /// <summary>The largest random extra delay, as a fraction of the base delay.</summary>
    public double RetryJitterFraction { get; init; } = 0.25;

    /// <summary>The longest server-requested <c>Retry-After</c> that is honored; a longer one fails the transfer.</summary>
    public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Waits between attempts. Internal: only tests replace it, so they do not sleep.</summary>
    internal Func<TimeSpan, CancellationToken, Task> DelayAsync { get; init; } =
        static (delay, cancellationToken) => Task.Delay(delay, cancellationToken);

    /// <summary>Returns a value in [0, 1) that scales the jitter. Internal: only tests replace it.</summary>
    internal Func<double> NextJitter { get; init; } = static () => Random.Shared.NextDouble();

    /// <summary>
    /// Checks every value against its range and throws <see cref="ArgumentOutOfRangeException"/> for the
    /// first one outside it: the connect, header and inactivity timeouts, the retry delays and the largest
    /// honoured <c>Retry-After</c> are from zero (exclusive for timeouts) to <see cref="MaxStepTimeout"/>;
    /// the catalog total is positive and at most <see cref="MaxCatalogTotalTimeout"/>; the minimum attempt
    /// deadline is positive and at most <see cref="MaxAttemptDeadline"/>; the transfer rate is from 1 byte to
    /// <see cref="MaxMinTransferBytesPerSecond"/> per second; attempts 1 to <see cref="MaxAttemptsLimit"/>,
    /// redirects 0 to <see cref="MaxRedirectsLimit"/>, at most <see cref="MaxRetryDelayCount"/> retry delays,
    /// a jitter fraction from 0 to 1, and both hooks present.
    /// </summary>
    public void Validate()
    {
        Positive(ConnectTimeout, MaxStepTimeout, nameof(ConnectTimeout));
        Positive(ResponseHeadersTimeout, MaxStepTimeout, nameof(ResponseHeadersTimeout));
        Positive(BodyInactivityTimeout, MaxStepTimeout, nameof(BodyInactivityTimeout));
        Positive(CatalogTotalTimeout, MaxCatalogTotalTimeout, nameof(CatalogTotalTimeout));

        // A zero or negative attempt deadline would cancel every transfer at once, and one above the
        // cap would let a single slow attempt run longer than AttemptDeadlineFor ever allows.
        Positive(MinAttemptDeadline, MaxAttemptDeadline, nameof(MinAttemptDeadline));
        if (MinTransferBytesPerSecond is < 1 or > MaxMinTransferBytesPerSecond)
        {
            throw new ArgumentOutOfRangeException(nameof(MinTransferBytesPerSecond), "The minimum transfer rate is out of range.");
        }

        if (MaxAttempts is < 1 or > MaxAttemptsLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxAttempts), "The number of attempts is out of range.");
        }

        if (MaxRedirects is < 0 or > MaxRedirectsLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxRedirects), "The number of redirects is out of range.");
        }

        if (RetryDelays is null || RetryDelays.Count > MaxRetryDelayCount)
        {
            throw new ArgumentOutOfRangeException(nameof(RetryDelays), "The retry delays are missing or too many.");
        }

        foreach (var delay in RetryDelays)
        {
            NotNegative(delay, MaxStepTimeout, nameof(RetryDelays));
        }

        NotNegative(MaxRetryAfter, MaxStepTimeout, nameof(MaxRetryAfter));
        if (double.IsNaN(RetryJitterFraction) || RetryJitterFraction is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(RetryJitterFraction), "The jitter fraction must be from 0 to 1.");
        }

        if (DelayAsync is null || NextJitter is null)
        {
            throw new ArgumentOutOfRangeException(nameof(DelayAsync), "The delay and jitter functions are required.");
        }

        static void Positive(TimeSpan value, TimeSpan max, string name)
        {
            if (value <= TimeSpan.Zero || value > max)
            {
                throw new ArgumentOutOfRangeException(name, "The time limit must be positive and within its maximum.");
            }
        }

        static void NotNegative(TimeSpan value, TimeSpan max, string name)
        {
            if (value < TimeSpan.Zero || value > max)
            {
                throw new ArgumentOutOfRangeException(name, "The delay must not be negative and must be within its maximum.");
            }
        }
    }

    /// <summary>
    /// The overall deadline of one attempt that may transfer up to <paramref name="maxBytes"/>:
    /// max(<see cref="MinAttemptDeadline"/>, <paramref name="maxBytes"/> / <see cref="MinTransferBytesPerSecond"/>).
    /// </summary>
    public TimeSpan AttemptDeadlineFor(long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MinTransferBytesPerSecond, nameof(MinTransferBytesPerSecond));
        // Capped well below the longest timer a CancellationTokenSource accepts (about 49 days).
        var seconds = Math.Min(Math.Ceiling((double)maxBytes / MinTransferBytesPerSecond), MaxAttemptDeadline.TotalSeconds);
        var bySize = TimeSpan.FromSeconds(seconds);
        return bySize > MinAttemptDeadline ? bySize : MinAttemptDeadline;
    }
}
