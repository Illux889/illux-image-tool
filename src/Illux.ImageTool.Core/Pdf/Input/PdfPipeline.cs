using System.Runtime.InteropServices;
using ImageMagick;
using Illux.ImageTool.Imaging;
using Illux.ImageTool.Jpeg;
using Illux.ImageTool.Options;
using UglyToad.PdfPig;

namespace Illux.ImageTool.Pdf.Input;

/// <summary>
/// Processes the images inside a PDF in place (design spec 5): every image drawn in the PDF goes through the same
/// steps as an image file, with the ppi it is drawn at, and is written back into a PDF that is otherwise unchanged.
/// <list type="number">
/// <item>With an ordered page size (<see cref="ProcessingOptions.Page"/>, design spec 6.3): plan every page
/// (<see cref="PdfPageScaling"/>); a page that cannot be scaled fails the PDF. The page changes are the first messages.</item>
/// <item>Scan (<see cref="PdfImageScanner"/>): the images, their largest drawn size (after scaling to the ordered size)
/// and the inline images.</item>
/// <item>Plan each image with <see cref="ImagePipeline.Plan"/> from its stream dictionary and drawn resolution;
/// nothing is decoded (a JPEG's headers are read for progressive detection).</item>
/// <item>No image needs a change: the PDF is copied byte for byte (<c>no change needed</c>), or rewritten with only the
/// scaled pages.</item>
/// <item>Otherwise, one image at a time: extract it into a temporary folder, run the image pipeline on it with the
/// drawn resolution, encode the result as the new image stream into a data file, and delete the image's other temporary
/// files before the next.</item>
/// <item>Rewrite the PDF with the new streams and the page transforms (<see cref="PdfRewriter"/>), copying their data
/// from the data files; then delete the temporary folder.</item>
/// </list>
/// Memory therefore does not grow with the number of images: the new image data is on disk, not in memory, until the
/// rewrite copies it (a CI step checks a six-page PDF against a one-page one, <c>PdfMemoryCheckTests</c>).
/// Messages about an image start with <c>page N, image M: </c> (where it is first drawn). Any failure fails the whole
/// PDF: the exception's message is the user's message (<c>page N, image M: …</c> for a rejected image,
/// <c>the PDF could not be read (…)</c> for data that cannot be read or written back exactly).
/// </summary>
public static class PdfPipeline
{
    private const double CmPerInch = 2.54;

    /// <summary>
    /// Writes exactly one PDF at <paramref name="outputPdf"/>, or throws (<see cref="UnsupportedImageException"/>,
    /// <see cref="ImageTooLargeException"/>; out of memory and cancellation as they are) and leaves nothing new there.
    /// Temporary image files go in a folder next to <paramref name="outputPdf"/>, which is removed again.
    /// <see cref="PipelineResult.FinalResolution"/> is the lowest final ppi of any image (per axis; 0 × 0 without
    /// images), for logs only.
    /// </summary>
    public static Task<PipelineResult> RunAsync(string inputPdf, string outputPdf, ProcessingOptions options, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(inputPdf);
        ArgumentException.ThrowIfNullOrEmpty(outputPdf);
        ArgumentNullException.ThrowIfNull(options);
        if (string.Equals(Path.GetFullPath(inputPdf), Path.GetFullPath(outputPdf), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The output path must differ from the input path.", nameof(outputPdf));
        ct.ThrowIfCancellationRequested();

        return Task.Run(() => RunCoreAsync(inputPdf, outputPdf, options, ct), ct);
    }

    /// <summary>One distinct image: where it is first drawn, its plan, and (once processed) what happened to it.</summary>
    private sealed class Job(PdfImageEntry entry, ImagePipeline.PlanResult plan, Resolution drawn, int width, int height)
    {
        public PdfImageEntry Entry { get; } = entry;
        public ImagePipeline.PlanResult Plan { get; } = plan;
        public Resolution Drawn { get; } = drawn;
        public int Width { get; } = width;
        public int Height { get; } = height;
        public string Prefix => $"page {Entry.FirstPage}, image {Entry.FirstIndex}: ";
        public bool NeedsChange => Plan.To8Bit || Plan.NewSize is not null || Plan.ToBaseline;

        /// <summary>The image pipeline's result, when it ran.</summary>
        public PipelineResult? Result { get; set; }
    }

    private static async Task<PipelineResult> RunCoreAsync(string inputPdf, string outputPdf, ProcessingOptions options, CancellationToken ct)
    {
        // With an ordered page size, the images are judged at the size they are drawn at after scaling to the order.
        var sizing = options.Page is { } order ? PlanPages(inputPdf, order) : null;
        var scan = PdfImageScanner.Scan(inputPdf, sizing?.OrderFactors);
        sizing?.Check(scan);
        var pages = sizing?.Transforms ?? new Dictionary<PdfObjectId, PdfPageTransform>();
        var corrected = sizing?.Corrected ?? false;
        var finalSize = sizing?.FinalSize;

        var messages = new List<string>(sizing?.Changes ?? []);
        var warning = false;
        if (scan.InlineImages > 0)
        {
            messages.Add($"{scan.InlineImages} inline image(s) not processed");
            warning = true;
        }
        if (scan.NotDrawnImages > 0)
        {
            messages.Add($"{scan.NotDrawnImages} image(s) not drawn on a page were not processed");
            warning = true;
        }
        if (scan.Images.Count == 0)
        {
            // "no images found" only when there are none at all; the warnings above already say what there is.
            if (!warning) messages.Add("no images found");
            CopyOrScale(inputPdf, outputPdf, pages, ct);
            // With a result file, a PDF without images is not a warning: nothing was left unchecked, so it can be READY.
            var status = warning || !options.WriteResult ? Status.Warning : Status.Ok;
            return new PipelineResult(status, messages, outputPdf, new Resolution(0, 0), corrected, finalSize);
        }

        // Every image is planned and checked before any is resampled, so a PDF that will fail fails early.
        List<Job> jobs;
        using (var pdf = OpenedPdf.Open(inputPdf))
            jobs = scan.Images.Select(entry => PlanImage(pdf.Document, entry, options)).ToList();
        ct.ThrowIfCancellationRequested();

        var imagesChanged = jobs.Any(j => j.NeedsChange)
                            && await ProcessAndRewriteAsync(inputPdf, outputPdf, jobs, options, pages, ct).ConfigureAwait(false);
        if (!imagesChanged) CopyOrScale(inputPdf, outputPdf, pages, ct);
        var changed = imagesChanged || corrected;

        foreach (var job in jobs)
        {
            if (job.Entry.DifferentSizes)
            {
                messages.Add($"{job.Prefix}drawn at different sizes; processed for the largest ({Cm(job.Entry.WidthCm)} × {Cm(job.Entry.HeightCm)} cm)");
                warning = true;
            }
            if (job.Result is { } result)
            {
                messages.AddRange(result.Messages.Select(m => job.Prefix + m));
                warning |= result.Status == Status.Warning;
            }
            else
            {
                messages.AddRange(job.Plan.Messages.Select(m => job.Prefix + m));
                warning |= job.Plan.Warning;
                if (imagesChanged) messages.Add(job.Prefix + "no change needed");
            }
        }
        if (!changed) messages.Add("no change needed");

        var finals = jobs.Select(j => j.Result?.FinalResolution ?? j.Plan.FinalResolution).ToList();
        var lowest = new Resolution(finals.Min(r => r.X), finals.Min(r => r.Y));
        return new PipelineResult(warning ? Status.Warning : Status.Ok, messages, outputPdf, lowest, changed, finalSize);
    }

    /// <summary>
    /// <see cref="PdfPageScaling.Plan"/>; when the pages cannot be read, the file is first scanned (without factors) so
    /// that an existing refusal (<c>.ai</c> name, signed, Illustrator content, encrypted) keeps its own message; otherwise
    /// the page error is thrown.
    /// </summary>
    private static PdfPageScaling PlanPages(string inputPdf, PageSize order)
    {
        try
        {
            return PdfPageScaling.Plan(inputPdf, order);
        }
        catch (UnsupportedImageException)
        {
            PdfImageScanner.Scan(inputPdf);
            throw;
        }
    }

    /// <summary>
    /// No image changed: the PDF is copied byte for byte, or, when pages are scaled, rewritten with only the page
    /// transforms. Also cuts the one-page PDF an image file becomes (<see cref="Batch.ImageToPagePdf"/>).
    /// </summary>
    internal static void CopyOrScale(string inputPdf, string outputPdf, IReadOnlyDictionary<PdfObjectId, PdfPageTransform> pages,
        CancellationToken ct)
    {
        if (pages.Count == 0)
        {
            File.Copy(inputPdf, outputPdf, overwrite: true);
            return;
        }
        ct.ThrowIfCancellationRequested();
        Rewrite(inputPdf, outputPdf, new Dictionary<PdfObjectId, PdfImageStream>(), pages);
    }

    /// <summary><see cref="PdfRewriter.Write"/>, with data it cannot read or write back as <c>the PDF could not be read (…)</c>.</summary>
    private static void Rewrite(string inputPdf, string outputPdf, IReadOnlyDictionary<PdfObjectId, PdfImageStream> replacements,
        IReadOnlyDictionary<PdfObjectId, PdfPageTransform> pages)
    {
        try
        {
            PdfRewriter.Write(inputPdf, outputPdf, replacements, pages);
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            throw Unreadable(ex);
        }
    }

    /// <summary>Plans one image from its dictionary and drawn size, as <see cref="ImagePipeline"/> would plan a file.</summary>
    private static Job PlanImage(PdfDocument document, PdfImageEntry entry, ProcessingOptions options)
    {
        var prefix = $"page {entry.FirstPage}, image {entry.FirstIndex}: ";
        return Guard(prefix, () =>
        {
            var image = PdfImageObject.Read(document, entry.Image);
            var jpeg = image.Codec == PdfImageObject.Dct ? InspectJpeg(image.Decode()) : null;
            var drawn = new Resolution(image.Width / (entry.WidthCm / CmPerInch), image.Height / (entry.HeightCm / CmPerInch));
            var source = new SourceImage(jpeg is null ? MagickFormat.Tiff : MagickFormat.Jpeg,
                (uint)image.Width, (uint)image.Height, (uint)image.Bits, drawn, jpeg);
            var plan = ImagePipeline.Plan(source, options);
            if (plan.Error is { } error) throw new UnsupportedImageException(error); // not expected: the resolution is set
            var job = new Job(entry, plan, drawn, image.Width, image.Height);

            // The image pipeline only takes 8-bit sequential or progressive Huffman JPEGs; others are left alone if they
            // need nothing.
            if (job.NeedsChange && jpeg is { } info && (info.Coding is JpegCoding.Lossless or JpegCoding.Arithmetic || info.Precision != 8))
                throw PdfImageObject.Unsupported(PdfImageObject.Dct);
            // The cheap rejections of the extractor (mask cases, colour space, filters), without decoding anything.
            if (job.NeedsChange) PdfImageExtractor.Check(document, entry.Image, plan.NewSize is not null);
            return job;
        });
    }

    /// <summary>
    /// Extracts, processes and encodes each image that needs a change, one at a time, into new streams by object
    /// (images, and soft masks whose size or depth changes) whose data waits in files under the temporary folder; then
    /// writes <paramref name="outputPdf"/> with them and the page transforms <paramref name="pages"/>. False (nothing
    /// written) when no image changed after all.
    /// </summary>
    private static async Task<bool> ProcessAndRewriteAsync(string inputPdf, string outputPdf, List<Job> jobs, ProcessingOptions options,
        IReadOnlyDictionary<PdfObjectId, PdfPageTransform> pages, CancellationToken ct)
    {
        var replacements = new Dictionary<PdfObjectId, PdfImageStream>();
        var images = jobs.Select(j => j.Entry.Image).ToHashSet();
        var tempRoot = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outputPdf))!, ".illux-pdf-" + Guid.NewGuid().ToString("N"));
        // The encoded data of every replacement, kept until the rewrite has copied it.
        var data = Path.Combine(tempRoot, "data");
        Directory.CreateDirectory(tempRoot);
        try
        {
            foreach (var job in jobs.Where(j => j.NeedsChange))
            {
                ct.ThrowIfCancellationRequested();
                var id = job.Entry.Image;
                var dir = Path.Combine(tempRoot, $"{id.Number}-{id.Generation}");
                TestHook.Value?.Invoke("image", tempRoot);
                try
                {
                    // The document is open only while an image is extracted and encoded, not while it is resampled, so
                    // its data is not held next to the image pipeline's pixels, nor kept from one image to the next.
                    ExtractedImage extracted;
                    using (var pdf = OpenedPdf.Open(inputPdf))
                        extracted = Guard(job.Prefix, () => PdfImageExtractor.Extract(pdf.Document, id, job.Plan.NewSize is not null, dir));
                    Guard(job.Prefix, () => CheckSize(extracted.Path, job));

                    var processed = Path.Combine(dir, "processed" + Path.GetExtension(extracted.Path));
                    TestHook.Value?.Invoke("resample", inputPdf);
                    var result = await GuardAsync(job.Prefix,
                        () => ImagePipeline.RunAsync(extracted.Path, processed, options, job.Drawn, ct)).ConfigureAwait(false);
                    if (result.Status == Status.Error)
                        throw new UnsupportedImageException(job.Prefix + string.Join("; ", result.Messages)); // not expected
                    job.Result = result;
                    if (!result.Changed) continue;

                    var factors = job.Plan.NewSize is { } size
                        ? ((double)size.Width / job.Width, (double)size.Height / job.Height)
                        : (1.0, 1.0);
                    // Ruling Q13: the soft mask follows the image's 8-bit operation.
                    var maskTo8Bit = options.Operations.HasFlag(Operations.EightBit);
                    PdfImageStream image;
                    PdfImageStream? mask;
                    using (var pdf = OpenedPdf.Open(inputPdf))
                    {
                        (image, mask) = Guard(job.Prefix,
                            () => PdfImageEncoder.Encode(pdf.Document, id, processed, extracted, factors, options.Filter, data, maskTo8Bit));
                    }
                    replacements[id] = image;
                    // A soft mask shared by several images is scaled once (the first); it is mapped onto each image's
                    // unit square whatever its pixel size. An image's own new stream wins over its use as a mask.
                    if (mask is not null)
                    {
                        var used = extracted.SoftMaskId is { } maskId && !images.Contains(maskId) && replacements.TryAdd(maskId, mask);
                        if (!used) TryDeleteFile(mask.DataPath);
                    }
                }
                finally
                {
                    TryDeleteFolder(dir);
                }
            }
            if (replacements.Count == 0) return false;
            ct.ThrowIfCancellationRequested();
            TestHook.Value?.Invoke("rewrite", tempRoot);
            Rewrite(inputPdf, outputPdf, replacements, pages);
            return true;
        }
        finally
        {
            TryDeleteFolder(tempRoot);
        }
    }

    /// <summary>The image dictionary's <c>/Width</c> and <c>/Height</c> drive the plan; the extracted data must agree.</summary>
    private static void CheckSize(string path, Job job)
    {
        int width, height;
        if (PdfImageWriter.IsJpeg(path))
        {
            var info = JpegInspector.Inspect(path);
            (width, height) = (info.Width, info.Height);
        }
        else
        {
            // Through .NET IO, so long and UNC paths work (the temp folder is deep).
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var info = new MagickImageInfo(stream);
            (width, height) = ((int)info.Width, (int)info.Height);
        }
        if (width != job.Width || height != job.Height)
        {
            throw new InvalidDataException(
                $"the image data of {job.Prefix.TrimEnd(' ', ':')} is {width}×{height} px; its dictionary says {job.Width}×{job.Height}");
        }
    }

    private static JpegInfo InspectJpeg(Memory<byte> data)
    {
        using var stream = MemoryMarshal.TryGetArray<byte>(data, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(data.ToArray(), writable: false);
        return JpegInspector.Inspect(stream);
    }

    /// <summary>
    /// Runs one step for an image and turns its failure into the user's message: a rejected image (or one too large)
    /// gets the <c>page N, image M: </c> prefix, data that cannot be read becomes <c>the PDF could not be read (…)</c>.
    /// </summary>
    private static T Guard<T>(string prefix, Func<T> step)
    {
        try
        {
            return step();
        }
        catch (Exception ex) when (Translate(prefix, ex) is { } translated)
        {
            throw translated;
        }
    }

    private static void Guard(string prefix, Action step) => Guard(prefix, () =>
    {
        step();
        return true;
    });

    private static async Task<T> GuardAsync<T>(string prefix, Func<Task<T>> step)
    {
        try
        {
            return await step().ConfigureAwait(false);
        }
        catch (Exception ex) when (Translate(prefix, ex) is { } translated)
        {
            throw translated;
        }
    }

    internal static Exception? Translate(string prefix, Exception ex) => ex switch
    {
        UnsupportedImageException => new UnsupportedImageException(prefix + PdfImageScanner.FirstLine(ex.Message), ex),
        ImageTooLargeException => new ImageTooLargeException(prefix + PdfImageScanner.FirstLine(ex.Message)),
        _ when IsUnreadable(ex) => Unreadable(ex),
        _ => null,
    };

    /// <summary>
    /// Failures reading or writing back the PDF's own data (InvalidDataException, NotSupportedException, decoder and
    /// parser errors, a file that ends too early). Not: cancellation, memory (reported by the caller as for image
    /// files) or other file-system errors.
    /// </summary>
    private static bool IsUnreadable(Exception ex) => ex is EndOfStreamException
        || ex is not (OperationCanceledException or OutOfMemoryException or MagickResourceLimitErrorException
            or IOException or UnauthorizedAccessException or UnsupportedImageException or ImageTooLargeException);

    private static UnsupportedImageException Unreadable(Exception ex) =>
        new($"the PDF could not be read ({PdfImageScanner.FirstLine(ex.Message)})", ex);

    /// <summary>
    /// Test hook: <c>("image", temporary root folder)</c> before each image is extracted,
    /// <c>("resample", input PDF)</c> right before the image pipeline runs on it, and
    /// <c>("rewrite", temporary root folder)</c> right before the PDF is rewritten.
    /// </summary>
    internal static readonly AsyncLocal<Action<string, string>?> TestHook = new();

    /// <summary>The input PDF opened in PdfPig, with its file; failures to open read as <c>the PDF could not be read</c>.</summary>
    private sealed class OpenedPdf : IDisposable
    {
        private readonly FileStream _file;

        private OpenedPdf(FileStream file, PdfDocument document)
        {
            _file = file;
            Document = document;
        }

        public PdfDocument Document { get; }

        public static OpenedPdf Open(string path) => Guard("", () =>
        {
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                return new OpenedPdf(file, PdfDocument.Open(file, new ParsingOptions { SkipMissingFonts = true }));
            }
            catch
            {
                file.Dispose();
                throw;
            }
        });

        public void Dispose()
        {
            Document.Dispose();
            _file.Dispose();
        }
    }

    private static string Cm(double value) => value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteFolder(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
