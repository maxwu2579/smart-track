namespace SmartTrack.ClientCore.Scanning;

/// <summary>
/// Recognises a fully written JPEG, PNG or BMP from its own structure, so a preview need not wait for the file
/// to stay unchanged. Only a positive answer is trusted; anything else falls back to the stability wait.
/// </summary>
public static class ImageFileCheck
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    // Length 0, type "IEND", CRC: the fixed last 12 bytes of every PNG.
    private static readonly byte[] PngEnd = [0, 0, 0, 0, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];

    public static bool LooksComplete(string path, ReadOnlySpan<byte> bytes) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => IsCompleteJpeg(bytes),
            ".png" => IsCompletePng(bytes),
            ".bmp" => IsCompleteBmp(bytes),
            _ => false,
        };

    /// <summary>Starts with SOI (FF D8) and ends with EOI (FF D9).</summary>
    public static bool IsCompleteJpeg(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[^2] == 0xFF && bytes[^1] == 0xD9;

    /// <summary>Starts with the PNG signature and ends with the IEND chunk.</summary>
    public static bool IsCompletePng(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= PngSignature.Length + PngEnd.Length
        && bytes.StartsWith(PngSignature) && bytes.EndsWith(PngEnd);

    /// <summary>"BM" and a header file size equal to the length on disk.</summary>
    public static bool IsCompleteBmp(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 14 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M'
        && System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes[2..6]) == (uint)bytes.Length;
}
