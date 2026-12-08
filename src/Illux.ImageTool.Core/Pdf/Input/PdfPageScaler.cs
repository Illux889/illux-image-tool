using System.Globalization;
using System.Text;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Tokens;

namespace Illux.ImageTool.Pdf.Input;

/// <summary>
/// What <see cref="PdfRewriter"/> writes to scale pages (design 6.3): each page's drawing is wrapped in one
/// transformation and its boxes and annotation rectangles get the same one, so the page stays the same apart from its
/// size.
/// <list type="bullet">
/// <item>The transform is rounded once as <see cref="PdfObjectWriter.Number"/> writes it (four decimals), and that
/// rounded transform is used for the drawing, the boxes and the rectangles alike, so they stay exactly in step.</item>
/// <item>The page dictionary gets <c>/MediaBox</c> and <c>/CropBox</c> (its own or inherited through <c>/Parent</c>;
/// a CropBox that is nowhere is not invented) and its own <c>/BleedBox</c>, <c>/TrimBox</c>, <c>/ArtBox</c>,
/// transformed and put in order. <c>/Rotate</c>, <c>/UserUnit</c> and every other entry stay as they are.</item>
/// <item><c>/Contents</c> becomes <c>[pre original… post]</c>: two new streams, <c>q Sx 0 0 Sy Tx Ty cm\n</c> and
/// <c>\nQ\n</c>, numbered from <c>firstNumber</c> in page object order.</item>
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

    /// <summary>The objects to write again in place of the input's, and the new streams (numbered, with their data).</summary>
    public sealed record Result(IReadOnlyDictionary<IndirectReference, IToken> Objects, IReadOnlyList<(IndirectReference Reference, byte[] Data)> Streams);

    /// <summary>
    /// The transform as it will be written, or <see cref="ArgumentException"/> when it is not a finite transform with
    /// both factors above 0 at the written precision (a page is scaled, never mirrored, turned or collapsed).
    /// </summary>
    public static PdfPageTransform Rounded(PdfObjectId page, PdfPageTransform? transform)
    {
        var name = $"The transform for page object {page.Number} {page.Generation} R";
        if (transform is null) throw new ArgumentException($"{name} is missing.", "pages");
        if (!double.IsFinite(transform.Sx) || !double.IsFinite(transform.Sy) || !double.IsFinite(transform.Tx) || !double.IsFinite(transform.Ty))
            throw new ArgumentException($"{name} is not finite.", "pages");
        var rounded = new PdfPageTransform(Round(transform.Sx), Round(transform.Sy), Round(transform.Tx), Round(transform.Ty));
        if (!(rounded.Sx > 0) || !(rounded.Sy > 0))
            throw new ArgumentException($"{name} does not scale by factors above 0.", "pages");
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
        var streams = new List<(IndirectReference, byte[])>();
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
            var result = page.With("MediaBox", Box(InheritedValue(page, "MediaBox", resolve)
                                                   ?? throw new InvalidDataException($"{where} has no /MediaBox"), "MediaBox", where, transform, resolve));
            if (InheritedValue(page, "CropBox", resolve) is { } crop) result = result.With("CropBox", Box(crop, "CropBox", where, transform, resolve));
            foreach (var key in OwnBoxes)
                if (page.Data.TryGetValue(key, out var box)) result = result.With(key, Box(box, key, where, transform, resolve));

            var pre = new IndirectReference(next++, 0);
            var post = new IndirectReference(next++, 0);
            streams.Add((pre, Encoding.ASCII.GetBytes(
                $"q {N(transform.Sx)} 0 0 {N(transform.Sy)} {N(transform.Tx)} {N(transform.Ty)} cm\n")));
            streams.Add((post, "\nQ\n"u8.ToArray()));
            result = result.With("Contents", new ArrayToken(
            [
                new IndirectReferenceToken(pre),
                .. Contents(page.Data.GetValueOrDefault("Contents"), where, resolve),
                new IndirectReferenceToken(post),
            ]));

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

    private static IToken? Resolve(IToken? token, Func<IndirectReference, IToken?> resolve)
    {
        for (var i = 0; token is IndirectReferenceToken reference && i < MaxIndirections; i++) token = resolve(reference.Data);
        return token is IndirectReferenceToken ? null : token;
    }

    /// <summary>The value as <see cref="PdfObjectWriter.Number"/> writes it (and 0 for a rounded −0, so no "-0" is written).</summary>
    private static double Round(double value) => double.Parse(N(value), NumberStyles.Float, CultureInfo.InvariantCulture) + 0.0;

    private static string N(double value) => PdfObjectWriter.Number(value);
}
