using System.Text;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Launcher.App.ViewModels;
using Launcher.Core.Installations;

namespace Launcher.App.Tests;

/// <summary>
/// q88 (security review q85, L-b and L-c): the look-alikes of <c>:</c>, <c>/</c> and <c>\</c> from
/// Unicode's confusables data, the slash and stroke overlay marks, and the cap on combining marks
/// in a row, so a name read from the disk cannot fake a separator or the label's colon and a stack
/// of marks cannot draw over the rows around it.
/// </summary>
public sealed class PathDisplayEscapingTests
{
    private const string Acute = "\u0301";

    public static TheoryData<int> EveryConfusable()
    {
        var data = new TheoryData<int>();
        foreach (var value in InstallationPathTexts.SeparatorAndColonConfusables)
        {
            data.Add(value);
        }

        return data;
    }

    public static TheoryData<int> EveryOverlayMark()
    {
        var data = new TheoryData<int>();
        foreach (var value in InstallationPathTexts.OverlayMarks)
        {
            data.Add(value);
        }

        return data;
    }

    private static string Escape(int value) => "<U+" + value.ToString("X4", System.Globalization.CultureInfo.InvariantCulture) + ">";

    /// <summary>The characters q85 named, each shown as a visible escape between two letters and inside a path.</summary>
    [Theory]
    // Colons.
    [InlineData(0xA4FD)] // LISU LETTER TONE MYA JEU
    [InlineData(0x0903)] // DEVANAGARI SIGN VISARGA
    [InlineData(0x0A83)] // GUJARATI SIGN VISARGA
    [InlineData(0xFE30)] // PRESENTATION FORM FOR VERTICAL TWO DOT LEADER
    [InlineData(0x2982)] // Z NOTATION TYPE COLON
    // Slashes.
    [InlineData(0x2F03)] // KANGXI RADICAL SLASH
    [InlineData(0x31D3)] // CJK STROKE SP
    [InlineData(0x4E3F)] // CJK UNIFIED IDEOGRAPH-4E3F
    [InlineData(0x30CE)] // KATAKANA LETTER NO
    // Backslashes.
    [InlineData(0x2F02)] // KANGXI RADICAL DOT
    [InlineData(0x31D4)] // CJK STROKE D
    [InlineData(0x4E36)] // CJK UNIFIED IDEOGRAPH-4E36
    // Other confusables of the same prototypes.
    [InlineData(0x2041)] // CARET INSERTION POINT
    [InlineData(0xFF89)] // HALFWIDTH KATAKANA LETTER NO
    [InlineData(0x0F7F)] // TIBETAN SIGN RNAM BCAD
    [InlineData(0x1D23A)] // GREEK INSTRUMENTAL NOTATION SYMBOL-47, outside the BMP
    [InlineData(0x1D20F)] // GREEK VOCAL NOTATION SYMBOL-16, outside the BMP
    [InlineData(0x10AF5)] // MANICHAEAN PUNCTUATION TWO DOTS, outside the BMP
    public void TheNamedLookAlikesAreEscaped(int value)
    {
        var character = char.ConvertFromUtf32(value);

        Assert.Equal("a" + Escape(value) + "b", InstallationPathTexts.Neutralize("a" + character + "b"));
        Assert.Equal(
            "Preloader patcher: \u2066patchers/Preloader patcher" + Escape(value) + " x.dll\u2069",
            InstallationPathTexts.Path(InstallationPathBase.BepInEx, "patchers/Preloader patcher" + character + " x.dll"));
        Assert.Contains(value, InstallationPathTexts.SeparatorAndColonConfusables);
    }

    [Theory]
    [MemberData(nameof(EveryConfusable))]
    public void EveryEntryOfTheConfusablesTableIsEscaped(int value)
    {
        var character = char.ConvertFromUtf32(value);

        Assert.Equal(Escape(value), InstallationPathTexts.Neutralize(character));
        Assert.Equal("x" + Escape(value) + "y", InstallationPathTexts.Neutralize("x" + character + "y"));
    }

    [Fact]
    public void TheConfusablesTableHasNoDuplicatesAndKeepsTheEarlierList()
    {
        var table = InstallationPathTexts.SeparatorAndColonConfusables;
        Assert.Equal(table.Length, table.Distinct().Count());
        // 33 to U+003A, 15 in the U+0983 group, 18 to U+002F, 12 to U+005C (confusables.txt 18.0.0).
        Assert.Equal(78, table.Length);
        // The q78 list stays a subset: nothing escaped before is shown as it is now.
        int[] q78 =
        [
            0xFF1A, 0x2236, 0xA789, 0xFE13, 0xFE55, 0x0589, 0x05C3, 0x02D0, 0x02F8, 0x0703, 0x0704, 0x1803, 0x1809, 0x205A, 0x16EC,
            0x2215, 0x2044, 0x29F8, 0xFF0F, 0x2571, 0x27CB, 0x1735, 0x3033,
            0x2216, 0x29F5, 0x29F9, 0xFE68, 0xFF3C, 0x27CD, 0x2572
        ];
        Assert.All(q78, value => Assert.Contains(value, table));
        Assert.DoesNotContain((int)':', table);
        Assert.DoesNotContain((int)'/', table);
        Assert.DoesNotContain((int)'\\', table);
    }

    [Theory]
    [MemberData(nameof(EveryOverlayMark))]
    public void ASlashOrStrokeOverlayIsEscapedEvenAsTheFirstMark(int value)
    {
        var mark = char.ConvertFromUtf32(value);

        Assert.Equal("a" + Escape(value) + "b", InstallationPathTexts.Neutralize("a" + mark + "b"));
        Assert.Equal("\u2066x" + Escape(value) + "/y.dll\u2069", InstallationPathTexts.Path(InstallationPathBase.Plugins, "x" + mark + "/y.dll"));
    }

    [Fact]
    public void TheOverlayListNamesTheSlashOverlaysFromTheReview()
    {
        Assert.Contains(0x0338, InstallationPathTexts.OverlayMarks);
        Assert.Contains(0x0337, InstallationPathTexts.OverlayMarks);
        Assert.Contains(0x20E5, InstallationPathTexts.OverlayMarks);
        Assert.Contains(0x20E6, InstallationPathTexts.OverlayMarks);
    }

    [Fact]
    public void AStackOf200MarksKeepsTwoAndEscapesTheRest()
    {
        var name = "a" + string.Concat(Enumerable.Repeat(Acute, 200)) + "b.dll";

        var shown = InstallationPathTexts.Neutralize(name);

        Assert.Equal("a" + Acute + Acute + string.Concat(Enumerable.Repeat("<U+0301>", 198)) + "b.dll", shown);
        Assert.Equal(2, shown.Count(character => character == '\u0301'));
        Assert.Equal(shown, InstallationPathTexts.Neutralize(shown));
    }

    [Theory]
    // Enclosing marks (Me) count like nonspacing ones.
    [InlineData("a\u20DD\u20DD\u20DDb", "a\u20DD\u20DD<U+20DD>b")]
    // Mixed marks: the third is escaped whatever it is.
    [InlineData("a\u0301\u0323\u0302b", "a\u0301\u0323<U+0302>b")]
    // A letter starts a new count.
    [InlineData("a\u0301\u0301b\u0301\u0301c", "a\u0301\u0301b\u0301\u0301c")]
    // An escaped overlay still counts, so the escape does not become a base for two more marks.
    [InlineData("a\u0338\u0301\u0301b", "a<U+0338>\u0301<U+0301>b")]
    // A default-ignorable mark (U+034F) is escaped and counts as well.
    [InlineData("a\u034F\u0301\u0301\u0301", "a<U+034F>\u0301<U+0301><U+0301>")]
    // Marks at the start of the name have no letter: the cap still applies.
    [InlineData("\u0301\u0301\u0301", "\u0301\u0301<U+0301>")]
    public void CombiningMarksAfterTheSecondInARowAreEscaped(string name, string shown)
    {
        Assert.Equal(shown, InstallationPathTexts.Neutralize(name));
        Assert.Equal(shown, InstallationPathTexts.Neutralize(shown));
    }

    [Theory]
    // e + U+0301, as macOS and some archives store an accent.
    [InlineData("Cafe\u0301/Re\u0301sume\u0301.dll")]
    // Vietnamese, decomposed: e + dot below + circumflex (two marks).
    [InlineData("Tie\u0323\u0302ng Vie\u0323\u0302t.dll")]
    // Precomposed letters and a Hebrew letter with one point.
    [InlineData("\u00E9t\u00E9/\u05D1\u05BC.dll")]
    // Hindi with a vowel sign (Mc) and a nasal mark (Mn).
    [InlineData("\u0939\u093F\u0902\u0926\u0940.dll")]
    public void AccentedLettersAreShownAsTheyAre(string name)
    {
        Assert.Same(name, InstallationPathTexts.Neutralize(name));
        Assert.Equal(InstallationPathTexts.Isolate(name), InstallationPathTexts.Path(InstallationPathBase.Plugins, name));
    }

    /// <summary>
    /// In Avalonia's own text layout, drawn by Skia (headless) in the app's text font: a name with a
    /// stack of 200 marks, as shown, keeps its ink within the line box of an ordinary name, and the
    /// line height does not change. The same name drawn without escaping must reach far above its
    /// line, which shows that the font stacks the marks and that the check can see an overflow.
    /// <see cref="TextLayout.Extent"/> is not used: it reported the same 13 px for the raw stack.
    /// </summary>
    [AvaloniaFact]
    public void AShownNameWithALongMarkStackStaysWithinItsLine()
    {
        Assert.True(Avalonia.Application.Current!.TryGetResource("Font.Text", null, out var resource));
        var typeface = new Typeface(Assert.IsType<FontFamily>(resource));
        TextLayout Layout(string text) => new(text, typeface, 14, Brushes.Black);

        var stack = new StringBuilder("SampleMod/x");
        foreach (var mark in new[] { "\u0301", "\u0300", "\u0302", "\u0303", "\u0304" })
        {
            stack.Insert(stack.Length, mark, 40);
        }

        var name = stack.Append(".dll").ToString();
        var plain = Layout(InstallationPathTexts.Shown("SampleMod/Sample.dll"));
        var stacked = Layout(InstallationPathTexts.Shown(name));

        Assert.Equal(plain.Height, stacked.Height, 3);

        var lineTop = InkRows(plain).Top;
        var (rawTop, _) = InkRows(Layout(name));
        Assert.True(rawTop < lineTop - plain.Height, $"the unescaped stack reaches above its line: ink from row {rawTop}, line from {lineTop}");

        foreach (var shown in new[] { "SampleMod/Sample.dll", "SampleMod/Re\u0301sume\u0301.dll", "Tie\u0323\u0302ng/\u00c9t\u00e9.dll", name })
        {
            var (top, bottom) = InkRows(Layout(InstallationPathTexts.Shown(shown)));
            Assert.True(top >= Origin && bottom < Origin + plain.Height + 1, $"ink rows {top} to {bottom} within the line {Origin} to {Origin + plain.Height} for {InstallationPathTexts.Neutralize(shown)}");
        }
    }

    private const int Origin = 1200;

    /// <summary>The first and last pixel rows with ink when the layout is drawn at <see cref="Origin"/> on a transparent bitmap.</summary>
    private static (int Top, int Bottom) InkRows(TextLayout layout)
    {
        var size = new Avalonia.PixelSize((int)Math.Ceiling(layout.WidthIncludingTrailingWhitespace) + 40, Origin + 200);
        using var target = new Avalonia.Media.Imaging.RenderTargetBitmap(size);
        using (var context = target.CreateDrawingContext(true))
        {
            layout.Draw(context, new Avalonia.Point(20, Origin));
        }

        using var copy = new Avalonia.Media.Imaging.WriteableBitmap(size, new Avalonia.Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
        using var buffer = copy.Lock();
        target.CopyPixels(buffer);
        var row = new byte[buffer.RowBytes];
        int top = -1, bottom = -1;
        for (var y = 0; y < size.Height; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(buffer.Address + (y * buffer.RowBytes), row, 0, row.Length);
            var inked = false;
            for (var x = 0; x < size.Width && !inked; x++)
            {
                inked = row[(x * 4) + 3] != 0;
            }

            if (inked)
            {
                top = top < 0 ? y : top;
                bottom = y;
            }
        }

        Assert.True(top >= 0, "the layout drew nothing");
        return (top, bottom);
    }
}
