using System.IO.Ports;
using System.Threading.Channels;
using Microsoft.Win32;
using AmiiTag.Nfc;
using AmiiTag.Nfc.Mfrc522;

namespace AmiiTag.Maui.NfcProviders;

/// <summary>
/// COM ports through System.IO.Ports, for MFRC522 and PN532 readers on USB serial adapters (driven directly in UART mode).
/// </summary>
/// <remarks>
/// Ports of a Flipper Zero are left out: probing its USB serial (CLI) port with MFRC522 commands crashes it.
/// </remarks>
public sealed class SystemSerialPortFactory : ISerialPortFactory
{
    /// <summary>
    /// The Flipper Zero's USB serial ID (its CLI). Composite variants (&amp;MI_xx) match too.
    /// </summary>
    private const string FlipperUsbId = "VID_0483&PID_5740";

    public bool IsSupported => true;

    public Task<IReadOnlyList<NfcReaderInfo>> GetPortsAsync(CancellationToken cancellationToken = default)
    {
        var excluded = FlipperPorts();
        IReadOnlyList<NfcReaderInfo> ports = SerialPort.GetPortNames()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(name => !excluded.Contains(name))
            .OrderBy(name => name.Length)
            .ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Select(name => new NfcReaderInfo(name, name))
            .ToList();
        return Task.FromResult(ports);
    }

    /// <summary>
    /// The COM ports Windows has assigned to a Flipper Zero, from the USB device entries in the registry.
    /// </summary>
    private static HashSet<string> FlipperPorts()
    {
        var ports = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
            if (usb == null)
            {
                return ports;
            }

            foreach (var deviceName in usb.GetSubKeyNames())
            {
                if (!deviceName.StartsWith(FlipperUsbId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                using var device = usb.OpenSubKey(deviceName);
                foreach (var instance in device?.GetSubKeyNames() ?? [])
                {
                    using var parameters = device!.OpenSubKey(instance + @"\Device Parameters");
                    if (parameters?.GetValue("PortName") is string portName)
                    {
                        ports.Add(portName);
                    }
                }
            }
        }
        catch
        {
            // No access to the device registry: list every port.
        }

        return ports;
    }

    public Task<ISerialPortStream> OpenAsync(string portId, int baudRate, CancellationToken cancellationToken = default)
    {
        if (FlipperPorts().Contains(portId))
        {
            throw new NfcException($"{portId} is a Flipper Zero, not a supported NFC serial reader.");
        }

        var port = new SerialPort(portId, baudRate)
        {
            ReadTimeout = SerialPort.InfiniteTimeout,
            WriteTimeout = 2000,
            DtrEnable = true,
            RtsEnable = true,
        };

        try
        {
            port.Open();
        }
        catch (Exception ex)
        {
            port.Dispose();
            throw new NfcException($"Couldn't open {portId}: {ex.Message}", ex);
        }

        return Task.FromResult<ISerialPortStream>(new SystemSerialPortStream(port));
    }

    /// <summary>
    /// Reads on a background loop so cancellation never leaves an orphaned read on the port.
    /// </summary>
    /// <remarks>
    /// The loop never leaves a read waiting on the port: it waits for the port's data-received event (or a short poll)
    /// and reads only the bytes already there. Some USB serial drivers keep cancelling a waiting overlapped read
    /// (ERROR_OPERATION_ABORTED), even with nothing else going on, which ended the old read loop and flooded the debug
    /// output with exceptions.
    /// </remarks>
    private sealed class SystemSerialPortStream : ISerialPortStream
    {
        /// <summary>
        /// How often the port is checked for bytes when no data-received event comes (it isn't promised for every byte).
        /// </summary>
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(20);

        private readonly SerialPort _port;
        private readonly Channel<byte[]> _received = Channel.CreateUnbounded<byte[]>();
        private readonly SemaphoreSlim _dataReady = new(0, int.MaxValue);
        private byte[]? _pending;
        private int _pendingOffset;
        private volatile bool _disposed;

        public SystemSerialPortStream(SerialPort port)
        {
            _port = port;
            _port.DataReceived += OnDataReceived;
            _ = Task.Run(PumpAsync);
        }

        private void OnDataReceived(object? sender, SerialDataReceivedEventArgs e)
        {
            if (!_disposed)
            {
                _dataReady.Release();
            }
        }

        private async Task PumpAsync()
        {
            var buffer = new byte[256];
            try
            {
                while (!_disposed && _port.IsOpen)
                {
                    await _dataReady.WaitAsync(PollInterval);
                    int available;
                    while (!_disposed && (available = _port.BytesToRead) > 0)
                    {
                        // Only what's already there, so this returns at once.
                        var read = _port.Read(buffer, 0, Math.Min(available, buffer.Length));
                        if (read <= 0)
                        {
                            break;
                        }

                        _received.Writer.TryWrite(buffer.AsSpan(0, read).ToArray());
                    }
                }
            }
            catch
            {
                // Port closed or unplugged.
            }
            finally
            {
                _received.Writer.TryComplete();
            }
        }

        // No flush after writing: the bytes are already with the driver once the write completes, and some USB serial
        // drivers handle a flush by cancelling I/O on the port.
        public async Task WriteAsync(byte[] data, CancellationToken cancellationToken = default) =>
            await _port.BaseStream.WriteAsync(data, cancellationToken);

        public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken = default)
        {
            if (_pending == null)
            {
                try
                {
                    _pending = await _received.Reader.ReadAsync(cancellationToken);
                }
                catch (ChannelClosedException)
                {
                    throw new IOException("The serial port was closed.");
                }

                _pendingOffset = 0;
            }

            var take = Math.Min(count, _pending.Length - _pendingOffset);
            Array.Copy(_pending, _pendingOffset, buffer, offset, take);
            _pendingOffset += take;
            if (_pendingOffset >= _pending.Length)
            {
                _pending = null;
            }

            return take;
        }

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            _port.DataReceived -= OnDataReceived;
            try
            {
                _port.Close();
            }
            catch
            {
            }

            _port.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
