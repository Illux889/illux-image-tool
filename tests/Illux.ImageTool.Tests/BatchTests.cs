using ImageMagick;
using Illux.ImageTool.Batch;
using Illux.ImageTool.Options;

namespace Illux.ImageTool.Tests;

public sealed class BatchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "illux-batch-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string Out => Path.Combine(_dir, "out");

    private string Jpeg(string name, double? ppi = 200) =>
        TestImages.Write(Path.Combine(_dir, "in"), name, 60, 40, ColorSpace.sRGB, 8, ppi);

    private string Corrupt(string name)
    {
        var path = Path.Combine(_dir, "in", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);
        return path;
    }

    private static Task<Status> Run(IReadOnlyList<string> inputs, string outputFolder, TextWriter log, ProcessingOptions? options = null) =>
        BatchRunner.RunAsync(inputs, outputFolder, options ?? ProcessingOptions.Default, log, CancellationToken.None);

    private string[] OutNames() =>
        Directory.Exists(Out) ? Directory.GetFileSystemEntries(Out).Select(p => Path.GetFileName(p)).Order().ToArray() : [];

    [Fact]
    public async Task Batch_ThreeFiles_OneCorrupt_OthersWritten_StatusError()
    {
        var inputs = new[] { Jpeg("a.jpg"), Corrupt("b.jpg"), Jpeg("c.jpg") };
        var log = new StringWriter();

        var status = await Run(inputs, Out, log);

        Assert.Equal(Status.Error, status);
        Assert.Equal(["a.jpg", "c.jpg"], OutNames());
        Assert.Contains("ERROR: b.jpg: ", log.ToString());
        Assert.Contains("Result: Error (3 files)", log.ToString());
    }

    [Fact]
    public async Task Batch_UnchangedFileStillWritten()
    {
        var input = Jpeg("a.jpg", ppi: 300);
        var log = new StringWriter();

        var status = await Run([input], Out, log);

        Assert.Equal(Status.Ok, status);
        Assert.Contains("Result: OK (1 files)", log.ToString());
        Assert.Equal(File.ReadAllBytes(input), File.ReadAllBytes(Path.Combine(Out, "a.jpg")));
    }

    [Fact]
    public async Task Batch_OutputPdf_WritesOnlyPdf()
    {
        var input = Jpeg("a.jpg");

        var status = await Run([input], Out, new StringWriter(), ProcessingOptions.Default with { Output = OutputMode.Pdf });

        Assert.Equal(Status.Ok, status);
        Assert.Equal(["a.pdf"], OutNames());
        Assert.StartsWith("%PDF-1.6", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(Path.Combine(Out, "a.pdf")), 0, 8));
    }

    [Fact]
    public async Task Batch_PhoneJpegRotated90_ResampledPdfPageIsUpright()
    {
        // 60 × 40 px stored, EXIF orientation 6 (shown 40 wide, 60 high), 100 ppi: resampled to 300 ppi and re-encoded.
        var input = Jpeg("phone.jpg", ppi: 100);
        using (var image = new MagickImage(input))
        {
            var exif = image.GetExifProfile() ?? new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            image.SetProfile(exif);
            image.Orientation = OrientationType.RightTop;
            image.Write(input);
        }
        using (var source = new MagickImage(input)) Assert.Equal(OrientationType.RightTop, source.Orientation);

        var status = await Run([input], Out, new StringWriter(), ProcessingOptions.Default with { Output = OutputMode.Both });

        Assert.Equal(Status.Ok, status);
        using (var written = new MagickImage(Path.Combine(Out, "phone.jpg")))
            Assert.Equal(OrientationType.RightTop, written.Orientation); // the image itself is not turned
        var raw = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(Path.Combine(Out, "phone.pdf")));
        Assert.Contains("/MediaBox [0 0 28.8 43.2]", raw); // 40 × 60 pt shown at 100 ppi = 28.8 × 43.2 pt
    }

    [Fact]
    public async Task Batch_DownscaledImage_PdfKeepsPhysicalSize()
    {
        // 60 x 40 px at 600 ppi is above the 350 ppi limit of the small rule: resampled to 300 ppi (30 x 20 px).
        // The physical size is kept, so the page stays 7.2 x 4.8 pt.
        var input = Jpeg("d.jpg", ppi: 600);

        var status = await Run([input], Out, new StringWriter(), ProcessingOptions.Default with { Output = OutputMode.Both });

        Assert.Equal(Status.Ok, status);
        using (var written = new MagickImage(Path.Combine(Out, "d.jpg"))) Assert.Equal(30u, written.Width);
        var raw = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(Path.Combine(Out, "d.pdf")));
        Assert.Contains("/MediaBox [0 0 7.2 4.8]", raw);
    }

    [Fact]
    public async Task Batch_PdfAndJpeg_SameRun()
    {
        // The PDF's image is drawn at 100 ppi (Small → 300 ppi); output=both still gives only one PDF for it.
        var image = TestImages.Write(Path.Combine(_dir, "src"), "p.jpg", 60, 40, ColorSpace.sRGB, 8, 72);
        var pdf = TestPdfs.OnePage(Path.Combine(_dir, "in"), "card.pdf", image, 60 / 100.0 * 2.54, 40 / 100.0 * 2.54);
        var jpeg = Jpeg("photo.jpg");
        var log = new StringWriter();

        var status = await Run([pdf, jpeg], Out, log, ProcessingOptions.Default with { Output = OutputMode.Both });

        Assert.Equal(Status.Ok, status);
        Assert.Equal(["card.pdf", "photo.jpg", "photo.pdf"], OutNames());
        Assert.Contains("card.pdf: page 1, image 1: 100→300 ppi (rule \"Small\"", log.ToString());
        Assert.Contains("Result: OK (2 files)", log.ToString());
    }

    [Fact]
    public async Task Batch_OutputBoth_WritesImageAndPdf()
    {
        var input = Jpeg("a.jpg");

        var status = await Run([input], Out, new StringWriter(), ProcessingOptions.Default with { Output = OutputMode.Both });

        Assert.Equal(Status.Ok, status);
        Assert.Equal(["a.jpg", "a.pdf"], OutNames());
    }

    [Fact]
    public async Task Batch_SameBaseName_SecondIsError()
    {
        var inputs = new[]
        {
            Jpeg("a.jpg"),
            TestImages.Write(Path.Combine(_dir, "in"), "a.tif", 60, 40, ColorSpace.sRGB, 8, 200),
        };
        var log = new StringWriter();

        var status = await Run(inputs, Out, log, ProcessingOptions.Default with { Output = OutputMode.Pdf });

        Assert.Equal(Status.Error, status);
        Assert.Equal(["a.pdf"], OutNames());
        Assert.Contains("ERROR: a.tif: ", log.ToString());
        Assert.DoesNotContain("ERROR: a.jpg", log.ToString());
    }

    [Fact]
    public async Task Batch_ExistingOutput_Overwritten()
    {
        var input = Jpeg("a.jpg", ppi: 300); // inside the default rule's range: copied unchanged
        Directory.CreateDirectory(Out);
        File.WriteAllText(Path.Combine(Out, "a.jpg"), "old");

        var status = await Run([input], Out, new StringWriter());

        Assert.Equal(Status.Ok, status);
        Assert.Equal(File.ReadAllBytes(input), File.ReadAllBytes(Path.Combine(Out, "a.jpg")));
        Assert.Equal(["a.jpg"], OutNames());
    }

    [Fact]
    public async Task Suffix_Policy_AddsNumber()
    {
        var input = Jpeg("a.jpg", ppi: 300); // inside the default rule's range: copied unchanged
        Directory.CreateDirectory(Out);
        File.WriteAllText(Path.Combine(Out, "a.jpg"), "old");
        File.WriteAllText(Path.Combine(Out, "a (2).jpg"), "old2");

        var result = await FileProcessor.ProcessAsync(input, Out, ProcessingOptions.Default, NamePolicy.Suffix,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase), CancellationToken.None);

        Assert.Equal(Status.Ok, result.Status);
        Assert.Equal([Path.Combine(Out, "a (3).jpg")], result.Outputs);
        Assert.Equal("old", File.ReadAllText(Path.Combine(Out, "a.jpg")));
        Assert.Equal("old2", File.ReadAllText(Path.Combine(Out, "a (2).jpg")));
        Assert.Equal(File.ReadAllBytes(input), File.ReadAllBytes(Path.Combine(Out, "a (3).jpg")));
    }

    [Fact]
    public async Task Batch_OutputFolderMissing_IsErrorNoCrash()
    {
        var input = Jpeg("a.jpg");
        // A folder below an existing file can never be created.
        var impossible = Path.Combine(input, "sub");
        var log = new StringWriter();

        var status = await Run([input, Jpeg("b.jpg")], impossible, log);

        Assert.Equal(Status.Error, status);
        var text = log.ToString();
        Assert.Contains("ERROR: a.jpg: ", text);
        Assert.Contains("ERROR: b.jpg: ", text);
        Assert.Contains("Result: Error (2 files)", text);
    }

    [Fact]
    public async Task Batch_MissingOutputFolder_IsCreated()
    {
        var nested = Path.Combine(_dir, "x", "y");

        var status = await Run([Jpeg("a.jpg")], nested, new StringWriter());

        Assert.Equal(Status.Ok, status);
        Assert.True(File.Exists(Path.Combine(nested, "a.jpg")));
    }

    [Fact]
    public async Task Batch_LockedInput_IsError()
    {
        var locked = Jpeg("a.jpg");
        var good = Jpeg("b.jpg");
        var log = new StringWriter();

        Status status;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            status = await Run([locked, good], Out, log);

        Assert.Equal(Status.Error, status);
        Assert.Equal(["b.jpg"], OutNames());
        Assert.Contains("ERROR: a.jpg: ", log.ToString());
    }

    [Fact]
    public async Task Batch_NoTempFolderLeftBehind()
    {
        var inputs = new[] { Jpeg("a.jpg"), Corrupt("b.jpg") };

        await Run(inputs, Out, new StringWriter(), ProcessingOptions.Default with { Output = OutputMode.Both });

        Assert.DoesNotContain(OutNames(), n => n.StartsWith(".illux-tmp-"));
        Assert.Empty(Directory.GetDirectories(Out));
    }

    [Fact]
    public async Task Batch_LogLinesFormat()
    {
        var inputs = new[] { Jpeg("a.jpg", ppi: 300), Jpeg("b.jpg", ppi: null), Corrupt("c.jpg") };
        var log = new StringWriter();

        var status = await Run(inputs, Out, log);

        Assert.Equal(Status.Error, status);
        var lines = log.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        Assert.Equal("a.jpg: ppi inside 250–350 (rule \"Small\") — not resampled; no change needed", lines[0]);
        Assert.StartsWith("WARNING: b.jpg: no resolution stored — assumed 72 ppi; ", lines[1]);
        Assert.StartsWith("ERROR: c.jpg: ", lines[2]);
        Assert.Equal("Result: Error (3 files)", lines[3]);
    }

    // ---- result file (design spec 6.4) ----

    /// <summary>A plain-colour JPEG of 2362 × 2953 px: 200 × 250 mm at 300 ppi, 202.7 × 253.4 mm at 296 ppi.</summary>
    private string Portrait(string name, double ppi)
    {
        var path = Path.Combine(_dir, "in", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var image = new MagickImage(MagickColors.SkyBlue, 2362, 2953);
        image.Density = new Density(ppi, ppi, DensityUnit.PixelsPerInch);
        image.Write(path, MagickFormat.Jpeg);
        return path;
    }

    private static ProcessingOptions WithResult(PageSize? page = null) =>
        ProcessingOptions.Default with { Page = page, WriteResult = true };

    private System.Xml.Linq.XElement ResultOf(string baseName) =>
        System.Xml.Linq.XDocument.Load(Path.Combine(Out, baseName + ".result.xml")).Root!;

    private static string[] LogLines(StringWriter log) =>
        log.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public async Task Batch_WriteResult_OneResultPerInput_AndStatusInLog()
    {
        var empty = Path.Combine(_dir, "in", "empty.jpg");
        var inputs = new[] { Portrait("right.jpg", 300), Portrait("wrong.jpg", 296), empty };
        File.WriteAllBytes(empty, []);
        var log = new StringWriter();

        var status = await Run(inputs, Out, log, WithResult(new PageSize(200, 250, 0)));

        Assert.Equal(Status.Error, status);
        Assert.Equal(["empty.result.xml", "right.pdf", "right.result.xml", "wrong.pdf", "wrong.result.xml"], OutNames());
        Assert.Equal("READY", ResultOf("right").Element("status")!.Value);
        Assert.Equal("right.pdf", ResultOf("right").Element("output")!.Value);
        Assert.Equal("FIXED", ResultOf("wrong").Element("status")!.Value);
        Assert.Equal("200 × 250 mm", ResultOf("wrong").Element("size")!.Value);
        Assert.Equal("FAILED", ResultOf("empty").Element("status")!.Value);
        Assert.Equal("", ResultOf("empty").Element("output")!.Value);
        Assert.NotEqual("", ResultOf("empty").Element("details")!.Value);
        var lines = LogLines(log);
        Assert.Equal(4, lines.Length);
        Assert.StartsWith("right.jpg: READY: ", lines[0]);
        Assert.Contains("no change needed", lines[0]);
        Assert.StartsWith("wrong.jpg: FIXED: the image: 202.7 × 253.4 mm → 200 × 250 mm", lines[1]);
        Assert.StartsWith("ERROR: empty.jpg: FAILED: ", lines[2]);
        Assert.Equal("Result: Error (3 files)", lines[3]);
    }

    [Fact]
    public async Task Batch_WriteResult_WarningIsFixed_ExitCodeStaysWarning()
    {
        var log = new StringWriter();

        var status = await Run([Jpeg("b.jpg", ppi: null)], Out, log, WithResult());

        Assert.Equal(Status.Warning, status);
        Assert.Equal(["b.jpg", "b.result.xml"], OutNames());
        Assert.Equal("FIXED", ResultOf("b").Element("status")!.Value);
        Assert.Equal("", ResultOf("b").Element("ordered")!.Value);
        Assert.StartsWith("WARNING: b.jpg: FIXED: no resolution stored — assumed 72 ppi; ", LogLines(log)[0]);
    }

    [Fact]
    public async Task Batch_WriteResult_PdfWithoutImages_RightSize_IsReady()
    {
        var pdf = TestPdfs.NoImages(Path.Combine(_dir, "in"), "card.pdf"); // A4
        var log = new StringWriter();

        var status = await Run([pdf], Out, log, WithResult(new PageSize(210, 297, 1)));

        Assert.Equal(Status.Ok, status);
        Assert.Equal("READY", ResultOf("card").Element("status")!.Value);
        Assert.Equal("card.pdf: READY: no images found", LogLines(log)[0]);
    }

    private static string Pt(double mm) => (mm * 72 / 25.4).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A 100 × 50 mm page with an H on it, no images.</summary>
    private string Wallpaper() =>
        TestPdfs.Bodies(Path.Combine(_dir, "in"), "card.pdf",
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {Pt(100)} {Pt(50)}] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            TestPdfs.StreamBody("", $"BT /F1 12 Tf {Pt(40)} {Pt(30)} Td (H) Tj ET"));

    private static PageSize CutOrder(double cutLeftMm = 10) => new(80, 40, 1, new WallpaperCut(110, 55, cutLeftMm, 5));

    [Fact]
    public async Task Batch_Wallpaper_ResultFixed()
    {
        var log = new StringWriter();

        var status = await Run([Wallpaper()], Out, log, WithResult(CutOrder()));

        Assert.Equal(Status.Ok, status);
        Assert.Equal(["card.pdf", "card.result.xml"], OutNames());
        var result = ResultOf("card");
        Assert.Equal("FIXED", result.Element("status")!.Value);
        Assert.Equal("80 × 40 mm", result.Element("ordered")!.Value);
        Assert.Equal("82 × 42 mm", result.Element("size")!.Value);
        Assert.StartsWith("card.pdf: FIXED: page 1: 100.0 × 50.0 mm → 110 × 55 mm, cut 10 mm left and 5 mm top to 80 × 40 mm", LogLines(log)[0]);
    }

    [Fact]
    public async Task Batch_Wallpaper_DoesNotFit_FailedWithResultFile()
    {
        var log = new StringWriter();

        var status = await Run([Wallpaper()], Out, log, WithResult(CutOrder(cutLeftMm: 31)));

        Assert.Equal(Status.Error, status);
        Assert.Equal(["card.result.xml"], OutNames());
        var result = ResultOf("card");
        Assert.Equal("FAILED", result.Element("status")!.Value);
        Assert.Contains("cut does not fit: cut left 31 mm + width 80 mm is more than the width before cutting 110 mm", result.Element("details")!.Value);
        Assert.StartsWith("ERROR: card.pdf: FAILED: ", LogLines(log)[0]);
    }

    [Fact]
    public async Task Batch_WithoutNewParameters_NoResultFile_LogUnchanged()
    {
        var inputs = new[] { Jpeg("a.jpg", ppi: 300), Jpeg("b.jpg", ppi: null), Corrupt("c.jpg") };
        var log = new StringWriter();

        var status = await Run(inputs, Out, log);

        Assert.Equal(Status.Error, status);
        Assert.Equal(["a.jpg", "b.jpg"], OutNames());
        var lines = LogLines(log);
        Assert.Equal("a.jpg: ppi inside 250–350 (rule \"Small\") — not resampled; no change needed", lines[0]);
        Assert.StartsWith("WARNING: b.jpg: no resolution stored — assumed 72 ppi; ", lines[1]);
        Assert.StartsWith("ERROR: c.jpg: ", lines[2]);
        Assert.DoesNotContain("READY", log.ToString());
        Assert.DoesNotContain("FIXED", log.ToString());
        Assert.DoesNotContain("FAILED", log.ToString());
    }

    [Fact]
    public async Task Batch_WriteResult_CannotWrite_IsError_OutputRemoved()
    {
        Directory.CreateDirectory(Path.Combine(Out, "a.result.xml")); // a folder of that name: the file cannot be moved there
        var log = new StringWriter();

        var status = await Run([Jpeg("a.jpg", ppi: 300), Jpeg("b.jpg", ppi: 300)], Out, log, WithResult());

        Assert.Equal(Status.Error, status);
        Assert.Equal(["a.result.xml", "b.jpg", "b.result.xml"], OutNames()); // a.jpg is not left without its result
        var lines = LogLines(log);
        Assert.StartsWith("ERROR: a.jpg: FAILED: ", lines[0]);
        Assert.Contains("; cannot write the result file (", lines[0]);
        Assert.DoesNotContain("   at ", log.ToString());
        Assert.StartsWith("b.jpg: READY: ", lines[1]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("below-a-file")]
    public async Task Batch_WriteResult_NoOutputFolder_IsError_NothingWritten(string folder)
    {
        var input = Jpeg("a.jpg", ppi: 300);
        var outputFolder = folder == "below-a-file" ? Path.Combine(input, "sub") : folder;
        var log = new StringWriter();

        var status = await Run([input], outputFolder, log, WithResult());

        Assert.Equal(Status.Error, status);
        var line = LogLines(log)[0];
        Assert.StartsWith("ERROR: a.jpg: FAILED: ", line);
        Assert.EndsWith("; cannot write the result file (no output folder)", line);
        Assert.False(File.Exists(Path.Combine(Environment.CurrentDirectory, "a.result.xml")));
        Assert.Equal(["a.jpg"], Directory.GetFileSystemEntries(Path.Combine(_dir, "in")).Select(p => Path.GetFileName(p)!).ToArray());
    }

    /// <summary>The inputs, cancelling <paramref name="stop"/> just before the second one is handed out.</summary>
    private sealed class StopsBeforeSecond(IReadOnlyList<string> inputs, CancellationTokenSource stop) : IReadOnlyList<string>
    {
        public string this[int index] => inputs[index];

        public int Count => inputs.Count;

        public IEnumerator<string> GetEnumerator()
        {
            for (var i = 0; i < inputs.Count; i++)
            {
                if (i == 1) stop.Cancel();
                yield return inputs[i];
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private void OldResult(string baseName) =>
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Out).FullName, baseName + ".result.xml"),
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<result>\n  <status>READY</status>\n</result>\n");

    [Fact]
    public async Task Batch_WriteResult_RunStoppedMidFile_LeavesNoOldResult()
    {
        // A result file from an earlier run is removed before the file is processed: a run stopped in the middle of the
        // file leaves no status for it rather than the old one.
        OldResult("b");
        using var stop = new CancellationTokenSource();
        var inputs = new StopsBeforeSecond([Jpeg("a.jpg", ppi: 300), Jpeg("b.jpg", ppi: 300)], stop);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BatchRunner.RunAsync(inputs, Out, WithResult(), new StringWriter(), stop.Token));

        Assert.Equal(["a.jpg", "a.result.xml"], OutNames());
        Assert.Equal("READY", ResultOf("a").Element("status")!.Value);
    }

    [Fact]
    public async Task Batch_WithoutResult_OldResultFileUntouched()
    {
        OldResult("a");
        var before = File.ReadAllBytes(Path.Combine(Out, "a.result.xml"));

        await Run([Jpeg("a.jpg", ppi: 300)], Out, new StringWriter());

        Assert.Equal(["a.jpg", "a.result.xml"], OutNames());
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(Out, "a.result.xml")));
    }

    [Fact]
    public async Task Batch_OutputPdf_MismatchedProfile_FailedWithResult_DeviceColoursWithout()
    {
        // An RGB profile in a greyscale JPEG cannot go into the PDF unchanged. Without a result file the PDF is written
        // with device colours as in 0.3.x; with one, that would be a READY file whose colours changed, so it fails.
        var input = TestImages.Write(Path.Combine(_dir, "in"), "g.jpg", 60, 40, ColorSpace.Gray, 8, 300, icc: TestImages.SrgbIcc);
        var pdfOnly = ProcessingOptions.Default with { Output = OutputMode.Pdf };

        var log = new StringWriter();
        Assert.Equal(Status.Ok, await Run([input], Out, log, pdfOnly));
        Assert.Equal(["g.pdf"], OutNames());
        Assert.DoesNotContain("/ICCBased", System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(Path.Combine(Out, "g.pdf"))));

        Directory.Delete(Out, true);
        log = new StringWriter();
        Assert.Equal(Status.Error, await Run([input], Out, log, pdfOnly with { WriteResult = true }));
        Assert.Equal(["g.result.xml"], OutNames());
        Assert.Equal("FAILED", ResultOf("g").Element("status")!.Value);
        Assert.Equal("ERROR: g.jpg: FAILED: the image's colour profile does not match its colours, so it cannot go into the PDF unchanged",
            LogLines(log)[0]);
    }

    [Fact]
    public async Task Batch_WriteResult_SameBaseName_SecondIsError_FirstResultKept()
    {
        var inputs = new[]
        {
            Jpeg("a.jpg", ppi: 300),
            TestImages.Write(Path.Combine(_dir, "in"), "a.tif", 60, 40, ColorSpace.sRGB, 8, 300),
        };
        var log = new StringWriter();

        var status = await Run(inputs, Out, log, WithResult());

        Assert.Equal(Status.Error, status);
        Assert.Equal(["a.jpg", "a.result.xml"], OutNames());
        Assert.Equal("a.jpg", ResultOf("a").Element("input")!.Value);
        Assert.Equal("ERROR: a.tif: FAILED: result file name 'a.result.xml' is already used by another file in this batch", LogLines(log)[1]);
    }

    [Fact]
    public async Task Batch_NoInputs_IsWarning()
    {
        var log = new StringWriter();

        var status = await Run([], Out, log);

        Assert.Equal(Status.Warning, status);
        Assert.Contains("No input files", log.ToString());
        Assert.Contains("Result: Warning (0 files)", log.ToString());
    }
}
