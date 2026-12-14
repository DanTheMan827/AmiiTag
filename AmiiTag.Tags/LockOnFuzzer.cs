namespace AmiiTag.Tags;

/// <summary>
/// A named part of the 64 byte v3 lock-on response, for editing it a field at a time.
/// </summary>
/// <param name="Name">A short label ("Per-unit block").</param>
/// <param name="Offset">Where it starts in the response.</param>
/// <param name="Length">How many bytes.</param>
/// <param name="Ascii">Shown and edited as text rather than hex (the batch code).</param>
/// <param name="Authenticated">The game is believed to authenticate this part (bytes 0x00-0x19), so changing it most
/// likely makes the figure invalid; useful to confirm, but not where a vehicle swap is expected to work.</param>
public sealed record LockOnField(string Name, int Offset, int Length, bool Ascii = false, bool Authenticated = false)
{
    public ReadOnlySpan<byte> Read(ReadOnlySpan<byte> response) => response.Slice(Offset, Length);
}

/// <summary>
/// Holds a v3 lock-on response as editable fields and reseals the CRC after every change, so a figure can be emulated
/// with altered lock-on data to see how a game reacts. The CRC field itself is never edited; it always follows the body.
/// </summary>
/// <remarks>
/// The field map, by offset into the 64 byte response:
/// <list type="bullet">
/// <item>0x00-0x01 header (02 00 on every known figure);</item>
/// <item>0x02-0x0E the 13 byte per-unit block, different on every copy and the likely home of the encrypted vehicle id;</item>
/// <item>0x0F-0x12 two 16 bit numbers, probably a serial or counter;</item>
/// <item>0x13-0x18 an ASCII batch/date code ("PC6U55"), shared between different vehicles;</item>
/// <item>0x19 a trailing space (0x20);</item>
/// <item>0x1A-0x1B 01 01, probably a version; 0x1C 02 on Warp Star, 04 elsewhere (the game reportedly ignores it);</item>
/// <item>0x1D-0x3D reserved (zero on every known figure);</item>
/// <item>0x3E-0x3F CRC-16/MCRF4XX of 0x00-0x3D, big endian.</item>
/// </list>
/// 0x00-0x19 is reportedly authenticated by the game.
/// </remarks>
public sealed class LockOnFuzzer
{
    /// <summary>
    /// The editable fields (everything but the CRC), in order.
    /// </summary>
    public static readonly IReadOnlyList<LockOnField> Fields =
    [
        new("Header", 0x00, 2, Authenticated: true),
        new("Per-unit block", 0x02, 13, Authenticated: true),
        new("Numbers", 0x0F, 4, Authenticated: true),
        new("Batch code", 0x13, 6, Ascii: true, Authenticated: true),
        new("Separator", 0x19, 1, Authenticated: true),
        new("Version", 0x1A, 2),
        new("Flag", 0x1C, 1),
        new("Reserved", 0x1D, 33),
    ];

    private readonly byte[] _original;
    private readonly byte[] _body;

    /// <param name="response">A full 64 byte response to start from (a figure's, or a generated one).</param>
    /// <exception cref="TagException">Not 64 bytes.</exception>
    public LockOnFuzzer(ReadOnlySpan<byte> response)
    {
        if (response.Length != LockOnResponse.Length)
        {
            throw new TagException($"A lock-on response is {LockOnResponse.Length} bytes (got {response.Length}).");
        }

        _original = response.ToArray();
        _body = response.ToArray();
    }

    /// <summary>
    /// The current response, with the CRC resealed over the edited body.
    /// </summary>
    public byte[] Build() => LockOnResponse.Reseal(_body);

    /// <summary>
    /// The current bytes of a field.
    /// </summary>
    public byte[] Get(LockOnField field) => _body.AsSpan(field.Offset, field.Length).ToArray();

    /// <summary>
    /// Replaces a field's bytes. A value shorter than the field is right padded with zeros; longer is rejected.
    /// </summary>
    /// <exception cref="TagException">The value is longer than the field.</exception>
    public void Set(LockOnField field, ReadOnlySpan<byte> value)
    {
        if (value.Length > field.Length)
        {
            throw new TagException($"{field.Name} holds {field.Length} bytes (got {value.Length}).");
        }

        _body.AsSpan(field.Offset, field.Length).Clear();
        value.CopyTo(_body.AsSpan(field.Offset, field.Length));
    }

    /// <summary>
    /// Sets a field from ASCII text (the batch code). Characters beyond the field length are rejected.
    /// </summary>
    public void SetAscii(LockOnField field, string text) =>
        Set(field, System.Text.Encoding.ASCII.GetBytes(text));

    /// <summary>
    /// Restores a field to the response the fuzzer started from.
    /// </summary>
    public void Reset(LockOnField field) =>
        _original.AsSpan(field.Offset, field.Length).CopyTo(_body.AsSpan(field.Offset, field.Length));

    /// <summary>
    /// Restores every field to the starting response.
    /// </summary>
    public void ResetAll() => _original.CopyTo(_body.AsSpan());

    /// <summary>
    /// Whether the body differs from the response the fuzzer started from.
    /// </summary>
    public bool IsModified => !_body.AsSpan().SequenceEqual(_original);

    /// <summary>
    /// Treats a field's bytes as a big-endian unsigned number and adds <paramref name="delta"/> (which may be
    /// negative), wrapping within the field. For stepping a serial or counter between game scans.
    /// </summary>
    public void Add(LockOnField field, long delta)
    {
        var span = _body.AsSpan(field.Offset, field.Length);
        long value = 0;
        foreach (var b in span)
        {
            value = (value << 8) | b;
        }

        var modulus = field.Length >= 8 ? 0 : 1L << (field.Length * 8);
        value += delta;
        if (modulus > 0)
        {
            value %= modulus;
            if (value < 0)
            {
                value += modulus;
            }
        }

        for (var i = span.Length - 1; i >= 0; i--)
        {
            span[i] = (byte)(value & 0xFF);
            value >>= 8;
        }
    }

    /// <summary>
    /// Fills a field with random bytes (fuzzing the encrypted block or the numbers).
    /// </summary>
    public void Randomize(LockOnField field) =>
        System.Security.Cryptography.RandomNumberGenerator.Fill(_body.AsSpan(field.Offset, field.Length));
}
