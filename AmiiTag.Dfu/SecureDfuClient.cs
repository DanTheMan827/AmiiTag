using System.Buffers.Binary;
using AmiiTag.Bluetooth;
using AmiiTag.Bluetooth.Devices;

namespace AmiiTag.Dfu;

/// <summary>
/// Sends an update to a bootloader over the Secure DFU service.
/// </summary>
/// <remarks>
/// <para>A C# port of secure-dfu.ts from thegecko/web-bluetooth-dfu (MIT, Rob Moran), over <see cref="IBleConnection"/>.</para>
/// <para>Each part (the init packet, then the image) is sent as objects: SELECT reports the largest object; for each
/// object, CREATE, the bytes over the packet characteristic, CALCULATE CHECKSUM (offset and CRC-32 of everything so
/// far) and EXECUTE. Executing the init packet is where the bootloader checks it's for this hardware and signed; executing
/// the last data object checks the image's hash, and the device then restarts into the new firmware.</para>
/// <code>
/// request  = opcode u8 | parameters        (control point, written with response)
/// response = 60 | opcode u8 | result u8 | data   (control point notification; result 1 = success, B = extended error u8)
/// 01 create     ← type u8 (1 command, 2 data), size u32
/// 02 set PRN    ← packets u16 (a checksum notification every so many packets; 0 = none)
/// 03 checksum   → offset u32, crc32 u32
/// 04 execute
/// 06 select     ← type u8 → max size u32, offset u32, crc32 u32
/// </code>
/// </remarks>
public sealed class SecureDfuClient : IDisposable
{
    public const byte OpCreate = 0x01;
    public const byte OpSetPrn = 0x02;
    public const byte OpChecksum = 0x03;
    public const byte OpExecute = 0x04;
    public const byte OpSelect = 0x06;
    public const byte OpResponse = 0x60;

    public const byte ObjectCommand = 0x01;
    public const byte ObjectData = 0x02;

    /// <summary>
    /// The packet size when the MTU isn't known (Web Bluetooth): the default MTU of 23, less the ATT header.
    /// </summary>
    public const int DefaultPacketSize = 20;

    /// <summary>
    /// The largest packet the SDK bootloaders take (an MTU of 247).
    /// </summary>
    public const int MaxPacketSize = 244;

    private const int ObjectAttempts = 3;

    private readonly IBleConnection _connection;
    private readonly IBleCharacteristic _control;
    private readonly IBleCharacteristic _packet;
    private readonly BleNotificationQueue _responses;

    private SecureDfuClient(IBleConnection connection, IBleCharacteristic control, IBleCharacteristic packet, int packetSize)
    {
        _connection = connection;
        _control = control;
        _packet = packet;
        _responses = new BleNotificationQueue(control);
        PacketSize = packetSize;
    }

    /// <summary>
    /// Bytes per write to the packet characteristic.
    /// </summary>
    public int PacketSize { get; }

    /// <summary>
    /// Packets between the bootloader's checksum notifications, which pace the transfer so writes without response
    /// can't outrun it. 0 sends each object without waiting.
    /// </summary>
    public int PacketReceiptInterval { get; init; } = 12;

    public TimeSpan ResponseTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Progress and details, for a log.
    /// </summary>
    public Action<string>? Log { get; init; }

    /// <summary>
    /// Opens the DFU service of a connected bootloader.
    /// </summary>
    /// <exception cref="BleException">The device isn't a Secure DFU bootloader.</exception>
    public static async Task<SecureDfuClient> OpenAsync(IBleConnection connection, Action<string>? log = null, int packetReceiptInterval = 12, CancellationToken cancellationToken = default)
    {
        var control = await connection.GetCharacteristicAsync(SecureDfu.ServiceUuid, SecureDfu.ControlUuid, cancellationToken);
        var packet = await connection.GetCharacteristicAsync(SecureDfu.ServiceUuid, SecureDfu.PacketUuid, cancellationToken);
        if (control == null || packet == null)
        {
            throw new BleException($"{connection.Device.DisplayName} isn't waiting for a firmware update (it has no Secure DFU service).");
        }

        // A bigger MTU means fewer packets. Where it isn't known (browsers), stay inside the smallest.
        var mtu = await connection.RequestMtuAsync(247, cancellationToken);
        var packetSize = mtu > 23 ? Math.Min(mtu - 3, MaxPacketSize) : DefaultPacketSize;

        var client = new SecureDfuClient(connection, control, packet, packetSize)
        {
            Log = log,
            PacketReceiptInterval = packetReceiptInterval,
        };

        try
        {
            await control.StartNotificationsAsync(cancellationToken);
        }
        catch
        {
            client.Dispose();
            throw;
        }

        log?.Invoke($"DFU: connected, {packetSize} byte packets, a receipt every {packetReceiptInterval} packets");
        return client;
    }

    /// <summary>
    /// Sends one image: its init packet, then the image. After the last image's EXECUTE the device restarts.
    /// </summary>
    /// <param name="progress">Bytes of the image sent.</param>
    /// <returns>True if the bootloader confirmed the last object; false if it restarted before its reply arrived, in
    /// which case whether it took the update isn't known.</returns>
    /// <exception cref="DfuException">The bootloader turned it down (<see cref="DfuException.IsWrongHardware"/> when it's
    /// for other hardware, which is found out before any of the image is sent).</exception>
    public async Task<bool> SendImageAsync(SecureDfuImage image, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        await RequestAsync([OpSetPrn, .. U16(PacketReceiptInterval)], cancellationToken);

        Log?.Invoke($"DFU: sending the {image.Type} init packet ({image.InitData.Length} bytes)");
        await TransferAsync(image.InitData, ObjectCommand, null, cancellationToken);

        Log?.Invoke($"DFU: sending the {image.Type} image ({image.ImageData.Length} bytes)");
        var confirmed = await TransferAsync(image.ImageData, ObjectData, progress, cancellationToken);
        Log?.Invoke(confirmed ? "DFU: transfer complete and confirmed" : "DFU: transfer complete, but the device didn't confirm the last object");
        return confirmed;
    }

    private async Task<bool> TransferAsync(byte[] data, byte type, IProgress<TransferProgress>? progress, CancellationToken cancellationToken)
    {
        var selected = await RequestAsync([OpSelect, type], cancellationToken);
        if (selected.Length < 12)
        {
            throw new BleException("The device's DFU reply was too short.");
        }

        var maxSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(selected);
        if (maxSize <= 0)
        {
            throw new BleException("The device reported no room for DFU objects.");
        }

        if (type == ObjectCommand && data.Length > maxSize)
        {
            throw new BleException("The update's init packet is bigger than the device accepts.");
        }

        // Always from the start: a new init packet replaces whatever an interrupted update left.
        uint crc = 0;
        var confirmed = true;
        progress?.Report(new TransferProgress(0, data.Length));
        for (var start = 0; start < data.Length; start += maxSize)
        {
            var end = Math.Min(start + maxSize, data.Length);
            var objectCrc = Crc32.Append(crc, data.AsSpan(start, end - start));
            var last = end == data.Length;

            for (var attempt = 1; ; attempt++)
            {
                await RequestAsync([OpCreate, type, .. U32(end - start)], cancellationToken);
                await WritePacketsAsync(data, start, end, progress, cancellationToken);

                var (offset, reported) = await ChecksumAsync(end, cancellationToken);
                if (offset == end && reported == objectCrc)
                {
                    break;
                }

                Log?.Invoke($"DFU: object at {start} didn't arrive intact (device has {offset} bytes, CRC {reported:X8}, expected {objectCrc:X8})");
                if (attempt >= ObjectAttempts)
                {
                    throw new BleException("The update kept arriving damaged. Move closer to the device and try again.");
                }
            }

            confirmed = await ExecuteAsync(type == ObjectData && last, cancellationToken);
            crc = objectCrc;
            progress?.Report(new TransferProgress(end, data.Length));
        }

        return confirmed;
    }

    private async Task WritePacketsAsync(byte[] data, int start, int end, IProgress<TransferProgress>? progress, CancellationToken cancellationToken)
    {
        var sent = 0;
        for (var offset = start; offset < end; offset += PacketSize)
        {
            var length = Math.Min(PacketSize, end - offset);
            await _packet.WriteAsync(data.AsSpan(offset, length).ToArray(), withResponse: false, cancellationToken);
            sent++;

            if (PacketReceiptInterval > 0 && sent % PacketReceiptInterval == 0)
            {
                // The bootloader counts packets from CREATE, so its receipt is for this point exactly.
                await ReceiveAsync(OpChecksum, cancellationToken);
                progress?.Report(new TransferProgress(offset + length, data.Length));
            }
        }
    }

    /// <summary>
    /// Asks for the checksum of everything received. A receipt notification still on its way (for an earlier point)
    /// is passed over.
    /// </summary>
    private async Task<(int Offset, uint Crc)> ChecksumAsync(int expectedOffset, CancellationToken cancellationToken)
    {
        await WriteControlAsync([OpChecksum], cancellationToken);
        var result = Parse(await ReceiveAsync(OpChecksum, cancellationToken));
        while (result.Offset < expectedOffset)
        {
            // Short of the end: either that was a late receipt and the answer is next, or the device really is short.
            try
            {
                result = Parse(await ReceiveAsync(OpChecksum, cancellationToken, TimeSpan.FromSeconds(1)));
            }
            catch (TimeoutException)
            {
                break;
            }
        }

        return result;

        static (int Offset, uint Crc) Parse(byte[] reply) => reply.Length >= 8
            ? ((int)BinaryPrimitives.ReadUInt32LittleEndian(reply), BinaryPrimitives.ReadUInt32LittleEndian(reply.AsSpan(4)))
            : throw new BleException("The device's checksum reply was too short.");
    }

    /// <summary>
    /// Executes the current object. Returns false only for the last object of the image when the device disconnected
    /// instead of answering: it may have restarted into the new firmware, or turned the image down.
    /// </summary>
    private async Task<bool> ExecuteAsync(bool lastImageObject, CancellationToken cancellationToken)
    {
        try
        {
            await RequestAsync([OpExecute], cancellationToken);
            return true;
        }
        catch (Exception ex) when (lastImageObject && ex is TimeoutException or BleException and not DfuException && !_connection.IsConnected)
        {
            Log?.Invoke("DFU: the device disconnected instead of confirming the last object");
            return false;
        }
    }

    private async Task<byte[]> RequestAsync(byte[] request, CancellationToken cancellationToken)
    {
        await WriteControlAsync(request, cancellationToken);
        return await ReceiveAsync(request[0], cancellationToken);
    }

    private async Task WriteControlAsync(byte[] request, CancellationToken cancellationToken)
    {
        try
        {
            await _control.WriteAsync(request, withResponse: true, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && _connection.IsConnected)
        {
            // As web-bluetooth-dfu does: one more try after a moment (a busy GATT queue, say).
            Log?.Invoke($"DFU: control write failed ({ex.Message}), retrying");
            await Task.Delay(500, cancellationToken);
            await _control.WriteAsync(request, withResponse: true, cancellationToken);
        }
    }

    /// <summary>
    /// The data of the next response to <paramref name="opcode"/>; responses to anything else are skipped.
    /// </summary>
    private async Task<byte[]> ReceiveAsync(byte opcode, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        while (true)
        {
            byte[] response;
            try
            {
                response = await _responses.ReceiveAsync(timeout ?? ResponseTimeout, cancellationToken);
            }
            catch (TimeoutException) when (!_connection.IsConnected)
            {
                throw new BleException("The device disconnected during the update.");
            }

            if (response.Length < 3 || response[0] != OpResponse || response[1] != opcode)
            {
                Log?.Invoke($"DFU: skipped response {Convert.ToHexString(response)} while waiting for {opcode:X2}");
                continue;
            }

            var result = response[2];
            if (result == DfuException.ResultSuccess)
            {
                return response[3..];
            }

            throw new DfuException(opcode, result, result == DfuException.ResultExtendedError && response.Length > 3 ? response[3] : null);
        }
    }

    private static byte[] U16(int value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)value);
        return bytes;
    }

    private static byte[] U32(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)value);
        return bytes;
    }

    public void Dispose() => _responses.Dispose();
}
