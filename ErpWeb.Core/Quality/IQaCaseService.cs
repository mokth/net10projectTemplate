namespace ErpWeb.Core.Quality;

public interface IQaCaseService
{
    Task<QaResult> SearchAsync(QaListQuery query, CancellationToken cancellationToken = default);

    Task<QaResult> ListBySourceAsync(string sourceType, long sourceHeaderId, CancellationToken cancellationToken = default);

    Task<QaResult> ListBySourcesAsync(IReadOnlyCollection<string> sourceTypes, long sourceHeaderId, CancellationToken cancellationToken = default);

    Task<QaResult> ListByLotsAsync(string sourceType, IReadOnlyCollection<long> lotIds, CancellationToken cancellationToken = default);

    Task<QaResult> GetInquiryAsync(QaInquiryQuery query, CancellationToken cancellationToken = default);

    Task<QaResult> GetWorkloadAsync(CancellationToken cancellationToken = default);

    Task<QaResult> ExportInquiryAsync(QaInquiryQuery query, CancellationToken cancellationToken = default);

    Task<QaResult> GetAsync(string caseNo, CancellationToken cancellationToken = default);

    Task<QaResult> SaveDraftAsync(QaCaseSaveCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> CreateAndSubmitAsync(QaCaseSaveCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> SubmitAsync(QaReviewCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> StartInspectionAsync(QaReviewCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> SaveInspectionAsync(QaInspectionSaveCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> SaveInspectionAndSubmitForReviewAsync(QaInspectionSaveCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> CompleteInspectionAsync(QaInspectionSaveCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> SubmitForReviewAsync(QaReviewCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> WithdrawForInspectionAsync(QaReviewCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> ReturnToInspectorAsync(QaReviewCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> ApproveAsync(QaReviewCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> RejectAsync(QaReviewCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> CloseAsync(QaReviewCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> ReleaseHoldAsync(QaReviewCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> CancelAsync(QaReviewCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> DeleteDraftAsync(QaReviewCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> SearchSourcesAsync(QaSourceQuery query, CancellationToken cancellationToken = default);

    Task<QaResult> SaveActionAsync(QaActionSaveCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> StartActionAsync(QaActionUpdateCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> ReassignActionAsync(QaActionUpdateCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> CompleteActionAsync(QaActionUpdateCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> CancelActionAsync(QaActionUpdateCommand command, CancellationToken cancellationToken = default);

    Task<QaResult> ReinspectAsync(QaReviewCommand command, CancellationToken cancellationToken = default);
}
