using System.Buffers;
using System.Globalization;
using System.Text;
using Launcher.Core.Catalog;
using Launcher.Core.Profiles;

namespace Launcher.Core.Installations;

/// <summary>
/// The durable note a repair keeps while it runs (UML-F5a; since ADR 0013 phase 2 written before
/// the repair's one batch transaction). It is removed after the final verification, so a note that
/// is still there at the next start, and that no running repair holds, means the launcher ended
/// while the repair ran. It
/// names the mod and the release only: never a folder, a path or a user name, and it grants
/// nothing. What is installed is always read from the ownership records.
/// </summary>
/// <param name="ModName">The catalog's display name when the repair started, or null; display only.</param>
/// <param name="StartedUtc">Whole seconds, UTC.</param>
public sealed record RepairRecord(
    string GameId,
    string ModId,
    string Version,
    string PackageSha256,
    string? ModName,
    DateTimeOffset StartedUtc)
{
    /// <summary>
    /// True for the note of a repair that runs as one batch transaction (ADR 0013, owner decision
    /// O6; note format 2). An interruption then leaves no half-done repair: the journal is rolled
    /// back or finished by the next change, or by "Recover now". False for a note written by the
    /// earlier two-step repair (format 1), whose interruption may have left the mod uninstalled.
    /// </summary>
    public bool IsOneTransaction { get; init; }
}

/// <summary>A repair note found for a game that no running repair holds.</summary>
/// <param name="Key">The note's own name in the launcher data folder; it identifies the note for "Dismiss".</param>
/// <param name="Record">The note, or null when it could not be read or failed its checks.</param>
/// <param name="IsUnexpectedEntry">
/// True when a folder, a link or a file with a second hard link is under a note's name: something
/// that is not a note the launcher wrote. It cannot be removed by "Dismiss".
/// </param>
public sealed record InterruptedRepair(string Key, RepairRecord? Record, bool IsUnexpectedEntry = false)
{
    public bool IsDamaged => Record is null;
}

/// <param name="IsAvailable">False when the notes could not be looked for (the folder is refused or unreadable).</param>
public sealed record InterruptedRepairScan(bool IsAvailable, IReadOnlyList<InterruptedRepair> Repairs)
{
    public static InterruptedRepairScan None { get; } = new(true, []);

    public static InterruptedRepairScan Unavailable { get; } = new(false, []);
}

/// <summary>Keeps the note of one running repair until the repair has reported back.</summary>
public interface IRepairRecordScope : IDisposable
{
    /// <summary>
    /// Removes the note: the repair has finished, whatever its outcome. Throws when it cannot be
    /// removed; disposing the scope without completing it leaves the note behind, exactly as the
    /// end of the launcher process would.
    /// </summary>
    void Complete();
}

/// <summary>
/// Durable repair notes in the launcher's own data folder, never in a game folder. Every note is
/// checked when it is read; a note that fails its checks is reported as damaged, never trusted.
/// </summary>
public interface IRepairRecordStore
{
    /// <summary>
    /// Writes the note durably and holds it until the scope ends. Returns null when another
    /// launcher window holds a note for the same mod of the same game (a repair runs there).
    /// Throws when the note cannot be written; the caller then changes nothing.
    /// </summary>
    IRepairRecordScope? Begin(RepairRecord record);

    /// <summary>The notes of this game that no running repair holds. Never throws.</summary>
    InterruptedRepairScan FindInterrupted(string gameId);

    /// <summary>
    /// True while another launcher window holds a note of this game, that is, repairs one of its
    /// mods. Read-only and cheap: it never creates the folder or a note, and holds nothing. A folder
    /// that cannot be checked counts as running (fail closed). Never throws.
    /// </summary>
    bool IsRunningElsewhere(string gameId);

    /// <summary>
    /// Removes a note that was shown, only while it is still the note that was shown and no
    /// repair holds it. Changes no game file. Never throws.
    /// </summary>
    bool Dismiss(string gameId, InterruptedRepair shown);
}

/// <summary>The checks a repair note must pass when it is written and when it is read.</summary>
public static class RepairRecordRules
{
    public const int MaxModNameLength = 128;
    public const string TimeFormat = "yyyy-MM-ddTHH:mm:ssZ";

    public static bool IsValid(RepairRecord? record) =>
        record is not null
        && StableId.IsValid(record.GameId)
        && StableId.IsValid(record.ModId)
        && SemanticVersion.TryParse(record.Version, out var version)
        && string.Equals(version.ToString(), record.Version, StringComparison.Ordinal)
        && IsSha256(record.PackageSha256)
        && (record.ModName is null || IsValidModName(record.ModName))
        && record.StartedUtc.Offset == TimeSpan.Zero
        && record.StartedUtc.Ticks % TimeSpan.TicksPerSecond == 0;

    /// <summary>
    /// A display name that can be shown as it is: 1 to <see cref="MaxModNameLength"/> UTF-16 code
    /// units, no unpaired surrogate, and no leading or trailing white space. Every code point,
    /// including those above U+FFFF, is checked by its own category: no control, format (which
    /// includes direction overrides and tags), line or paragraph separator, private-use, surrogate
    /// or unassigned code point, and no default-ignorable (invisible) code point such as a Hangul
    /// filler or a variation selector (<see cref="ProfileRules.IsDefaultIgnorable"/>).
    /// </summary>
    public static bool IsValidModName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxModNameLength
            || char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[^1]))
        {
            return false;
        }

        var remaining = name.AsSpan();
        while (!remaining.IsEmpty)
        {
            // An unpaired surrogate is InvalidData here; it is never replaced by U+FFFD and accepted.
            if (Rune.DecodeFromUtf16(remaining, out var rune, out var consumed) != OperationStatus.Done)
            {
                return false;
            }

            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse
                    or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned
                || ProfileRules.IsDefaultIgnorable(rune.Value))
            {
                return false;
            }

            remaining = remaining[consumed..];
        }

        return true;
    }

    /// <summary>
    /// The note for a repair that starts now; a name that cannot be shown as it is is left out.
    /// The repair service writes every note as a one-transaction note (format 2).
    /// </summary>
    public static RepairRecord Create(
        string gameId,
        string modId,
        string version,
        string packageSha256,
        string? modName,
        DateTimeOffset now,
        bool oneTransaction = true)
    {
        var utc = now.ToUniversalTime();
        return new RepairRecord(
            gameId,
            modId,
            version,
            packageSha256,
            IsValidModName(modName) ? modName : null,
            new DateTimeOffset(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerSecond), TimeSpan.Zero))
        {
            IsOneTransaction = oneTransaction
        };
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}
