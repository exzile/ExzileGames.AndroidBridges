using System.Buffers.Binary;
using ExzileGames.Assets3D;
using Xunit;

namespace BridgeWorkflow.Tests;

public class GlbChunksTests
{
    // GLB 2.0 with a padded JSON object and a four-byte embedded buffer.
    private static byte[] Model() => Convert.FromHexString(
        "676C54460200000024000000040000004A534F4E7B7D20200400000042494E0001020304");

    [Fact]
    public void LocatesChunksWithoutCopyingPayload()
    {
        var model = Model();
        var chunks = GlbChunks.Read(model);
        Assert.Equal("{}  "u8.ToArray(), chunks.Json.ToArray());
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, model.AsSpan(chunks.BinaryOffset, chunks.BinaryLength).ToArray());
        model[20] = 1;
        Assert.Equal(1, chunks.Json.Span[0]);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(24)]
    public void RejectsOutOfBoundsLengths(int offset)
    {
        var model = Model();
        BinaryPrimitives.WriteUInt32LittleEndian(model.AsSpan(offset), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => GlbChunks.Read(model));
    }
}
