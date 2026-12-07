using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Launcher.Catalog;
using Launcher.Core.Installations;

namespace Launcher.Installers;

internal static class BepInExDoorstopConfiguration
{
    private const string ConfigurationPath = "doorstop_config.ini";
    private const int MaxConfigurationBytes = 16 * 1024;
    private static readonly UTF8Encoding Encoding = new(false, true);

    public static MemoryStream? PrepareArchive(
        InstallationPlan plan,
        ZipArchive verifiedArchive,
        byte[] verifiedPackage,
        CancellationToken cancellationToken)
    {
        var backup = plan.Operations.SingleOrDefault(operation =>
            operation.Kind == InstallationOperationKind.BackupFile && operation.Path == ConfigurationPath);
        if (backup is null)
        {
            return null;
        }

        var original = plan.Backups[backup.Sequence];
        var length = original.Describe().Length;
        RequireBoundedLength(length);
        var bytes = new byte[(int)length];
        var offset = 0;
        while (offset < bytes.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = original.Read(bytes.AsSpan(offset), offset);
            if (read == 0)
            {
                throw new InstallationRejectedException("The existing Doorstop configuration could not be read completely.");
            }

            offset += read;
        }

        var setting = FindSearchPath(Decode(bytes), allowLegacy: true);
        if (setting is null)
        {
            return null;
        }

        var path = setting.Value.Value;
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"')
        {
            path = path[1..^1];
        }

        if (path.Length == 0)
        {
            return null;
        }

        path = path.Replace('\\', '/');
        if (!PackagePath.IsValid(path) || path.IndexOfAny([';', '%', '#']) >= 0)
        {
            throw new InstallationRejectedException(
                "The existing Mono search path must be a single game-relative directory; absolute paths, lists, and expressions cannot be migrated.");
        }

        try
        {
            if (plan.Directories.Open(path) is null)
            {
                throw new InstallationRejectedException("The existing Mono search path directory is missing; nothing was changed.");
            }
        }
        catch (InstallationFileSystemException exception) when (
            exception.Kind is FileSystemErrorKind.ReparsePoint or FileSystemErrorKind.WrongKind)
        {
            throw new InstallationRejectedException("The existing Mono search path is not a safe directory inside the game; nothing was changed.");
        }

        var operationIndex = plan.Operations.FindIndex(operation =>
            operation.Kind == InstallationOperationKind.PlaceFile && operation.Path == ConfigurationPath);
        var operation = plan.Operations[operationIndex];
        var file = plan.Placements[operation.Sequence];
        var entry = verifiedArchive.GetEntry(file.Source)
            ?? throw new InstallationRejectedException("The pinned Doorstop configuration is missing.");
        RequireBoundedLength(entry.Length);
        var pinnedBytes = new byte[(int)entry.Length];
        using (var input = entry.Open())
        {
            input.ReadExactly(pinnedBytes);
        }

        var pinnedText = Decode(pinnedBytes);
        var destination = FindSearchPath(pinnedText, allowLegacy: false)
            ?? throw new InstallationRejectedException("The pinned Doorstop configuration cannot preserve the existing Mono search path.");
        var configured = Encoding.GetBytes(
            pinnedText[..destination.Start] + " " + path.Replace('/', '\\')
            + pinnedText[(destination.Start + destination.Length)..]);
        RequireBoundedLength(configured.Length);
        cancellationToken.ThrowIfCancellationRequested();

        // Derive only this config entry after validating the original package pin.
        // Journal the derived bytes, while retaining the untouched original config.
        var stream = new MemoryStream(verifiedPackage.Length + configured.Length);
        try
        {
            stream.Write(verifiedPackage);
            stream.Position = 0;
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
            using (var output = archive.GetEntry(file.Source)!.Open())
            {
                output.SetLength(0);
                output.Write(configured);
            }

            var sha256 = Convert.ToHexStringLower(SHA256.HashData(configured));
            plan.Placements[operation.Sequence] = file with { SizeBytes = configured.Length, Sha256 = sha256 };
            plan.Operations[operationIndex] = operation with { SizeBytes = configured.Length, Sha256 = sha256 };
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static void RequireBoundedLength(long length)
    {
        if (length is < 0 or > MaxConfigurationBytes)
        {
            throw new InstallationRejectedException("Doorstop configurations larger than 16 KiB cannot be migrated safely.");
        }
    }

    private static string Decode(byte[] bytes)
    {
        try
        {
            var text = Encoding.GetString(bytes);
            if (text.Any(character => char.IsControl(character) && character is not '\r' and not '\n' and not '\t'))
            {
                throw new InstallationRejectedException("The Doorstop configuration contains unsupported control characters.");
            }

            return text;
        }
        catch (DecoderFallbackException)
        {
            throw new InstallationRejectedException("The Doorstop configuration must use UTF-8 text to migrate its Mono search path.");
        }
    }

    private static (string Value, int Start, int Length)? FindSearchPath(string text, bool allowLegacy)
    {
        (string Value, int Start, int Length)? found = null;
        var section = string.Empty;
        var offset = 0;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimStart('\uFEFF').Trim();
            if (line.StartsWith('['))
            {
                var closing = line.IndexOf(']');
                if (closing < 1)
                {
                    throw new InstallationRejectedException("The Doorstop configuration has an unsupported section header.");
                }

                section = line[1..closing].Trim();
                var trailer = line[(closing + 1)..].Trim();
                if (section.Length == 0 || (trailer.Length > 0 && trailer[0] is not ';' and not '#'))
                {
                    throw new InstallationRejectedException("The Doorstop configuration has an unsupported section header.");
                }
            }
            else if (line.Length > 0 && line[0] is not '#' and not ';')
            {
                var separator = rawLine.IndexOf('=');
                if (separator >= 0)
                {
                    var key = rawLine[..separator].Trim();
                    if ((section.Equals("UnityMono", StringComparison.OrdinalIgnoreCase)
                            && key.Equals("dll_search_path_override", StringComparison.OrdinalIgnoreCase))
                        || (allowLegacy && section.Equals("UnityDoorstop", StringComparison.OrdinalIgnoreCase)
                            && key.Equals("dllSearchPathOverride", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (found is not null)
                        {
                            throw new InstallationRejectedException("The Doorstop configuration has ambiguous Mono search path settings.");
                        }

                        var length = rawLine.TrimEnd('\r').Length - separator - 1;
                        found = (rawLine.Substring(separator + 1, length).Trim(), offset + separator + 1, length);
                    }
                }
            }

            offset += rawLine.Length + 1;
        }

        return found;
    }
}
