using System.Globalization;

namespace Illux.ImageTool.Options;

/// <summary>A page box in page space (points), normalised so X0 &lt; X1 and Y0 &lt; Y1.</summary>
public sealed record PageBox(double X0, double Y0, double X1, double Y1);

/// <summary>The measured box of a page, its /Rotate (0/90/180/270) and /UserUnit.</summary>
public sealed record PageGeometry(PageBox Measured, int Rotate, double UserUnit);

/// <summary>
/// What to do with one page. Sx..Ty is the full page-space transform (order plus enlargement);
/// OrderSx/OrderSy are the page-space factors to the ordered size only (1 when within tolerance).
/// Failure non-null means the page fails.
/// </summary>
public sealed record PageScalePlan(
    double Sx, double Sy, double Tx, double Ty,
    double OrderSx, double OrderSy,
    bool Corrected, string? Change, string? Failure,
    double FinalWidthMm, double FinalHeightMm);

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

    public static string Mm(double widthMm, double heightMm) =>
        string.Create(CultureInfo.InvariantCulture, $"{widthMm:0.#} × {heightMm:0.#} mm");
}
