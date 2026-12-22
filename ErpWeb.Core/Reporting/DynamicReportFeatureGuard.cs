using ErpWeb.Core.Menus;
using ErpWeb.Core.Services;
using Microsoft.Extensions.Configuration;

namespace ErpWeb.Core.Reporting;

public sealed class DynamicReportFeatureGuard : IDynamicReportFeatureGuard
{
    public const string ConfigKey = "Features:DynamicReports";

    private readonly IConfiguration _configuration;
    private readonly ICurrentUserService _currentUser;

    public DynamicReportFeatureGuard(IConfiguration configuration, ICurrentUserService currentUser)
    {
        _configuration = configuration;
        _currentUser = currentUser;
    }

    public bool IsEnabled => _configuration.GetValue<bool>(ConfigKey);

    public bool IsSystemAdmin() =>
        _currentUser.IsAuthenticated
        && !_currentUser.MustChangePassword
        && (_currentUser.IsInRole(AccessRightService.SystemAdminRole)
            || string.Equals(_currentUser.UserLevel, AccessRightService.SystemAdminRole, StringComparison.OrdinalIgnoreCase));

    public bool CanShowMenu(string menuCode)
    {
        if (!DynamicReportModules.IsDynamicReportMenu(menuCode))
        {
            return true;
        }

        if (!IsEnabled)
        {
            return false;
        }

        if (DynamicReportModules.IsSetupMenu(menuCode))
        {
            return IsSystemAdmin();
        }

        return true;
    }
}
