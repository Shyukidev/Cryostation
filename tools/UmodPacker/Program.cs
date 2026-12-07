using Launcher.Catalog;

namespace Launcher.UmodPacker;

/// <summary>
/// <c>pack --spec &lt;pack-spec.json&gt; --out &lt;package.umod&gt; [--force] [--allow-outside-inputs]</c>:
/// writes a UMOD package and prints its size and SHA-256 for the catalog release. Offline; it signs and
/// uploads nothing.
/// </summary>
internal static class Program
{
    internal const int Success = 0;
    internal const int Failure = 1;
    internal const int Usage = 2;

    private static int Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        return Run(args, Console.Out, Console.Error, cancellation.Token);
    }

    internal static int Run(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken) =>
        Run(args, output, error, PackageInspectionLimits.Default, cancellationToken);

    internal static int Run(
        string[] args, TextWriter output, TextWriter error, PackageInspectionLimits limits, CancellationToken cancellationToken) =>
        Run(args, output, error, new UmodPacker(limits), cancellationToken);

    internal static int Run(string[] args, TextWriter output, TextWriter error, UmodPacker packer, CancellationToken cancellationToken)
    {
        if (args.Length == 0 || args[0] != "pack"
            || !TryParseOptions(args[1..], out var options, out var force, out var allowOutsideInputs)
            || !options.TryGetValue("spec", out var specPath) || !options.TryGetValue("out", out var outputPath))
        {
            return PrintUsage(error);
        }

        try
        {
            var spec = PackSpecReader.Read(specPath);
            var result = packer.Pack(spec, outputPath, force, allowOutsideInputs, output, cancellationToken);
            var patchers = result.Manifest.Files.Count(file => file.Root == UmodFileRoot.Patchers);
            output.WriteLine($"Packed {result.Manifest.ModId} {result.Manifest.Version}: {result.OutputPath}");
            output.WriteLine($"schemaVersion: {result.Manifest.SchemaVersion}");
            output.WriteLine($"files: {result.Manifest.Files.Count} ({patchers} under patchers)");
            output.WriteLine($"inspector: accepted by the launcher's UmodPackageInspector");
            output.WriteLine($"sizeBytes: {result.SizeBytes}");
            output.WriteLine($"sha256: {result.Sha256}");
            return Success;
        }
        catch (OperationCanceledException)
        {
            error.WriteLine("error: cancelled; no package was written.");
            return Failure;
        }
        catch (PackingException exception)
        {
            error.WriteLine($"error: {exception.Message}");
            return Failure;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"error: {exception.Message}");
            return Failure;
        }
    }

    private static bool TryParseOptions(
        string[] args, out Dictionary<string, string> options, out bool force, out bool allowOutsideInputs)
    {
        options = new Dictionary<string, string>(StringComparer.Ordinal);
        force = false;
        allowOutsideInputs = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--force" when !force:
                    force = true;
                    break;
                case InputLocation.AllowOutsideOption when !allowOutsideInputs:
                    allowOutsideInputs = true;
                    break;
                case "--spec" or "--out" when i + 1 < args.Length && options.TryAdd(args[i][2..], args[i + 1]):
                    i++;
                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    private static int PrintUsage(TextWriter error)
    {
        error.WriteLine(
            "usage: cryostation-umod-packer pack --spec <pack-spec.json> --out <package.umod> [--force] [--allow-outside-inputs]");
        error.WriteLine("Writes a reproducible UMOD package (docs/MOD_FORMAT.md, \"Authoring packages\") and checks it");
        error.WriteLine("with the launcher's own package inspector. The output folder must exist; --force replaces an existing file.");
        error.WriteLine("Input files must lie in the spec's folder (links resolved); --allow-outside-inputs lifts only that rule.");
        return Usage;
    }
}
