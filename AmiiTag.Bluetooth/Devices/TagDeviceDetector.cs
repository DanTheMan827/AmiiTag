namespace AmiiTag.Bluetooth.Devices;

/// <summary>
/// Works out what kind of device something is: first from what it advertises (services and name),
/// then, for anything on the shared Nordic UART service, by probing how it responds.
/// </summary>
public sealed class TagDeviceDetector
{
    private readonly Func<byte[]?>? _amiitoolKeys;

    /// <param name="amiitoolKeys">Supplies key_retail.bin for pucks that support amiitool.</param>
    public TagDeviceDetector(Func<byte[]?>? amiitoolKeys = null)
    {
        _amiitoolKeys = amiitoolKeys;
    }

    /// <summary>
    /// Guesses the kind from the advertisement alone. <see cref="TagDeviceKind.Unknown"/> means "probe it".
    /// </summary>
    public static TagDeviceKind GuessKind(BleDeviceInfo device)
    {
        if (device.AdvertisedServices.Contains(BleUuids.LegacyPuckService))
        {
            return TagDeviceKind.LegacyPuck;
        }

        // V2 AmiiboLinks (and a Pixl.js emulating one) advertise the UART UUID with 0000180F as its first group.
        if (device.AdvertisedServices.Contains(AmiiboLinkDevice.V2AdvertisedService))
        {
            return TagDeviceKind.AmiiboLink;
        }

        var name = device.Name ?? string.Empty;
        if (name.Equals("amiibolink", StringComparison.OrdinalIgnoreCase))
        {
            return TagDeviceKind.AmiiboLink;
        }

        if (name.Equals("AmiLoop", StringComparison.OrdinalIgnoreCase))
        {
            return TagDeviceKind.AmiLoop;
        }

        if (name.StartsWith("Pixl", StringComparison.OrdinalIgnoreCase))
        {
            return TagDeviceKind.Pixl;
        }

        return TagDeviceKind.Unknown;
    }

    private static bool HasFlashiiboName(string? name) =>
        name?.Contains("Flashiibo", StringComparison.OrdinalIgnoreCase) == true ||
        name?.Contains("Flashbo", StringComparison.OrdinalIgnoreCase) == true;

    public static string Describe(TagDeviceKind kind) => kind switch
    {
        TagDeviceKind.Puck => "Puck",
        TagDeviceKind.LegacyPuck => "Puck (legacy firmware)",
        TagDeviceKind.AmiiboLink => "AmiiboLink",
        TagDeviceKind.AmiLoop => "AmiLoop",
        TagDeviceKind.Pixl => "Pixl.js",
        TagDeviceKind.Flashiibo => "Flashiibo",
        TagDeviceKind.FlashiiboFob => "Flashiibo Fob",
        TagDeviceKind.Flask => "Flask",
        TagDeviceKind.Slide => "Slide",
        _ => "Unknown device",
    };

    /// <summary>
    /// Connects and returns a ready driver.
    /// </summary>
    /// <param name="adapter">The BLE adapter.</param>
    /// <param name="device">The device to connect to.</param>
    /// <param name="forcedKind">Skip detection and treat the device as this kind.</param>
    /// <param name="status">Receives progress text.</param>
    public async Task<TagDeviceBase> ConnectAsync(
        IBleAdapter adapter,
        BleDeviceInfo device,
        TagDeviceKind? forcedKind = null,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default)
    {
        status?.Report($"Connecting to {device.DisplayName}...");
        // Debug builds log the device's BLE traffic.
        var connection = BleTrace.Wrap(await adapter.ConnectAsync(device, cancellationToken));
        try
        {
            var driver = await DetectAsync(connection, forcedKind ?? GuessKind(device), status, cancellationToken);
            if (driver != null)
            {
                return driver;
            }
        }
        catch
        {
            await SafeDisconnectAsync(connection);
            throw;
        }

        await SafeDisconnectAsync(connection);
        throw new BleException($"{device.DisplayName} didn't respond like a supported Bluetooth tag device.");
    }

    private async Task<TagDeviceBase?> DetectAsync(IBleConnection connection, TagDeviceKind hint, IProgress<string>? status, CancellationToken cancellationToken)
    {
        if (hint != TagDeviceKind.Unknown)
        {
            status?.Report($"Setting up {Describe(hint)}...");
            var driver = Create(connection, hint);
            if (await driver.InitializeAsync(cancellationToken))
            {
                return driver;
            }

            driver.Detach();

            // A Flask or Slide may be on the next-gen firmware instead.
            if (hint is TagDeviceKind.Flask or TagDeviceKind.Slide)
            {
                var nextGen = new FlaskNextGenDevice(connection, hint);
                if (await nextGen.InitializeAsync(cancellationToken))
                {
                    return nextGen;
                }

                nextGen.Detach();
            }

            throw new BleException($"{connection.Device.DisplayName} looks like an {Describe(hint)} but didn't respond like one.");
        }

        // Browsers don't expose advertised services, so check what the connected device actually has.
        if (await connection.HasServiceAsync(BleUuids.LegacyPuckService, cancellationToken))
        {
            var legacy = new LegacyPuckDevice(connection);
            if (await legacy.InitializeAsync(cancellationToken))
            {
                return legacy;
            }

            legacy.Detach();
        }

        if (!await connection.HasServiceAsync(BleUuids.NordicUartService, cancellationToken))
        {
            return null;
        }

        // Both products may advertise a name containing "Flashiibo", despite using incompatible protocols. Probe the
        // Pro's harmless version command first. Only send the Fob handshake when no Pro has answered at all: its first
        // byte is the Pro protocol's enter-DFU command, so a Pro that gets it restarts into its bootloader. A Pro can
        // take a while to answer just after connecting, so it's given time, asked twice, and any late answer to either
        // request (watched for throughout) rules the Fob handshake out.
        if (HasFlashiiboName(connection.Device.Name))
        {
            status?.Report("Checking for Flashiibo...");
            var pro = await ProbePixlProtocolAsync(
                connection, timeout => new FlashiiboDevice(connection) { ProbeTimeout = timeout },
                FlashiiboProProbeTimeout, attempts: 2, FlashiiboLateReplyWait, "a Flashiibo Pro", cancellationToken);
            if (pro != null)
            {
                return pro;
            }

            status?.Report("Checking for Flashiibo Fob...");
            var fob = new FlashiiboFobDevice(connection) { HandshakeTimeout = FlashiiboFobProbeTimeout };
            if (await fob.InitializeAsync(cancellationToken))
            {
                return fob;
            }

            fob.Detach();
        }

        // The devices with binary protocols first, each probe answered only by its own kind; the Espruino ones (puck,
        // Flask, Slide) last, through their JavaScript console.
        // Pixl.js before AmiLoop: the AmiLoop handshake starts with 02, which is the Pixl.js's "enter DFU" command,
        // whereas the Pixl.js version request (01 00 00 00) is ignored by the others.
        // A Pixl.js always advertises as "Pixl.js" (it can't be renamed), so it's normally set up by name before this;
        // the quick probe here doesn't wait for late answers (which would slow detecting everything else).
        status?.Report("Checking for Pixl.js...");
        var pixl = await ProbePixlProtocolAsync(
            connection, timeout => new PixlDevice(connection) { ProbeTimeout = timeout },
            PixlProbeTimeout, attempts: 1, TimeSpan.Zero, "a Pixl.js", cancellationToken);
        if (pixl != null)
        {
            return pixl;
        }

        status?.Report("Checking for AmiLoop...");
        var amiloop = new AmiLoopDevice(connection);
        if (await amiloop.InitializeAsync(cancellationToken))
        {
            return amiloop;
        }

        amiloop.Detach();

        // AmiiboLink after AmiLoop: the AmiLoop's handshake reply is checked strictly, whereas any answer to the
        // AmiiboLink's info command counts (its format isn't known).
        status?.Report("Checking for AmiiboLink...");
        var amiibolink = new AmiiboLinkDevice(connection);
        if (await amiibolink.ProbeAsync(AmiiboLinkProbeTimeout, cancellationToken))
        {
            return amiibolink;
        }

        amiibolink.Detach();

        status?.Report("Checking for Espruino...");
        return await DetectEspruinoAsync(connection, status, cancellationToken);
    }

    /// <summary>
    /// Asks the Espruino console which app it runs, without calling into it: the Flask app defines <c>tag.getList</c>
    /// (a Flask or a Slide, told apart by <c>screen.getVersion()</c>), the puck firmware (modern protocol) defines
    /// <c>fastMode</c>. Null if the device doesn't answer like an Espruino console.
    /// The next-gen Flask firmware isn't a console and rejects that question with an <c>ERR:</c> line; it's recognised
    /// by <c>screen.getVersion()</c> reporting version 10 or later (<see cref="FlaskNextGenDevice"/>).
    /// </summary>
    private async Task<TagDeviceBase?> DetectEspruinoAsync(IBleConnection connection, IProgress<string>? status, CancellationToken cancellationToken)
    {
        bool flask = false, puck = false, slide = false, nextGen = false, rejected = false;
        using (var repl = await EspruinoRepl.OpenAsync(connection, cancellationToken))
        {
            if (repl == null)
            {
                return null;
            }

            try
            {
                // Clears what the other probes left on the input line.
                await repl.ClearInputLineAsync(cancellationToken);
                System.Text.Json.JsonElement? found;
                try
                {
                    found = await repl.EvaluateAsync(
                        "{flask:typeof tag!==\"undefined\"&&typeof tag.getList===\"function\",puck:typeof fastMode===\"function\"}",
                        EspruinoProbeTimeout, cancellationToken);
                }
                catch (DeviceCommandException)
                {
                    // Not a console: possibly the next-gen Flask firmware, asked below.
                    found = null;
                    rejected = true;
                }

                if (!rejected)
                {
                    if (found is not { ValueKind: System.Text.Json.JsonValueKind.Object } apps)
                    {
                        return null;
                    }

                    flask = apps.TryGetProperty("flask", out var f) && f.ValueKind == System.Text.Json.JsonValueKind.True;
                    puck = apps.TryGetProperty("puck", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.True;
                }

                if (flask || rejected)
                {
                    // Twice: a late ERR line for the probe above would otherwise be taken as this answer.
                    System.Text.Json.JsonElement? reply = null;
                    for (var attempt = 0; attempt < 2 && reply == null; attempt++)
                    {
                        try
                        {
                            reply = await repl.EvaluateAsync("screen.getVersion()", EspruinoProbeTimeout, cancellationToken);
                        }
                        catch (DeviceCommandException)
                        {
                        }
                    }

                    if (reply is { ValueKind: System.Text.Json.JsonValueKind.Object } version)
                    {
                        // A Slide reports d:"1"; version 10 and later is the next-gen firmware.
                        slide = FlaskNextGenDevice.IsSlide(version);
                        nextGen = FlaskNextGenDevice.IsNextGenVersion(version, out _);
                    }
                }
            }
            catch (TimeoutException)
            {
                return null;
            }
        }

        if (nextGen)
        {
            var kind = slide ? TagDeviceKind.Slide : TagDeviceKind.Flask;
            status?.Report($"Setting up {Describe(kind)}...");
            var device = new FlaskNextGenDevice(connection, kind);
            if (await device.InitializeAsync(cancellationToken))
            {
                return device;
            }

            device.Detach();
            throw new BleException($"{connection.Device.DisplayName} has the next-gen Flask firmware but didn't respond to it.");
        }

        if (rejected)
        {
            throw new BleException($"{connection.Device.DisplayName} rejected the Espruino console commands, and didn't report a Flask firmware version.");
        }

        if (flask)
        {
            var kind = slide ? TagDeviceKind.Slide : TagDeviceKind.Flask;
            status?.Report($"Setting up {Describe(kind)}...");
            var device = new FlaskDevice(connection, kind);
            if (await device.InitializeAsync(cancellationToken))
            {
                return device;
            }

            device.Detach();
            throw new BleException($"{connection.Device.DisplayName} runs the Flask app but didn't respond to it.");
        }

        if (puck)
        {
            status?.Report("Setting up puck...");
            var device = new PuckDevice(connection, _amiitoolKeys);
            if (await device.InitializeAsync(cancellationToken))
            {
                return device;
            }

            device.Detach();
            throw new BleException($"{connection.Device.DisplayName} runs Espruino but didn't respond like the puck firmware.");
        }

        throw new BleException($"{connection.Device.DisplayName} runs Espruino, but neither the puck firmware nor the Flask app.");
    }

    private TagDeviceBase Create(IBleConnection connection, TagDeviceKind kind) => kind switch
    {
        TagDeviceKind.Puck => new PuckDevice(connection, _amiitoolKeys),
        TagDeviceKind.LegacyPuck => new LegacyPuckDevice(connection),
        TagDeviceKind.AmiiboLink => new AmiiboLinkDevice(connection),
        TagDeviceKind.AmiLoop => new AmiLoopDevice(connection),
        TagDeviceKind.Pixl => new PixlDevice(connection),
        TagDeviceKind.Flashiibo => new FlashiiboDevice(connection),
        TagDeviceKind.FlashiiboFob => new FlashiiboFobDevice(connection),
        TagDeviceKind.Flask or TagDeviceKind.Slide => new FlaskDevice(connection, kind),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>
    /// Probes for a device on the Pixl.js protocol (a Pixl.js, or a Flashiibo Pro, whose firmware is a fork of it):
    /// its version request, <paramref name="attempts"/> times. The probe that follows on the same connection (the Fob's
    /// or the AmiLoop's handshake) starts with 02, this protocol's enter-DFU command, so a device that answers too late
    /// mustn't get it: answers are watched for throughout and for <paramref name="lateReplyWait"/> after, and one that
    /// arrives means it's asked again, never handed on to the next probe.
    /// </summary>
    /// <returns>The device, or null if nothing answered like one.</returns>
    /// <exception cref="BleException">It answered, but too slowly to finish setting up.</exception>
    private static async Task<PixlDevice?> ProbePixlProtocolAsync(
        IBleConnection connection,
        Func<TimeSpan, PixlDevice> create,
        TimeSpan probeTimeout,
        int attempts,
        TimeSpan lateReplyWait,
        string description,
        CancellationToken cancellationToken)
    {
        IBleCharacteristic? notify = null;
        try
        {
            notify = await connection.GetCharacteristicAsync(BleUuids.NordicUartService, BleUuids.NordicUartNotify, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        var answered = false;
        void Watch(object? sender, byte[] frame)
        {
            if (frame.Length >= PixlDevice.HeaderLength && frame[0] == PixlDevice.CmdGetVersion && frame[1] == 0)
            {
                answered = true;
            }
        }

        if (notify != null)
        {
            notify.ValueUpdated += Watch;
        }

        try
        {
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                var device = create(probeTimeout);
                if (await device.InitializeAsync(cancellationToken))
                {
                    return device;
                }

                device.Detach();
            }

            if (!answered && lateReplyWait > TimeSpan.Zero)
            {
                await Task.Delay(lateReplyWait, cancellationToken);
            }

            if (!answered)
            {
                return null;
            }

            // It's one, but it answered too late: ask once more, with plenty of time.
            var again = create(probeTimeout < SlowAnswerTimeout ? SlowAnswerTimeout : probeTimeout + probeTimeout);
            if (await again.InitializeAsync(cancellationToken))
            {
                return again;
            }

            again.Detach();
            throw new BleException($"{connection.Device.DisplayName} answered like {description} but is slow to respond. Connect to it again.");
        }
        finally
        {
            if (notify != null)
            {
                notify.ValueUpdated -= Watch;
            }
        }
    }

    /// <summary>
    /// The version request's timeout once a device has shown it's on the Pixl.js protocol but answers slowly.
    /// </summary>
    private static readonly TimeSpan SlowAnswerTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long to wait for a Pixl.js to answer its version request while probing an unknown device. A Pixl.js answers
    /// within a connection interval or two; anything else never does, so a short wait keeps detecting the others quick.
    /// </summary>
    public TimeSpan PixlProbeTimeout { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How long to wait for a Flashiibo Pro to answer its version request (asked twice) before trying the Fob's
    /// handshake. Generous: a Pro that misses it gets the handshake, whose first byte restarts it into its bootloader.
    /// </summary>
    public TimeSpan FlashiiboProProbeTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// After both Pro probes go unanswered, how long to keep watching for a late answer before the Fob handshake.
    /// </summary>
    public TimeSpan FlashiiboLateReplyWait { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long to wait for a Flashiibo Fob handshake while distinguishing the two Flashiibo protocols.
    /// </summary>
    public TimeSpan FlashiiboFobProbeTimeout { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How long to wait for the Espruino console to answer during detection.
    /// </summary>
    public TimeSpan EspruinoProbeTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long to wait for an AmiiboLink to answer its info command.
    /// </summary>
    public TimeSpan AmiiboLinkProbeTimeout { get; init; } = TimeSpan.FromSeconds(2);

    private static async Task SafeDisconnectAsync(IBleConnection connection)
    {
        try
        {
            await connection.DisconnectAsync();
        }
        catch
        {
        }
    }
}
