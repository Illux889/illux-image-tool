using System.Buffers.Binary;
using System.IO.Compression;

namespace Illux.ImageTool.Pdf.Input;

/// <summary>
/// FlateDecode data (a zlib stream, RFC 1950) for the page content <see cref="PdfPageScaler"/> joins: decoded only when
/// that is certainly exact, encoded losslessly.
/// </summary>
internal static class PdfFlate
{
    /// <summary>
    /// The decoded data, or <see cref="InvalidDataException"/> when it is not one complete zlib stream: a damaged or
    /// truncated stream, or one whose Adler-32 check value (the last four bytes, only PDF white-space may follow) does
    /// not match what was decoded. A truncated stream is refused rather than joined in part.
    /// </summary>
    public static byte[] Decode(ReadOnlySpan<byte> data, string what)
    {
        byte[] decoded;
        try
        {
            using var input = new MemoryStream(data.ToArray(), writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            decoded = output.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            throw new InvalidDataException($"{what} cannot be decoded ({PdfImageScanner.FirstLine(ex.Message)})", ex);
        }
        if (!EndsWithChecksum(data, Adler32(decoded)))
            throw new InvalidDataException($"{what} is not one complete FlateDecode stream");
        return decoded;
    }

    /// <summary>The data as a zlib stream (FlateDecode), lossless.</summary>
    public static byte[] Encode(ReadOnlySpan<byte> data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(data);
        return output.ToArray();
    }

    /// <summary>The zlib stream ends in <paramref name="checksum"/> (big-endian), followed by nothing but PDF white-space.</summary>
    private static bool EndsWithChecksum(ReadOnlySpan<byte> data, uint checksum)
    {
        Span<byte> expected = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(expected, checksum);
        for (var end = data.Length; end >= 6; end--)
        {
            if (data[(end - 4)..end].SequenceEqual(expected)) return true;
            if (!IsWhiteSpace(data[end - 1])) return false;
        }
        return false;
    }

    /// <summary>ISO 32000-1, 7.2.2: NUL, TAB, LF, FF, CR and SPACE.</summary>
    private static bool IsWhiteSpace(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;

    private static uint Adler32(ReadOnlySpan<byte> data)
    {
        // RFC 1950 8.2; 5552 bytes is the most that can be summed before the 32-bit sums could overflow.
        const uint Mod = 65521;
        uint a = 1, b = 0;
        while (data.Length > 0)
        {
            var block = data[..Math.Min(5552, data.Length)];
            foreach (var value in block)
            {
                a += value;
                b += a;
            }
            a %= Mod;
            b %= Mod;
            data = data[block.Length..];
        }
        return (b << 16) | a;
    }
}
