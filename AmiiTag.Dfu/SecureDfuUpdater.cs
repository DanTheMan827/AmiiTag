using AmiiTag.Bluetooth;
using AmiiTag.Bluetooth.Devices;

namespace AmiiTag.Dfu;

/// <summary>
/// Sends a whole package: each image over its own connection, as the device restarts after each one.
/// </summary>
public static class SecureDfuUpdater
{
    /// <param name="package">The update.</param>
    /// <param name="connect">Connects to the bootloader for the image at this index. After a SoftDevice or bootloader
    /// image the device restarts into the new bootloader, which may advertise as a different device.</param>
    /// <param name="progress">Bytes sent, across every image.</param>
    /// <param name="log">Details, for a log.</param>
    /// <returns>True if the bootloader confirmed every image; false if it restarted before confirming one.</returns>
    public static async Task<bool> UpdateAsync(
        SecureDfuPackage package,
        Func<int, CancellationToken, Task<IBleConnection>> connect,
        IProgress<TransferProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        var images = package.Images;
        var total = (int)Math.Min(int.MaxValue, package.TotalBytes);
        var done = 0;
        var confirmed = true;
        for (var i = 0; i < images.Count; i++)
        {
            var image = images[i];
            var connection = await connect(i, cancellationToken);
            try
            {
                using var client = await SecureDfuClient.OpenAsync(connection, log, cancellationToken: cancellationToken);
                var offset = done;
                var message = images.Count > 1 ? $"Sending the {Describe(image)} ({i + 1} of {images.Count})" : null;
                var relay = progress == null ? null : new Relay(p => progress.Report(new TransferProgress(offset + p.Current, total, message)));
                confirmed &= await client.SendImageAsync(image, relay, cancellationToken);
                done += image.ImageData.Length;

                // The device restarts once it has checked the image.
                await WaitForDisconnectAsync(connection, TimeSpan.FromSeconds(10), cancellationToken);
            }
            finally
            {
                try
                {
                    await connection.DisposeAsync();
                }
                catch
                {
                }
            }
        }

        log?.Invoke("DFU: update finished");
        return confirmed;
    }

    public static string Describe(SecureDfuImage image) => image.Type switch
    {
        SecureDfuPackage.ApplicationType => "firmware",
        "softdevice" => "SoftDevice",
        "bootloader" => "bootloader",
        "softdevice_bootloader" => "SoftDevice and bootloader",
        var type => type,
    };

    private static async Task WaitForDisconnectAsync(IBleConnection connection, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!connection.IsConnected)
        {
            return;
        }

        var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnDisconnected(object? sender, EventArgs e) => gone.TrySetResult();
        connection.Disconnected += OnDisconnected;
        try
        {
            if (connection.IsConnected)
            {
                await Task.WhenAny(gone.Task, Task.Delay(timeout, cancellationToken));
            }
        }
        finally
        {
            connection.Disconnected -= OnDisconnected;
        }
    }

    private sealed class Relay(Action<TransferProgress> report) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => report(value);
    }
}
