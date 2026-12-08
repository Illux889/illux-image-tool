using System.Text;
using System.Xml;
using Illux.ImageTool.Options;
using Illux.ImageTool.Runtime;

namespace Illux.ImageTool.Batch;

/// <summary>
/// The result file of one input (design spec 6.4): <c>&lt;input base name&gt;.result.xml</c> in the output folder, small
/// and flat so AE needs one XML SmartName per value. One <c>details</c> element holds all messages (instead of the
/// spec's <c>changes</c>/<c>notes</c> pair); the status says which kind of file it is. Names are written without folders.
/// </summary>
public static class ResultFile
{
    private const string Suffix = ".result.xml";

    /// <summary>The result file's name for <paramref name="inputPath"/>: its file name without the last extension, then <c>.result.xml</c>.</summary>
    public static string NameFor(string inputPath) => Path.GetFileNameWithoutExtension(inputPath) + Suffix;

    /// <summary>
    /// Writes the result file to a temporary name in <paramref name="outputFolder"/> and moves it into place, replacing
    /// an existing one (AE re-runs). Throws when it cannot be written; no temporary file is left behind.
    /// </summary>
    /// <param name="ordered">The ordered page size, or null without <c>width</c>/<c>height</c>.</param>
    public static void Write(string outputFolder, FileResult result, PageSize? ordered)
    {
        ArgumentException.ThrowIfNullOrEmpty(outputFolder);
        ArgumentNullException.ThrowIfNull(result);

        var target = Path.Combine(outputFolder, NameFor(result.Input));
        var temp = Path.Combine(outputFolder, FileProcessor.TempPrefix + Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var xml = XmlWriter.Create(stream, Settings))
            {
                xml.WriteStartDocument();
                xml.WriteStartElement("result");
                Element(xml, "status", ProductionStatuses.Of(result).ToText());
                Element(xml, "input", Path.GetFileName(result.Input));
                Element(xml, "output", result.Status == Status.Error || result.Outputs.Count == 0 ? "" : Path.GetFileName(result.Outputs[0]));
                Element(xml, "details", string.Join("; ", result.Messages));
                Element(xml, "ordered", ordered is null ? "" : PageSizing.Mm(ordered.WidthMm, ordered.HeightMm));
                Element(xml, "size", result.FinalSize ?? "");
                xml.WriteEndElement();
                xml.WriteEndDocument();
            }
            LinkGuard.ThrowIfLinkedFile(target);
            File.Move(temp, target, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static readonly XmlWriterSettings Settings = new()
    {
        Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        Indent = true,
        IndentChars = "  ",
    };

    /// <summary>Always a start and an end tag (<c>&lt;output&gt;&lt;/output&gt;</c> when empty); control characters are dropped, as in the log.</summary>
    private static void Element(XmlWriter xml, string name, string value)
    {
        xml.WriteStartElement(name);
        xml.WriteString(LogText.Clean(value));
        xml.WriteFullEndElement();
    }
}
