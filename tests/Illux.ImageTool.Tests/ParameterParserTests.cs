using Illux.ImageTool.Options;

namespace Illux.ImageTool.Tests;

public class ParameterParserTests
{
    [Fact]
    public void Parse_Empty_IsAllDefaults()
    {
        Assert.Equal(ProcessingOptions.Default, ParameterParser.Parse([]));
    }

    [Fact]
    public void Parse_BlankEntries_AreIgnored()
    {
        Assert.Equal(ProcessingOptions.Default, ParameterParser.Parse(["", "  "]));
    }

    [Fact]
    public void Parse_OnlyOutputPdf_KeepsAllOperations()
    {
        var o = ParameterParser.Parse(["output=pdf"]);
        Assert.Equal(Operations.All, o.Operations);
        Assert.Equal(OutputMode.Pdf, o.Output);
    }

    [Fact]
    public void Parse_8bitOnly()
    {
        Assert.Equal(Operations.EightBit, ParameterParser.Parse(["8bit"]).Operations);
    }

    [Fact]
    public void Parse_Resample_And_UpsampleAlias()
    {
        Assert.Equal(Operations.Resample, ParameterParser.Parse(["resample"]).Operations);
        Assert.Equal(Operations.Resample, ParameterParser.Parse(["Upsample"]).Operations);
        Assert.Equal(Operations.Resample | Operations.EightBit, ParameterParser.Parse(["8bit", "RESAMPLE"]).Operations);
        Assert.Same(ResolutionRules.Defaults, ParameterParser.Parse(["resample"]).Rules);
    }

    [Theory]
    [InlineData("resample=300")]
    [InlineData("upsample=300")]
    [InlineData("Upsample=200")]
    [InlineData("resample=")]
    [InlineData("upsample=0")]
    [InlineData("upsample=abc")]
    public void Parse_ResampleWithValue_ThrowsSettingsMessage(string parameter)
    {
        var ex = Assert.Throws<ParameterException>(() => ParameterParser.Parse(["8bit", parameter]));
        Assert.Equal("ppi is set in Illux Image Tool Settings (Resolution rules), not in the AE ticket", ex.Message);
    }

    [Fact]
    public void Default_IsBicubicWithDefaultRules()
    {
        var d = ProcessingOptions.Default;
        Assert.Equal(Operations.All, d.Operations);
        Assert.Equal(Operations.EightBit | Operations.Resample | Operations.Baseline, Operations.All);
        Assert.Equal(2, (int)Operations.Resample);
        Assert.Same(ResolutionRules.Defaults, d.Rules);
        Assert.Equal(OutputMode.Same, d.Output);
        Assert.Equal(MissingPpiPolicy.Assume72, d.MissingPpi);
        Assert.Equal(95, d.JpegQuality);
        Assert.Equal(ResampleFilter.Bicubic, d.Filter);
    }

    [Theory]
    [InlineData("filter=lanczos", ResampleFilter.Lanczos)]
    [InlineData("filter=mitchell", ResampleFilter.Mitchell)]
    [InlineData("filter=Bicubic", ResampleFilter.Bicubic)]
    public void Parse_Filter_StillAccepted(string parameter, ResampleFilter expected)
    {
        Assert.Equal(expected, ParameterParser.Parse([parameter]).Filter);
    }

    [Fact]
    public void Parse_Combination()
    {
        var o = ParameterParser.Parse(["8bit", "baseline", "output=both", "quality=90", "missingppi=skip", "filter=mitchell"]);
        Assert.Equal(Operations.EightBit | Operations.Baseline, o.Operations);
        Assert.Equal(OutputMode.Both, o.Output);
        Assert.Equal(90, o.JpegQuality);
        Assert.Equal(MissingPpiPolicy.Skip, o.MissingPpi);
        Assert.Equal(ResampleFilter.Mitchell, o.Filter);
    }

    [Fact]
    public void Parse_MissingPpi72_IsAssume72()
    {
        Assert.Equal(MissingPpiPolicy.Assume72, ParameterParser.Parse(["missingppi=72"]).MissingPpi);
    }

    [Fact]
    public void Parse_MissingPpi_BadValue_ListsDocumentedValues()
    {
        var ex = Assert.Throws<ParameterException>(() => ParameterParser.Parse(["missingppi=96"]));
        Assert.Contains("expected one of 72, skip, error", ex.Message);
    }

    [Fact]
    public void Parse_Unknown_Throws()
    {
        var ex = Assert.Throws<ParameterException>(() => ParameterParser.Parse(["8bitt"]));
        Assert.Contains("8bitt", ex.Message);
    }

    [Theory]
    [InlineData("quality=101")]
    [InlineData("quality=0")]
    [InlineData("output=png")]
    [InlineData("missingppi=maybe")]
    [InlineData("filter=nearest")]
    [InlineData("output=same,pdf")]
    [InlineData("output=1,2")]
    [InlineData("output=1")]
    [InlineData("filter=mitchell,bicubic")]
    public void Parse_BadValues_Throw(string parameter)
    {
        Assert.Throws<ParameterException>(() => ParameterParser.Parse([parameter]));
    }

    [Theory]
    [InlineData("upsample=2401")]
    [InlineData("resample=300")]
    public void Parse_PpiInTicket_SaysItIsSetInSettings(string parameter)
    {
        var ex = Assert.Throws<ParameterException>(() => ParameterParser.Parse([parameter]));
        Assert.Equal("ppi is set in Illux Image Tool Settings (Resolution rules), not in the AE ticket", ex.Message);
    }

    [Fact]
    public void Parse_EnumValues_AreCaseInsensitive()
    {
        Assert.Equal(OutputMode.Pdf, ParameterParser.Parse(["OUTPUT=PDF"]).Output);
    }

    [Fact]
    public void Parse_WidthHeight_SetsPageAndResult()
    {
        var options = ParameterParser.Parse(["width=200", "height=250"]);
        Assert.Equal(new PageSize(200, 250, 0), options.Page);
        Assert.True(options.WriteResult);
    }

    [Fact]
    public void Parse_Enlarge_SetsEnlarge()
    {
        var options = ParameterParser.Parse(["width=200", "height=250", "enlarge=1"]);
        Assert.Equal(1, options.Page!.EnlargeMm);
    }

    [Theory]
    [InlineData("enlarge=0")]
    [InlineData("enlarge=0.0")]
    [InlineData("enlarge=0,0")]
    public void Parse_EnlargeZero_MeansNoEnlargement(string enlarge)
    {
        var options = ParameterParser.Parse(["width=200", "height=250", enlarge]);
        Assert.Equal(new PageSize(200, 250, 0), options.Page);
    }

    [Fact]
    public void Parse_EnlargeZero_Alone_ChangesNothing()
    {
        var options = ParameterParser.Parse(["enlarge=0"]);
        Assert.Null(options.Page);
        Assert.False(options.WriteResult);
    }

    [Fact]
    public void Parse_DecimalPointAndComma()
    {
        var options = ParameterParser.Parse(["width=200.5", "height=250,5"]);
        Assert.Equal(200.5, options.Page!.WidthMm);
        Assert.Equal(250.5, options.Page.HeightMm);
    }

    [Fact]
    public void Parse_Result_Alone_OnlyWritesResult()
    {
        var options = ParameterParser.Parse(["result"]);
        Assert.True(options.WriteResult);
        Assert.Null(options.Page);
    }

    [Theory]
    [InlineData("width=200", "width")]
    [InlineData("height=250", "height")]
    [InlineData("enlarge=1", "enlarge")]
    public void Parse_IncompletePageParameters_Throw(string parameter, string named)
    {
        var ex = Assert.Throws<ParameterException>(() => ParameterParser.Parse([parameter]));
        Assert.Contains(named, ex.Message);
    }

    [Theory]
    [InlineData("width=0")]
    [InlineData("width=-5")]
    [InlineData("width=abc")]
    [InlineData("width=15001")]
    [InlineData("width=NaN")]
    [InlineData("width=Infinity")]
    [InlineData("height=NaN")]
    [InlineData("width")]
    [InlineData("enlarge=-1")]
    [InlineData("enlarge=10.5")]
    [InlineData("enlarge=NaN")]
    [InlineData("enlarge=Infinity")]
    [InlineData("result=yes")]
    public void Parse_BadPageValues_Throw(string parameter)
    {
        // Valid companions for the other page parameters, so only the bad value can be the reason.
        var name = parameter.Split('=')[0];
        var companions = new[] { "width=200", "height=250" }.Where(p => !p.StartsWith(name + "="));
        var ex = Assert.Throws<ParameterException>(() => ParameterParser.Parse([parameter, .. companions]));
        Assert.Contains(parameter, ex.Message);
    }

    [Fact]
    public void Parse_NoNewParameters_DefaultsUnchanged()
    {
        var options = ParameterParser.Parse([]);
        Assert.Null(options.Page);
        Assert.False(options.WriteResult);
    }

    [Fact]
    public void Worst_ReturnsHighest()
    {
        Assert.Equal(Status.Warning, Status.Ok.Worst(Status.Warning));
        Assert.Equal(Status.Error, Status.Error.Worst(Status.Warning));
    }

    [Fact]
    public void Parse_Wallpaper_Cm_AllInMillimetres()
    {
        var o = ParameterParser.Parse(["width=300", "height=155,4", "fullwidth=330", "fullheight=171.05",
            "cutleft=17,35", "cuttop=8.3", "unit=CM", "enlarge=1"]);
        Assert.Equal(new PageSize(3000, 1554, 1, new WallpaperCut(3300, 1710.5, 173.5, 83)), o.Page, new PageSizeComparer(1e-9));
        Assert.True(o.WriteResult);
    }

    [Fact]
    public void Parse_UnitCm_PlainOrder_EnlargeStaysMillimetres()
    {
        var o = ParameterParser.Parse(["width=20", "height=25", "enlarge=1", "unit=cm"]);
        Assert.Equal(new PageSize(200, 250, 1), o.Page);
    }

    [Fact]
    public void Parse_CutZero_Allowed() =>
        Assert.Equal(0, ParameterParser.Parse(["width=100", "height=50", "fullwidth=100", "fullheight=50", "cutleft=0", "cuttop=0"]).Page!.Cut!.CutLeftMm);

    [Theory]
    [InlineData("fullwidth=330")]                                   // one to three of the four
    [InlineData("fullwidth=330", "fullheight=171", "cutleft=1")]
    public void Parse_CutIncomplete_Error(params string[] cut) =>
        Assert.Contains("fullwidth, fullheight, cutleft and cuttop", Assert.Throws<ParameterException>(
            () => ParameterParser.Parse(["width=300", "height=155", .. cut])).Message);

    [Fact]
    public void Parse_CutWithoutWidth_Error() =>
        Assert.Contains("need width and height", Assert.Throws<ParameterException>(
            () => ParameterParser.Parse(["fullwidth=330", "fullheight=171", "cutleft=1", "cuttop=1"])).Message);

    [Theory]
    [InlineData("unit=m")] [InlineData("unit")] [InlineData("fullwidth=0")] [InlineData("cutleft=-1")]
    [InlineData("cuttop=x")] [InlineData("fullwidth=1501")]  // 1501 cm with unit=cm is above 15,000 mm
    public void Parse_CutBadValue_Error(string bad) =>
        Assert.Throws<ParameterException>(() => ParameterParser.Parse(
            ["width=10", "height=10", "fullwidth=20", "fullheight=20", "cutleft=1", "cuttop=1", "unit=cm", bad]));

    [Theory]
    [InlineData("width=abc", "Invalid value in 'width=abc': expected a number of millimetres above 0 and at most 15000.")]
    [InlineData("height=15001", "Invalid value in 'height=15001': expected a number of millimetres above 0 and at most 15000.")]
    public void Parse_BadSize_KeepsTheOldMillimetreWording(string bad, string message) =>
        Assert.Equal(message, Assert.Throws<ParameterException>(() => ParameterParser.Parse(["width=10", "height=10", bad])).Message);

    // 0.4.0 checked a size where it stands in the list: the first error wins, a later good value does not hide a bad one.
    [Theory]
    [InlineData("width=abc", "width=200", "height=250")]
    [InlineData("width=abc", "foo")]
    [InlineData("width=abc", "quality=0")]
    [InlineData("width=abc", "enlarge=20")]
    public void Parse_BadSize_IsReportedAtItsPlace(params string[] ticket) =>
        Assert.Equal("Invalid value in 'width=abc': expected a number of millimetres above 0 and at most 15000.",
            Assert.Throws<ParameterException>(() => ParameterParser.Parse(ticket)).Message);

    [Fact]
    public void Parse_Cm_OverLimit_NamesCentimetres() =>
        Assert.Equal("Invalid value in 'fullwidth=1500.5': expected a number of centimetres above 0 and at most 1500.",
            Assert.Throws<ParameterException>(() => ParameterParser.Parse(
                ["width=10", "height=10", "fullwidth=1500.5", "fullheight=20", "cutleft=1", "cuttop=1", "unit=cm"])).Message);

    [Fact]
    public void Parse_BadCutOffset_KeepsTheOldWording() =>
        Assert.Equal("Invalid value in 'cutleft=-1': expected a number of millimetres from 0 and at most 15000.",
            Assert.Throws<ParameterException>(() => ParameterParser.Parse(["cutleft=-1"])).Message);

    [Fact]
    public void Parse_BadSize_Cm_NamesCentimetres() =>
        Assert.Equal("Invalid value in 'width=1501': expected a number of centimetres above 0 and at most 1500.",
            Assert.Throws<ParameterException>(() => ParameterParser.Parse(["width=1501", "height=10", "unit=cm"])).Message);

    private sealed class PageSizeComparer(double tolerance) : IEqualityComparer<PageSize?>
    {
        public bool Equals(PageSize? a, PageSize? b)
        {
            if (a is null || b is null) return a is null && b is null;
            return Near(a.WidthMm, b.WidthMm) && Near(a.HeightMm, b.HeightMm) && Near(a.EnlargeMm, b.EnlargeMm)
                && (a.Cut is null || b.Cut is null
                    ? a.Cut is null && b.Cut is null
                    : Near(a.Cut.FullWidthMm, b.Cut.FullWidthMm) && Near(a.Cut.FullHeightMm, b.Cut.FullHeightMm)
                      && Near(a.Cut.CutLeftMm, b.Cut.CutLeftMm) && Near(a.Cut.CutTopMm, b.Cut.CutTopMm));
        }

        public int GetHashCode(PageSize? obj) => 0;

        private bool Near(double x, double y) => Math.Abs(x - y) <= tolerance;
    }
}
