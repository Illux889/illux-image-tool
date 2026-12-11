using ImageMagick;
using Illux.ImageTool.Batch;
using Illux.ImageTool.Imaging;
using Illux.ImageTool.Options;
using Illux.ImageTool.Pdf;
using Illux.ImageTool.Pdf.Input;
using UglyToad.PdfPig;

namespace Illux.ImageTool.Tests;

/// <summary>
/// <see cref="ImageToPagePdf"/>: with an ordered page size an image becomes a one-page PDF of that size (design spec 6.2
/// step 1, 6.3): judged and processed at the ordered size, then written with <c>PdfImageWriter.WriteAtSize</c>; and its
/// use by <see cref="FileProcessor"/>.
/// </summary>
public sealed class ImageToPagePdfTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "illux-imagepage-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        PdfCheckOutput.Keep(_dir, "imagepage");
        try { Directory.Delete(_dir, true); } catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string Src => Path.Combine(_dir, "in");

    private string Work => Directory.CreateDirectory(Path.Combine(_dir, "work")).FullName;

    private string OutDir => Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName;

    private string Output => Path.Combine(OutDir, "a.pdf");

    private string[] OutNames() => Directory.GetFileSystemEntries(OutDir).Select(p => Path.GetFileName(p)!).Order().ToArray();

    private static ProcessingOptions Order(double widthMm, double heightMm, double enlargeMm = 0) =>
        ProcessingOptions.Default with { Page = new PageSize(widthMm, heightMm, enlargeMm) };

    private Task<PipelineResult> Run(string input, ProcessingOptions options) =>
        ImageToPagePdf.RunAsync(input, Work, Output, options, CancellationToken.None);

    /// <summary>A plain-colour sRGB JPEG (quick to make at print sizes) with the given ppi and EXIF orientation.</summary>
    private string Jpeg(string name, int w, int h, double ppi, int orientation = 1)
    {
        Directory.CreateDirectory(Src);
        var path = Path.Combine(Src, name);
        using var image = new MagickImage(MagickColors.SkyBlue, (uint)w, (uint)h);
        image.Density = new Density(ppi, ppi, DensityUnit.PixelsPerInch);
        if (orientation != 1)
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)orientation);
            image.SetProfile(exif);
            image.Orientation = (OrientationType)orientation;
        }
        image.Write(path, MagickFormat.Jpeg);
        return path;
    }

    /// <summary>2362 × 2953 px: 20.0 × 25.0 cm at 300 ppi (rule Small, 250–350).</summary>
    private string Portrait(double ppi = 300) => Jpeg("a.jpg", 2362, 2953, ppi);

    /// <summary>The page's displayed size as <see cref="PageSizing.Mm"/> writes it.</summary>
    private static string PageSize(string pdf)
    {
        var geometry = Assert.Single(PdfPages.Read(pdf)).Geometry;
        var box = geometry.Measured;
        Assert.Equal(0, geometry.Rotate);
        return PageSizing.Mm((box.X1 - box.X0) * geometry.UserUnit * PageSizing.MmPerPoint, (box.Y1 - box.Y0) * geometry.UserUnit * PageSizing.MmPerPoint);
    }

    /// <summary>The data of the one image in the PDF, as stored (a JPEG's DCT stream).</summary>
    private static byte[] ImageData(string pdf)
    {
        using var document = PdfDocument.Open(File.ReadAllBytes(pdf));
        return Assert.Single(document.GetPage(1).GetImages()).RawBytes.ToArray();
    }

    private static bool Resampled(PipelineResult result) => result.Messages.Any(m => m.Contains("ppi (rule"));

    [Fact]
    public async Task Run_RightSize_Ready()
    {
        var input = Portrait();

        var result = await Run(input, Order(200, 250));

        Assert.Equal(Status.Ok, result.Status);
        Assert.False(result.Changed);
        Assert.Equal(Output, result.OutputPath);
        Assert.Equal("200 × 250 mm", result.FinalSize);
        Assert.DoesNotContain(result.Messages, m => m.StartsWith("the image", StringComparison.Ordinal));
        Assert.Contains("no change needed", result.Messages);
        Assert.Equal("200 × 250 mm", PageSize(Output));
        Assert.Equal(File.ReadAllBytes(input), ImageData(Output)); // the JPEG goes in as it is (ruling 1)
        Assert.Empty(Directory.GetFileSystemEntries(Work)); // the work image is removed
    }

    [Fact]
    public async Task Run_WrongSize_Scaled()
    {
        // 296 ppi: 202.7 × 253.4 mm. At the ordered size the image is about 300 ppi, so it is not resampled.
        var input = Portrait(296);

        var result = await Run(input, Order(200, 250));

        Assert.Equal(Status.Ok, result.Status);
        Assert.True(result.Changed);
        Assert.Equal("the image: 202.7 × 253.4 mm → 200 × 250 mm", result.Messages[0]);
        Assert.DoesNotContain("no change needed", result.Messages);
        Assert.False(Resampled(result));
        Assert.Equal(300, result.FinalResolution.X, 0.1);
        Assert.Equal(300, result.FinalResolution.Y, 0.1);
        Assert.Equal("200 × 250 mm", result.FinalSize);
        Assert.Equal("200 × 250 mm", PageSize(Output));
        Assert.Equal(File.ReadAllBytes(input), ImageData(Output));
    }

    [Fact]
    public async Task Run_WrongSize_JudgedAtOrderedSize()
    {
        // 300 ppi as stored (inside 250–350), but shown at 100 × 125 mm it is 600 ppi: resampled to 300 ppi there.
        var input = Portrait();

        var result = await Run(input, Order(100, 125));

        Assert.True(result.Changed);
        Assert.Equal("the image: 200.0 × 250.0 mm → 100 × 125 mm", result.Messages[0]);
        Assert.True(Resampled(result));
        Assert.Equal(new Resolution(300, 300), result.FinalResolution);
        Assert.Equal("100 × 125 mm", PageSize(Output));
        using var document = PdfDocument.Open(File.ReadAllBytes(Output));
        var image = Assert.Single(document.GetPage(1).GetImages());
        Assert.Equal((1181, 1476), (image.WidthInSamples, image.HeightInSamples)); // 2362 × 300/599.95, 2953 × 300/600.05
    }

    [Fact]
    public async Task Run_Enlarge()
    {
        var input = Portrait();

        var result = await Run(input, Order(200, 250, 1));

        Assert.Equal(Status.Ok, result.Status);
        Assert.False(result.Changed);
        Assert.False(Resampled(result)); // judged before the enlargement
        Assert.Equal("202 × 252 mm", result.FinalSize);
        Assert.Equal("202 × 252 mm", PageSize(Output));
        Assert.Equal(File.ReadAllBytes(input), ImageData(Output));
    }

    [Theory]
    [InlineData(300, false)]
    [InlineData(296, true)]
    public async Task Run_Orientation6_DisplayedShapeCounts(double ppi, bool corrected)
    {
        // Stored landscape (2953 × 2362 px), EXIF 6: displayed portrait, so it matches a portrait order. When scaled, the
        // ppi at the ordered size is taken along the stored axes (about 300 both ways; swapped, one would be 375).
        var input = Jpeg("a.jpg", 2953, 2362, ppi, orientation: 6);

        var result = await Run(input, Order(200, 250));

        Assert.Equal(Status.Ok, result.Status);
        Assert.Equal(corrected, result.Changed);
        if (corrected) Assert.Equal("the image: 202.7 × 253.4 mm → 200 × 250 mm", result.Messages[0]);
        Assert.False(Resampled(result));
        Assert.Equal("200 × 250 mm", PageSize(Output));
        Assert.Equal(File.ReadAllBytes(input), ImageData(Output));
    }

    [Fact]
    public async Task Run_Turned_Fails()
    {
        var input = Jpeg("a.jpg", 2953, 2362, 300);

        var result = await Run(input, Order(200, 250));

        Assert.Equal(Status.Error, result.Status);
        Assert.Equal(["the image is 250.0 × 200.0 mm, ordered 200 × 250 mm: proportions differ, not scaled"], result.Messages);
        Assert.Empty(OutNames());
        Assert.Empty(Directory.GetFileSystemEntries(Work));
    }

    [Theory]
    [InlineData(MissingPpiPolicy.Assume72)]
    [InlineData(MissingPpiPolicy.Skip)]
    public async Task Run_NoPpi_Assumes72_Warning(MissingPpiPolicy policy)
    {
        // 567 × 709 px at 72 ppi: 200.0 × 250.1 mm, the ordered size; 72 ppi is resampled to 300.
        var input = TestImages.Write(Src, "a.jpg", 567, 709, ColorSpace.sRGB, 8, null);

        var result = await Run(input, Order(200, 250) with { MissingPpi = policy });

        Assert.Equal(Status.Warning, result.Status);
        Assert.Equal("no resolution stored — assumed 72 ppi", result.Messages[0]); // as for an image file without a page size
        Assert.True(Resampled(result));
        Assert.Equal("200 × 250.1 mm", PageSize(Output));
    }

    [Fact]
    public async Task Run_NoPpi_MissingPpiError_Fails()
    {
        var input = TestImages.Write(Src, "a.jpg", 567, 709, ColorSpace.sRGB, 8, null);

        var result = await Run(input, Order(200, 250) with { MissingPpi = MissingPpiPolicy.Error });

        Assert.Equal(Status.Error, result.Status);
        Assert.Equal(["no resolution stored (missingppi=error)"], result.Messages);
        Assert.Empty(OutNames());
    }

    [Theory]
    [InlineData("png")]
    [InlineData("tif")]
    public async Task Run_LosslessImageWithIccProfile_ProfileBytesUnchanged(string kind)
    {
        // 236 × 295 px at 300 ppi: 20.0 × 25.0 mm, as ordered. A PNG with an iCCP chunk (sRGB), a CMYK TIFF with its profile.
        var (input, profile) = kind == "png"
            ? (TestImages.Write(Src, "a.png", 236, 295, ColorSpace.sRGB, 8, 300), TestImages.SrgbIcc)
            : (TestImages.Write(Src, "a.tif", 236, 295, ColorSpace.CMYK, 8, 300, icc: TestImages.CmykIcc), TestImages.CmykIcc);
        if (kind == "png")
        {
            using var image = new MagickImage(input);
            image.SetProfile(new ColorProfile(TestImages.SrgbIcc));
            image.Settings.SetDefine(MagickFormat.Png, "preserve-iCCP", true); // otherwise sRGB becomes an sRGB chunk
            image.Write(input);
        }

        var result = await Run(input, Order(20, 25));

        Assert.NotEqual(Status.Error, result.Status);
        Assert.Equal("20 × 25 mm", PageSize(Output));
        Assert.Equal(profile, IccStream(Output));
    }

    /// <summary>The data of the ICC stream the image's colour space refers to.</summary>
    private static byte[] IccStream(string pdf)
    {
        var raw = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(pdf));
        var match = System.Text.RegularExpressions.Regex.Match(raw, @"/ColorSpace \[/ICCBased (\d+) 0 R\]");
        Assert.True(match.Success, "no ICCBased colour space");
        using var document = PdfDocument.Open(File.ReadAllBytes(pdf));
        var stream = Assert.IsType<UglyToad.PdfPig.Tokens.StreamToken>(document.Structure.GetObject(
            new UglyToad.PdfPig.Core.IndirectReference(int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), 0)).Data);
        return stream.Data.ToArray();
    }

    [Fact]
    public async Task Run_Lab_Fails()
    {
        Directory.CreateDirectory(Src);
        var input = Path.Combine(Src, "lab.tif");
        using (var image = new MagickImage(MagickColors.SkyBlue, 236, 295))
        {
            image.ColorSpace = ColorSpace.Lab;
            image.Density = new Density(300, 300, DensityUnit.PixelsPerInch);
            image.Write(input, MagickFormat.Tiff);
        }

        var result = await Process(input, Order(20, 25));

        Assert.Equal(Status.Error, result.Status);
        Assert.Contains("Lab", Assert.Single(result.Messages));
        Assert.Empty(result.Outputs);
        Assert.Empty(OutNames()); // no PDF and no temporary folder left
    }

    // ---- wallpaper cut (wallpaper-cut design 6.2-6.4) ----

    /// <summary>80 × 40 mm with 1 mm enlargement, cut 10 mm left and 5 mm top from 110 × 55 mm (as the PDF tests).</summary>
    private static ProcessingOptions CutOrder(double fullHeightMm = 55, double cutLeftMm = 10) =>
        ProcessingOptions.Default with { Page = new PageSize(80, 40, 1, new WallpaperCut(110, fullHeightMm, cutLeftMm, 5)) };

    private const string CutChange = "the image: 110.0 × 55.0 mm → 110 × 55 mm, cut 10 mm left and 5 mm top to 80 × 40 mm";

    /// <summary>
    /// The one image as drawn on page 1, in mm: its displayed left edge from the page's left, its displayed top edge
    /// above the page's top (negative: below), its width and height. The page has no /Rotate; an image turned by its
    /// matrix (EXIF 5-8) has a turned bounding box, so the extent of its corners is taken.
    /// </summary>
    private static (double Left, double AboveTop, double Width, double Height) ImageBoundsMm(string pdf)
    {
        using var document = PdfDocument.Open(File.ReadAllBytes(pdf));
        var page = document.GetPage(1);
        var box = Assert.Single(page.GetImages()).BoundingBox;
        var corners = new[] { box.BottomLeft, box.BottomRight, box.TopLeft, box.TopRight };
        double left = corners.Min(c => c.X), right = corners.Max(c => c.X);
        double bottom = corners.Min(c => c.Y), top = corners.Max(c => c.Y);
        const double mm = 25.4 / 72;
        return (left * mm, (top - page.Height) * mm, (right - left) * mm, (top - bottom) * mm);
    }

    /// <summary>
    /// The image's displayed top-left lies 10 × 82/80 mm left of and 5 × 42/40 mm above the page's top-left; the whole
    /// 110 × 55 mm image is enlarged by 82/80 × 42/40.
    /// </summary>
    private static void AssertCutPlacement(string pdf)
    {
        var (left, aboveTop, width, height) = ImageBoundsMm(pdf);
        Assert.Equal(-10 * 82 / 80.0, left, 0.01);
        Assert.Equal(5 * 42 / 40.0, aboveTop, 0.01);
        Assert.Equal(110 * 82 / 80.0, width, 0.01);
        Assert.Equal(55 * 42 / 40.0, height, 0.01);
    }

    [Fact]
    public async Task RunAsync_Cut_Jpeg()
    {
        // 1100 × 550 px at 254 ppi: 110 × 55 mm, the size before cutting, at 254 ppi (rule Small): not resampled.
        var input = TestImages.Write(Src, "a.jpg", 1100, 550, ColorSpace.sRGB, 8, 254, icc: TestImages.SrgbIcc);

        var result = await Run(input, CutOrder());

        Assert.Equal(Status.Ok, result.Status);
        Assert.True(result.Changed);
        Assert.Equal(CutChange, result.Messages[0]);
        Assert.DoesNotContain("no change needed", result.Messages);
        Assert.False(Resampled(result));
        Assert.Equal(254, result.FinalResolution.X, 0.01);
        Assert.Equal(254, result.FinalResolution.Y, 0.01);
        Assert.Equal("82 × 42 mm", result.FinalSize);
        Assert.Equal("82 × 42 mm", PageSize(Output));
        Assert.Equal(File.ReadAllBytes(input), ImageData(Output)); // the JPEG goes in as it is
        Assert.Equal(TestImages.SrgbIcc, IccStream(Output));
        AssertCutPlacement(Output);
        Assert.Empty(Directory.GetFileSystemEntries(Work)); // the work image and the uncut PDF are removed
        Assert.Equal(["a.pdf"], OutNames());
    }

    [Theory]
    [InlineData("png")]
    [InlineData("tif")]
    public async Task RunAsync_Cut_Lossless_ProfileBytesUnchanged(string kind)
    {
        // 1100 × 550 px at 254 ppi: 110 × 55 mm before cutting. A PNG with an iCCP chunk (sRGB), a CMYK TIFF with its profile.
        var (input, profile) = kind == "png"
            ? (TestImages.Write(Src, "a.png", 1100, 550, ColorSpace.sRGB, 8, 254), TestImages.SrgbIcc)
            : (TestImages.Write(Src, "a.tif", 1100, 550, ColorSpace.CMYK, 8, 254, icc: TestImages.CmykIcc), TestImages.CmykIcc);
        if (kind == "png")
        {
            using var image = new MagickImage(input);
            image.SetProfile(new ColorProfile(TestImages.SrgbIcc));
            image.Settings.SetDefine(MagickFormat.Png, "preserve-iCCP", true); // otherwise sRGB becomes an sRGB chunk
            image.Write(input);
        }

        var result = await Run(input, CutOrder());

        Assert.Equal(Status.Ok, result.Status);
        Assert.True(result.Changed);
        Assert.Equal(CutChange, result.Messages[0]);
        Assert.False(Resampled(result));
        Assert.Equal("82 × 42 mm", result.FinalSize);
        Assert.Equal("82 × 42 mm", PageSize(Output));
        Assert.Equal(profile, IccStream(Output));
        AssertCutPlacement(Output);
        Assert.Empty(Directory.GetFileSystemEntries(Work));
        Assert.Equal(["a.pdf"], OutNames());
    }

    [Fact]
    public async Task RunAsync_Cut_JudgedAtFullSize()
    {
        // 1000 × 500 px at 254 ppi is 100 × 50 mm; stretched to 110 × 55 mm it is 230.9 ppi: resampled to 300 ppi there.
        var input = Jpeg("a.jpg", 1000, 500, 254);

        var result = await Run(input, CutOrder());

        Assert.Equal(Status.Ok, result.Status);
        Assert.Equal("the image: 100.0 × 50.0 mm → 110 × 55 mm, cut 10 mm left and 5 mm top to 80 × 40 mm", result.Messages[0]);
        Assert.True(Resampled(result));
        Assert.Equal("82 × 42 mm", PageSize(Output));
        using (var document = PdfDocument.Open(File.ReadAllBytes(Output)))
        {
            var image = Assert.Single(document.GetPage(1).GetImages());
            Assert.Equal((1299, 650), (image.WidthInSamples, image.HeightInSamples));
        }
        AssertCutPlacement(Output);
        Assert.Empty(Directory.GetFileSystemEntries(Work));
    }

    [Fact]
    public async Task RunAsync_Cut_WrongProportions_Fails()
    {
        var input = Jpeg("a.jpg", 1100, 550, 254);

        var result = await Run(input, CutOrder(fullHeightMm: 60));

        Assert.Equal(Status.Error, result.Status);
        Assert.Equal(["the image is 110.0 × 55.0 mm, before cutting 110 × 60 mm: proportions differ, not scaled"], result.Messages);
        Assert.Empty(OutNames());
        Assert.Empty(Directory.GetFileSystemEntries(Work));
    }

    [Fact]
    public async Task RunAsync_Cut_DoesNotFit_Fails()
    {
        var input = Jpeg("a.jpg", 1100, 550, 254);

        var result = await Run(input, CutOrder(cutLeftMm: 31));

        Assert.Equal(Status.Error, result.Status);
        Assert.Equal(["the image: cut does not fit: cut left 31 mm + width 80 mm is more than the width before cutting 110 mm"],
            result.Messages);
        Assert.Empty(OutNames());
    }

    [Fact]
    public async Task RunAsync_Cut_Exif6()
    {
        // Stored 550 × 1100 px (portrait), EXIF 6: displayed 110 × 55 mm, which is what the cut is measured on.
        var input = Jpeg("a.jpg", 550, 1100, 254, orientation: 6);

        var result = await Run(input, CutOrder());

        Assert.Equal(Status.Ok, result.Status);
        Assert.Equal(CutChange, result.Messages[0]);
        Assert.False(Resampled(result));
        Assert.Equal("82 × 42 mm", PageSize(Output));
        Assert.Equal(File.ReadAllBytes(input), ImageData(Output));
        AssertCutPlacement(Output);
        Assert.Empty(Directory.GetFileSystemEntries(Work));
    }

    [Fact]
    public async Task RunAsync_WithoutCut_Unchanged()
    {
        // A plain width/height order is still written in one step: the same PDF as PdfImageWriter.WriteAtSize writes for
        // the input (apart from its creation date), and nothing is left in the work folder.
        var input = Portrait();
        var expected = Path.Combine(_dir, "expected.pdf");
        PdfImageWriter.WriteAtSize(input, 202, 252, expected);

        var result = await Run(input, Order(200, 250, 1));

        Assert.Equal(Status.Ok, result.Status);
        Assert.False(result.Changed);
        Assert.Equal(WithoutDate(expected), WithoutDate(Output));
        Assert.Empty(Directory.GetFileSystemEntries(Work));
        Assert.Equal(["a.pdf"], OutNames());
    }

    private static string WithoutDate(string pdf) => System.Text.RegularExpressions.Regex.Replace(
        System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(pdf)), @"/CreationDate \([^)]*\)", "/CreationDate ()");

    private Task<FileResult> Process(string input, ProcessingOptions options) =>
        FileProcessor.ProcessAsync(input, OutDir, options, NamePolicy.Overwrite,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase), CancellationToken.None);

    [Theory]
    [InlineData(OutputMode.Same)]
    [InlineData(OutputMode.Pdf)]
    [InlineData(OutputMode.Both)]
    public async Task FileProcessor_ImageWithPage_OnlyAPdfIsWritten(OutputMode output)
    {
        var input = Portrait(296);

        var result = await Process(input, Order(200, 250) with { Output = output });

        Assert.Equal(Status.Ok, result.Status);
        Assert.Equal(["a.pdf"], OutNames());
        Assert.Equal([Output], result.Outputs);
        Assert.Equal("the image: 202.7 × 253.4 mm → 200 × 250 mm", result.Messages[0]);
        Assert.Equal("200 × 250 mm", PageSize(Output));
        Assert.Equal(File.ReadAllBytes(input), ImageData(Output));
    }

    [Fact]
    public async Task FileProcessor_ImageWithPage_FailedPlan_NoOutput()
    {
        var input = Jpeg("a.jpg", 2953, 2362, 300);

        var result = await Process(input, Order(200, 250));

        Assert.Equal(Status.Error, result.Status);
        Assert.Equal(["the image is 250.0 × 200.0 mm, ordered 200 × 250 mm: proportions differ, not scaled"], result.Messages);
        Assert.Empty(OutNames());
    }
}
