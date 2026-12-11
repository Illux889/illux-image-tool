using Illux.ImageTool.Imaging;
using Illux.ImageTool.Options;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;
using UglyToad.PdfPig.Tokens;

namespace Illux.ImageTool.Pdf.Input;

/// <summary>
/// One page of a PDF: its number (from 1), its page object, its geometry, and its (inherited) MediaBox with its corners
/// in order, which a wallpaper cut measures (null when the page has none that is usable: missing, not finite, or empty).
/// </summary>
public sealed record PdfPageInfo(int Number, PdfObjectId Object, PageGeometry Geometry, PageBox? Media);

/// <summary>
/// Reads each page's measured box (TrimBox, else CropBox, else MediaBox), rotation and <c>/UserUnit</c>, and its
/// MediaBox on its own. CropBox, MediaBox and Rotate are inherited through <c>/Parent</c>. A page with no usable size
/// (an empty measured box or a <c>/UserUnit</c> that is not a positive finite number) fails the read.
/// </summary>
public static class PdfPages
{
    private const int MaxParents = 64;

    public static IReadOnlyList<PdfPageInfo> Read(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var document = PdfDocument.Open(stream, new ParsingOptions { SkipMissingFonts = true });
            if (document.IsEncrypted) throw new UnsupportedImageException("encrypted PDFs are not supported");
            document.AddPageFactory(new PdfImageScanner.PageDictionaryFactory());
            var objects = PageObjects(document);
            // The ids come from our own tree walk, the numbers from PdfPig: they must agree page for page.
            if (objects.Count != document.NumberOfPages)
                throw new UnsupportedImageException("the PDF could not be read (page tree is inconsistent)");
            var pages = new List<PdfPageInfo>();
            for (var number = 1; number <= document.NumberOfPages; number++)
            {
                var dictionary = document.GetPage<PdfImageScanner.PageDictionary>(number).Dictionary;
                var id = objects[number - 1];
                pages.Add(new PdfPageInfo(number, id, Geometry(document, number, dictionary), Media(document, dictionary)));
            }
            return pages;
        }
        catch (UnsupportedImageException)
        {
            throw;
        }
        catch (PdfDocumentEncryptedException)
        {
            throw new UnsupportedImageException("encrypted PDFs are not supported");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new UnsupportedImageException($"the PDF could not be read ({PdfImageScanner.FirstLine(ex.Message)})", ex);
        }
    }

    /// <summary>
    /// The page objects in page order, from a walk of the page tree (PdfPig's page factory does not hand out the
    /// page's reference). Each node is visited once and the walk is at most 64 levels deep.
    /// </summary>
    private static List<PdfObjectId> PageObjects(PdfDocument document)
    {
        var objects = new List<PdfObjectId>();
        var seen = new HashSet<IndirectReference>();
        Visit(Get(document.Structure.Catalog.CatalogDictionary, "Pages"), 0);
        return objects;

        void Visit(IToken? token, int depth)
        {
            if (token is not IndirectReferenceToken reference || depth >= MaxParents || !seen.Add(reference.Data)) return;
            if (Resolve(document, reference) is not DictionaryToken node) return;
            if (Resolve(document, Get(node, "Kids")) is ArrayToken kids)
                foreach (var kid in kids.Data) Visit(kid, depth + 1);
            else
                objects.Add(new PdfObjectId(checked((int)reference.Data.ObjectNumber), reference.Data.Generation));
        }
    }

    private static PageGeometry Geometry(PdfDocument document, int number, DictionaryToken page)
    {
        var box = Box(document, page, "TrimBox", inherit: false)
                  ?? Box(document, page, "CropBox", inherit: true)
                  ?? Box(document, page, "MediaBox", inherit: true);
        var userUnit = Resolve(document, Get(page, "UserUnit")) is NumericToken u ? u.Double : 1;
        if (box is not { } measured || !Usable(measured) || !double.IsFinite(userUnit) || userUnit <= 0)
            throw new UnsupportedImageException($"the PDF could not be read (page {number} has no usable size)");
        return new PageGeometry(measured, Rotate(document, page), userUnit);
    }

    /// <summary>The page's (inherited) MediaBox, or null when it has none with a width and height above 0.</summary>
    private static PageBox? Media(PdfDocument document, DictionaryToken page) =>
        Box(document, page, "MediaBox", inherit: true) is { } box && Usable(box) ? box : null;

    private static bool Usable(PageBox box) =>
        double.IsFinite(box.X1 - box.X0) && box.X1 > box.X0 && double.IsFinite(box.Y1 - box.Y0) && box.Y1 > box.Y0;

    /// <summary>The page's box of that key (inherited when <paramref name="inherit"/>), with its corners put in order.</summary>
    private static PageBox? Box(PdfDocument document, DictionaryToken page, string key, bool inherit)
    {
        var node = page;
        for (var i = 0; node != null && i < MaxParents; i++)
        {
            if (Resolve(document, Get(node, key)) is ArrayToken { Data.Count: >= 4 } array)
            {
                var v = array.Data.Take(4).Select(t => Resolve(document, t) is NumericToken n ? n.Double : double.NaN).ToArray();
                if (v.All(double.IsFinite))
                    return new PageBox(Math.Min(v[0], v[2]), Math.Min(v[1], v[3]), Math.Max(v[0], v[2]), Math.Max(v[1], v[3]));
            }
            if (!inherit) return null;
            node = Resolve(document, Get(node, "Parent")) as DictionaryToken;
        }
        return null;
    }

    /// <summary>The inherited <c>/Rotate</c> as 0, 90, 180 or 270; a value that is not a multiple of 90 counts as 0, as in readers.</summary>
    private static int Rotate(PdfDocument document, DictionaryToken page)
    {
        var node = page;
        for (var i = 0; node != null && i < MaxParents; i++)
        {
            if (Resolve(document, Get(node, "Rotate")) is NumericToken n)
            {
                if (!double.IsFinite(n.Double) || n.Double != Math.Floor(n.Double) || Math.Abs(n.Double) > int.MaxValue) return 0;
                var degrees = (((int)n.Double % 360) + 360) % 360;
                return degrees % 90 == 0 ? degrees : 0;
            }
            node = Resolve(document, Get(node, "Parent")) as DictionaryToken;
        }
        return 0;
    }

    private static IToken? Get(DictionaryToken? dictionary, string key) =>
        dictionary != null && dictionary.Data.TryGetValue(key, out var value) ? value : null;

    private static IToken? Resolve(PdfDocument document, IToken? token)
    {
        for (var i = 0; token is IndirectReferenceToken reference && i < 32; i++)
            token = document.Structure.GetObject(reference.Data)?.Data;
        return token is IndirectReferenceToken ? null : token;
    }
}
