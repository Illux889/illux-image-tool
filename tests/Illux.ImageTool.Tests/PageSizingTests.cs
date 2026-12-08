using Illux.ImageTool.Options;

namespace Illux.ImageTool.Tests;

public sealed class PageSizingTests
{
    private const double Pt = 72 / 25.4;

    private static PageGeometry Page(double wMm, double hMm, int rotate = 0, double userUnit = 1) =>
        new(new PageBox(0, 0, wMm * Pt, hMm * Pt), rotate, userUnit);

    private static PageSize Order(double w = 200, double h = 250, double enlarge = 0) => new(w, h, enlarge);

    [Fact]
    public void Plan_RightSize_NoChange()
    {
        var plan = PageSizing.Plan(Page(200, 250), Order(), 1);

        Assert.Equal(1, plan.Sx, 6);
        Assert.Equal(1, plan.Sy, 6);
        Assert.False(plan.Corrected);
        Assert.Null(plan.Failure);
        Assert.Equal(200, plan.FinalWidthMm, 6);
        Assert.Equal(250, plan.FinalHeightMm, 6);
    }

    [Fact]
    public void Plan_WithinTolerance_NoChange()
    {
        var plan = PageSizing.Plan(Page(199.6, 250.4), Order(), 1);

        Assert.False(plan.Corrected);
        Assert.Null(plan.Failure);
        Assert.Equal(1, plan.Sx, 6);
        Assert.Equal(1, plan.Sy, 6);
    }

    [Fact]
    public void Plan_WrongSize_SameProportions()
    {
        var plan = PageSizing.Plan(Page(199, 248.1), Order(), 1);

        Assert.True(plan.Corrected);
        Assert.Null(plan.Failure);
        Assert.Equal(200 / 199.0, plan.OrderSx, 6);
        Assert.Equal(250 / 248.1, plan.OrderSy, 6);
        Assert.Equal("page 1: 199.0 × 248.1 mm → 200 × 250 mm", plan.Change);
        Assert.Equal(200, plan.FinalWidthMm, 6);
        Assert.Equal(250, plan.FinalHeightMm, 6);
    }

    // ---- the routing contract's edges: 0.5 mm per side, 1 % proportion difference ----

    [Theory]
    [InlineData(200.5, 250)]     // exactly 0.5 mm wider
    [InlineData(199.5, 250)]     // exactly 0.5 mm narrower
    [InlineData(200, 250.5)]
    [InlineData(200, 249.5)]
    [InlineData(200.5, 249.5)]   // both sides at the edge
    [InlineData(200.49, 250.49)] // just inside
    public void Plan_AtMostHalfAMillimetrePerSide_RightSize(double w, double h)
    {
        var plan = PageSizing.Plan(Page(w, h), Order(), 1);

        Assert.False(plan.Corrected);
        Assert.Null(plan.Failure);
        Assert.Null(plan.Change);
        Assert.Equal((1, 1, 0, 0), (plan.Sx, plan.Sy, plan.Tx, plan.Ty));
    }

    [Theory]
    [InlineData(200.51, 250)] // just outside: scaled to the order
    [InlineData(200, 249.49)]
    [InlineData(199.49, 249.4)]
    public void Plan_JustOverHalfAMillimetre_Scaled(double w, double h)
    {
        var plan = PageSizing.Plan(Page(w, h), Order(), 1);

        Assert.True(plan.Corrected);
        Assert.Null(plan.Failure);
        Assert.Equal(200, plan.FinalWidthMm, 9);
        Assert.Equal(250, plan.FinalHeightMm, 9);
    }

    [Theory]
    [InlineData(202, 250)]    // proportions exactly 1 % wider
    [InlineData(198, 250)]    // exactly 1 % narrower
    [InlineData(201.9, 250)]  // just inside
    [InlineData(200, 247.6)]  // just inside, from the height (0.97 %)
    public void Plan_ProportionsAtMostOnePercentOff_Scaled(double w, double h)
    {
        var plan = PageSizing.Plan(Page(w, h), Order(), 1);

        Assert.Null(plan.Failure);
        Assert.True(plan.Corrected);
    }

    [Theory]
    [InlineData(202.1, 250)] // just outside (1.05 %)
    [InlineData(197.9, 250)]
    [InlineData(200, 247.5)] // 1.0101 % from the height
    public void Plan_ProportionsOverOnePercentOff_Fails(double w, double h)
    {
        var plan = PageSizing.Plan(Page(w, h), Order(), 1);

        Assert.NotNull(plan.Failure);
        Assert.EndsWith("proportions differ, not scaled", plan.Failure);
        Assert.False(plan.Corrected);
    }

    [Fact]
    public void Plan_Turned_Fails()
    {
        var plan = PageSizing.Plan(Page(250, 200), Order(), 1);

        Assert.Equal("page 1 is 250.0 × 200.0 mm, ordered 200 × 250 mm: proportions differ, not scaled", plan.Failure);
    }

    [Fact]
    public void Plan_Enlarge_IsNotACorrection()
    {
        var plan = PageSizing.Plan(Page(200, 250), Order(enlarge: 1), 1);

        Assert.Equal(202 / 200.0, plan.Sx, 6);
        Assert.Equal(252 / 250.0, plan.Sy, 6);
        Assert.False(plan.Corrected);
        Assert.Equal(202, plan.FinalWidthMm, 6);
        Assert.Equal(252, plan.FinalHeightMm, 6);
        Assert.Equal(1, plan.OrderSx, 6);
        Assert.Equal(1, plan.OrderSy, 6);
    }

    [Fact]
    public void Plan_Enlarge_IsCentred()
    {
        var page = Page(200, 250);
        var plan = PageSizing.Plan(page, Order(enlarge: 1), 1);

        Assert.Equal(page.Measured.X1 / 2 * (1 - plan.Sx), plan.Tx, 6);
        Assert.Equal(page.Measured.Y1 / 2 * (1 - plan.Sy), plan.Ty, 6);
    }

    [Fact]
    public void Plan_WrongSizeAndEnlarge()
    {
        var plan = PageSizing.Plan(Page(199, 248.1), Order(enlarge: 1), 1);

        Assert.Equal(202 / 199.0, plan.Sx, 6);
        Assert.True(plan.Corrected);
        Assert.Equal(202, plan.FinalWidthMm, 6);
        Assert.Equal(252, plan.FinalHeightMm, 6);
    }

    [Fact]
    public void Plan_Rotate90_UsesDisplayedSize()
    {
        var plain = PageSizing.Plan(Page(250, 200, rotate: 90), Order(), 1);
        Assert.Null(plain.Failure);
        Assert.False(plain.Corrected);

        var plan = PageSizing.Plan(Page(250, 200, rotate: 90), Order(enlarge: 1), 1);
        Assert.Equal(252 / 250.0, plan.Sx, 6);
        Assert.Equal(202 / 200.0, plan.Sy, 6);
    }

    [Fact]
    public void Plan_UserUnit_Multiplies()
    {
        var plan = PageSizing.Plan(Page(100, 125, userUnit: 2), Order(), 1);

        Assert.Null(plan.Failure);
        Assert.False(plan.Corrected);
    }

    [Fact]
    public void Mm_FormatsWithInvariantCulture()
    {
        Assert.Equal("200 × 250.5 mm", PageSizing.Mm(200, 250.5));
    }
}
