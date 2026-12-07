using System.Security.Cryptography;
using System.Text;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;

namespace Launcher.Infrastructure.Tests.Installations;

/// <summary>
/// The repair notes of UML-F5a against a temporary data folder and the real handle-based file
/// system. "The launcher ended" is a scope released without <see cref="IRepairRecordScope.Complete"/>,
/// which is what the end of the process does to the held file; "the next start" is a new store over
/// the same folder.
/// </summary>
public sealed class FileRepairRecordStoreTests : IDisposable
{
    private const string Game = "inscryption";
    private const string Mod = "sample-mod";
    private const string Hash = "1111111111111111111111111111111111111111111111111111111111111111";

    private readonly TemporaryDirectory _temporary = new();
    private readonly WindowsInstallationFileSystem _fileSystem = new();
    private readonly RecordingLogger<FileRepairRecordStore> _log = new();

    public void Dispose() => _temporary.Dispose();

    private string Folder => Path.Combine(_temporary.Path, "data", FileRepairRecordStore.DirectoryName);

    private static RepairRecord Record(string mod = Mod, int second = 42, string? name = "Secret Sample Name") =>
        new(Game, mod, "1.0.0", Hash, name, new DateTimeOffset(2026, 11, 28, 20, 15, second, TimeSpan.Zero));

    private FileRepairRecordStore Store(string? folder = null) => new(folder ?? Folder, _fileSystem, _log);

    private string NotePath(string mod = Mod) => Path.Combine(Folder, FileRepairRecordStore.NameFor(Game, mod));

    [Fact]
    public void ARunningRepairHoldsItsNoteAndCompletingTheRepairRemovesIt()
    {
        var store = Store();

        using (var scope = store.Begin(Record()))
        {
            Assert.NotNull(scope);
            Assert.True(File.Exists(NotePath()));
            // Held: neither this store nor a launcher started now reports it as interrupted.
            Assert.Empty(store.FindInterrupted(Game).Repairs);
            Assert.Empty(Store().FindInterrupted(Game).Repairs);
            Assert.ThrowsAny<IOException>(() => File.ReadAllBytes(NotePath()));
            scope.Complete();
        }

        Assert.False(File.Exists(NotePath()));
        Assert.Empty(Directory.GetFileSystemEntries(Folder));
        Assert.Empty(Store().FindInterrupted(Game).Repairs);
    }

    [Fact]
    public void ANoteThatIsReleasedWithoutCompletingIsReportedAtTheNextStart()
    {
        Store().Begin(Record())!.Dispose();

        var scan = Store().FindInterrupted(Game);

        Assert.True(scan.IsAvailable);
        var found = Assert.Single(scan.Repairs);
        Assert.Equal(Record(), found.Record);
        Assert.Equal(FileRepairRecordStore.NameFor(Game, Mod), found.Key);
        Assert.Empty(Store().FindInterrupted("skul").Repairs);
        Assert.Equal(FileRepairRecordStore.Serialize(Record()), File.ReadAllBytes(NotePath()));
    }

    [Fact]
    public void TheNoteNamesNeitherTheGameNorTheModNorAPathAndTheLogCarriesNoName()
    {
        Store().Begin(Record())!.Dispose();
        _ = Store().FindInterrupted(Game);

        var name = FileRepairRecordStore.NameFor(Game, Mod);
        Assert.Matches("^[0-9a-f]{32}-[0-9a-f]{32}\\.repair$", name);
        Assert.DoesNotContain(Game, name, StringComparison.Ordinal);
        Assert.DoesNotContain(Mod, name, StringComparison.Ordinal);
        Assert.NotEqual(FileRepairRecordStore.NameFor(Game, "other-mod"), name);
        Assert.NotEqual(FileRepairRecordStore.NameFor("skul", Mod)[..32], name[..32]);
        var text = File.ReadAllText(NotePath());
        Assert.DoesNotContain(_temporary.Path, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.UserName, text, StringComparison.OrdinalIgnoreCase);
        _log.AssertNoEntryContains(_temporary.Path, "Secret Sample Name", Environment.UserName);
    }

    [Fact]
    public void ASecondRepairOfTheSameModIsRefusedWhileTheFirstHoldsItsNote()
    {
        using (var first = Store().Begin(Record()))
        {
            Assert.NotNull(first);
            Assert.Null(Store().Begin(Record(second: 50)));
            // Another mod of the same game has its own note.
            using var other = Store().Begin(Record("other-mod"));
            Assert.NotNull(other);
        }

        // The refused repair did not overwrite the note of the one that ran.
        Assert.Equal(FileRepairRecordStore.Serialize(Record()), File.ReadAllBytes(NotePath()));
        Assert.Equal(FileRepairRecordStore.Serialize(Record("other-mod")), File.ReadAllBytes(NotePath("other-mod")));
    }

    [Fact]
    public void ANewRepairReplacesTheNoteThatAnEarlierRunLeftForTheSameMod()
    {
        Store().Begin(Record(second: 1))!.Dispose();

        Store().Begin(Record(second: 2))!.Dispose();
        Assert.Equal(Record(second: 2), Assert.Single(Store().FindInterrupted(Game).Repairs).Record);

        using (var scope = Store().Begin(Record(second: 3)))
        {
            Assert.Empty(Store().FindInterrupted(Game).Repairs);
            scope!.Complete();
        }

        Assert.Empty(Store().FindInterrupted(Game).Repairs);
        Assert.False(File.Exists(NotePath()));
    }

    public static TheoryData<string> DamagedContents() =>
    [
        "empty", "truncated", "flipped", "extra-property", "duplicate-property", "game-inside-differs",
        "invalid-version", "uppercase-hash", "bidi-name", "too-large", "not-utf8", "format-3", "format-0", "array"
    ];

    [Theory]
    [MemberData(nameof(DamagedContents))]
    public void ANoteThatIsNotExactlyAsWrittenIsReportedAsDamagedAndCanBeDismissed(string damage)
    {
        Directory.CreateDirectory(Folder);
        var valid = FileRepairRecordStore.Serialize(Record());
        var json = Encoding.UTF8.GetString(valid, 0, Array.IndexOf(valid, (byte)'\n'));
        File.WriteAllBytes(NotePath(), damage switch
        {
            "empty" => [],
            "truncated" => valid[..^10],
            "flipped" => Flip(valid),
            "extra-property" => Signed(json.Replace("\"format\":1", "\"format\":1,\"path\":\"C:\\\\x\"", StringComparison.Ordinal)),
            "duplicate-property" => Signed(json.Replace("\"format\":1", "\"format\":1,\"format\":1", StringComparison.Ordinal)),
            "game-inside-differs" => Signed(json.Replace("\"game\":\"inscryption\"", "\"game\":\"skul\"", StringComparison.Ordinal)),
            "invalid-version" => Signed(json.Replace("\"version\":\"1.0.0\"", "\"version\":\"1.0\"", StringComparison.Ordinal)),
            "uppercase-hash" => Signed(json.Replace(Hash, Hash.Replace('1', 'A'), StringComparison.Ordinal)),
            "bidi-name" => Signed(json.Replace("Secret Sample Name", "Evil\\u202Eedoc", StringComparison.Ordinal)),
            "too-large" => Signed(json.Replace("Secret Sample Name", new string('x', 5000), StringComparison.Ordinal)),
            "not-utf8" => SignedBytes([.. Encoding.UTF8.GetBytes(json[..^1]), 0xFF, (byte)'}']),
            "format-3" => Signed(json.Replace("\"format\":1", "\"format\":3", StringComparison.Ordinal)),
            "format-0" => Signed(json.Replace("\"format\":1", "\"format\":0", StringComparison.Ordinal)),
            _ => Signed("[" + json + "]")
        });
        if (damage != "game-inside-differs")
        {
            // A valid note of another game under this game's name is refused by its name, below.
            Assert.Null(FileRepairRecordStore.Parse(File.ReadAllBytes(NotePath())));
        }

        var found = Assert.Single(Store().FindInterrupted(Game).Repairs);

        Assert.True(found.IsDamaged);
        Assert.True(Store().Dismiss(Game, found));
        Assert.False(File.Exists(NotePath()));
    }

    [Fact]
    public void AOneTransactionRepairIsNotedAsFormat2AndAnEarlierTwoStepNoteIsStillRead()
    {
        // ADR 0013, O6: the note is kept, and says that the repair was one transaction.
        var oneTransaction = Record() with { IsOneTransaction = true };
        Store().Begin(oneTransaction)!.Dispose();

        Assert.Contains("\"format\":2", Encoding.UTF8.GetString(File.ReadAllBytes(NotePath())), StringComparison.Ordinal);
        var found = Assert.Single(Store().FindInterrupted(Game).Repairs);
        Assert.False(found.IsDamaged);
        Assert.Equal(oneTransaction, found.Record);
        Assert.True(found.Record!.IsOneTransaction);
        Assert.True(Store().Dismiss(Game, found));

        // A note that an earlier version wrote (format 1, two steps) is still read, as what it is.
        Store().Begin(Record())!.Dispose();
        Assert.Contains("\"format\":1", Encoding.UTF8.GetString(File.ReadAllBytes(NotePath())), StringComparison.Ordinal);
        var earlier = Assert.Single(Store().FindInterrupted(Game).Repairs);
        Assert.False(earlier.IsDamaged);
        Assert.False(earlier.Record!.IsOneTransaction);
        Assert.Equal(Record(), FileRepairRecordStore.Parse(FileRepairRecordStore.Serialize(Record())));
        Assert.Equal(oneTransaction, FileRepairRecordStore.Parse(FileRepairRecordStore.Serialize(oneTransaction)));
    }

    [Fact]
    public void AValidNoteUnderAnotherModsNameIsDamaged()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllBytes(NotePath("other-mod"), FileRepairRecordStore.Serialize(Record()));

        var found = Assert.Single(Store().FindInterrupted(Game).Repairs);

        Assert.True(found.IsDamaged);
    }

    [Fact]
    public void OnlyTheNoteThatWasShownIsDismissedAndNeverOneThatARepairHolds()
    {
        Store().Begin(Record(second: 1))!.Dispose();
        var shown = Assert.Single(Store().FindInterrupted(Game).Repairs);

        // A later repair of the same mod replaced the note and ended as well.
        Store().Begin(Record(second: 2))!.Dispose();
        Assert.False(Store().Dismiss(Game, shown));
        Assert.Equal(FileRepairRecordStore.Serialize(Record(second: 2)), File.ReadAllBytes(NotePath()));

        var current = Assert.Single(Store().FindInterrupted(Game).Repairs);
        using (Store().Begin(Record(second: 3)))
        {
            // Held by a running repair: it is not removed under it.
            Assert.False(Store().Dismiss(Game, current));
            Assert.True(File.Exists(NotePath()));
        }

        // A key of another game, or one that is not a note's name, is refused.
        var again = Assert.Single(Store().FindInterrupted(Game).Repairs);
        Assert.False(Store().Dismiss("skul", again));
        Assert.False(Store().Dismiss(Game, again with { Key = "..\\profiles.db" }));
        Assert.True(Store().Dismiss(Game, again));
        Assert.Empty(Store().FindInterrupted(Game).Repairs);
        // Dismissing what is already gone is not an error.
        Assert.True(Store().Dismiss(Game, again));
    }

    [Fact]
    public void NoFolderMeansNothingToReportAndLookingCreatesNothing()
    {
        var scan = Store().FindInterrupted(Game);

        Assert.True(scan.IsAvailable);
        Assert.Empty(scan.Repairs);
        Assert.False(Directory.Exists(Folder));
    }

    [Fact]
    public void ANotesFolderThatIsAJunctionIsRefusedAndNothingIsWrittenThrough()
    {
        var real = Path.Combine(_temporary.Path, "real");
        Directory.CreateDirectory(real);
        var linked = Path.Combine(_temporary.Path, "linked");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(linked, real), "A junction could not be created here.");
        var store = Store(linked);

        Assert.ThrowsAny<IOException>(() => store.Begin(Record()));
        File.WriteAllBytes(Path.Combine(real, FileRepairRecordStore.NameFor(Game, Mod)), FileRepairRecordStore.Serialize(Record()));
        Assert.False(store.FindInterrupted(Game).IsAvailable);
        Assert.Single(Directory.GetFiles(real));
    }

    [Fact]
    public void ANoteThatIsAFolderOrHasASecondHardLinkIsNotReadAndNotReplaced()
    {
        Directory.CreateDirectory(Folder);
        Directory.CreateDirectory(NotePath());
        var folder = Assert.Single(Store().FindInterrupted(Game).Repairs);
        Assert.True(folder.IsDamaged);
        Assert.True(folder.IsUnexpectedEntry);
        Assert.ThrowsAny<IOException>(() => Store().Begin(Record()));
        Directory.Delete(NotePath());

        var outside = Path.Combine(_temporary.Path, "outside.repair");
        File.WriteAllBytes(outside, FileRepairRecordStore.Serialize(Record()));
        Assert.True(FileSystemLinks.TryCreateHardLink(NotePath(), outside), "A hard link could not be created here.");
        var linked = Assert.Single(Store().FindInterrupted(Game).Repairs);
        Assert.True(linked.IsDamaged);
        Assert.True(linked.IsUnexpectedEntry);
        Assert.ThrowsAny<IOException>(() => Store().Begin(Record()));
        Assert.Equal(FileRepairRecordStore.Serialize(Record()), File.ReadAllBytes(outside));
    }

    [Fact]
    public void ADamagedContentIsNotAnUnexpectedEntry()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllBytes(NotePath(), [1, 2, 3]);

        var found = Assert.Single(Store().FindInterrupted(Game).Repairs);

        Assert.True(found.IsDamaged);
        Assert.False(found.IsUnexpectedEntry);
    }

    [Theory]
    [InlineData(2, false, FileSystemEntryKind.File)]
    [InlineData(1, true, FileSystemEntryKind.File)]
    [InlineData(1, false, FileSystemEntryKind.Directory)]
    public void TheHandleThatIsReadMustBeAPlainFileWithOneLink(int links, bool reparsePoint, FileSystemEntryKind kind)
    {
        var content = FileRepairRecordStore.Serialize(Record());
        Assert.Equal(Record(), FileRepairRecordStore.Read(new FakeNoteFile(content, 1, false, FileSystemEntryKind.File), out var valid));
        Assert.False(valid);

        var record = FileRepairRecordStore.Read(new FakeNoteFile(content, links, reparsePoint, kind), out var damaged);

        Assert.Null(record);
        Assert.True(damaged);
    }

    [Fact]
    public void AnotherWindowsRunningRepairIsSeenButThisWindowsOwnIsNot()
    {
        var mine = Store();
        var other = Store();

        Assert.False(mine.IsRunningElsewhere(Game));
        Assert.False(Directory.Exists(Folder));

        using (var scope = other.Begin(Record()))
        {
            Assert.True(mine.IsRunningElsewhere(Game));
            Assert.False(other.IsRunningElsewhere(Game));
            Assert.False(mine.IsRunningElsewhere("skul"));
            scope!.Complete();
        }

        Assert.False(mine.IsRunningElsewhere(Game));

        // A note that an ended run left behind is interrupted, not running.
        other.Begin(Record())!.Dispose();
        Assert.False(mine.IsRunningElsewhere(Game));
        Assert.False(other.IsRunningElsewhere(Game));
        Assert.Single(mine.FindInterrupted(Game).Repairs);
    }

    [Fact]
    public void ANotesFolderThatCannotBeCheckedCountsAsARunningRepair()
    {
        var real = Path.Combine(_temporary.Path, "real");
        Directory.CreateDirectory(real);
        var linked = Path.Combine(_temporary.Path, "linked");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(linked, real), "A junction could not be created here.");

        Assert.True(Store(linked).IsRunningElsewhere(Game));
        Assert.False(Store(linked).IsRunningElsewhere("Not A Game"));
    }

    /// <summary>A note handle whose description the test chooses, as if the file changed after its name was checked.</summary>
    private sealed class FakeNoteFile(byte[] content, int links, bool reparsePoint, FileSystemEntryKind kind) : ISecureFile
    {
        public FileSystemEntry Describe() => new(kind, new FileSystemObjectId(1, 2), content.Length, links, reparsePoint);

        public int Read(Span<byte> buffer, long fileOffset)
        {
            var available = Math.Max(0, content.Length - (int)fileOffset);
            var count = Math.Min(buffer.Length, available);
            content.AsSpan((int)fileOffset, count).CopyTo(buffer);
            return count;
        }

        public void Write(ReadOnlySpan<byte> buffer, long fileOffset) => throw new InvalidOperationException("A note is never written here.");

        public void Flush() => throw new InvalidOperationException();

        public void MoveTo(ISecureDirectory destination, string name) => throw new InvalidOperationException();

        public void Delete() => throw new InvalidOperationException();

        public void Dispose()
        {
        }
    }

    [Fact]
    public void AnInvalidNoteIsNeverWritten()
    {
        Assert.Throws<ArgumentException>(() => Store().Begin(Record() with { PackageSha256 = "not-a-hash" }));
        Assert.Throws<ArgumentException>(() => Store().Begin(Record() with { ModName = "Line\nbreak" }));
        Assert.False(Directory.Exists(Folder) && Directory.EnumerateFileSystemEntries(Folder).Any());
    }

    private static byte[] Flip(byte[] content)
    {
        var copy = content.ToArray();
        copy[10] ^= 0x01;
        return copy;
    }

    private static byte[] Signed(string json) => SignedBytes(Encoding.UTF8.GetBytes(json));

    private static byte[] SignedBytes(byte[] json) =>
        [.. json, (byte)'\n', .. Encoding.ASCII.GetBytes(Convert.ToHexStringLower(SHA256.HashData(json)))];
}
