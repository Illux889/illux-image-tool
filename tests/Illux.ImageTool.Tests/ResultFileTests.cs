using System.Xml.Linq;
using Illux.ImageTool.Batch;
using Illux.ImageTool.Options;

namespace Illux.ImageTool.Tests;

/// <summary>
/// <see cref="ProductionStatuses"/> and <see cref="ResultFile"/>: the per-input result file AE routes on (design spec
/// 6.4; one <c>details</c> element instead of <c>changes</c>/<c>notes</c>).
/// </summary>
public sealed class ResultFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "illux-result-" + Guid.NewGuid().ToString("N"));

    public ResultFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static readonly PageSize Ordered = new(200, 250, 1);

    private XElement Load(string name)
    {
        var path = Path.Combine(_dir, name);
        var bytes = File.ReadAllBytes(path);
        Assert.False(bytes is [0xEF, 0xBB, 0xBF, ..], "the result file starts with a byte order mark");
        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", System.Text.Encoding.UTF8.GetString(bytes));
        return XDocument.Load(path).Root!;
    }

    private static string[] Names(XElement root) => root.Elements().Select(e => e.Name.LocalName).ToArray();

    [Fact]
    public void ProductionStatus_Of()
    {
        Assert.Equal(ProductionStatus.Ready, ProductionStatuses.Of(Status.Ok, false));
        Assert.Equal(ProductionStatus.Fixed, ProductionStatuses.Of(Status.Ok, true));
        Assert.Equal(ProductionStatus.Fixed, ProductionStatuses.Of(Status.Warning, false));
        Assert.Equal(ProductionStatus.Fixed, ProductionStatuses.Of(Status.Warning, true));
        Assert.Equal(ProductionStatus.Failed, ProductionStatuses.Of(Status.Error, false));
        Assert.Equal(ProductionStatus.Failed, ProductionStatuses.Of(Status.Error, true));
        Assert.Equal("READY", ProductionStatus.Ready.ToText());
        Assert.Equal("FIXED", ProductionStatus.Fixed.ToText());
        Assert.Equal("FAILED", ProductionStatus.Failed.ToText());
    }

    [Fact]
    public void ResultFile_Ready_AllElements()
    {
        var result = new FileResult(Path.Combine(_dir, "in", "card.jpg"), Status.Ok, ["no change needed"],
            [Path.Combine(_dir, "card.pdf")], Corrected: false, FinalSize: "202 × 252 mm");

        ResultFile.Write(_dir, result, Ordered);

        var root = Load("card.result.xml");
        Assert.Equal("result", root.Name.LocalName);
        Assert.Equal(["status", "input", "output", "details", "ordered", "size"], Names(root));
        Assert.Equal("READY", root.Element("status")!.Value);
        Assert.Equal("card.jpg", root.Element("input")!.Value); // the name only, never the folder
        Assert.Equal("card.pdf", root.Element("output")!.Value);
        Assert.Equal("no change needed", root.Element("details")!.Value);
        Assert.Equal("200 × 250 mm", root.Element("ordered")!.Value); // the order, without the enlargement
        Assert.Equal("202 × 252 mm", root.Element("size")!.Value);
        Assert.DoesNotContain(_dir, File.ReadAllText(Path.Combine(_dir, "card.result.xml")));
        Assert.Equal(["card.result.xml"], Directory.GetFileSystemEntries(_dir).Select(p => Path.GetFileName(p)!).ToArray());
    }

    [Fact]
    public void ResultFile_Fixed_WithoutPageSize_EmptyOrderedAndSize_DetailsJoined()
    {
        var result = new FileResult(Path.Combine(_dir, "a.tif"), Status.Ok, ["16→8 bit", "100→300 ppi"],
            [Path.Combine(_dir, "a.tif")], Corrected: true);

        ResultFile.Write(_dir, result, null);

        var root = Load("a.result.xml");
        Assert.Equal("FIXED", root.Element("status")!.Value);
        Assert.Equal("a.tif", root.Element("output")!.Value);
        Assert.Equal("16→8 bit; 100→300 ppi", root.Element("details")!.Value);
        Assert.Equal("", root.Element("ordered")!.Value);
        Assert.Equal("", root.Element("size")!.Value);
    }

    [Fact]
    public void ResultFile_Failed_NoOutput_DetailsHasReason()
    {
        var result = new FileResult(Path.Combine(_dir, "in", "turned.pdf"), Status.Error,
            ["page 1 is 250 × 200 mm, ordered 200 × 250 mm: proportions differ, not scaled"], []);

        ResultFile.Write(_dir, result, Ordered);

        var root = Load("turned.result.xml");
        Assert.Equal(["status", "input", "output", "details", "ordered", "size"], Names(root));
        Assert.Equal("FAILED", root.Element("status")!.Value);
        Assert.Equal("turned.pdf", root.Element("input")!.Value);
        Assert.Equal("", root.Element("output")!.Value);
        Assert.Equal("page 1 is 250 × 200 mm, ordered 200 × 250 mm: proportions differ, not scaled", root.Element("details")!.Value);
        Assert.Equal("200 × 250 mm", root.Element("ordered")!.Value);
        Assert.Equal("", root.Element("size")!.Value);
    }

    [Fact]
    public void ResultFile_EscapesNames()
    {
        const string Name = "F16_spaces & symbols #1 (100%) [v2] <æøå>";
        // "<" and ">" cannot be in a Windows file name (the result file is named after the input), but they can on macOS.
        var inputName = OperatingSystem.IsWindows() ? Name.Replace("<", "").Replace(">", "") : Name;
        var result = new FileResult(Path.Combine(_dir, inputName + ".jpg"), Status.Warning, [$"'{Name}.jpg' & more"],
            [Path.Combine(_dir, Name + ".pdf")]);

        ResultFile.Write(_dir, result, null);

        var root = XDocument.Load(Path.Combine(_dir, inputName + ".result.xml")).Root!;
        Assert.Equal("FIXED", root.Element("status")!.Value); // a warning is FIXED
        Assert.Equal(inputName + ".jpg", root.Element("input")!.Value);
        Assert.Equal(Name + ".pdf", root.Element("output")!.Value);
        Assert.Equal($"'{Name}.jpg' & more", root.Element("details")!.Value);
    }

    [Fact]
    public void ResultFile_Name_IsBaseNameOfInput()
    {
        Assert.Equal("card.result.xml", ResultFile.NameFor(Path.Combine("in", "card.jpg")));
        Assert.Equal("card.v2.result.xml", ResultFile.NameFor("card.v2.pdf"));
    }

    [Fact]
    public void ResultFile_Overwrites_NoTempFileLeft()
    {
        File.WriteAllText(Path.Combine(_dir, "a.result.xml"), "old");

        ResultFile.Write(_dir, new FileResult("a.jpg", Status.Ok, [], [Path.Combine(_dir, "a.jpg")]), null);

        Assert.Equal("READY", Load("a.result.xml").Element("status")!.Value);
        Assert.Equal(["a.result.xml"], Directory.GetFileSystemEntries(_dir).Select(p => Path.GetFileName(p)!).ToArray());
    }

    private const string OldReady = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<result>\n  <status>READY</status>\n</result>\n";

    [Fact]
    public void ResultFile_CannotWrite_OldResultRemoved()
    {
        // A lone surrogate (possible in a file name) cannot be written as XML: the write fails before the move, and the
        // result file of an earlier run must not stay to be read in its place.
        File.WriteAllText(Path.Combine(_dir, "a.result.xml"), OldReady);

        Assert.ThrowsAny<ArgumentException>(() =>
            ResultFile.Write(_dir, new FileResult("a.jpg", Status.Error, ["bad \uD800 name"], []), null));

        Assert.Empty(Directory.GetFileSystemEntries(_dir));
    }

    [FactWhenFileSymlinksWork]
    public void ResultFile_TargetIsALink_Throws_LinkRemoved_TargetUntouched()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_dir, "elsewhere")).FullName;
        var precious = Path.Combine(elsewhere, "precious.xml");
        File.WriteAllText(precious, OldReady);
        var output = Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName;
        File.CreateSymbolicLink(Path.Combine(output, "a.result.xml"), precious);

        Assert.Throws<IOException>(() => ResultFile.Write(output, new FileResult("a.jpg", Status.Ok, [], []), null));

        Assert.Empty(Directory.GetFileSystemEntries(output)); // the link itself is gone: no old status to read
        Assert.Equal(OldReady, File.ReadAllText(precious));
    }

    [Fact]
    public void ResultFile_Remove_DeletesOnlyThatResultFile()
    {
        File.WriteAllText(Path.Combine(_dir, "a.result.xml"), OldReady);
        File.WriteAllText(Path.Combine(_dir, "b.result.xml"), OldReady);
        Directory.CreateDirectory(Path.Combine(_dir, "c.result.xml"));

        ResultFile.Remove(_dir, Path.Combine("in", "a.jpg"));
        ResultFile.Remove(_dir, "c.tif"); // a folder of that name is left (and the write will fail on it)
        ResultFile.Remove(_dir, "d.jpg"); // none there

        Assert.Equal(["b.result.xml", "c.result.xml"], Directory.GetFileSystemEntries(_dir).Select(p => Path.GetFileName(p)!).Order().ToArray());
    }

    [Fact]
    public void ResultFile_TemporaryName_EndsInTmp()
    {
        // A run stopped while writing leaves no stray ".xml" for AE to pick up.
        var name = ResultFile.TemporaryName();
        Assert.StartsWith(".illux-tmp-", name);
        Assert.EndsWith(".tmp", name);
        Assert.NotEqual(name, ResultFile.TemporaryName());
    }

    [Fact]
    public void ResultFile_CannotMove_Throws_TempFileRemoved()
    {
        // A folder of the result file's name: the move into place fails.
        Directory.CreateDirectory(Path.Combine(_dir, "a.result.xml"));

        Assert.ThrowsAny<Exception>(() =>
            ResultFile.Write(_dir, new FileResult("a.jpg", Status.Ok, [], [Path.Combine(_dir, "a.jpg")]), null));

        Assert.Equal(["a.result.xml"], Directory.GetFileSystemEntries(_dir).Select(p => Path.GetFileName(p)!).ToArray());
    }
}
