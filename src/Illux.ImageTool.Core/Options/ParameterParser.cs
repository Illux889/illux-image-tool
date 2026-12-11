using System.Globalization;

namespace Illux.ImageTool.Options;

public sealed class ParameterException(string message) : Exception(message);

/// <summary>Parses the Automation Engine parameter list into <see cref="ProcessingOptions"/>.</summary>
public static class ParameterParser
{
    internal const string PpiInTicketMessage =
        "ppi is set in Illux Image Tool Settings (Resolution rules), not in the AE ticket";

    public static ProcessingOptions Parse(IEnumerable<string> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        var options = ProcessingOptions.Default;
        var operations = Operations.None;
        double? enlarge = null;
        // The size values are kept as typed (in the ticket's unit) until the whole list is read, so the place of unit does not matter.
        var sizes = new Dictionary<string, (string Raw, double Value)>();
        var centimetres = false;

        foreach (var raw in parameters)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;

            var text = raw.Trim();
            var eq = text.IndexOf('=');
            var name = (eq < 0 ? text : text[..eq]).Trim().ToLowerInvariant();
            var value = eq < 0 ? null : text[(eq + 1)..].Trim();

            switch (name)
            {
                case "8bit" when value is null:
                    operations |= Operations.EightBit;
                    break;
                case "baseline" when value is null:
                    operations |= Operations.Baseline;
                    break;
                case "resample" or "upsample":
                    // v0.1 took the ppi here (upsample=300); it now comes from the resolution rules in Settings.
                    if (value is not null) throw new ParameterException(PpiInTicketMessage);
                    operations |= Operations.Resample;
                    break;
                case "output":
                    options = options with { Output = ParseEnum<OutputMode>(raw, value) };
                    break;
                case "missingppi":
                    options = options with { MissingPpi = ParseMissingPpi(raw, value) };
                    break;
                case "filter":
                    options = options with { Filter = ParseEnum<ResampleFilter>(raw, value) };
                    break;
                case "quality":
                    options = options with { JpegQuality = ParseInt(raw, value, 1, 100) };
                    break;
                case "width" or "height" or "fullwidth" or "fullheight":
                    sizes[name] = (raw, ParseNumber(raw, value, allowZero: false));
                    break;
                case "cutleft" or "cuttop":
                    sizes[name] = (raw, ParseNumber(raw, value, allowZero: true));
                    break;
                case "unit":
                    centimetres = ParseUnit(raw, value);
                    break;
                case "enlarge":
                    enlarge = ParseMillimetres(raw, value, MaxEnlargeMm, allowZero: true);
                    break;
                case "result" when value is null:
                    options = options with { WriteResult = true };
                    break;
                default:
                    throw new ParameterException($"Unknown parameter '{raw}'.");
            }
        }

        var factor = centimetres ? 10 : 1;
        double? Mm(string key) => sizes.TryGetValue(key, out var size) ? CheckMax(size.Raw, size.Value * factor, centimetres) : null;
        var width = Mm("width");
        var height = Mm("height");
        var fullWidth = Mm("fullwidth");
        var fullHeight = Mm("fullheight");
        var cutLeft = Mm("cutleft");
        var cutTop = Mm("cuttop");

        if (width.HasValue != height.HasValue)
        {
            throw new ParameterException("width and height must be given together.");
        }
        var cutGiven = new[] { fullWidth, fullHeight, cutLeft, cutTop }.Count(v => v.HasValue);
        if (cutGiven is > 0 and < 4)
        {
            throw new ParameterException("fullwidth, fullheight, cutleft and cuttop must be given together.");
        }
        if (cutGiven == 4 && !width.HasValue)
        {
            throw new ParameterException("fullwidth, fullheight, cutleft and cuttop need width and height.");
        }
        // enlarge=0 says "no enlargement" (so a ticket can say it either way); only a real enlargement needs a size.
        if (enlarge > 0 && !width.HasValue)
        {
            throw new ParameterException("enlarge needs width and height.");
        }
        if (width.HasValue)
        {
            var cut = cutGiven == 4 ? new WallpaperCut(fullWidth!.Value, fullHeight!.Value, cutLeft!.Value, cutTop!.Value) : null;
            options = options with { Page = new PageSize(width.Value, height!.Value, enlarge ?? 0, cut), WriteResult = true };
        }

        return operations == Operations.None ? options : options with { Operations = operations };
    }

    private const double MaxPageMm = 15000;
    private const double MaxEnlargeMm = 10;

    // A plain number with decimal point or comma, above 0 (or 0 itself with allowZero); the limit is checked once the unit is known.
    private static double ParseNumber(string raw, string? value, bool allowZero)
    {
        var text = value?.Replace(',', '.');
        if (!double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)
            || !(n > 0 || (allowZero && n == 0)))
        {
            var lowest = allowZero ? "from 0" : "above 0";
            throw new ParameterException($"Invalid value in '{raw}': expected a number {lowest}.");
        }
        return n;
    }

    // The limit is in millimetres; the message names the unit the ticket used.
    private static double CheckMax(string raw, double mm, bool centimetres)
    {
        if (mm > MaxPageMm)
        {
            var max = centimetres ? MaxPageMm / 10 : MaxPageMm;
            throw new ParameterException($"Invalid value in '{raw}': expected at most {max.ToString(CultureInfo.InvariantCulture)} {(centimetres ? "centimetres" : "millimetres")}.");
        }
        return mm;
    }

    // True for cm.
    private static bool ParseUnit(string raw, string? value) => value?.ToLowerInvariant() switch
    {
        "mm" => false,
        "cm" => true,
        _ => throw new ParameterException($"Invalid value in '{raw}': expected one of mm, cm."),
    };

    // Millimetres with decimal point or comma; more than 0 (or 0 itself with allowZero) and at most max.
    private static double ParseMillimetres(string raw, string? value, double max, bool allowZero = false)
    {
        var text = value?.Replace(',', '.');
        if (!double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var mm)
            || !((mm > 0 || (allowZero && mm == 0)) && mm <= max))
        {
            var lowest = allowZero ? "from 0" : "above 0";
            throw new ParameterException($"Invalid value in '{raw}': expected a number of millimetres {lowest} and at most {max.ToString(CultureInfo.InvariantCulture)}.");
        }
        return mm;
    }

    // The documented value is "72"; the enum member is Assume72.
    private static MissingPpiPolicy ParseMissingPpi(string raw, string? value) => value switch
    {
        "72" => MissingPpiPolicy.Assume72,
        _ when string.Equals(value, "skip", StringComparison.OrdinalIgnoreCase) => MissingPpiPolicy.Skip,
        _ when string.Equals(value, "error", StringComparison.OrdinalIgnoreCase) => MissingPpiPolicy.Error,
        _ => throw new ParameterException($"Invalid value in '{raw}': expected one of 72, skip, error."),
    };

    private static int ParseInt(string raw, string? value, int min, int max)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < min || n > max)
        {
            throw new ParameterException($"Invalid value in '{raw}': expected a whole number from {min} to {max}.");
        }
        return n;
    }

    private static T ParseEnum<T>(string raw, string? value) where T : struct, Enum
    {
        var names = Enum.GetNames<T>();
        var match = names.FirstOrDefault(n => string.Equals(n, value, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            return Enum.Parse<T>(match);
        }
        var allowed = string.Join(", ", names.Select(n => n.ToLowerInvariant()));
        throw new ParameterException($"Invalid value in '{raw}': expected one of {allowed}.");
    }
}
