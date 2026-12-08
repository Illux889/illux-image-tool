using Illux.ImageTool.Options;

namespace Illux.ImageTool.Batch;

/// <summary>The status AE routes a file on (design spec 6.4), written to its result file.</summary>
public enum ProductionStatus { Ready, Fixed, Failed }

public static class ProductionStatuses
{
    /// <summary>
    /// Error → <see cref="ProductionStatus.Failed"/>; a warning, or a correction of something that was asked to be right,
    /// → <see cref="ProductionStatus.Fixed"/>; otherwise <see cref="ProductionStatus.Ready"/>.
    /// </summary>
    public static ProductionStatus Of(Status status, bool corrected) => status switch
    {
        Status.Error => ProductionStatus.Failed,
        Status.Warning => ProductionStatus.Fixed,
        _ => corrected ? ProductionStatus.Fixed : ProductionStatus.Ready,
    };

    /// <summary>The text in the result file and the log: <c>READY</c>, <c>FIXED</c> or <c>FAILED</c>.</summary>
    public static string ToText(this ProductionStatus status) => status switch
    {
        ProductionStatus.Ready => "READY",
        ProductionStatus.Fixed => "FIXED",
        ProductionStatus.Failed => "FAILED",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    /// <summary>The production status of one processed file.</summary>
    public static ProductionStatus Of(FileResult result) => Of(result.Status, result.Corrected);
}
