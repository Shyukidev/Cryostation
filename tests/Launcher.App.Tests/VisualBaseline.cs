using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Launcher.App.Tests;

/// <summary>
/// Opt-in comparison of visual catalogue frames with the stored regression baseline in the
/// git-excluded <c>.claude/visual/catalog/baseline/</c> folder. Enabled only when
/// <c>CRYOSTATION_VISUAL_COMPARE=1</c>; otherwise it does nothing. It never writes files.
/// A baseline is a regression reference, not owner approval of a design.
/// </summary>
internal static class VisualBaseline
{
    public const string CompareVariable = "CRYOSTATION_VISUAL_COMPARE";
    public const string ConfigFileName = "visual-baseline.json";

    private static readonly Lazy<string> BaselineFolder = new(
        () => Path.Combine(VisualCatalog.FindRepositoryRoot(), ".claude", "visual", "catalog", "baseline"),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<BaselineConfig> Config = new(
        () => BaselineConfig.Load(Path.Combine(BaselineFolder.Value, ConfigFileName)),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static bool IsEnabled => Environment.GetEnvironmentVariable(CompareVariable) == "1";

    public static string BaselineDirectory => BaselineFolder.Value;

    public static BaselineConfig LoadConfig() => Config.Value;

    public static PixelImage LoadBaseline(string shot)
    {
        var path = Path.Combine(BaselineFolder.Value, shot + ".png");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                $"No baseline image for '{shot}' at {path}. Render the catalogue, review it and copy the approved-for-regression PNGs into the baseline folder.", path);
        }

        return PngReader.Read(path);
    }

    /// <summary>Fails the test with the list of differing regions when comparison is enabled.</summary>
    public static void AssertMatchesBaseline(RenderedFrame frame, string shot)
    {
        if (!IsEnabled)
        {
            return;
        }

        var result = VisualComparer.Compare(LoadBaseline(shot), PixelImage.FromFrame(frame), Config.Value.ForShot(shot));
        if (!result.Passed)
        {
            Assert.Fail($"'{shot}' differs from the visual baseline in {result.Failing.Count} region(s):{Environment.NewLine}{result.Describe()}");
        }
    }
}

/// <summary>An RGBA8 image with straight (unpremultiplied) alpha.</summary>
internal sealed class PixelImage
{
    public PixelImage(int width, int height, byte[] rgba)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (rgba.Length != checked(width * height * 4))
        {
            throw new ArgumentException("Pixel buffer size does not match the dimensions.", nameof(rgba));
        }

        Width = width;
        Height = height;
        Rgba = rgba;
    }

    public int Width { get; }

    public int Height { get; }

    public byte[] Rgba { get; }

    public static PixelImage FromFrame(RenderedFrame frame)
    {
        var width = frame.Size.Width;
        var height = frame.Size.Height;
        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var color = frame[x, y];
                var index = ((y * width) + x) * 4;
                rgba[index] = color.R;
                rgba[index + 1] = color.G;
                rgba[index + 2] = color.B;
                rgba[index + 3] = color.A;
            }
        }

        return new PixelImage(width, height, rgba);
    }

    public PixelImage Clone() => new(Width, Height, (byte[])Rgba.Clone());

    public void SetPixel(int x, int y, byte r, byte g, byte b, byte a = 255)
    {
        var index = ((y * Width) + x) * 4;
        Rgba[index] = r;
        Rgba[index + 1] = g;
        Rgba[index + 2] = b;
        Rgba[index + 3] = a;
    }

    public (byte R, byte G, byte B, byte A) GetPixel(int x, int y)
    {
        var index = ((y * Width) + x) * 4;
        return (Rgba[index], Rgba[index + 1], Rgba[index + 2], Rgba[index + 3]);
    }
}

/// <summary>Minimal decoder for the non-interlaced 8-bit RGB/RGBA PNGs the catalogue writes.</summary>
internal static class PngReader
{
    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];

    public static PixelImage Read(string path) => Read(File.ReadAllBytes(path));

    public static PixelImage Read(byte[] data)
    {
        if (data.Length < Signature.Length || !data.AsSpan(0, Signature.Length).SequenceEqual(Signature))
        {
            throw new InvalidDataException("Not a PNG file.");
        }

        int width = 0, height = 0, colorType = -1;
        using var idat = new MemoryStream();
        var offset = Signature.Length;
        var sawHeader = false;
        var sawEnd = false;
        while (offset + 12 <= data.Length && !sawEnd)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset));
            if (length < 0 || offset + 12L + length > data.Length)
            {
                throw new InvalidDataException("Truncated PNG chunk.");
            }

            var type = Encoding.ASCII.GetString(data, offset + 4, 4);
            var body = data.AsSpan(offset + 8, length);
            switch (type)
            {
                case "IHDR":
                    width = BinaryPrimitives.ReadInt32BigEndian(body);
                    height = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
                    var bitDepth = body[8];
                    colorType = body[9];
                    if (bitDepth != 8 || (colorType != 2 && colorType != 6) || body[10] != 0 || body[11] != 0 || body[12] != 0)
                    {
                        throw new NotSupportedException(
                            $"Only non-interlaced 8-bit RGB/RGBA PNGs are supported (depth {bitDepth}, colour type {colorType}, interlace {body[12]}).");
                    }

                    if (width <= 0 || height <= 0 || (long)width * height > 64L * 1024 * 1024)
                    {
                        throw new InvalidDataException($"Unsupported PNG size {width}x{height}.");
                    }

                    sawHeader = true;
                    break;
                case "IDAT":
                    idat.Write(body);
                    break;
                case "IEND":
                    sawEnd = true;
                    break;
            }

            offset += 12 + length;
        }

        if (!sawHeader || !sawEnd)
        {
            throw new InvalidDataException("PNG is missing IHDR or IEND.");
        }

        var channels = colorType == 6 ? 4 : 3;
        var stride = width * channels;
        var raw = new byte[(stride + 1) * height];
        idat.Position = 0;
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress))
        {
            zlib.ReadExactly(raw);
        }

        var rgba = new byte[width * height * 4];
        var previous = new byte[stride];
        var current = new byte[stride];
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * (stride + 1);
            var filter = raw[rowStart];
            Buffer.BlockCopy(raw, rowStart + 1, current, 0, stride);
            Unfilter(filter, current, previous, channels);
            for (var x = 0; x < width; x++)
            {
                var source = x * channels;
                var target = ((y * width) + x) * 4;
                rgba[target] = current[source];
                rgba[target + 1] = current[source + 1];
                rgba[target + 2] = current[source + 2];
                rgba[target + 3] = channels == 4 ? current[source + 3] : (byte)255;
            }

            (previous, current) = (current, previous);
        }

        return new PixelImage(width, height, rgba);
    }

    private static void Unfilter(byte filter, byte[] row, byte[] previous, int bpp)
    {
        switch (filter)
        {
            case 0:
                return;
            case 1:
                for (var i = bpp; i < row.Length; i++)
                {
                    row[i] = (byte)(row[i] + row[i - bpp]);
                }

                return;
            case 2:
                for (var i = 0; i < row.Length; i++)
                {
                    row[i] = (byte)(row[i] + previous[i]);
                }

                return;
            case 3:
                for (var i = 0; i < row.Length; i++)
                {
                    var left = i >= bpp ? row[i - bpp] : 0;
                    row[i] = (byte)(row[i] + ((left + previous[i]) >> 1));
                }

                return;
            case 4:
                for (var i = 0; i < row.Length; i++)
                {
                    int a = i >= bpp ? row[i - bpp] : 0, b = previous[i], c = i >= bpp ? previous[i - bpp] : 0;
                    int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                    var predictor = pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
                    row[i] = (byte)(row[i] + predictor);
                }

                return;
            default:
                throw new InvalidDataException($"Unknown PNG filter type {filter}.");
        }
    }
}

/// <summary>A rectangle in image pixels.</summary>
internal readonly record struct PixelBox(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;

    public int Bottom => Y + Height;

    public PixelBox? ClipTo(int width, int height)
    {
        int x0 = Math.Max(0, X), y0 = Math.Max(0, Y), x1 = Math.Min(width, Right), y1 = Math.Min(height, Bottom);
        return x1 > x0 && y1 > y0 ? new PixelBox(x0, y0, x1 - x0, y1 - y0) : null;
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"[{X},{Y},{Width},{Height}]");
}

internal sealed record ToleranceRegion(string Name, PixelBox Box, int? ChannelThreshold, double? MaxChangedFraction);

internal sealed record IgnoreRegion(string Name, PixelBox Box);

/// <summary>Effective comparison settings for one shot.</summary>
internal sealed record ShotTolerance(
    int ChannelThreshold,
    double MaxChangedFraction,
    IReadOnlyList<ToleranceRegion> Regions,
    IReadOnlyList<IgnoreRegion> Ignore)
{
    public static ShotTolerance Exact { get; } = new(0, 0.0, [], []);
}

/// <summary>
/// The baseline masks/tolerance file. Same schema as <c>visual_check.py diff --tolerance</c>:
/// <c>default</c>, <c>regions</c>, <c>ignore</c> and per-shot <c>shots</c> entries. Unknown keys are
/// rejected so a typo cannot silently loosen the comparison.
/// </summary>
internal sealed class BaselineConfig
{
    private static readonly HashSet<string> TopKeys = ["version", "note", "notes", "default", "regions", "ignore", "shots"];
    private static readonly HashSet<string> DefaultKeys = ["channel_threshold", "max_changed_fraction"];
    private static readonly HashSet<string> RegionKeys = ["name", "rect", "channel_threshold", "max_changed_fraction", "note"];
    private static readonly HashSet<string> IgnoreKeys = ["name", "rect", "note"];
    private static readonly HashSet<string> ShotKeys = ["regions", "ignore", "note", "notes"];

    private readonly int _threshold;
    private readonly double _maxFraction;
    private readonly List<ToleranceRegion> _regions;
    private readonly List<IgnoreRegion> _ignore;
    private readonly Dictionary<string, (List<ToleranceRegion> Regions, List<IgnoreRegion> Ignore)> _shots;

    private BaselineConfig(int threshold, double maxFraction, List<ToleranceRegion> regions, List<IgnoreRegion> ignore,
        Dictionary<string, (List<ToleranceRegion>, List<IgnoreRegion>)> shots)
    {
        _threshold = threshold;
        _maxFraction = maxFraction;
        _regions = regions;
        _ignore = ignore;
        _shots = shots;
    }

    public IReadOnlyCollection<string> ShotNames => _shots.Keys;

    public static BaselineConfig Load(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Visual baseline configuration not found: {path}", path);
        }

        return Parse(File.ReadAllText(path));
    }

    public static BaselineConfig Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        RequireObject(root, "configuration", TopKeys);
        int threshold = 0;
        double maxFraction = 0.0;
        if (root.TryGetProperty("default", out var defaults))
        {
            RequireObject(defaults, "default", DefaultKeys);
            threshold = ReadThreshold(defaults) ?? 0;
            maxFraction = ReadFraction(defaults) ?? 0.0;
        }

        var regions = ReadRegions(root, "regions");
        var ignore = ReadIgnore(root, "ignore");
        var shots = new Dictionary<string, (List<ToleranceRegion>, List<IgnoreRegion>)>(StringComparer.Ordinal);
        if (root.TryGetProperty("shots", out var shotsElement))
        {
            RequireObject(shotsElement, "shots", allowed: null);
            foreach (var shot in shotsElement.EnumerateObject())
            {
                RequireObject(shot.Value, $"shots.{shot.Name}", ShotKeys);
                shots[shot.Name] = (ReadRegions(shot.Value, "regions"), ReadIgnore(shot.Value, "ignore"));
            }
        }

        return new BaselineConfig(threshold, maxFraction, regions, ignore, shots);
    }

    public ShotTolerance ForShot(string shot)
    {
        var regions = new List<ToleranceRegion>(_regions);
        var ignore = new List<IgnoreRegion>(_ignore);
        if (_shots.TryGetValue(shot, out var extra))
        {
            regions.AddRange(extra.Regions);
            ignore.AddRange(extra.Ignore);
        }

        return new ShotTolerance(_threshold, _maxFraction, regions, ignore);
    }

    private static List<ToleranceRegion> ReadRegions(JsonElement parent, string property)
    {
        var list = new List<ToleranceRegion>();
        if (!parent.TryGetProperty(property, out var array))
        {
            return list;
        }

        RequireArray(array, property);
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            index++;
            RequireObject(item, $"{property}[{index}]", RegionKeys);
            list.Add(new ToleranceRegion(ReadName(item, $"region{index}"), ReadRect(item), ReadThreshold(item), ReadFraction(item)));
        }

        return list;
    }

    private static List<IgnoreRegion> ReadIgnore(JsonElement parent, string property)
    {
        var list = new List<IgnoreRegion>();
        if (!parent.TryGetProperty(property, out var array))
        {
            return list;
        }

        RequireArray(array, property);
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            index++;
            RequireObject(item, $"{property}[{index}]", IgnoreKeys);
            list.Add(new IgnoreRegion(ReadName(item, $"ignore{index}"), ReadRect(item)));
        }

        return list;
    }

    private static string ReadName(JsonElement item, string fallback) =>
        item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString()! : fallback;

    private static PixelBox ReadRect(JsonElement item)
    {
        if (!item.TryGetProperty("rect", out var rect) || rect.ValueKind != JsonValueKind.Array || rect.GetArrayLength() != 4)
        {
            throw new InvalidDataException("Each region needs \"rect\": [x, y, w, h].");
        }

        var values = rect.EnumerateArray().Select(value => value.GetInt32()).ToArray();
        if (values[2] <= 0 || values[3] <= 0)
        {
            throw new InvalidDataException("Region width and height must be positive.");
        }

        return new PixelBox(values[0], values[1], values[2], values[3]);
    }

    private static int? ReadThreshold(JsonElement item)
    {
        if (!item.TryGetProperty("channel_threshold", out var value))
        {
            return null;
        }

        var threshold = value.GetInt32();
        return threshold is >= 0 and <= 255 ? threshold : throw new InvalidDataException("channel_threshold must be 0-255.");
    }

    private static double? ReadFraction(JsonElement item)
    {
        if (!item.TryGetProperty("max_changed_fraction", out var value))
        {
            return null;
        }

        var fraction = value.GetDouble();
        return fraction is >= 0 and <= 1 ? fraction : throw new InvalidDataException("max_changed_fraction must be 0-1.");
    }

    private static void RequireObject(JsonElement element, string what, HashSet<string>? allowed)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException($"{what} must be a JSON object.");
        }

        if (allowed is null)
        {
            return;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                throw new InvalidDataException($"Unknown key '{property.Name}' in {what}.");
            }
        }
    }

    private static void RequireArray(JsonElement element, string what)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException($"{what} must be a JSON array.");
        }
    }
}

internal sealed record RegionResult(
    string Name,
    PixelBox? Box,
    int ComparedPixels,
    int ChangedPixels,
    int ChannelThreshold,
    double MaxChangedFraction,
    PixelBox? ChangedBounds)
{
    public double ChangedFraction => ComparedPixels == 0 ? 0.0 : (double)ChangedPixels / ComparedPixels;

    public bool Failed => ChangedFraction > MaxChangedFraction;
}

internal sealed record ComparisonResult(IReadOnlyList<RegionResult> Regions, string? SizeMismatch)
{
    public IReadOnlyList<RegionResult> Failing => Regions.Where(region => region.Failed).ToList();

    public bool Passed => SizeMismatch is null && Failing.Count == 0;

    public string Describe()
    {
        if (SizeMismatch is not null)
        {
            return SizeMismatch;
        }

        var builder = new StringBuilder();
        foreach (var region in Failing)
        {
            builder.AppendLine(CultureInfo.InvariantCulture,
                $"  {region.Name} {region.Box?.ToString() ?? "(frame)"}: {region.ChangedPixels} of {region.ComparedPixels} px changed ({region.ChangedFraction:P4} > {region.MaxChangedFraction:P4}, channel threshold {region.ChannelThreshold}), changes in {region.ChangedBounds}");
        }

        return builder.ToString();
    }
}

/// <summary>
/// Per-region masked comparison, matching <c>visual_check.py diff</c>: a pixel is changed when any
/// channel differs by more than the region's threshold; ignored regions are never compared;
/// pixels outside every named region form the implicit <c>frame</c> region with the default tolerance.
/// </summary>
internal static class VisualComparer
{
    public static ComparisonResult Compare(PixelImage expected, PixelImage actual, ShotTolerance tolerance)
    {
        if (expected.Width != actual.Width || expected.Height != actual.Height)
        {
            return new ComparisonResult([], string.Create(CultureInfo.InvariantCulture,
                $"  size: baseline {expected.Width}x{expected.Height}, actual {actual.Width}x{actual.Height}"));
        }

        int width = expected.Width, height = expected.Height;
        var maxDiff = new byte[width * height];
        for (var i = 0; i < maxDiff.Length; i++)
        {
            var o = i * 4;
            var d = Math.Max(
                Math.Max(Math.Abs(expected.Rgba[o] - actual.Rgba[o]), Math.Abs(expected.Rgba[o + 1] - actual.Rgba[o + 1])),
                Math.Max(Math.Abs(expected.Rgba[o + 2] - actual.Rgba[o + 2]), Math.Abs(expected.Rgba[o + 3] - actual.Rgba[o + 3])));
            maxDiff[i] = (byte)d;
        }

        var eligible = new bool[width * height];
        Array.Fill(eligible, true);
        foreach (var ignore in tolerance.Ignore)
        {
            Fill(eligible, width, ignore.Box.ClipTo(width, height), false);
        }

        var frame = (bool[])eligible.Clone();
        foreach (var region in tolerance.Regions)
        {
            Fill(frame, width, region.Box.ClipTo(width, height), false);
        }

        var results = new List<RegionResult>
        {
            Evaluate("frame", null, new PixelBox(0, 0, width, height), frame, maxDiff, width,
                tolerance.ChannelThreshold, tolerance.MaxChangedFraction)
        };
        foreach (var region in tolerance.Regions)
        {
            var clipped = region.Box.ClipTo(width, height);
            var threshold = region.ChannelThreshold ?? tolerance.ChannelThreshold;
            var maxFraction = region.MaxChangedFraction ?? tolerance.MaxChangedFraction;
            results.Add(clipped is { } area
                ? Evaluate(region.Name, region.Box, area, eligible, maxDiff, width, threshold, maxFraction)
                : new RegionResult(region.Name, region.Box, 0, 0, threshold, maxFraction, null));
        }

        return new ComparisonResult(results, null);
    }

    private static RegionResult Evaluate(string name, PixelBox? declared, PixelBox area, bool[] coverage, byte[] maxDiff,
        int width, int threshold, double maxFraction)
    {
        int compared = 0, changed = 0;
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (var y = area.Y; y < area.Bottom; y++)
        {
            for (var x = area.X; x < area.Right; x++)
            {
                var index = (y * width) + x;
                if (!coverage[index])
                {
                    continue;
                }

                compared++;
                if (maxDiff[index] > threshold)
                {
                    changed++;
                    minX = Math.Min(minX, x);
                    minY = Math.Min(minY, y);
                    maxX = Math.Max(maxX, x);
                    maxY = Math.Max(maxY, y);
                }
            }
        }

        PixelBox? bounds = changed > 0 ? new PixelBox(minX, minY, maxX - minX + 1, maxY - minY + 1) : null;
        return new RegionResult(name, declared, compared, changed, threshold, maxFraction, bounds);
    }

    private static void Fill(bool[] mask, int width, PixelBox? box, bool value)
    {
        if (box is not { } area)
        {
            return;
        }

        for (var y = area.Y; y < area.Bottom; y++)
        {
            Array.Fill(mask, value, (y * width) + area.X, area.Width);
        }
    }
}
