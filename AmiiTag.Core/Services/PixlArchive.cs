using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AmiiTag.Bluetooth.Devices;
using AmiiTag.Tags;

namespace AmiiTag.Core.Services;

/// <summary>
/// A folder from a Pixl.js or Flashiibo Pro as a zip, keeping what the device stores with each file and folder
/// (<see cref="PixlFileMeta"/>), and read back for a restore.
/// </summary>
/// <remarks>
/// <para>The metadata goes in two places. The archive comment holds a small JSON manifest, which is what a restore reads,
/// so it works wherever the zip was made: { "amiitag": 1, "entries": { "path": { "f": flags, "n": "notes", "id":
/// "amiibo ID" } } } (only what's set; a file's amiibo ID only when it isn't the one in the file, since a restore reads
/// that from the file). A manifest too big for a comment (64 KB) goes in <see cref="ManifestFileName"/> instead.</para>
/// <para>For other tools, each entry also gets the DOS attributes (01 read-only, 02 hidden, 04 system, 10 folder) and its
/// notes as the entry comment. Extractors only reliably read those attributes from zips made on Windows; zips without
/// a manifest are restored from them all the same.</para>
/// </remarks>
public static class PixlArchive
{
    public const string ManifestFileName = ".amiitag-meta.json";

    private const int MaxCommentBytes = ushort.MaxValue;

    private const byte DosReadOnly = 0x01;
    private const byte DosHidden = 0x02;
    private const byte DosSystem = 0x04;
    private const byte DosDirectory = 0x10;

    /// <summary>
    /// Files a restore leaves out: what operating systems add to folders and zips.
    /// </summary>
    private static readonly HashSet<string> JunkNames = new(StringComparer.OrdinalIgnoreCase) { ".DS_Store", "Thumbs.db", "desktop.ini" };

    /// <summary>
    /// One file or folder in an archive.
    /// </summary>
    /// <param name="Path">Its path inside the archive ("amiibo/link.bin"; folders without a trailing slash).</param>
    /// <param name="Data">The file's contents; null for a folder.</param>
    public sealed record Item(string Path, byte[]? Data, PixlFileMeta Meta)
    {
        public bool IsFolder => Data == null;
    }

    /// <summary>
    /// Writes the items (folders and files, in any order) as a zip.
    /// </summary>
    public static byte[] Create(IReadOnlyList<Item> items)
    {
        var manifest = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var item in items.OrderBy(i => i.IsFolder ? 0 : 1))
            {
                var entry = archive.CreateEntry(item.IsFolder ? item.Path.TrimEnd('/') + "/" : item.Path,
                    item.IsFolder ? CompressionLevel.NoCompression : CompressionLevel.Optimal);
                // The low byte (DOS attributes); the rest (Unix permissions, where .NET sets them) stays.
                entry.ExternalAttributes = (entry.ExternalAttributes & unchecked((int)0xFFFFFF00)) | DosAttributes(item.Meta, item.IsFolder);
                if (!string.IsNullOrEmpty(item.Meta.Notes))
                {
                    entry.Comment = item.Meta.Notes;
                }

                if (ManifestEntry(item) is { } recorded)
                {
                    manifest[item.Path.TrimEnd('/')] = recorded;
                }

                if (item.Data != null)
                {
                    using var stream = entry.Open();
                    stream.Write(item.Data);
                }
            }

            if (manifest.Count > 0)
            {
                var json = JsonSerializer.Serialize(new Dictionary<string, object> { ["amiitag"] = 1, ["entries"] = manifest });
                if (Encoding.UTF8.GetByteCount(json) <= MaxCommentBytes)
                {
                    archive.Comment = json;
                }
                else
                {
                    using var stream = archive.CreateEntry(ManifestFileName, CompressionLevel.Optimal).Open();
                    stream.Write(Encoding.UTF8.GetBytes(json));
                }
            }
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// What's in a zip, ready to upload: its files and folders with their metadata (from the manifest, else the DOS
    /// attributes and entry comments). Files the devices can't take aren't filtered here.
    /// </summary>
    /// <exception cref="InvalidDataException">It isn't a zip.</exception>
    public static IReadOnlyList<Item> Read(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip, writable: false), ZipArchiveMode.Read);
        var manifest = ParseManifest(archive.Comment)
                       ?? (archive.GetEntry(ManifestFileName) is { } file ? ParseManifest(ReadText(file)) : null);

        var items = new List<Item>();
        var seenFolders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            var path = entry.FullName.Replace('\\', '/').Trim('/');
            if (path.Length == 0 || path == ManifestFileName || path.Split('/').Any(p => p is "." or ".." || p == "__MACOSX") ||
                JunkNames.Contains(Path.GetFileName(path)))
            {
                continue;
            }

            var isFolder = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            var meta = manifest != null
                ? manifest.GetValueOrDefault(path, PixlFileMeta.Empty)
                : FromDosAttributes(entry.ExternalAttributes, isFolder) with { Notes = string.IsNullOrWhiteSpace(entry.Comment) ? null : entry.Comment };
            if (isFolder)
            {
                if (seenFolders.Add(path))
                {
                    items.Add(new Item(path, null, meta));
                }

                continue;
            }

            using var stream = entry.Open();
            using var data = new MemoryStream((int)Math.Min(entry.Length, int.MaxValue));
            stream.CopyTo(data);
            items.Add(new Item(path, data.ToArray(), meta));
        }

        return items;
    }

    /// <summary>
    /// The uncompressed size of a zip's files, without extracting them (to check it fits first).
    /// </summary>
    public static long UncompressedSize(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip, writable: false), ZipArchiveMode.Read);
        return archive.Entries.Where(e => !e.FullName.EndsWith('/')).Sum(e => e.Length);
    }

    /// <summary>
    /// True if a file is a zip (by its signature).
    /// </summary>
    public static bool IsZip(ReadOnlySpan<byte> data) => data.Length >= 4 && data[0] == (byte)'P' && data[1] == (byte)'K' && data[2] is 3 or 5;

    public static int DosAttributes(PixlFileMeta meta, bool folder) =>
        (meta.ReadOnly ? DosReadOnly : 0) | (meta.Hidden ? DosHidden : 0) | (meta.System ? DosSystem : 0) | (folder ? DosDirectory : 0);

    public static PixlFileMeta FromDosAttributes(int attributes, bool folder) => new(
        Hidden: (attributes & DosHidden) != 0,
        ReadOnly: !folder && (attributes & DosReadOnly) != 0,
        System: (attributes & DosSystem) != 0);

    private static Dictionary<string, object>? ManifestEntry(Item item)
    {
        var entry = new Dictionary<string, object>();
        if (item.Meta.Flags != 0)
        {
            entry["f"] = (int)item.Meta.Flags;
        }

        if (!string.IsNullOrEmpty(item.Meta.Notes))
        {
            entry["n"] = item.Meta.Notes!;
        }

        // A restore reads a file's amiibo ID from the file: only one that differs needs recording.
        if (item.Meta.AmiiboId is { } id && !string.Equals(id, IdInFile(item.Data), StringComparison.OrdinalIgnoreCase))
        {
            entry["id"] = id;
        }

        return entry.Count > 0 ? entry : null;
    }

    /// <summary>
    /// The amiibo ID in a file's contents, if it's an amiibo.
    /// </summary>
    public static string? IdInFile(byte[]? data) =>
        data != null && TagDump.TryCreate(data, out var dump) && dump is { HasAmiiboId: true } ? dump.AmiiboIdHex.ToLowerInvariant() : null;

    private static Dictionary<string, PixlFileMeta>? ParseManifest(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || !json.TrimStart().StartsWith('{'))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!root.TryGetProperty("amiitag", out var version) || version.ValueKind != JsonValueKind.Number ||
                !root.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var result = new Dictionary<string, PixlFileMeta>(StringComparer.Ordinal);
            foreach (var property in entries.EnumerateObject())
            {
                var value = property.Value;
                var flags = value.TryGetProperty("f", out var f) && f.TryGetByte(out var b) ? b : (byte)0;
                var notes = value.TryGetProperty("n", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                var id = value.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
                result[property.Name.Trim('/')] = new PixlFileMeta(notes, AmiiboId: id is { Length: 16 } ? id.ToLowerInvariant() : null).WithFlags(flags);
            }

            return result;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ReadText(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
