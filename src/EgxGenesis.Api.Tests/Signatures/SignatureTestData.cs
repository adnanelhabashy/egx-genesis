using System.IO.Compression;
using System.Text;

namespace EgxGenesis.Api.Tests.Signatures;

/// <summary>Small deterministic PDF/PNG/JPEG fixtures for the Signature Step tests: a valid
/// multi-page PDF with an uncompressed content stream (so Arabic bytes survive and can be
/// asserted through PDFsharp's page import without another PDF parser in the product).</summary>
internal static class SignatureTestData
{
    public static string ArabicHex(string text)
    {
        var bytes = Encoding.BigEndianUnicode.GetBytes(text);
        return "FEFF" + Convert.ToHexString(bytes);
    }

    public static byte[] Pdf(int pages, params string[] contentStreams)
    {
        var objects = new List<byte[]>();
        // 1 Catalog, 2 Pages, 3 Font; page i at 4+2i, content i at 5+2i.
        objects.Add(Ascii("<< /Type /Catalog /Pages 2 0 R >>"));
        var kids = string.Join(" ", Enumerable.Range(0, pages).Select(i => $"{3 + 2 * i} 0 R"));
        objects.Add(Ascii($"<< /Type /Pages /Kids [{kids}] /Count {pages} >>"));
        var fontId = 3 + 2 * pages;
        for (var i = 0; i < pages; i++)
        {
            objects.Add(Ascii($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] " +
                $"/Resources << /Font << /F1 {fontId} 0 R >> >> /Contents {4 + 2 * i} 0 R >>"));
            var content = contentStreams.Length > i ? contentStreams[i]
                : $"BT /F1 12 Tf 72 {720 - i * 20} Td (Page {i + 1}) Tj ET";
            var contentBytes = Encoding.ASCII.GetBytes(content);
            var stream = new MemoryStream();
            stream.Write(Ascii($"<< /Length {contentBytes.Length} >>\nstream\n"));
            stream.Write(contentBytes);
            stream.Write(Ascii("\nendstream"));
            objects.Add(stream.ToArray());
        }
        objects.Add(Ascii($"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));

        var output = new MemoryStream();
        output.Write(Ascii("%PDF-1.6\n%\xE2\xE3\xCF\xD3\n"));
        var offsets = new List<long>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(output.Position);
            output.Write(Ascii($"{i + 1} 0 obj\n"));
            output.Write(objects[i]);
            output.Write(Ascii("\nendobj\n"));
        }
        var xref = output.Position;
        output.Write(Ascii($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n"));
        foreach (var offset in offsets)
            output.Write(Ascii($"{offset:D10} 00000 n \n"));
        output.Write(Ascii($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"));
        return output.ToArray();
    }

    public static byte[] ValidPng()
    {
        // 2x1 RGB PNG with one IDAT; no metadata chunks.
        var raw = new byte[] { 0, 255, 0, 0, 0, 255, 0 }; // filter byte + two RGB pixels
        return Png(2, 1, raw);
    }

    public static byte[] PngWithText(string keyword, string value)
    {
        var basePng = ValidPng();
        var textData = Encoding.ASCII.GetBytes(keyword + "\0" + value);
        var chunk = PngChunk("tEXt", textData);
        // Insert the metadata chunk right after IHDR (8 magic + 25 IHDR chunk).
        var output = new byte[basePng.Length + chunk.Length];
        Buffer.BlockCopy(basePng, 0, output, 0, 33);
        Buffer.BlockCopy(chunk, 0, output, 33, chunk.Length);
        Buffer.BlockCopy(basePng, 33, output, 33 + chunk.Length, basePng.Length - 33);
        return output;
    }

    private static byte[] Png(int width, int height, byte[] raw)
    {
        var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        WriteInt(ihdr, 0, width);
        WriteInt(ihdr, 4, height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        output.Write(PngChunk("IHDR", ihdr));
        using (var compressed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
                zlib.Write(raw);
            output.Write(PngChunk("IDAT", compressed.ToArray()));
        }
        output.Write(PngChunk("IEND", []));
        return output.ToArray();
    }

    private static byte[] PngChunk(string type, byte[] data)
    {
        var chunk = new byte[12 + data.Length];
        WriteInt(chunk, 0, data.Length);
        Encoding.ASCII.GetBytes(type, 0, 4, chunk, 4);
        Buffer.BlockCopy(data, 0, chunk, 8, data.Length);
        var crc = Crc32(chunk.AsSpan(4, 4 + data.Length));
        chunk[8 + data.Length] = (byte)(crc >> 24);
        chunk[9 + data.Length] = (byte)(crc >> 16);
        chunk[10 + data.Length] = (byte)(crc >> 8);
        chunk[11 + data.Length] = (byte)crc;
        return chunk;
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    private static void WriteInt(byte[] target, int offset, int value)
    {
        target[offset] = (byte)(value >> 24);
        target[offset + 1] = (byte)(value >> 16);
        target[offset + 2] = (byte)(value >> 8);
        target[offset + 3] = (byte)value;
    }

    public static byte[] JpegWithExif()
    {
        // Minimal JPEG envelope: SOI, APP1 EXIF, SOF0 2x1, SOS + tiny scan, EOI.
        var output = new MemoryStream();
        output.Write([0xFF, 0xD8]);
        WriteSegment(output, 0xE1, "Exif\0\0secret-location"u8.ToArray());
        var sof = new byte[] { 8, 0, 1, 0, 2, 1, 1, 0x11, 0 };
        WriteSegment(output, 0xC0, sof);
        var sos = new byte[] { 1, 1, 0, 0, 63, 0 };
        WriteSegment(output, 0xDA, sos);
        output.Write([0x12, 0x34, 0xFF, 0xD9]);
        return output.ToArray();
    }

    private static void WriteSegment(Stream output, byte marker, byte[] body)
    {
        output.WriteByte(0xFF);
        output.WriteByte(marker);
        output.WriteByte((byte)((body.Length + 2) >> 8));
        output.WriteByte((byte)((body.Length + 2) & 0xFF));
        output.Write(body);
    }

    public static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    /// <summary>All PDF stream bodies (decoded when FlateDecode) for content assertions.</summary>
    public static IReadOnlyList<byte[]> PdfStreams(byte[] pdf)
    {
        var streams = new List<byte[]>();
        var start = 0;
        while (true)
        {
            var marker = IndexOf(pdf, "stream"u8.ToArray(), start);
            if (marker < 0) break;
            var bodyStart = marker + 6;
            if (bodyStart < pdf.Length && pdf[bodyStart] == (byte)'\r') bodyStart++;
            if (bodyStart < pdf.Length && pdf[bodyStart] == (byte)'\n') bodyStart++;
            var end = IndexOf(pdf, "endstream"u8.ToArray(), bodyStart);
            if (end < 0) break;
            var length = end - bodyStart;
            if (length > 0 && length < 4 * 1024 * 1024)
            {
                var body = pdf.AsSpan(bodyStart, length).ToArray();
                var dictStart = Math.Max(0, marker - 200);
                var dict = Encoding.ASCII.GetString(pdf, dictStart, marker - dictStart);
                if (dict.Contains("/FlateDecode", StringComparison.Ordinal))
                {
                    try
                    {
                        using var input = new MemoryStream(body);
                        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                        using var decoded = new MemoryStream();
                        zlib.CopyTo(decoded);
                        streams.Add(decoded.ToArray());
                    }
                    catch (InvalidDataException)
                    {
                        streams.Add(body);
                    }
                }
                else streams.Add(body);
            }
            start = end + 9;
        }
        return streams;
    }

    private static int IndexOf(byte[] haystack, byte[] needle, int start)
    {
        for (var i = start; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
                if (haystack[i + j] != needle[j]) { match = false; break; }
            if (match) return i;
        }
        return -1;
    }
}
