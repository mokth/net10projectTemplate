namespace ErpWeb.Core.Quality;

public interface IQaPolicyService
{
    Task<QaResult> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Read-only effective QA policy flags for any authenticated tenant user (e.g. warehouse or production clerks)
    /// without requiring Quality Settings or Quality Workbench admin access.
    /// </summary>
    Task<QaResult> GetEffectivePolicyAsync(CancellationToken cancellationToken = default);

    Task<QaResult> SaveAsync(QaPolicySaveCommand command, CancellationToken cancellationToken = default);
}
