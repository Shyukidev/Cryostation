using Launcher.Core.Installations;

namespace Launcher.Installers;

public enum InstallationCheckpointKind
{
    /// <summary>All files are staged in the workspace; the target is unchanged.</summary>
    Staged,

    /// <summary>An operation's intent is journaled; the target change has not been made.</summary>
    OperationStarted,

    /// <summary>A temporary directory exists, but its identity is not yet journaled.</summary>
    DirectoryStagedBeforeIdentity,

    /// <summary>A created directory is moved into the target and closed, but not yet reopened and verified.</summary>
    DirectoryMovedBeforeReopen,

    /// <summary>An operation's target change is made but not yet journaled as done.</summary>
    OperationApplied,

    /// <summary>An operation is journaled as done.</summary>
    OperationRecorded,

    /// <summary>Every operation is applied; ownership is not yet committed.</summary>
    BeforeCommit,

    /// <summary>Ownership is committed; workspace cleanup has not run.</summary>
    Committed,

    /// <summary>The transaction is complete.</summary>
    Completed,

    /// <summary>An operation's undo is made but not yet journaled.</summary>
    UndoApplied
}

public readonly record struct InstallationCheckpoint(
    InstallationCheckpointKind Kind,
    long TransactionId,
    int Sequence = -1,
    InstallationOperationKind? OperationKind = null);

/// <summary>
/// Observes transaction boundaries for fault-injection and crash tests. An exception thrown
/// by the observer is treated as a failure at that point.
/// </summary>
public interface IInstallationCheckpointObserver
{
    void OnCheckpoint(InstallationCheckpoint checkpoint);
}
