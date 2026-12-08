using Illux.ImageTool.Options;
using Illux.ImageTool.Runtime;

namespace Illux.ImageTool.Batch;

/// <summary>Runs all inputs of one AE task and writes the log (spec 6): one line per file, then <c>Result: …</c>.</summary>
public static class BatchRunner
{
    /// <summary>Returns the worst status of all files; an empty input list is a Warning.</summary>
    /// <param name="warnings">Problems found before the run (e.g. invalid resolution rules); logged first, each makes the result at least a Warning.</param>
    public static async Task<Status> RunAsync(
        IReadOnlyList<string> inputs, string outputFolder, ProcessingOptions options, TextWriter log, CancellationToken ct,
        IReadOnlyList<string>? warnings = null)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(log);

        var worst = Status.Ok;
        foreach (var warning in warnings ?? [])
        {
            log.WriteLine($"WARNING: {LogText.Clean(warning)}");
            worst = Status.Warning;
        }

        if (inputs.Count == 0)
        {
            log.WriteLine("WARNING: No input files");
            worst = Status.Warning;
        }
        else
        {
            var folderError = EnsureFolder(outputFolder);
            var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var claimedResults = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var input in inputs)
            {
                if (options.WriteResult)
                {
                    if (!claimedResults.Add(ResultFile.NameFor(input)))
                    {
                        // Its result file would replace the other file's: refused, and nothing is written for it.
                        var clash = new FileResult(input, Status.Error,
                            [$"result file name '{ResultFile.NameFor(input)}' is already used by another file in this batch"], []);
                        log.WriteLine(Line(clash, options.WriteResult));
                        worst = worst.Worst(clash.Status);
                        continue;
                    }
                    // A result file from an earlier run goes first: a run stopped in the middle of this file then leaves
                    // no status for it rather than the old one.
                    if (folderError is null) ResultFile.Remove(outputFolder, input);
                }
                ct.ThrowIfCancellationRequested();

                var result = folderError is null
                    ? await FileProcessor.ProcessAsync(input, outputFolder, options, NamePolicy.Overwrite, claimed, ct).ConfigureAwait(false)
                    : new FileResult(input, Status.Error, [folderError], []);
                if (options.WriteResult)
                {
                    // Without an output folder nothing is written, not even somewhere relative to the working folder.
                    result = folderError is null
                        ? WriteResult(outputFolder, result, options.Page)
                        : result with { Messages = [.. result.Messages, "cannot write the result file (no output folder)"] };
                }
                log.WriteLine(Line(result, options.WriteResult));
                worst = worst.Worst(result.Status);
            }
        }

        log.WriteLine($"Result: {(worst == Status.Ok ? "OK" : worst.ToString())} ({inputs.Count} files)");
        return worst;
    }

    /// <summary>Creates the output folder if needed (ruling R2); returns the reason when that is impossible.</summary>
    private static string? EnsureFolder(string outputFolder)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(outputFolder)) return "no output folder given";
            Directory.CreateDirectory(outputFolder);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return $"cannot create output folder '{outputFolder}': {ex.Message}";
        }
    }

    /// <summary>
    /// Writes the file's result file (design spec 6.4). When that fails the file is an Error: its outputs are removed (a
    /// failed file leaves no output) and the reason is added to its messages.
    /// </summary>
    private static FileResult WriteResult(string outputFolder, FileResult result, PageSize? ordered)
    {
        try
        {
            ResultFile.Write(outputFolder, result, ordered);
            return result;
        }
        catch (Exception ex)
        {
            foreach (var output in result.Outputs)
            {
                try { File.Delete(output); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            return result with
            {
                Status = Status.Error,
                Messages = [.. result.Messages, $"cannot write the result file ({FileProcessor.Describe(ex)})"],
                Outputs = [],
            };
        }
    }

    /// <param name="withStatus">With a result file the line also shows the production status: <c>card.pdf: FIXED: …</c>.</param>
    private static string Line(FileResult result, bool withStatus)
    {
        var prefix = result.Status switch { Status.Error => "ERROR: ", Status.Warning => "WARNING: ", _ => "" };
        var status = withStatus ? ProductionStatuses.Of(result).ToText() + ": " : "";
        var messages = result.Messages.Count == 0 ? "OK" : string.Join("; ", result.Messages);
        // File names (and messages quoting them) may hold control characters: one line per file all the same.
        return LogText.Clean($"{prefix}{Path.GetFileName(result.Input)}: {status}{messages}");
    }
}
