using Illux.ImageTool.Options;
using Illux.ImageTool.Pdf.Input;

namespace Illux.ImageTool.Tests;

/// <summary>
/// <see cref="PdfPageScaling"/>: a scaled page keeps its MediaBox corner where it was. Scaling about the middle would
/// move a page at 0 0 to a negative, fractional corner, which Illustrator opens with a white line along the top.
/// </summary>
public sealed class PdfPageScalingTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "illux-pagescaling-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>One page with the given MediaBox and TrimBox (points) and a little drawing.</summary>
    private string Page(string mediaBox, string trimBox) => TestPdfs.Bodies(_dir, Guid.NewGuid().ToString("N") + ".pdf",
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
        $"<< /Type /Page /Parent 2 0 R /MediaBox [{mediaBox}] /TrimBox [{trimBox}] /Resources << >> /Contents 4 0 R >>",
        TestPdfs.StreamBody("", "0 0 1 rg 50 50 100 100 re f"));

    private static double Pt(double mm) => mm / PageSizing.MmPerPoint;

    [Theory]
    [InlineData(0, 0)]
    [InlineData(100, 50)]
    public void Transforms_KeepTheMediaBoxCorner(double x0, double y0)
    {
        // 199 × 248.1 mm ordered 200 × 250 with 1 mm enlargement: scaled differently along x and y.
        double x1 = x0 + Pt(199), y1 = y0 + Pt(248.1);
        var pdf = Page(FormattableString.Invariant($"{x0} {y0} {x1} {y1}"), FormattableString.Invariant($"{x0} {y0} {x1} {y1}"));

        var transform = Assert.Single(PdfPageScaling.Plan(pdf, new PageSize(200, 250, 1)).Transforms).Value;

        Assert.Equal(202 / 199.0, transform.Sx, 9);
        Assert.Equal(252 / 248.1, transform.Sy, 9);
        Assert.Equal(x0, transform.Sx * x0 + transform.Tx, 9);
        Assert.Equal(y0, transform.Sy * y0 + transform.Ty, 9);
    }

    [Fact]
    public void Transforms_TrimBoxInside_KeepTheMediaBoxCorner_NotTheTrimBoxs()
    {
        // Measured by its TrimBox (200 × 250 mm), the page is the right size and is only enlarged.
        var pdf = Page(FormattableString.Invariant($"0 0 {Pt(220)} {Pt(270)}"),
            FormattableString.Invariant($"{Pt(10)} {Pt(10)} {Pt(210)} {Pt(260)}"));

        var transform = Assert.Single(PdfPageScaling.Plan(pdf, new PageSize(200, 250, 1)).Transforms).Value;

        Assert.Equal(202 / 200.0, transform.Sx, 9);
        Assert.Equal(252 / 250.0, transform.Sy, 9);
        Assert.Equal(0, transform.Tx);
        Assert.Equal(0, transform.Ty);
    }
}
