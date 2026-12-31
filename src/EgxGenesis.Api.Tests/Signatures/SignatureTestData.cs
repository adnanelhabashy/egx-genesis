using System.IO.Compression;
using System.Text;
using PdfSharpDocument = PdfSharp.Pdf.PdfDocument;

namespace EgxGenesis.Api.Tests.Signatures;

/// <summary>Small deterministic PDF/PNG/JPEG fixtures for the Signature Step tests plus the
/// real Chromium-rendered Arabic PDF fixture (embedded font and ToUnicode mapping).</summary>
internal static class SignatureTestData
{
    public static byte[] Pdf(int pages, params string[] contentStreams) =>
        BuildPdf(pages, "", "", contentStreams);

    public static byte[] PdfWithCatalog(string catalogExtra, params string[] contentStreams) =>
        BuildPdf(1, catalogExtra, "", contentStreams);

    public static byte[] PdfWithPageExtra(string pageExtra, params string[] contentStreams) =>
        BuildPdf(1, "", pageExtra, contentStreams);

    private static byte[] BuildPdf(int pages, string catalogExtra, string pageExtra, string[] contentStreams)
    {
        var objects = new List<byte[]>();
        // 1 Catalog, 2 Pages, 3 Font; page i at 4+2i, content i at 5+2i.
        objects.Add(Ascii($"<< /Type /Catalog /Pages 2 0 R {catalogExtra} >>"));
        var kids = string.Join(" ", Enumerable.Range(0, pages).Select(i => $"{3 + 2 * i} 0 R"));
        objects.Add(Ascii($"<< /Type /Pages /Kids [{kids}] /Count {pages} >>"));
        var fontId = 3 + 2 * pages;
        for (var i = 0; i < pages; i++)
        {
            objects.Add(Ascii($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] " +
                $"/Resources << /Font << /F1 {fontId} 0 R >> >> /Contents {4 + 2 * i} 0 R {pageExtra} >>"));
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

    public static byte[] RealArabicPdf() =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "text-ar.pdf"));

    public static byte[] EncryptedPdf()
    {
        using var document = new PdfSharpDocument();
        document.AddPage();
        document.SecuritySettings.UserPassword = "secret";
        document.SecuritySettings.OwnerPassword = "owner";
        using var buffer = new MemoryStream();
        document.Save(buffer, false);
        return buffer.ToArray();
    }

    /// <summary>All decoded PDF streams as Latin-1 text (FlateDecode applied via PDFsharp) for
    /// assertions on the rendered Arabic text, embedded font and ToUnicode map.</summary>
    public static IReadOnlyList<string> DecodedStreams(byte[] pdf)
    {
        var streams = new List<string>();
        using var input = new MemoryStream(pdf, writable: false);
        using var document = PdfSharp.Pdf.IO.PdfReader.Open(input, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        foreach (var item in document.Internals.AllObjects)
        {
            if (item is not PdfSharp.Pdf.PdfDictionary dictionary || dictionary.Stream is null) continue;
            byte[]? bytes;
            try { bytes = dictionary.Stream.UnfilteredValue; }
            catch (Exception) { bytes = dictionary.Stream.Value; }
            if (bytes is { Length: > 0 }) streams.Add(Encoding.Latin1.GetString(bytes));
        }
        return streams;
    }

    /// <summary>The Arabic text Chromium emitted as /ActualText markers in the real fixture.</summary>
    public static string RenderedArabicText(byte[] pdf)
    {
        var text = new StringBuilder();
        foreach (var stream in DecodedStreams(pdf))
        {
            foreach (System.Text.RegularExpressions.Match match in
                System.Text.RegularExpressions.Regex.Matches(stream, @"/ActualText\s*<FEFF([0-9A-Fa-f]+)>"))
            {
                var hex = match.Groups[1].Value;
                for (var i = 0; i + 3 < hex.Length; i += 4)
                    text.Append((char)Convert.ToUInt16(hex.Substring(i, 4), 16));
            }
        }
        return text.ToString();
    }

    /// <summary>A PDF 1.5 object stream (compressed) holding a JavaScript action referenced by
    /// a page annotation, so a raw byte search cannot see the action (T15).</summary>
    public static byte[] CompressedObjectStreamActionPdf()
    {
        var output = new MemoryStream();
        output.Write(Ascii("%PDF-1.5\n%\xE2\xE3\xCF\xD3\n"));
        var offsets = new long[8];
        void WriteObject(int number, byte[] body)
        {
            offsets[number] = output.Position;
            output.Write(Ascii($"{number} 0 obj\n"));
            output.Write(body);
            output.Write(Ascii("\nendobj\n"));
        }
        WriteObject(1, Ascii("<< /Type /Catalog /Pages 2 0 R >>"));
        WriteObject(2, Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"));
        WriteObject(3, Ascii("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] " +
            "/Resources << >> /Contents 4 0 R /Annots [5 0 R] >>"));
        var content = Ascii("BT ET");
        var contentStream = new MemoryStream();
        contentStream.Write(Ascii($"<< /Length {content.Length} >>\nstream\n"));
        contentStream.Write(content);
        contentStream.Write(Ascii("\nendstream"));
        WriteObject(4, contentStream.ToArray());
        var compressedBody = Ascii("<< /S /JavaScript /JS (app.alert(1)) >>");
        var header = Ascii("5 0 ");
        var objectStream = new MemoryStream();
        using (var zlib = new ZLibStream(objectStream, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(header);
            zlib.Write(compressedBody);
        }
        var compressed = objectStream.ToArray();
        var wrapped = new MemoryStream();
        wrapped.Write(Ascii($"<< /Type /ObjStm /N 1 /First {header.Length} /Filter /FlateDecode " +
            $"/Length {compressed.Length} >>\nstream\n"));
        wrapped.Write(compressed);
        wrapped.Write(Ascii("\nendstream"));
        WriteObject(6, wrapped.ToArray());
        var xrefOffset = output.Position;
        var entries = new MemoryStream();
        void Entry(byte type, long field2, int field3)
        {
            entries.WriteByte(type);
            entries.WriteByte((byte)(field2 >> 24));
            entries.WriteByte((byte)(field2 >> 16));
            entries.WriteByte((byte)(field2 >> 8));
            entries.WriteByte((byte)field2);
            entries.WriteByte((byte)(field3 >> 8));
            entries.WriteByte((byte)field3);
        }
        Entry(0, 0, 65535);
        for (var i = 1; i <= 4; i++) Entry(1, offsets[i], 0);
        Entry(2, 6, 0); // object 5 is compressed inside object stream 6, index 0
        Entry(1, offsets[6], 0);
        Entry(1, xrefOffset, 0);
        var table = entries.ToArray();
        output.Write(Ascii($"7 0 obj\n<< /Type /XRef /Size 8 /W [1 4 2] /Root 1 0 R /Length {table.Length} >>\nstream\n"));
        output.Write(table);
        output.Write(Ascii("\nendstream\nendobj\n"));
        output.Write(Ascii($"startxref\n{xrefOffset}\n%%EOF\n"));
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
}
