namespace Illux.ImageTool.Options;

/// <summary>The ordered page size from the AE ticket (<c>width</c>, <c>height</c>, <c>enlarge</c>), all in millimetres.</summary>
/// <param name="EnlargeMm">Extra size per side; 0 when the ticket gives no <c>enlarge</c>.</param>
public sealed record PageSize(double WidthMm, double HeightMm, double EnlargeMm);
