using AmiiTag.Bluetooth;

namespace AmiiTag.Dfu;

/// <summary>
/// The bootloader turned down a request.
/// </summary>
public sealed class DfuException : BleException
{
    public DfuException(byte opcode, byte result, byte? extendedError = null)
        : base(Describe(result, extendedError))
    {
        Opcode = opcode;
        Result = result;
        ExtendedError = extendedError;
    }

    public byte Opcode { get; }

    /// <summary>
    /// The response's result code (1 is success, B means <see cref="ExtendedError"/> says more).
    /// </summary>
    public byte Result { get; }

    public byte? ExtendedError { get; }

    /// <summary>
    /// The update was built for different hardware (another board, or another SoftDevice): nothing was written.
    /// </summary>
    public bool IsWrongHardware => ExtendedError is ExtHardwareVersion or ExtSoftDeviceVersion;

    public const byte ResultSuccess = 0x01;
    public const byte ResultExtendedError = 0x0B;
    public const byte ExtFirmwareVersion = 0x05;
    public const byte ExtHardwareVersion = 0x06;
    public const byte ExtSoftDeviceVersion = 0x07;

    private static string Describe(byte result, byte? extended) => result switch
    {
        0x00 => "The device didn't recognise the request.",
        0x02 => "The device doesn't support this request.",
        0x03 => "The device rejected a request parameter.",
        0x04 => "The device doesn't have room for the update.",
        0x05 => "The device rejected the update: it doesn't match the device, or its signature is wrong.",
        0x07 => "The device doesn't accept this kind of data.",
        0x08 => "The device wasn't ready for this step of the update.",
        0x0A => "The device couldn't complete the update step.",
        ResultExtendedError => extended switch
        {
            0x02 => "The device couldn't read the update's init packet.",
            0x03 => "The device doesn't support this kind of update.",
            0x04 => "The update's init packet is invalid or incomplete.",
            ExtFirmwareVersion => "The device only accepts newer firmware than this.",
            ExtHardwareVersion => "This update is for different hardware.",
            ExtSoftDeviceVersion => "This update is for different hardware (it needs another SoftDevice).",
            0x08 => "The update isn't signed.",
            0x09 => "The device doesn't support the update's hash type.",
            0x0A => "The device couldn't check the update's hash.",
            0x0B => "The device doesn't support the update's signature type.",
            0x0C => "The update didn't arrive intact (its hash doesn't match). Try again.",
            0x0D => "The device doesn't have room for the update.",
            var code => $"The device reported DFU error 0x{code:X2}.",
        },
        _ => $"The device reported DFU result 0x{result:X2}.",
    };
}
