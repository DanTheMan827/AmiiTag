using AmiiTag.Bluetooth;

namespace AmiiTag.Dfu;

/// <summary>
/// The Nordic Secure DFU service (nRF5 SDK 12 and later), which an nRF52 bootloader serves while it waits for an update.
/// </summary>
public static class SecureDfu
{
    /// <summary>
    /// The DFU service (16 bit UUID FE59).
    /// </summary>
    public static Guid ServiceUuid => BleUuids.SecureDfuService;

    /// <summary>
    /// Control point: requests (write) and their responses (notify).
    /// </summary>
    public static readonly Guid ControlUuid = Guid.Parse("8ec90001-f315-4f60-9fb8-838830daea50");

    /// <summary>
    /// Data packets (write without response).
    /// </summary>
    public static readonly Guid PacketUuid = Guid.Parse("8ec90002-f315-4f60-9fb8-838830daea50");

    /// <summary>
    /// Served by applications with buttonless DFU (not the bootloader).
    /// </summary>
    public static readonly Guid ButtonlessUuid = Guid.Parse("8ec90003-f315-4f60-9fb8-838830daea50");

    /// <summary>
    /// What bootloaders advertise as: "pixl dfu" (a Pixl.js with either screen, or a Flashiibo Pro Gen 1), "Flashiibo
    /// DFU" (Flashiibo Pro Gen 2, or a Flashiibo Fob or Recharge v2), "Flashiibo 3 DFU" (Flashiibo Pro Gen 3) and the
    /// SDK's default.
    /// </summary>
    public static IReadOnlyList<string> BootloaderNames { get; } = ["pixl dfu", "Flashiibo DFU", "Flashiibo 3 DFU", "DfuTarg"];

    /// <summary>
    /// Finds bootloaders when scanning, or in the browser's device picker.
    /// </summary>
    public static BleScanFilter BootloaderFilter { get; } = new()
    {
        Services = [BleUuids.SecureDfuService],
        Names = BootloaderNames,
        NameContains = ["DFU"],
        OptionalServices = [BleUuids.SecureDfuService],
    };

    /// <summary>
    /// True when a device looks like a bootloader waiting for an update, from what it advertises.
    /// </summary>
    public static bool IsBootloader(BleDeviceInfo device)
    {
        if (device.AdvertisedServices.Contains(BleUuids.SecureDfuService))
        {
            return true;
        }

        var name = device.Name?.Trim();
        return !string.IsNullOrEmpty(name) &&
               (BootloaderNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) ||
                name.EndsWith(" DFU", StringComparison.OrdinalIgnoreCase));
    }
}
