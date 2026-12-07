using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Headless.XUnit;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// ADR 0015 phase 3: how paths with their root, conflict kinds and the preloader patcher conflicts
/// are shown in the Verify report, the repair result and every conflict list, and that a name read
/// from the disk can never reorder or hide the text around it.
/// </summary>
public sealed class PreloaderPatcherTextTests
{
    private const char Lri = '\u2066';
    private const char Pdi = '\u2069';

    [Fact]
    public void APathBelowBepInExIsLabelledAndEveryPathIsIsolated()
    {
        Assert.Equal(
            "Preloader patcher: \u2066patchers/skul4playercoop/Skul4PlayerCoop.Preloader.dll\u2069",
            InstallationPathTexts.Path(InstallationPathBase.BepInEx, "patchers/skul4playercoop/Skul4PlayerCoop.Preloader.dll"));
        // A plugin folder may itself be called "patchers": it carries no "Preloader patcher" label.
        Assert.Equal("\u2066patchers/Skul4PlayerCoop.dll\u2069", InstallationPathTexts.Path(InstallationPathBase.Plugins, "patchers/Skul4PlayerCoop.dll"));
        Assert.Throws<ArgumentOutOfRangeException>(() => InstallationPathTexts.Path((InstallationPathBase)99, "a.dll"));
    }

    [Fact]
    public void TheRootLabelOfARowIsItsOwnTextAndNamesEveryBase()
    {
        Assert.Equal("Preloader patcher:", InstallationPathTexts.RootLabel(InstallationPathBase.BepInEx, labelPlugins: true));
        Assert.Equal("Preloader patcher:", InstallationPathTexts.RootLabel(InstallationPathBase.BepInEx, labelPlugins: false));
        Assert.Equal("Plugin:", InstallationPathTexts.RootLabel(InstallationPathBase.Plugins, labelPlugins: true));
        Assert.Equal(string.Empty, InstallationPathTexts.RootLabel(InstallationPathBase.Plugins, labelPlugins: false));
        Assert.Throws<ArgumentOutOfRangeException>(() => InstallationPathTexts.RootLabel((InstallationPathBase)99, labelPlugins: true));

        var row = InstallationPathTexts.ConflictRow(
            new InstallationConflict("patchers/x/Preloader patcher\uFF1A y.dll", InstallationConflictKind.DuplicatePatcherElsewhere, null, null, InstallationPathBase.BepInEx));
        Assert.Equal("Preloader patcher:", row.RootLabel);
        Assert.True(row.HasRootLabel);
        // A name that imitates the label is shown with the colon look-alike escaped, inside the isolate.
        Assert.Equal("\u2066patchers/x/Preloader patcher<U+FF1A> y.dll\u2069", row.Path);
    }

    [Theory]
    [InlineData("patchers/a\u202Egpj.dll", "patchers/a<U+202E>gpj.dll")]
    [InlineData("a\u202A\u202B\u202C\u202Db", "a<U+202A><U+202B><U+202C><U+202D>b")]
    [InlineData("a\u2066\u2067\u2068\u2069b", "a<U+2066><U+2067><U+2068><U+2069>b")]
    [InlineData("a\u200E\u200Fb\u200B", "a<U+200E><U+200F>b<U+200B>")]
    [InlineData("a\u0000\u0007\u001B\nb\r\u0085", "a<U+0000><U+0007><U+001B><U+000A>b<U+000D><U+0085>")]
    [InlineData("a\u2028b\u2029\uFEFF\u00AD", "a<U+2028>b<U+2029><U+FEFF><U+00AD>")]
    // Look-alikes of the path separators and of the label's colon (q78, L3).
    [InlineData("a\uFF1Ab\u2215c\u2044d\u29F8e", "a<U+FF1A>b<U+2215>c<U+2044>d<U+29F8>e")]
    [InlineData("a\u2236b\uFF0Fc\uFF3Cd\u2216e\uA789f", "a<U+2236>b<U+FF0F>c<U+FF3C>d<U+2216>e<U+A789>f")]
    // Spaces other than U+0020, default-ignorable letters and marks, private use, unassigned.
    [InlineData("a\u00A0b\u3000c\u2800d", "a<U+00A0>b<U+3000>c<U+2800>d")]
    [InlineData("a\uFE0Fb\u3164c\u034Fd\u115Fe", "a<U+FE0F>b<U+3164>c<U+034F>d<U+115F>e")]
    [InlineData("a\uE000b\u0378c", "a<U+E000>b<U+0378>c")]
    [InlineData("emoji \uD83D\uDE00 kept", "emoji \uD83D\uDE00 kept")]
    [InlineData("\u00DCn\u00EFc\u00F6d\u00E9-Name_1.dll", "\u00DCn\u00EFc\u00F6d\u00E9-Name_1.dll")]
    [InlineData("\u65E5\u672C/\u041C\u043E\u0434/\u05DE\u05D5\u05D3.dll", "\u65E5\u672C/\u041C\u043E\u0434/\u05DE\u05D5\u05D3.dll")]
    public void ControlFormatAndBidirectionalCharactersAreShownAsVisibleEscapes(string name, string shown)
    {
        Assert.Equal(shown, InstallationPathTexts.Neutralize(name));
        // Escaped first, isolated second: the isolates added are the only ones left.
        var isolated = InstallationPathTexts.Isolate(shown);
        Assert.Equal(isolated, InstallationPathTexts.Path(InstallationPathBase.Plugins, name));
        Assert.Equal("Preloader patcher: " + isolated, InstallationPathTexts.Path(InstallationPathBase.BepInEx, name));
        Assert.Equal(Lri, isolated[0]);
        Assert.Equal(Pdi, isolated[^1]);
        Assert.Equal(shown, isolated.Replace(Lri.ToString(), string.Empty, StringComparison.Ordinal)
            .Replace(Pdi.ToString(), string.Empty, StringComparison.Ordinal));
        // Nothing the escaper keeps needs escaping again.
        Assert.Equal(shown, InstallationPathTexts.Neutralize(shown));
    }

    /// <summary>
    /// q78, L2: characters outside the Basic Multilingual Plane are judged as one scalar value, so
    /// the tag characters, the musical formatting controls, the variation selectors supplement,
    /// supplementary private use and unassigned code points are escaped with five or six digits.
    /// </summary>
    [Theory]
    [InlineData(0xE0001, "<U+E0001>")] // LANGUAGE TAG
    [InlineData(0xE0020, "<U+E0020>")] // TAG SPACE
    [InlineData(0xE0041, "<U+E0041>")] // TAG LATIN CAPITAL LETTER A
    [InlineData(0xE007F, "<U+E007F>")] // CANCEL TAG
    [InlineData(0x1D173, "<U+1D173>")] // MUSICAL SYMBOL BEGIN BEAM
    [InlineData(0x1D17A, "<U+1D17A>")] // MUSICAL SYMBOL END PHRASE
    [InlineData(0xE0100, "<U+E0100>")] // VARIATION SELECTOR-17
    [InlineData(0x1BCA0, "<U+1BCA0>")] // SHORTHAND FORMAT LETTER OVERLAP
    [InlineData(0xF0000, "<U+F0000>")] // supplementary private use A
    [InlineData(0x10FFFD, "<U+10FFFD>")] // supplementary private use B, six digits
    [InlineData(0x2FFFE, "<U+2FFFE>")] // noncharacter, unassigned
    public void NonBmpFormatAndInvisibleCharactersAreEscapedAsOneScalarValue(int value, string escape)
    {
        var character = char.ConvertFromUtf32(value);
        Assert.Equal(2, character.Length);

        Assert.Equal("a" + escape + "b", InstallationPathTexts.Neutralize("a" + character + "b"));
        Assert.Equal("\u2066patchers/x" + escape + ".dll\u2069", InstallationPathTexts.Path(InstallationPathBase.Plugins, "patchers/x" + character + ".dll"));
    }

    // Built in code: a lone surrogate does not survive the serialization of theory data.
    [Fact]
    public void ALoneSurrogateNextToANonBmpCharacterIsEscapedOnItsOwn()
    {
        var tag = char.ConvertFromUtf32(0xE0001);
        var emoji = char.ConvertFromUtf32(0x1F600);

        Assert.Equal("<U+D800><U+E0001>", InstallationPathTexts.Neutralize("\uD800" + tag));
        Assert.Equal("<U+E0001><U+DC00>", InstallationPathTexts.Neutralize(tag + "\uDC00"));
        Assert.Equal(emoji + "<U+DFFF>", InstallationPathTexts.Neutralize(emoji + "\uDFFF"));
        Assert.Equal("<U+DBFF>" + emoji, InstallationPathTexts.Neutralize("\uDBFF" + emoji));
        Assert.Equal("\u2066a<U+D800>/b\u2069", InstallationPathTexts.Path(InstallationPathBase.Plugins, "a\uD800/b"));
    }

    [Fact]
    public void ASegmentWithNonAsciiCharactersIsIsolatedOnItsOwn()
    {
        Assert.Equal("\u2066SampleMod/Sample.dll\u2069", InstallationPathTexts.Isolate("SampleMod/Sample.dll"));
        Assert.Equal(
            "\u2066patchers/\u2066\u05D0\u05D1\u2069/\u2066\u05D2\u05D3.dll\u2069\u2069",
            InstallationPathTexts.Isolate("patchers/\u05D0\u05D1/\u05D2\u05D3.dll"));
        Assert.Equal("\u2066a\\\u2066\u00E9\u2069\\\u2069", InstallationPathTexts.Isolate("a\\\u00E9\\"));
        Assert.Equal("\u2066\u2069", InstallationPathTexts.Isolate(string.Empty));
        Assert.Equal("\u2066//\u2069", InstallationPathTexts.Isolate("//"));
    }

    /// <summary>
    /// q78, L3, in Avalonia's own text layout (headless, Skia): the isolates take no width, a
    /// right-to-left segment cannot swap places with the next segment across a separator, its file
    /// extension stays on the right, and a right-to-left path cannot move in front of the label.
    /// Positions come from <see cref="TextLayout.HitTestTextPosition"/> (a right-to-left glyph is
    /// reported with a negative width, so both edges are used); the glyphs are not compared.
    /// </summary>
    [AvaloniaFact]
    public void TheLayoutKeepsTheLabelAndTheSegmentsInOrderAndTheIsolatesTakeNoWidth()
    {
        static TextLayout Layout(string text) => new(text, Typeface.Default, 14, null);
        static (double Left, double Right) Edges(TextLayout layout, int index)
        {
            var rect = layout.HitTestTextPosition(index);
            return (Math.Min(rect.X, rect.X + rect.Width), Math.Max(rect.X, rect.X + rect.Width));
        }

        static (double Left, double Right) Span(TextLayout layout, string text, string part)
        {
            var start = text.IndexOf(part, StringComparison.Ordinal);
            Assert.True(start >= 0, part);
            var edges = Enumerable.Range(start, part.Length).Select(index => Edges(layout, index)).ToList();
            return (edges.Min(edge => edge.Left), edges.Max(edge => edge.Right));
        }

        const double Tolerance = 0.01;
        Assert.Equal(Layout("SampleMod/Sample.dll").Width, Layout(InstallationPathTexts.Shown("SampleMod/Sample.dll")).Width, 3);

        // Two Hebrew segments: with the outer isolate alone, the separator between them would take
        // their direction and the second segment would be shown first.
        var sentence = InstallationPathTexts.Path(InstallationPathBase.BepInEx, "patchers/\u05D0\u05D1/\u05D2\u05D3.dll");
        var layout = Layout(sentence);
        var first = Span(layout, sentence, "\u05D0\u05D1");
        var separator = Edges(layout, sentence.IndexOf('/', sentence.IndexOf('\u05D1', StringComparison.Ordinal)));
        var second = Span(layout, sentence, "\u05D2\u05D3");
        var extension = Span(layout, sentence, ".dll");
        Assert.True(first.Right <= separator.Left + Tolerance, $"first segment {first} left of the separator {separator}");
        Assert.True(separator.Right <= second.Left + Tolerance, $"separator {separator} left of the second segment {second}");
        Assert.True(second.Right <= extension.Left + Tolerance, $"the extension {extension} stays right of the name {second}");

        // A path that is right-to-left from its first letter still follows the label.
        var rtl = InstallationPathTexts.Path(InstallationPathBase.BepInEx, "\u05D0\u05D1/\u05D2.dll");
        var rtlLayout = Layout(rtl);
        var label = Span(rtlLayout, rtl, "Preloader patcher:");
        var rtlFirst = Span(rtlLayout, rtl, "\u05D0\u05D1");
        var rtlSecond = Span(rtlLayout, rtl, "\u05D2");
        Assert.True(label.Right <= rtlFirst.Left + Tolerance, $"the label {label} stays in front of the path {rtlFirst}");
        Assert.True(rtlFirst.Right <= rtlSecond.Left + Tolerance, $"the segments {rtlFirst} and {rtlSecond} keep their order");
    }

    // Built in code: a lone surrogate does not survive the serialization of theory data.
    [Fact]
    public void AnUnpairedSurrogateIsShownAsAVisibleEscape()
    {
        Assert.Equal("lone<U+D800>high", InstallationPathTexts.Neutralize("lone" + '\uD800' + "high"));
        Assert.Equal("lone<U+DC00>low", InstallationPathTexts.Neutralize("lone" + '\uDC00' + "low"));
        Assert.Equal("end<U+D800>", InstallationPathTexts.Neutralize("end" + '\uD800'));
        Assert.Equal("<U+DC00><U+D800>", InstallationPathTexts.Neutralize(new string(['\uDC00', '\uD800'])));
    }

    [Fact]
    public void ACleanNameIsReturnedUnchanged()
    {
        const string name = "SampleMod/Sample.dll";
        Assert.Same(name, InstallationPathTexts.Neutralize(name));
    }

    [Fact]
    public void EveryConflictKindHasItsOwnText()
    {
        var texts = Enum.GetValues<InstallationConflictKind>().Select(InstallationPathTexts.KindText).ToList();

        Assert.All(texts, text => Assert.False(string.IsNullOrWhiteSpace(text)));
        Assert.Equal(texts.Count, texts.Distinct(StringComparer.Ordinal).Count());
        Assert.Throws<ArgumentOutOfRangeException>(() => InstallationPathTexts.KindText((InstallationConflictKind)99));
    }

    [Fact]
    public void ThePatcherConflictsAreExplainedOnceEachAndNothingElseIs()
    {
        InstallationConflict Conflict(InstallationConflictKind kind) => new("patchers/x", kind, null, null, InstallationPathBase.BepInEx);

        Assert.Equal(string.Empty, InstallationPathTexts.PatcherConflictNotes(
            Enum.GetValues<InstallationConflictKind>()
                .Where(kind => kind is not (InstallationConflictKind.UnmanagedPatcherFolder or InstallationConflictKind.DuplicatePatcherElsewhere))
                .Select(Conflict)));
        Assert.Equal(
            "BepInEx\\patchers already has a folder for this mod that Cryostation did not create. Remove the earlier copy of the mod first.",
            InstallationPathTexts.PatcherConflictNotes([Conflict(InstallationConflictKind.UnmanagedPatcherFolder), Conflict(InstallationConflictKind.UnmanagedPatcherFolder)]));
        Assert.Equal(
            AppStrings.ConflictUnmanagedPatcherFolder + " " + AppStrings.ConflictDuplicatePatcherElsewhere,
            InstallationPathTexts.PatcherConflictNotes([Conflict(InstallationConflictKind.DuplicatePatcherElsewhere), Conflict(InstallationConflictKind.UnmanagedPatcherFolder)]));
        Assert.Equal("Message.", InstallationPathTexts.WithPatcherConflictNotes("Message.", [Conflict(InstallationConflictKind.UnmanagedFile)]));
    }

    [Fact]
    public void TheVerifyReportLabelsPatcherFindingsAndEscapesTheirNames()
    {
        var report = VerificationReports.Damaged(
            2,
            VerificationReports.MissingFile("SampleMod/Sample.dll"),
            new VerificationFinding(VerifiedItemKind.File, "patchers/sample-mod/Sample.Preloader.dll", VerifiedItemState.Modified, VerificationDetail.ContentChanged, InstallationPathBase.BepInEx),
            new VerificationFinding(VerifiedItemKind.CreatedFolder, "patchers/sample-mod\u202E", VerifiedItemState.Missing, VerificationDetail.None, InstallationPathBase.BepInEx));

        var shown = VerificationReportViewModel.For(report, isLoader: false);
        var loader = VerificationReportViewModel.For(report, isLoader: true);

        Assert.Equal(
            [
                ("Plugin:", "\u2066SampleMod/Sample.dll\u2069"),
                ("Preloader patcher:", "\u2066patchers/sample-mod/Sample.Preloader.dll\u2069"),
                ("Preloader patcher:", "\u2066patchers/sample-mod<U+202E>\u2069")
            ],
            shown.Findings.Select(row => (row.RootLabel, row.Path)).Order());
        // The loader's paths are relative to the game folder: no "Plugin:" label there.
        Assert.Equal(
            ["", "Preloader patcher:", "Preloader patcher:"],
            loader.Findings.Select(row => row.RootLabel).Order(StringComparer.Ordinal));
    }

    [AvaloniaFact]
    public async Task ARefusedRepairNamesPatcherFilesWithTheirRootAndExplainsTheConflict()
    {
        var verification = new ScriptedVerificationService
        {
            ModReport = VerificationReports.Damaged(2, VerificationReports.MissingFile("SampleMod/Sample.dll"))
        };
        var repair = new ScriptedRepairService
        {
            Result = () => new ModRepairResult(
                ModRepairOutcome.Blocked,
                ModRepairAvailability.Available,
                VerificationReports.Damaged(2, VerificationReports.MissingFile("SampleMod/Sample.dll")),
                null,
                null,
                [
                    new InstallationConflict("patchers/Other/Sample.Preloader.dll", InstallationConflictKind.DuplicatePatcherElsewhere, null, null, InstallationPathBase.BepInEx),
                    new InstallationConflict("SampleMod/changed.txt", InstallationConflictKind.ModifiedOwnedFile)
                ])
        };
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(@"C:\CatalogueGames\Inscryption"),
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: new HeldInstallationService(),
            loaderService: new ScriptedLoaderService(BepInExLoaderState.InstalledByCryostation),
            verification: verification,
            modRepair: repair);
        var game = viewModel.Games.Single(candidate => candidate.Id == "inscryption");
        var integrity = game.Mods.Integrity;
        var sample = game.Mods.InstalledMods.Single(row => row.ModId == "cryostation-sample");
        sample.VerifyCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => integrity.HasReport);
        integrity.RequestRepairCommand.Execute(null);
        integrity.ConfirmRepairCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => !integrity.IsBusy && integrity.HasRepairResult);

        // The explanation follows the sentence; the files end the text, one per line (q84, L-d).
        Assert.EndsWith(
            AppStrings.ConflictDuplicatePatcherElsewhere
                + "\n\u2022 Preloader patcher: \u2066patchers/Other/Sample.Preloader.dll\u2069\n\u2022 \u2066SampleMod/changed.txt\u2069",
            integrity.RepairResultMessage,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TheInstalledModFlagDefaultsToNoPreloaderPatcher()
    {
        Assert.False(new InstalledModInfo("skul", "a-mod", Launcher.Core.Catalog.SemanticVersion.Parse("1.0.0")).HasPreloaderPatcher);
    }
}
