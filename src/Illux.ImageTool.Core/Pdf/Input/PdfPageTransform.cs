namespace Illux.ImageTool.Pdf.Input;

/// <summary>
/// How <see cref="PdfRewriter"/> scales one page, in the page's own (unrotated) space: a point (x, y) of the page
/// becomes (<paramref name="Sx"/>·x + <paramref name="Tx"/>, <paramref name="Sy"/>·y + <paramref name="Ty"/>). As
/// <see cref="Options.PageSizing.Plan"/> gives it.
/// </summary>
public sealed record PdfPageTransform(double Sx, double Sy, double Tx, double Ty);
