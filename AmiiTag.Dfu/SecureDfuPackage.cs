using System.IO.Compression;
using System.Text.Json;

namespace AmiiTag.Dfu;

/// <summary>
/// One image of a DFU package: its init packet (the .dat, with the version, hardware and signature checks) and the
/// image itself (the .bin).
/// </summary>
/// <param name="Type">The manifest's name for it: application, softdevice, bootloader or softdevice_bootloader.</param>
public sealed record SecureDfuImage(string Type, string InitFile, string ImageFile, byte[] InitData, byte[] ImageData)
{
    public bool IsApplication => Type == SecureDfuPackage.ApplicationType;
}

/// <summary>
/// A Nordic DFU package (the .zip nrfutil makes): manifest.json naming an init packet and an image for each part.
/// </summary>
/// <remarks>Ported from SecureDfuPackage.ts (ntag215-puck.js), after thegecko/web-bluetooth-dfu.</remarks>
public sealed class SecureDfuPackage
{
    public const string ManifestName = "manifest.json";
    public const string ApplicationType = "application";

    /// <summary>
    /// The parts that replace the SoftDevice or bootloader, sent before the application.
    /// </summary>
    public static IReadOnlyList<string> BaseTypes { get; } = ["softdevice", "bootloader", "softdevice_bootloader"];

    private SecureDfuPackage(SecureDfuImage? baseImage, SecureDfuImage? appImage)
    {
        BaseImage = baseImage;
        AppImage = appImage;
    }

    public SecureDfuImage? BaseImage { get; }

    public SecureDfuImage? AppImage { get; }

    /// <summary>
    /// What to send, in order: the SoftDevice/bootloader (the device then restarts into the new bootloader, still waiting
    /// for an update), then the application.
    /// </summary>
    public IReadOnlyList<SecureDfuImage> Images => new[] { BaseImage, AppImage }.OfType<SecureDfuImage>().ToList();

    public long TotalBytes => Images.Sum(i => (long)i.ImageData.Length);

    /// <summary>
    /// Reads a DFU package. A zip without a manifest of its own that holds exactly one DFU package (a Pixl.js release,
    /// which also has hex files for a wired flash) is read through to that package.
    /// </summary>
    /// <exception cref="InvalidDataException">It isn't a DFU package.</exception>
    public static SecureDfuPackage Load(byte[] zip)
    {
        using var archive = OpenZip(zip);
        if (FindManifest(archive) is { } manifest)
        {
            return Load(archive, manifest);
        }

        var nested = new List<byte[]>();
        foreach (var entry in archive.Entries.Where(e => e.FullName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
        {
            var data = ReadEntry(entry);
            try
            {
                using var inner = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
                if (FindManifest(inner) != null)
                {
                    nested.Add(data);
                }
            }
            catch (InvalidDataException)
            {
            }
        }

        return nested.Count switch
        {
            1 => Load(nested[0]),
            0 => throw new InvalidDataException("This isn't a firmware update package: it has no manifest.json."),
            _ => throw new InvalidDataException("This zip holds more than one firmware update package. Choose the one for your device instead."),
        };
    }

    private static ZipArchive OpenZip(byte[] zip)
    {
        try
        {
            return new ZipArchive(new MemoryStream(zip, writable: false), ZipArchiveMode.Read);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException("This isn't a firmware update package (it isn't a zip file).", ex);
        }
    }

    /// <summary>
    /// manifest.json at the top, or in the only folder it's in (a zip of a folder).
    /// </summary>
    private static ZipArchiveEntry? FindManifest(ZipArchive archive)
    {
        var manifests = archive.Entries
            .Where(e => Path.GetFileName(Normalize(e.FullName)).Equals(ManifestName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => Normalize(e.FullName).Count(c => c == '/'))
            .ToList();
        return manifests.FirstOrDefault();
    }

    private static SecureDfuPackage Load(ZipArchive archive, ZipArchiveEntry manifestEntry)
    {
        var folder = Normalize(manifestEntry.FullName);
        folder = folder.Contains('/') ? folder[..(folder.LastIndexOf('/') + 1)] : string.Empty;

        JsonElement manifest;
        try
        {
            using var document = JsonDocument.Parse(ReadEntry(manifestEntry));
            if (!document.RootElement.TryGetProperty("manifest", out var element) || element.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("The package's manifest.json has no \"manifest\" object.");
            }

            manifest = element.Clone();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The package's manifest.json isn't valid JSON.", ex);
        }

        SecureDfuImage? Read(params string[] types)
        {
            foreach (var type in types)
            {
                if (!manifest.TryGetProperty(type, out var part) || part.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var bin = part.TryGetProperty("bin_file", out var b) ? b.GetString() : null;
                var dat = part.TryGetProperty("dat_file", out var d) ? d.GetString() : null;
                if (string.IsNullOrEmpty(bin) || string.IsNullOrEmpty(dat))
                {
                    throw new InvalidDataException($"The package's {type} entry doesn't name its files.");
                }

                return new SecureDfuImage(type, dat, bin, ReadFile(archive, folder + dat), ReadFile(archive, folder + bin));
            }

            return null;
        }

        var package = new SecureDfuPackage(Read([.. BaseTypes]), Read(ApplicationType));
        if (package.Images.Count == 0)
        {
            throw new InvalidDataException("The package's manifest doesn't list an application, SoftDevice or bootloader.");
        }

        return package;
    }

    private static byte[] ReadFile(ZipArchive archive, string path)
    {
        var entry = archive.Entries.FirstOrDefault(e => Normalize(e.FullName) == path) ??
                    archive.Entries.FirstOrDefault(e => string.Equals(Normalize(e.FullName), path, StringComparison.OrdinalIgnoreCase)) ??
                    throw new InvalidDataException($"The package is missing {path}.");
        return ReadEntry(entry);
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');
}
