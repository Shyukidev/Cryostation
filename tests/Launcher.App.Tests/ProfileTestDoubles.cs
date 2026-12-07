using System.Collections.Concurrent;
using Launcher.Core.Catalog;
using Launcher.Core.Installations;
using Launcher.Core.Profiles;
using Microsoft.Extensions.Logging;

namespace Launcher.App.Tests;

/// <summary>An in-memory profile service: profiles, the current mods and an open switch record.</summary>
internal sealed class ScriptedProfileService : IModProfileService
{
    private int _next;

    public List<ModProfile> Profiles { get; } = [];

    public List<string> Damaged { get; } = [];

    public IReadOnlyList<ProfileEntry>? Current { get; set; } = [Entry("cryostation-sample", "1.0.0"), Entry("inscryption-extras", "2.1.0")];

    public ProfileStoreState State { get; set; } = ProfileStoreState.Available;

    public ProfileSwitchRecord? OpenSwitch { get; set; }

    public bool Interrupted { get; set; }

    public bool Elsewhere { get; set; }

    /// <summary>Games whose switch lock another launcher window holds.</summary>
    public HashSet<string> ElsewhereGames { get; } = new(StringComparer.Ordinal);

    /// <summary>When true, "Keep current mods" finds the switch lock held and closes nothing.</summary>
    public bool KeepRefused { get; set; }

    public ProfileWriteResult? NextWrite { get; set; }

    public List<string> Calls { get; } = [];

    public static ProfileEntry Entry(string modId, string version) =>
        new(modId, version, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(modId + version))));

    public ModProfile Add(string name, params ProfileEntry[] entries)
    {
        var profile = new ModProfile(
            $"00000000-0000-4000-8000-{++_next:000000000000}", "inscryption", name, entries, 1,
            new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 27, 18, 30, 0, TimeSpan.Zero));
        Profiles.Add(profile);
        return profile;
    }

    /// <summary>The display names the profiles file keeps, by mod ID (owner decision D5).</summary>
    public Dictionary<string, string> ModNames { get; } = new(StringComparer.Ordinal);

    public GameProfiles Load(string gameId)
    {
        Calls.Add("load");
        if (State != ProfileStoreState.Available)
        {
            return new GameProfiles(State, [], [], 0, Current, null, null, false, false, false);
        }

        var matching = Current is null ? null : Profiles.FirstOrDefault(profile => ProfileRules.SameReleases(profile.Entries, Current));
        return new GameProfiles(State, [.. Profiles], [.. Damaged], Damaged.Count, Current, matching, OpenSwitch, false, IsSwitchRunningElsewhere(gameId), Interrupted)
        {
            ModNames = new Dictionary<string, string>(ModNames, StringComparer.Ordinal)
        };
    }

    public ProfileWriteResult CreateFromCurrent(string gameId, string name)
    {
        Calls.Add("create:" + name);
        if (Take() is { } scripted)
        {
            return scripted;
        }

        if (ProfileRules.ValidateName(name, out var normalized) is var error && error != ProfileNameError.None)
        {
            return new ProfileWriteResult(ProfileWriteOutcome.InvalidName, NameError: error);
        }

        if (Profiles.Any(profile => ProfileRules.NameKey(profile.Name) == ProfileRules.NameKey(normalized)))
        {
            return new ProfileWriteResult(ProfileWriteOutcome.NameTaken);
        }

        return new ProfileWriteResult(ProfileWriteOutcome.Saved, Add(normalized, [.. Current ?? []]));
    }

    public ProfileWriteResult Rename(string profileId, long expectedRevision, string name)
    {
        Calls.Add($"rename:{profileId}:{expectedRevision}:{name}");
        if (Take() is { } scripted)
        {
            return scripted;
        }

        if (ProfileRules.ValidateName(name, out var normalized) is var error && error != ProfileNameError.None)
        {
            return new ProfileWriteResult(ProfileWriteOutcome.InvalidName, NameError: error);
        }

        var index = Profiles.FindIndex(profile => profile.Id == profileId);
        Profiles[index] = Profiles[index] with { Name = normalized, Revision = expectedRevision + 1 };
        return new ProfileWriteResult(ProfileWriteOutcome.Saved, Profiles[index]);
    }

    public ProfileWriteResult SaveCurrent(string gameId, string profileId, long expectedRevision)
    {
        Calls.Add($"save-current:{profileId}:{expectedRevision}");
        if (Take() is { } scripted)
        {
            return scripted;
        }

        var index = Profiles.FindIndex(profile => profile.Id == profileId);
        Profiles[index] = Profiles[index] with { Entries = [.. Current ?? []], Revision = expectedRevision + 1 };
        return new ProfileWriteResult(ProfileWriteOutcome.Saved, Profiles[index]);
    }

    public ProfileWriteResult Delete(string profileId, long? expectedRevision)
    {
        Calls.Add($"delete:{profileId}:{expectedRevision?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "any"}");
        if (Take() is { } scripted)
        {
            return scripted;
        }

        Profiles.RemoveAll(profile => profile.Id == profileId);
        Damaged.Remove(profileId);
        return new ProfileWriteResult(ProfileWriteOutcome.Saved);
    }

    public bool KeepCurrentMods(string gameId)
    {
        Calls.Add("keep");
        if (KeepRefused)
        {
            return false;
        }

        OpenSwitch = null;
        return true;
    }

    public bool ResetUnreadable()
    {
        Calls.Add("reset");
        State = ProfileStoreState.Available;
        return true;
    }

    public bool IsSwitchRunningElsewhere(string gameId) => Elsewhere || ElsewhereGames.Contains(gameId);

    private ProfileWriteResult? Take()
    {
        var next = NextWrite;
        NextWrite = null;
        return next;
    }
}

/// <summary>A switch service with a scripted plan and result; a switch can be held in flight.</summary>
internal sealed class ScriptedSwitchService : IProfileSwitchService
{
    public Func<ProfileSwitchRequest, ProfileSwitchPlan>? Plan { get; set; }

    public Func<ProfileSwitchPlan, ProfileSwitchResult>? Result { get; set; }

    /// <summary>When set, a switch reports this progress and waits for the task before it ends.</summary>
    public TaskCompletionSource? Hold { get; set; }

    public ProfileSwitchProgress? HeldProgress { get; set; }

    public List<ProfileSwitchRequest> Planned { get; } = [];

    public List<(ProfileSwitchPlan Plan, CancellationToken Token)> Switched { get; } = [];

    public Action? OnSwitch { get; set; }

    /// <summary>
    /// When set, planning reports that it loads the signed catalog (owner decision D4) and waits
    /// for the task before it returns the plan.
    /// </summary>
    public TaskCompletionSource? CatalogLoadHold { get; set; }

    public bool SupportsGame(string gameId) => gameId is "inscryption" or "skul";

    public Task<ProfileSwitchPlan> PlanAsync(ProfileSwitchRequest request, CancellationToken cancellationToken) =>
        PlanAsync(request, null, cancellationToken);

    public async Task<ProfileSwitchPlan> PlanAsync(
        ProfileSwitchRequest request,
        IProgress<ProfileSwitchProgress>? progress,
        CancellationToken cancellationToken)
    {
        Planned.Add(request);
        if (CatalogLoadHold is { } hold)
        {
            progress?.Report(new ProfileSwitchProgress(ProfileSwitchPhase.LoadingCatalog, 0));
            // As the real catalog load: a cancellation of the caller ends the wait.
            await hold.Task.WaitAsync(cancellationToken);
            progress?.Report(new ProfileSwitchProgress(ProfileSwitchPhase.Checking, 0));
        }

        return Plan?.Invoke(request) ?? AvailablePlan(request);
    }

    /// <summary>A switch that installs mods refused because its own catalog load gave no signed catalog (D4).</summary>
    public static ProfileSwitchPlan CatalogRefusedPlan(ProfileSwitchRequest request, CatalogLoadResult? load) => new(
        request,
        ProfileSwitchAvailability.SignedCatalogRequired,
        [ScriptedProfileService.Entry("cryostation-sample", "1.0.0")],
        [new ProfileChange(ProfileChangeKind.Add, "new-mod", null, ScriptedProfileService.Entry("new-mod", "0.3.0"))],
        1,
        [],
        [],
        [],
        [])
    {
        CatalogLoad = load
    };

    public async Task<ProfileSwitchResult> SwitchAsync(ProfileSwitchPlan confirmed, IProgress<ProfileSwitchProgress>? progress, CancellationToken cancellationToken)
    {
        Switched.Add((confirmed, cancellationToken));
        OnSwitch?.Invoke();
        if (Hold is { } hold)
        {
            progress?.Report(HeldProgress ?? new ProfileSwitchProgress(ProfileSwitchPhase.Changing, confirmed.Changes.Count));
            await hold.Task;
        }

        return Result?.Invoke(confirmed) ?? Committed(confirmed);
    }

    /// <summary>The result of a switch whose one transaction committed.</summary>
    public static ProfileSwitchResult Committed(
        ProfileSwitchPlan plan,
        ProfileSwitchOutcome outcome = ProfileSwitchOutcome.Switched,
        IReadOnlyList<ProfileEntry>? after = null,
        IReadOnlyList<BlockedProfileMod>? differences = null,
        bool cleanupPending = false,
        bool recordsReadable = true) => new(
        outcome,
        plan,
        new InstallationResult(InstallationOutcome.Succeeded, "Committed.", InstallationTransactionKind.Batch) { CleanupPending = cleanupPending },
        recordsReadable ? after ?? plan.Request.Target : null,
        differences ?? [],
        true,
        "switch");

    /// <summary>The result of a switch whose transaction did not commit, so nothing was changed.</summary>
    public static ProfileSwitchResult NotCommitted(
        ProfileSwitchPlan plan,
        InstallationResult? batch,
        ProfileSwitchOutcome outcome = ProfileSwitchOutcome.SwitchFailed,
        string? exceptionType = null) => new(
        outcome,
        plan,
        batch,
        plan.Before,
        [],
        false,
        "switch",
        ExceptionType: exceptionType);

    /// <summary>A plan with every kind of change, a download and a release an undo could not put back.</summary>
    public static ProfileSwitchPlan AvailablePlan(ProfileSwitchRequest request, bool withDownload = true) => new(
        request,
        ProfileSwitchAvailability.Available,
        [ScriptedProfileService.Entry("cryostation-sample", "1.0.0"), ScriptedProfileService.Entry("inscryption-extras", "2.1.0"), ScriptedProfileService.Entry("old-mod", "1.0.0")],
        [
            new ProfileChange(ProfileChangeKind.Remove, "old-mod", ScriptedProfileService.Entry("old-mod", "1.0.0"), null),
            new ProfileChange(ProfileChangeKind.Update, "cryostation-sample", ScriptedProfileService.Entry("cryostation-sample", "1.0.0"), ScriptedProfileService.Entry("cryostation-sample", "1.1.0")),
            new ProfileChange(ProfileChangeKind.Downgrade, "inscryption-extras", ScriptedProfileService.Entry("inscryption-extras", "2.1.0"), ScriptedProfileService.Entry("inscryption-extras", "2.0.0")),
            new ProfileChange(ProfileChangeKind.Add, "new-mod", null, ScriptedProfileService.Entry("new-mod", "0.3.0"))
        ],
        1,
        [],
        [],
        withDownload ? [new PendingProfileDownload("new-mod", "0.3.0", 1_468_006)] : [],
        [ScriptedProfileService.Entry("old-mod", "1.0.0")]);

    /// <summary>
    /// q84: the plan with every kind of change, checked in advance (no download): the update of
    /// the sample and the new mod have preloader patcher files, the downgrade has none.
    /// </summary>
    public static ProfileSwitchPlan PatcherPlan(ProfileSwitchRequest request, int unmanagedPatcherEntries = 0) =>
        AvailablePlan(request, withDownload: false) with
        {
            CheckedPackages =
            [
                new InstallationCheckedPackage("cryostation-sample", ScriptedProfileService.Entry("cryostation-sample", "1.1.0").PackageSha256, 1),
                new InstallationCheckedPackage("inscryption-extras", ScriptedProfileService.Entry("inscryption-extras", "2.0.0").PackageSha256, 0),
                new InstallationCheckedPackage("new-mod", ScriptedProfileService.Entry("new-mod", "0.3.0").PackageSha256, 2)
            ],
            UnmanagedPatcherEntries = unmanagedPatcherEntries
        };

    public static ProfileSwitchPlan BlockedPlan(ProfileSwitchRequest request) => new(
        request,
        ProfileSwitchAvailability.BlockedByFiles,
        [ScriptedProfileService.Entry("cryostation-sample", "1.0.0")],
        [new ProfileChange(ProfileChangeKind.Remove, "cryostation-sample", ScriptedProfileService.Entry("cryostation-sample", "1.0.0"), null)],
        0,
        [],
        [new BlockedProfileMod("cryostation-sample", new InstallationVerificationReport(
            VerificationStatus.Damaged, "1.0.0", ScriptedProfileService.Entry("cryostation-sample", "1.0.0").PackageSha256,
            new VerificationCounts(1, 1, 1, 0), new VerificationCounts(1, 0, 0, 0), VerificationCounts.None,
            [
                new VerificationFinding(VerifiedItemKind.File, "SampleMod/readme.txt", VerifiedItemState.Modified, VerificationDetail.ContentChanged),
                new VerificationFinding(VerifiedItemKind.File, "SampleMod/Sample.dll", VerifiedItemState.Missing, VerificationDetail.None)
            ]))],
        [],
        []);
}

/// <summary>Collects every log line with its structured values.</summary>
internal sealed class LogCapture : ILogger
{
    private readonly ConcurrentQueue<string> _entries = new();

    public IReadOnlyCollection<string> Entries => _entries;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
            ? string.Join(" ", pairs.Select(pair => $"{pair.Key}={pair.Value}"))
            : string.Empty;
        _entries.Enqueue($"{formatter(state, exception)} | {values} | {exception}");
    }
}
