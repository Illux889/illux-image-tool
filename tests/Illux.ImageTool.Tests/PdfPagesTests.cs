using Illux.ImageTool.Imaging;
using Illux.ImageTool.Options;
using Illux.ImageTool.Pdf.Input;

namespace Illux.ImageTool.Tests;

public sealed class PdfPagesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "illux-pdfpages-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>A one-page PDF (page object 3) with the given entries on the page and on its /Pages node.</summary>
    private string Page(string name, string pageEntries, string pagesEntries = "") =>
        TestPdfs.Classic(_dir, name,
            (2, $"2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 {pagesEntries} >>\nendobj"),
            (3, $"3 0 obj\n<< /Type /Page /Parent 2 0 R {pageEntries} /Resources << >> >>\nendobj"));

    [Fact]
    public void Read_OnePage_MediaBoxAndTrimBox()
    {
        var image = TestImages.Write(_dir, "a.jpg", 60, 45, ImageMagick.ColorSpace.sRGB, 8, 72);
        var pages = PdfPages.Read(TestPdfs.OnePage(_dir, "one.pdf", image, 20, 25));

        var page = Assert.Single(pages);
        Assert.Equal(1, page.Number);
        Assert.Equal(0, page.Geometry.Rotate);
        Assert.Equal(1, page.Geometry.UserUnit);
        Assert.Equal(0, page.Geometry.Measured.X0, 0.001);
        Assert.Equal(0, page.Geometry.Measured.Y0, 0.001);
        Assert.Equal(20 * 72 / 2.54, page.Geometry.Measured.X1, 0.01);
        Assert.Equal(25 * 72 / 2.54, page.Geometry.Measured.Y1, 0.01);
    }

    [Fact]
    public void Read_ReturnsThePageObject()
    {
        var page = Assert.Single(PdfPages.Read(Page("obj.pdf", "/MediaBox [0 0 100 100]")));

        Assert.Equal(new PdfObjectId(3, 0), page.Object);
    }

    [Fact]
    public void Read_TrimBoxWins()
    {
        var page = Assert.Single(PdfPages.Read(Page("trim.pdf", "/MediaBox [0 0 600 800] /TrimBox [10 10 590 790]")));

        Assert.Equal(new PageBox(10, 10, 590, 790), page.Geometry.Measured);
    }

    [Fact]
    public void Read_Media_IsTheInheritedMediaBox_InOrder_WhateverIsMeasured()
    {
        var page = Assert.Single(PdfPages.Read(Page("media.pdf", "/TrimBox [10 10 290 390] /CropBox [5 5 295 395]", "/MediaBox [300 400 0 0]")));

        Assert.Equal(new PageBox(0, 0, 300, 400), page.Media);
        Assert.Equal(new PageBox(10, 10, 290, 390), page.Geometry.Measured);
    }

    [Theory]
    [InlineData("/CropBox [0 0 100 100]")]
    [InlineData("/MediaBox [0 0 0 100] /CropBox [0 0 100 100]")]
    public void Read_NoUsableMediaBox_MediaNull_PageStillRead(string entries)
    {
        var page = Assert.Single(PdfPages.Read(Page("nomedia.pdf", entries)));

        Assert.Null(page.Media);
        Assert.Equal(new PageBox(0, 0, 100, 100), page.Geometry.Measured);
    }

    [Fact]
    public void Read_CropBoxUsedWithoutTrimBox()
    {
        var page = Assert.Single(PdfPages.Read(Page("crop.pdf", "/MediaBox [0 0 600 800] /CropBox [5 6 500 700]")));

        Assert.Equal(new PageBox(5, 6, 500, 700), page.Geometry.Measured);
    }

    [Fact]
    public void Read_InheritedMediaBoxAndRotate()
    {
        var page = Assert.Single(PdfPages.Read(Page("inherit.pdf", "", "/MediaBox [0 0 300 400] /Rotate 90"))).Geometry;

        Assert.Equal(new PageBox(0, 0, 300, 400), page.Measured);
        Assert.Equal(90, page.Rotate);
    }

    [Theory]
    [InlineData(-90, 270)]
    [InlineData(450, 90)]
    [InlineData(180, 180)]
    [InlineData(45, 0)]
    public void Read_RotateNormalised(int rotate, int expected)
    {
        var page = Assert.Single(PdfPages.Read(Page($"rot{rotate}.pdf", $"/MediaBox [0 0 100 200] /Rotate {rotate}")));

        Assert.Equal(expected, page.Geometry.Rotate);
    }

    [Fact]
    public void Read_ReversedCorners_AreNormalised()
    {
        var page = Assert.Single(PdfPages.Read(Page("rev.pdf", "/MediaBox [600 800 0 0]")));

        Assert.Equal(new PageBox(0, 0, 600, 800), page.Geometry.Measured);
    }

    [Fact]
    public void Read_UserUnit()
    {
        var page = Assert.Single(PdfPages.Read(Page("uu.pdf", "/MediaBox [0 0 100 100] /UserUnit 2.5")));

        Assert.Equal(2.5, page.Geometry.UserUnit);
    }

    [Theory]
    [InlineData("/MediaBox [0 0 0 100]")]
    [InlineData("/MediaBox [0 0 100 100] /UserUnit 0")]
    [InlineData("/MediaBox [0 0 100 100] /UserUnit -2")]
    public void Read_UnusableSize_Throws(string entries)
    {
        var ex = Assert.Throws<UnsupportedImageException>(() => PdfPages.Read(Page("bad.pdf", entries)));

        Assert.Equal("the PDF could not be read (page 1 has no usable size)", ex.Message);
    }

    [Fact]
    public void Read_NotAPdf_Throws()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "junk.pdf");
        File.WriteAllText(path, "not a pdf");

        var ex = Assert.Throws<UnsupportedImageException>(() => PdfPages.Read(path));

        Assert.StartsWith("the PDF could not be read (", ex.Message);
    }

    [Fact]
    public void Read_Encrypted_Throws()
    {
        var ex = Assert.Throws<UnsupportedImageException>(() => PdfPages.Read(TestPdfs.Encrypted(_dir, "enc.pdf")));

        Assert.Equal("encrypted PDFs are not supported", ex.Message);
    }

    [Fact]
    public void Read_DuplicateKid_Throws()
    {
        var path = TestPdfs.Classic(_dir, "dup.pdf",
            (2, "2 0 obj\n<< /Type /Pages /Kids [3 0 R 3 0 R] /Count 2 >>\nendobj"));

        var ex = Assert.Throws<UnsupportedImageException>(() => PdfPages.Read(path));

        Assert.Equal("the PDF could not be read (page tree is inconsistent)", ex.Message);
    }
}
