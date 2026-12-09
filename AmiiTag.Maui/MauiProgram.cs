using AmiiTag.Bluetooth;
using AmiiTag.Core;
using AmiiTag.Core.Data;
using AmiiTag.Core.Interfaces;
using AmiiTag.Core.Services;
using AmiiTag.Maui.Data;
using AmiiTag.Maui.Services;
using AmiiTag.Nfc;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.LifecycleEvents;
#if ANDROID
using ZXing.Net.Maui.Controls;
#endif

namespace AmiiTag.Maui
{
    public static class MauiProgram
    {
        public static MauiApp CreateMauiApp()
        {
#if DEBUG
            // Debug builds keep AmiiTag.log (cleared each launch) for inspecting reader traffic and errors: next to the
            // exe on Windows/Mac, in Documents on iOS, in the external files folder on Android.
            AmiiTag.Maui.Diagnostics.DebugFileLog.Start();
#endif
            var builder = MauiApp.CreateBuilder();
            builder
                .UseMauiApp<App>()
                .ConfigureFonts(fonts =>
                {
                    fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                });

#if ANDROID
            // ZXing is the fallback scanner where Google's code scanner isn't available.
            builder.UseBarcodeReader();
#endif

#if ANDROID
            builder.ConfigureMauiHandlers(handlers => handlers.AddHandler<AmiiTag.Maui.Pages.NativePageRefreshView, AmiiTag.Maui.Pages.NativePageRefreshHandler>());
#endif
#if WINDOWS
            // WebView2 keeps its browser data in "<exe name>.WebView2" beside the exe unless told otherwise; keep it with
            // the app's other data instead, so nothing appears next to the exe wherever it's run from.
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER")))
            {
                Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(FileSystem.AppDataDirectory, "WebView2"));
            }

            builder.ConfigureLifecycleEvents(events => events.AddWindows(windows =>
                windows.OnWindowCreated(window => WindowsBackdrop.Apply(window))));
#endif
            builder.Services.AddMauiBlazorWebView();
            builder.Services.AddScoped<HttpClient>(sp => new HttpClient());

            // Host services used by the shared Blazor components. All singletons: every native page has its own
            // BlazorWebView (and DI scope), but they share app state.
            builder.Services.AddSingleton<IAppPaths>(sp => new AppPaths());
            builder.Services.AddSingleton<AmiiboDatabaseContainer>();
            builder.Services.AddSingleton<IDatabaseContainer>(sp => sp.GetRequiredService<AmiiboDatabaseContainer>());
            builder.Services.AddSingleton<IAppNavigator, MauiNavigator>();
            builder.Services.AddSingleton<IDialogService, MauiDialogService>();
            builder.Services.AddSingleton<IFileService, MauiFileService>();
            builder.Services.AddSingleton<IAppStorage, MauiAppStorage>();
            builder.Services.AddSingleton(sp => new SyncedFigureImageFiles(() => sp.GetRequiredService<AmiiboDatabaseContainer>().SourceFolders));
            builder.Services.AddSingleton<IFigureImageProvider, MauiFigureImageProvider>();
            builder.Services.AddSingleton<IQrScanner, CameraQrScanner>();
            builder.Services.AddSingleton<IBleAdapter, PluginBleAdapter>();
            // Flipper NFC Bridge: the fast bulk interface through WinUSB on Windows, HID otherwise (and as fallback).
#if WINDOWS
            builder.Services.AddSingleton<AmiiTag.Nfc.Flipper.IFlipperTransportProvider>(_ =>
                new CompositeFlipperTransportProvider(new WinUsbFlipperTransportProvider(), new HidFlipperTransportProvider()));
#elif MACCATALYST
            //builder.Services.AddSingleton<AmiiTag.Nfc.Flipper.IFlipperTransportProvider, HidFlipperTransportProvider>();
#endif

            // Native context menus where they can open at the pointer (Mac uses the page's own menu).
#if WINDOWS
            builder.Services.AddSingleton<INativeContextMenu, AmiiTag.Maui.WinUI.WindowsContextMenu>();
#elif ANDROID || IOS
            builder.Services.AddSingleton<INativeContextMenu, SheetContextMenu>();
#endif
            builder.Services.AddSingleton(sp => new AppEnvironment()
            {
                AppVersion = AppInfo.Current.VersionString,
                Build = AmiiTag.Generated.AmiiTagBuild.Info,
#if ANDROID
                Platform = AppEnvironment.PlatformType.Android
#elif IOS
                Platform = AppEnvironment.PlatformType.iOS
#elif MACCATALYST
                Platform = AppEnvironment.PlatformType.MacCatalyst
#elif WINDOWS
                Platform = AppEnvironment.PlatformType.Windows
#else
                Platform = AppEnvironment.PlatformType.Unknown
#endif
            });

            // NFC modules. Add more INfcProvider registrations to support other readers.
#if ANDROID
            builder.Services.AddSingleton<INfcProvider, AmiiTag.Maui.NfcProviders.AndroidNfcProvider>();
#elif IOS
            builder.Services.AddSingleton<INfcProvider, AmiiTag.Maui.NfcProviders.IosNfcProvider>();
#elif WINDOWS
            builder.Services.AddSingleton<INfcProvider, AmiiTag.Nfc.PcSc.PcscNfcProvider>();
            builder.Services.AddSingleton<AmiiTag.Nfc.ISerialPortFactory, AmiiTag.Maui.NfcProviders.SystemSerialPortFactory>();
            // Serial readers: one choice in Settings, with the chip detected on connection (PN532, else MFRC522).
            builder.Services.AddSingleton<AmiiTag.Nfc.Mfrc522.Mfrc522NfcProvider>();
            builder.Services.AddSingleton<AmiiTag.Nfc.Pn532.Pn532NfcProvider>();
            builder.Services.AddSingleton<INfcProvider>(sp => new AmiiTag.Nfc.AutoDetectSerialNfcProvider(
                sp.GetRequiredService<AmiiTag.Nfc.Mfrc522.Mfrc522NfcProvider>(), sp.GetRequiredService<AmiiTag.Nfc.Pn532.Pn532NfcProvider>()));
#elif MACCATALYST
            builder.Services.AddSingleton<AmiiTag.Nfc.ISerialPortFactory, AmiiTag.Maui.NfcProviders.SystemSerialPortFactory>();
            // Serial readers: one choice in Settings, with the chip detected on connection (PN532, else MFRC522).
            builder.Services.AddSingleton<AmiiTag.Nfc.Mfrc522.Mfrc522NfcProvider>();
            builder.Services.AddSingleton<AmiiTag.Nfc.Pn532.Pn532NfcProvider>();
            builder.Services.AddSingleton<INfcProvider>(sp => new AmiiTag.Nfc.AutoDetectSerialNfcProvider(
                sp.GetRequiredService<AmiiTag.Nfc.Mfrc522.Mfrc522NfcProvider>(), sp.GetRequiredService<AmiiTag.Nfc.Pn532.Pn532NfcProvider>()));
#endif

            builder.Services.AddAmiiTagCore();

#if DEBUG
            builder.Services.AddBlazorWebViewDeveloperTools();
            builder.Logging.AddDebug();
            builder.Logging.SetMinimumLevel(LogLevel.Debug);
#endif

            var app = builder.Build();

            AmiiTagEnvironment.ServiceProvider = app.Services;
            AmiiTagEnvironment.Type = AmiiTagEnvironment.EnvironmentType.Maui;

            return app;
        }
    }
}
