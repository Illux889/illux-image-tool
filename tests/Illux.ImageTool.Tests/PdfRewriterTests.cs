using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ImageMagick;
using Illux.ImageTool.Options;
using Illux.ImageTool.Pdf.Input;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Tokens;

namespace Illux.ImageTool.Tests;

/// <summary>
/// <see cref="PdfRewriter"/> (ruling P1b): every unchanged object stored plainly in the input is copied byte for byte;
/// only replaced images and objects from object streams are written again, and those only when that is exact.
/// Unchanged objects are compared as raw bytes, each located through its file's own cross-reference data, and also
/// through PdfPig (dictionaries and arrays entry for entry, strings by their bytes, stream data byte for byte).
/// </summary>
public sealed class PdfRewriterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "illux-pdfrewrite-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        PdfCheckOutput.Keep(_dir, "rewriter");
        try { Directory.Delete(_dir, true); } catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string OutDir => Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName;

    private string Out(string name = "out.pdf") => Path.Combine(OutDir, name);

    private string Jpeg(string name = "a.jpg", int w = 60, int h = 45) => TestImages.Write(_dir, name, w, h, ColorSpace.sRGB, 8, 72);

    private static readonly Dictionary<PdfObjectId, PdfImageStream> None = [];

    private string DataDir => Directory.CreateDirectory(Path.Combine(_dir, "data")).FullName;

    /// <summary>A new file in the data folder holding <paramref name="data"/>.</summary>
    private string DataFile(byte[] data)
    {
        var path = Path.Combine(DataDir, Guid.NewGuid().ToString("N") + ".dat");
        File.WriteAllBytes(path, data);
        return path;
    }

    private static Dictionary<PdfObjectId, PdfImageStream> Replace(PdfObjectId id, PdfImageStream stream) => new() { [id] = stream };

    // ---- the brief's tests ----

    [Fact]
    public void Rewrite_ReplacesOnlyGivenObjects()
    {
        var pdf = TestPdfs.ChiliLike(_dir, "chili.pdf", Jpeg(), 10, 7.5);
        var id = ImageId(pdf);
        var newJpeg = File.ReadAllBytes(Jpeg("new.jpg", 120, 90));

        PdfRewriter.Write(pdf, Out(), Replace(id, JpegStream(newJpeg, 120, 90, "/Length 7")));

        var before = Objects(pdf);
        var after = Objects(Out());
        Assert.Equal(before.Keys.OrderBy(Key), after.Keys.OrderBy(Key));
        foreach (var (reference, token) in before)
            if (reference.ObjectNumber != id.Number) AssertSame(token, after[reference], reference.ToString());
        AssertRawSame(pdf, Out(), except: id.Number);
        var image = Assert.IsType<StreamToken>(after[new IndirectReference(id.Number, id.Generation)]);
        Assert.Equal(newJpeg, image.Data.ToArray());
        Assert.Equal(120, Int(image.StreamDictionary, "Width"));
        Assert.Equal(90, Int(image.StreamDictionary, "Height"));
        Assert.Equal(newJpeg.Length, Int(image.StreamDictionary, "Length"));
        Assert.Equal(["BitsPerComponent", "ColorSpace", "Filter", "Height", "Length", "Subtype", "Type", "Width"],
            image.StreamDictionary.Data.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Rewrite_NoReplacements_EveryObjectSame()
    {
        var pdf = TestPdfs.InForm(_dir, "form.pdf", Jpeg(), 10, 7.5);

        PdfRewriter.Write(pdf, Out(), None);

        var before = Objects(pdf);
        var after = Objects(Out());
        Assert.Equal(before.Keys.OrderBy(Key), after.Keys.OrderBy(Key));
        foreach (var (reference, token) in before) AssertSame(token, after[reference], reference.ToString());
        Assert.Equal(before.Count, AssertRawSame(pdf, Out()));
        AssertValidStructure(Out());
    }

    [Fact]
    public void Rewrite_PageSizesAndContentUnchanged()
    {
        var pdf = TestPdfs.Pages(_dir, "pages.pdf", (Jpeg("p1.jpg"), 10, 7.5), (Jpeg("p2.jpg", 40, 80), 5, 10));
        var form = TestPdfs.InForm(_dir, "form.pdf", Jpeg("f.jpg"), 12, 9);
        var chili = TestPdfs.ChiliLike(_dir, "chili.pdf", Jpeg("c.jpg"), 10, 7.5, crLineEndings: true);
        var xref = TestPdfs.WithXrefStream(_dir, "xref.pdf", Jpeg("x.jpg"), 10, 7.5);

        foreach (var input in new[] { pdf, form, chili, xref })
        {
            var output = Out(Path.GetFileName(input));
            var scan = PdfImageScanner.Scan(input);
            var replacements = scan.Images.ToDictionary(i => i.Image, _ => JpegStream(File.ReadAllBytes(Jpeg("n.jpg", 30, 20)), 30, 20));

            PdfRewriter.Write(input, output, replacements);

            using (var a = PdfDocument.Open(input))
            using (var b = PdfDocument.Open(output))
            {
                Assert.Equal(a.NumberOfPages, b.NumberOfPages);
                for (var n = 1; n <= a.NumberOfPages; n++)
                {
                    Assert.Equal(a.GetPage(n).MediaBox.Bounds, b.GetPage(n).MediaBox.Bounds);
                    Assert.Equal(a.GetPage(n).CropBox.Bounds, b.GetPage(n).CropBox.Bounds);
                }
                // Every stream that is not an image (page content, forms, ICC profiles): decoded bytes identical.
                var decoded = 0;
                foreach (var reference in a.Structure.CrossReferenceTable.ObjectOffsets.Keys)
                {
                    if (a.Structure.GetObject(reference).Data is not StreamToken s || IsImage(s) || IsStructural(s)) continue;
                    var t = Assert.IsType<StreamToken>(b.Structure.GetObject(reference).Data);
                    Assert.Equal(s.Decode(a.Structure.FilterProvider, a.Structure.TokenScanner).ToArray(),
                        t.Decode(b.Structure.FilterProvider, b.Structure.TokenScanner).ToArray());
                    decoded++;
                }
                Assert.True(decoded >= a.NumberOfPages);
            }

            var rescan = PdfImageScanner.Scan(output);
            Assert.Equal(scan.PageCount, rescan.PageCount);
            Assert.Equal(scan.Images.Count, rescan.Images.Count);
            foreach (var (x, y) in scan.Images.Zip(rescan.Images))
            {
                Assert.Equal(x.Image, y.Image);
                Assert.Equal(x.WidthCm, y.WidthCm, 1e-6);
                Assert.Equal(x.HeightCm, y.HeightCm, 1e-6);
            }
        }
    }

    [Fact]
    public void Rewrite_VersionNotLowered()
    {
        var v17 = TestPdfs.OnePage(_dir, "v17.pdf", Jpeg(), 10, 7.5, version: "1.7");
        var v20 = TestPdfs.OnePage(_dir, "v20.pdf", Jpeg(), 10, 7.5, version: "2.0");
        var catalog = TestPdfs.WithCatalogVersion(_dir, "cat.pdf", Jpeg(), "1.4", "1.7");

        PdfRewriter.Write(v17, Out("v17.pdf"), None);
        PdfRewriter.Write(v20, Out("v20.pdf"), None);
        PdfRewriter.Write(catalog, Out("cat.pdf"), None);

        Assert.StartsWith("%PDF-1.7\n", RawText(Out("v17.pdf")));
        Assert.Equal("1.7", PdfImageScanner.Scan(Out("v17.pdf")).Version);
        Assert.StartsWith("%PDF-2.0\n", RawText(Out("v20.pdf")));
        Assert.Equal("2.0", PdfImageScanner.Scan(Out("v20.pdf")).Version);
        // Header as in the input; the catalog's /Version is copied untouched.
        Assert.StartsWith("%PDF-1.4\n", RawText(Out("cat.pdf")));
        Assert.Equal("1.7", PdfImageScanner.Scan(Out("cat.pdf")).Version);
    }

    [Fact]
    public void Rewrite_XrefStreamInput_Works()
    {
        var pdf = TestPdfs.WithXrefStream(_dir, "xref.pdf", Jpeg(), 10, 7.5);
        var id = ImageId(pdf);
        var newJpeg = File.ReadAllBytes(Jpeg("new.jpg", 30, 20));

        PdfRewriter.Write(pdf, Out(), Replace(id, JpegStream(newJpeg, 30, 20)));

        var raw = RawText(Out());
        Assert.StartsWith("%PDF-1.5\n", raw);
        Assert.DoesNotContain("/ObjStm", raw);
        Assert.DoesNotContain("/XRef", raw);
        Assert.DoesNotContain("/W [", raw);
        AssertValidStructure(Out());

        // Every object but the object stream and the xref stream is there, as a plain object; the plain ones byte for byte.
        var all = Objects(pdf);
        var before = all.Where(o => !IsStructural(o.Value)).ToDictionary();
        var after = Objects(Out());
        Assert.Equal(before.Keys.OrderBy(Key), after.Keys.OrderBy(Key));
        foreach (var (reference, token) in before)
            if (reference.ObjectNumber != id.Number) AssertSame(token, after[reference], reference.ToString());
        Assert.Equal(1, AssertRawSame(pdf, Out(), except: id.Number)); // the content stream
        // The dropped object stream and xref stream are free entries for their next generation.
        var entries = XrefEntries(File.ReadAllBytes(Out()));
        foreach (var dropped in all.Where(o => IsStructural(o.Value)).Select(o => o.Key))
            Assert.Equal(('f', 1), (entries[(int)dropped.ObjectNumber].Type, entries[(int)dropped.ObjectNumber].Generation));
        using var document = PdfDocument.Open(Out());
        Assert.Equal(newJpeg, Assert.Single(document.GetPage(1).GetImages()).RawBytes.ToArray());
        var image = Assert.Single(PdfImageScanner.Scan(Out()).Images);
        Assert.Equal(10, image.WidthCm, 0.001);
        Assert.Equal(7.5, image.HeightCm, 0.001);
    }

    [Fact]
    public void Rewrite_Failure_LeavesNoFile()
    {
        var pdf = TestPdfs.OnePage(_dir, "one.pdf", Jpeg(), 10, 7.5);
        var id = ImageId(pdf);
        var jpeg = File.ReadAllBytes(Jpeg("n.jpg", 30, 20));
        var good = JpegStream(jpeg, 30, 20);

        T Fails<T>(string input, IReadOnlyDictionary<PdfObjectId, PdfImageStream> replacements) where T : Exception
        {
            var ex = Assert.Throws<T>(() => PdfRewriter.Write(input, Out(), replacements));
            Assert.Empty(Directory.GetFiles(OutDir)); // neither the output nor a temporary file
            return ex;
        }

        // Caller errors: an object the file does not have (number or generation), a dictionary that is not exactly one.
        Fails<ArgumentException>(pdf, Replace(new PdfObjectId(999, 0), good));
        Fails<ArgumentException>(pdf, Replace(id with { Generation = 1 }, good));
        Fails<ArgumentException>(pdf, Replace(id, new("[1 2]"u8.ToArray(), DataFile(jpeg))));
        Fails<ArgumentException>(pdf, Replace(id, new("<< /A 1 >> << /B 2 >>"u8.ToArray(), DataFile(jpeg))));
        Fails<ArgumentException>(pdf, Replace(id, new("<< /A [1 2 >>"u8.ToArray(), DataFile(jpeg))));
        Fails<ArgumentException>(pdf, Replace(id, new("<< /N 3000000000 >>"u8.ToArray(), DataFile(jpeg))));
        // A data file that is not there.
        Fails<ArgumentException>(pdf, Replace(id, good with { DataPath = Path.Combine(DataDir, "missing.dat") }));
        // The input: missing, not a PDF, encrypted.
        Fails<FileNotFoundException>(Path.Combine(_dir, "missing.pdf"), None);
        File.WriteAllText(Path.Combine(_dir, "junk.pdf"), "not a PDF at all");
        Fails<InvalidDataException>(Path.Combine(_dir, "junk.pdf"), None);
        Assert.Equal("encrypted PDFs are not supported", Fails<NotSupportedException>(TestPdfs.Encrypted(_dir, "enc.pdf"), None).Message);
    }

    [Fact]
    public void Rewrite_FailureAfterWritingStarted_LeavesNoFile()
    {
        // The image (a plain object) is copied first; the refused name comes later, from the object stream.
        var pdf = TestPdfs.WithXrefStream(_dir, "late.pdf", Jpeg("big.jpg", 400, 300), 10, 7.5, packedExtras: "<< /caf#E9 1 >>");

        Assert.Throws<NotSupportedException>(() => PdfRewriter.Write(pdf, Out(), None));

        Assert.Empty(Directory.GetFiles(OutDir));
    }

    [Fact]
    public void Rewrite_OlderFileAtOutput_KeptOnFailure_ReplacedOnSuccess()
    {
        var pdf = TestPdfs.OnePage(_dir, "one.pdf", Jpeg(), 10, 7.5);
        var late = TestPdfs.WithXrefStream(_dir, "late.pdf", Jpeg(), 10, 7.5, packedExtras: "<< /caf#E9 1 >>");
        File.WriteAllText(Out(), "an older output");

        Assert.Throws<ArgumentException>(() => PdfRewriter.Write(pdf, Out(),
            Replace(new PdfObjectId(999, 0), JpegStream(File.ReadAllBytes(Jpeg("n.jpg", 30, 20)), 30, 20))));
        Assert.Throws<NotSupportedException>(() => PdfRewriter.Write(late, Out(), None));

        Assert.Equal("an older output", File.ReadAllText(Out()));
        Assert.Single(Directory.GetFiles(OutDir));

        PdfRewriter.Write(pdf, Out(), None);

        Assert.StartsWith("%PDF-1.4", RawText(Out()));
        Assert.Single(Directory.GetFiles(OutDir));
    }

    [Fact]
    public void Rewrite_SamePathForInputAndOutput_Throws()
    {
        var pdf = TestPdfs.OnePage(_dir, "one.pdf", Jpeg(), 10, 7.5);
        var bytes = File.ReadAllBytes(pdf);

        Assert.Throws<ArgumentException>(() => PdfRewriter.Write(pdf, pdf, None));

        Assert.Equal(bytes, File.ReadAllBytes(pdf));
    }

    [Fact]
    public void Rewrite_OutputIsValidPdf()
    {
        foreach (var input in new[]
                 {
                     TestPdfs.OnePage(_dir, "one.pdf", Jpeg(), 10, 7.5),
                     TestPdfs.Reused(_dir, "reused.pdf", Jpeg(), (10, 7.5), (20, 15)),
                     TestPdfs.OnePage(_dir, "alpha.pdf", TestImages.Write(_dir, "a.png", 40, 30, ColorSpace.sRGB, 16, 72, alpha: true), 8, 6),
                     TestPdfs.ChiliLike(_dir, "chili-cr.pdf", Jpeg(), 10, 7.5, crLineEndings: true),
                     TestPdfs.WithXrefStream(_dir, "xref.pdf", Jpeg(), 10, 7.5),
                 })
        {
            var output = Out(Path.GetFileName(input));
            PdfRewriter.Write(input, output, None);

            var bytes = File.ReadAllBytes(output);
            Assert.True(bytes.AsSpan().StartsWith("%PDF-1."u8));
            Assert.Equal((byte)'\n', bytes[8]);
            Assert.Equal((byte)'%', bytes[9]);
            Assert.True(bytes.Skip(10).Take(4).All(b => b >= 128), "the second line is a comment of four high bytes");
            Assert.True(bytes.AsSpan().EndsWith("%%EOF\n"u8));
            AssertValidStructure(output);
            using var document = PdfDocument.Open(output);
            Assert.True(document.NumberOfPages >= 1);
            foreach (var page in document.GetPages()) Assert.NotEmpty(page.GetImages());
        }
    }

    // ---- raw copy (ruling P1b) ----

    [Fact]
    public void Rewrite_ChiliLikeWithCrLineEndings_CopiesObjectsByteForByte()
    {
        var pdf = TestPdfs.ChiliLike(_dir, "chili-cr.pdf", Jpeg(), 10, 7.5, crLineEndings: true);
        Assert.StartsWith("%PDF-1.6\r", RawText(pdf));
        var id = ImageId(pdf);
        var newJpeg = File.ReadAllBytes(Jpeg("new.jpg", 120, 90));

        PdfRewriter.Write(pdf, Out(), Replace(id, JpegStream(newJpeg, 120, 90)));

        AssertValidStructure(Out());
        Assert.StartsWith("%PDF-1.6\n", RawText(Out()));
        Assert.Equal(Objects(pdf).Count - 1, AssertRawSame(pdf, Out(), except: id.Number));
        Assert.Contains("obj\r<<", RawText(Out())); // the copied objects keep their CR line ends
        using var document = PdfDocument.Open(Out());
        var image = Assert.Single(document.GetPage(1).GetImages());
        Assert.Equal(120, image.WidthInSamples);
        Assert.Equal(newJpeg, image.RawBytes.ToArray());
        var drawn = Assert.Single(PdfImageScanner.Scan(Out()).Images);
        Assert.Equal(10, drawn.WidthCm, 0.001);
        Assert.Equal(7.5, drawn.HeightCm, 0.001);
    }

    [Fact]
    public void Rewrite_PlainObjectWithTokensPdfPigReadsLossily_CopiedByteForByte()
    {
        // Names PdfPig decodes as Windows-1252 or UTF-8, raw CR and CR LF in literals, integers beyond 32 bits and 2^53.
        const string Body =
            "<< /F#80 1 /BaseFont /#82l#82r#83S#83V#83b#83N /caf#E9 2 /caf#C3#A9 3 /Raw (a\rb\r\nc) /Esc (x\\ry) " +
            "/Big 3000000000 /Huge 9007199254740993 /Real 1.001350000000000000001 /Tiny .000000000000000000000000000001234 >>";
        var pdf = TestPdfs.CustomImage(_dir, "tokens.pdf", w =>
        {
            w.WriteObject(w.Reserve(), Body);
            return GrayImage();
        });

        PdfRewriter.Write(pdf, Out(), None);

        Assert.Contains(Body, RawText(Out()));
        Assert.Equal(Objects(pdf).Count, AssertRawSame(pdf, Out()));
    }

    [Fact]
    public void Rewrite_ResourceNameWithHighByte_KeptWithItsContent()
    {
        // "/Im0" → "/#80" (same length, so the offsets stay): the resource key and the content's "Do" must still match.
        var pdf = Patch(TestPdfs.OnePage(_dir, "f80.pdf", Jpeg(), 10, 7.5), "/Im0", "/#80", expected: 2);
        var id = ImageId(pdf);
        var newJpeg = File.ReadAllBytes(Jpeg("new.jpg", 30, 20));

        PdfRewriter.Write(pdf, Out(), Replace(id, JpegStream(newJpeg, 30, 20)));

        var raw = RawText(Out());
        Assert.Contains("/XObject << /#80 ", raw);
        Assert.Contains("/#80 Do", raw);
        Assert.Equal(Objects(pdf).Count - 1, AssertRawSame(pdf, Out(), except: id.Number));
        using var document = PdfDocument.Open(Out());
        Assert.Equal(newJpeg, Assert.Single(document.GetPage(1).GetImages()).RawBytes.ToArray());
    }

    [Fact]
    public void Rewrite_InfoStringWithRawCr_KeptExactly()
    {
        var pdf = Patch(TestPdfs.OnePage(_dir, "cr.pdf", Jpeg(), 10, 7.5), "(TestPdfs)", "(T\rst\r\nPd)", expected: 1);

        PdfRewriter.Write(pdf, Out(), None);

        Assert.Contains("<< /Producer (T\rst\r\nPd) >>", RawText(Out()));
        Assert.Equal(Objects(pdf).Count, AssertRawSame(pdf, Out()));
    }

    [Fact]
    public void Rewrite_EndOfObject_FoundPastStringsCommentsAndNames()
    {
        var pdf = TestPdfs.CustomImage(_dir, "end.pdf", w =>
        {
            w.WriteObject(w.Reserve(), "<< /A (endobj) /B [(x\\)endobj (nested) stream)] /endobj 1 % endobj stream\n /C <656e646f626a> >>");
            TestPdfs.WriteStream(w, "/S (stream endstream endobj) /endstream true", "data with endstream\nendobj inside"u8.ToArray());
            w.WriteObject(w.Reserve(), "42");
            w.WriteObject(w.Reserve(), "(a string)");
            w.WriteObject(w.Reserve(), "[1 2 3]");
            return GrayImage();
        });

        PdfRewriter.Write(pdf, Out(), None);

        Assert.Equal(Objects(pdf).Count, AssertRawSame(pdf, Out()));
        AssertValidStructure(Out());
    }

    [Fact]
    public void Rewrite_StreamLengths_CopiedOnesKeepTheirIndirectLength_ReplacedGetsDirect()
    {
        // TestPdfs writes every /Length as an indirect object; copied streams keep it (and its object), the replacement is direct.
        var pdf = TestPdfs.OnePage(_dir, "one.pdf", Jpeg(), 10, 7.5);
        var id = ImageId(pdf);
        var jpeg = File.ReadAllBytes(Jpeg("n.jpg", 30, 20));

        PdfRewriter.Write(pdf, Out(), Replace(id, JpegStream(jpeg, 30, 20, "/Length 5 0 R")));

        var raw = RawText(Out());
        Assert.Matches(@"/Length \d+ 0 R >>\nstream\n", raw);
        Assert.Contains($"/Length {jpeg.Length} >>\nstream\n", raw);
        AssertValidStructure(Out());
    }

    [Fact]
    public void Rewrite_StreamLengthNotMatchingItsData_Throws()
    {
        // The 4-byte image's length object says 3: the bytes are not where the length says, so nothing is guessed.
        var pdf = Patch(TestPdfs.CustomImage(_dir, "len.pdf", _ => GrayImage()), " 0 obj\n4\nendobj", " 0 obj\n3\nendobj", expected: 1);

        var ex = Assert.Throws<InvalidDataException>(() => PdfRewriter.Write(pdf, Out(), None));

        Assert.Matches(@"^object \d+ 0 R", ex.Message);
        Assert.Empty(Directory.GetFiles(OutDir));
    }

    // ---- the raw-slice scanner (fix round 2) ----

    [Theory]
    [InlineData("4 0 obj\n<< /T (a>b endobj) /U 1 >>\nendobj", null)]                  // ">" in a string after "<<"
    [InlineData("4 0 obj << /T (50% > 20%) >> endobj", "5 0 obj << /V 5 >> endobj")] // "%" in a string, one line
    [InlineData("4 0 obj\n<< /T (a>b stream) /Length 3 >>\nstream\nabc\nendstream\nendobj", null)]
    [InlineData("4 0 obj\n[/Xendobj 1 /U 2]\nendobj", null)]                           // a name ending in "endobj"
    [InlineData("4 0 obj\n<< /A << /B 1 >> /Xendobj 1 >>\nendobj", null)]
    [InlineData("4 0 obj\n<< /Length 5 0 R >>\nstream\r\nabc\r\nendstream\nendobj", "5 0 obj\n3\nendobj")] // CR LF, indirect /Length
    [InlineData("4 0 obj<</A(x)/B<0a>/C[1 2]>>endobj", "5 0 obj%comment\n(endobj)\nendobj")]
    public void Rewrite_RawSyntax_ObjectsCopiedExactly(string object4, string? object5)
    {
        var pdf = object5 is null
            ? TestPdfs.Classic(_dir, "raw.pdf", (4, object4))
            : TestPdfs.Classic(_dir, "raw.pdf", (4, object4), (5, object5));

        PdfRewriter.Write(pdf, Out(), None);

        var raw = RawText(Out());
        Assert.Contains("\n" + object4 + "\n", raw);
        Assert.Single(Regex.Matches(raw, @"(?<!\d)4 0 obj"));
        if (object5 != null)
        {
            Assert.Contains("\n" + object5 + "\n", raw);
            Assert.Single(Regex.Matches(raw, @"(?<!\d)5 0 obj"));
        }
        Assert.Equal(Objects(pdf).Count, AssertRawSame(pdf, Out()));
        AssertValidStructure(Out());
    }

    [Fact]
    public void Rewrite_ObjectRunningIntoAnother_Throws()
    {
        // Object 5's cross-reference entry points into object 4's string: object 4 would run past a known offset.
        var pdf = TestPdfs.Classic(_dir, "runon.pdf", (4, "4 0 obj\n(x 5 0 obj << /V 5 >> endobj y)\nendobj"), (5, null));

        var ex = Assert.Throws<InvalidDataException>(() => PdfRewriter.Write(pdf, Out(), None));

        Assert.StartsWith("object 4 0 R: it runs past offset", ex.Message);
        Assert.Empty(Directory.GetFiles(OutDir));
    }

    [Fact]
    public void Rewrite_SomethingAfterEndobj_Throws()
    {
        var pdf = TestPdfs.Classic(_dir, "cut.pdf", (4, "4 0 obj\n<< /A 1 >>\nendobj garbage) >>"));

        var ex = Assert.Throws<InvalidDataException>(() => PdfRewriter.Write(pdf, Out(), None));

        Assert.StartsWith("object 4 0 R: something other than whitespace or a comment follows its endobj", ex.Message);
    }

    [Fact]
    public void Rewrite_OffsetInsideAnotherHeader_Throws()
    {
        // Object 4's offset points at the "4" of "14 0 obj": "4 0 obj" is there, but not as a whole token.
        var pdf = TestPdfs.Classic(_dir, "mid.pdf", (4, "14 0 obj << /M 1 >> endobj"));

        var ex = Assert.Throws<InvalidDataException>(() => PdfRewriter.Write(pdf, Out(), None));

        Assert.StartsWith("object 4 0 R: its \"n g obj\" is not at its cross-reference offset", ex.Message);
    }

    [Fact]
    public void Rewrite_IncrementalUpdate_NewestRevisionOnly()
    {
        var extra = 0;
        var pdf = TestPdfs.CustomImage(_dir, "inc.pdf", w =>
        {
            extra = w.Reserve();
            w.WriteObject(extra, "<< /Old true >>");
            return GrayImage();
        });
        int info;
        using (var document = PdfDocument.Open(pdf))
            info = (int)Assert.IsType<IndirectReferenceToken>(document.Structure.Trailer.Info).Data.ObjectNumber;
        TestPdfs.AppendUpdate(pdf, redefined: info, body: "<< /Producer (Updated) >>", freed: extra);

        PdfRewriter.Write(pdf, Out(), None);

        var raw = RawText(Out());
        Assert.Contains($"\n{info} 0 obj\n<< /Producer (Updated) >>\nendobj\n", raw);
        Assert.DoesNotContain("(TestPdfs)", raw);  // the older revision of the info object
        Assert.DoesNotContain("/Old true", raw);   // freed by the update
        AssertValidStructure(Out());
        var entries = XrefEntries(File.ReadAllBytes(Out()));
        Assert.Equal(('f', 1), (entries[extra].Type, entries[extra].Generation));
        using var output = PdfDocument.Open(Out());
        Assert.Equal("Updated", output.Information.Producer);
        Assert.Single(output.GetPage(1).GetImages());
    }

    // ---- objects from object streams (written again, only when exact) ----

    [Fact]
    public void Rewrite_ObjectStreamObject_WrittenExactly()
    {
        const string Body =
            @"<< /Real 1.00135 /Tiny 0.000001 /NegReal -.5 /Small 0.00000000000000000000000000001234 /Big 2147483647 " +
            @"/Doc (\200\201\240\351) /Bom (\376\377\000) /Esc (a\(b\)c\\d\n\t\000) /Hex <00FF10> /Name /A#23B#20C#2F " +
            @"/Arr [1 0 R null true false [] << >>] >>";
        var pdf = TestPdfs.WithXrefStream(_dir, "packed.pdf", Jpeg(), 10, 7.5, packedExtras: Body);

        PdfRewriter.Write(pdf, Out(), None);

        var reference = Objects(pdf).Single(o => o.Value is DictionaryToken d && d.Data.ContainsKey("Real")).Key;
        AssertSame(Objects(pdf)[reference], Objects(Out())[reference], "the packed object");
        Assert.Contains(
            @"<< /Real 1.00135 /Tiny 0.000001 /NegReal -0.5 /Small 0.00000000000000000000000000001234 /Big 2147483647 " +
            @"/Doc (\200\201\240\351) /Bom (\376\377\000) /Esc (a\(b\)c\\d\n\t\000) /Hex <00FF10> /Name /A#23B#20C#2F " +
            @"/Arr [1 0 R null true false [] << >>] >>", RawText(Out()));
    }

    [Theory]
    [InlineData("<< /XObject << /F#80 1 0 R >> >>")]
    [InlineData("<< /Type /Font /BaseFont /#82l#82r#83S#83V#83b#83N >>")]
    [InlineData("<< /Title (a\rb) >>")]
    [InlineData("<< /Title (a\r\nb) >>")]
    [InlineData("<< /N 3000000000 >>")]
    public void Rewrite_ObjectStreamObject_NotExactlyWritable_Refused(string body)
    {
        var pdf = TestPdfs.WithXrefStream(_dir, "refused.pdf", Jpeg(), 10, 7.5, packedExtras: body);

        var ex = Assert.Throws<NotSupportedException>(() => PdfRewriter.Write(pdf, Out(), None));

        Assert.Matches(@"^object \d+ 0 R cannot be written back exactly \(", ex.Message);
        Assert.Empty(Directory.GetFiles(OutDir));
    }

    // ---- further behaviour ----

    [Fact]
    public void Rewrite_EncoderOutput_NewSizeSameDrawnSize()
    {
        var pdf = TestPdfs.ChiliLike(_dir, "chili.pdf", Jpeg("big.jpg", 200, 150), 10, 7.5, crLineEndings: true);
        var id = ImageId(pdf);
        var work = Path.Combine(_dir, "work");
        PdfImageStream replacement;
        using (var doc = PdfDocument.Open(pdf))
        {
            var extracted = PdfImageExtractor.Extract(doc, id, needsScaling: true, work);
            var scaled = Path.Combine(work, "scaled.jpg");
            using (var image = new MagickImage(extracted.Path))
            {
                image.Resize(new MagickGeometry(100, 75) { IgnoreAspectRatio = true });
                image.Write(scaled, MagickFormat.Jpeg);
            }
            replacement = PdfImageEncoder.Encode(doc, id, scaled, extracted, (0.5, 0.5), ResampleFilter.Bicubic, DataDir).Image;
        }

        PdfRewriter.Write(pdf, Out(), Replace(id, replacement));

        AssertValidStructure(Out());
        AssertRawSame(pdf, Out(), except: id.Number);
        using var document = PdfDocument.Open(Out());
        var drawnImage = Assert.Single(document.GetPage(1).GetImages());
        Assert.Equal((100, 75), (drawnImage.WidthInSamples, drawnImage.HeightInSamples));
        var drawn = Assert.Single(PdfImageScanner.Scan(Out()).Images);
        Assert.Equal(10, drawn.WidthCm, 0.001);
        Assert.Equal(7.5, drawn.HeightCm, 0.001);
        Assert.True(new FileInfo(Out()).Length < new FileInfo(pdf).Length, "the old image data is gone");
    }

    [Fact]
    public void Rewrite_ReplacementLength_IsTheDataLength()
    {
        var pdf = TestPdfs.OnePage(_dir, "one.pdf", Jpeg(), 10, 7.5);
        var id = ImageId(pdf);
        var jpeg = File.ReadAllBytes(Jpeg("n.jpg", 30, 20));

        foreach (var length in new[] { "", "/Length 7", "/Length 3 0 R", "/Length -1" })
        {
            var output = Out($"len{length.Length}.pdf");
            PdfRewriter.Write(pdf, output, Replace(id, JpegStream(jpeg, 30, 20, length)));

            using var document = PdfDocument.Open(output);
            var image = Assert.IsType<StreamToken>(document.Structure.GetObject(new IndirectReference(id.Number, id.Generation)).Data);
            Assert.Equal(jpeg.Length, Assert.IsType<NumericToken>(image.StreamDictionary.Data["Length"]).Int);
            Assert.Equal(jpeg, image.Data.ToArray());
        }
    }

    [Fact]
    public void Rewrite_UnreadableObject_Throws_LeavesNoFile()
    {
        // An object PdfPig cannot read cannot be copied; the rewrite does not guess (the scan still accepts the file).
        var pdf = TestPdfs.WithBrokenObject(_dir, "broken.pdf", Jpeg());

        var ex = Assert.Throws<InvalidDataException>(() => PdfRewriter.Write(pdf, Out(), None));

        Assert.Matches(@"^object \d+ 0 R could not be read", ex.Message);
        Assert.Empty(Directory.GetFiles(OutDir));
    }

    [Fact]
    public void Rewrite_LinearizationDictionary_Dropped_FreeForNextGeneration()
    {
        var number = 0;
        var pdf = TestPdfs.CustomImage(_dir, "lin.pdf", w =>
        {
            number = w.Reserve();
            w.WriteObject(number, "<< /Linearized 1 /L 1000 /H [10 20] /O 3 /E 500 /N 1 /T 900 >>");
            return GrayImage();
        });

        PdfRewriter.Write(pdf, Out(), None);

        Assert.DoesNotContain("/Linearized", RawText(Out()));
        AssertValidStructure(Out());
        var entries = XrefEntries(File.ReadAllBytes(Out()));
        Assert.Equal(('f', 1), (entries[number].Type, entries[number].Generation));
        Assert.Equal(Objects(pdf).Count - 1, Objects(Out()).Count);
    }

    [Fact]
    public void Rewrite_LiteralIdWithCarriageReturn_WrittenAsHex()
    {
        // About 6% of random 16-byte literal IDs hold a 0x0D; /ID needs no exact text, so it is not refused.
        var pdf = TestPdfs.OnePage(_dir, "idcr.pdf", Jpeg(), 10, 7.5);
        var text = Encoding.Latin1.GetString(File.ReadAllBytes(pdf));
        var at = text.LastIndexOf("trailer\n<< ", StringComparison.Ordinal) + "trailer\n<< ".Length;
        File.WriteAllBytes(pdf, Encoding.Latin1.GetBytes(text.Insert(at, "/ID [(a\rb) (c\\rd)] ")));

        PdfRewriter.Write(pdf, Out(), None);

        Assert.Contains(" /ID [<610D62> <630D64>] >>", RawText(Out()));
    }

    [Fact]
    public void Rewrite_Trailer_KeepsRootInfoAndId_DropsTheRest()
    {
        var pdf = TestPdfs.OnePage(_dir, "id.pdf", Jpeg(), 10, 7.5);
        var text = Encoding.Latin1.GetString(File.ReadAllBytes(pdf));
        var at = text.LastIndexOf("trailer\n<< ", StringComparison.Ordinal) + "trailer\n<< ".Length;
        File.WriteAllBytes(pdf, Encoding.Latin1.GetBytes(text.Insert(at, "/ID [<0123456789ABCDEF> (\\200raw)] /Custom 5 ")));

        PdfRewriter.Write(pdf, Out(), None);

        var trailer = Trailer(File.ReadAllBytes(Out()));
        Assert.Equal(["ID", "Info", "Root", "Size"], trailer.Data.Keys.Order(StringComparer.Ordinal));
        var id = Assert.IsType<ArrayToken>(trailer.Data["ID"]);
        Assert.Equal(Convert.FromHexString("0123456789ABCDEF"), Assert.IsType<HexToken>(id.Data[0]).Bytes.ToArray());
        Assert.Equal([0x80, (byte)'r', (byte)'a', (byte)'w'], Assert.IsType<HexToken>(id.Data[1]).Bytes.ToArray());
        Assert.Contains(" /ID [<0123456789ABCDEF> <80726177>] >>", RawText(Out()));
        using var a = PdfDocument.Open(pdf);
        using var b = PdfDocument.Open(Out());
        Assert.Equal(a.Structure.Trailer.Root, b.Structure.Trailer.Root);
        Assert.Equal(a.Structure.Trailer.Info, b.Structure.Trailer.Info);
        Assert.Equal(a.Information.Producer, b.Information.Producer);
    }

    // ---- /ID (ruling Q18) ----

    [Fact]
    public void Rewrite_WithReplacements_SecondIdDeterministic_FirstKept()
    {
        var pdf = WithId(TestPdfs.OnePage(_dir, "id.pdf", Jpeg(), 10, 7.5), "/ID [<00112233445566778899AABBCCDDEEFF> <00112233445566778899AABBCCDDEEFF>] ");
        var id = ImageId(pdf);
        var small = File.ReadAllBytes(Jpeg("s.jpg", 30, 20));
        var other = File.ReadAllBytes(Jpeg("o.jpg", 32, 20));

        PdfRewriter.Write(pdf, Out("a.pdf"), Replace(id, JpegStream(small, 30, 20)));
        PdfRewriter.Write(pdf, Out("b.pdf"), Replace(id, JpegStream(small, 30, 20)));
        PdfRewriter.Write(pdf, Out("c.pdf"), Replace(id, JpegStream(other, 32, 20)));

        var a = Ids(Out("a.pdf"));
        Assert.Equal(Convert.FromHexString("00112233445566778899AABBCCDDEEFF"), a[0]);
        Assert.NotEqual(a[0], a[1]);
        Assert.Equal(16, a[1].Length);
        Assert.Equal(File.ReadAllBytes(Out("a.pdf")), File.ReadAllBytes(Out("b.pdf"))); // reproducible
        Assert.NotEqual(a[1], Ids(Out("c.pdf"))[1]);
        Assert.Equal(a[0], Ids(Out("c.pdf"))[0]);

        // MD5 over the first element, then each replaced object's dictionary (as written) and data, in object order.
        var dictionary = Encoding.ASCII.GetBytes(
            $"<< /Type /XObject /Subtype /Image /Width 30 /Height 20 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length {small.Length} >>");
        Assert.Contains(Encoding.ASCII.GetString(dictionary), RawText(Out("a.pdf")));
        Assert.Equal(System.Security.Cryptography.MD5.HashData([.. a[0], .. dictionary, .. small]), a[1]);
    }

    [Fact]
    public void Rewrite_NoReplacements_IdUnchanged()
    {
        var pdf = WithId(TestPdfs.OnePage(_dir, "id0.pdf", Jpeg(), 10, 7.5), "/ID [<0123456789ABCDEF> <FEDCBA9876543210>] ");

        PdfRewriter.Write(pdf, Out(), None);

        var ids = Ids(Out());
        Assert.Equal(Convert.FromHexString("0123456789ABCDEF"), ids[0]);
        Assert.Equal(Convert.FromHexString("FEDCBA9876543210"), ids[1]);
    }

    // ---- scaled pages ----

    private static readonly PdfPageTransform Uneven = new(1.25, 0.8, 10, -5);

    [Fact]
    public void Write_PageTransform_ScalesBoxesAndDrawing()
    {
        var order = new PageSize(200, 250, 1);
        foreach (var input in new[]
                 {
                     TestPdfs.OnePage(_dir, "one.pdf", Jpeg(), 20, 25),
                     TestPdfs.ChiliLike(_dir, "chili.pdf", Jpeg("c.jpg"), 20, 25, crLineEndings: true), // TrimBox, BleedBox
                     TestPdfs.WithXrefStream(_dir, "xref.pdf", Jpeg("x.jpg"), 20, 25),                 // page in an object stream
                 })
        {
            var output = Out(Path.GetFileName(input));
            var page = Assert.Single(PdfPages.Read(input));
            var plan = PageSizing.Plan(page.Geometry, order, 1);

            PdfRewriter.Write(input, output, None, new Dictionary<PdfObjectId, PdfPageTransform>
            {
                [page.Object] = new(plan.Sx, plan.Sy, plan.Tx, plan.Ty),
            });

            AssertValidStructure(output);
            var scaled = Assert.Single(PdfPages.Read(output));
            Assert.Equal(page.Object, scaled.Object);
            var (before, after) = (page.Geometry.Measured, scaled.Geometry.Measured);
            Assert.Equal(202, Mm(after.X1 - after.X0), 0.01);
            Assert.Equal(252, Mm(after.Y1 - after.Y0), 0.01);
            Assert.Equal((before.X0 + before.X1) / 2, (after.X0 + after.X1) / 2, 0.001); // centred
            Assert.Equal((before.Y0 + before.Y1) / 2, (after.Y0 + after.Y1) / 2, 0.001);
            var dictionary = PageDictionary(output, page.Object);
            foreach (var key in new[] { "MediaBox", "TrimBox", "BleedBox" }.Where(dictionary.Data.ContainsKey))
            {
                var box = Rectangle(dictionary, key);
                Assert.Equal(202, Mm(box[2] - box[0]), 0.01);
                Assert.Equal(252, Mm(box[3] - box[1]), 0.01);
            }
            Assert.False(dictionary.Data.ContainsKey("CropBox"), "no CropBox is invented");

            var image = Assert.Single(PdfImageScanner.Scan(output).Images);
            Assert.Equal(20.2, image.WidthCm, 0.001);
            Assert.Equal(25.2, image.HeightCm, 0.001);
            AssertRawSame(input, output, except: page.Object.Number);
        }
    }

    [Fact]
    public void Write_InheritedMediaBox_WrittenOnThePage()
    {
        var pdf = TestPdfs.Bodies(_dir, "inherited.pdf",
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 400 300] /CropBox [10 10 390 290] /Rotate 90 >>",
            "<< /Type /Page /Parent 2 0 R /UserUnit 2 /Resources << >> /Contents 4 0 R >>",
            TestPdfs.StreamBody("", "0 0 1 rg 50 50 100 100 re f"));

        PdfRewriter.Write(pdf, Out(), None, new Dictionary<PdfObjectId, PdfPageTransform> { [new(3, 0)] = Uneven });

        AssertValidStructure(Out());
        var page = PageDictionary(Out(), new(3, 0));
        Assert.Equal(new double[] { 10, -5, 510, 235 }, Rectangle(page, "MediaBox"));
        Assert.Equal(new double[] { 22.5, 3, 497.5, 227 }, Rectangle(page, "CropBox"));
        Assert.False(page.Data.ContainsKey("Rotate"), "/Rotate stays inherited");
        Assert.Equal(2, Int(page, "UserUnit"));
        Assert.Equal(3, AssertRawSame(pdf, Out(), except: [3])); // the page tree keeps its own boxes
        var geometry = Assert.Single(PdfPages.Read(Out())).Geometry;
        Assert.Equal(new PageBox(22.5, 3, 497.5, 227), geometry.Measured);
        Assert.Equal(90, geometry.Rotate);
        Assert.Equal(2, geometry.UserUnit);
        using var document = PdfDocument.Open(Out());
        Assert.Equal(new PdfRectangle(10, -5, 510, 235), document.GetPage(1).MediaBox.Bounds);
    }

    [Fact]
    public void Write_ContentsArray_And_NoContents()
    {
        var pdf = TestPdfs.Bodies(_dir, "contents.pdf",
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R 4 0 R 10 0 R] /Count 3 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 300] /Resources << /Font << /F1 5 0 R >> /XObject << /Im0 6 0 R >> >> " +
            "/Contents [7 0 R 8 0 R] >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Resources << >> >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            TestPdfs.StreamBody("/Type /XObject /Subtype /Image /Width 2 /Height 2 /ColorSpace /DeviceGray /BitsPerComponent 8",
                "\u0000P ÿ"),
            TestPdfs.StreamBody("", "BT /F1 12 Tf 100 100 Td (Hi) Tj ET"),
            TestPdfs.StreamBody("", "q 50 0 0 40 200 150 cm /Im0 Do Q"),
            "[8 0 R]",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 300] /Resources << /XObject << /Im0 6 0 R >> >> /Contents 9 0 R >>");
        var centred = new PdfPageTransform(2, 2, -100, -100);

        PdfRewriter.Write(pdf, Out(), None, new Dictionary<PdfObjectId, PdfPageTransform>
        {
            [new(3, 0)] = Uneven,
            [new(4, 0)] = centred,
            [new(10, 0)] = Uneven,
        });

        AssertValidStructure(Out());
        // New objects after the highest number (10): per page with content its drawing as a form, then the stream that
        // draws it, in page object order. The page without content gets neither.
        var objects = Objects(Out());
        var input = Objects(pdf);
        Assert.Equal(14, objects.Keys.Max(r => r.ObjectNumber));
        var page3 = PageDictionary(Out(), new(3, 0));
        Assert.Equal(new IndirectReference(12, 0), Assert.IsType<IndirectReferenceToken>(page3.Data["Contents"]).Data);
        AssertDrawsForm(page3, "IlluxPage", new(11, 0));
        Assert.Equal("q 1.25 0 0 0.8 10 -5 cm /IlluxPage Do Q", Data(objects[new(12, 0)]));
        // Two content streams: decoded, joined by a line feed and Flate-encoded; the page's own resources go with them.
        var form3 = Assert.IsType<StreamToken>(objects[new(11, 0)]);
        AssertForm(form3, [0, 0, 400, 300]);
        AssertSame(((DictionaryToken)input[new(3, 0)]).Data["Resources"], form3.StreamDictionary.Data["Resources"], "the form's resources");
        Assert.Equal("FlateDecode", Assert.IsType<NameToken>(form3.StreamDictionary.Data["Filter"]).Data);
        Assert.Equal("BT /F1 12 Tf 100 100 Td (Hi) Tj ET\nq 50 0 0 40 200 150 cm /Im0 Do Q", Inflated(form3));

        var page4 = PageDictionary(Out(), new(4, 0));
        Assert.False(page4.Data.ContainsKey("Contents"), "a page without content gets no stream");
        AssertSame(((DictionaryToken)input[new(4, 0)]).Data["Resources"], page4.Data["Resources"], "page 2's resources");

        // One content stream (through an indirect array of one): its data copied as it is, without a filter.
        var page10 = PageDictionary(Out(), new(10, 0));
        Assert.Equal(new IndirectReference(14, 0), Assert.IsType<IndirectReferenceToken>(page10.Data["Contents"]).Data);
        AssertDrawsForm(page10, "IlluxPage", new(13, 0));
        var form10 = Assert.IsType<StreamToken>(objects[new(13, 0)]);
        AssertForm(form10, [0, 0, 400, 300]);
        Assert.False(form10.StreamDictionary.Data.ContainsKey("Filter"));
        Assert.Equal("q 50 0 0 40 200 150 cm /Im0 Do Q", Data(form10));
        Assert.Equal(7, AssertRawSame(pdf, Out(), except: [3, 4, 10]));

        using var before = PdfDocument.Open(pdf);
        using var after = PdfDocument.Open(Out());
        Assert.Equal(3, after.NumberOfPages);
        // PdfPig measures from the page box's lower-left corner, which (0 0 before) the transform moved to (10, -5) with
        // the drawing: there a point p of the page is now at (1.25 x, 0.8 y).
        Assert.Equal(new PdfRectangle(10, -5, 510, 235), after.GetPage(1).MediaBox.Bounds);
        var letter = Assert.Single(before.GetPage(1).Letters, l => l.Value == "H");
        var moved = Assert.Single(after.GetPage(1).Letters, l => l.Value == "H");
        Assert.Equal(1.25 * letter.StartBaseLine.X, moved.StartBaseLine.X, 1e-6);
        Assert.Equal(0.8 * letter.StartBaseLine.Y, moved.StartBaseLine.Y, 1e-6);
        foreach (var number in new[] { 1, 3 })
        {
            var image = Assert.Single(before.GetPage(number).GetImages()).BoundingBox;
            var scaled = Assert.Single(after.GetPage(number).GetImages()).BoundingBox;
            Assert.Equal(1.25 * image.Left, scaled.Left, 1e-6);
            Assert.Equal(0.8 * image.Bottom, scaled.Bottom, 1e-6);
            Assert.Equal(1.25 * image.Width, scaled.Width, 1e-6);
            Assert.Equal(0.8 * image.Height, scaled.Height, 1e-6);
        }
        Assert.Empty(after.GetPage(2).Letters);
        Assert.Equal(new PdfRectangle(-100, -100, 300, 300), after.GetPage(2).MediaBox.Bounds);
        var drawn = Assert.Single(PdfImageScanner.Scan(Out()).Images);
        Assert.False(drawn.DifferentSizes);
        Assert.Equal(1.25 * 50 / PointsPerCm, drawn.WidthCm, 1e-6);
        Assert.Equal(0.8 * 40 / PointsPerCm, drawn.HeightCm, 1e-6);
    }

    [Fact]
    public void Write_AnnotationRectMoves()
    {
        var pdf = TestPdfs.Bodies(_dir, "annots.pdf",
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R 6 0 R] /Count 2 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 300] /Resources << >> /Contents 5 0 R " +
            "/Annots [4 0 R << /Type /Annot /Subtype /Square /Rect [300 200 250 180] >>] >>",
            "<< /Type /Annot /Subtype /Link /Rect [100 100 200 150] /Border [0 0 0] /A << /S /URI /URI (https://example.com) >> >>",
            TestPdfs.StreamBody("", "0 0 1 rg 100 100 100 50 re f"),
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 300] /Resources << >> /Annots 7 0 R >>",
            "[8 0 R << /Type /Annot /Subtype /Text /Rect [10 10 30 30] >>]",
            "<< /Type /Annot /Subtype /Link /Rect [0 0 10 10] >>");

        PdfRewriter.Write(pdf, Out(), None, new Dictionary<PdfObjectId, PdfPageTransform>
        {
            [new(3, 0)] = Uneven,
            [new(6, 0)] = Uneven,
        });

        AssertValidStructure(Out());
        var objects = Objects(Out());
        var link = Assert.IsType<DictionaryToken>(objects[new(4, 0)]);
        Assert.Equal(new double[] { 135, 75, 260, 115 }, Rectangle(link, "Rect"));
        AssertSame(((DictionaryToken)Objects(pdf)[new(4, 0)]).Data["A"], link.Data["A"], "the link's action");
        var annots = Assert.IsType<ArrayToken>(PageDictionary(Out(), new(3, 0)).Data["Annots"]);
        Assert.Equal(new IndirectReference(4, 0), Assert.IsType<IndirectReferenceToken>(annots.Data[0]).Data);
        Assert.Equal(new double[] { 322.5, 139, 385, 155 }, Rectangle(Assert.IsType<DictionaryToken>(annots.Data[1]), "Rect")); // put in order
        // An indirect /Annots array is written again in its own object, its indirect annotation too.
        Assert.Equal(new IndirectReference(7, 0),
            Assert.IsType<IndirectReferenceToken>(PageDictionary(Out(), new(6, 0)).Data["Annots"]).Data);
        var array = Assert.IsType<ArrayToken>(objects[new(7, 0)]);
        Assert.Equal(new IndirectReference(8, 0), Assert.IsType<IndirectReferenceToken>(array.Data[0]).Data);
        Assert.Equal(new double[] { 22.5, 3, 47.5, 19 }, Rectangle(Assert.IsType<DictionaryToken>(array.Data[1]), "Rect"));
        Assert.Equal(new double[] { 10, -5, 22.5, 3 }, Rectangle(Assert.IsType<DictionaryToken>(objects[new(8, 0)]), "Rect"));
        Assert.Equal(3, AssertRawSame(pdf, Out(), except: [3, 4, 6, 7, 8]));
        using var document = PdfDocument.Open(Out());
        Assert.Equal(2, document.GetPage(1).GetAnnotations().Count());
        Assert.Equal(2, document.GetPage(2).GetAnnotations().Count());
    }

    [Fact]
    public void Scale_WithBox_AllBoxesAreTheBox_NoArtBox()
    {
        // A wallpaper cut: the page gets one box for all four, given (rounded to six decimals), not transformed.
        var pdf = TestPdfs.Bodies(_dir, "boxes.pdf",
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 400 300] >>",
            "<< /Type /Page /Parent 2 0 R /CropBox [1 2 399 298] /BleedBox [3 4 397 296] /TrimBox [10 10 390 290] " +
            "/ArtBox [20 20 380 280] /Resources << >> /Contents 4 0 R " +
            "/Annots [<< /Type /Annot /Subtype /Square /Rect [300 200 250 180] >>] >>",
            TestPdfs.StreamBody("", "0 0 1 rg 100 100 100 50 re f"));
        var box = new PageBox(0, 0, 232.44094488188978, 119.05511811023622);

        PdfRewriter.Write(pdf, Out(), None, new Dictionary<PdfObjectId, PdfPageTransform> { [new(3, 0)] = Uneven with { Box = box } });

        AssertValidStructure(Out());
        var page = PageDictionary(Out(), new(3, 0));
        foreach (var key in new[] { "MediaBox", "CropBox", "TrimBox", "BleedBox" })
            Assert.Equal(new double[] { 0, 0, 232.440945, 119.055118 }, Rectangle(page, key));
        Assert.False(page.Data.ContainsKey("ArtBox"), "the ArtBox is removed");
        // The drawing and the annotations as for any scaled page.
        var objects = Objects(Out());
        Assert.Equal("q 1.25 0 0 0.8 10 -5 cm /IlluxPage Do Q", Data(objects[Assert.IsType<IndirectReferenceToken>(page.Data["Contents"]).Data]));
        AssertDrawsForm(page, "IlluxPage", new(5, 0));
        var form = Assert.IsType<StreamToken>(objects[new(5, 0)]);
        AssertForm(form, [0, 0, 400, 300]);
        Assert.Equal("0 0 1 rg 100 100 100 50 re f", Data(form));
        var annots = Assert.IsType<ArrayToken>(page.Data["Annots"]);
        Assert.Equal(new double[] { 322.5, 139, 385, 155 }, Rectangle(Assert.IsType<DictionaryToken>(annots.Data[0]), "Rect"));
        Assert.Equal(3, AssertRawSame(pdf, Out(), except: [3])); // the page tree keeps its own MediaBox
        Assert.Equal(new PageBox(0, 0, 232.440945, 119.055118), Assert.Single(PdfPages.Read(Out())).Geometry.Measured);
        using var document = PdfDocument.Open(Out());
        Assert.Equal(new PdfRectangle(0, 0, 232.440945, 119.055118), document.GetPage(1).MediaBox.Bounds);
    }

    [Fact]
    public void Scale_WithBadBox_Throws_LeavesNoFile()
    {
        var pdf = TestPdfs.OnePage(_dir, "one.pdf", Jpeg(), 10, 7.5);
        var page = Assert.Single(PdfPages.Read(pdf)).Object;

        foreach (var bad in new[] { new PageBox(0, 0, 0, 100), new PageBox(0, 0, 100, 0.0000004), new PageBox(0, 0, double.NaN, 100),
                     new PageBox(0, 0, 100, double.PositiveInfinity), new PageBox(10, 0, 5, 100) })
        {
            Assert.Throws<ArgumentException>(() => PdfRewriter.Write(pdf, Out(), None,
                new Dictionary<PdfObjectId, PdfPageTransform> { [page] = Uneven with { Box = bad } }));
            Assert.Empty(Directory.GetFiles(OutDir));
        }
    }

    [Fact]
    public void Write_PatternFill_DrawnFromInsideTheForm()
    {
        // A gradient as a page-level pattern fill (as Skia, Cairo, Word or Canva write them). A pattern used in a page's
        // own content is placed in the page's default space, so a "cm" there would not scale it (ISO 32000-1, 8.7.2);
        // used inside a form it is placed in the form's space and scales with everything else.
        const string Content = "/Pattern cs /P0 scn 50 50 100 100 re f";
        var pdf = TestPdfs.Bodies(_dir, "pattern.pdf",
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 300] /Group << /S /Transparency /CS /DeviceRGB >> " +
            "/Resources << /Pattern << /P0 5 0 R >> >> /Contents 4 0 R >>",
            TestPdfs.StreamBody("", Content),
            "<< /PatternType 2 /Shading << /ShadingType 2 /ColorSpace /DeviceRGB /Coords [50 0 150 0] " +
            "/Function << /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [0 0 1] /N 1 >> >> >>");

        PdfRewriter.Write(pdf, Out(), None, new Dictionary<PdfObjectId, PdfPageTransform> { [new(3, 0)] = Uneven });

        AssertValidStructure(Out());
        var objects = Objects(Out());
        var page = PageDictionary(Out(), new(3, 0));
        // The page's own content only draws the form; it has no pattern of its own any more.
        Assert.Equal("q 1.25 0 0 0.8 10 -5 cm /IlluxPage Do Q", Data(objects[Assert.IsType<IndirectReferenceToken>(page.Data["Contents"]).Data]));
        AssertDrawsForm(page, "IlluxPage", new(6, 0));
        Assert.Equal("Transparency", Assert.IsType<NameToken>(Assert.IsType<DictionaryToken>(page.Data["Group"]).Data["S"]).Data);
        // The form paints with the pattern from its own resources: the page's.
        var form = Assert.IsType<StreamToken>(objects[new(6, 0)]);
        AssertForm(form, [0, 0, 400, 300]);
        Assert.Equal(Content, Data(form));
        var patterns = Assert.IsType<DictionaryToken>(Assert.IsType<DictionaryToken>(form.StreamDictionary.Data["Resources"]).Data["Pattern"]);
        Assert.Equal(new IndirectReference(5, 0), Assert.IsType<IndirectReferenceToken>(patterns.Data["P0"]).Data);
        Assert.Equal(4, AssertRawSame(pdf, Out(), except: [3]));
        using var document = PdfDocument.Open(Out());
        Assert.Equal(new PdfRectangle(10, -5, 510, 235), document.GetPage(1).MediaBox.Bounds);
    }

    [Fact]
    public void Write_OneFlateContentStream_CopiedRaw_WithItsFilterAndInheritedResources()
    {
        var data = Encoding.Latin1.GetString(TestPdfs.Deflate("BT /F1 12 Tf 100 100 Td (Hi) Tj ET"u8.ToArray()));
        var pdf = TestPdfs.Bodies(_dir, "flate.pdf",
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 /Resources 5 0 R /MediaBox [0 0 595.276 841.89] >>",
            "<< /Type /Page /Parent 2 0 R /Contents [4 0 R] >>",
            TestPdfs.StreamBody("/Filter [/FlateDecode] /DecodeParms [<< /Columns 1 >>]", data),
            "<< /Font << /F1 6 0 R /IlluxPage 6 0 R >> /XObject << /IlluxPage 7 0 R >> >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            TestPdfs.StreamBody("/Type /XObject /Subtype /Form /BBox [0 0 1 1]", ""));

        PdfRewriter.Write(pdf, Out(), None, new Dictionary<PdfObjectId, PdfPageTransform> { [new(3, 0)] = Uneven });

        AssertValidStructure(Out());
        var objects = Objects(Out());
        var input = (StreamToken)Objects(pdf)[new(4, 0)];
        var page = PageDictionary(Out(), new(3, 0));
        // "IlluxPage" is taken in the inherited resources' /XObject: the form is drawn as "IlluxPage1".
        AssertDrawsForm(page, "IlluxPage1", new(8, 0));
        Assert.Equal("q 1.25 0 0 0.8 10 -5 cm /IlluxPage1 Do Q", Data(objects[new(9, 0)]));
        var form = Assert.IsType<StreamToken>(objects[new(8, 0)]);
        AssertForm(form, [0, 0, 595.276, 841.89]);
        Assert.Equal(input.Data.ToArray(), form.Data.ToArray()); // copied as it is, not decoded
        AssertSame(input.StreamDictionary.Data["Filter"], form.StreamDictionary.Data["Filter"], "the filter");
        AssertSame(input.StreamDictionary.Data["DecodeParms"], form.StreamDictionary.Data["DecodeParms"], "the decode parameters");
        Assert.Equal(new IndirectReference(5, 0), Assert.IsType<IndirectReferenceToken>(form.StreamDictionary.Data["Resources"]).Data);
        Assert.Equal(6, AssertRawSame(pdf, Out(), except: [3]));

        using var before = PdfDocument.Open(pdf);
        using var after = PdfDocument.Open(Out());
        var letter = Assert.Single(before.GetPage(1).Letters, l => l.Value == "H");
        var moved = Assert.Single(after.GetPage(1).Letters, l => l.Value == "H");
        Assert.Equal(1.25 * letter.StartBaseLine.X, moved.StartBaseLine.X, 1e-6);
        Assert.Equal(0.8 * letter.StartBaseLine.Y, moved.StartBaseLine.Y, 1e-6);
    }

    [Fact]
    public void Write_SeveralContentStreams_DecodedAndJoined()
    {
        string Flate(string text) => Encoding.Latin1.GetString(TestPdfs.Deflate(Encoding.Latin1.GetBytes(text)));
        var pdf = TestPdfs.Bodies(_dir, "several.pdf",
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 300] /Resources << /Font << /F1 7 0 R >> >> /Contents 4 0 R >>",
            "[5 0 R 6 0 R 8 0 R]",
            TestPdfs.StreamBody("/Filter /FlateDecode", Flate("q BT /F1 12 Tf")),
            TestPdfs.StreamBody("", "100 100 Td (Hi) Tj"),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            // A check value followed by white-space that /Length counts, and /DecodeParms without a predictor.
            TestPdfs.StreamBody("/Filter [/FlateDecode] /DecodeParms << /Predictor 1 >>", Flate("ET Q") + "\r\n"));

        PdfRewriter.Write(pdf, Out(), None, new Dictionary<PdfObjectId, PdfPageTransform> { [new(3, 0)] = Uneven });

        AssertValidStructure(Out());
        var form = Assert.IsType<StreamToken>(Objects(Out())[new(9, 0)]);
        Assert.Equal("FlateDecode", Assert.IsType<NameToken>(form.StreamDictionary.Data["Filter"]).Data);
        Assert.False(form.StreamDictionary.Data.ContainsKey("DecodeParms"));
        Assert.Equal("q BT /F1 12 Tf\n100 100 Td (Hi) Tj\nET Q", Inflated(form));
        using var after = PdfDocument.Open(Out());
        Assert.Equal(1.25 * 100, Assert.Single(after.GetPage(1).Letters, l => l.Value == "H").StartBaseLine.X, 1e-6);
    }

    [Theory]
    [InlineData("hex")]
    [InlineData("truncated")]
    [InlineData("damaged")]
    [InlineData("predictor")]
    [InlineData("external")]
    [InlineData("not a stream")]
    public void Write_ContentThatCannotBeDrawnExactly_Refused_LeavesNoFile(string kind)
    {
        var flate = TestPdfs.Deflate(Encoding.ASCII.GetBytes(string.Join(' ', Enumerable.Repeat("0 0 1 rg 10 10 20 20 re f", 50))));
        var second = kind switch
        {
            "hex" => TestPdfs.StreamBody("/Filter /ASCIIHexDecode", "3020302031207267>"),
            "truncated" => TestPdfs.StreamBody("/Filter /FlateDecode", Encoding.Latin1.GetString(flate[..(flate.Length / 2)])),
            "damaged" => TestPdfs.StreamBody("/Filter /FlateDecode", Encoding.Latin1.GetString([.. flate[..^1], (byte)(flate[^1] ^ 1)])),
            "predictor" => TestPdfs.StreamBody("/Filter /FlateDecode /DecodeParms << /Predictor 12 /Columns 4 >>", Encoding.Latin1.GetString(flate)),
            "external" => TestPdfs.StreamBody("/F (content.txt)", ""),
            _ => "<< /Not /AStream >>",
        };
        var pdf = TestPdfs.Bodies(_dir, "bad.pdf",
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 300] /Resources << >> /Contents [4 0 R 5 0 R] >>",
            TestPdfs.StreamBody("", "0 0 1 rg"),
            second);

        var ex = Assert.Throws<InvalidDataException>(() =>
            PdfRewriter.Write(pdf, Out(), None, new Dictionary<PdfObjectId, PdfPageTransform> { [new(3, 0)] = Uneven }));

        Assert.StartsWith("page object 3 0 R: its content stream 2 ", ex.Message);
        Assert.Empty(Directory.GetFiles(OutDir));
        // Without scaling the file is written as before: its objects copied byte for byte, the broken content stream too.
        // That copy goes outside "out", so CI's qpdf check (which rightly warns about the broken stream) does not see it.
        var copy = Path.Combine(_dir, "copy.pdf");
        PdfRewriter.Write(pdf, copy, None);
        AssertValidStructure(copy);
        AssertRawSame(pdf, copy);
    }

    [Fact]
    public void Write_TrailerSize_ImpossibleRefused_OtherwiseNumbersStartAtIt()
    {
        string WithSize(string name, long size)
        {
            var pdf = TestPdfs.OnePage(_dir, name, Jpeg(), 10, 7.5);
            var text = RawText(pdf);
            var at = text.LastIndexOf("trailer\n<< /Size ", StringComparison.Ordinal) + "trailer\n<< /Size ".Length;
            var end = text.IndexOf(' ', at);
            File.WriteAllBytes(pdf, Encoding.Latin1.GetBytes(text[..at] + size.ToString(CultureInfo.InvariantCulture) + text[end..]));
            return pdf;
        }
        var highest = Objects(TestPdfs.OnePage(_dir, "plain.pdf", Jpeg(), 10, 7.5)).Keys.Max(r => r.ObjectNumber);

        foreach (var (size, message) in new[]
                 {
                     (8_388_608L, "trailer /Size 8388608 is above the PDF limit of 8388607 objects"),
                     (int.MaxValue, $"trailer /Size {int.MaxValue} is above the PDF limit of 8388607 objects"),
                     (highest + 100_001, $"trailer /Size {highest + 100_001} is far above the highest object number {highest}"),
                 })
        {
            var pdf = WithSize($"size-{size}.pdf", size);
            var page = Assert.Single(PdfPages.Read(pdf)).Object;
            var ex = Assert.Throws<InvalidDataException>(() =>
                PdfRewriter.Write(pdf, Out(), None, new Dictionary<PdfObjectId, PdfPageTransform> { [page] = Uneven }));
            Assert.Equal(message, ex.Message);
            Assert.Empty(Directory.GetFiles(OutDir));
        }

        // At most 100,000 above: accepted, and the new objects are numbered from /Size.
        var fine = WithSize("fine.pdf", highest + 100_000);
        PdfRewriter.Write(fine, Out(), None, new Dictionary<PdfObjectId, PdfPageTransform> { [Assert.Single(PdfPages.Read(fine)).Object] = Uneven });
        AssertValidStructure(Out());
        Assert.Equal(highest + 100_001, Objects(Out()).Keys.Max(r => r.ObjectNumber));
    }

    [Fact]
    public void Write_Transform_SixDecimals_SameForDrawingAndBoxes()
    {
        var pdf = TestPdfs.Bodies(_dir, "precise.pdf",
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 300] /Resources << >> /Contents 4 0 R >>",
            TestPdfs.StreamBody("", "0 0 1 rg 50 50 100 100 re f"));

        PdfRewriter.Write(pdf, Out(), None, new Dictionary<PdfObjectId, PdfPageTransform>
        {
            [new(3, 0)] = new(1.23456789, 0.9876544999, -0.0000001, 2.0000006),
        });

        // Rounded once (no "-0"); the boxes come from the same rounded transform: 1.234568 × 400, 0.987654 × 300 + 2.000001.
        var objects = Objects(Out());
        Assert.Equal("q 1.234568 0 0 0.987654 0 2.000001 cm /IlluxPage Do Q", Data(objects[new(6, 0)]));
        Assert.Equal([0, 2.000001, 493.8272, 298.296201], Rectangle(PageDictionary(Out(), new(3, 0)), "MediaBox"));
    }

    [Fact]
    public void Write_PagesAndImageReplacements_Together()
    {
        var pdf = TestPdfs.OnePage(_dir, "one.pdf", Jpeg(), 20, 25);
        var id = ImageId(pdf);
        var page = Assert.Single(PdfPages.Read(pdf));
        var plan = PageSizing.Plan(page.Geometry, new PageSize(200, 250, 1), 1);
        var newJpeg = File.ReadAllBytes(Jpeg("new.jpg", 30, 20));

        PdfRewriter.Write(pdf, Out(), Replace(id, JpegStream(newJpeg, 30, 20)),
            new Dictionary<PdfObjectId, PdfPageTransform> { [page.Object] = new(plan.Sx, plan.Sy, plan.Tx, plan.Ty) });

        AssertValidStructure(Out());
        using (var document = PdfDocument.Open(Out()))
            Assert.Equal(newJpeg, Assert.Single(document.GetPage(1).GetImages()).RawBytes.ToArray());
        var image = Assert.Single(PdfImageScanner.Scan(Out()).Images);
        Assert.Equal(id, image.Image);
        Assert.Equal(20.2, image.WidthCm, 0.001);
        Assert.Equal(25.2, image.HeightCm, 0.001);
        var box = Assert.Single(PdfPages.Read(Out())).Geometry.Measured;
        Assert.Equal(202, Mm(box.X1 - box.X0), 0.01);
        Assert.Equal(252, Mm(box.Y1 - box.Y0), 0.01);
    }

    [Fact]
    public void Write_NoPages_UnchangedBehaviour()
    {
        var pdf = WithId(TestPdfs.OnePage(_dir, "id.pdf", Jpeg(), 10, 7.5), "/ID [<0123456789ABCDEF> <FEDCBA9876543210>] ");
        var id = ImageId(pdf);
        var replacements = Replace(id, JpegStream(File.ReadAllBytes(Jpeg("n.jpg", 30, 20)), 30, 20));

        foreach (var (name, given) in new[] { ("none", None), ("one", replacements) })
        {
            PdfRewriter.Write(pdf, Out($"{name}-omitted.pdf"), given);
            PdfRewriter.Write(pdf, Out($"{name}-null.pdf"), given, null);
            PdfRewriter.Write(pdf, Out($"{name}-empty.pdf"), given, new Dictionary<PdfObjectId, PdfPageTransform>());

            var expected = File.ReadAllBytes(Out($"{name}-omitted.pdf"));
            Assert.Equal(expected, File.ReadAllBytes(Out($"{name}-null.pdf")));
            Assert.Equal(expected, File.ReadAllBytes(Out($"{name}-empty.pdf")));
        }
        Assert.Equal(Convert.FromHexString("FEDCBA9876543210"), Ids(Out("none-empty.pdf"))[1]);
    }

    [Fact]
    public void Write_Pages_SecondIdFromPagesAndNewObjects()
    {
        var pdf = WithId(TestPdfs.OnePage(_dir, "id.pdf", Jpeg(), 10, 7.5), "/ID [<00112233445566778899AABBCCDDEEFF> <00112233445566778899AABBCCDDEEFF>] ");
        var page = Assert.Single(PdfPages.Read(pdf)).Object;
        var pages = new Dictionary<PdfObjectId, PdfPageTransform> { [page] = Uneven };

        PdfRewriter.Write(pdf, Out("a.pdf"), None, pages);
        PdfRewriter.Write(pdf, Out("b.pdf"), None, pages);
        PdfRewriter.Write(pdf, Out("c.pdf"), None, new Dictionary<PdfObjectId, PdfPageTransform> { [page] = Uneven with { Tx = 11 } });

        Assert.Equal(File.ReadAllBytes(Out("a.pdf")), File.ReadAllBytes(Out("b.pdf"))); // reproducible
        var a = Ids(Out("a.pdf"));
        Assert.Equal(Convert.FromHexString("00112233445566778899AABBCCDDEEFF"), a[0]);
        Assert.NotEqual(a[0], a[1]);
        Assert.NotEqual(a[1], Ids(Out("c.pdf"))[1]);
        // MD5 over the first element, then the page's dictionary as written, then each new stream's dictionary and data
        // (the form, then the stream that draws it).
        var raw = RawText(Out("a.pdf"));
        var body = Regex.Match(raw, $@"\n{page.Number} 0 obj\n(.*?)\nendobj\n", RegexOptions.Singleline).Groups[1].Value;
        var highest = Objects(Out("a.pdf")).Keys.Max(r => r.ObjectNumber);
        var (formDictionary, formData) = RawStream(raw, highest - 1);
        Assert.Contains("/Subtype /Form", formDictionary);
        const string Draw = "q 1.25 0 0 0.8 10 -5 cm /IlluxPage Do Q";
        Assert.Equal(($"<< /Length {Draw.Length} >>", Draw), RawStream(raw, highest));
        var expected = Encoding.Latin1.GetBytes(body + formDictionary + formData + $"<< /Length {Draw.Length} >>" + Draw);
        Assert.Equal(System.Security.Cryptography.MD5.HashData([.. a[0], .. expected]), a[1]);
    }

    [Fact]
    public void Write_Pages_InvalidArguments_Throw_LeaveNoFile()
    {
        var pdf = TestPdfs.OnePage(_dir, "one.pdf", Jpeg(), 10, 7.5);
        var page = Assert.Single(PdfPages.Read(pdf)).Object;
        var image = ImageId(pdf);

        void Fails(IReadOnlyDictionary<PdfObjectId, PdfImageStream> replacements, PdfObjectId id, PdfPageTransform? transform)
        {
            Assert.Throws<ArgumentException>(() => PdfRewriter.Write(pdf, Out(), replacements,
                new Dictionary<PdfObjectId, PdfPageTransform> { [id] = transform! }));
            Assert.Empty(Directory.GetFiles(OutDir));
        }

        Fails(None, new PdfObjectId(999, 0), Uneven);         // no such object
        Fails(None, page with { Generation = 1 }, Uneven);
        Fails(None, image, Uneven);                             // not a page
        Fails(None, page, null);
        foreach (var bad in new[] { Uneven with { Sx = 0 }, Uneven with { Sy = -1 }, Uneven with { Sx = double.NaN },
                     Uneven with { Tx = double.PositiveInfinity }, Uneven with { Ty = double.NaN }, Uneven with { Sy = 0.0000004 } })
            Fails(None, page, bad);
        Fails(Replace(page, JpegStream(File.ReadAllBytes(Jpeg("n.jpg", 30, 20)), 30, 20)), page, Uneven); // replaced and scaled
    }

    /// <summary>A new stream object as written: its dictionary and its data (Latin-1).</summary>
    private static (string Dictionary, string Data) RawStream(string raw, long number)
    {
        var match = Regex.Match(raw, $@"\n{number} 0 obj\n(<<.*?>>)\nstream\n(.*?)\nendstream\nendobj\n", RegexOptions.Singleline);
        Assert.True(match.Success, $"no stream object {number}");
        return (match.Groups[1].Value, match.Groups[2].Value);
    }

    /// <summary>The page's resources are exactly <c>&lt;&lt; /XObject &lt;&lt; /name form &gt;&gt; &gt;&gt;</c>.</summary>
    private static void AssertDrawsForm(DictionaryToken page, string name, IndirectReference form)
    {
        var resources = Assert.IsType<DictionaryToken>(page.Data["Resources"]);
        Assert.Equal(["XObject"], resources.Data.Keys);
        var xobjects = Assert.IsType<DictionaryToken>(resources.Data["XObject"]);
        Assert.Equal([name], xobjects.Data.Keys);
        Assert.Equal(form, Assert.IsType<IndirectReferenceToken>(xobjects.Data[name]).Data);
    }

    /// <summary>A form XObject with the given (unscaled) BBox, and no <c>/Group</c> or <c>/Matrix</c>.</summary>
    private static void AssertForm(StreamToken form, double[] bbox)
    {
        var entries = form.StreamDictionary.Data;
        Assert.Equal("XObject", Assert.IsType<NameToken>(entries["Type"]).Data);
        Assert.Equal("Form", Assert.IsType<NameToken>(entries["Subtype"]).Data);
        Assert.Equal(bbox, Rectangle(form.StreamDictionary, "BBox"));
        Assert.False(entries.ContainsKey("Group"));
        Assert.False(entries.ContainsKey("Matrix"));
    }

    /// <summary>The data of a FlateDecode stream, decoded (Latin-1).</summary>
    private static string Inflated(StreamToken stream)
    {
        using var zlib = new System.IO.Compression.ZLibStream(new MemoryStream(stream.Data.ToArray()), System.IO.Compression.CompressionMode.Decompress);
        using var output = new MemoryStream();
        zlib.CopyTo(output);
        return Encoding.Latin1.GetString(output.ToArray());
    }

    private const double PointsPerCm = 72 / 2.54;

    private static double Mm(double points) => points * 25.4 / 72;

    private static DictionaryToken PageDictionary(string pdf, PdfObjectId page) =>
        Assert.IsType<DictionaryToken>(Objects(pdf)[new IndirectReference(page.Number, page.Generation)]);

    /// <summary>A rectangle entry's four numbers, as written (not put in order).</summary>
    private static double[] Rectangle(DictionaryToken dictionary, string key) =>
        Assert.IsType<ArrayToken>(dictionary.Data[key]).Data.Select(t => Assert.IsType<NumericToken>(t).Double).ToArray();

    private static string[] References(DictionaryToken dictionary, string key) =>
        Assert.IsType<ArrayToken>(dictionary.Data[key]).Data
            .Select(t => Assert.IsType<IndirectReferenceToken>(t).Data)
            .Select(r => $"{r.ObjectNumber} {r.Generation} R").ToArray();

    private static string Data(IToken stream) => Encoding.Latin1.GetString(Assert.IsType<StreamToken>(stream).Data.Span);

    private static string WithId(string pdf, string id)
    {
        var text = Encoding.Latin1.GetString(File.ReadAllBytes(pdf));
        var at = text.LastIndexOf("trailer\n<< ", StringComparison.Ordinal) + "trailer\n<< ".Length;
        File.WriteAllBytes(pdf, Encoding.Latin1.GetBytes(text.Insert(at, id)));
        return pdf;
    }

    private static List<byte[]> Ids(string pdf) =>
        Assert.IsType<ArrayToken>(Trailer(File.ReadAllBytes(pdf)).Data["ID"]).Data
            .Select(t => Assert.IsType<HexToken>(t).Bytes.ToArray()).ToList();

    // ---- helpers ----

    private static PdfObjectId ImageId(string pdf) => Assert.Single(PdfImageScanner.Scan(pdf).Images).Image;

    private static string RawText(string pdf) => Encoding.Latin1.GetString(File.ReadAllBytes(pdf));

    private static long Key(IndirectReference r) => (r.ObjectNumber << 16) + r.Generation;

    private static int Int(DictionaryToken d, string key) => Assert.IsType<NumericToken>(d.Data[key]).Int;

    /// <summary>Replaces every <paramref name="from"/> by <paramref name="to"/> (same length, so no offset moves).</summary>
    private static string Patch(string pdf, string from, string to, int expected)
    {
        Assert.Equal(from.Length, to.Length);
        var text = RawText(pdf);
        Assert.Equal(expected, Regex.Matches(text, Regex.Escape(from)).Count);
        File.WriteAllBytes(pdf, Encoding.Latin1.GetBytes(text.Replace(from, to, StringComparison.Ordinal)));
        return pdf;
    }

    /// <summary>A DCT image stream for the given JPEG bytes (in a data file), with an optional <c>/Length</c> entry as given.</summary>
    private PdfImageStream JpegStream(byte[] jpeg, int width, int height, string length = "") =>
        new(Encoding.ASCII.GetBytes(
            $"<< /Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /DeviceRGB " +
            $"/BitsPerComponent 8 /Filter /DCTDecode {length} >>"), DataFile(jpeg));

    private static (string Entries, byte[] Data) GrayImage() =>
        ("/Type /XObject /Subtype /Image /Width 2 /Height 2 /ColorSpace /DeviceGray /BitsPerComponent 8", [0, 80, 160, 255]);

    private static bool IsImage(StreamToken s) => s.StreamDictionary.Data.TryGetValue("Subtype", out var t) && t is NameToken { Data: "Image" };

    private static bool IsStructural(IToken token) =>
        token is StreamToken s && s.StreamDictionary.Data.TryGetValue("Type", out var t) && t is NameToken { Data: "ObjStm" or "XRef" };

    /// <summary>Every object the file's cross-reference data lists, as PdfPig reads it.</summary>
    private static Dictionary<IndirectReference, IToken> Objects(string pdf)
    {
        using var document = PdfDocument.Open(pdf);
        return document.Structure.CrossReferenceTable.ObjectOffsets.Keys
            .ToDictionary(r => r, r => document.Structure.GetObject(r).Data);
    }

    /// <summary>
    /// The raw bytes (<c>n g obj</c> … <c>endobj</c>) of every object stored plainly in the file, each located through
    /// the file's own cross-reference data: from its offset to the last <c>endobj</c> before the next object's offset.
    /// </summary>
    private static Dictionary<IndirectReference, byte[]> RawObjects(string pdf)
    {
        var bytes = File.ReadAllBytes(pdf);
        Dictionary<IndirectReference, long> offsets;
        using (var document = PdfDocument.Open(pdf))
        {
            offsets = document.Structure.CrossReferenceTable.ObjectOffsets
                .Where(o => o.Value.Type == XrefEntryType.File)
                .ToDictionary(o => o.Key, o => o.Value.Value1);
        }
        var starts = offsets.Values.Order().Append(bytes.Length).ToList();
        var result = new Dictionary<IndirectReference, byte[]>();
        foreach (var (reference, offset) in offsets)
        {
            var next = starts[starts.IndexOf(offset) + 1];
            var span = bytes.AsSpan((int)offset, (int)(next - offset));
            var end = span.LastIndexOf("endobj"u8);
            Assert.True(end > 0, $"{reference}: no endobj");
            var raw = span[..(end + 6)].ToArray();
            Assert.StartsWith($"{reference.ObjectNumber} {reference.Generation} obj", Encoding.Latin1.GetString(raw));
            result[reference] = raw;
        }
        return result;
    }

    /// <summary>
    /// Every object stored plainly in <paramref name="input"/> (other than <paramref name="except"/> and the dropped
    /// object/xref streams) is in <paramref name="output"/> with the same bytes. Returns how many were compared.
    /// </summary>
    private static int AssertRawSame(string input, string output, long except = -1) => AssertRawSame(input, output, [except]);

    /// <inheritdoc cref="AssertRawSame(string, string, long)"/>
    private static int AssertRawSame(string input, string output, IReadOnlyCollection<long> except)
    {
        var tokens = Objects(input);
        var before = RawObjects(input);
        var after = RawObjects(output);
        var compared = 0;
        foreach (var (reference, raw) in before)
        {
            if (except.Contains(reference.ObjectNumber) || IsStructural(tokens[reference])
                || tokens[reference] is DictionaryToken d && d.Data.ContainsKey("Linearized")) continue;
            Assert.True(after.ContainsKey(reference), $"{reference} is not a plain object in the output");
            Assert.True(raw.AsSpan().SequenceEqual(after[reference]), $"{reference}: the bytes differ");
            compared++;
        }
        return compared;
    }

    /// <summary>Equal tokens: containers entry for entry, strings by their bytes, numbers by value, stream data byte for byte.</summary>
    private static void AssertSame(IToken expected, IToken actual, string where)
    {
        switch (expected)
        {
            case StreamToken s:
                var t = Assert.IsType<StreamToken>(actual);
                AssertSame(s.StreamDictionary, t.StreamDictionary, where);
                Assert.True(s.Data.Span.SequenceEqual(t.Data.Span), $"{where}: stream data differs");
                break;
            case DictionaryToken d:
                var e = Assert.IsType<DictionaryToken>(actual);
                Assert.Equal(d.Data.Keys.Order(StringComparer.Ordinal), e.Data.Keys.Order(StringComparer.Ordinal));
                foreach (var (key, value) in d.Data) AssertSame(value, e.Data[key], $"{where} /{key}");
                break;
            case ArrayToken a:
                var b = Assert.IsType<ArrayToken>(actual);
                Assert.Equal(a.Data.Count, b.Data.Count);
                for (var i = 0; i < a.Data.Count; i++) AssertSame(a.Data[i], b.Data[i], $"{where}[{i}]");
                break;
            case StringToken str:
                Assert.Equal(str.GetBytes(), Assert.IsType<StringToken>(actual).GetBytes());
                break;
            case HexToken hex:
                Assert.Equal(hex.Bytes.ToArray(), Assert.IsType<HexToken>(actual).Bytes.ToArray());
                break;
            case NumericToken n:
                var m = Assert.IsType<NumericToken>(actual);
                Assert.Equal(n.Data, m.Data);
                Assert.Equal(n.Long, m.Long);
                break;
            default:
                Assert.Equal(expected, actual);
                break;
        }
    }

    private readonly record struct XrefEntry(long Field1, int Generation, char Type);

    /// <summary>The classic table at <c>startxref</c>: one subsection from 0, 20-byte entries.</summary>
    private static List<XrefEntry> XrefEntries(byte[] bytes)
    {
        var text = Encoding.Latin1.GetString(bytes);
        var start = long.Parse(Regex.Match(text, @"startxref\n(\d+)\n%%EOF\n$").Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.Equal("xref\n", text.Substring((int)start, 5));
        var header = Regex.Match(text[(int)start..], @"^xref\n0 (\d+)\n");
        Assert.True(header.Success, "one subsection starting at 0");
        var count = int.Parse(header.Groups[1].Value, CultureInfo.InvariantCulture);
        var at = (int)start + header.Length;
        var entries = new List<XrefEntry>();
        for (var i = 0; i < count; i++, at += 20)
        {
            var entry = text.Substring(at, 20);
            Assert.Matches(@"^\d{10} \d{5} [nf]\r\n$", entry);
            entries.Add(new XrefEntry(long.Parse(entry[..10], CultureInfo.InvariantCulture),
                int.Parse(entry[11..16], CultureInfo.InvariantCulture), entry[17]));
        }
        Assert.StartsWith("trailer\n", text[at..]);
        return entries;
    }

    private static DictionaryToken Trailer(byte[] bytes)
    {
        var text = Encoding.Latin1.GetString(bytes);
        var at = text.LastIndexOf("trailer\n", StringComparison.Ordinal) + "trailer\n".Length;
        var scanner = new UglyToad.PdfPig.Tokenization.Scanner.CoreTokenScanner(
            new MemoryInputBytes(bytes.AsMemory(at)), true, new StackDepthGuard(64));
        Assert.True(scanner.MoveNext());
        return Assert.IsType<DictionaryToken>(scanner.CurrentToken);
    }

    /// <summary>
    /// The file's structure as a strict reader needs it: one classic table whose in-use entries point at
    /// <c>n g obj</c>, a linked free list from entry 0 (65535) ending in 0, a trailer with <c>/Size</c> = entries and
    /// no <c>/Prev</c>, <c>/XRefStm</c> or <c>/Encrypt</c>, and on every stream a <c>/Length</c> (direct, or an
    /// indirect one on a copied stream) equal to its data.
    /// </summary>
    private static void AssertValidStructure(string pdf)
    {
        var bytes = File.ReadAllBytes(pdf);
        var text = Encoding.Latin1.GetString(bytes);
        Assert.Single(Regex.Matches(text, @"(?<![a-z])xref\n"));
        Assert.Single(Regex.Matches(text, "%%EOF"));
        var entries = XrefEntries(bytes);

        var free = new List<int>();
        for (var number = 0; number < entries.Count; number++)
        {
            var entry = entries[number];
            if (entry.Type == 'n')
            {
                var head = $"{number} {entry.Generation} obj";
                Assert.Equal(head, text.Substring((int)entry.Field1, head.Length));
                Assert.True(text[(int)entry.Field1 - 1] is '\n' or '\r', $"object {number} starts a line");
            }
            else
            {
                free.Add(number);
            }
        }
        Assert.Equal(0, free[0]);
        Assert.Equal(65535, entries[0].Generation);
        for (var i = 0; i < free.Count; i++)
            Assert.Equal(i + 1 < free.Count ? free[i + 1] : 0, entries[free[i]].Field1);

        var trailer = Trailer(bytes);
        Assert.Equal(entries.Count, Assert.IsType<NumericToken>(trailer.Data["Size"]).Int);
        Assert.IsType<IndirectReferenceToken>(trailer.Data["Root"]);
        foreach (var key in new[] { "Prev", "XRefStm", "Encrypt", "Type", "W", "Index", "Filter", "Length" })
            Assert.False(trailer.Data.ContainsKey(key), $"the trailer has /{key}");

        using var document = PdfDocument.Open(pdf);
        foreach (var reference in document.Structure.CrossReferenceTable.ObjectOffsets.Keys)
        {
            if (document.Structure.GetObject(reference).Data is not StreamToken stream) continue;
            var length = stream.StreamDictionary.Data["Length"] is IndirectReferenceToken r
                ? document.Structure.GetObject(r.Data).Data
                : stream.StreamDictionary.Data["Length"];
            Assert.Equal(stream.Data.Length, Assert.IsType<NumericToken>(length).Int);
        }
        // Streams the rewriter wrote itself: "stream\n" + Length bytes + "\nendstream".
        foreach (Match m in Regex.Matches(text, @"/Length (\d+) >>\nstream\n"))
        {
            var dataStart = m.Index + m.Length;
            var length = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            Assert.Equal("\nendstream", text.Substring(dataStart + length, 10));
        }
    }
}
