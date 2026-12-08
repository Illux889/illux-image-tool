using Illux.ImageTool.Imaging;
using Illux.ImageTool.Options;

namespace Illux.ImageTool.Pdf.Input;

/// <summary>
/// The size step of a PDF with an ordered page size (design spec 6.3): every page is planned with
/// <see cref="PageSizing.Plan"/>; <see cref="Check"/> fails the file for any page with the wrong proportions, or that
/// needs scaling while its drawing cannot be wrapped safely (an unbalanced <c>Q</c>, see
/// <see cref="PdfScan.UnbalancedRestorePages"/>).
/// </summary>
internal sealed class PdfPageScaling
{
    private const string SeveralSizes = "several sizes";

    private readonly IReadOnlyList<(PdfPageInfo Page, PageScalePlan Plan)> _pages;

    private PdfPageScaling(IReadOnlyList<(PdfPageInfo, PageScalePlan)> pages) => _pages = pages;

    /// <summary>Reads the pages of <paramref name="path"/> and plans each for <paramref name="order"/>.</summary>
    public static PdfPageScaling Plan(string path, PageSize order) =>
        new(PdfPages.Read(path).Select(p => (p, PageSizing.Plan(p.Geometry, order, p.Number))).ToList());

    /// <summary>Per page number, the factors to the ordered size only: the ppi is judged there (spec 6.2).</summary>
    public IReadOnlyDictionary<int, (double Sx, double Sy)> OrderFactors =>
        _pages.ToDictionary(p => p.Page.Number, p => (p.Plan.OrderSx, p.Plan.OrderSy));

    /// <summary>The page transforms for <see cref="PdfRewriter"/>: only the pages whose transform is not identity.</summary>
    public IReadOnlyDictionary<PdfObjectId, PdfPageTransform> Transforms =>
        _pages.Where(p => !IsIdentity(p.Plan))
            .ToDictionary(p => p.Page.Object, p => new PdfPageTransform(p.Plan.Sx, p.Plan.Sy, p.Plan.Tx, p.Plan.Ty));

    /// <summary>A page was scaled to the order (the requested enlargement alone does not count).</summary>
    public bool Corrected => _pages.Any(p => p.Plan.Corrected);

    /// <summary>The pages' change messages, in page order.</summary>
    public IEnumerable<string> Changes => _pages.Select(p => p.Plan.Change).OfType<string>();

    /// <summary>Page 1's final size, or <c>several sizes</c> when any page's differs from it as written.</summary>
    public string? FinalSize
    {
        get
        {
            var sizes = _pages.Select(p => PageSizing.Mm(p.Plan.FinalWidthMm, p.Plan.FinalHeightMm)).Distinct().ToList();
            return sizes.Count switch { 0 => null, 1 => sizes[0], _ => SeveralSizes };
        }
    }

    /// <summary>
    /// Throws <see cref="UnsupportedImageException"/> with every failing page's reason (in page order, joined by
    /// <c>; </c>): wrong proportions, or a page that needs scaling and has an unbalanced <c>Q</c> in its own content.
    /// </summary>
    public void Check(PdfScan scan)
    {
        var failures = new List<string>();
        foreach (var (page, plan) in _pages)
        {
            if (plan.Failure is { } failure) failures.Add(failure);
            else if (!IsIdentity(plan) && scan.UnbalancedRestorePages.Contains(page.Number))
                failures.Add($"page {page.Number}: its drawing cannot be scaled safely");
        }
        if (failures.Count > 0) throw new UnsupportedImageException(string.Join("; ", failures));
    }

    /// <summary>The planner gives exactly 1 and 0 for a page within the tolerance without enlargement.</summary>
    private static bool IsIdentity(PageScalePlan plan) => plan is { Sx: 1, Sy: 1, Tx: 0, Ty: 0 };
}
