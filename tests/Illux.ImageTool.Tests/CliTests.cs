using System.Reflection;
using System.Text;
using ImageMagick;
using Illux.ImageTool.Cli;
using Illux.ImageTool.Options;
using Illux.ImageTool.Runtime;
using Illux.ImageTool.Watch;

namespace Illux.ImageTool.Tests;

[Collection("AppRoot")]
public sealed class CliTests : AppRootTestBase
{
    private string In => Path.Combine(Dir, "in");

    private string Out => Path.Combine(Dir, "out");

    private string Jpeg(string name, string? folder = null) =>
        TestImages.Write(folder ?? In, name, 60, 40, ColorSpace.sRGB, 8, 200);

    private static async Task<(int Exit, string Output)> Run(params string[] args)
    {
        var stdout = new StringWriter();
        var exit = await CliApp.RunAsync(args, stdout);
        return (exit, stdout.ToString());
    }

    private string[] OutNames() =>
        Directory.Exists(Out) ? Directory.GetFileSystemEntries(Out).Select(p => Path.GetFileName(p)).Order().ToArray() : [];

    [Fact]
    public async Task Cli_Ae_ProcessesAndReturnsZero()
    {
        var a = Jpeg("a.jpg");
        var b = Jpeg("b.jpg");

        var (exit, output) = await Run("ae", $"{a};{b}", Out);

        Assert.Equal(0, exit);
        Assert.Contains("Result: OK (2 files)", output);
        Assert.Equal(["a.jpg", "b.jpg"], OutNames());
        Assert.False(RunLock.AnyActive());
    }

    [Fact]
    public async Task Cli_Ae_LogsRawInputsAndOutputFolder()
    {
        var a = Jpeg("a.jpg");
        var b = Jpeg("b.jpg");
        var rawInputs = $"{a};{b}";

        var (_, output) = await Run("ae", rawInputs, Out);

        var lines = output.ReplaceLineEndings().Split(Environment.NewLine);
        Assert.Equal($"Inputs: {rawInputs}", lines[0]);
        Assert.Equal($"Output folder: {Out}", lines[1]);
    }

    [Fact]
    public async Task Cli_Ae_PassesParametersOn()
    {
        var a = Jpeg("a.jpg");

        var (exit, _) = await Run("ae", a, Out, "output=pdf");

        Assert.Equal(0, exit);
        Assert.Equal(["a.pdf"], OutNames());
    }

    [Fact]
    public async Task Cli_Ae_BadParam_Returns2WithMessage()
    {
        var a = Jpeg("a.jpg");

        var (exit, output) = await Run("ae", a, Out, "bogus");

        Assert.Equal(2, exit);
        Assert.Contains("ERROR: Unknown parameter 'bogus'.", output);
        Assert.DoesNotContain("   at ", output);
        Assert.Empty(OutNames());
    }

    [Fact]
    public async Task Cli_Ae_MissingArguments_Returns2()
    {
        var (exit, output) = await Run("ae", "only-one-argument");

        Assert.Equal(2, exit);
        Assert.StartsWith("ERROR: ", output);
    }

    [Fact]
    public async Task Cli_Ae_FailedFile_Returns2_AndOthersStillWritten()
    {
        var good = Jpeg("good.jpg");
        var bad = Path.Combine(In, "bad.jpg");
        File.WriteAllBytes(bad, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);

        var (exit, output) = await Run("ae", $"{bad};{good}", Out);

        Assert.Equal(2, exit);
        Assert.Contains("Result: Error (2 files)", output);
        Assert.Equal(["good.jpg"], OutNames());
    }

    [Fact]
    public async Task Cli_Pdf_ExitCodeLikeImage()
    {
        var image = TestImages.Write(Path.Combine(Dir, "src"), "p.jpg", 60, 40, ColorSpace.sRGB, 8, 72);
        var fine = TestPdfs.OnePage(In, "fine.pdf", image, 60 / 300.0 * 2.54, 40 / 300.0 * 2.54);
        var empty = TestPdfs.NoImages(In, "empty.pdf");
        var locked = TestPdfs.Encrypted(In, "locked.pdf");

        var ok = await Run("ae", fine, Out, "output=pdf");
        var warning = await Run("ae", empty, Out);
        var error = await Run("ae", locked, Out);

        Assert.Equal(0, ok.Exit);
        Assert.Contains("fine.pdf: page 1, image 1: ", ok.Output);
        Assert.Equal(1, warning.Exit);
        Assert.Contains("WARNING: empty.pdf: no images found", warning.Output);
        Assert.Equal(2, error.Exit);
        Assert.Contains("ERROR: locked.pdf: encrypted PDFs are not supported", error.Output);
        Assert.Equal(["empty.pdf", "fine.pdf"], OutNames());
    }

    /// <summary>A plain-colour JPEG of 2362 × 2953 px at 300 ppi: 200 × 250 mm.</summary>
    private string Portrait300(string name, string folder)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        using var image = new MagickImage(MagickColors.SkyBlue, 2362, 2953);
        image.Density = new Density(300, 300, DensityUnit.PixelsPerInch);
        image.Write(path, MagickFormat.Jpeg);
        return path;
    }

    private static string PageSize(string pdf)
    {
        var geometry = Assert.Single(Illux.ImageTool.Pdf.Input.PdfPages.Read(pdf)).Geometry;
        var box = geometry.Measured;
        return PageSizing.Mm((box.X1 - box.X0) * geometry.UserUnit * PageSizing.MmPerPoint, (box.Y1 - box.Y0) * geometry.UserUnit * PageSizing.MmPerPoint);
    }

    [Fact]
    public async Task Cli_Ae_PageParameters_EndToEnd()
    {
        var jpg = Portrait300("photo.jpg", In);
        var pdf = TestPdfs.OnePage(In, "card.pdf", Portrait300("drawn.jpg", Path.Combine(Dir, "src")), 20, 25);

        var (exit, output) = await Run("ae", $"{jpg};{pdf}", Out, "width=200", "height=250", "enlarge=1");

        Assert.Equal(0, exit);
        Assert.Equal(["card.pdf", "card.result.xml", "photo.pdf", "photo.result.xml"], OutNames());
        Assert.Equal("202 × 252 mm", PageSize(Path.Combine(Out, "photo.pdf")));
        Assert.Equal("202 × 252 mm", PageSize(Path.Combine(Out, "card.pdf")));
        foreach (var (name, input, outputName) in new[] { ("photo", "photo.jpg", "photo.pdf"), ("card", "card.pdf", "card.pdf") })
        {
            var root = System.Xml.Linq.XDocument.Load(Path.Combine(Out, name + ".result.xml")).Root!;
            Assert.Equal("READY", root.Element("status")!.Value);
            Assert.Equal(input, root.Element("input")!.Value);
            Assert.Equal(outputName, root.Element("output")!.Value);
            Assert.Equal("200 × 250 mm", root.Element("ordered")!.Value);
            Assert.Equal("202 × 252 mm", root.Element("size")!.Value);
        }
        Assert.Contains("photo.jpg: READY: ", output);
        Assert.Contains("card.pdf: READY: ", output);
        Assert.Contains("Result: OK (2 files)", output);
    }

    [Fact]
    public async Task Cli_Run_Folder()
    {
        Jpeg("a.jpg");
        Jpeg("b.jpg");
        var hidden = Jpeg("hidden.jpg");
        File.SetAttributes(hidden, FileAttributes.Hidden);
        Jpeg("nested.jpg", Path.Combine(In, "sub"));

        var (exit, output) = await Run("run", In, "--out", Out);

        Assert.Equal(0, exit);
        Assert.Contains("Result: OK (2 files)", output);
        Assert.Equal(["a.jpg", "b.jpg"], OutNames());
    }

    [Fact]
    public async Task Cli_Run_SingleFile_WithParamsBeforeOut()
    {
        var a = Jpeg("a.jpg");

        var (exit, _) = await Run("run", a, "output=pdf", "--out", Out);

        Assert.Equal(0, exit);
        Assert.Equal(["a.pdf"], OutNames());
    }

    /// <summary>A 72 ppi file: the default operations would change it, so an overwrite would be visible in its bytes.</summary>
    private string ChangingJpeg(string name) => TestImages.Write(In, name, 60, 40, ColorSpace.sRGB, 8, 72);

    private static string[] Names(string folder) =>
        Directory.GetFileSystemEntries(folder).Select(p => Path.GetFileName(p)).Order().ToArray();

    [Fact]
    public async Task Cli_Run_OutEqualsInputFolder_ErrorAndOriginalUntouched()
    {
        var a = ChangingJpeg("a.jpg");
        var before = File.ReadAllBytes(a);

        var (exit, output) = await Run("run", In, "--out", In);

        Assert.Equal(2, exit);
        Assert.Contains("ERROR: a.jpg: output would replace the input file; choose a different output folder", output);
        Assert.Equal(before, File.ReadAllBytes(a));
        Assert.Equal(["a.jpg"], Names(In));
    }

    [Fact]
    public async Task Cli_Ae_OutEqualsInputFolder_DifferentCaseAndDotSegments_ErrorAndOriginalUntouched()
    {
        var a = ChangingJpeg("a.jpg");
        var before = File.ReadAllBytes(a);
        var sameFolder = Path.Combine(In.ToUpperInvariant(), "sub", "..", ".") + Path.DirectorySeparatorChar;

        var (exit, output) = await Run("ae", a, sameFolder);

        Assert.Equal(2, exit);
        Assert.Contains("output would replace the input file", output);
        Assert.Equal(before, File.ReadAllBytes(a));
        Assert.Equal(["a.jpg"], Names(In));
    }

    [Fact]
    public async Task Cli_Ae_OutEqualsInputFolder_OutputBoth_ErrorAndNoPdfLeftBehind()
    {
        var a = ChangingJpeg("a.jpg");
        var before = File.ReadAllBytes(a);

        var (exit, _) = await Run("ae", a, In, "output=both");

        Assert.Equal(2, exit);
        Assert.Equal(before, File.ReadAllBytes(a));
        Assert.Equal(["a.jpg"], Names(In));
    }

    [FactWhenJunctionsWork]
    public async Task Cli_Run_OutIsAJunctionToTheInputFolder_ErrorAndOriginalUntouched()
    {
        var a = ChangingJpeg("a.jpg");
        var before = File.ReadAllBytes(a);
        var alias = Path.Combine(Dir, "alias");
        Assert.True(FactWhenJunctionsWorkAttribute.TryCreateJunction(alias, In));

        var (exit, output) = await Run("run", a, "--out", alias);

        Assert.Equal(2, exit);
        Assert.Contains("output would replace the input file", output);
        Assert.Equal(before, File.ReadAllBytes(a));
    }

    [MacFact]
    public async Task Cli_Run_OnMac_OutIsASymlinkToTheInputFolder_ErrorAndOriginalUntouched()
    {
        var a = ChangingJpeg("a.jpg");
        var before = File.ReadAllBytes(a);
        var alias = Path.Combine(Dir, "alias");
        Directory.CreateSymbolicLink(alias, In);

        var (exit, output) = await Run("run", a, "--out", alias);

        Assert.Equal(2, exit);
        Assert.Contains("output would replace the input file", output);
        Assert.Equal(before, File.ReadAllBytes(a));
    }

    [MacFact]
    public async Task Cli_Run_OnMac_OutputIsAHardLinkToTheInput_ErrorAndOriginalUntouched()
    {
        var a = ChangingJpeg("a.jpg");
        var before = File.ReadAllBytes(a);
        Directory.CreateDirectory(Out);
        var link = System.Diagnostics.Process.Start("/bin/ln", [a, Path.Combine(Out, "a.jpg")])!;
        link.WaitForExit();
        Assert.Equal(0, link.ExitCode);

        var (exit, output) = await Run("run", a, "--out", Out);

        Assert.Equal(2, exit);
        Assert.Contains("output would replace the input file", output);
        Assert.Equal(before, File.ReadAllBytes(a));
    }

    [Fact]
    public async Task Cli_Ae_OutEqualsInputFolder_OutputPdf_IsAllowed()
    {
        var a = ChangingJpeg("a.jpg");
        var before = File.ReadAllBytes(a);

        var (exit, _) = await Run("ae", a, In, "output=pdf");

        Assert.NotEqual(2, exit); // the PDF has a different name, so writing next to the input is fine
        Assert.Equal(before, File.ReadAllBytes(a));
        Assert.Equal(["a.jpg", "a.pdf"], Names(In));
    }

    [Fact]
    public async Task Cli_Run_WithoutOut_Returns2()
    {
        var a = Jpeg("a.jpg");

        var (exit, output) = await Run("run", a);

        Assert.Equal(2, exit);
        Assert.Contains("ERROR: ", output);
        Assert.Contains("--out", output);
    }

    [Fact]
    public async Task Cli_Run_MissingInput_Returns2()
    {
        var (exit, output) = await Run("run", Path.Combine(In, "nope.jpg"), "--out", Out);

        Assert.Equal(2, exit);
        Assert.Contains("ERROR: ", output);
    }

    [Fact]
    public async Task Cli_Version_PrintsVersion()
    {
        var expected = typeof(CliApp).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

        var (exit, output) = await Run("--version");

        Assert.Equal(0, exit);
        Assert.False(string.IsNullOrWhiteSpace(expected));
        Assert.Equal(expected, output.Trim());
        Assert.DoesNotContain('+', output);
    }

    [Fact]
    public async Task Cli_Help_PrintsParameterReference()
    {
        var (exit, output) = await Run("--help");

        Assert.Equal(0, exit);
        foreach (var token in new[] { "8bit", "resample", "upsample", "baseline", "output=same", "missingppi=", "quality=", "filter=", "width=", "height=", "enlarge=", "unit=", "fullwidth=", "fullheight=", "cutleft=", "cuttop=", "result", "IlluxImageTool.exe ae", "IlluxImageTool.exe run" })
        {
            Assert.Contains(token, output);
        }
        Assert.Equal(CliHelp.Text.TrimEnd(), output.TrimEnd());
    }

    [Fact]
    public async Task Cli_NoArguments_Returns2()
    {
        var (exit, output) = await Run();

        Assert.Equal(2, exit);
        Assert.StartsWith("ERROR: ", output);
    }

    [Fact]
    public async Task Cli_UnknownCommand_Returns2()
    {
        var (exit, output) = await Run("frobnicate");

        Assert.Equal(2, exit);
        Assert.Contains("ERROR: ", output);
    }

    [Fact]
    public async Task Cli_Cancelled_Returns2WithMessage()
    {
        var a = Jpeg("a.jpg");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var stdout = new StringWriter();

        var exit = await CliApp.RunAsync(["ae", a, Out], stdout, cts.Token);

        Assert.Equal(2, exit);
        Assert.Contains("ERROR: cancelled", stdout.ToString());
        Assert.False(RunLock.AnyActive());
    }

    [Fact]
    public async Task Cli_UnexpectedException_ShortMessageOnStdout_FullDetailInLogFile()
    {
        var a = Jpeg("a.jpg");
        var stdout = new ThrowingWriter();

        var exit = await CliApp.RunAsync(["ae", a, Out], stdout);

        Assert.Equal(2, exit);
        Assert.Contains("ERROR: boom from the log writer", stdout.Captured.ToString());
        Assert.DoesNotContain("   at ", stdout.Captured.ToString());
        var log = File.ReadAllText(Path.Combine(AppPaths.LogsDir, $"cli-{DateTime.Now:yyyyMMdd}.log"));
        Assert.Contains("boom from the log writer", log);
        Assert.Contains("   at ", log);
    }

    [Fact]
    public async Task Cli_LogFileFailure_DoesNotChangeResult()
    {
        var a = Jpeg("a.jpg");
        Directory.CreateDirectory(AppRoot);
        File.WriteAllText(AppPaths.LogsDir, "a file where the logs folder should be");
        var stdout = new ThrowingWriter();

        var exit = await CliApp.RunAsync(["ae", a, Out], stdout);

        Assert.Equal(2, exit);
        Assert.Contains("ERROR: boom from the log writer", stdout.Captured.ToString());
    }

    private static IDisposable SetEnv(string name, string value)
    {
        var previous = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
        return new Restore(() => Environment.SetEnvironmentVariable(name, previous));
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    [Fact]
    public async Task Cli_UpdatingFlagThatStays_WaitsThenFailsWithoutProcessing()
    {
        var a = Jpeg("a.jpg");
        Directory.CreateDirectory(AppRoot);
        File.WriteAllText(AppPaths.UpdatingFlag, "1.2.3");
        using var step = SetEnv("ILLUX_IMAGETOOL_WAIT_SECONDS", "0.05");
        using var max = SetEnv("ILLUX_IMAGETOOL_WAIT_MAX_SECONDS", "0.3");

        var (exit, output) = await Run("ae", a, Out);

        Assert.Equal(2, exit);
        Assert.Contains("Waiting for the update", output);
        Assert.Contains("ERROR: update did not finish", output);
        Assert.Empty(OutNames());
        Assert.False(RunLock.AnyActive()); // the lock is not held while waiting or after giving up
    }

    [Fact]
    public async Task Cli_UpdatingFlagThatGoesAway_WaitsWithoutLockThenProcesses()
    {
        var a = Jpeg("a.jpg");
        Directory.CreateDirectory(AppRoot);
        File.WriteAllText(AppPaths.UpdatingFlag, "1.2.3");
        using var step = SetEnv("ILLUX_IMAGETOOL_WAIT_SECONDS", "0.05");
        using var max = SetEnv("ILLUX_IMAGETOOL_WAIT_MAX_SECONDS", "30");
        var lockFreeWhileWaiting = false;
        var finished = Task.Run(async () =>
        {
            // An installer waiting for idle must be able to proceed: while the CLI waits it holds no lock. Other tests of
            // this run may hold a lock for a moment (they share the data folder), so sample for a while: a lock that
            // the waiting CLI itself held would show in every sample.
            for (var i = 0; i < 15; i++)
            {
                await Task.Delay(20);
                lockFreeWhileWaiting |= !RunLock.AnyActive();
            }
            File.Delete(AppPaths.UpdatingFlag);
        });

        var (exit, output) = await Run("ae", a, Out);

        await finished;
        Assert.Equal(0, exit);
        Assert.True(lockFreeWhileWaiting);
        Assert.Contains("Waiting for the update", output);
        Assert.Equal(["a.jpg"], OutNames());
    }

    private static ResolutionRule OnlyRule(int ppi) => new("Only", SizeTest.All, null, null, null, null, ppi, ppi, ppi);

    private static (uint Width, double Ppi) WidthAndPpi(string path)
    {
        using var image = new MagickImage(path);
        return (image.Width, Math.Round(image.Density.ChangeUnits(DensityUnit.PixelsPerInch).X));
    }

    [Fact]
    public async Task Cli_UsesRulesFromConfig_WithoutRestart()
    {
        var a = Jpeg("a.jpg"); // 60 × 40 px at 200 ppi
        var out1 = Path.Combine(Dir, "out1");
        var out2 = Path.Combine(Dir, "out2");

        ConfigStore.Save(new WatcherConfig { ResolutionRules = [OnlyRule(100)] }, AppPaths.ConfigFile);
        var (exit1, output1) = await Run("run", a, "--out", out1);
        ConfigStore.Save(new WatcherConfig { ResolutionRules = [OnlyRule(400)] }, AppPaths.ConfigFile);
        var (exit2, output2) = await Run("ae", a, out2);

        Assert.Equal(0, exit1);
        Assert.Equal(0, exit2);
        Assert.Contains("200→100 ppi (rule \"Only\"", output1);
        Assert.Contains("200→400 ppi (rule \"Only\"", output2);
        Assert.Equal((30u, 100.0), WidthAndPpi(Path.Combine(out1, "a.jpg")));
        Assert.Equal((120u, 400.0), WidthAndPpi(Path.Combine(out2, "a.jpg")));
    }

    [Fact]
    public async Task Cli_InvalidRules_WarningAndDefaults()
    {
        var a = Jpeg("a.jpg"); // 60 × 40 px at 200 ppi: Small by default, so 300 ppi
        Directory.CreateDirectory(AppRoot);
        File.WriteAllText(AppPaths.ConfigFile, """{ "resolutionRules": [] }""");

        var (exit, output) = await Run("ae", a, Out);

        Assert.Equal(1, exit);
        var warning = output.ReplaceLineEndings().Split(Environment.NewLine)
            .Single(l => l.StartsWith("WARNING: ", StringComparison.Ordinal));
        Assert.Contains("invalid resolution rules", warning);
        Assert.EndsWith("Using the default resolution rules instead.", warning);
        Assert.Contains("200→300 ppi (rule \"Small\"", output);
        Assert.Contains("Result: Warning (1 files)", output);
        Assert.Equal((90u, 300.0), WidthAndPpi(Path.Combine(Out, "a.jpg")));
    }

    [Fact]
    public async Task Cli_NoConfig_UsesDefaultRulesWithoutWarning()
    {
        var a = Jpeg("a.jpg");

        var (exit, output) = await Run("ae", a, Out);

        Assert.Equal(0, exit);
        Assert.DoesNotContain("WARNING", output);
        Assert.Contains("200→300 ppi (rule \"Small\"", output);
    }

    [Fact]
    public async Task Cli_ResampleWithValue_Returns2WithSettingsMessage()
    {
        var a = Jpeg("a.jpg");

        var (exit, output) = await Run("ae", a, Out, "upsample=300");

        Assert.Equal(2, exit);
        Assert.Contains("ERROR: ppi is set in Illux Image Tool Settings (Resolution rules), not in the AE ticket", output);
        Assert.Empty(OutNames());
    }

    [Fact]
    public async Task Cli_NoUpdatingFlag_DoesNotWait()
    {
        var a = Jpeg("a.jpg");

        var (exit, output) = await Run("ae", a, Out);

        Assert.Equal(0, exit);
        Assert.DoesNotContain("Waiting for the update", output);
    }

    /// <summary>Throws on the <c>Result:</c> line to simulate an unexpected failure inside a run.</summary>
    private sealed class ThrowingWriter : TextWriter
    {
        public StringWriter Captured { get; } = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value) => Captured.Write(value);

        public override void Write(string? value) => Captured.Write(value);

        public override void WriteLine(string? value)
        {
            if (value is not null && value.StartsWith("Result:", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("boom from the log writer");
            }
            Captured.WriteLine(value);
        }
    }
}
