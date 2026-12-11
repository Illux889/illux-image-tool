namespace Illux.ImageTool.Cli;

/// <summary>The text printed by <c>--help</c>; the settings window shows the same text (it uses this constant directly).</summary>
public static class CliHelp
{
    public const string Text = """
        Illux Image Tool - converts images to 8 bit, resamples them to the ppi of the resolution rules, makes JPEGs
        baseline and can wrap them in a PDF.

        PDF files are accepted too: every image in the PDF gets the same treatment, at the size it is drawn on the
        page, and the PDF keeps its pages and page sizes. A PDF in always gives one PDF out, with the same name,
        whatever output= says. Encrypted and signed PDFs and Illustrator files are not supported.

        Usage:
          IlluxImageTool.exe ae "<input files>" "<output folder>" [parameters]
              For Automation Engine. The input files are one string separated by ";".
          IlluxImageTool.exe run <file-or-folder> --out <output folder> [parameters]
              Manual run. A folder means the files directly in it (not sub folders).
          IlluxImageTool.exe --version
          IlluxImageTool.exe --help

        Exit code: 0 = OK, 1 = Warning, 2 = Error.

        Parameters (not case sensitive):
          8bit                 Reduce to 8 bits per channel if the image is deeper.
          resample             Resample (up or down) to the target ppi of the first matching resolution rule
                               when the ppi is outside that rule's range. upsample means the same.
          baseline             Rewrite progressive JPEGs as baseline JPEGs.
          output=same          Write the same format as the input (default).
          output=pdf           Write a PDF 1.6 with the image on one page instead.
          output=both          Write both the image and the PDF.
                               For a PDF input, output= has no effect: it always gives one PDF.
          missingppi=72        Image has no resolution stored: assume 72 ppi and give a warning (default).
          missingppi=skip      Image has no resolution stored: do not resample it and give a warning.
          missingppi=error     Image has no resolution stored: treat it as an error.
          quality=N            JPEG quality (1-100) when a JPEG has to be re-encoded. Default 95.
          filter=bicubic       Resampling method, up and down (default; Photoshop's plain Bicubic).
          filter=lanczos       Sharper resampling method.
          filter=mitchell      Softer resampling method.
          width=MM             Ordered width in mm, for example 200 or 200.5 (use a point in AE tickets).
          height=MM            Ordered height in mm. width and height come together.
                               With them every page is checked against the order (0.5 mm tolerance) and
                               scaled to it if the proportions differ by at most 1 %, otherwise the file
                               fails. Pages are never rotated. The output is always a PDF; images become
                               a one-page PDF of the ordered size with their colour profile unchanged.
          enlarge=MM           Make the page this much bigger on every side (at most 10), for example 1
                               turns 200 x 250 mm into 202 x 252 mm. Needs width and height. enlarge=0, or
                               no enlarge at all, means no enlargement.
          fullwidth=MM         Wallpaper cut: width of the artwork before cutting.
          fullheight=MM        Wallpaper cut: height of the artwork before cutting.
          cutleft=MM           Wallpaper cut: how much is cut off on the left (0 is allowed).
          cuttop=MM            Wallpaper cut: how much is cut off at the top (0 is allowed).
                               The four come together and need width and height (the part that is kept).
                               The whole page is the artwork: it is scaled to fullwidth x fullheight, cut,
                               and enlarged. The file is FIXED, or FAILED when it does not fit.
          unit=mm|cm           Unit of width, height, fullwidth, fullheight, cutleft and cuttop. Default mm.
                               enlarge is always in mm.
          result               Write <input name>.result.xml per file with the status READY, FIXED or FAILED.
                               width, height and the wallpaper cut switch it on too. Without any of them nothing changes.
                               With it, a PDF without images is not a warning, so it can be READY.

        8bit, resample and baseline are the operations. If none of them is given, all three run.
        As soon as one is given, only the named ones run. The other parameters never switch an
        operation on or off. An unknown parameter is an error.

        Resolution rules (Illux Image Tool Settings; checked top to bottom, the first that fits is used):
        the print size in cm is pixels / ppi x 2.54. For an image in a PDF it is the size the image is drawn at,
        and its ppi is pixels / drawn size. Defaults:
          Small   fits within 40 x 30 cm   target 300 ppi, left alone at 250-350 ppi
          Large   all other images         target 200 ppi, left alone at 150-250 ppi
        The ppi cannot be set in a parameter: resample=N is an error.
        """;
}
