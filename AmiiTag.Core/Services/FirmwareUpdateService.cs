using AmiiTag.Bluetooth;
using AmiiTag.Bluetooth.Devices;
using AmiiTag.Core.Interfaces;
using AmiiTag.Dfu;
using AmiiTag.Dfu.Firmware;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace AmiiTag.Core.Services;

/// <summary>
/// Firmware updates over Bluetooth (Nordic Secure DFU) for the Flashiibo Pro, Flashiibo Fob and Pixl.js: choosing and
/// downloading the firmware, getting the device into its bootloader, finding that and sending the update.
/// </summary>
/// <remarks>
/// <para>The firmware is downloaded before the device is put into update mode: its bootloader only waits about 30
/// seconds for an update before going back to the firmware it has.</para>
/// <para>A Flashiibo Pro's generation is known from its bootloader's name ("pixl dfu" is Gen 1, "Flashiibo DFU" Gen 2,
/// "Flashiibo 3 DFU" Gen 3). Updating a connected Pro downloads both builds of the chosen version and sends the one its
/// bootloader's name calls for (Gen 1 and 2 share one); from the Bluetooth screen the generation is asked first, and a
/// bootloader whose name disagrees isn't updated. A Pixl.js bootloader is "pixl dfu" whatever the screen, and the build for the wrong screen leaves it
/// unreadable, so that's asked; the Fob shares "Flashiibo DFU" with the Pro Gen 2, so that's asked too.</para>
/// </remarks>
public sealed class FirmwareUpdateService
{
    private const string FileOption = "Firmware file (.zip)...";

    /// <summary>
    /// How long to look for a bootloader once the device should be in update mode.
    /// </summary>
    private static readonly TimeSpan FindTimeout = TimeSpan.FromSeconds(30);

    private static readonly HttpClient Http = new();

    /// <summary>
    /// What the Bluetooth screen offers to update.
    /// </summary>
    private static readonly IReadOnlyList<FirmwareProduct> Choices =
        [FirmwareProduct.FlashiiboPro, FirmwareProduct.FlashiiboProGen3, FirmwareProduct.FlashiiboFob, FirmwareProduct.PixlOled, FirmwareProduct.PixlLcd];

    private readonly BleDeviceManager _ble;
    private readonly IDialogService _dialogs;
    private readonly IAppNavigator _navigator;
    private readonly IFileService _files;
    private readonly TagActions _actions;
    private readonly FirmwareCatalog _catalog;
    private readonly SettingsStore _settings;
    private readonly ConditionalWeakTable<ITagDevice, object> _offered = new();
    private readonly HashSet<string> _declined = new(StringComparer.OrdinalIgnoreCase);
    private int _running;

    /// <param name="storage">Where GitHub's releases responses are cached.</param>
    /// <param name="gitHubReleases">Where GitHub's API can't be fetched directly (the web), how to read the Pixl.js
    /// releases; null to fetch them.</param>
    /// <param name="settings">Whether debug builds skip that cache.</param>
    public FirmwareUpdateService(BleDeviceManager ble, IDialogService dialogs, IAppNavigator navigator, IFileService files, TagActions actions, IAppStorage storage, SettingsStore settings, IGitHubReleasesFeed? gitHubReleases = null)
    {
        _ble = ble;
        _dialogs = dialogs;
        _navigator = navigator;
        _files = files;
        _actions = actions;
        _settings = settings;
        // GitHub's API is read through a cache however it's fetched: it allows few unauthenticated requests.
        Func<string, CancellationToken, Task<byte[]>>? fetch = null;
        if (gitHubReleases != null)
        {
            fetch = gitHubReleases.GetReleasesJsonAsync;
        }
        else if (!OperatingSystem.IsBrowser())
        {
            fetch = (url, ct) => FirmwareCatalog.FetchGitHubReleasesAsync(Http, url, ct);
        }
        var cache = fetch == null ? null : new GitHubReleasesCache(storage, fetch, () => settings.Current.SkipGitHubCache);
        _catalog = new FirmwareCatalog(Http, cache == null ? null : cache.GetAsync);
    }

    /// <summary>
    /// Once per connection: if a newer release than the device's firmware is out, offers to update it (or, for a
    /// Pixl.js in a browser, which can't download it, says where to get it). Quietly does nothing if the version can't be
    /// read or the releases can't be fetched; a version turned down isn't offered again until the app restarts.
    /// </summary>
    public async Task OfferUpdateAsync(ITagDevice device)
    {
        lock (_offered)
        {
            if (_offered.TryGetValue(device, out _))
            {
                return;
            }

            _offered.Add(device, new object());
        }

        await _settings.GetAsync();

        // The Pixl.js and OLED/LCD builds share versions, as do the Pro's Gen 1/2 and Gen 3 builds.
        FirmwareProduct? product = device switch
        {
            FlashiiboDevice => FirmwareProduct.FlashiiboPro,
            PixlDevice => FirmwareProduct.PixlOled,
            FlashiiboFobDevice => FirmwareProduct.FlashiiboFob,
            _ => null,
        };
        var installed = device.Firmware;
        if (product is not { } kind || !FirmwareCatalog.TryParseVersion(installed, out _) || !_catalog.CanListReleases(kind))
        {
            return;
        }

        string? latest;
        FirmwareRelease? release = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            if (FirmwareProducts.IsFlashiiboPro(kind))
            {
                latest = (await _catalog.GetFlashiiboProReleasesAsync(timeout.Token)).FirstOrDefault()?.Version;
            }
            else
            {
                release = (await _catalog.GetReleasesAsync(kind, timeout.Token)).FirstOrDefault();
                latest = release?.Version;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Firmware: couldn't check for an update for {device.Name}: {ex.Message}");
            return;
        }

        var key = $"{kind}:{latest}";
        if (latest == null || FirmwareCatalog.CompareVersions(latest, installed) is not > 0 || _declined.Contains(key) ||
            !device.IsConnected || Volatile.Read(ref _running) != 0)
        {
            return;
        }

        Debug.WriteLine($"Firmware: {device.Name} has {installed}, {latest} is available");
        // A browser can only download Pixl.js firmware from AmiiTag's mirror, so a release the mirror doesn't have yet
        // is announced with a link instead of offered as an update.
        if (release != null && !FirmwareCatalog.CanDownload(release))
        {
            _declined.Add(key);
            if (await _dialogs.ConfirmAsync(
                    "Firmware update available",
                    $"{device.Name} has firmware {installed}, and {latest} is out. Browsers can't download Pixl.js firmware from GitHub: download the OLED or LCD zip of the release, then update from the Bluetooth screen with \"{FileOption}\".",
                    "Open Releases", "Not Now"))
            {
                await _navigator.OpenExternalAsync(FirmwareProducts.ReleasesPage(kind));
            }

            return;
        }

        if (!await _dialogs.ConfirmAsync(
                "Firmware update available",
                $"{device.Name} has firmware {installed}. Update it to {latest}? It restarts into update mode and disconnects while it's updated; keep it close by and charged.",
                "Update", "Not Now"))
        {
            _declined.Add(key);
            return;
        }

        if (!device.IsConnected)
        {
            return;
        }

        switch (device)
        {
            case PixlDevice pixl:
                await UpdateDeviceAsync(pixl, latest);
                break;
            case FlashiiboFobDevice fob:
                await UpdateFobAsync(fob, latest);
                break;
        }
    }

    /// <summary>
    /// Firmware ready to send.
    /// </summary>
    /// <param name="Package">The package (for a Flashiibo Pro, the Gen 1 and 2 build; null if this version has none).</param>
    /// <param name="Gen3Package">A Flashiibo Pro's Gen 3 build, if this version has one.</param>
    /// <param name="Product">What it's for; null for a file the user chose.</param>
    /// <param name="Version">The version, or the file's name.</param>
    private sealed record Selection(SecureDfuPackage? Package, SecureDfuPackage? Gen3Package, FirmwareProduct? Product, string Version)
    {
        /// <summary>
        /// For a Flashiibo Pro: the generation given before downloading (true for Gen 3), or null when it's left to the
        /// bootloader's name.
        /// </summary>
        public bool? ChosenGen3
        {
            get; init;
        }

        public bool IsFlashiiboPro => Product is { } product && FirmwareProducts.IsFlashiiboPro(product);
    }

    /// <summary>
    /// From the Bluetooth screen: choose the firmware, put the device into update mode, update it.
    /// </summary>
    public Task UpdateAsync() => RunExclusiveAsync(async () =>
    {
        var selection = await ChooseFirmwareAsync(Choices, null);
        if (selection == null)
        {
            return;
        }

        var instructions = selection.Product is { } product
            ? FirmwareProducts.DfuInstructions(product)
            : "Put the device into its firmware update (DFU) mode.";
        if (!await _dialogs.ConfirmAsync("Start update mode", $"{instructions}\n\nThen continue, and AmiiTag looks for it.", "Continue", "Cancel"))
        {
            return;
        }

        await FlashAsync(selection, null);
    });

    /// <summary>
    /// A device that's already waiting in its bootloader (from the Bluetooth screen's list). Its name says what it can
    /// be: a Flashiibo Pro Gen 3 needs no question; "Flashiibo DFU" may be a Pro Gen 2 or a Fob, "pixl dfu" a Pro Gen 1
    /// or either Pixl.js.
    /// </summary>
    public Task UpdateBootloaderAsync(BleDeviceInfo bootloader) => RunExclusiveAsync(async () =>
    {
        var selection = await ChooseFirmwareAsync(FirmwareProducts.CandidatesFor(bootloader.Name), null, bootloader.Name);
        if (selection != null)
        {
            await FlashAsync(selection, bootloader);
        }
    });

    /// <summary>
    /// A connected Pixl.js or Flashiibo Pro, which AmiiTag can restart into update mode itself.
    /// </summary>
    /// <param name="version">A version already agreed to (from <see cref="OfferUpdateAsync"/>): it isn't chosen or
    /// confirmed again.</param>
    public Task UpdateDeviceAsync(PixlDevice device, string? version = null) => RunExclusiveAsync(async () =>
    {
        IReadOnlyList<FirmwareProduct> products = device is FlashiiboDevice
            ? [FirmwareProduct.FlashiiboPro]
            : [FirmwareProduct.PixlOled, FirmwareProduct.PixlLcd];
        // A Pro's generation is told by its bootloader's name once AmiiTag has put it into update mode, so both builds are
        // downloaded rather than asking.
        var selection = await ChooseFirmwareAsync(products, device.Firmware, detectGeneration: true, version: version);
        if (selection == null || !device.IsConnected)
        {
            return;
        }

        if (version == null && !await _dialogs.ConfirmAsync(
                $"Update {device.Name}?",
                $"It restarts into update mode and disconnects, then AmiiTag sends firmware {selection.Version}. Keep it close by until it restarts.",
                "Update", "Cancel"))
        {
            return;
        }

        var entered = await _actions.WithProgressAsync("Starting update mode", async (_, ct) =>
        {
            await device.EnterDfuAsync(ct);
            return true;
        });
        if (!entered)
        {
            return;
        }

        await _ble.DisconnectAsync(device);
        await FlashAsync(selection, null);
    });

    /// <summary>
    /// A connected Flashiibo Fob: it goes into update mode with its button.
    /// </summary>
    /// <param name="version">A version already agreed to (from <see cref="OfferUpdateAsync"/>): it isn't chosen again.</param>
    public Task UpdateFobAsync(FlashiiboFobDevice device, string? version = null) => RunExclusiveAsync(async () =>
    {
        var selection = await ChooseFirmwareAsync([FirmwareProduct.FlashiiboFob], device.Firmware, version: version);
        if (selection == null)
        {
            return;
        }

        await _ble.DisconnectAsync(device);
        if (!await _dialogs.ConfirmAsync("Start update mode", $"{FirmwareProducts.DfuInstructions(FirmwareProduct.FlashiiboFob)}\n\nThen continue, and AmiiTag looks for it.", "Continue", "Cancel"))
        {
            return;
        }

        await FlashAsync(selection, null);
    });

    private async Task RunExclusiveAsync(Func<Task> update)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return;
        }

        try
        {
            // Loaded for the GitHub cache setting.
            await _settings.GetAsync();
            await update();
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    // ---------------------------------------------------------------- Choosing the firmware

    /// <summary>
    /// Asks which product (when there's a choice), then the version or a file, and downloads it.
    /// </summary>
    /// <param name="products">What the device could be.</param>
    /// <param name="installed">The version the device reports, to mark in the list.</param>
    /// <param name="bootloaderName">The bootloader's name, when it's already waiting, to say which generation of Pro it
    /// would be.</param>
    /// <param name="detectGeneration">A connected Flashiibo Pro, which AmiiTag puts into update mode itself: both builds
    /// are downloaded and its bootloader's name picks one. Otherwise the product chosen says the generation.</param>
    /// <param name="version">The version to download without asking, if it's listed.</param>
    private async Task<Selection?> ChooseFirmwareAsync(IReadOnlyList<FirmwareProduct> products, string? installed, string? bootloaderName = null, bool detectGeneration = false, string? version = null)
    {
        FirmwareProduct product;
        if (products.Count == 1)
        {
            product = products[0];
        }
        else
        {
            var options = products.Select(p => Describe(p, bootloaderName)).Append(FileOption).ToList();

            // The build for the wrong screen leaves a Pixl.js's screen unreadable.
            var title = products.All(FirmwareProducts.IsPixl) ? "Which screen does the Pixl.js have? The wrong one leaves it unreadable."
                : products.Any(FirmwareProducts.IsPixl) ? "Which device is it? Pixl.js firmware for the wrong screen leaves it unreadable."
                : "Which device is it?";
            var choice = await _dialogs.ChooseAsync(title, options);
            if (choice < 0)
            {
                return null;
            }

            if (choice == products.Count)
            {
                return await PickFileAsync(null);
            }

            product = products[choice];
        }

        if (!_catalog.CanListReleases(product))
        {
            return await DownloadByHandAsync(product);
        }

        return FirmwareProducts.IsFlashiiboPro(product)
            ? await ChooseFlashiiboProAsync(installed, detectGeneration ? (bool?)null : product == FirmwareProduct.FlashiiboProGen3, version)
            : await ChooseReleaseAsync(product, installed, version);
    }

    /// <summary>
    /// The product as offered for a bootloader with this name: a Flashiibo Pro with its generation.
    /// </summary>
    private static string Describe(FirmwareProduct product, string? bootloaderName)
    {
        if (product == FirmwareProduct.FlashiiboPro && bootloaderName != null)
        {
            if (string.Equals(bootloaderName.Trim(), FirmwareProducts.PixlBootloaderName, StringComparison.OrdinalIgnoreCase))
            {
                return "Flashiibo Pro (Gen 1)";
            }

            if (string.Equals(bootloaderName.Trim(), FirmwareProducts.FlashiiboBootloaderName, StringComparison.OrdinalIgnoreCase))
            {
                return "Flashiibo Pro (Gen 2)";
            }
        }

        return FirmwareProducts.Describe(product);
    }

    private async Task<Selection?> ChooseReleaseAsync(FirmwareProduct product, string? installed, string? version)
    {
        var releases = await _actions.WithProgressAsync("Checking for firmware", (_, ct) => _catalog.GetReleasesAsync(product, ct));
        if (releases == null || !await CheckFoundAsync(releases.Count, product))
        {
            return null;
        }

        // In a browser, only the Pixl.js releases AmiiTag's mirror has can be downloaded.
        var picked = await ChooseVersionAsync(releases.Select(r => r.Version).ToList(), installed,
            i => FirmwareCatalog.CanDownload(releases[i]) ? null : "download by hand", version);
        if (picked == null)
        {
            return null;
        }

        if (picked < 0)
        {
            return await PickFileAsync(product);
        }

        var release = releases[picked.Value];
        if (!FirmwareCatalog.CanDownload(release))
        {
            return await DownloadByHandAsync(product, release.Version);
        }
        var package = await DownloadAsync($"Downloading {release.Version}", product, (progress, ct) => _catalog.DownloadAsync(release, progress, ct));
        return package == null ? null : new Selection(package, null, product, release.Version);
    }

    /// <param name="gen3">True for Gen 3, false for Gen 1 or 2, null to download both builds.</param>
    private async Task<Selection?> ChooseFlashiiboProAsync(string? installed, bool? gen3, string? version)
    {
        var releases = await _actions.WithProgressAsync("Checking for firmware", (_, ct) => _catalog.GetFlashiiboProReleasesAsync(ct));
        if (releases == null)
        {
            return null;
        }

        // A Gen 3 known from its bootloader's name only takes releases with a Gen 3 build.
        if (gen3 == true)
        {
            releases = releases.Where(r => r.Gen3 != null).ToList();
        }

        if (!await CheckFoundAsync(releases.Count, gen3 == true ? FirmwareProduct.FlashiiboProGen3 : FirmwareProduct.FlashiiboPro))
        {
            return null;
        }

        var picked = await ChooseVersionAsync(releases.Select(r => r.Version).ToList(), installed,
            index => gen3 == null && releases[index].Gen3 == null ? "not for Gen 3" : null, version);
        if (picked == null)
        {
            return null;
        }

        if (picked < 0)
        {
            return await PickFileAsync(gen3 == true ? FirmwareProduct.FlashiiboProGen3 : FirmwareProduct.FlashiiboPro);
        }

        var release = releases[picked.Value];
        var builds = await DownloadAsync($"Downloading {release.Version}", FirmwareProduct.FlashiiboPro, async (progress, ct) =>
        {
            var standard = gen3 == true ? null : await _catalog.DownloadAsync(release.Standard, progress, ct);
            var third = gen3 == false || release.Gen3 == null ? null : await _catalog.DownloadAsync(release.Gen3, progress, ct);
            return (Standard: standard, Gen3: third);
        });

        if (builds.Standard == null && builds.Gen3 == null)
        {
            return null;
        }

        // Knowing it's a Gen 3 also narrows the search to "Flashiibo 3 DFU".
        return new Selection(builds.Standard, builds.Gen3, gen3 == true ? FirmwareProduct.FlashiiboProGen3 : FirmwareProduct.FlashiiboPro, release.Version)
        {
            ChosenGen3 = gen3,
        };
    }

    private async Task<bool> CheckFoundAsync(int count, FirmwareProduct product)
    {
        if (count > 0)
        {
            return true;
        }

        await _dialogs.AlertAsync("No firmware found", $"There's no firmware to download for the {FirmwareProducts.Describe(product)} right now.");
        return false;
    }

    /// <summary>
    /// The chosen version's index, -1 for a file, or null if cancelled.
    /// </summary>
    /// <param name="preferred">Chosen without asking when it's listed.</param>
    private async Task<int?> ChooseVersionAsync(IReadOnlyList<string> versions, string? installed, Func<int, string?> note, string? preferred = null)
    {
        if (preferred != null)
        {
            for (var i = 0; i < versions.Count; i++)
            {
                if (FirmwareCatalog.CompareVersions(versions[i], preferred) == 0 || string.Equals(versions[i], preferred, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }

        var labels = versions.Select((version, index) =>
        {
            var notes = new List<string>();
            if (index == 0)
            {
                notes.Add("latest");
            }

            if (FirmwareCatalog.CompareVersions(version, installed) == 0)
            {
                notes.Add("installed");
            }

            if (note(index) is { } extra)
            {
                notes.Add(extra);
            }

            return notes.Count > 0 ? $"{version} ({string.Join(", ", notes)})" : version;
        }).Append(FileOption).ToList();

        var title = installed != null ? $"Choose firmware (installed: {installed})" : "Choose firmware";
        var picked = await _dialogs.ChooseAsync(title, labels);
        return picked < 0 ? null : picked == versions.Count ? -1 : picked;
    }

    private Task<T?> DownloadAsync<T>(string title, FirmwareProduct product, Func<IProgress<TransferProgress>, CancellationToken, Task<T>> download) =>
        _actions.WithProgressAsync(title, async (progress, ct) =>
        {
            try
            {
                return await download(progress, ct);
            }
            catch (HttpRequestException ex)
            {
                throw new InvalidOperationException(
                    $"The firmware couldn't be downloaded ({ex.Message}). You can download it from {FirmwareProducts.ReleasesPage(product)} and choose the file instead.", ex);
            }
        });

    /// <summary>
    /// The Pixl.js in a browser, for a release AmiiTag's mirror doesn't have (or when the releases can't be listed):
    /// GitHub's downloads can't be fetched from a web page, so the user downloads the release.
    /// </summary>
    private async Task<Selection?> DownloadByHandAsync(FirmwareProduct product, string? version = null)
    {
        var screen = product == FirmwareProduct.PixlLcd ? "LCD" : "OLED";
        var release = version != null ? $"release {version}" : "a release";
        while (true)
        {
            var choice = await _dialogs.ChooseAsync(
                $"Download the {screen} zip of {release}, then choose it",
                ["Choose the downloaded zip...", "Open the Pixl.js releases"]);
            switch (choice)
            {
                case 0:
                    return await PickFileAsync(product);
                case 1:
                    await _navigator.OpenExternalAsync(FirmwareProducts.ReleasesPage(product));
                    break;
                default:
                    return null;
            }
        }
    }

    /// <summary>
    /// A package from a file. It's sent to whichever bootloader is found (for a Flashiibo Pro, whatever its generation:
    /// a build for the other one is turned down by the bootloader before anything is written).
    /// </summary>
    private async Task<Selection?> PickFileAsync(FirmwareProduct? product)
    {
        var file = await _files.PickFileAsync("Choose a firmware update (.zip)", [".zip"]);
        if (file == null)
        {
            return null;
        }

        try
        {
            var package = SecureDfuPackage.Load(file.Data);
            var forPro = product is { } p && FirmwareProducts.IsFlashiiboPro(p);
            return new Selection(package, forPro ? package : null, product, file.Name);
        }
        catch (InvalidDataException ex)
        {
            await _dialogs.AlertAsync("Not a firmware update", ex.Message);
            return null;
        }
    }

    // ---------------------------------------------------------------- Updating

    private async Task FlashAsync(Selection selection, BleDeviceInfo? bootloader)
    {
        var first = bootloader ?? await FindBootloaderAsync(selection.Product);
        if (first == null)
        {
            return;
        }

        var (package, build) = await ChoosePackageAsync(selection, first);
        if (package == null)
        {
            return;
        }

        var name = first.DisplayName;
        var what = build != null ? $"{selection.Version} ({build})" : selection.Version;
        Debug.WriteLine($"Firmware: sending {what} to \"{first.Name}\": " +
                        string.Join(", ", package.Images.Select(i => $"{i.Type} {i.ImageFile} ({i.ImageData.Length} bytes)")));

        bool? confirmed = null;
        await _actions.WithProgressAsync($"Updating {name}", async (progress, ct) =>
        {
            try
            {
                confirmed = await SecureDfuUpdater.UpdateAsync(
                    package,
                    async (index, token) =>
                    {
                        // After a SoftDevice or bootloader image, the device comes back as a new bootloader to find.
                        var target = index == 0 ? first : await FindBootloaderAsync(selection.Product, token) ?? throw new OperationCanceledException();

                        // Not traced: thousands of packets would swamp the debug log.
                        return await _ble.Adapter.ConnectAsync(target, token);
                    },
                    progress,
                    message => Debug.WriteLine(message),
                    ct);
            }
            catch (DfuException ex) when (ex.IsWrongHardware)
            {
                throw new InvalidOperationException(
                    $"{name} turned down the {what} firmware because it's for different hardware, so nothing was written. Check which model it is and try again with its firmware.", ex);
            }

            return true;
        });

        if (confirmed == null)
        {
            return;
        }

        // The version isn't read back: the devices restart from an update with Bluetooth off.
        if (confirmed == true)
        {
            await _dialogs.AlertAsync("Firmware updated", $"{name} took firmware {what} and is restarting with it.");
        }
        else
        {
            await _dialogs.AlertAsync("Update sent",
                $"AmiiTag sent {what}, but {name} restarted before confirming it. Check the firmware version it shows.");
        }
    }

    /// <summary>
    /// The package to send to this bootloader. For a Flashiibo Pro its name gives the generation; when the name doesn't
    /// say (a browser can report a name it cached for the device instead), the user is asked rather than guessing.
    /// </summary>
    /// <returns>The package and, for a Flashiibo Pro, which build it is; a null package if there's none to send.</returns>
    private async Task<(SecureDfuPackage? Package, string? Build)> ChoosePackageAsync(Selection selection, BleDeviceInfo bootloader)
    {
        if (!selection.IsFlashiiboPro || ReferenceEquals(selection.Package, selection.Gen3Package))
        {
            return (selection.Package, null);
        }

        bool gen3;
        var named = FirmwareProducts.FlashiiboProGeneration(bootloader.Name);
        if (named is { } generation && selection.ChosenGen3 is { } chosen && chosen != (generation == 3))
        {
            await _dialogs.AlertAsync("Wrong Flashiibo Pro", chosen
                ? $"You chose Gen 3, but \"{bootloader.DisplayName}\" is a Flashiibo Pro Gen {generation}. Start again and choose Gen 1 or Gen 2."
                : $"You chose Gen 1 or Gen 2, but \"{bootloader.DisplayName}\" is a Flashiibo Pro Gen 3. Start again and choose Gen 3.");
            return (null, null);
        }

        if (named is { } known)
        {
            gen3 = known == 3;
        }
        else if (selection.ChosenGen3 is { } given)
        {
            gen3 = given;
        }
        else
        {
            Debug.WriteLine($"Firmware: \"{bootloader.Name}\" doesn't say which Flashiibo Pro it is");
            var choice = await _dialogs.ChooseAsync($"Which Flashiibo Pro is \"{bootloader.DisplayName}\"?", ["Gen 1 or Gen 2", "Gen 3"]);
            if (choice < 0)
            {
                return (null, null);
            }

            gen3 = choice == 1;
        }

        var package = gen3 ? selection.Gen3Package : selection.Package;
        if (package == null)
        {
            await _dialogs.AlertAsync("Can't update", gen3
                ? $"Flashiibo Pro firmware {selection.Version} has no build for Gen 3. Choose a newer version."
                : $"Flashiibo Pro firmware {selection.Version} has no build for Gen 1 or 2.");
            return (null, null);
        }

        return (package, gen3 ? "Gen 3 build" : "Gen 1/2 build");
    }

    /// <summary>
    /// Finds the bootloader, by scanning in the apps or with the browser's device picker: one whose name fits the
    /// product (any, for a file).
    /// </summary>
    private async Task<BleDeviceInfo?> FindBootloaderAsync(FirmwareProduct? product, CancellationToken cancellationToken = default)
    {
        var names = product is { } p ? FirmwareProducts.BootloaderNamesFor(p) : SecureDfu.BootloaderNames;
        bool Fits(BleDeviceInfo device) => SecureDfu.IsBootloader(device) && (product is not { } q || FirmwareProducts.MatchesBootloader(q, device.Name));

        var adapter = _ble.Adapter;
        if (!adapter.CanScan)
        {
            // The picker needs a click to open it.
            var listed = string.Join(" or ", names.Where(n => n != "DfuTarg").Select(n => $"\"{n}\""));
            if (!await _dialogs.ConfirmAsync("Choose the device", $"In the next window, choose the device in update mode: {listed}.", "Choose", "Cancel"))
            {
                return null;
            }

            try
            {
                return await adapter.RequestDeviceAsync(new BleScanFilter
                {
                    Services = product == null ? [BleUuids.SecureDfuService] : [],
                    Names = names,
                    OptionalServices = [BleUuids.SecureDfuService],
                }, cancellationToken);
            }
            catch (BleException ex)
            {
                await _dialogs.AlertAsync("Bluetooth", ex.Message);
                return null;
            }
        }

        var wasScanning = _ble.IsScanning;
        var problem = await _ble.StartScanningAsync();
        if (problem != null)
        {
            await _dialogs.AlertAsync("Bluetooth", problem);
            return null;
        }

        var found = new Dictionary<string, BleDeviceInfo>();
        void OnDiscovered(object? sender, BleDeviceInfo device)
        {
            if (Fits(device))
            {
                lock (found)
                {
                    found[device.Id] = device;
                }
            }
        }

        adapter.DeviceDiscovered += OnDiscovered;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var dialog = _dialogs.ShowProgress("Please Wait", "Looking for the device in update mode...", cancel);
        try
        {
            foreach (var device in _ble.Discovered)
            {
                OnDiscovered(this, device);
            }

            var deadline = DateTime.UtcNow + FindTimeout;
            while (DateTime.UtcNow < deadline)
            {
                // Give a nearby second bootloader a moment to show up too, then take the strongest signal.
                await Task.Delay(TimeSpan.FromMilliseconds(750), cancel.Token);
                lock (found)
                {
                    if (found.Count > 0)
                    {
                        return found.Values.OrderByDescending(d => d.Rssi == 0 ? -127 : d.Rssi).First();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            adapter.DeviceDiscovered -= OnDiscovered;
            await dialog.DisposeAsync();
            if (!wasScanning)
            {
                await _ble.StopScanningAsync();
            }
        }

        var how = product is { } r ? FirmwareProducts.DfuInstructions(r) : "Check it's in its firmware update (DFU) mode.";
        await _dialogs.AlertAsync("No device in update mode", $"AmiiTag couldn't find a device waiting for an update. {how}");
        return null;
    }
}
