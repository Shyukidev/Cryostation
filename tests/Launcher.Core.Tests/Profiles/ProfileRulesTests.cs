using Launcher.Core.Profiles;

namespace Launcher.Core.Tests.Profiles;

public sealed class ProfileRulesTests
{
    [Theory]
    [InlineData("Vanilla+", "Vanilla+")]
    [InlineData("  Challenge run  ", "Challenge run")]
    [InlineData("Run #2 (hard) & more!", "Run #2 (hard) & more!")]
    [InlineData("Größe_ÄÖÜ-ß.,'", "Größe_ÄÖÜ-ß.,'")]
    [InlineData("挑战模式", "挑战模式")]
    [InlineData("1234567890123456789012345678901234567890", "1234567890123456789012345678901234567890")]
    public void AcceptedNamesAreNormalised(string name, string expected)
    {
        Assert.Equal(ProfileNameError.None, ProfileRules.ValidateName(name, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Fact]
    public void NamesAreComposedToNfcBeforeTheyAreCountedAndCompared()
    {
        var decomposed = "Cafe\u0301";
        Assert.Equal(ProfileNameError.None, ProfileRules.ValidateName(decomposed, out var normalized));
        Assert.Equal("Caf\u00e9", normalized);
        Assert.Equal(ProfileRules.NameKey("CAF\u00c9"), ProfileRules.NameKey(normalized));
    }

    [Theory]
    [InlineData(null, ProfileNameError.Empty)]
    [InlineData("", ProfileNameError.Empty)]
    [InlineData("    ", ProfileNameError.Empty)]
    [InlineData("12345678901234567890123456789012345678901", ProfileNameError.TooLong)]
    [InlineData("two  spaces", ProfileNameError.DoubleSpace)]
    [InlineData("line\nbreak", ProfileNameError.InvalidCharacter)]
    [InlineData("tab\there", ProfileNameError.InvalidCharacter)]
    [InlineData("right\u202Eto left", ProfileNameError.InvalidCharacter)]
    [InlineData("zero\u200Bwidth", ProfileNameError.InvalidCharacter)]
    [InlineData("C:\\Users\\x", ProfileNameError.InvalidCharacter)]
    [InlineData("a/b", ProfileNameError.InvalidCharacter)]
    [InlineData("<script>", ProfileNameError.InvalidCharacter)]
    [InlineData("emoji \U0001F600", ProfileNameError.InvalidCharacter)]
    [InlineData("half \uD800 surrogate", ProfileNameError.InvalidCharacter)]
    [InlineData("nbsp\u00A0space", ProfileNameError.InvalidCharacter)]
    [InlineData("grapheme\u034Fjoiner", ProfileNameError.InvalidCharacter)]
    [InlineData("variation\uFE0Fselector", ProfileNameError.InvalidCharacter)]
    [InlineData("tag \U000E0100 selector", ProfileNameError.InvalidCharacter)]
    [InlineData("mongolian\u180Bfvs", ProfileNameError.InvalidCharacter)]
    [InlineData("khmer\u17B4vowel", ProfileNameError.InvalidCharacter)]
    [InlineData("hangul\u115Ffiller", ProfileNameError.InvalidCharacter)]
    [InlineData("hangul\u1160filler2", ProfileNameError.InvalidCharacter)]
    [InlineData("hangul\u3164filler3", ProfileNameError.InvalidCharacter)]
    [InlineData("half\uFFA0filler", ProfileNameError.InvalidCharacter)]
    [InlineData("\u3164", ProfileNameError.InvalidCharacter)]
    [InlineData("\u0301accent first", ProfileNameError.InvalidCharacter)]
    [InlineData("---", ProfileNameError.NeedsLetterOrDigit)]
    [InlineData("( ) & + !", ProfileNameError.NeedsLetterOrDigit)]
    public void RefusedNamesSayWhy(string? name, ProfileNameError expected)
    {
        Assert.Equal(expected, ProfileRules.ValidateName(name, out var normalized));
        Assert.Equal(string.Empty, normalized);
    }

    [Theory]
    [InlineData("sample-mod", "1.0.0", true)]
    [InlineData("sample-mod", "1.0.0-beta.1", true)]
    [InlineData("Sample", "1.0.0", false)]
    [InlineData("sample-mod", "01.0.0", false)]
    [InlineData("sample-mod", "1.0", false)]
    [InlineData("../x", "1.0.0", false)]
    public void EntriesNeedAStableIdAndACanonicalVersion(string modId, string version, bool valid)
    {
        Assert.Equal(valid, ProfileRules.IsValidEntry(new ProfileEntry(modId, version, new string('a', 64))));
    }

    [Theory]
    [InlineData("A0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("A000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("g000000000000000000000000000000000000000000000000000000000000000")]
    public void PackageHashesMustBeSixtyFourLowercaseHexDigits(string hash)
    {
        Assert.False(ProfileRules.IsValidEntry(new ProfileEntry("mod", "1.0.0", hash)));
    }

    [Fact]
    public void AProfileHoldsAtMostSixtyFourEntriesWithUniqueMods()
    {
        var entries = Enumerable.Range(0, ProfileRules.MaxEntriesPerProfile)
            .Select(index => new ProfileEntry($"mod-{index}", "1.0.0", new string('b', 64)))
            .ToList();
        Assert.True(ProfileRules.AreValidEntries(entries));
        Assert.False(ProfileRules.AreValidEntries([.. entries, new ProfileEntry("mod-x", "1.0.0", new string('b', 64))]));
        Assert.False(ProfileRules.AreValidEntries([entries[0], entries[0] with { Version = "2.0.0" }]));
        Assert.Equal(20, ProfileRules.MaxProfilesPerGame);
        Assert.Equal(40, ProfileRules.MaxNameLength);
    }

    [Theory]
    [InlineData("7f0c9b0e-0f4a-4d5e-9a51-3b9e3c7a1d20", true)]
    [InlineData("7F0C9B0E-0F4A-4D5E-9A51-3B9E3C7A1D20", false)]
    [InlineData("{7f0c9b0e-0f4a-4d5e-9a51-3b9e3c7a1d20}", false)]
    [InlineData("7f0c9b0e0f4a4d5e9a513b9e3c7a1d20", false)]
    [InlineData(null, false)]
    public void IdentifiersAreLowercaseUuids(string? id, bool valid)
    {
        Assert.Equal(valid, ProfileRules.IsValidId(id));
        Assert.True(ProfileRules.IsValidId(ProfileRules.NewId()));
    }
}
