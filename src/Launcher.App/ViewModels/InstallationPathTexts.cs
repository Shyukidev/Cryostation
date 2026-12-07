using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Launcher.App.Resources;
using Launcher.Core.Installations;

namespace Launcher.App.ViewModels;

/// <summary>
/// How a path from the installation records, a conflict or a verification finding is shown
/// (ADR 0015, section 9, and the q78 review). A path in the plugin folder is relative to
/// <c>BepInEx\plugins</c>; a path below <c>BepInEx\patchers</c> carries the label
/// "Preloader patcher:", so it can never be read as a plugin folder that happens to be called
/// <c>patchers</c>. Every base is named; an unknown one is an error, never shown as a plugin path.
/// Every shown path is first neutralized (<see cref="Neutralize"/>) and then isolated as
/// left-to-right text (<see cref="Isolate"/>), so it can neither hide characters nor reorder the
/// text around it or its own segments. In rows the label is a separate element
/// (<see cref="RootLabel"/>); in sentences it stays in front of the isolated path, which can
/// contain no colon or look-alike of one. The paths are relative and are shown only, never logged.
/// </summary>
internal static class InstallationPathTexts
{
    /// <summary>U+2066 LEFT-TO-RIGHT ISOLATE: opens the isolate around a whole path and around a non-ASCII segment.</summary>
    internal const char LeftToRightIsolate = '\u2066';

    /// <summary>U+2069 POP DIRECTIONAL ISOLATE: closes an isolate.</summary>
    internal const char PopDirectionalIsolate = '\u2069';

    /// <summary>The path as shown in a sentence: the label for a <c>BepInEx</c> base, then the isolated path.</summary>
    public static string Path(InstallationPathBase pathBase, string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var shown = Shown(path);
        return pathBase switch
        {
            InstallationPathBase.Plugins => shown,
            InstallationPathBase.BepInEx => AppStrings.Format(AppStrings.PreloaderPatcherPath, shown),
            _ => throw new ArgumentOutOfRangeException(nameof(pathBase), pathBase, "Unknown installation path base.")
        };
    }

    /// <summary>
    /// The label of a row's root, shown as its own element beside the path: "Preloader patcher:"
    /// for the <c>BepInEx</c> base, "Plugin:" for the plugin folder when
    /// <paramref name="labelPlugins"/> is true (mod rows), and nothing otherwise (the loader's rows,
    /// whose paths are relative to the game folder).
    /// </summary>
    public static string RootLabel(InstallationPathBase pathBase, bool labelPlugins) => pathBase switch
    {
        InstallationPathBase.Plugins => labelPlugins ? AppStrings.PathRootPlugin : string.Empty,
        InstallationPathBase.BepInEx => AppStrings.PathRootPreloaderPatcher,
        _ => throw new ArgumentOutOfRangeException(nameof(pathBase), pathBase, "Unknown installation path base.")
    };

    /// <summary>The path neutralized and then isolated; the order matters, so the escaper never sees the isolates.</summary>
    public static string Shown(string path) => Isolate(Neutralize(path));

    /// <summary>
    /// Wraps an already neutralized path in U+2066 LRI ... U+2069 PDI, so it is laid out left to right
    /// whatever surrounds it and cannot reorder the text around it. A segment between separators
    /// (<c>/</c> or <c>\</c>) that has a non-ASCII character is wrapped once more in its own LRI ...
    /// PDI. Without it, a separator between two right-to-left segments takes their direction and the
    /// segments swap places (seen in Avalonia's layout). An isolate counts as a neutral character
    /// outside it, so the segments keep their order; inside, right-to-left letters keep their own
    /// reading order and a file extension stays on the right, as in a left-to-right file list.
    /// ASCII has no right-to-left letters, so ASCII segments are left as they are.
    /// </summary>
    public static string Isolate(string neutralized)
    {
        ArgumentNullException.ThrowIfNull(neutralized);
        var builder = new StringBuilder(neutralized.Length + 8);
        builder.Append(LeftToRightIsolate);
        var start = 0;
        for (var index = 0; index <= neutralized.Length; index++)
        {
            if (index < neutralized.Length && neutralized[index] is not ('/' or '\\'))
            {
                continue;
            }

            var segment = neutralized.AsSpan(start, index - start);
            if (Ascii.IsValid(segment))
            {
                builder.Append(segment);
            }
            else
            {
                builder.Append(LeftToRightIsolate).Append(segment).Append(PopDirectionalIsolate);
            }

            if (index < neutralized.Length)
            {
                builder.Append(neutralized[index]);
            }

            start = index + 1;
        }

        return builder.Append(PopDirectionalIsolate).ToString();
    }

    /// <summary>
    /// The text with every code point that could reorder, hide, break or imitate the text around it
    /// replaced by a visible escape <c>&lt;U+XXXX&gt;</c> (four to six hexadecimal digits). It
    /// works on Unicode scalar values (runes), so characters outside the Basic Multilingual Plane
    /// are judged as one: the categories Cc, Cf, Zl, Zp, Co and Cn, every space separator other
    /// than U+0020, every default-ignorable code point (also those of other categories, such as
    /// variation selectors and Hangul fillers), look-alikes of the path separators and of the
    /// colon (<see cref="SeparatorAndColonConfusables"/>), the slash and stroke overlay marks
    /// (<see cref="OverlayMarks"/>), every combining mark (Mn or Me) after the
    /// <see cref="MaxConsecutiveCombiningMarks"/>th in a row, and unpaired surrogates (one escape
    /// each). Paired surrogates of an ordinary character, ordinary letters and up to two
    /// combining marks on a letter (an accent written as e + U+0301) are kept.
    /// </summary>
    public static string Neutralize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        StringBuilder? builder = null;
        var index = 0;
        // Combining marks in a row in the input, escaped or not, so a stack after an escape is
        // still counted from its start and an escape never becomes a new base for the next marks.
        var marksInRow = 0;
        while (index < text.Length)
        {
            int value;
            int consumed;
            bool escape;
            if (Rune.DecodeFromUtf16(text.AsSpan(index), out var rune, out consumed) == OperationStatus.Done)
            {
                value = rune.Value;
                escape = IsUnsafe(rune);
                if (IsCombiningMark(rune))
                {
                    marksInRow++;
                    escape |= marksInRow > MaxConsecutiveCombiningMarks;
                }
                else
                {
                    marksInRow = 0;
                }
            }
            else
            {
                // An unpaired surrogate: one escape for that UTF-16 unit.
                value = text[index];
                consumed = 1;
                escape = true;
                marksInRow = 0;
            }

            if (escape)
            {
                builder ??= new StringBuilder(text, 0, index, text.Length + 16);
                builder.Append("<U+").Append(value.ToString("X4", CultureInfo.InvariantCulture)).Append('>');
            }
            else
            {
                builder?.Append(text, index, consumed);
            }

            index += consumed;
        }

        return builder?.ToString() ?? text;
    }

    private static bool IsUnsafe(Rune rune) =>
        Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.Control
                or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator
                or UnicodeCategory.PrivateUse
                or UnicodeCategory.OtherNotAssigned
                or UnicodeCategory.Surrogate => true,
            UnicodeCategory.SpaceSeparator => rune.Value != ' ',
            _ => IsDefaultIgnorable(rune.Value) || IsSeparatorOrColonLookAlike(rune.Value) || IsOverlayMark(rune.Value)
        };

    /// <summary>
    /// How many combining marks (Mn, Me) in a row are shown as they are; every further one is
    /// escaped. Two cover an accented letter and a letter with an accent and a dot below
    /// (Vietnamese, decomposed); a longer stack could draw over the rows above and below.
    /// </summary>
    internal const int MaxConsecutiveCombiningMarks = 2;

    private static bool IsCombiningMark(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark;

    /// <summary>
    /// Unicode's Default_Ignorable_Code_Point ranges (DerivedCoreProperties), which are invisible
    /// whatever their category, and U+2800 BRAILLE PATTERN BLANK, which renders as a blank.
    /// </summary>
    private static bool IsDefaultIgnorable(int value) => value switch
    {
        0x00AD or 0x034F or 0x061C or 0x3164 or 0xFEFF or 0xFFA0 or 0x2800 => true,
        >= 0x115F and <= 0x1160 => true,
        >= 0x17B4 and <= 0x17B5 => true,
        >= 0x180B and <= 0x180F => true,
        >= 0x200B and <= 0x200F => true,
        >= 0x202A and <= 0x202E => true,
        >= 0x2060 and <= 0x206F => true,
        >= 0xFE00 and <= 0xFE0F => true,
        >= 0xFFF0 and <= 0xFFF8 => true,
        >= 0x1BCA0 and <= 0x1BCA3 => true,
        >= 0x1D173 and <= 0x1D17A => true,
        >= 0xE0000 and <= 0xE0FFF => true,
        _ => false
    };

    /// <summary>
    /// Characters that look like <c>/</c>, <c>\</c> or <c>:</c>, so a name could fake a path
    /// separator or the colon of the "Preloader patcher:" label. The ASCII originals cannot occur in
    /// a name read from the disk or allowed by the package rules (the colon) or are the separators.
    /// </summary>
    private static bool IsSeparatorOrColonLookAlike(int value) => SeparatorAndColonLookAlikeSet.Contains(value);

    /// <summary>
    /// Every code point that Unicode's confusables data maps to <c>:</c> (U+003A), <c>/</c>
    /// (U+002F) or <c>\</c> (U+005C), and the two-dot colon shapes grouped under U+0983 BENGALI
    /// SIGN VISARGA (which includes U+2982 Z NOTATION TYPE COLON), with U+0983 itself.
    /// Source: Unicode Technical Standard #39, confusables.txt, Version 18.0.0 (file date
    /// 2026-08-06), https://www.unicode.org/Public/18.0.0/security/confusables.txt, SHA-256
    /// 6ed3ee967c9dfdf6677d563c9985182fbc50a2efb7d6059cd57b2e2ce18f5b92. Copied by hand into this
    /// table (lines whose prototype is 003A, 002F, 005C or 0983); never downloaded at build or run
    /// time. Some are ordinary letters in names (KATAKANA LETTER NO, the CJK ideographs U+4E3F
    /// and U+4E36, the Indic visargas): they are escaped too, which changes only how the path is
    /// shown (ADR 0015, q88).
    /// </summary>
    internal static readonly ImmutableArray<int> SeparatorAndColonConfusables =
    [
        // Prototype U+003A COLON.
        0x02D0, // MODIFIER LETTER TRIANGULAR COLON
        0x02F8, // MODIFIER LETTER RAISED COLON
        0x0589, // ARMENIAN FULL STOP
        0x05C3, // HEBREW PUNCTUATION SOF PASUQ
        0x0703, // SYRIAC SUPRALINEAR COLON
        0x0704, // SYRIAC SUBLINEAR COLON
        0x0831, // SAMARITAN PUNCTUATION AFSAAQ
        0x0903, // DEVANAGARI SIGN VISARGA
        0x0A83, // GUJARATI SIGN VISARGA
        0x1361, // ETHIOPIC WORDSPACE
        0x1393, // ETHIOPIC TONAL MARK SHORT RIKRIK
        0x16EC, // RUNIC MULTIPLE PUNCTUATION
        0x1803, // MONGOLIAN FULL STOP
        0x1809, // MONGOLIAN MANCHU FULL STOP
        0x205A, // TWO DOT PUNCTUATION
        0x2236, // RATIO
        0xA4FD, // LISU LETTER TONE MYA JEU
        0xA789, // MODIFIER LETTER COLON
        0xFE13, // PRESENTATION FORM FOR VERTICAL COLON
        0xFE30, // PRESENTATION FORM FOR VERTICAL TWO DOT LEADER
        0xFE55, // SMALL COLON
        0xFF1A, // FULLWIDTH COLON
        0x1015B, // GREEK ACROPHONIC EPIDAUREAN TWO
        0x10AF5, // MANICHAEAN PUNCTUATION TWO DOTS
        0x11002, // BRAHMI SIGN VISARGA
        0x11082, // KAITHI SIGN VISARGA
        0x11182, // SHARADA SIGN VISARGA
        0x1123A, // KHOJKI WORD SEPARATOR
        0x115BE, // SIDDHAM SIGN VISARGA
        0x116AC, // TAKRI SIGN VISARGA
        0x11838, // DOGRA SIGN VISARGA
        0x11DD9, // TOLONG SIKI SIGN SELA
        0x1D108, // MUSICAL SYMBOL REPEAT DOTS

        // Prototype U+0983 BENGALI SIGN VISARGA (two dots like a colon), and U+0983 itself.
        0x0983, // BENGALI SIGN VISARGA
        0x0A03, // GURMUKHI SIGN VISARGA
        0x0C03, // TELUGU SIGN VISARGA
        0x0C83, // KANNADA SIGN VISARGA
        0x0D03, // MALAYALAM SIGN VISARGA
        0x0D83, // SINHALA SIGN VISARGAYA
        0x0F7F, // TIBETAN SIGN RNAM BCAD
        0x1038, // MYANMAR SIGN VISARGA
        0x17C7, // KHMER SIGN REAHMUK
        0x2982, // Z NOTATION TYPE COLON
        0x11303, // GRANTHA SIGN VISARGA
        0x114C1, // TIRHUTA SIGN VISARGA
        0x119DF, // NANDINAGARI SIGN VISARGA
        0x11A39, // ZANABAZAR SQUARE SIGN VISARGA
        0x11C3E, // BHAIKSUKI SIGN VISARGA

        // Prototype U+002F SOLIDUS.
        0x1735, // PHILIPPINE SINGLE PUNCTUATION
        0x2041, // CARET INSERTION POINT
        0x2044, // FRACTION SLASH
        0x2215, // DIVISION SLASH
        0x2571, // BOX DRAWINGS LIGHT DIAGONAL UPPER RIGHT TO LOWER LEFT
        0x27CB, // MATHEMATICAL RISING DIAGONAL
        0x29F8, // BIG SOLIDUS
        0x2CC6, // COPTIC CAPITAL LETTER OLD COPTIC ESH
        0x2CC7, // COPTIC SMALL LETTER OLD COPTIC ESH
        0x2F03, // KANGXI RADICAL SLASH
        0x3033, // VERTICAL KANA REPEAT MARK UPPER HALF
        0x30CE, // KATAKANA LETTER NO
        0x31D2, // CJK STROKE P
        0x31D3, // CJK STROKE SP
        0x4E3F, // CJK UNIFIED IDEOGRAPH-4E3F
        0xFF0F, // FULLWIDTH SOLIDUS
        0xFF89, // HALFWIDTH KATAKANA LETTER NO
        0x1D23A, // GREEK INSTRUMENTAL NOTATION SYMBOL-47

        // Prototype U+005C REVERSE SOLIDUS.
        0x2216, // SET MINUS
        0x2572, // BOX DRAWINGS LIGHT DIAGONAL UPPER LEFT TO LOWER RIGHT
        0x27CD, // MATHEMATICAL FALLING DIAGONAL
        0x29F5, // REVERSE SOLIDUS OPERATOR
        0x29F9, // BIG REVERSE SOLIDUS
        0x2F02, // KANGXI RADICAL DOT
        0x31D4, // CJK STROKE D
        0x4E36, // CJK UNIFIED IDEOGRAPH-4E36
        0xFE68, // SMALL REVERSE SOLIDUS
        0xFF3C, // FULLWIDTH REVERSE SOLIDUS
        0x1D20F, // GREEK VOCAL NOTATION SYMBOL-16
        0x1D23B, // GREEK INSTRUMENTAL NOTATION SYMBOL-48
    ];

    // Declared after the table: static fields are initialized in the order they are written.
    private static readonly FrozenSet<int> SeparatorAndColonLookAlikeSet = SeparatorAndColonConfusables.ToFrozenSet();

    /// <summary>
    /// Combining marks that draw a slash, a backslash or a vertical stroke through the letter
    /// before them, so a name could show a separator or a struck-out look without one (Unicode
    /// names ending in SOLIDUS OVERLAY or STROKE OVERLAY with a slash or vertical shape; U+0337
    /// is listed in confusables.txt as a look-alike of U+0338). Escaped wherever they occur, also
    /// as the first mark on a letter.
    /// </summary>
    internal static readonly ImmutableArray<int> OverlayMarks =
    [
        0x0337, // COMBINING SHORT SOLIDUS OVERLAY
        0x0338, // COMBINING LONG SOLIDUS OVERLAY
        0x20D2, // COMBINING LONG VERTICAL LINE OVERLAY
        0x20D3, // COMBINING SHORT VERTICAL LINE OVERLAY
        0x20E0, // COMBINING ENCLOSING CIRCLE BACKSLASH
        0x20E5, // COMBINING REVERSE SOLIDUS OVERLAY
        0x20E6, // COMBINING DOUBLE VERTICAL STROKE OVERLAY
        0x20EB, // COMBINING LONG DOUBLE SOLIDUS OVERLAY
    ];

    private static readonly FrozenSet<int> OverlayMarkSet = OverlayMarks.ToFrozenSet();

    private static bool IsOverlayMark(int value) => OverlayMarkSet.Contains(value);

    public static string Path(InstallationConflict conflict)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        return Path(conflict.Base, conflict.Path);
    }

    public static string Path(VerificationFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);
        return Path(finding.Base, finding.Path);
    }

    /// <summary>The short state of a conflict, for its badge. Every kind is named.</summary>
    public static string KindText(InstallationConflictKind kind) => kind switch
    {
        InstallationConflictKind.UnmanagedFile => AppStrings.ConflictKindUnmanagedFile,
        InstallationConflictKind.OwnedByOtherMod => AppStrings.ConflictKindOwnedByOtherMod,
        InstallationConflictKind.ModifiedOwnedFile => AppStrings.ConflictKindModifiedOwnedFile,
        InstallationConflictKind.MissingOwnedFile => AppStrings.ConflictKindMissingOwnedFile,
        InstallationConflictKind.ReparsePoint => AppStrings.ConflictKindReparsePoint,
        InstallationConflictKind.UnexpectedDirectory => AppStrings.ConflictKindUnexpectedDirectory,
        InstallationConflictKind.UnexpectedFile => AppStrings.ConflictKindUnexpectedFile,
        InstallationConflictKind.HardLinkedFile => AppStrings.ConflictKindHardLinkedFile,
        InstallationConflictKind.InUse => AppStrings.ConflictKindInUse,
        InstallationConflictKind.DuplicateDestinationInBatch => AppStrings.ConflictKindDuplicateDestinationInBatch,
        InstallationConflictKind.PathKindChangeInBatch => AppStrings.ConflictKindPathKindChangeInBatch,
        InstallationConflictKind.UnmanagedPatcherFolder => AppStrings.ConflictKindUnmanagedPatcherFolder,
        InstallationConflictKind.DuplicatePatcherElsewhere => AppStrings.ConflictKindDuplicatePatcherElsewhere,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown installation conflict kind.")
    };

    /// <summary>
    /// The explanation of the preloader patcher conflicts among <paramref name="conflicts"/>
    /// (ADR 0015, O4 and O5), one sentence per kind that occurs, in a fixed order; empty when
    /// there is none. The other kinds are explained by the operation's own message.
    /// </summary>
    public static string PatcherConflictNotes(IEnumerable<InstallationConflict> conflicts)
    {
        ArgumentNullException.ThrowIfNull(conflicts);
        var kinds = conflicts.Select(conflict => conflict.Kind).ToHashSet();
        var notes = new List<string>();
        if (kinds.Contains(InstallationConflictKind.UnmanagedPatcherFolder))
        {
            notes.Add(AppStrings.ConflictUnmanagedPatcherFolder);
        }

        if (kinds.Contains(InstallationConflictKind.DuplicatePatcherElsewhere))
        {
            notes.Add(AppStrings.ConflictDuplicatePatcherElsewhere);
        }

        return string.Join(" ", notes);
    }

    /// <summary>The message followed by the preloader patcher notes, when there are any.</summary>
    public static string WithPatcherConflictNotes(string message, IEnumerable<InstallationConflict> conflicts)
    {
        ArgumentNullException.ThrowIfNull(message);
        var notes = PatcherConflictNotes(conflicts);
        return notes.Length == 0 ? message : message + " " + notes;
    }

    /// <summary>
    /// One row per conflict: the root label as its own element, the isolated path and the kind as a
    /// warning badge. A conflict always concerns a mod, so plugin paths are labelled too.
    /// </summary>
    public static VerificationFindingRow ConflictRow(InstallationConflict conflict)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        return new VerificationFindingRow(
            Shown(conflict.Path),
            KindText(conflict.Kind),
            StatusTone.Warning,
            RootLabel(conflict.Base, labelPlugins: true));
    }
}
