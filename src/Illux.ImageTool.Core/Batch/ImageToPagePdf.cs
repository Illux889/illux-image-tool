using Illux.ImageTool.Imaging;
using Illux.ImageTool.Options;
using Illux.ImageTool.Pdf;

namespace Illux.ImageTool.Batch;

/// <summary>
/// An image file with an ordered page size (<see cref="ProcessingOptions.Page"/>, design spec 6.2 step 1 and 6.3) becomes
/// a one-page PDF of the ordered size (plus the enlargement):
/// <list type="number">
/// <item>Its size as displayed (pixels ÷ ppi, turned for EXIF orientation 5-8) is checked against the order like a PDF
/// page (<see cref="PageSizing.Plan"/>); wrong proportions fail the file (<c>the image is … : proportions differ</c>).</item>
/// <item>The image work (<see cref="ImagePipeline"/>) runs on a work copy in the input's own format, judged at the
/// ordered size before the enlargement; an image it does not change stays byte for byte the input.</item>
/// <item>The work copy is written as a page of the final size (<see cref="PdfImageWriter.WriteAtSize"/>: a JPEG copied as
/// it is, other formats lossless, the colour profile unchanged or the file fails).</item>
/// </list>
/// Converting to PDF and the requested enlargement do not count as changes; scaling to the order does.
/// </summary>
public static class ImageToPagePdf
{
    private const double AssumedPpi = 72;
    private const double MmPerInch = 25.4;

    /// <summary>
    /// Writes exactly one PDF at <paramref name="pdfPath"/>, or none when the result is an Error or an exception is
    /// thrown (<see cref="UnsupportedImageException"/>, <see cref="ImageTooLargeException"/>, a format the PDF writer
    /// refuses, …). The work image goes in <paramref name="workFolder"/> and is removed again.
    /// <see cref="PipelineResult.FinalSize"/> is the page's final size.
    /// </summary>
    public static async Task<PipelineResult> RunAsync(string inputPath, string workFolder, string pdfPath, ProcessingOptions options,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(inputPath);
        ArgumentException.ThrowIfNullOrEmpty(workFolder);
        ArgumentException.ThrowIfNullOrEmpty(pdfPath);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Page is not { } order) throw new ArgumentException("An ordered page size is needed.", nameof(options));
        // Named after the input but never like the PDF, so the work image cannot take the PDF's place.
        var workImage = Path.Combine(workFolder, Path.GetFileNameWithoutExtension(inputPath) + ".image" + Path.GetExtension(inputPath));
        if (SamePath(pdfPath, inputPath) || SamePath(pdfPath, workImage))
            throw new ArgumentException("The PDF path must differ from the input and the work image.", nameof(pdfPath));
        ct.ThrowIfCancellationRequested();

        MagickSetup.Configure();
        var source = SourceImage.Inspect(inputPath);
        var messages = new List<string>();
        var warning = false;
        var own = source.Resolution;
        if (own is null)
        {
            // The page size needs a resolution, so missingppi=skip assumes 72 ppi here too.
            if (options.MissingPpi == MissingPpiPolicy.Error) return Failed(pdfPath, "no resolution stored (missingppi=error)");
            messages.Add("no resolution stored, assumed 72 ppi");
            warning = true;
            own = new Resolution(AssumedPpi, AssumedPpi);
        }

        // The shape that prints is the displayed one: EXIF orientation 5-8 swaps the stored width and height.
        var turned = PdfImageWriter.Orientation(inputPath) >= 5;
        var storedWidthMm = source.Width / own.X * MmPerInch;
        var storedHeightMm = source.Height / own.Y * MmPerInch;
        var (widthMm, heightMm) = turned ? (storedHeightMm, storedWidthMm) : (storedWidthMm, storedHeightMm);
        var displayed = new PageBox(0, 0, widthMm / PageSizing.MmPerPoint, heightMm / PageSizing.MmPerPoint);
        var plan = PageSizing.Plan(new PageGeometry(displayed, 0, 1), order, 1);
        if (plan.Failure is { } failure) return Failed(pdfPath, TheImage(failure));
        if (plan.Change is { } change) messages.Insert(0, TheImage(change));

        // The ppi is judged at the ordered size (before the enlargement), along the stored axes.
        var drawn = own;
        if (plan.Corrected)
        {
            var (orderedStoredWidthMm, orderedStoredHeightMm) = turned ? (order.HeightMm, order.WidthMm) : (order.WidthMm, order.HeightMm);
            drawn = new Resolution(source.Width / (orderedStoredWidthMm / MmPerInch), source.Height / (orderedStoredHeightMm / MmPerInch));
        }

        try
        {
            var result = await ImagePipeline.RunAsync(inputPath, workImage, options, drawn, ct).ConfigureAwait(false);
            if (result.Status == Status.Error) return Failed(pdfPath, [.. messages, .. result.Messages]);

            ct.ThrowIfCancellationRequested();
            await Task.Run(() => PdfImageWriter.WriteAtSize(workImage, plan.FinalWidthMm, plan.FinalHeightMm, pdfPath), ct)
                .ConfigureAwait(false);

            // A page scaled to the order is a change, so the image pipeline's "no change needed" would contradict it.
            messages.AddRange(plan.Corrected ? result.Messages.Where(m => m != "no change needed") : result.Messages);
            messages.Add("PDF 1.6 written");
            warning |= result.Status == Status.Warning;
            return new PipelineResult(warning ? Status.Warning : Status.Ok, messages, pdfPath, result.FinalResolution,
                result.Changed || plan.Corrected, PageSizing.Mm(plan.FinalWidthMm, plan.FinalHeightMm));
        }
        finally
        {
            TryDelete(workImage);
        }
    }

    /// <summary><see cref="PageSizing"/>'s messages name <c>page 1</c>; for an image file they name <c>the image</c>.</summary>
    private static string TheImage(string message) =>
        message.StartsWith("page 1", StringComparison.Ordinal) ? "the image" + message["page 1".Length..] : message;

    private static PipelineResult Failed(string pdfPath, params IReadOnlyList<string> messages) =>
        new(Status.Error, messages, pdfPath, new Resolution(0, 0), false);

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
