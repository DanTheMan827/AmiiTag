using System.Text.RegularExpressions;

namespace AmiiTag.Dfu.Firmware;

/// <summary>
/// A device whose firmware AmiiTag can download, and which build of it.
/// </summary>
public enum FirmwareProduct
{
    /// <summary>
    /// Flashiibo Pro, first and second generation (the standard Pro build). Both have OLED screens, and their packages
    /// are compatible with the Pixl.js OLED build.
    /// </summary>
    FlashiiboPro,

    /// <summary>
    /// Flashiibo Pro, third generation (four buttons; its own build, not in every release).
    /// </summary>
    FlashiiboProGen3,

    /// <summary>
    /// Flashiibo Fob v2 and Recharge v2.
    /// </summary>
    FlashiiboFob,

    /// <summary>
    /// Pixl.js with an OLED screen.
    /// </summary>
    PixlOled,

    /// <summary>
    /// Pixl.js with an LCD screen. Its build leaves an OLED screen unreadable (and the OLED build an LCD one), so it's
    /// never for a Flashiibo Pro.
    /// </summary>
    PixlLcd,
}

public static class FirmwareProducts
{
    public static IReadOnlyList<FirmwareProduct> All { get; } = Enum.GetValues<FirmwareProduct>();

    public static string Describe(FirmwareProduct product) => product switch
    {
        FirmwareProduct.FlashiiboPro => "Flashiibo Pro (Gen 1 or 2)",
        FirmwareProduct.FlashiiboProGen3 => "Flashiibo Pro (Gen 3)",
        FirmwareProduct.FlashiiboFob => "Flashiibo Fob or Recharge (v2)",
        FirmwareProduct.PixlOled => "Pixl.js (OLED screen)",
        FirmwareProduct.PixlLcd => "Pixl.js (LCD screen)",
        _ => product.ToString(),
    };

    public static bool IsPixl(FirmwareProduct product) => product is FirmwareProduct.PixlOled or FirmwareProduct.PixlLcd;

    public static bool IsFlashiiboPro(FirmwareProduct product) => product is FirmwareProduct.FlashiiboPro or FirmwareProduct.FlashiiboProGen3;

    public const string PixlBootloaderName = "pixl dfu";
    public const string FlashiiboBootloaderName = "Flashiibo DFU";
    public const string FlashiiboGen3BootloaderName = "Flashiibo 3 DFU";

    /// <summary>
    /// A Flashiibo Pro Gen 3 in its bootloader, which names itself "Flashiibo 3 DFU" (Gen 2 is "Flashiibo DFU", Gen 1
    /// "pixl dfu").
    /// </summary>
    public static bool IsGen3Bootloader(string? name) =>
        name != null && Regex.IsMatch(name, @"^\s*flashiibo\s*3\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The Flashiibo Pro generation a bootloader's name says: 3 for "Flashiibo 3 DFU", 2 for "Flashiibo DFU", 1 for
    /// "pixl dfu", or null when the name doesn't say (missing, or a cached name that isn't the bootloader's).
    /// </summary>
    public static int? FlashiiboProGeneration(string? name)
    {
        if (IsGen3Bootloader(name))
        {
            return 3;
        }

        var normalized = name == null ? null : Regex.Replace(name.Trim(), @"\s+", " ");
        return string.Equals(normalized, FlashiiboBootloaderName, StringComparison.OrdinalIgnoreCase) ? 2
            : string.Equals(normalized, PixlBootloaderName, StringComparison.OrdinalIgnoreCase) ? 1
            : null;
    }

    /// <summary>
    /// The bootloader names this product's devices use: a Flashiibo Pro is "pixl dfu" (Gen 1), "Flashiibo DFU" (Gen 2) or
    /// "Flashiibo 3 DFU" (Gen 3); a Fob shares "Flashiibo DFU", so it can't be told from a Pro Gen 2 by name.
    /// </summary>
    public static IReadOnlyList<string> BootloaderNamesFor(FirmwareProduct product) => product switch
    {
        FirmwareProduct.FlashiiboPro => [FlashiiboBootloaderName, FlashiiboGen3BootloaderName, PixlBootloaderName],
        FirmwareProduct.FlashiiboProGen3 => [FlashiiboGen3BootloaderName],
        FirmwareProduct.FlashiiboFob => [FlashiiboBootloaderName],
        _ => [PixlBootloaderName],
    };

    /// <summary>
    /// True if a bootloader with this name could be one of this product's devices (a nameless one could be anything).
    /// </summary>
    public static bool MatchesBootloader(FirmwareProduct product, string? name) =>
        string.IsNullOrWhiteSpace(name) ||
        (IsFlashiiboPro(product) && IsGen3Bootloader(name)) ||
        (product != FirmwareProduct.FlashiiboProGen3 &&
        BootloaderNamesFor(product).Any(n => string.Equals(n, Regex.Replace(name.Trim(), @"\s+", " "), StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// The products a bootloader could be, from its name: a Flashiibo Pro Gen 3 for "Flashiibo 3 DFU"; a Flashiibo Pro
    /// (Gen 2) or Fob for "Flashiibo DFU"; a Flashiibo Pro (Gen 1) or either Pixl.js for "pixl dfu"; anything for another
    /// name.
    /// </summary>
    public static IReadOnlyList<FirmwareProduct> CandidatesFor(string? name)
    {
        if (IsGen3Bootloader(name))
        {
            return [FirmwareProduct.FlashiiboProGen3];
        }

        var matches = new[] { FirmwareProduct.FlashiiboPro, FirmwareProduct.FlashiiboFob, FirmwareProduct.PixlOled, FirmwareProduct.PixlLcd }
            .Where(p => !string.IsNullOrWhiteSpace(name) && MatchesBootloader(p, name))
            .ToList();
        return matches.Count > 0 ? matches : All;
    }

    /// <summary>
    /// How to put the device into update mode by hand.
    /// </summary>
    public static string DfuInstructions(FirmwareProduct product) => product switch
    {
        FirmwareProduct.FlashiiboPro or FirmwareProduct.FlashiiboProGen3 =>
            "On the Flashiibo Pro, open Settings > Firmware Update and press OK. It waits about 30 seconds for the update, advertising as \"pixl dfu\" (Gen 1), \"Flashiibo DFU\" (Gen 2) or \"Flashiibo 3 DFU\" (Gen 3).",
        FirmwareProduct.FlashiiboFob =>
            "Hold the button for 6 to 7 seconds: keep holding past the tone at 2 seconds, and let go when both lights come on with a long beep. The lights go out about 2 seconds later, and it advertises as \"Flashiibo DFU\".",
        FirmwareProduct.PixlOled or FirmwareProduct.PixlLcd =>
            "On the Pixl.js, open Settings > Firmware Update. It restarts into its bootloader and advertises as \"pixl dfu\".",
        _ => "Put the device into its firmware update (DFU) mode.",
    };

    /// <summary>
    /// Where to read about releases and download them by hand.
    /// </summary>
    public static string ReleasesPage(FirmwareProduct product) => IsPixl(product)
        ? "https://github.com/solosky/pixl.js/releases"
        : product == FirmwareProduct.FlashiiboFob
            ? "https://www.flashiibo.com/manual/v2/firmware/"
            : "https://www.flashiibo.com/manual/pro/downloads/";
}
