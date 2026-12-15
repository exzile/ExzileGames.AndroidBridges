using System.Buffers.Binary;

namespace ExzileGames.Assets3D;

/// <summary>Byte ranges for the JSON and embedded binary chunks of a glTF 2.0 model.</summary>
public readonly record struct GlbChunks(ReadOnlyMemory<byte> Json, int BinaryOffset, int BinaryLength)
{
    /// <summary>Locates both chunks without copying the model or acquiring graphics resources.</summary>
    public static GlbChunks Read(ReadOnlyMemory<byte> model)
    {
        var bytes = model.Span;
        if (bytes.Length < 20 || UInt32At(bytes, 0) != 0x46546C67)
            throw new InvalidDataException("Invalid GLB header.");
        if (UInt32At(bytes, 4) != 2)
            throw new NotSupportedException("Only glTF 2.0 GLB assets are supported.");
        if (UInt32At(bytes, 8) != bytes.Length)
            throw new InvalidDataException("GLB length does not match the container.");
        uint jsonLength = UInt32At(bytes, 12);
        if (UInt32At(bytes, 16) != 0x4E4F534A || jsonLength > bytes.Length - 20)
            throw new InvalidDataException("Invalid GLB JSON chunk.");
        int header = 20 + (int)jsonLength;
        if (bytes.Length - header < 8 || UInt32At(bytes, header + 4) != 0x004E4942)
            throw new InvalidDataException("GLB binary chunk is missing.");
        int offset = header + 8;
        uint length = UInt32At(bytes, header);
        if (length > bytes.Length - offset)
            throw new InvalidDataException("GLB binary chunk is truncated.");
        return new(model.Slice(20, (int)jsonLength), offset, (int)length);
    }

    private static uint UInt32At(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
}
