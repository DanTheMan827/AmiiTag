using System.Text;
using AmiiTag.Tags;

namespace AmiiTag.Tests;

public class LockOnFuzzerTests
{
    // A real Warp Star response.
    private static byte[] WarpStar() =>
        Convert.FromHexString("02004c980f696fcf5128f89ed4b5ab009c000150423457313720010102000000000000000000000000000000000000000000000000000000000000000000e511");

    private static LockOnField Field(string name) => LockOnFuzzer.Fields.Single(f => f.Name == name);

    [Fact]
    public void Unmodified_RebuildsTheSameValidResponse()
    {
        var fuzzer = new LockOnFuzzer(WarpStar());

        Assert.False(fuzzer.IsModified);
        Assert.Equal(WarpStar(), fuzzer.Build());
        Assert.True(LockOnResponse.HasValidCrc(fuzzer.Build()));
    }

    [Fact]
    public void EditingAField_ResealsTheCrc()
    {
        var fuzzer = new LockOnFuzzer(WarpStar());
        fuzzer.Randomize(Field("Per-unit block"));

        var response = fuzzer.Build();

        Assert.True(fuzzer.IsModified);
        Assert.True(LockOnResponse.HasValidCrc(response));
        // The CRC changed from the original (e5 11).
        Assert.NotEqual(WarpStar()[62..], response[62..]);
        // Only the per-unit block and the CRC differ.
        Assert.Equal(WarpStar().AsSpan(15, 47).ToArray(), response.AsSpan(15, 47).ToArray());
    }

    [Fact]
    public void Set_PadsShortValuesAndRejectsLongOnes()
    {
        var fuzzer = new LockOnFuzzer(WarpStar());
        var numbers = Field("Numbers");

        fuzzer.Set(numbers, [0xAB]);
        Assert.Equal(new byte[] { 0xAB, 0x00, 0x00, 0x00 }, fuzzer.Get(numbers));

        Assert.Throws<TagException>(() => fuzzer.Set(numbers, new byte[5]));
    }

    [Fact]
    public void Add_IncrementsAFieldAsABigEndianNumberAndWraps()
    {
        var fuzzer = new LockOnFuzzer(WarpStar());
        var numbers = Field("Numbers");
        // Warp Star's numbers are 00 9c 00 01.
        fuzzer.Add(numbers, 1);
        Assert.Equal(new byte[] { 0x00, 0x9c, 0x00, 0x02 }, fuzzer.Get(numbers));

        fuzzer.Set(numbers, [0xFF, 0xFF, 0xFF, 0xFF]);
        fuzzer.Add(numbers, 1);
        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x00 }, fuzzer.Get(numbers));

        fuzzer.Add(numbers, -1);
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, fuzzer.Get(numbers));
    }

    [Fact]
    public void SetAscii_WritesTheBatchCode()
    {
        var fuzzer = new LockOnFuzzer(WarpStar());
        var code = Field("Batch code");

        fuzzer.SetAscii(code, "PC6U55");

        Assert.Equal(Encoding.ASCII.GetBytes("PC6U55"), fuzzer.Get(code));
        Assert.True(LockOnResponse.HasValidCrc(fuzzer.Build()));
    }

    [Fact]
    public void Reset_RestoresAFieldAndResetAllClearsEverything()
    {
        var fuzzer = new LockOnFuzzer(WarpStar());
        var block = Field("Per-unit block");

        fuzzer.Randomize(block);
        fuzzer.Reset(block);
        Assert.Equal(WarpStar().AsSpan(2, 13).ToArray(), fuzzer.Get(block));

        fuzzer.Randomize(block);
        fuzzer.Add(Field("Numbers"), 5);
        fuzzer.ResetAll();
        Assert.False(fuzzer.IsModified);
        Assert.Equal(WarpStar(), fuzzer.Build());
    }

    [Fact]
    public void Fields_CoverTheWholeBodyWithoutTheCrc()
    {
        var covered = LockOnFuzzer.Fields.Sum(f => f.Length);
        Assert.Equal(LockOnResponse.BodyLength, covered);

        var expectedOffset = 0;
        foreach (var field in LockOnFuzzer.Fields)
        {
            Assert.Equal(expectedOffset, field.Offset);
            expectedOffset += field.Length;
        }
    }
}
