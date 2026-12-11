using Illux.ImageTool.Options;

namespace Illux.ImageTool.Pdf.Input;

/// <summary>
/// How <see cref="PdfRewriter"/> scales one page, in the page's own (unrotated) space: a point (x, y) of the page
/// becomes (<paramref name="Sx"/>·x + <paramref name="Tx"/>, <paramref name="Sy"/>·y + <paramref name="Ty"/>). As
/// <see cref="PageSizing.Plan"/> gives it. With <paramref name="Box"/> (a wallpaper cut, <see cref="PageSizing.PlanCut"/>),
/// the page's MediaBox, CropBox, TrimBox and BleedBox all become that box, in page space, and its ArtBox is removed;
/// without it, its boxes are transformed with the drawing.
/// </summary>
public sealed record PdfPageTransform(double Sx, double Sy, double Tx, double Ty, PageBox? Box = null);
