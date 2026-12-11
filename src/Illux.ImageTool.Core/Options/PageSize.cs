namespace Illux.ImageTool.Options;

/// <summary>The ordered page size from the AE ticket (<c>width</c>, <c>height</c>, <c>enlarge</c>), all in millimetres.</summary>
/// <param name="EnlargeMm">Extra size per side; 0 when the ticket gives no <c>enlarge</c>.</param>
/// <param name="Cut">The wallpaper cut (<c>fullwidth</c>, <c>fullheight</c>, <c>cutleft</c>, <c>cuttop</c>); null without one.</param>
public sealed record PageSize(double WidthMm, double HeightMm, double EnlargeMm, WallpaperCut? Cut = null);

/// <summary>The full artwork size and the offset of the ordered page inside it, all in millimetres.</summary>
public sealed record WallpaperCut(double FullWidthMm, double FullHeightMm, double CutLeftMm, double CutTopMm);
