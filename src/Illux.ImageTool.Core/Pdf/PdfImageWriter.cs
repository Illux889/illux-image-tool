using System.Globalization;
using System.Reflection;
using System.Text;
using ImageMagick;
using Illux.ImageTool.Imaging;
using Illux.ImageTool.Jpeg;
using Illux.ImageTool.Options;

namespace Illux.ImageTool.Pdf;

/// <summary>
/// Wraps one image in a one-page PDF 1.6 without changing it (spec 9): JPEG data is embedded byte for byte
/// (DCTDecode), other formats as lossless FlateDecode samples; an embedded ICC profile becomes an ICCBased colour
/// space, alpha becomes a soft mask. No colour conversion. An EXIF orientation (2-8) is shown the way viewers show
/// it, through the page's transformation matrix and a turned page size; the image data itself is not touched (R41).
/// </summary>
public static class PdfImageWriter
{
    private const string PdfVersion = "1.6";

    // Largest page side in default user space units that Acrobat accepts (PDF 1.6 implementation limit).
    private const double MaxPageUnits = 14400;

    /// <summary>The refusal of <see cref="WriteAtSize"/> for a profile that does not describe the image's colours.</summary>
    internal const string MismatchedProfileMessage =
        "the image's colour profile does not match its colours, so it cannot go into the PDF unchanged";

    /// <summary>
    /// Writes <paramref name="pdfPath"/>: one page of (pixels / ppi × 72) points showing the image of
    /// <paramref name="imagePath"/>. A colour profile that does not match the image's colours is left out (device
    /// colour space), or with <paramref name="strictProfile"/> throws <see cref="UnsupportedImageException"/> as
    /// <see cref="WriteAtSize"/> does (with a result file, design spec 6.4). On any exception the partial PDF is deleted
    /// and the exception rethrown.
    /// </summary>
    public static void Write(string imagePath, Resolution resolution, string pdfPath, bool strictProfile = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(imagePath);
        ArgumentNullException.ThrowIfNull(resolution);
        ArgumentException.ThrowIfNullOrEmpty(pdfPath);
        if (!IsPositive(resolution.X) || !IsPositive(resolution.Y))
            throw new ArgumentOutOfRangeException(nameof(resolution), resolution, "Resolution must be positive.");

        WriteDocument(imagePath, pdfPath, strictProfile,
            image => (image.Width / resolution.X * 72, image.Height / resolution.Y * 72));
    }

    /// <summary>
    /// Writes <paramref name="pdfPath"/>: one page that, as displayed, is exactly <paramref name="pageWidthMm"/> ×
    /// <paramref name="pageHeightMm"/> and is filled by the image of <paramref name="imagePath"/> (its EXIF orientation
    /// applied as in <see cref="Write"/>, so for 5-8 the stored width runs along the page's height). MediaBox and TrimBox
    /// are the whole page. A colour profile that does not match the image's colours throws
    /// <see cref="UnsupportedImageException"/>: the image could not keep its colours unchanged (design spec 6.4). On any
    /// exception the partial PDF is deleted and the exception rethrown.
    /// </summary>
    public static void WriteAtSize(string imagePath, double pageWidthMm, double pageHeightMm, string pdfPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(imagePath);
        ArgumentException.ThrowIfNullOrEmpty(pdfPath);
        if (!IsPositive(pageWidthMm)) throw new ArgumentOutOfRangeException(nameof(pageWidthMm), pageWidthMm, "The page width must be positive.");
        if (!IsPositive(pageHeightMm)) throw new ArgumentOutOfRangeException(nameof(pageHeightMm), pageHeightMm, "The page height must be positive.");

        var widthPt = pageWidthMm / PageSizing.MmPerPoint;
        var heightPt = pageHeightMm / PageSizing.MmPerPoint;
        WriteDocument(imagePath, pdfPath, strictProfile: true,
            image => image.Orientation >= 5 ? (heightPt, widthPt) : (widthPt, heightPt));
    }

    /// <summary>
    /// The EXIF orientation (1-8) of <paramref name="imagePath"/> as <see cref="Write"/> applies it: the EXIF tag of a
    /// JPEG, the orientation ImageMagick reads for other formats (the TIFF tag); 1 when there is none.
    /// </summary>
    internal static int Orientation(string imagePath)
    {
        if (IsJpeg(imagePath)) return ExifOrientation.ReadJpeg(imagePath);

        MagickSetup.Configure();
        var settings = new MagickReadSettings();
        settings.SetDefine(MagickFormat.Tiff, "ignore-layers", true);
        using var image = new MagickImage();
        using (var input = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            image.Ping(input, settings);
        return Orientation(image.Orientation);
    }

    private static int Orientation(OrientationType orientation) => (int)orientation is var o and >= 1 and <= 8 ? o : 1;

    /// <summary>
    /// The shared body of <see cref="Write"/> and <see cref="WriteAtSize"/>: <paramref name="drawnSize"/> gives the image's
    /// size in points along its stored width and height.
    /// </summary>
    private static void WriteDocument(string imagePath, string pdfPath, bool strictProfile,
        Func<ImageObject, (double Width, double Height)> drawnSize)
    {
        var created = false;
        try
        {
            using var output = new FileStream(pdfPath, FileMode.Create, FileAccess.Write, FileShare.None);
            created = true;
            var pdf = new PdfObjectWriter(output);
            pdf.WriteHeader(PdfVersion);
            var image = IsJpeg(imagePath) ? WriteJpegImage(pdf, imagePath, strictProfile) : WriteRasterImage(pdf, imagePath, strictProfile);
            var (widthPt, heightPt) = drawnSize(image);
            WritePage(pdf, image, widthPt, heightPt);
        }
        catch
        {
            if (created) TryDelete(pdfPath);
            throw;
        }
    }

    /// <param name="Orientation">EXIF orientation 1-8 (1 = as stored).</param>
    private sealed record ImageObject(int Number, int Width, int Height, int Orientation);

    private static ImageObject WriteJpegImage(PdfObjectWriter pdf, string path, bool strictProfile)
    {
        var info = JpegInspector.Inspect(path);
        if (info.Precision != 8 || info.Coding is JpegCoding.Lossless or JpegCoding.Arithmetic)
            throw new NotSupportedException($"A {info.Precision}-bit {info.Coding} JPEG cannot be embedded with DCTDecode.");

        var colorSpace = ColorSpace(pdf, info.Components, info.IccProfile, strictProfile);
        // img2pdf's rule: a 4-component JPEG with an Adobe APP14 marker stores inverted CMYK (as Photoshop writes
        // it), so it gets /Decode [1 0 1 0 1 0 1 0]; without the marker the values are taken as they are.
        var decode = info.Components == 4 && info.HasAdobeMarker ? " /Decode [1 0 1 0 1 0 1 0]" : "";

        var number = pdf.Reserve();
        pdf.WriteStream(number,
            ImageEntries(info.Width, info.Height, colorSpace, 8) + " /Filter /DCTDecode" + decode,
            output =>
            {
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                input.CopyTo(output);
            });
        return new ImageObject(number, info.Width, info.Height, ExifOrientation.ReadJpeg(path));
    }

    private static ImageObject WriteRasterImage(PdfObjectWriter pdf, string path, bool strictProfile)
    {
        using var image = PdfSamples.Read(path);

        // Palette images are expanded to their RGB values by the "RGB" export (lossless), not written as /Indexed.
        var (mapping, components) = PdfSamples.RequireLayout(image);
        var bits = image.Depth > 8 ? 16 : 8;
        var width = checked((int)image.Width);
        var height = checked((int)image.Height);

        var colorSpace = ColorSpace(pdf, components, image.GetColorProfile()?.ToByteArray(), strictProfile);

        var softMask = "";
        if (image.HasAlpha)
        {
            var mask = pdf.Reserve();
            pdf.WriteStream(mask, ImageEntries(width, height, "/DeviceGray", bits) + " /Filter /FlateDecode",
                output => PdfSamples.WriteFlate(output, image, "A", bits));
            softMask = $" /SMask {mask} 0 R";
        }

        var number = pdf.Reserve();
        pdf.WriteStream(number, ImageEntries(width, height, colorSpace, bits) + " /Filter /FlateDecode" + softMask,
            output => PdfSamples.WriteFlate(output, image, mapping, bits));
        return new ImageObject(number, width, height, Orientation(image.Orientation));
    }

    private static string ImageEntries(int width, int height, string colorSpace, int bits) =>
        $"/Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace {colorSpace} /BitsPerComponent {bits}";

    /// <summary>
    /// The colour space for an image with <paramref name="components"/> colour components: ICCBased when the profile
    /// describes that many components (the ICC stream is written here), otherwise the matching device space.
    /// A profile for a different colour model is never embedded; with <paramref name="strictProfile"/> it throws
    /// <see cref="UnsupportedImageException"/> instead of falling back to the device space.
    /// </summary>
    private static string ColorSpace(PdfObjectWriter pdf, int components, byte[]? icc, bool strictProfile)
    {
        var (device, iccSpace) = components switch
        {
            1 => ("/DeviceGray", "GRAY"),
            3 => ("/DeviceRGB", "RGB "),
            4 => ("/DeviceCMYK", "CMYK"),
            _ => throw new NotSupportedException($"Images with {components} colour components cannot be written to PDF."),
        };

        // ICC header (ICC.1:2022, 7.2): 128 bytes, data colour space signature at bytes 16..19.
        if (icc is null) return device;
        if (icc.Length < 128 || Encoding.ASCII.GetString(icc, 16, 4) != iccSpace)
            return strictProfile ? throw new UnsupportedImageException(MismatchedProfileMessage) : device;

        var number = pdf.Reserve();
        pdf.WriteStream(number, $"/N {components} /Alternate {device}", output => output.Write(icc));
        return $"[/ICCBased {number} 0 R]";
    }

    /// <param name="widthPt">The image's drawn size in points along its stored width (before the orientation turns it).</param>
    /// <param name="heightPt">The same along its stored height.</param>
    private static void WritePage(PdfObjectWriter pdf, ImageObject image, double widthPt, double heightPt)
    {
        // Ruling R19: Acrobat limits a page side to 14,400 units. For larger pages, PDF 1.6's /UserUnit makes one
        // unit N points (smallest integer N that fits) and the boxes and image matrix are divided by N, so the
        // physical size stays exact.
        var userUnit = (int)Math.Max(1, Math.Ceiling(Math.Max(widthPt, heightPt) / MaxPageUnits));
        var w = widthPt / userUnit;
        var h = heightPt / userUnit;
        var turned = image.Orientation >= 5;
        var width = PdfObjectWriter.Number(turned ? h : w);
        var height = PdfObjectWriter.Number(turned ? w : h);
        var userUnitEntry = userUnit > 1 ? $" /UserUnit {userUnit}" : "";
        var matrix = string.Join(' ', Matrix(image.Orientation, w, h).Select(PdfObjectWriter.Number));

        int catalog = pdf.Reserve(), pages = pdf.Reserve(), page = pdf.Reserve(), contents = pdf.Reserve(), info = pdf.Reserve();
        pdf.WriteStream(contents, "", output => output.Write(Encoding.ASCII.GetBytes($"q {matrix} cm /Im0 Do Q")));
        pdf.WriteObject(page,
            $"<< /Type /Page /Parent {pages} 0 R{userUnitEntry} /MediaBox [0 0 {width} {height}] /TrimBox [0 0 {width} {height}] " +
            $"/Resources << /XObject << /Im0 {image.Number} 0 R >> >> /Contents {contents} 0 R >>");
        pdf.WriteObject(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        pdf.WriteObject(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        pdf.WriteObject(info,
            $"<< /Producer {PdfObjectWriter.LiteralString("Illux Image Tool " + Version())} /CreationDate {PdfDate(DateTimeOffset.Now)} >>");
        pdf.WriteTrailer(catalog, info);
    }

    /// <summary>
    /// The <c>cm</c> matrix that draws the image (the unit square, stored row 0 at the top) of <paramref name="w"/> ×
    /// <paramref name="h"/> units the way EXIF <paramref name="orientation"/> says it is meant to be seen: 2-4 mirror
    /// or turn it half, 5-8 swap the axes (the page is then <paramref name="h"/> wide and <paramref name="w"/> high).
    /// </summary>
    internal static double[] Matrix(int orientation, double w, double h) => orientation switch
    {
        2 => [-w, 0, 0, h, w, 0],   // mirrored left-right
        3 => [-w, 0, 0, -h, w, h],  // turned 180°
        4 => [w, 0, 0, -h, 0, h],   // mirrored top-bottom
        5 => [0, -w, -h, 0, h, w],  // mirrored along the top-left diagonal
        6 => [0, -w, h, 0, 0, w],   // turned 90° clockwise
        7 => [0, w, h, 0, 0, 0],    // mirrored along the top-right diagonal
        8 => [0, w, -h, 0, h, 0],   // turned 90° counter-clockwise
        _ => [w, 0, 0, h, 0, 0],
    };

    /// <summary>The product version without the source revision suffix that the SDK appends ("1.2.3+abc123").</summary>
    private static string Version()
    {
        var version = typeof(PdfImageWriter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(PdfImageWriter).Assembly.GetName().Version?.ToString() ?? "0.0.0";
        var plus = version.IndexOf('+');
        return plus < 0 ? version : version[..plus];
    }

    /// <summary>A PDF date string (ISO 32000-1, 7.9.4), e.g. <c>(D:20261023143000+02'00')</c>.</summary>
    private static string PdfDate(DateTimeOffset time)
    {
        var offset = time.Offset;
        var sign = offset < TimeSpan.Zero ? '-' : '+';
        offset = offset.Duration();
        return string.Create(CultureInfo.InvariantCulture,
            $"(D:{time:yyyyMMddHHmmss}{sign}{offset.Hours:D2}'{offset.Minutes:D2}')");
    }

    internal static bool IsJpeg(string path)
    {
        Span<byte> magic = stackalloc byte[3];
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return input.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false) == 3
            && magic[0] == 0xFF && magic[1] == 0xD8 && magic[2] == 0xFF;
    }

    private static bool IsPositive(double value) => value > 0 && double.IsFinite(value);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
