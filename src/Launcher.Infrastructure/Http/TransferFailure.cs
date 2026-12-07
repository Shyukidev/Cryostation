namespace Launcher.Infrastructure.Http;

/// <summary>Why a transfer failed. Content checks (hash, format) are made by the caller.</summary>
public enum TransferFailure
{
    None,
    Network,
    Timeout,
    HttpStatus,
    RateLimited,
    RedirectRejected,
    TooLarge,
    SizeMismatch
}

/// <summary>Ends one transfer attempt with a classified failure.</summary>
internal sealed class TransferException(TransferFailure failure, bool transient) : Exception
{
    public TransferFailure Failure { get; } = failure;

    public bool Transient { get; } = transient;
}
