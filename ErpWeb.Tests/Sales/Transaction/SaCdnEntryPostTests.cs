using System.Reflection;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.UI.Components.Common.OperatorError;
using ErpWeb.UI.Sales.Transactions;
using ErpWeb.UI.Services;
using Microsoft.AspNetCore.Components;
using Moq;

namespace ErpWeb.Tests.Sales.Transaction;

[Trait(TestCategories.Name, TestCategories.Sales)]
[Trait(TestCategories.Name, TestCategories.SalesShared)]
public class SaCdnEntryPostTests
{
    private sealed class TestNavigationManager : NavigationManager
    {
        public List<string> Navigations { get; } = [];

        public TestNavigationManager(string baseUri, string currentUri)
        {
            Initialize(baseUri, currentUri);
        }

        protected override void NavigateToCore(string uri, NavigationOptions options)
        {
            Navigations.Add(uri);
            Uri = ToAbsoluteUri(uri).ToString();
        }
    }

    private sealed class TestableSaCdn : SaCdn
    {
        public bool ShowNextAction => ShowCdnNextAction;
        public bool CanPost => CanPostCdn;
        public string NextActionText => CdnNextActionText;
        public string NextActionHint => CdnNextActionHint;
        public bool NextActionEnabled => CdnNextActionEnabled;
        public string ConfirmHeader => PostConfirmHeader;
        public string ConfirmCopy => PostConfirmCopy;
        public bool IsConfirmPostVisible => ConfirmPostVisible;
        public bool IsConcurrencyVisible => ConcurrencyVisible;
        public string? CurrentStatus => StatusDisplay;
        public string? CurrentStatusMessage => StatusMessage;
        public string? CurrentErrorMessage => ErrorMessage;
        public bool CanUseEInvoiceFlag => CanUseEInvoice;
        public ErpOperatorFailureView? CurrentOperatorFailure => OperatorFailure;

        public Task LoadParametersAsync() => OnParametersSetAsync();
        public void TriggerNextAction() => OnCdnNextAction();
        public void TriggerCancelPost() => CancelPost();
        public Task TriggerConfirmPostAsync() => ConfirmPostAsync();
        public void TriggerMarkDirty() => MarkDirtyOnly();
        public void TriggerDismissError() => DismissError();
    }

    private static (TestableSaCdn Page, Mock<ISaCdnService> Cdns, TestNavigationManager Nav) CreatePage(
        string route,
        string mode,
        string? docNo,
        SaCdnDocument? document,
        bool canPost = true,
        bool canEdit = true,
        bool canAdd = true)
    {
        var navManager = new TestNavigationManager("https://erp.local/", $"https://erp.local{route}");
        var cdns = new Mock<ISaCdnService>();
        cdns.Setup(x => x.GetLookupsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkLookups([], [], []));
        cdns.Setup(x => x.GetCustomerDefaultsAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkDefaults(new SaCdnCustomerDefaults
            {
                CustCode = document?.CustCode ?? "C01",
                CustName = document?.CustName ?? "Customer One",
                Currency = "MYR",
                CurrRate = 1m,
                CurrRateValid = true,
                Taxable = false
            }));
        cdns.Setup(x => x.GetInvoiceReservationsAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkReservations(new SaCdnInvoiceReservationSummary()));

        if (document is not null)
        {
            cdns.Setup(x => x.GetAsync(document.DocNo, It.IsAny<CancellationToken>()))
                .ReturnsAsync(SaCdnOperationResult.OkDocument(document));
        }

        var lookups = new Mock<ISaCustLookupService>();
        lookups.Setup(x => x.ListCountriesForAssignmentAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        lookups.Setup(x => x.ListStatesForAssignmentAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        lookups.Setup(x => x.ListSalesRepsForAssignmentAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var salesRef = new Mock<ISaSalesRefService>();
        var dates = new Mock<ICurrentDateService>();
        dates.SetupGet(x => x.Today).Returns(new DateTime(2026, 9, 2));

        var rights = new Mock<IAccessRightService>();
        rights.Setup(x => x.CanAsync(It.IsAny<string>(), PermissionCodes.Add, It.IsAny<CancellationToken>())).ReturnsAsync(canAdd);
        rights.Setup(x => x.CanAsync(It.IsAny<string>(), PermissionCodes.Edit, It.IsAny<CancellationToken>())).ReturnsAsync(canEdit);
        rights.Setup(x => x.CanAsync(It.IsAny<string>(), PermissionCodes.Post, It.IsAny<CancellationToken>())).ReturnsAsync(canPost);
        rights.Setup(x => x.CanAsync(It.IsAny<string>(), PermissionCodes.PriceOverride, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var page = new TestableSaCdn
        {
            Mode = mode,
            DocNo = docNo
        };

        SetProperty(page, "Navigation", new AppNavigation(navManager));
        SetProperty(page, "Cdns", cdns.Object);
        SetProperty(page, "Lookups", lookups.Object);
        SetProperty(page, "SalesRefService", salesRef.Object);
        SetProperty(page, "Dates", dates.Object);
        SetProperty(page, "AccessRights", rights.Object);
        SetProperty(page, "PostSaveNotices", new EntryPostSaveNoticeService());

        return (page, cdns, navManager);
    }

    private static SaCdnDocument BuildDocument(
        string docNo = "CN-0001",
        string type = "CN",
        string status = SaCdnStatuses.New,
        bool returnStock = false,
        bool isArchived = false,
        byte[]? rowVersion = null) =>
        new()
        {
            DocNo = docNo,
            Type = type,
            Status = status,
            IsArchived = isArchived,
            DocDate = new DateTime(2026, 9, 2),
            CustCode = "C01",
            CustName = "Customer One",
            Currency = "MYR",
            CurrRate = 1m,
            SalesmanCode = "SM1",
            ReturnStock = returnStock,
            GrossAmnt = 100m,
            Taxes = 0m,
            TotAmnt = 100m,
            RowVersion = rowVersion ?? [1, 2, 3, 4],
            Lines =
            [
                new SaCdnLineDto
                {
                    Line = 1,
                    ICode = "ITEM1",
                    IDesc = "Item One",
                    Qty = 2m,
                    UnitPrice = 50m,
                    NetAmount = 100m,
                    TaxAmt = 0m,
                    ItemGlCode = "4000",
                    StockControl = true
                }
            ]
        };

    private static void SetProperty(object target, string propertyName, object value)
    {
        var type = target.GetType();
        PropertyInfo? prop = null;
        while (type is not null && prop is null)
        {
            prop = type.GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            type = type.BaseType;
        }

        Assert.NotNull(prop);
        prop!.SetValue(target, value);
    }

    [Fact]
    public async Task Clean_Saved_CreditNote_Can_Post_From_Entry_And_Redirects_To_View_Preserving_ReturnUrl()
    {
        var rv = new byte[] { 9, 8, 7, 6 };
        var doc = BuildDocument("CN-0001", "CN", SaCdnStatuses.New, returnStock: false, rowVersion: rv);
        var (page, cdns, nav) = CreatePage(
            "/sales/credit-notes/edit/CN-0001?returnUrl=%2Fsales%2Finquiry%2Fcdn",
            "edit",
            "CN-0001",
            doc);

        IReadOnlyList<SaCdnKeyedRequest>? postedItems = null;
        cdns.Setup(x => x.PostAsync(It.IsAny<IReadOnlyList<SaCdnKeyedRequest>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<SaCdnKeyedRequest>, CancellationToken>((items, _) => postedItems = items)
            .ReturnsAsync(SaCdnOperationResult.OkPosting([SaCdnPostingItemResult.Posted("CN-0001")]));

        await page.LoadParametersAsync();

        Assert.True(page.ShowNextAction);
        Assert.True(page.CanPost);
        Assert.True(page.NextActionEnabled);
        Assert.Equal("POST CREDIT NOTE", page.NextActionText);
        Assert.Equal("Post credit note?", page.ConfirmHeader);

        page.TriggerNextAction();
        Assert.True(page.IsConfirmPostVisible);

        await page.TriggerConfirmPostAsync();

        Assert.False(page.IsConfirmPostVisible);
        Assert.NotNull(postedItems);
        var keyed = Assert.Single(postedItems!);
        Assert.Equal("CN-0001", keyed.DocNo);
        Assert.Equal(rv, keyed.RowVersion);
        Assert.Equal("/sales/credit-notes/view/CN-0001?returnUrl=%2Fsales%2Finquiry%2Fcdn", Assert.Single(nav.Navigations));
    }

    [Fact]
    public async Task Clean_Saved_DebitNote_Uses_DebitNote_Labels_And_Redirects_To_DebitNote_View()
    {
        var doc = BuildDocument("DN-0001", "DN", SaCdnStatuses.New);
        var (page, cdns, nav) = CreatePage("/sales/debit-notes/edit/DN-0001", "edit", "DN-0001", doc);
        cdns.Setup(x => x.PostAsync(It.IsAny<IReadOnlyList<SaCdnKeyedRequest>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkPosting([SaCdnPostingItemResult.Posted("DN-0001")]));

        await page.LoadParametersAsync();

        Assert.True(page.ShowNextAction);
        Assert.True(page.CanPost);
        Assert.Equal("POST DEBIT NOTE", page.NextActionText);
        Assert.Equal("Post debit note?", page.ConfirmHeader);

        page.TriggerNextAction();
        await page.TriggerConfirmPostAsync();

        Assert.Equal("/sales/debit-notes/view/DN-0001", Assert.Single(nav.Navigations));
    }

    [Fact]
    public async Task CreditNote_With_ReturnStock_Mentions_Stock_Return_In_Hint_And_Confirmation()
    {
        var doc = BuildDocument("CN-0002", "CN", SaCdnStatuses.New, returnStock: true);
        var (page, _, _) = CreatePage("/sales/credit-notes/edit/CN-0002", "edit", "CN-0002", doc);

        await page.LoadParametersAsync();

        Assert.Contains("return stock", page.NextActionHint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("return stock", page.ConfirmCopy, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Dirty_Edit_Disables_Post_Action_And_Prompts_Save_First()
    {
        var doc = BuildDocument("CN-0003", "CN", SaCdnStatuses.New);
        var (page, _, _) = CreatePage("/sales/credit-notes/edit/CN-0003", "edit", "CN-0003", doc);

        await page.LoadParametersAsync();
        page.TriggerMarkDirty();

        Assert.True(page.ShowNextAction);
        Assert.False(page.CanPost);
        Assert.False(page.NextActionEnabled);
        Assert.Contains("Save changes before posting", page.NextActionHint, StringComparison.OrdinalIgnoreCase);

        page.TriggerNextAction();
        Assert.False(page.IsConfirmPostVisible);
        Assert.Contains("Save changes before posting", page.CurrentStatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("new", null, SaCdnStatuses.New, false, true)]
    [InlineData("edit", "CN-0004", SaCdnStatuses.Posted, false, true)]
    [InlineData("edit", "CN-0004", SaCdnStatuses.New, true, true)]
    [InlineData("edit", "CN-0004", SaCdnStatuses.New, false, false)]
    public async Task Post_Action_Is_Hidden_When_Ineligible_Or_Unauthorized(
        string mode,
        string? docNo,
        string status,
        bool isArchived,
        bool canPost)
    {
        var doc = docNo is null ? null : BuildDocument(docNo, "CN", status, isArchived: isArchived);
        var route = docNo is null ? "/sales/credit-notes/new" : $"/sales/credit-notes/{mode}/{docNo}";
        var (page, _, _) = CreatePage(route, mode, docNo, doc, canPost: canPost);

        await page.LoadParametersAsync();

        Assert.False(page.ShowNextAction);
        Assert.False(page.CanPost);
    }

    [Fact]
    public async Task Posting_From_View_Mode_Reloads_Posted_Document_In_Place()
    {
        var draft = BuildDocument("CN-0005", "CN", SaCdnStatuses.New, rowVersion: [1, 1]);
        var posted = BuildDocument("CN-0005", "CN", SaCdnStatuses.Posted, rowVersion: [2, 2]);
        var (page, cdns, nav) = CreatePage("/sales/credit-notes/view/CN-0005", "view", "CN-0005", draft, canPost: true, canEdit: false);

        var getCount = 0;
        cdns.Setup(x => x.GetAsync("CN-0005", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => SaCdnOperationResult.OkDocument(++getCount == 1 ? draft : posted));
        cdns.Setup(x => x.PostAsync(It.IsAny<IReadOnlyList<SaCdnKeyedRequest>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkPosting([SaCdnPostingItemResult.Posted("CN-0005")]));

        await page.LoadParametersAsync();
        Assert.True(page.ShowNextAction);
        Assert.True(page.CanPost);

        page.TriggerNextAction();
        await page.TriggerConfirmPostAsync();

        Assert.Empty(nav.Navigations);
        Assert.Equal(SaCdnStatuses.Posted, page.CurrentStatus);
        Assert.False(page.ShowNextAction);
        Assert.True(page.CanUseEInvoiceFlag);
        Assert.Contains("posted", page.CurrentStatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Posting_Concurrency_Conflict_Opens_Reload_Dialog()
    {
        var doc = BuildDocument("CN-0006", "CN", SaCdnStatuses.New);
        var (page, cdns, nav) = CreatePage("/sales/credit-notes/edit/CN-0006", "edit", "CN-0006", doc);

        cdns.Setup(x => x.PostAsync(It.IsAny<IReadOnlyList<SaCdnKeyedRequest>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkPosting(
            [
                SaCdnPostingItemResult.Failed("CN-0006", SaCdnReasonCodes.Concurrency, "Document was changed by another user.")
            ]));

        await page.LoadParametersAsync();
        page.TriggerNextAction();
        await page.TriggerConfirmPostAsync();

        Assert.True(page.IsConcurrencyVisible);
        Assert.Empty(nav.Navigations);
    }

    [Fact]
    public async Task Posting_Structured_Failure_Populates_OperatorFailure_And_Dismiss_Clears_It()
    {
        var doc = BuildDocument("CN-0007", "CN", SaCdnStatuses.New, returnStock: true);
        var (page, cdns, nav) = CreatePage("/sales/credit-notes/edit/CN-0007", "edit", "CN-0007", doc);

        var opError = new ErpOperatorError
        {
            PresentationCode = "SALES.CLOSED_PERIOD",
            Title = "Accounting period is closed",
            Explanation = "Cannot post CN-0007 into a closed period.",
            NextStep = "Choose an open document date or reopen the period."
        };
        cdns.Setup(x => x.PostAsync(It.IsAny<IReadOnlyList<SaCdnKeyedRequest>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkPosting(
            [
                SaCdnPostingItemResult.Failed("CN-0007", "Period closed.", opError)
            ]));

        await page.LoadParametersAsync();
        page.TriggerNextAction();
        await page.TriggerConfirmPostAsync();

        Assert.Empty(nav.Navigations);
        Assert.NotNull(page.CurrentOperatorFailure);
        Assert.Contains("Accounting period is closed", page.CurrentOperatorFailure!.Headline);

        page.TriggerDismissError();
        Assert.Null(page.CurrentOperatorFailure);
        Assert.Null(page.CurrentErrorMessage);
    }

    [Fact]
    public void SaCdn_Razor_Matches_Invoice_NextAction_And_Safe_Post_Popup_Contract()
    {
        var razor = File.ReadAllText(Path.Combine(ResolveRepositoryRoot(), "ErpWeb.UI", "Sales", "Transactions", "SaCdn.razor"));

        Assert.Contains("<SaDocNextActionBar Visible=\"@ShowCdnNextAction\"", razor);
        Assert.Contains("ActionText=\"@CdnNextActionText\"", razor);
        Assert.Contains("OnClick=\"@OnCdnNextAction\"", razor);
        Assert.Contains("<ErpOperatorFailureBanner Failure=\"OperatorFailure\" OnDismiss=\"DismissError\" />", razor);
        Assert.Contains("@bind-Visible=\"@ConfirmPostVisible\"", razor);
        Assert.Contains("RenderStyle=\"ButtonRenderStyle.Success\" Text=\"@CdnNextActionText\" Click=\"@ConfirmPostAsync\" Enabled=\"@(!IsSubmitting && CanPostCdn)\"", razor);
    }

    private static string ResolveRepositoryRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory }.Distinct())
        {
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "ErpWeb.slnx")))
                {
                    return directory.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("Unable to locate the repository root containing ErpWeb.slnx.");
    }
}
