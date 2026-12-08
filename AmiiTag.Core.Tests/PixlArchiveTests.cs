using System.IO.Compression;
using System.Text;
using AmiiTag.Bluetooth.Devices;
using AmiiTag.Core.Services;
using Xunit;

namespace AmiiTag.Core.Tests;

public class PixlArchiveTests
{
    [Fact]
    public void PropertiesSurviveARoundTrip()
    {
        var items = new List<PixlArchive.Item>
        {
            new("saves", null, new PixlFileMeta(Hidden: true, System: true)),
            new("empty", null, PixlFileMeta.Empty),
            new("saves/link.bin", [1, 2, 3], new PixlFileMeta("Main save", ReadOnly: true, AmiiboId: "01000000034c0902")),
            new("plain.txt", Encoding.UTF8.GetBytes("hi"), PixlFileMeta.Empty),
        };

        var read = PixlArchive.Read(PixlArchive.Create(items));

        Assert.Equal(items.Select(i => (i.Path, i.IsFolder, i.Meta)).OrderBy(i => i.Path),
            read.Select(i => (i.Path, i.IsFolder, i.Meta)).OrderBy(i => i.Path));
        Assert.Equal(new byte[] { 1, 2, 3 }, read.Single(i => i.Path == "saves/link.bin").Data);
    }

    [Fact]
    public void ManifestIsTheArchiveCommentAndAttributesAreSetForOtherTools()
    {
        var zip = PixlArchive.Create([new("a.bin", [0], new PixlFileMeta("Note", Hidden: true, ReadOnly: true))]);

        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        Assert.StartsWith("{", archive.Comment);
        Assert.Contains("\"amiitag\":1", archive.Comment);
        Assert.Null(archive.GetEntry(PixlArchive.ManifestFileName));

        var entry = archive.GetEntry("a.bin")!;
        Assert.Equal(0x03, entry.ExternalAttributes & 0xFF);
        Assert.Equal("Note", entry.Comment);
    }

    [Fact]
    public void ZipWithoutAManifestIsReadFromItsAttributes()
    {
        // A zip from another tool: hidden + system (DOS 02 | 04) and a comment on the entry.
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("folder/b.bin");
            entry.ExternalAttributes = (entry.ExternalAttributes & unchecked((int)0xFFFFFF00)) | 0x06;
            entry.Comment = "From elsewhere";
            using (var stream = entry.Open())
            {
                stream.Write([9]);
            }

            archive.CreateEntry("__MACOSX/folder/._b.bin");
            archive.CreateEntry("folder/.DS_Store");
        }

        var item = Assert.Single(PixlArchive.Read(buffer.ToArray()));

        Assert.Equal("folder/b.bin", item.Path);
        Assert.True(item.Meta is { Hidden: true, System: true, ReadOnly: false, Notes: "From elsewhere" });
    }

    [Fact]
    public void RecognisesZips()
    {
        Assert.True(PixlArchive.IsZip(PixlArchive.Create([])));
        Assert.False(PixlArchive.IsZip([0x01, 0x02, 0x03, 0x04]));
    }
}
