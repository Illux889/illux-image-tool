using Illux.ImageTool.Options;

namespace Illux.ImageTool.Tests;

public sealed class PageSizingTests
{
    private const double PtPerMm = 72 / 25.4;

    private static PageGeometry Page(double wMm, double hMm, int rotate = 0, double userUnit = 1) =>
        new(new PageBox(0, 0, wMm * PtPerMm, hMm * PtPerMm), rotate, userUnit);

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

    // ---- the wallpaper cut ----

    private const double Precision = 1e-6; // pt

    private static double Pt(double mm) => mm / PageSizing.MmPerPoint;

    /// <summary>The user's artwork: a 12591.5 × 6525.35 pt MediaBox, displayed 4442.0014 × 2301.9985 mm (exactly).</summary>
    private const double UserW = 12591.5 * PageSizing.MmPerPoint;
    private const double UserH = 6525.35 * PageSizing.MmPerPoint;

    private static PageSize CutOrder(double w, double h, double enlarge, double fullW, double fullH, double left, double top) =>
        new(w, h, enlarge, new WallpaperCut(fullW, fullH, left, top));

    private static void AssertBox(PageBox? box, double x0, double y0, double x1, double y1)
    {
        Assert.NotNull(box);
        Assert.Equal(x0, box.X0, Precision);
        Assert.Equal(y0, box.Y0, Precision);
        Assert.Equal(x1, box.X1, Precision);
        Assert.Equal(y1, box.Y1, Precision);
    }

    /// <summary>The plan's transform takes the artwork point (page space, pt) to the page point.</summary>
    private static void AssertMaps(PageScalePlan p, double artworkX, double artworkY, double pageX, double pageY)
    {
        Assert.Equal(pageX, p.Sx * artworkX + p.Tx, Precision);
        Assert.Equal(pageY, p.Sy * artworkY + p.Ty, Precision);
    }

    /// <summary>
    /// The page-space point <paramref name="left"/> pt from the displayed left edge and <paramref name="top"/> pt from
    /// the displayed top edge of <paramref name="box"/> shown with /Rotate <paramref name="rotate"/>.
    /// </summary>
    private static (double X, double Y) Displayed(PageBox box, int rotate, double left, double top) => rotate switch
    {
        0 => (box.X0 + left, box.Y1 - top),   // left = x0, top = y1
        90 => (box.X0 + top, box.Y0 + left),  // left = y0, top = x0
        180 => (box.X1 - left, box.Y0 + top), // left = x1, top = y0
        270 => (box.X1 - top, box.Y1 - left), // left = y1, top = x1
        _ => throw new ArgumentOutOfRangeException(nameof(rotate)),
    };

    [Fact]
    public void PlanCut_Order356244()   // the user's case: artwork 4442.0 × 2302.0 mm
    {
        var page = new PageGeometry(new PageBox(0, 0, 12591.5, 6525.35), 0, 1);
        var order = new PageSize(3000, 1554, 1, new WallpaperCut(3300, 1710.5, 173.5, 83));
        var p = PageSizing.PlanCut(page, order, 1);
        Assert.Null(p.Failure);
        Assert.True(p.Corrected);
        Assert.Equal((3002, 1556), (p.FinalWidthMm, p.FinalHeightMm));
        AssertBox(p.FinalBox, 0, 0, Pt(3002), Pt(1556));
        // The artwork point 173.5 mm from its left and 83 mm from its top (on the stretched artwork) is the page's top-left.
        AssertMaps(p, artworkX: Pt(173.5 / 3300 * UserW), artworkY: Pt(UserH - 83 / 1710.5 * UserH), pageX: 0, pageY: Pt(1556));
        Assert.Equal("page 1: 4442.0 × 2302.0 mm → 3300 × 1710.5 mm, cut 173.5 mm left and 83 mm top to 3000 × 1554 mm", p.Change);
    }

    [Fact]
    public void PlanCut_CutZero_NoEnlarge_KeptAreaIsTopLeft()
    {
        // 100 × 50 artwork stretched to 110 × 55: the page shows stretched x 0..100 and y 0..50 from the top.
        var p = PageSizing.PlanCut(Page(100, 50), CutOrder(100, 50, 0, 110, 55, 0, 0), 1);

        Assert.Null(p.Failure);
        Assert.Equal((100, 50), (p.FinalWidthMm, p.FinalHeightMm));
        AssertBox(p.FinalBox, 0, 0, Pt(100), Pt(50));
        AssertMaps(p, artworkX: 0, artworkY: Pt(50), pageX: 0, pageY: Pt(50));
        AssertMaps(p, artworkX: Pt(100 / 1.1), artworkY: Pt(50 - 50 / 1.1), pageX: Pt(100), pageY: 0);
    }

    [Fact]
    public void PlanCut_OverByRounding_MovedIn()
    {
        // Full 110, cut left 10.3, width 100: 0.3 mm over, so the left edge shows stretched x = 10.0 (and the right 110).
        var p = PageSizing.PlanCut(Page(100, 50), CutOrder(100, 50, 0, 110, 55, 10.3, 0), 1);

        Assert.Null(p.Failure);
        AssertMaps(p, artworkX: Pt(10 / 1.1), artworkY: Pt(50), pageX: 0, pageY: Pt(50));
        AssertMaps(p, artworkX: Pt(100), artworkY: Pt(50 - 50 / 1.1), pageX: Pt(100), pageY: 0);
        Assert.Equal("page 1: 100.0 × 50.0 mm → 110 × 55 mm, cut 10.3 mm left and 0 mm top to 100 × 50 mm", p.Change);
    }

    [Fact]
    public void PlanCut_OverByRoundingAtTop_MovedIn()
    {
        // Full height 55, cut top 5.4, height 50: 0.4 mm over, so the top edge shows stretched y = 5.0.
        var p = PageSizing.PlanCut(Page(100, 50), CutOrder(100, 50, 0, 110, 55, 0, 5.4), 1);

        Assert.Null(p.Failure);
        AssertMaps(p, artworkX: 0, artworkY: Pt(50 - 5 / 1.1), pageX: 0, pageY: Pt(50));
        AssertMaps(p, artworkX: Pt(100 / 1.1), artworkY: 0, pageX: Pt(100), pageY: 0);
    }

    [Fact]
    public void PlanCut_WidthOverByRounding_CutZero_TrimmedNotBlank()
    {
        // Full 100, cut left 0, width 100.4: the page runs from stretched x 0 to the artwork's edge at x 100,
        // stretched to the full 100.4 + 2 × 1 mm.
        var p = PageSizing.PlanCut(Page(100, 50), CutOrder(100.4, 50, 1, 100, 50, 0, 0), 1);

        Assert.Null(p.Failure);
        Assert.Equal(102.4, p.FinalWidthMm, 9);
        Assert.Equal(52, p.FinalHeightMm, 9);
        AssertBox(p.FinalBox, 0, 0, Pt(102.4), Pt(52));
        AssertMaps(p, artworkX: 0, artworkY: Pt(50), pageX: 0, pageY: Pt(52));
        AssertMaps(p, artworkX: Pt(100), artworkY: 0, pageX: Pt(102.4), pageY: 0);
    }

    [Fact]
    public void PlanCut_OverBy2mm_Fails()
    {
        var p = PageSizing.PlanCut(Page(100, 50), CutOrder(100, 50, 0, 110, 55, 12, 0), 1);

        Assert.Equal("page 1: cut does not fit: cut left 12 mm + width 100 mm is more than the width before cutting 110 mm", p.Failure);
        Assert.False(p.Corrected);
        Assert.Null(p.FinalBox);
    }

    [Fact]
    public void PlanCut_OverBy2mmAtTop_Fails()
    {
        var p = PageSizing.PlanCut(Page(100, 50), CutOrder(100, 50, 0, 110, 55, 0, 7), 1);

        Assert.Equal("page 1: cut does not fit: cut top 7 mm + height 50 mm is more than the height before cutting 55 mm", p.Failure);
    }

    [Fact]
    public void PlanCut_OverByExactlyHalfAMillimetre_Fits()
    {
        var p = PageSizing.PlanCut(Page(100, 50), CutOrder(100, 50, 0, 110, 55, 10.5, 5.5), 1);

        Assert.Null(p.Failure);
    }

    [Fact]
    public void PlanCut_WrongProportions_Fails()
    {
        var p = PageSizing.PlanCut(Page(100, 50), CutOrder(50, 50, 0, 100, 100, 0, 0), 1);

        Assert.Equal("page 1 is 100.0 × 50.0 mm, before cutting 100 × 100 mm: proportions differ, not scaled", p.Failure);
        Assert.False(p.Corrected);
        Assert.Null(p.Change);
        Assert.Null(p.FinalBox);
    }

    [Fact]
    public void PlanCut_AlreadyFullSize_StillCorrected()
    {
        var p = PageSizing.PlanCut(Page(110, 55), CutOrder(100, 50, 0, 110, 55, 5, 5), 1);

        Assert.Null(p.Failure);
        Assert.True(p.Corrected);
        Assert.NotNull(p.Change);
        Assert.Equal(1, p.OrderSx, 9);
        Assert.Equal(1, p.OrderSy, 9);
        AssertMaps(p, artworkX: Pt(5), artworkY: Pt(50), pageX: 0, pageY: Pt(50));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void PlanCut_Rotated_CutFromDisplayedTopLeft(int rotate)
    {
        // Displayed 100 × 50 mm artwork (the MediaBox is 50 × 100 in page space for 90/270), stretched to 110 × 55,
        // cut 5 mm from the displayed left and 2 mm from the displayed top to 100 × 50, enlarged by 1 mm.
        var swap = rotate is 90 or 270;
        var page = swap ? Page(50, 100, rotate) : Page(100, 50, rotate);
        var p = PageSizing.PlanCut(page, CutOrder(100, 50, 1, 110, 55, 5, 2), 1);

        Assert.Null(p.Failure);
        Assert.Equal((102, 52), (p.FinalWidthMm, p.FinalHeightMm));
        if (swap)
            AssertBox(p.FinalBox, 0, 0, Pt(52), Pt(102));
        else
            AssertBox(p.FinalBox, 0, 0, Pt(102), Pt(52));

        // The kept area's displayed top-left goes to the final page's displayed top-left ...
        var (ax, ay) = Displayed(page.Measured, rotate, Pt(5 / 1.1), Pt(2 / 1.1));
        var (px, py) = Displayed(p.FinalBox!, rotate, 0, 0);
        AssertMaps(p, ax, ay, px, py);

        // ... and its displayed bottom-right to the final page's displayed bottom-right.
        (ax, ay) = Displayed(page.Measured, rotate, Pt(105 / 1.1), Pt(52 / 1.1));
        (px, py) = Displayed(p.FinalBox!, rotate, Pt(102), Pt(52));
        AssertMaps(p, ax, ay, px, py);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void PlanCut_OrderFactors_AreTheStretch(int rotate)
    {
        var swap = rotate is 90 or 270;
        var box = swap ? new PageBox(0, 0, 6525.35, 12591.5) : new PageBox(0, 0, 12591.5, 6525.35);
        var p = PageSizing.PlanCut(new PageGeometry(box, rotate, 1),
            new PageSize(3000, 1554, 1, new WallpaperCut(3300, 1710.5, 173.5, 83)), 1);

        var fx = 3300 / 4442.0014;
        var fy = 1710.5 / 2301.9985;
        Assert.Equal(swap ? fy : fx, p.OrderSx, 6);
        Assert.Equal(swap ? fx : fy, p.OrderSy, 6);
    }

    [Fact]
    public void PlanCut_UserUnit_Multiplies()
    {
        // A 50 × 25 pt-unit box with /UserUnit 2 is a 100 × 50 mm artwork; the final box is in page units.
        var p = PageSizing.PlanCut(new PageGeometry(new PageBox(0, 0, Pt(50), Pt(25)), 0, 2),
            CutOrder(100, 50, 0, 110, 55, 0, 0), 1);

        Assert.Null(p.Failure);
        AssertBox(p.FinalBox, 0, 0, Pt(50), Pt(25));
        AssertMaps(p, artworkX: 0, artworkY: Pt(25), pageX: 0, pageY: Pt(25));
        AssertMaps(p, artworkX: Pt(50 / 1.1), artworkY: Pt(25 - 25 / 1.1), pageX: Pt(50), pageY: 0);
    }

    [Fact]
    public void Plan_WithoutCut_SameAsBefore()
    {
        var right = PageSizing.Plan(Page(200, 250), Order(), 1);
        Assert.Null(right.FinalBox);
        Assert.Equal((1, 1, 0, 0), (right.Sx, right.Sy, right.Tx, right.Ty));

        var wrong = PageSizing.Plan(Page(199, 248.1), Order(enlarge: 1), 1);
        Assert.Null(wrong.FinalBox);
        Assert.Equal(202 / 199.0, wrong.Sx, 6);
        Assert.True(wrong.Corrected);
        Assert.Equal(202, wrong.FinalWidthMm, 6);
        Assert.Equal(252, wrong.FinalHeightMm, 6);

        var turned = PageSizing.Plan(Page(250, 200, rotate: 90), Order(enlarge: 1), 1);
        Assert.Null(turned.FinalBox);
        Assert.Equal(252 / 250.0, turned.Sx, 6);
        Assert.Equal(202 / 200.0, turned.Sy, 6);
    }
}
