namespace AmiiTag.Core.Data
{
    public class AppEnvironment
    {
        public enum PlatformType
        {
            Unknown,
            iOS,
            Android,
            MacCatalyst,
            Windows,
            WebAssembly
        }

        public PlatformType Platform { get; init; } = PlatformType.Unknown;

        /// <summary>
        /// The app's version ("1.2.0"), for the update check; null where it isn't known (the web).
        /// </summary>
        public string? AppVersion { get; init; }

        /// <summary>
        /// How the app was built (commit, build time...), for the Settings screen.
        /// </summary>
        public BuildInfo Build { get; init; } = BuildInfo.Unknown;

        /// <summary>
        /// The web debug build's in-memory log of this page load, for Settings > About's download; null elsewhere.
        /// </summary>
        public Func<string>? ReadDebugLog { get; init; }

        /// <summary>
        /// The web version running in a browser on an iPhone or iPad.
        /// </summary>
        public bool IsIosBrowser { get; init; }

        /// <summary>
        /// The web version running in Safari itself on an iPhone or iPad (not another browser there).
        /// </summary>
        public bool IsMobileSafari { get; init; }

        /// <summary>
        /// The web version running as an app added to the home screen on an iPhone or iPad (no Safari extensions there).
        /// </summary>
        public bool IsIosStandalone { get; init; }

        /// <summary>
        /// The web version: the browser has Web Bluetooth (navigator.bluetooth), natively or added by an extension.
        /// </summary>
        public bool HasWebBluetooth { get; init; }
    }
}
