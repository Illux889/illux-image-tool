using System.Globalization;

namespace Illux.ImageTool.Options;

/// <summary>A page box in page space (points), normalised so X0 &lt; X1 and Y0 &lt; Y1.</summary>
public sealed record PageBox(double X0, double Y0, double X1, double Y1);

/// <summary>The measured box of a page, its /Rotate (0/90/180/270) and /UserUnit.</summary>
public sealed record PageGeometry(PageBox Measured, int Rotate, double UserUnit);

/// <summary>
/// What to do with one page. Sx..Ty is the full page-space transform (order plus enlargement);
/// OrderSx/OrderSy are the page-space factors to the ordered size only (1 when within tolerance).
/// Failure non-null means the page fails. FinalBox is the final page box in page space for a wallpaper cut
/// (<see cref="PageSizing.PlanCut"/>); null for <see cref="PageSizing.Plan"/>, which keeps the page where it is.
/// </summary>
public sealed record PageScalePlan(
    double Sx, double Sy, double Tx, double Ty,
    double OrderSx, double OrderSy,
    bool Corrected, string? Change, string? Failure,
    double FinalWidthMm, double FinalHeightMm,
    PageBox? FinalBox = null);

public static class PageSizing
{
    public const double ToleranceMm = 0.5;
    public const double ProportionTolerance = 0.01;
    public const double MmPerPoint = 25.4 / 72;

    /// <summary>
    /// Floating-point slack for the two limits, so a page exactly at 0.5 mm or 1 % counts as within them ("at most"):
    /// 202 × 250 mm for 200 × 250 computes as 1.0100000000000002 times the ordered proportions.
    /// </summary>
    private const double Slack = 1e-9;

    public static PageScalePlan Plan(PageGeometry page, PageSize order, int pageNumber)
    {
        var box = page.Measured;
        var swap = page.Rotate is 90 or 270;
        var boxW = (box.X1 - box.X0) * page.UserUnit * MmPerPoint;
        var boxH = (box.Y1 - box.Y0) * page.UserUnit * MmPerPoint;
        var w = swap ? boxH : boxW;
        var h = swap ? boxW : boxH;

        var withinTolerance = Math.Abs(w - order.WidthMm) <= ToleranceMm + Slack
                              && Math.Abs(h - order.HeightMm) <= ToleranceMm + Slack;

        if (!withinTolerance
            && Math.Abs((w / h) / (order.WidthMm / order.HeightMm) - 1) > ProportionTolerance + Slack)
        {
            var failure = string.Create(CultureInfo.InvariantCulture,
                $"page {pageNumber} is {w:0.0} × {h:0.0} mm, ordered {Mm(order.WidthMm, order.HeightMm)}: proportions differ, not scaled");
            return new PageScalePlan(1, 1, 0, 0, 1, 1, false, null, failure, w, h);
        }

        // Displayed factors: order only, and order plus enlargement on both sides.
        var orderFx = withinTolerance ? 1 : order.WidthMm / w;
        var orderFy = withinTolerance ? 1 : order.HeightMm / h;
        var enlarged = order.EnlargeMm > 0;
        var finalW = withinTolerance && !enlarged ? w : order.WidthMm + 2 * order.EnlargeMm;
        var finalH = withinTolerance && !enlarged ? h : order.HeightMm + 2 * order.EnlargeMm;
        var fx = finalW / w;
        var fy = finalH / h;

        // Displayed axes map to page space swapped for a page turned by 90 or 270 degrees.
        var sx = swap ? fy : fx;
        var sy = swap ? fx : fy;
        var orderSx = swap ? orderFy : orderFx;
        var orderSy = swap ? orderFx : orderFy;

        var cx = (box.X0 + box.X1) / 2;
        var cy = (box.Y0 + box.Y1) / 2;
        var corrected = !withinTolerance;
        var change = corrected
            ? string.Create(CultureInfo.InvariantCulture,
                $"page {pageNumber}: {w:0.0} × {h:0.0} mm → {Mm(order.WidthMm, order.HeightMm)}")
            : null;

        return new PageScalePlan(sx, sy, cx - sx * cx, cy - sy * cy, orderSx, orderSy,
            corrected, change, null, finalW, finalH);
    }

    /// <summary>
    /// The wallpaper cut of one page (<paramref name="order"/>.Cut must be set; the caller measures the MediaBox): the
    /// page is stretched to the size before cutting, the ordered area is cut out at cutleft/cuttop from the displayed
    /// top-left corner, and that area fills the final page of order + 2·enlarge. Up to 0.5 mm over the size before
    /// cutting is moved in, and trimmed at the artwork's edge if still over; more fails, as do proportions more than
    /// 1 % off. OrderSx/OrderSy are the stretch to the size before cutting; FinalBox is <c>0 0 W H</c> in page units.
    /// </summary>
    public static PageScalePlan PlanCut(PageGeometry page, PageSize order, int pageNumber)
    {
        var cut = order.Cut ?? throw new ArgumentException("The order has no wallpaper cut.", nameof(order));
        var box = page.Measured;
        var swap = page.Rotate is 90 or 270;
        var k = page.UserUnit * MmPerPoint;
        var boxW = (box.X1 - box.X0) * k;
        var boxH = (box.Y1 - box.Y0) * k;
        var w = swap ? boxH : boxW;
        var h = swap ? boxW : boxH;

        PageScalePlan Failed(string failure) => new(1, 1, 0, 0, 1, 1, false, null, failure, w, h);

        if (Math.Abs((w / h) / (cut.FullWidthMm / cut.FullHeightMm) - 1) > ProportionTolerance + Slack)
            return Failed(string.Create(CultureInfo.InvariantCulture,
                $"page {pageNumber} is {w:0.0} × {h:0.0} mm, before cutting {Mm(cut.FullWidthMm, cut.FullHeightMm)}: proportions differ, not scaled"));

        // Displayed mm on the stretched artwork, origin at its displayed top-left: the kept area starts at (left, top).
        if (Kept(cut.CutLeftMm, order.WidthMm, cut.FullWidthMm) is not (var left, var keptW))
            return Failed(string.Create(CultureInfo.InvariantCulture,
                $"page {pageNumber}: cut does not fit: cut left {cut.CutLeftMm:0.#} mm + width {order.WidthMm:0.#} mm is more than the width before cutting {cut.FullWidthMm:0.#} mm"));
        if (Kept(cut.CutTopMm, order.HeightMm, cut.FullHeightMm) is not (var top, var keptH))
            return Failed(string.Create(CultureInfo.InvariantCulture,
                $"page {pageNumber}: cut does not fit: cut top {cut.CutTopMm:0.#} mm + height {order.HeightMm:0.#} mm is more than the height before cutting {cut.FullHeightMm:0.#} mm"));

        // Displayed factors: the stretch, and the kept area to the final page (which it fills exactly).
        var fx = cut.FullWidthMm / w;
        var fy = cut.FullHeightMm / h;
        var finalW = order.WidthMm + 2 * order.EnlargeMm;
        var finalH = order.HeightMm + 2 * order.EnlargeMm;
        var ex = finalW / keptW;
        var ey = finalH / keptH;

        // Per /Rotate, whether the displayed left and top edges are the high end of their page axis:
        // 0: left = x0, top = y1; 90: left = y0, top = x0; 180: left = x1, top = y0; 270: left = y1, top = x1.
        var (leftHigh, topHigh) = page.Rotate switch
        {
            90 => (false, false),
            180 => (true, false),
            270 => (true, true),
            _ => (false, true),
        };

        // Along each displayed axis: the page-space point of the kept area's displayed left (top) edge goes to the
        // final page's displayed left (top) edge.
        var (horizontalS, horizontalT) = Axis(swap ? box.Y0 : box.X0, swap ? box.Y1 : box.X1, leftHigh,
            fx, left, ex, finalW / k, k);
        var (verticalS, verticalT) = Axis(swap ? box.X0 : box.Y0, swap ? box.X1 : box.Y1, topHigh,
            fy, top, ey, finalH / k, k);

        var (sx, tx, sy, ty) = swap
            ? (verticalS, verticalT, horizontalS, horizontalT)
            : (horizontalS, horizontalT, verticalS, verticalT);
        var finalBox = swap ? new PageBox(0, 0, finalH / k, finalW / k) : new PageBox(0, 0, finalW / k, finalH / k);

        var change = string.Create(CultureInfo.InvariantCulture,
            $"page {pageNumber}: {w:0.0} × {h:0.0} mm → {Mm(cut.FullWidthMm, cut.FullHeightMm)}, cut {cut.CutLeftMm:0.#} mm left and {cut.CutTopMm:0.#} mm top to {Mm(order.WidthMm, order.HeightMm)}");

        return new PageScalePlan(sx, sy, tx, ty, swap ? fy : fx, swap ? fx : fy,
            true, change, null, finalW, finalH, finalBox);
    }

    /// <summary>
    /// Where the kept area starts along one displayed axis and how long it is (stretched mm), or null when it sticks
    /// out more than <see cref="ToleranceMm"/>. Up to that much over, it is moved in; if the cut is already 0, it is
    /// trimmed at the artwork's edge instead.
    /// </summary>
    private static (double Start, double Length)? Kept(double cutMm, double orderedMm, double fullMm)
    {
        var over = cutMm + orderedMm - fullMm;
        if (over > ToleranceMm + Slack)
            return null;
        var start = over > 0 ? Math.Max(0, cutMm - over) : cutMm;
        return (start, Math.Min(orderedMm, fullMm - start));
    }

    /// <summary>
    /// Scale and offset along one page axis running from <paramref name="low"/> to <paramref name="high"/> (page units):
    /// the displayed start edge (the high end when <paramref name="startHigh"/>) is the edge the cut is measured from.
    /// The point <paramref name="startMm"/> stretched mm inside it goes to the same edge of the final page, which is
    /// <paramref name="finalLength"/> page units long.
    /// </summary>
    private static (double S, double T) Axis(double low, double high, bool startHigh,
        double stretch, double startMm, double enlarge, double finalLength, double k)
    {
        var s = stretch * enlarge;
        var inside = startMm / stretch / k; // page units in the unstretched artwork
        var from = startHigh ? high - inside : low + inside;
        var to = startHigh ? finalLength : 0;
        return (s, to - s * from);
    }

    public static string Mm(double widthMm, double heightMm) =>
        string.Create(CultureInfo.InvariantCulture, $"{widthMm:0.#} × {heightMm:0.#} mm");
}
