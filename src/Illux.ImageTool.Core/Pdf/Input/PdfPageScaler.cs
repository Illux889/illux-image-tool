using System.Globalization;
using System.Text;
using Illux.ImageTool.Options;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Tokens;

namespace Illux.ImageTool.Pdf.Input;

/// <summary>
/// What <see cref="PdfRewriter"/> writes to scale pages (design 6.3): each page's drawing becomes one Form XObject that
/// the page draws under one transformation, and its boxes and annotation rectangles get the same transformation, so the
/// page stays the same apart from its size.
/// <list type="bullet">
/// <item>The transform is rounded once to six decimals (<see cref="N"/>), and that rounded transform is used for the
/// drawing, the boxes and the rectangles alike, so they stay exactly in step.</item>
/// <item>The page's drawing is drawn as a form, not wrapped in <c>q … cm … Q</c> in the page's own content: a pattern
/// used in a page's content is placed in the page's default space, so a transformation there would not scale it
/// (ISO 32000-1, 8.7.2); in a form it is placed in the form's space and scales with the drawing. The form has
/// <c>/BBox</c> = the page's (inherited) MediaBox, unscaled, and <c>/Resources</c> = the page's (inherited) resources (the
/// same reference, or the same direct dictionary; <c>&lt;&lt; &gt;&gt;</c> when there are none), no <c>/Group</c>.
/// Its content: one content stream's data copied as it is with its <c>/Filter</c> and <c>/DecodeParms</c>; several
/// decoded (no filter or FlateDecode only, else the file is refused), joined by a line feed and Flate-encoded.</item>
/// <item>The page gets <c>/Contents</c> = one new stream <c>q Sx 0 0 Sy Tx Ty cm /IlluxPage Do Q</c> and
/// <c>/Resources &lt;&lt; /XObject &lt;&lt; /IlluxPage n 0 R &gt;&gt; &gt;&gt;</c> (<c>IlluxPage1</c>, … when the page's
/// own resources already name an XObject so). New objects are numbered from
/// <c>firstNumber</c> in page object order, the form before the page's stream. A page without content gets neither.</item>
/// <item>The page dictionary gets <c>/MediaBox</c> and <c>/CropBox</c> (its own or inherited through <c>/Parent</c>;
/// a CropBox that is nowhere is not invented) and its own <c>/BleedBox</c>, <c>/TrimBox</c>, <c>/ArtBox</c>,
/// transformed and put in order. With <see cref="PdfPageTransform.Box"/> (a wallpaper cut) instead: <c>/MediaBox</c>,
/// <c>/CropBox</c>, <c>/TrimBox</c> and <c>/BleedBox</c> are all that box (at the written precision) and
/// <c>/ArtBox</c> is removed. <c>/Rotate</c>, <c>/UserUnit</c>, <c>/Group</c> and every other entry stay as they
/// are.</item>
/// <item>Each annotation in <c>/Annots</c> gets its <c>/Rect</c> transformed and put in order: a direct one in place
/// (in the page, or in the <c>/Annots</c> array object, which is then written again), an indirect one as an object
/// written again. Other annotation entries (<c>/QuadPoints</c>, appearance streams) are left alone.</item>
/// </list>
/// </summary>
internal static class PdfPageScaler
{
    private const int MaxParents = 64;
    private const int MaxIndirections = 32;
    private static readonly string[] OwnBoxes = ["BleedBox", "TrimBox", "ArtBox"];
    private static readonly string[] CutBoxes = ["MediaBox", "CropBox", "TrimBox", "BleedBox"];

    private const string FormName = "IlluxPage";

    /// <summary>A new stream: its number, its dictionary without <c>/Length</c> (the writer adds it) and its data as written.</summary>
    public sealed record NewStream(IndirectReference Reference, DictionaryToken Dictionary, byte[] Data);

    /// <summary>The objects to write again in place of the input's, and the new streams in the order they are numbered.</summary>
    public sealed record Result(IReadOnlyDictionary<IndirectReference, IToken> Objects, IReadOnlyList<NewStream> Streams);

    /// <summary>
    /// The transform as it will be written, or <see cref="ArgumentException"/> when it is not a finite transform with
    /// both factors above 0 at the written precision (a page is scaled, never mirrored, turned or collapsed), or its box
    /// is not finite with x0 &lt; x1 and y0 &lt; y1 at the written precision.
    /// </summary>
    public static PdfPageTransform Rounded(PdfObjectId page, PdfPageTransform? transform)
    {
        var name = $"The transform for page object {page.Number} {page.Generation} R";
        if (transform is null) throw new ArgumentException($"{name} is missing.", "pages");
        if (!double.IsFinite(transform.Sx) || !double.IsFinite(transform.Sy) || !double.IsFinite(transform.Tx) || !double.IsFinite(transform.Ty))
            throw new ArgumentException($"{name} is not finite.", "pages");
        var box = transform.Box;
        if (box is not null && !(double.IsFinite(box.X0) && double.IsFinite(box.Y0) && double.IsFinite(box.X1) && double.IsFinite(box.Y1)))
            throw new ArgumentException($"{name} has a box that is not finite.", "pages");
        var rounded = new PdfPageTransform(Round(transform.Sx), Round(transform.Sy), Round(transform.Tx), Round(transform.Ty),
            box is null ? null : new PageBox(Round(box.X0), Round(box.Y0), Round(box.X1), Round(box.Y1)));
        if (!(rounded.Sx > 0) || !(rounded.Sy > 0))
            throw new ArgumentException($"{name} does not scale by factors above 0.", "pages");
        if (rounded.Box is { } r && !(r.X1 > r.X0 && r.Y1 > r.Y0))
            throw new ArgumentException($"{name} has a box without a width and height above 0.", "pages");
        return rounded;
    }

    /// <param name="pages">The page objects with their (already rounded) transforms.</param>
    /// <param name="resolve">An object of the input, or null if there is none with that reference.</param>
    /// <param name="firstNumber">The number of the first new object (above every number the input uses).</param>
    public static Result Prepare(IReadOnlyDictionary<IndirectReference, PdfPageTransform> pages,
        Func<IndirectReference, IToken?> resolve, long firstNumber)
    {
        var objects = new Dictionary<IndirectReference, IToken>();
        var owners = new Dictionary<IndirectReference, (PdfPageTransform Transform, bool Page)>();
        var streams = new List<NewStream>();
        var next = firstNumber;

        void Rewrite(IndirectReference reference, IToken token, PdfPageTransform transform, bool page)
        {
            if (owners.TryGetValue(reference, out var owner))
            {
                // An annotation (or /Annots array) listed by two pages is moved once, if both pages move it alike.
                if (!page && !owner.Page && owner.Transform == transform) return;
                throw new InvalidDataException(
                    $"object {reference.ObjectNumber} {reference.Generation} R would be scaled twice (as a page, or for pages scaled differently)");
            }
            owners[reference] = (transform, page);
            objects[reference] = token;
        }

        void RewriteAnnotation(IndirectReference reference, IToken token, PdfPageTransform transform) =>
            Rewrite(reference, token, transform, page: false);

        foreach (var (reference, transform) in pages.OrderBy(p => p.Key.ObjectNumber))
        {
            var page = (DictionaryToken)resolve(reference)!;
            var where = $"page object {reference.ObjectNumber} {reference.Generation} R";
            var mediaBox = InheritedValue(page, "MediaBox", resolve) ?? throw new InvalidDataException($"{where} has no /MediaBox");
            var result = transform.Box is { } cut ? WithCutBoxes(page, cut) : WithTransformedBoxes(page, mediaBox, where, transform, resolve);

            var contents = Contents(page.Data.GetValueOrDefault("Contents"), where, resolve);
            if (contents.Count > 0)
            {
                var resources = InheritedValue(page, "Resources", resolve);
                var (data, filters) = FormContent(contents, where, resolve);
                var form = new IndirectReference(next++, 0);
                var draw = new IndirectReference(next++, 0);
                var formEntries = new Dictionary<NameToken, IToken>
                {
                    [NameToken.Create("Type")] = NameToken.Create("XObject"),
                    [NameToken.Create("Subtype")] = NameToken.Create("Form"),
                    [NameToken.Create("BBox")] = Unscaled(mediaBox, where, resolve),
                    [NameToken.Create("Resources")] = resources ?? new DictionaryToken(new Dictionary<NameToken, IToken>()),
                };
                foreach (var (key, value) in filters) formEntries[NameToken.Create(key)] = value;
                streams.Add(new NewStream(form, new DictionaryToken(formEntries), data));

                var name = FreeName(resources, resolve);
                streams.Add(new NewStream(draw, new DictionaryToken(new Dictionary<NameToken, IToken>()), Encoding.ASCII.GetBytes(
                    $"q {N(transform.Sx)} 0 0 {N(transform.Sy)} {N(transform.Tx)} {N(transform.Ty)} cm /{name} Do Q")));
                result = result
                    .With("Contents", new IndirectReferenceToken(draw))
                    .With("Resources", new DictionaryToken(new Dictionary<NameToken, IToken>
                    {
                        [NameToken.Create("XObject")] = new DictionaryToken(new Dictionary<NameToken, IToken>
                        {
                            [NameToken.Create(name)] = new IndirectReferenceToken(form),
                        }),
                    }));
            }

            if (page.Data.TryGetValue("Annots", out var annots))
            {
                if (annots is IndirectReferenceToken arrayReference)
                {
                    if (resolve(arrayReference.Data) is ArrayToken array && Annotations(array, transform, resolve, RewriteAnnotation) is { } moved)
                        RewriteAnnotation(arrayReference.Data, moved, transform);
                }
                else if (annots is ArrayToken array && Annotations(array, transform, resolve, RewriteAnnotation) is { } moved)
                {
                    result = result.With("Annots", moved);
                }
            }

            Rewrite(reference, result, transform, page: true);
        }
        return new Result(objects, streams);
    }

    /// <summary>The page with its MediaBox and CropBox (own or inherited) and its own other boxes transformed.</summary>
    private static DictionaryToken WithTransformedBoxes(DictionaryToken page, IToken mediaBox, string where, PdfPageTransform transform,
        Func<IndirectReference, IToken?> resolve)
    {
        var result = page.With("MediaBox", Box(mediaBox, "MediaBox", where, transform, resolve));
        if (InheritedValue(page, "CropBox", resolve) is { } crop) result = result.With("CropBox", Box(crop, "CropBox", where, transform, resolve));
        foreach (var key in OwnBoxes)
            if (page.Data.TryGetValue(key, out var box)) result = result.With(key, Box(box, key, where, transform, resolve));
        return result;
    }

    /// <summary>The page with MediaBox, CropBox, TrimBox and BleedBox all <paramref name="box"/> (already rounded) and no ArtBox.</summary>
    private static DictionaryToken WithCutBoxes(DictionaryToken page, PageBox box)
    {
        var result = page;
        foreach (var key in CutBoxes)
            result = result.With(key, new ArrayToken([new NumericToken(box.X0), new NumericToken(box.Y0), new NumericToken(box.X1), new NumericToken(box.Y1)]));
        return result.Data.ContainsKey("ArtBox")
            ? new DictionaryToken(result.Data.Where(e => e.Key != "ArtBox").ToDictionary(e => NameToken.Create(e.Key), e => e.Value))
            : result;
    }

    /// <summary>
    /// Moves each annotation's <c>/Rect</c>: indirect ones through <paramref name="rewrite"/>; returns the array with its
    /// direct ones moved, or null if it has none to move.
    /// </summary>
    private static ArrayToken? Annotations(ArrayToken array, PdfPageTransform transform, Func<IndirectReference, IToken?> resolve,
        Action<IndirectReference, IToken, PdfPageTransform> rewrite)
    {
        var changed = false;
        var items = new List<IToken>(array.Data.Count);
        foreach (var item in array.Data)
        {
            if (item is IndirectReferenceToken reference)
            {
                if (resolve(reference.Data) is DictionaryToken indirect && Moved(indirect, transform, resolve) is { } movedIndirect)
                    rewrite(reference.Data, movedIndirect, transform);
                items.Add(item);
            }
            else if (item is DictionaryToken direct && Moved(direct, transform, resolve) is { } movedDirect)
            {
                items.Add(movedDirect);
                changed = true;
            }
            else
            {
                items.Add(item);
            }
        }
        return changed ? new ArrayToken(items) : null;
    }

    /// <summary>The annotation with its <c>/Rect</c> transformed, or null when it has none that is a rectangle.</summary>
    private static DictionaryToken? Moved(DictionaryToken annotation, PdfPageTransform transform, Func<IndirectReference, IToken?> resolve) =>
        annotation.Data.TryGetValue("Rect", out var rect) && Numbers(rect, resolve) is { } corners
            ? annotation.With("Rect", Transformed(corners, transform))
            : null;

    /// <summary>The page's own entry for <paramref name="key"/>, or the nearest ancestor's through <c>/Parent</c>.</summary>
    private static IToken? InheritedValue(DictionaryToken page, string key, Func<IndirectReference, IToken?> resolve)
    {
        var node = page;
        for (var i = 0; node != null && i < MaxParents; i++)
        {
            if (node.Data.TryGetValue(key, out var value) && value is not NullToken) return value;
            node = Resolve(node.Data.GetValueOrDefault("Parent"), resolve) as DictionaryToken;
        }
        return null;
    }

    private static ArrayToken Box(IToken value, string key, string where, PdfPageTransform transform, Func<IndirectReference, IToken?> resolve) =>
        Numbers(value, resolve) is { } corners
            ? Transformed(corners, transform)
            : throw new InvalidDataException($"{where}: its /{key} is not a rectangle");

    /// <summary>The first four numbers of a rectangle array (direct or indirect), or null.</summary>
    private static double[]? Numbers(IToken value, Func<IndirectReference, IToken?> resolve)
    {
        if (Resolve(value, resolve) is not ArrayToken { Data.Count: >= 4 } array) return null;
        var numbers = array.Data.Take(4).Select(t => Resolve(t, resolve) is NumericToken n ? n.Double : double.NaN).ToArray();
        return numbers.All(double.IsFinite) ? numbers : null;
    }

    /// <summary>The rectangle's corners transformed and put in order (x0 &lt; x1, y0 &lt; y1), at the written precision.</summary>
    private static ArrayToken Transformed(double[] r, PdfPageTransform t)
    {
        double x0 = Round(t.Sx * r[0] + t.Tx), y0 = Round(t.Sy * r[1] + t.Ty);
        double x1 = Round(t.Sx * r[2] + t.Tx), y1 = Round(t.Sy * r[3] + t.Ty);
        return new ArrayToken([new NumericToken(Math.Min(x0, x1)), new NumericToken(Math.Min(y0, y1)),
            new NumericToken(Math.Max(x0, x1)), new NumericToken(Math.Max(y0, y1))]);
    }

    /// <summary>The entries of <c>/Contents</c>: none, one stream, or those of a direct or indirect array.</summary>
    private static IReadOnlyList<IToken> Contents(IToken? contents, string where, Func<IndirectReference, IToken?> resolve) => contents switch
    {
        null or NullToken => [],
        ArrayToken array => array.Data,
        IndirectReferenceToken reference => resolve(reference.Data) is ArrayToken array ? array.Data : [reference],
        _ => throw new InvalidDataException($"{where}: its /Contents is neither a stream nor an array"),
    };

    /// <summary>
    /// The form's data and its filter entries: one content stream's data as it is, with its own <c>/Filter</c> and
    /// <c>/DecodeParms</c>; several decoded, joined by a line feed and Flate-encoded. A stream that is not a stream, keeps
    /// its data in another file, or (when several are joined) has a filter other than FlateDecode without a predictor
    /// is refused with <see cref="InvalidDataException"/>: the page could not be drawn exactly.
    /// </summary>
    private static (byte[] Data, IReadOnlyList<(string Key, IToken Value)> Filters) FormContent(IReadOnlyList<IToken> contents,
        string where, Func<IndirectReference, IToken?> resolve)
    {
        var streams = contents.Select((token, i) =>
        {
            var what = $"{where}: its content stream {i + 1}";
            if (Resolve(token, resolve) is not StreamToken stream) throw new InvalidDataException($"{what} is not a stream");
            if (stream.StreamDictionary.Data.ContainsKey("F"))
                throw new InvalidDataException($"{what} keeps its data in another file");
            return (Stream: stream, What: what);
        }).ToList();

        if (streams.Count == 1)
        {
            var dictionary = streams[0].Stream.StreamDictionary.Data;
            var filters = new[] { "Filter", "DecodeParms" }
                .Where(key => dictionary.TryGetValue(key, out var value) && value is not NullToken)
                .Select(key => (key, dictionary[key])).ToList();
            return (streams[0].Stream.Data.ToArray(), filters);
        }

        using var joined = new MemoryStream();
        foreach (var (stream, what) in streams)
        {
            if (joined.Length > 0) joined.WriteByte((byte)'\n');
            joined.Write(Decoded(stream, what, resolve));
        }
        return (PdfFlate.Encode(joined.ToArray()), [("Filter", NameToken.Create("FlateDecode"))]);
    }

    /// <summary>The stream's data decoded: as it is without a filter, FlateDecode without a predictor, nothing else.</summary>
    private static byte[] Decoded(StreamToken stream, string what, Func<IndirectReference, IToken?> resolve)
    {
        var dictionary = stream.StreamDictionary.Data;
        var filter = Resolve(dictionary.GetValueOrDefault("Filter"), resolve);
        if (filter is ArrayToken { Data.Count: <= 1 } one) filter = one.Data.Count == 0 ? null : Resolve(one.Data[0], resolve);
        switch (filter)
        {
            case null or NullToken:
                return stream.Data.ToArray();
            case NameToken { Data: "FlateDecode" or "Fl" }:
                var parms = Resolve(dictionary.GetValueOrDefault("DecodeParms"), resolve);
                if (parms is ArrayToken { Data.Count: 1 } array) parms = Resolve(array.Data[0], resolve);
                if (parms is DictionaryToken d && d.Data.TryGetValue("Predictor", out var predictor)
                    && Resolve(predictor, resolve) is not NumericToken { Int: 1 })
                    throw new InvalidDataException($"{what} uses a FlateDecode predictor, which cannot be joined");
                if (parms is not (null or NullToken or DictionaryToken))
                    throw new InvalidDataException($"{what} has /DecodeParms that cannot be read");
                return PdfFlate.Decode(stream.Data.Span, what);
            default:
                throw new InvalidDataException($"{what} has a filter other than FlateDecode, so it cannot be joined");
        }
    }

    /// <summary>The page's MediaBox as its own four numbers (not transformed), for the form's <c>/BBox</c>.</summary>
    private static ArrayToken Unscaled(IToken mediaBox, string where, Func<IndirectReference, IToken?> resolve)
    {
        var numbers = Resolve(mediaBox, resolve) is ArrayToken { Data.Count: >= 4 } array
            ? array.Data.Take(4).Select(t => Resolve(t, resolve)).OfType<NumericToken>().ToList<IToken>()
            : [];
        return numbers.Count == 4 ? new ArrayToken(numbers) : throw new InvalidDataException($"{where}: its /MediaBox is not a rectangle");
    }

    /// <summary>The name the page draws its form under: <c>IlluxPage</c>, or with a number when the page's resources already use it.</summary>
    private static string FreeName(IToken? resources, Func<IndirectReference, IToken?> resolve)
    {
        var used = Resolve(resources, resolve) is DictionaryToken dictionary
                   && Resolve(dictionary.Data.GetValueOrDefault("XObject"), resolve) is DictionaryToken xobjects
            ? xobjects.Data.Keys.ToHashSet(StringComparer.Ordinal)
            : [];
        var name = FormName;
        for (var i = 1; used.Contains(name); i++) name = FormName + i.ToString(CultureInfo.InvariantCulture);
        return name;
    }

    private static IToken? Resolve(IToken? token, Func<IndirectReference, IToken?> resolve)
    {
        for (var i = 0; token is IndirectReferenceToken reference && i < MaxIndirections; i++) token = resolve(reference.Data);
        return token is IndirectReferenceToken ? null : token;
    }

    /// <summary>The value as <see cref="N"/> writes it (and 0 for a rounded −0).</summary>
    private static double Round(double value) => double.Parse(N(value), NumberStyles.Float, CultureInfo.InvariantCulture) + 0.0;

    /// <summary>
    /// Six decimals, invariant, never an exponent or "-0": the factors are off by at most 5·10⁻⁷, about 0.01 mm on a 15 m page. Local to the scaler;
    /// <see cref="PdfObjectWriter.Number"/> (four decimals) stays as it is for everything else.
    /// </summary>
    private static string N(double value)
    {
        var text = value.ToString("0.######", CultureInfo.InvariantCulture);
        return text == "-0" ? "0" : text;
    }
}
