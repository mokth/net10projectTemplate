using ErpWeb.Extensions.Abstractions;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Admin;

public partial class AdminExtensions
{
    [Inject] IExtensionHealthService HealthService { get; set; } = default!;
    protected ExtensionHealthReport? Health;
    protected string? HealthError;
    protected bool HealthLoading;

    protected async Task CheckHealthAsync()
    {
        if (Loading || IsSubmitting || !Access.Allowed) return;
        var original = Access;
        Health = null;
        HealthError = null;
        HealthLoading = IsSubmitting = true;
        try
        {
            var report = await HealthService.CheckAsync();
            var current = await Administration.GetAccessAsync();
            if (current != original || !current.Allowed
                || report.CompanyCode != current.CompanyCode || report.BranchCode != current.BranchCode)
                throw new UnauthorizedAccessException();
            Health = report;
        }
        catch (UnauthorizedAccessException)
        {
            Access = ExtensionAdminAccess.Denied;
            View = null;
            PageBindings = [];
            HealthError = "Access or tenant scope changed. Refresh before checking again.";
            ErrorMessage = HealthError;
        }
        catch (Exception)
        {
            HealthError = "The health check could not be completed. Retry or contact deployment support.";
        }
        finally { HealthLoading = IsSubmitting = false; }
    }
}
