using ErpWeb.Core.Quality;

namespace ErpWeb.Tests.Quality;

[Trait(TestCategories.Name, TestCategories.Quality)]
public class QaOutcomeDisplayHelperTests
{
    [Theory]
    [InlineData(QaCaseStatuses.Approved)]
    [InlineData(QaCaseStatuses.Closed)]
    public void Finalized_with_zero_defects_renders_passed(string status)
    {
        var outcome = QaOutcomeDisplayHelper.ForCase(status, acceptedQty: 100m, rejectedQty: 0m, reworkQty: 0m, holdQty: 0m);
        Assert.Equal("passed", outcome.Key);
        Assert.Equal("QA: Passed", outcome.Label);
        Assert.Equal("qa-pill--ok", outcome.BadgeCss);
    }

    [Theory]
    [InlineData(QaCaseStatuses.Approved)]
    [InlineData(QaCaseStatuses.Closed)]
    public void Finalized_with_accept_and_reject_renders_partial_not_passed(string status)
    {
        var outcome = QaOutcomeDisplayHelper.ForCase(status, acceptedQty: 80m, rejectedQty: 15m, reworkQty: 5m, holdQty: 0m);
        Assert.Equal("partial", outcome.Key);
        Assert.Equal("QA: Partial (80 Acc / 20 Issue)", outcome.Label);
        Assert.Equal("qa-pill--warn", outcome.BadgeCss);
        Assert.DoesNotContain("Passed", outcome.Label, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(QaCaseStatuses.Approved)]
    [InlineData(QaCaseStatuses.Closed)]
    public void Finalized_with_zero_accept_and_defects_renders_failed_not_passed(string status)
    {
        var outcome = QaOutcomeDisplayHelper.ForCase(status, acceptedQty: 0m, rejectedQty: 10m, reworkQty: 0m, holdQty: 0m);
        Assert.Equal("failed", outcome.Key);
        Assert.Equal("QA: Failed", outcome.Label);
        Assert.Equal("qa-pill--err", outcome.BadgeCss);
        Assert.DoesNotContain("Passed", outcome.Label, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Open_and_rejected_statuses_map_cleanly()
    {
        Assert.Equal("QA: Draft", QaOutcomeDisplayHelper.ForCase(QaCaseStatuses.Draft, 0, 0, 0, 0).Label);
        Assert.Equal("QA: To Inspect", QaOutcomeDisplayHelper.ForCase(QaCaseStatuses.Submitted, 0, 0, 0, 0).Label);
        Assert.Equal("QA: To Inspect", QaOutcomeDisplayHelper.ForCase(QaCaseStatuses.InInspection, 0, 0, 0, 0).Label);
        Assert.Equal("QA: Pending Approval", QaOutcomeDisplayHelper.ForCase(QaCaseStatuses.PendingReview, 0, 0, 0, 0).Label);
        Assert.Equal("QA: Rejected", QaOutcomeDisplayHelper.ForCase(QaCaseStatuses.Rejected, 0, 0, 0, 0).Label);
    }

    [Fact]
    public void SummarizeCases_picks_worst_active_or_defective_outcome_and_ignores_cancelled()
    {
        var cases = new[]
        {
            new QaCaseListRow { CaseNo = "QC1", Status = QaCaseStatuses.Approved, AcceptedQty = 10m },
            new QaCaseListRow { CaseNo = "QC2", Status = QaCaseStatuses.Cancelled, RejectedQty = 10m },
            new QaCaseListRow { CaseNo = "QC3", Status = QaCaseStatuses.Submitted },
            new QaCaseListRow { CaseNo = "QC4", Status = QaCaseStatuses.Approved, AcceptedQty = 5m, RejectedQty = 5m }
        };

        var summary = QaOutcomeDisplayHelper.SummarizeCases(cases);
        Assert.NotNull(summary);
        Assert.Equal("partial", summary!.Key);

        var withFailure = cases.Append(new QaCaseListRow
        {
            CaseNo = "QC5",
            Status = QaCaseStatuses.Approved,
            AcceptedQty = 0m,
            RejectedQty = 10m
        });
        var worst = QaOutcomeDisplayHelper.SummarizeCases(withFailure);
        Assert.NotNull(worst);
        Assert.Equal("failed", worst!.Key);
    }
}
