namespace ErpWeb.Core.Quality;

public sealed record QaOutcomeDisplay(
    string Key,
    string Label,
    string ShortLabel,
    string BadgeCss,
    int Priority);

public static class QaOutcomeDisplayHelper
{
    public static QaOutcomeDisplay ForCase(
        string? status,
        decimal acceptedQty,
        decimal rejectedQty,
        decimal reworkQty,
        decimal holdQty)
    {
        var normalized = (status ?? string.Empty).Trim().ToUpperInvariant();
        return normalized switch
        {
            QaCaseStatuses.Draft => new("draft", "QA: Draft", "Draft", "qa-pill--neutral", 10),
            QaCaseStatuses.Submitted or QaCaseStatuses.InInspection =>
                new("to-inspect", "QA: To Inspect", "To Inspect", "qa-pill--info", 30),
            QaCaseStatuses.PendingReview =>
                new("pending-approval", "QA: Pending Approval", "Pending Approval", "qa-pill--warn", 40),
            QaCaseStatuses.Rejected =>
                new("rejected", "QA: Rejected", "Rejected", "qa-pill--err", 60),
            QaCaseStatuses.Cancelled =>
                new("cancelled", "QA: Cancelled", "Cancelled", "qa-pill--neutral", 0),
            QaCaseStatuses.Approved or QaCaseStatuses.Closed =>
                ForFinalized(acceptedQty, rejectedQty, reworkQty, holdQty),
            _ => new("unknown", $"QA: {QaLabels.Status(status)}", QaLabels.Status(status), "qa-pill--neutral", 5)
        };
    }

    public static QaOutcomeDisplay ForCase(QaCaseListRow row) =>
        ForCase(row.Status, row.AcceptedQty, row.RejectedQty, row.ReworkQty, row.HoldQty);

    public static QaOutcomeDisplay? SummarizeCases(IEnumerable<QaCaseListRow> rows)
    {
        QaOutcomeDisplay? worst = null;
        foreach (var row in rows)
        {
            if (string.Equals(row.Status, QaCaseStatuses.Cancelled, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var current = ForCase(row);
            if (worst is null || current.Priority > worst.Priority)
            {
                worst = current;
            }
        }

        return worst;
    }

    private static QaOutcomeDisplay ForFinalized(
        decimal acceptedQty,
        decimal rejectedQty,
        decimal reworkQty,
        decimal holdQty)
    {
        var nonAccept = Math.Max(0m, rejectedQty) + Math.Max(0m, reworkQty) + Math.Max(0m, holdQty);
        if (nonAccept <= 0m)
        {
            return new("passed", "QA: Passed", "Passed", "qa-pill--ok", 20);
        }

        if (acceptedQty > 0m)
        {
            var label = $"QA: Partial ({acceptedQty:0.####} Acc / {nonAccept:0.####} Issue)";
            var shortLabel = $"Partial ({acceptedQty:0.####} / {nonAccept:0.####})";
            return new("partial", label, shortLabel, "qa-pill--warn", 50);
        }

        return new("failed", "QA: Failed", "Failed", "qa-pill--err", 60);
    }
}
