using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.CrossReference;
using UglyToad.PdfPig.Exceptions;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace Illux.ImageTool.Pdf.Input;

/// <summary>
/// Writes a PDF again in full with some image streams replaced (rulings P1, P1b) and some pages scaled (design 6.3,
/// <see cref="PdfPageScaler"/>). PdfPig reads the input's
/// cross-reference data and objects; every object is then written as a plain object, followed by one classic
/// cross-reference table and trailer:
/// <list type="bullet">
/// <item>an unchanged object stored plainly in the input is copied byte for byte from <c>n g obj</c> through
/// <c>endobj</c> (<see cref="PdfRawObjects"/>), indirect <c>/Length</c> and all;</item>
/// <item>a replaced image, a scaled page (and the annotations and <c>/Annots</c> arrays it moves) and an object that
/// lived in an object stream are written again with <see cref="PdfSyntax"/>, which refuses anything it cannot write
/// exactly; a written stream gets a direct <c>/Length</c>;</item>
/// <item>the two new streams of each scaled page (its drawing as a form, and the stream that draws it) are numbered
/// after the highest object number of the input;</item>
/// <item>object streams, cross-reference streams and a linearization dictionary are left out (their numbers become
/// free entries for the next generation);</item>
/// <item>the header is the input's own <c>%PDF-x.y</c> (never lowered); the trailer has <c>/Size</c>, <c>/Root</c>,
/// <c>/Info</c> and <c>/ID</c> only. Ruling Q18: with replacements or scaled pages, the second <c>/ID</c> element
/// becomes the MD5 of the first element and of each object written anew (a replaced object's dictionary and data, a
/// rewritten object's body, a new stream's dictionary and data) in object order (the same input, replacements and pages
/// give the same file); the first element is kept. Without either <c>/ID</c> is kept as it is.</item>
/// </list>
/// A replacement's data is copied from its file (<see cref="PdfImageStream.DataPath"/>), so only one buffer of it is in
/// memory at a time. PdfPig 0.1.16 does not cache stream objects it reads at their cross-reference offset, so each
/// copied stream's data is held only while that object is copied (a file whose table PdfPig has to rebuild by reading
/// the whole file is the exception, and such a file is refused here anyway: its objects are not where the table says).
/// The output is written to a temporary file next to <c>outputPdf</c> and moved into place when complete.
/// </summary>
public static class PdfRewriter
{
    /// <summary>
    /// Writes <paramref name="outputPdf"/>: <paramref name="inputPdf"/> with exactly the objects in
    /// <paramref name="replacements"/> given new dictionaries and data (each dictionary is PDF syntax, as
    /// <see cref="PdfImageEncoder"/> writes it; its <c>/Length</c> is replaced by the data length; the data files must stay
    /// in place until this returns). An existing file at
    /// <paramref name="outputPdf"/> is replaced only on success; on any exception nothing new is left there. Each page
    /// object in <paramref name="pages"/> is scaled by its transform (see <see cref="PdfPageScaler"/>); null or empty
    /// writes exactly what the call without it writes. Throws:
    /// <list type="bullet">
    /// <item><see cref="ArgumentException"/>: the caller's fault (output = input, an object the input does not have, a
    /// replacement dictionary that is not exactly one dictionary or cannot be written exactly, a data file that is
    /// missing; a page that is not a page of the input or is also replaced, a transform that is not finite or does not
    /// scale by factors above 0);</item>
    /// <item><see cref="InvalidDataException"/>: the input cannot be parsed, an object cannot be read, or an object's
    /// bytes are not where its cross-reference entry and length say; a scaled page without a usable <c>/MediaBox</c>,
    /// with a box that is not a rectangle, sharing an object with a page scaled differently, or with content that cannot
    /// be drawn exactly as a form; a trailer <c>/Size</c> that is impossible;</item>
    /// <item><see cref="NotSupportedException"/>: an encrypted input (<c>encrypted PDFs are not supported</c>), or an
    /// object from an object stream (or the trailer) that cannot be written back exactly;</item>
    /// <item><see cref="IOException"/>: reading or writing the files.</item>
    /// </list>
    /// If the temporary file cannot be deleted after a failure, the original exception is thrown with the path and
    /// reason in its <see cref="Exception.Data"/> under <see cref="TemporaryFileNotDeletedKey"/>.
    /// </summary>
    public static void Write(string inputPdf, string outputPdf, IReadOnlyDictionary<PdfObjectId, PdfImageStream> replacements,
        IReadOnlyDictionary<PdfObjectId, PdfPageTransform>? pages = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(inputPdf);
        ArgumentException.ThrowIfNullOrEmpty(outputPdf);
        ArgumentNullException.ThrowIfNull(replacements);
        if (string.Equals(Path.GetFullPath(inputPdf), Path.GetFullPath(outputPdf), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The output PDF must not be the input PDF.", nameof(outputPdf));

        var streams = replacements.ToDictionary(
            r => new IndirectReference(r.Key.Number, r.Key.Generation),
            r => Prepare(r.Key, r.Value));
        var scaled = (pages ?? new Dictionary<PdfObjectId, PdfPageTransform>()).ToDictionary(
            p => new IndirectReference(p.Key.Number, p.Key.Generation),
            p => PdfPageScaler.Rounded(p.Key, p.Value));
        foreach (var page in scaled.Keys.Where(streams.ContainsKey))
            throw new ArgumentException($"Object {page.ObjectNumber} {page.Generation} R is both replaced and a page to scale.", nameof(pages));

        // The ".tmp" extension keeps folder watchers away from it.
        var temp = $"{outputPdf}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                WriteAll(inputPdf, output, streams, scaled);
            File.Move(temp, outputPdf, overwrite: true);
        }
        catch (Exception ex)
        {
            if (DeleteFailed(temp) is { } reason) ex.Data[TemporaryFileNotDeletedKey] = $"{temp}: {reason}";
            throw;
        }
    }

    /// <summary>The key in <see cref="Exception.Data"/> under which a temporary file left behind is named.</summary>
    public const string TemporaryFileNotDeletedKey = "Illux.PdfRewriter.TemporaryFileNotDeleted";

    /// <summary>A replacement: its dictionary already written (with a direct <c>/Length</c>), and its data file and length.</summary>
    private sealed record Replacement(byte[] Dictionary, string DataPath, long Length);

    private static Replacement Prepare(PdfObjectId id, PdfImageStream? replacement)
    {
        var name = $"the replacement for object {id.Number} {id.Generation} R";
        if (replacement?.Dictionary is null || string.IsNullOrEmpty(replacement.DataPath))
            throw new ArgumentException($"There is no dictionary or data for {name}.", "replacements");
        var data = new FileInfo(replacement.DataPath);
        if (!data.Exists) throw new ArgumentException($"The data file of {name} does not exist.", "replacements");
        DictionaryToken dictionary;
        try
        {
            var scanner = new CoreTokenScanner(new MemoryInputBytes(replacement.Dictionary), true, new StackDepthGuard(64));
            dictionary = scanner.MoveNext() && scanner.CurrentToken is DictionaryToken d && !scanner.MoveNext()
                ? d
                : throw new ArgumentException($"The dictionary of {name} is not exactly one PDF dictionary.", "replacements");
        }
        catch (Exception ex) when (ex is not ArgumentException and not OutOfMemoryException)
        {
            throw new ArgumentException($"The dictionary of {name} is not exactly one PDF dictionary.", "replacements", ex);
        }
        try
        {
            return new Replacement(PdfSyntax.ToBytes(dictionary.With("Length", new NumericToken(data.Length))), data.FullName, data.Length);
        }
        catch (NotSupportedException ex)
        {
            throw new ArgumentException($"The dictionary of {name} cannot be written exactly ({ex.Message}).", "replacements", ex);
        }
    }

    private static void WriteAll(string inputPdf, Stream output, Dictionary<IndirectReference, Replacement> streams,
        Dictionary<IndirectReference, PdfPageTransform> pages)
    {
        using var input = File.OpenRead(inputPdf);
        var version = PdfImageScanner.HeaderVersion(input) ?? throw new InvalidDataException("the file has no %PDF header");
        input.Position = 0;
        using var document = Open(input);
        if (document.IsEncrypted) throw new NotSupportedException("encrypted PDFs are not supported");
        var structure = document.Structure;
        var locations = structure.CrossReferenceTable.ObjectOffsets;

        // Every offset a cross-reference section names (objects of all revisions, the sections themselves) bounds the
        // raw objects; objects freed by a later revision are not copied.
        using var file = new FileStream(inputPdf, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        var parts = structure.CrossReferenceTable.Parts;
        var raw = new PdfRawObjects(file, parts
            .SelectMany(p => p.ObjectOffsets.Values.Where(l => l.Type == XrefEntryType.File).Select(l => l.Value1))
            .Concat(parts.Select(p => p.Offset)));
        var freed = PdfRevisions.Freed(structure, raw);

        // One generation per number: the newest, if a damaged table lists several.
        var references = locations
            .Where(l => l.Value.Type != XrefEntryType.Free && l.Key.ObjectNumber > 0 && !freed.ContainsKey(l.Key.ObjectNumber))
            .GroupBy(l => l.Key.ObjectNumber)
            .Select(g => g.MaxBy(l => l.Key.Generation).Key)
            .OrderBy(r => r.ObjectNumber)
            .ToList();
        foreach (var reference in streams.Keys.Where(r => !references.Contains(r)))
            throw new ArgumentException($"The PDF has no object {reference.ObjectNumber} {reference.Generation} R to replace.");
        var rewritten = pages.Count > 0 ? ScalePages(structure, references, freed.Keys, pages, streams) : null;

        // Ruling Q18: the new second /ID element, from the first and the objects written anew, in the order they are written.
        using var id = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        if (structure.Trailer.Identifier is { Count: > 0 } identifier) id.AppendData(Bytes(identifier[0]));

        new PdfObjectWriter(output).WriteHeader(version);
        var written = new SortedDictionary<long, (long Offset, int Generation)>();
        // Free entries: a freed object keeps its free entry's generation, a dropped one is free for its next generation.
        var free = freed.ToDictionary(f => f.Key, f => f.Value);
        foreach (var reference in references)
        {
            var at = output.Position;
            if (streams.TryGetValue(reference, out var replacement))
            {
                WriteReplacement(output, reference, replacement, id);
            }
            else if (rewritten != null && rewritten.Objects.TryGetValue(reference, out var body))
            {
                WriteRewritten(output, reference, body, id);
            }
            else
            {
                var token = Read(structure, reference);
                if (IsLeftOut(token))
                {
                    free[reference.ObjectNumber] = Math.Min(reference.Generation + 1, 65535);
                    continue;
                }
                var location = locations[reference];
                if (location.Type == XrefEntryType.File)
                {
                    var length = token is StreamToken stream ? CheckedLength(structure, reference, stream) : (long?)null;
                    var (start, end) = raw.Locate(reference, location.Value1, length);
                    raw.CopyTo(output, start, end);
                    Ascii(output, "\n");
                }
                else
                {
                    WriteSerialised(output, reference, token);
                }
            }
            written[reference.ObjectNumber] = (at, reference.Generation);
        }
        foreach (var (reference, entries, data) in rewritten?.Streams ?? [])
        {
            var at = output.Position;
            byte[] dictionary;
            try
            {
                dictionary = PdfSyntax.ToBytes(entries.With("Length", new NumericToken(data.Length)));
            }
            catch (NotSupportedException ex)
            {
                throw new NotSupportedException(
                    $"object {reference.ObjectNumber} {reference.Generation} R cannot be written back exactly ({ex.Message})", ex);
            }
            id.AppendData(dictionary);
            id.AppendData(data);
            WriteStream(output, reference, dictionary, data);
            written[reference.ObjectNumber] = (at, reference.Generation);
        }
        WriteTrailer(output, written, free, structure.Trailer, streams.Count > 0 || rewritten != null ? id.GetHashAndReset() : null);
    }

    /// <summary>
    /// What scaling <paramref name="pages"/> writes (<see cref="PdfPageScaler"/>), its new objects numbered after the
    /// highest number the input uses (in any revision, free or in use, or below its trailer's <c>/Size</c>). A
    /// <c>/Size</c> above 8,388,607 or more than 100,000 above the highest number in use is refused
    /// (<see cref="InvalidDataException"/>): it would make the cross-reference table huge.
    /// </summary>
    private static PdfPageScaler.Result ScalePages(Structure structure, List<IndirectReference> references, IEnumerable<long> freed,
        Dictionary<IndirectReference, PdfPageTransform> pages, Dictionary<IndirectReference, Replacement> streams)
    {
        var existing = references.ToHashSet();
        foreach (var page in pages.Keys)
        {
            if (!existing.Contains(page))
                throw new ArgumentException($"The PDF has no object {page.ObjectNumber} {page.Generation} R to scale.", nameof(pages));
            if (Read(structure, page) is not DictionaryToken dictionary || dictionary.Data.ContainsKey("Kids"))
                throw new ArgumentException($"Object {page.ObjectNumber} {page.Generation} R is not a page.", nameof(pages));
        }
        var used = structure.CrossReferenceTable.Parts.SelectMany(p => p.ObjectOffsets.Keys).Select(r => r.ObjectNumber)
            .Concat(structure.CrossReferenceTable.ObjectOffsets.Keys.Select(r => r.ObjectNumber))
            .Concat(freed)
            .DefaultIfEmpty(0)
            .Max();
        // The table written is dense up to the highest number, so an impossible /Size must not choose the new numbers.
        long size = structure.Trailer.Size;
        if (size > MaxObjectNumber)
            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
                $"trailer /Size {size} is above the PDF limit of {MaxObjectNumber} objects"));
        if (size > used + MaxSizeAboveUsed)
            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
                $"trailer /Size {size} is far above the highest object number {used}"));
        var highest = Math.Max(used, size - 1);
        var result = PdfPageScaler.Prepare(pages, r => existing.Contains(r) ? Read(structure, r) : null, highest + 1);
        foreach (var reference in result.Objects.Keys.Where(streams.ContainsKey))
            throw new ArgumentException(
                $"Object {reference.ObjectNumber} {reference.Generation} R is both replaced and moved with a scaled page.", "replacements");
        return result;
    }

    /// <summary>The most indirect objects a PDF may have (ISO 32000-1, C.2): a larger trailer <c>/Size</c> is refused.</summary>
    private const long MaxObjectNumber = 8_388_607;

    /// <summary>How far the trailer's <c>/Size</c> may be above the highest object number in use before it is refused.</summary>
    private const long MaxSizeAboveUsed = 100_000;

    /// <summary>An object written again for a scaled page; its body also goes into <paramref name="id"/>.</summary>
    private static void WriteRewritten(Stream output, IndirectReference reference, IToken token, IncrementalHash id)
    {
        byte[] body;
        try
        {
            body = PdfSyntax.ToBytes(token);
        }
        catch (NotSupportedException ex)
        {
            throw new NotSupportedException(
                $"object {reference.ObjectNumber} {reference.Generation} R cannot be written back exactly ({ex.Message})", ex);
        }
        id.AppendData(body);
        Header(output, reference);
        output.Write(body);
        Ascii(output, "\nendobj\n");
    }

    /// <summary>A replaced object, its data copied from its file; dictionary and data also go into <paramref name="id"/>.</summary>
    private static void WriteReplacement(Stream output, IndirectReference reference, Replacement replacement, IncrementalHash id)
    {
        using var data = new FileStream(replacement.DataPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        if (data.Length != replacement.Length)
            throw new IOException($"The data file of object {reference.ObjectNumber} {reference.Generation} R changed while the PDF was written.");
        id.AppendData(replacement.Dictionary);
        Header(output, reference);
        output.Write(replacement.Dictionary);
        Ascii(output, "\nstream\n");
        var buffer = new byte[1 << 16];
        int read;
        while ((read = data.Read(buffer)) > 0)
        {
            id.AppendData(buffer.AsSpan(0, read));
            output.Write(buffer.AsSpan(0, read));
        }
        Ascii(output, "\nendstream\nendobj\n");
    }

    /// <summary>The bytes of an <c>/ID</c> element.</summary>
    private static byte[] Bytes(IDataToken<string> token) => token switch
    {
        StringToken text => text.GetBytes(),
        HexToken hex => hex.Bytes.ToArray(),
        _ => Encoding.Latin1.GetBytes(token.Data),
    };

    private static PdfDocument Open(Stream input)
    {
        try
        {
            return PdfDocument.Open(input, new ParsingOptions { SkipMissingFonts = true });
        }
        catch (PdfDocumentEncryptedException)
        {
            throw new NotSupportedException("encrypted PDFs are not supported");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException($"the file could not be parsed ({PdfImageScanner.FirstLine(ex.Message)})", ex);
        }
    }

    /// <summary>
    /// The object as PdfPig reads it. One it cannot read (even one nothing refers to) fails the rewrite: it cannot be
    /// located safely, and leaving it out could change what another reader shows.
    /// </summary>
    private static IToken Read(Structure structure, IndirectReference reference)
    {
        try
        {
            return structure.GetObject(reference).Data;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException(
                $"object {reference.ObjectNumber} {reference.Generation} R could not be read ({PdfImageScanner.FirstLine(ex.Message)})", ex);
        }
    }

    /// <summary>The stream's declared <c>/Length</c> (direct or indirect), which must be the length of the data PdfPig read.</summary>
    private static long CheckedLength(Structure structure, IndirectReference reference, StreamToken stream)
    {
        var token = stream.StreamDictionary.Data.GetValueOrDefault("Length");
        if (token is IndirectReferenceToken indirect) token = Read(structure, indirect.Data);
        if (token is not NumericToken { HasDecimalPlaces: false } length || length.Long != stream.Data.Length)
            throw new InvalidDataException(
                $"object {reference.ObjectNumber} {reference.Generation} R: its /Length does not match its {stream.Data.Length} bytes of data");
        return length.Long;
    }

    /// <summary>Object and cross-reference streams (replaced by the classic table) and a linearization dictionary.</summary>
    private static bool IsLeftOut(IToken token) => token switch
    {
        StreamToken stream => stream.StreamDictionary.Data.TryGetValue("Type", out var type) && type is NameToken { Data: "ObjStm" or "XRef" },
        DictionaryToken dictionary => dictionary.Data.ContainsKey("Linearized"),
        _ => false,
    };

    /// <summary>An object from an object stream, written again; a stream gets a direct <c>/Length</c>.</summary>
    private static void WriteSerialised(Stream output, IndirectReference reference, IToken token)
    {
        byte[] body;
        byte[]? data = null;
        try
        {
            if (token is StreamToken stream)
            {
                data = stream.Data.ToArray();
                body = PdfSyntax.ToBytes(stream.StreamDictionary.With("Length", new NumericToken(data.Length)));
            }
            else
            {
                body = PdfSyntax.ToBytes(token);
            }
        }
        catch (NotSupportedException ex)
        {
            throw new NotSupportedException(
                $"object {reference.ObjectNumber} {reference.Generation} R cannot be written back exactly ({ex.Message})", ex);
        }
        if (data != null)
        {
            WriteStream(output, reference, body, data);
            return;
        }
        Header(output, reference);
        output.Write(body);
        Ascii(output, "\nendobj\n");
    }

    private static void WriteStream(Stream output, IndirectReference reference, byte[] dictionary, byte[] data)
    {
        Header(output, reference);
        output.Write(dictionary);
        Ascii(output, "\nstream\n");
        output.Write(data);
        Ascii(output, "\nendstream\nendobj\n");
    }

    private static void Header(Stream output, IndirectReference reference) =>
        Ascii(output, string.Create(CultureInfo.InvariantCulture, $"{reference.ObjectNumber} {reference.Generation} obj\n"));

    /// <summary>
    /// One table from object 0 to the highest number written or free, 20-byte entries. Every number not written is free,
    /// for the generation <paramref name="free"/> gives (0 if none); entry 0 starts the list that links them in ascending
    /// order and ends in 0. <c>/ID</c> is written as hex strings: it needs no exact text, and a literal one may hold a
    /// carriage return that <see cref="PdfSyntax"/> would refuse. A given <paramref name="secondId"/> replaces its second
    /// element (ruling Q18).
    /// </summary>
    private static void WriteTrailer(Stream output, SortedDictionary<long, (long Offset, int Generation)> written,
        Dictionary<long, int> free, TrailerDictionary trailer, byte[]? secondId)
    {
        byte[] info, id;
        try
        {
            info = trailer.Info is { } i ? PdfSyntax.ToBytes(i) : [];
            var elements = trailer.Identifier?.Select(AsHex).ToList() ?? [];
            if (secondId != null && elements.Count >= 2) elements[1] = new HexToken(Convert.ToHexString(secondId).ToCharArray());
            id = elements.Count > 0 ? PdfSyntax.ToBytes(new ArrayToken(elements)) : [];
        }
        catch (NotSupportedException ex)
        {
            throw new NotSupportedException($"the trailer cannot be written back exactly ({ex.Message})", ex);
        }

        var size = checked((int)written.Keys.Concat(free.Keys).DefaultIfEmpty(0).Max() + 1);
        var unused = Enumerable.Range(1, size - 1).Where(n => !written.ContainsKey(n)).ToList();
        var xref = output.Position;
        var table = new StringBuilder();
        table.Append(CultureInfo.InvariantCulture, $"xref\n0 {size}\n");
        table.Append(CultureInfo.InvariantCulture, $"{(unused.Count > 0 ? unused[0] : 0):D10} 65535 f\r\n");
        var freeIndex = 0;
        for (var number = 1; number < size; number++)
        {
            if (written.TryGetValue(number, out var entry))
            {
                table.Append(CultureInfo.InvariantCulture, $"{entry.Offset:D10} {entry.Generation:D5} n\r\n");
                continue;
            }
            var next = ++freeIndex < unused.Count ? unused[freeIndex] : 0;
            var generation = free.GetValueOrDefault(number);
            table.Append(CultureInfo.InvariantCulture, $"{next:D10} {generation:D5} f\r\n");
        }
        table.Append(CultureInfo.InvariantCulture,
            $"trailer\n<< /Size {size} /Root {trailer.Root.ObjectNumber} {trailer.Root.Generation} R");
        Ascii(output, table.ToString());
        if (info.Length > 0)
        {
            Ascii(output, " /Info ");
            output.Write(info);
        }
        if (id.Length > 0)
        {
            Ascii(output, " /ID ");
            output.Write(id);
        }
        Ascii(output, string.Create(CultureInfo.InvariantCulture, $" >>\nstartxref\n{xref}\n%%EOF\n"));
    }

    private static IToken AsHex(IDataToken<string> token) => token switch
    {
        StringToken text => new HexToken(Convert.ToHexString(text.GetBytes()).ToCharArray()),
        _ => (IToken)token,
    };

    private static void Ascii(Stream output, string text) => output.Write(Encoding.ASCII.GetBytes(text));

    /// <summary>Deletes the file if it is there; the reason when that fails, else null.</summary>
    private static string? DeleteFailed(string path)
    {
        try
        {
            File.Delete(path);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }
}
