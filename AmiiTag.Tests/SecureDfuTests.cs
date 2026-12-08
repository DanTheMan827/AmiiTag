using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using AmiiTag.Bluetooth;
using AmiiTag.Bluetooth.Devices;
using AmiiTag.Dfu;
using AmiiTag.Dfu.Firmware;

namespace AmiiTag.Tests;

public class SecureDfuTests
{
    [Fact]
    public void Crc32MatchesTheStandardCheckValue()
    {
        Assert.Equal(0xCBF43926u, Crc32.Compute(Encoding.ASCII.GetBytes("123456789")));
        Assert.Equal(Crc32.Compute(Encoding.ASCII.GetBytes("123456789")),
            Crc32.Append(Crc32.Compute(Encoding.ASCII.GetBytes("1234")), Encoding.ASCII.GetBytes("56789")));
    }

    [Fact]
    public void PackageReadsTheApplication()
    {
        var init = Bytes(140, 1);
        var image = Bytes(10_000, 2);
        var package = SecureDfuPackage.Load(DfuZip(init, image));

        Assert.Null(package.BaseImage);
        Assert.NotNull(package.AppImage);
        Assert.Equal(init, package.AppImage!.InitData);
        Assert.Equal(image, package.AppImage.ImageData);
        Assert.Single(package.Images);
    }

    [Fact]
    public void PackageSendsTheBootloaderBeforeTheApplication()
    {
        var zip = Zip(
            ("manifest.json", Encoding.UTF8.GetBytes("""
                {"manifest":{"application":{"bin_file":"app.bin","dat_file":"app.dat"},
                             "softdevice_bootloader":{"bin_file":"sd_bl.bin","dat_file":"sd_bl.dat"}}}
                """)),
            ("app.bin", Bytes(10, 1)), ("app.dat", Bytes(4, 2)), ("sd_bl.bin", Bytes(12, 3)), ("sd_bl.dat", Bytes(5, 4)));

        var package = SecureDfuPackage.Load(zip);

        Assert.Equal(new[] { "softdevice_bootloader", "application" }, package.Images.Select(i => i.Type));
        Assert.Equal(22, package.TotalBytes);
    }

    [Fact]
    public void PackageIsFoundInsideAPixlRelease()
    {
        // A Pixl.js release: hex files and readme beside the DFU package.
        var inner = DfuZip(Bytes(8, 1), Bytes(100, 2));
        var release = Zip(("pixljs.hex", Bytes(50, 3)), ("fw_readme.txt", Bytes(5, 4)), ("pixjs_ota_v123.zip", inner));

        var package = SecureDfuPackage.Load(release);

        Assert.Equal(Bytes(100, 2), package.AppImage!.ImageData);
    }

    [Fact]
    public void PackageInAFolderIsRead()
    {
        var zip = Zip(
            ("fw/manifest.json", Encoding.UTF8.GetBytes("""{"manifest":{"application":{"bin_file":"a.bin","dat_file":"a.dat"}}}""")),
            ("fw/a.bin", Bytes(10, 1)), ("fw/a.dat", Bytes(4, 2)));

        Assert.Equal(Bytes(10, 1), SecureDfuPackage.Load(zip).AppImage!.ImageData);
    }

    [Fact]
    public void ZipWithoutAPackageIsRefused()
    {
        Assert.Throws<InvalidDataException>(() => SecureDfuPackage.Load(Zip(("readme.txt", Bytes(5, 1)))));
        Assert.Throws<InvalidDataException>(() => SecureDfuPackage.Load(Bytes(100, 1)));
    }

    [Theory]
    [InlineData(247, 12)]
    [InlineData(0, 12)]
    [InlineData(185, 0)]
    public async Task UpdateSendsTheInitPacketAndImage(int mtu, int prn)
    {
        var init = Bytes(141, 7);
        var image = Bytes(9_000, 9);
        var bootloader = new SimulatedDfuBootloader { Mtu = mtu };

        using (var client = await SecureDfuClient.OpenAsync(bootloader, packetReceiptInterval: prn))
        {
            Assert.Equal(mtu > 23 ? Math.Min(mtu - 3, 244) : 20, client.PacketSize);
            var reports = new List<TransferProgress>();
            Assert.True(await client.SendImageAsync(Image(init, image), new Relay(reports.Add)));
            Assert.Equal(image.Length, reports[^1].Current);
            Assert.Equal(image.Length, reports[^1].Total);
        }

        Assert.Equal(init, bootloader.ExecutedInit);
        Assert.Equal(image, bootloader.Image.ToArray());
        Assert.Equal(prn, bootloader.Prn);
        Assert.Equal(3, bootloader.DataObjectsExecuted);
        Assert.True(bootloader.PacketSizes.All(s => s <= (mtu > 23 ? mtu - 3 : 20)));
        Assert.False(bootloader.IsConnected);
    }

    [Fact]
    public async Task DamagedObjectIsSentAgain()
    {
        var image = Bytes(5_000, 3);
        var bootloader = new SimulatedDfuBootloader { CorruptPacketNumber = 5 };

        using var client = await SecureDfuClient.OpenAsync(bootloader);
        await client.SendImageAsync(Image(Bytes(20, 1), image));

        Assert.Equal(image, bootloader.Image.ToArray());
    }

    [Fact]
    public async Task FirmwareForOtherHardwareIsTurnedDownBeforeTheImage()
    {
        var bootloader = new SimulatedDfuBootloader { InitError = DfuException.ExtHardwareVersion };

        using var client = await SecureDfuClient.OpenAsync(bootloader);
        var error = await Assert.ThrowsAsync<DfuException>(() => client.SendImageAsync(Image(Bytes(20, 1), Bytes(5_000, 2))));

        Assert.True(error.IsWrongHardware);
        Assert.Empty(bootloader.Image);
        Assert.Equal(0, bootloader.DataPackets);
    }

    [Fact]
    public async Task UpdaterSendsEachImageOverANewConnection()
    {
        var zip = Zip(
            ("manifest.json", Encoding.UTF8.GetBytes("""
                {"manifest":{"application":{"bin_file":"app.bin","dat_file":"app.dat"},
                             "bootloader":{"bin_file":"bl.bin","dat_file":"bl.dat"}}}
                """)),
            ("app.bin", Bytes(6_000, 1)), ("app.dat", Bytes(30, 2)), ("bl.bin", Bytes(3_000, 3)), ("bl.dat", Bytes(31, 4)));
        var package = SecureDfuPackage.Load(zip);
        var bootloaders = new List<SimulatedDfuBootloader>();
        var reports = new List<TransferProgress>();

        await SecureDfuUpdater.UpdateAsync(package, (index, _) =>
        {
            var bootloader = new SimulatedDfuBootloader();
            bootloaders.Add(bootloader);
            return Task.FromResult<IBleConnection>(bootloader);
        }, new Relay(reports.Add));

        Assert.Equal(2, bootloaders.Count);
        Assert.Equal(Bytes(3_000, 3), bootloaders[0].Image.ToArray());
        Assert.Equal(Bytes(6_000, 1), bootloaders[1].Image.ToArray());
        Assert.Equal(9_000, reports[^1].Current);
        Assert.Equal(9_000, reports[^1].Total);
    }

    [Fact]
    public void BootloadersAreRecognised()
    {
        Assert.True(SecureDfu.IsBootloader(new BleDeviceInfo("1", "pixl dfu", [])));
        Assert.True(SecureDfu.IsBootloader(new BleDeviceInfo("2", "Flashiibo DFU", [])));
        Assert.True(SecureDfu.IsBootloader(new BleDeviceInfo("6", "Flashiibo 3 DFU", [])));
        Assert.True(SecureDfu.IsBootloader(new BleDeviceInfo("3", null, [BleUuids.SecureDfuService])));
        Assert.False(SecureDfu.IsBootloader(new BleDeviceInfo("4", "Pixl.js", [])));
        Assert.False(SecureDfu.IsBootloader(new BleDeviceInfo("5", "Flashiibo Pro", [BleUuids.NordicUartService])));
    }

    // ---------------------------------------------------------------- Catalog

    private const string FlashiiboConfig = """
        {
            "pro2": [
                { "version": "26.10.4", "url": "https://www.flashiibo.com/downloads/firmware/Pro_Firmware_OTA_26.10.4.zip", "sha256": "aa",
                  "gen3_url": "https://www.flashiibo.com/downloads/firmware/Pro_Gen3_Firmware_OTA_26.10.4.zip", "gen3_sha256": "bb" },
                { "version": "26.12.4", "url": "https://www.flashiibo.com/downloads/firmware/Pro_Firmware_OTA_26.12.4.zip", "sha256": "cc",
                  "gen3_url": "https://www.flashiibo.com/downloads/firmware/Pro_Gen3_Firmware_OTA_26.12.4.zip", "gen3_sha256": "dd" },
                { "version": "26.6.28", "url": "https://www.flashiibo.com/downloads/firmware/Pro_Firmware_OTA_26.6.28.zip", "sha256": "ee" }
            ],
            "fob2": [ { "version": "2.0.5", "url": "https://www.flashiibo.com/downloads/firmware/Fob-Firmware-2.0.5-OTA.zip" } ]
        }
        """;

    [Fact]
    public void FlashiiboProReleasesAreNewestFirst()
    {
        var releases = FirmwareCatalog.ParseFlashiiboConfig(Encoding.UTF8.GetBytes(FlashiiboConfig), FirmwareProduct.FlashiiboPro);

        Assert.Equal(new[] { "26.12.4", "26.10.4", "26.6.28" }, releases.Select(r => r.Version));
        Assert.Equal("cc", releases[0].Sha256);
        Assert.EndsWith("Pro_Firmware_OTA_26.12.4.zip", releases[0].DownloadUrl.AbsoluteUri);
    }

    [Fact]
    public void FlashiiboGen3ReleasesOnlyIncludeGen3Builds()
    {
        var releases = FirmwareCatalog.ParseFlashiiboConfig(Encoding.UTF8.GetBytes(FlashiiboConfig), FirmwareProduct.FlashiiboProGen3);

        Assert.Equal(new[] { "26.12.4", "26.10.4" }, releases.Select(r => r.Version));
        Assert.Equal("dd", releases[0].Sha256);
        Assert.Contains("Gen3", releases[0].DownloadUrl.AbsoluteUri);
    }

    [Fact]
    public void FlashiiboProReleasesPairTheGen3Build()
    {
        var releases = FirmwareCatalog.PairFlashiiboProReleases(Encoding.UTF8.GetBytes(FlashiiboConfig));

        Assert.Equal(new[] { "26.12.4", "26.10.4", "26.6.28" }, releases.Select(r => r.Version));
        Assert.Contains("Gen3", releases[0].Gen3!.DownloadUrl.AbsoluteUri);
        Assert.DoesNotContain("Gen3", releases[0].Standard.DownloadUrl.AbsoluteUri);
        Assert.Null(releases[2].Gen3);
    }

    [Theory]
    [InlineData("Flashiibo 3 DFU", new[] { FirmwareProduct.FlashiiboProGen3 })]
    [InlineData("Flashiibo DFU", new[] { FirmwareProduct.FlashiiboPro, FirmwareProduct.FlashiiboFob })]
    [InlineData("pixl dfu", new[] { FirmwareProduct.FlashiiboPro, FirmwareProduct.PixlOled, FirmwareProduct.PixlLcd })]
    public void BootloaderNameNarrowsTheDevice(string name, FirmwareProduct[] expected) =>
        Assert.Equal(expected, FirmwareProducts.CandidatesFor(name));

    [Theory]
    [InlineData("Flashiibo 3 DFU", 3)]
    [InlineData("flashiibo  3 dfu", 3)]
    [InlineData("Flashiibo DFU", 2)]
    [InlineData("pixl dfu", 1)]
    [InlineData("Flashiibo Pro", null)]
    [InlineData(null, null)]
    public void BootloaderNameGivesTheProGeneration(string? name, int? generation) =>
        Assert.Equal(generation, FirmwareProducts.FlashiiboProGeneration(name));

    [Fact]
    public void FlashiiboFobReleaseHasNoHash()
    {
        var release = Assert.Single(FirmwareCatalog.ParseFlashiiboConfig(Encoding.UTF8.GetBytes(FlashiiboConfig), FirmwareProduct.FlashiiboFob));

        Assert.Equal("2.0.5", release.Version);
        Assert.Null(release.Sha256);
    }

    private const string PixlReleases = """
        [
            { "tag_name": "2.16.0", "draft": false, "prerelease": false, "html_url": "https://github.com/solosky/pixl.js/releases/tag/2.16.0",
              "published_at": "2026-01-16T15:31:12Z",
              "assets": [
                { "name": "2.16.0_LCD.zip", "size": 1168359, "digest": "sha256:b9bc", "browser_download_url": "https://github.com/solosky/pixl.js/releases/download/2.16.0/2.16.0_LCD.zip" },
                { "name": "2.16.0_OLED.zip", "size": 1159923, "digest": "sha256:c0de", "browser_download_url": "https://github.com/solosky/pixl.js/releases/download/2.16.0/2.16.0_OLED.zip" } ] },
            { "tag_name": "2.17.0-beta", "draft": false, "prerelease": true, "assets": [
                { "name": "2.17.0_OLED.zip", "browser_download_url": "https://github.com/solosky/pixl.js/releases/download/x/2.17.0_OLED.zip" } ] },
            { "tag_name": "2.9.1", "draft": false, "prerelease": false, "assets": [
                { "name": "LCD_2.9.1.zip", "browser_download_url": "https://github.com/solosky/pixl.js/releases/download/2.9.1/LCD_2.9.1.zip" },
                { "name": "OLED_2.9.1.zip", "browser_download_url": "https://github.com/solosky/pixl.js/releases/download/2.9.1/OLED_2.9.1.zip" } ] },
            { "tag_name": "2.6.2", "draft": false, "prerelease": false, "assets": [
                { "name": "2.6.2.zip", "browser_download_url": "https://github.com/solosky/pixl.js/releases/download/2.6.2/2.6.2.zip" } ] }
        ]
        """;

    [Fact]
    public void PixlReleasesPickTheScreensBuild()
    {
        var oled = FirmwareCatalog.ParsePixlReleases(Encoding.UTF8.GetBytes(PixlReleases), FirmwareProduct.PixlOled);
        var lcd = FirmwareCatalog.ParsePixlReleases(Encoding.UTF8.GetBytes(PixlReleases), FirmwareProduct.PixlLcd);

        Assert.Equal(new[] { "2.16.0", "2.9.1" }, oled.Select(r => r.Version));
        Assert.EndsWith("2.16.0_OLED.zip", oled[0].DownloadUrl.AbsoluteUri);
        Assert.Equal("c0de", oled[0].Sha256);
        Assert.Null(oled[1].Sha256);
        Assert.EndsWith("LCD_2.9.1.zip", lcd[1].DownloadUrl.AbsoluteUri);
        Assert.Equal("b9bc", lcd[0].Sha256);
    }

    [Fact]
    public void PixlMirror_AddsCopiesThatMatchGitHubs()
    {
        var releases = FirmwareCatalog.ParsePixlReleases(Encoding.UTF8.GetBytes(PixlReleases), FirmwareProduct.PixlOled);
        const string manifest = """
            { "repository": "solosky/pixl.js", "releases": [
                { "tag_name": "2.16.0", "assets": [
                    { "name": "2.16.0_OLED.zip", "path": "2.16.0/2.16.0_OLED.zip", "size": 1159923, "sha256": "C0DE" } ] },
                { "tag_name": "2.9.1", "assets": [
                    { "name": "OLED_2.9.1.zip", "path": "../elsewhere/OLED_2.9.1.zip", "size": 1, "sha256": "aa" } ] } ] }
            """;

        var mirrored = FirmwareCatalog.ApplyMirror(releases, Encoding.UTF8.GetBytes(manifest),
            new Uri("https://example.github.io/AmiiTag/firmware/solosky/pixl.js/manifest.json"));

        Assert.Equal("https://example.github.io/AmiiTag/firmware/solosky/pixl.js/2.16.0/2.16.0_OLED.zip", mirrored[0].MirrorUrl?.AbsoluteUri);
        Assert.Equal("C0DE", mirrored[0].MirrorSha256);
        // A path outside the mirror's folder isn't used.
        Assert.Null(mirrored[1].MirrorUrl);
    }

    [Fact]
    public void PixlMirror_LeavesOutStaleCopies()
    {
        var releases = FirmwareCatalog.ParsePixlReleases(Encoding.UTF8.GetBytes(PixlReleases), FirmwareProduct.PixlLcd);
        const string manifest = """
            { "releases": [
                { "tag_name": "2.16.0", "assets": [ { "name": "2.16.0_LCD.zip", "path": "2.16.0/2.16.0_LCD.zip", "size": 1168359, "sha256": "0ld" } ] },
                { "tag_name": "2.9.1", "assets": [ { "name": "LCD_2.9.1.zip", "path": "2.9.1/LCD_2.9.1.zip", "sha256": "ab" } ] } ] }
            """;

        var mirrored = FirmwareCatalog.ApplyMirror(releases, Encoding.UTF8.GetBytes(manifest),
            new Uri("https://example.github.io/AmiiTag/firmware/solosky/pixl.js/manifest.json"));

        // GitHub's digest for 2.16.0 is b9bc; 2.9.1 has none, so the mirror's hash is used.
        Assert.Null(mirrored[0].MirrorUrl);
        Assert.NotNull(mirrored[1].MirrorUrl);
        Assert.Equal("ab", mirrored[1].MirrorSha256);
    }

    [Fact]
    public async Task PixlReleasesCanComeFromAFeed()
    {
        string? requested = null;
        var catalog = new FirmwareCatalog(new HttpClient(), (url, _) =>
        {
            requested = url;
            return Task.FromResult(Encoding.UTF8.GetBytes(PixlReleases));
        }, pixlMirrorManifestUrl: null);

        var releases = await catalog.GetReleasesAsync(FirmwareProduct.PixlLcd);

        Assert.Equal(FirmwareCatalog.PixlReleasesUrl, requested);
        Assert.Equal(new[] { "2.16.0", "2.9.1" }, releases.Select(r => r.Version));
        Assert.True(catalog.CanListReleases(FirmwareProduct.PixlOled));
    }

    [Theory]
    [InlineData("26.10.13", "26.10.4", 1)]
    [InlineData("2.16.0", "2.16.0", 0)]
    [InlineData("v2.9.1", "2.16.0", -1)]
    public void VersionsCompareNumerically(string a, string b, int expected) =>
        Assert.Equal(expected, Math.Sign(FirmwareCatalog.CompareVersions(a, b)!.Value));

    [Fact]
    public void HashMismatchIsRefused()
    {
        var data = Bytes(10, 1);
        FirmwareCatalog.VerifyHash(data, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant());
        FirmwareCatalog.VerifyHash(data, null);
        Assert.Throws<InvalidDataException>(() => FirmwareCatalog.VerifyHash(data, "00"));
    }

    // ---------------------------------------------------------------- Helpers

    private static SecureDfuImage Image(byte[] init, byte[] image) => new(SecureDfuPackage.ApplicationType, "app.dat", "app.bin", init, image);

    private static byte[] Bytes(int length, int seed) => Enumerable.Range(0, length).Select(i => (byte)(i * 31 + seed * 7)).ToArray();

    private static byte[] DfuZip(byte[] init, byte[] image) => Zip(
        ("manifest.json", Encoding.UTF8.GetBytes("""{"manifest":{"application":{"bin_file":"pixljs.bin","dat_file":"pixljs.dat"}}}""")),
        ("pixljs.bin", image),
        ("pixljs.dat", init));

    private static byte[] Zip(params (string Name, byte[] Data)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in entries)
            {
                using var stream = archive.CreateEntry(name).Open();
                stream.Write(data);
            }
        }

        return buffer.ToArray();
    }

    private sealed class Relay(Action<TransferProgress> report) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => report(value);
    }
}

/// <summary>
/// An nRF5 SDK Secure DFU bootloader (components/libraries/bootloader/dfu): a command object for the init packet,
/// data objects of up to 4 KB, a checksum receipt every PRN packets since CREATE, and a restart after the last data
/// object is executed.
/// </summary>
public sealed class SimulatedDfuBootloader : IBleConnection
{
    private const int MaxCommandObject = 256;
    private const int MaxDataObject = 4096;

    private readonly Characteristic _control;
    private readonly Characteristic _packet;
    private readonly List<byte> _current = [];
    private byte _currentType;
    private int _currentSize;
    private int _packetsSinceCreate;
    private int _packetCount;

    public SimulatedDfuBootloader(string name = "pixl dfu")
    {
        Device = new BleDeviceInfo(Guid.NewGuid().ToString(), name, [BleUuids.SecureDfuService]);
        _control = new Characteristic(SecureDfu.ControlUuid, this);
        _packet = new Characteristic(SecureDfu.PacketUuid, this);
    }

    public BleDeviceInfo Device { get; }

    public bool IsConnected { get; private set; } = true;

    public int Mtu { get; init; } = 247;

    /// <summary>
    /// The extended error to turn the init packet down with (6 = hardware version), or null to accept it.
    /// </summary>
    public byte? InitError { get; init; }

    /// <summary>
    /// A data packet (counting from 1) whose first byte arrives damaged, once.
    /// </summary>
    public int? CorruptPacketNumber { get; set; }

    public int Prn { get; private set; }

    public byte[]? ExecutedInit { get; private set; }

    public List<byte> Image { get; } = [];

    public int DataObjectsExecuted { get; private set; }

    public int DataPackets { get; private set; }

    public List<int> PacketSizes { get; } = [];

    public event EventHandler? Disconnected;

    public Task<bool> HasServiceAsync(Guid service, CancellationToken cancellationToken = default) =>
        Task.FromResult(service == BleUuids.SecureDfuService);

    public Task<IBleCharacteristic?> GetCharacteristicAsync(Guid service, Guid characteristic, CancellationToken cancellationToken = default) =>
        Task.FromResult<IBleCharacteristic?>(service != BleUuids.SecureDfuService ? null
            : characteristic == SecureDfu.ControlUuid ? _control
            : characteristic == SecureDfu.PacketUuid ? _packet
            : null);

    public Task<int> RequestMtuAsync(int mtu, CancellationToken cancellationToken = default) => Task.FromResult(Mtu);

    public Task DisconnectAsync()
    {
        IsConnected = false;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => new(DisconnectAsync());

    private int Offset => _currentType == SecureDfuClient.ObjectCommand ? _current.Count : Image.Count + _current.Count;

    private uint Crc => _currentType == SecureDfuClient.ObjectCommand
        ? Crc32.Compute(_current.ToArray())
        : Crc32.Compute(Image.Concat(_current).ToArray());

    private void Respond(byte opcode, byte result = DfuException.ResultSuccess, params byte[] data) =>
        _control.Raise([SecureDfuClient.OpResponse, opcode, result, .. data]);

    private void OnControl(byte[] request)
    {
        switch (request[0])
        {
            case SecureDfuClient.OpSetPrn:
                Prn = BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(1));
                Respond(request[0]);
                break;

            case SecureDfuClient.OpSelect:
                _currentType = request[1];
                Respond(request[0], DfuException.ResultSuccess,
                    [.. U32(request[1] == SecureDfuClient.ObjectCommand ? MaxCommandObject : MaxDataObject), .. U32(0), .. U32(0)]);
                break;

            case SecureDfuClient.OpCreate:
                var type = request[1];
                var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(2));
                if (type == SecureDfuClient.ObjectData && ExecutedInit == null)
                {
                    Respond(request[0], 0x08);
                    return;
                }

                if (size > (type == SecureDfuClient.ObjectCommand ? MaxCommandObject : MaxDataObject))
                {
                    Respond(request[0], 0x03);
                    return;
                }

                _currentType = type;
                _currentSize = size;
                _current.Clear();
                _packetsSinceCreate = 0;
                Respond(request[0]);
                break;

            case SecureDfuClient.OpChecksum:
                Respond(request[0], DfuException.ResultSuccess, [.. U32(Offset), .. U32((int)Crc)]);
                break;

            case SecureDfuClient.OpExecute:
                if (_current.Count != _currentSize)
                {
                    Respond(request[0], 0x08);
                    return;
                }

                if (_currentType == SecureDfuClient.ObjectCommand)
                {
                    if (InitError is { } error)
                    {
                        Respond(request[0], DfuException.ResultExtendedError, error);
                        return;
                    }

                    ExecutedInit = [.. _current];
                    _current.Clear();
                    Respond(request[0]);
                    return;
                }

                Image.AddRange(_current);
                _current.Clear();
                DataObjectsExecuted++;
                Respond(request[0]);

                // The last object (smaller than the maximum here): the bootloader activates the image and restarts.
                if (_currentSize < MaxDataObject)
                {
                    IsConnected = false;
                    Disconnected?.Invoke(this, EventArgs.Empty);
                }

                break;

            default:
                Respond(request[0], 0x02);
                break;
        }
    }

    private void OnPacket(byte[] data)
    {
        PacketSizes.Add(data.Length);
        _packetCount++;
        if (_currentType == SecureDfuClient.ObjectData)
        {
            DataPackets++;
        }

        if (CorruptPacketNumber == _packetCount && _currentType == SecureDfuClient.ObjectData)
        {
            data = [.. data];
            data[0] ^= 0xFF;
            CorruptPacketNumber = null;
        }

        _current.AddRange(data);
        _packetsSinceCreate++;
        if (Prn > 0 && _packetsSinceCreate % Prn == 0)
        {
            Respond(SecureDfuClient.OpChecksum, DfuException.ResultSuccess, [.. U32(Offset), .. U32((int)Crc)]);
        }
    }

    private static byte[] U32(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)value);
        return bytes;
    }

    private sealed class Characteristic(Guid id, SimulatedDfuBootloader owner) : IBleCharacteristic
    {
        public Guid Id { get; } = id;

        public event EventHandler<byte[]>? ValueUpdated;

        public void Raise(byte[] data) => ValueUpdated?.Invoke(this, data);

        public Task WriteAsync(byte[] data, bool withResponse = true, CancellationToken cancellationToken = default)
        {
            if (!owner.IsConnected)
            {
                throw new BleException("Not connected.");
            }

            if (owner.Mtu > 0 && data.Length > owner.Mtu - 3 || owner.Mtu == 0 && data.Length > 20 && Id == SecureDfu.PacketUuid)
            {
                throw new BleException($"A {data.Length} byte write doesn't fit the MTU.");
            }

            if (Id == SecureDfu.ControlUuid)
            {
                Assert.True(withResponse);
                owner.OnControl(data);
            }
            else
            {
                Assert.False(withResponse);
                owner.OnPacket(data);
            }

            return Task.CompletedTask;
        }

        public Task<byte[]> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Array.Empty<byte>());

        public Task StartNotificationsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopNotificationsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
