using System.Reflection;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.UI.Sales.Transactions;
using ErpWeb.UI.Services;
using Microsoft.AspNetCore.Components;
using Moq;

namespace ErpWeb.Tests.Sales.Transaction;

[Trait(TestCategories.Name, TestCategories.Sales)]
[Trait(TestCategories.Name, TestCategories.SalesShared)]
public class SaCdnInvoicePickerTests
{
    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager(string baseUri, string currentUri)
        {
            Initialize(baseUri, currentUri);
        }

        protected override void NavigateToCore(string uri, NavigationOptions options)
        {
            Uri = ToAbsoluteUri(uri).ToString();
        }
    }

    private sealed class TestableSaCdn : SaCdn
    {
        public bool IsInvoicePickerVisible => InvoicePickerVisible;
        public bool IsCandidateLinePickerVisible => CandidateLinePickerVisible;
        public bool IsConfirmSourceChangeVisible => ConfirmSourceChangeVisible;
        public bool IsConfirmRemoveLinesVisible => ConfirmRemoveLinesVisible;
        public string? CurrentInvNo => InvNo;
        public string? CurrentStatusMessage => StatusMessage;
        public string? CurrentCandidateError => CandidateLinePickerError;
        public string? CurrentSourceChangeMessage => SourceChangeConfirmMessage;
        public IReadOnlyList<SaCdnLineVm> CurrentLines => Lines;
        public IReadOnlyList<SaCdnInvoicePickerRow> CurrentInvoiceRows => InvoicePickerRows;
        public IReadOnlyList<SaCdnLineDto> CurrentCandidateLines => CandidateInvoiceLines;
        public IReadOnlyList<SaCdnLineDto> CurrentFilteredCandidateLines => FilteredCandidateLines;
        public IReadOnlyList<object> CurrentVisibleSelectedCandidateLines => VisibleSelectedCandidateLines;
        public int CurrentSelectedCandidateCount => SelectedCandidateCount;
        public int CurrentSelectedLinesCount => SelectedLinesCount;
        public decimal CurrentTotAmnt => TotAmnt;
        public bool CurrentReturnStock { get => ReturnStock; set => ReturnStock = value; }

        public Task LoadParametersAsync() => OnParametersSetAsync();
        public Task SelectCustomerAsync(string custCode) => OnCustCodeChanged(custCode);
        public Task TriggerOpenInvoicePickerAsync() => OpenInvoicePickerAsync();
        public Task TriggerOpenAddFromInvoiceAsync() => OpenAddFromInvoiceAsync();
        public void SetInvoiceSearch(string? value) => OnInvoicePickerSearchTextChanged(value);
        public Task TriggerSearchInvoicesAsync() => SearchInvoicePickerAsync();
        public Task TriggerOpenCandidateLinesAsync(string invNo) => OpenCandidateLinePickerForInvoiceAsync(invNo);
        public Task TriggerUseReferenceOnlyAsync(SaCdnInvoicePickerRow row) => UseInvoiceReferenceOnlyAsync(row);
        public void SetCandidateLineFilter(string? value) => OnCandidateLineSearchTextChanged(value);
        public void SetSelectedCandidateLines(IReadOnlyList<object> selected) => OnSelectedCandidateLinesChanged(selected);
        public Task TriggerAddSelectedCandidateLinesAsync() => AddSelectedCandidateLinesAsync();
        public Task TriggerCopyAllCandidateLinesAsync() => CopyAllCandidateLinesAsync();
        public void TriggerCancelSourceChange() => CancelSourceChange();
        public Task TriggerConfirmSourceChangeAsync() => ConfirmSourceChangeAsync();
        public void TriggerCloseCandidateLinePicker() => CloseCandidateLinePicker();
        public bool CheckIsCandidateLineAlreadyAdded(SaCdnLineDto row) => IsCandidateLineAlreadyAdded(row);
        public void SetSelectedGridLines(IReadOnlyList<object> selected) => OnSelectedLinesChanged(selected);
        public void TriggerRequestRemoveSelectedLines() => RequestRemoveSelectedLines();
        public void TriggerRequestClearAllLines() => RequestClearAllLines();
        public void TriggerConfirmRemoveLines() => ConfirmRemoveLines();
        public void TriggerCancelRemoveLines() => CancelRemoveLines();
    }

    private static (TestableSaCdn Page, Mock<ISaCdnService> Cdns) CreateNewCreditNotePage()
    {
        var navManager = new TestNavigationManager("https://erp.local/", "https://erp.local/sales/credit-notes/new");
        var cdns = new Mock<ISaCdnService>();
        cdns.Setup(x => x.GetLookupsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkLookups([], [], []));
        cdns.Setup(x => x.GetCustomerDefaultsAsync("C01", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkDefaults(new SaCdnCustomerDefaults
            {
                CustCode = "C01",
                CustName = "Customer One",
                Currency = "MYR",
                CurrRate = 1m,
                CurrRateValid = true,
                SalesmanCode = "SM1",
                Taxable = false
            }));
        cdns.Setup(x => x.GetInvoiceReservationsAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkReservations(new SaCdnInvoiceReservationSummary()));

        var lookups = new Mock<ISaCustLookupService>();
        lookups.Setup(x => x.ListCountriesForAssignmentAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        lookups.Setup(x => x.ListStatesForAssignmentAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        lookups.Setup(x => x.ListSalesRepsForAssignmentAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var salesRef = new Mock<ISaSalesRefService>();
        var dates = new Mock<ICurrentDateService>();
        dates.SetupGet(x => x.Today).Returns(new DateTime(2026, 12, 24));

        var rights = new Mock<IAccessRightService>();
        rights.Setup(x => x.CanAsync(It.IsAny<string>(), PermissionCodes.Add, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        rights.Setup(x => x.CanAsync(It.IsAny<string>(), PermissionCodes.Edit, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        rights.Setup(x => x.CanAsync(It.IsAny<string>(), PermissionCodes.Post, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        rights.Setup(x => x.CanAsync(It.IsAny<string>(), PermissionCodes.PriceOverride, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var page = new TestableSaCdn { Mode = "new" };
        SetProperty(page, "Navigation", new AppNavigation(navManager));
        SetProperty(page, "Cdns", cdns.Object);
        SetProperty(page, "Lookups", lookups.Object);
        SetProperty(page, "SalesRefService", salesRef.Object);
        SetProperty(page, "Dates", dates.Object);
        SetProperty(page, "AccessRights", rights.Object);
        SetProperty(page, "PostSaveNotices", new EntryPostSaveNoticeService());

        return (page, cdns);
    }

    private static SaCdnDocument BuildInvoiceCopyDraft(string invNo, int lineCount, string custCode = "C01") =>
        new()
        {
            DocNo = string.Empty,
            DocDate = new DateTime(2026, 12, 20),
            Status = SaCdnStatuses.New,
            Type = SaCdnTypes.CreditNote,
            InvNo = invNo,
            CustCode = custCode,
            CustName = "Customer One",
            Currency = "MYR",
            CurrRate = 1m,
            PayCode = "30D",
            SalesmanCode = "SM1",
            Lines = Enumerable.Range(1, lineCount)
                .Select(i => new SaCdnLineDto
                {
                    Line = i,
                    ICode = $"ITEM-{i:000}",
                    IDesc = $"Product Description {i:000}",
                    Qty = 2m,
                    UnitPrice = 10m * i,
                    NetAmount = 20m * i,
                    TaxAmt = 0m,
                    Amount = 20m * i,
                    ItemGlCode = "4000",
                    StockControl = true,
                    SourceInvLine = (short)i,
                    PricingSource = "CUSTOMER_PRICE_LIST",
                    PricingRef = $"PL-{i}"
                })
                .ToList()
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
    public async Task Opening_Invoice_Line_Picker_Does_Not_AutoCopy_All_Lines_And_Imports_Only_Selected_Lines()
    {
        var (page, cdns) = CreateNewCreditNotePage();
        var invoiceDraft = BuildInvoiceCopyDraft("INV-100", 100);
        cdns.Setup(x => x.CopyFromInvoiceAsync("INV-100", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkDocument(invoiceDraft));

        await page.LoadParametersAsync();
        await page.SelectCustomerAsync("C01");

        await page.TriggerOpenCandidateLinesAsync("INV-100");

        Assert.True(page.IsCandidateLinePickerVisible);
        Assert.Equal(100, page.CurrentCandidateLines.Count);
        Assert.Equal(0, page.CurrentSelectedCandidateCount);
        Assert.Empty(page.CurrentLines);
        Assert.Null(page.CurrentInvNo);

        // Filter to item 042, select it, then filter to item 099 and select it too.
        page.SetCandidateLineFilter("ITEM-042");
        var line42 = Assert.Single(page.CurrentFilteredCandidateLines);
        page.SetSelectedCandidateLines([line42]);
        Assert.Equal(1, page.CurrentSelectedCandidateCount);

        page.SetCandidateLineFilter("ITEM-099");
        var line99 = Assert.Single(page.CurrentFilteredCandidateLines);
        page.SetSelectedCandidateLines([line99]);
        Assert.Equal(2, page.CurrentSelectedCandidateCount);

        // Clearing filter restores both visible selections.
        page.SetCandidateLineFilter(string.Empty);
        Assert.Equal(2, page.CurrentVisibleSelectedCandidateLines.Count);

        await page.TriggerAddSelectedCandidateLinesAsync();

        Assert.False(page.IsCandidateLinePickerVisible);
        Assert.Equal("INV-100", page.CurrentInvNo);
        Assert.Equal(2, page.CurrentLines.Count);
        Assert.Equal("ITEM-042", page.CurrentLines[0].ICode);
        Assert.Equal((short)42, page.CurrentLines[0].SourceInvLine);
        Assert.Equal("ITEM-099", page.CurrentLines[1].ICode);
        Assert.Equal((short)99, page.CurrentLines[1].SourceInvLine);
        Assert.Equal(1, page.CurrentLines[0].Line);
        Assert.Equal(2, page.CurrentLines[1].Line);
    }

    [Fact]
    public async Task Reopening_AddFromInvoice_Same_Invoice_Appends_New_Lines_And_Skips_Duplicates()
    {
        var (page, cdns) = CreateNewCreditNotePage();
        var invoiceDraft = BuildInvoiceCopyDraft("INV-200", 5);
        cdns.Setup(x => x.CopyFromInvoiceAsync("INV-200", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkDocument(invoiceDraft));

        await page.LoadParametersAsync();
        await page.SelectCustomerAsync("C01");

        await page.TriggerOpenCandidateLinesAsync("INV-200");
        page.SetSelectedCandidateLines([page.CurrentCandidateLines[0]]);
        await page.TriggerAddSelectedCandidateLinesAsync();

        Assert.Single(page.CurrentLines);
        Assert.Equal("ITEM-001", page.CurrentLines[0].ICode);

        // Add from invoice with InvNo already set jumps straight to the line picker for INV-200.
        await page.TriggerOpenAddFromInvoiceAsync();
        Assert.True(page.IsCandidateLinePickerVisible);
        Assert.True(page.CheckIsCandidateLineAlreadyAdded(page.CurrentCandidateLines[0]));
        Assert.False(page.CheckIsCandidateLineAlreadyAdded(page.CurrentCandidateLines[2]));

        // Select both an already-added line (#1) and a new line (#3).
        page.SetSelectedCandidateLines([page.CurrentCandidateLines[0], page.CurrentCandidateLines[2]]);
        await page.TriggerAddSelectedCandidateLinesAsync();

        Assert.False(page.IsConfirmSourceChangeVisible);
        Assert.Equal(2, page.CurrentLines.Count);
        Assert.Equal("ITEM-001", page.CurrentLines[0].ICode);
        Assert.Equal("ITEM-003", page.CurrentLines[1].ICode);
        Assert.Contains("Skipped 1 line(s)", page.CurrentStatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CopyAll_Imports_Every_Line_And_ReturnStock_Sets_Active_Status()
    {
        var (page, cdns) = CreateNewCreditNotePage();
        var invoiceDraft = BuildInvoiceCopyDraft("INV-300", 3);
        cdns.Setup(x => x.CopyFromInvoiceAsync("INV-300", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkDocument(invoiceDraft));

        await page.LoadParametersAsync();
        await page.SelectCustomerAsync("C01");
        page.CurrentReturnStock = true;

        await page.TriggerOpenCandidateLinesAsync("INV-300");
        await page.TriggerCopyAllCandidateLinesAsync();

        Assert.Equal("INV-300", page.CurrentInvNo);
        Assert.Equal(3, page.CurrentLines.Count);
        Assert.All(page.CurrentLines, line => Assert.Equal(IvItemStatuses.Active, line.IStatus));
    }

    [Fact]
    public async Task Switching_To_Different_Invoice_With_Existing_Lines_Requires_Confirmation()
    {
        var (page, cdns) = CreateNewCreditNotePage();
        cdns.Setup(x => x.CopyFromInvoiceAsync("INV-A", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkDocument(BuildInvoiceCopyDraft("INV-A", 2)));
        cdns.Setup(x => x.CopyFromInvoiceAsync("INV-B", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkDocument(BuildInvoiceCopyDraft("INV-B", 2)));

        await page.LoadParametersAsync();
        await page.SelectCustomerAsync("C01");

        await page.TriggerOpenCandidateLinesAsync("INV-A");
        page.SetSelectedCandidateLines([page.CurrentCandidateLines[0]]);
        await page.TriggerAddSelectedCandidateLinesAsync();
        Assert.Equal("INV-A", page.CurrentInvNo);

        await page.TriggerOpenCandidateLinesAsync("INV-B");
        page.SetSelectedCandidateLines([page.CurrentCandidateLines[1]]);
        await page.TriggerAddSelectedCandidateLinesAsync();

        Assert.True(page.IsConfirmSourceChangeVisible);
        Assert.Contains("INV-B", page.CurrentSourceChangeMessage, StringComparison.Ordinal);
        // Existing note is untouched until confirmed.
        Assert.Equal("INV-A", page.CurrentInvNo);
        Assert.Equal("ITEM-001", Assert.Single(page.CurrentLines).ICode);

        // Cancel preserves INV-A.
        page.TriggerCancelSourceChange();
        Assert.False(page.IsConfirmSourceChangeVisible);
        Assert.Equal("INV-A", page.CurrentInvNo);

        // Confirm switches to INV-B with the single chosen item.
        await page.TriggerAddSelectedCandidateLinesAsync();
        await page.TriggerConfirmSourceChangeAsync();
        Assert.Equal("INV-B", page.CurrentInvNo);
        var only = Assert.Single(page.CurrentLines);
        Assert.Equal("ITEM-002", only.ICode);
        Assert.Equal((short)2, only.SourceInvLine);
    }

    [Fact]
    public async Task ReferenceOnly_Links_Invoice_Without_Copying_Lines()
    {
        var (page, _) = CreateNewCreditNotePage();
        await page.LoadParametersAsync();
        await page.SelectCustomerAsync("C01");

        await page.TriggerUseReferenceOnlyAsync(new SaCdnInvoicePickerRow
        {
            InvNo = "INV-REF",
            InvDate = new DateTime(2026, 12, 20),
            CustCode = "C01",
            TotAmnt = 500m
        });

        Assert.Equal("INV-REF", page.CurrentInvNo);
        Assert.Empty(page.CurrentLines);
        Assert.Contains("without copying lines", page.CurrentStatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CandidateLinePicker_Rejects_Invoice_Of_Another_Customer()
    {
        var (page, cdns) = CreateNewCreditNotePage();
        cdns.Setup(x => x.CopyFromInvoiceAsync("INV-OTHER", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkDocument(BuildInvoiceCopyDraft("INV-OTHER", 2, custCode: "C99")));

        await page.LoadParametersAsync();
        await page.SelectCustomerAsync("C01");

        await page.TriggerOpenCandidateLinesAsync("INV-OTHER");

        Assert.True(page.IsCandidateLinePickerVisible);
        Assert.Empty(page.CurrentCandidateLines);
        Assert.Contains("C99", page.CurrentCandidateError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvoicePicker_Search_Forwards_Query_To_Service()
    {
        var (page, cdns) = CreateNewCreditNotePage();
        cdns.Setup(x => x.SearchPostedInvoicesAsync("C01", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkInvoicePicker([
                new SaCdnInvoicePickerRow { InvNo = "INV-001", CustCode = "C01", TotAmnt = 100m },
                new SaCdnInvoicePickerRow { InvNo = "INV-002", CustCode = "C01", TotAmnt = 200m }
            ]));
        cdns.Setup(x => x.SearchPostedInvoicesAsync("C01", "002", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkInvoicePicker([
                new SaCdnInvoicePickerRow { InvNo = "INV-002", CustCode = "C01", TotAmnt = 200m }
            ]));

        await page.LoadParametersAsync();
        await page.SelectCustomerAsync("C01");

        await page.TriggerOpenInvoicePickerAsync();
        Assert.True(page.IsInvoicePickerVisible);
        Assert.Equal(2, page.CurrentInvoiceRows.Count);

        page.SetInvoiceSearch("002");
        await page.TriggerSearchInvoicesAsync();
        var match = Assert.Single(page.CurrentInvoiceRows);
        Assert.Equal("INV-002", match.InvNo);
    }

    [Fact]
    public async Task MultiSelect_RemoveSelected_And_ClearAll_Update_Lines_And_Totals()
    {
        var (page, cdns) = CreateNewCreditNotePage();
        cdns.Setup(x => x.CopyFromInvoiceAsync("INV-BULK", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaCdnOperationResult.OkDocument(BuildInvoiceCopyDraft("INV-BULK", 4)));

        await page.LoadParametersAsync();
        await page.SelectCustomerAsync("C01");
        await page.TriggerOpenCandidateLinesAsync("INV-BULK");
        await page.TriggerCopyAllCandidateLinesAsync();

        Assert.Equal(4, page.CurrentLines.Count);

        // Select 2 lines and confirm removal.
        page.SetSelectedGridLines([page.CurrentLines[0], page.CurrentLines[2]]);
        Assert.Equal(2, page.CurrentSelectedLinesCount);
        page.TriggerRequestRemoveSelectedLines();
        Assert.True(page.IsConfirmRemoveLinesVisible);

        page.TriggerConfirmRemoveLines();
        Assert.False(page.IsConfirmRemoveLinesVisible);
        Assert.Equal(2, page.CurrentLines.Count);
        Assert.Equal("ITEM-002", page.CurrentLines[0].ICode);
        Assert.Equal("ITEM-004", page.CurrentLines[1].ICode);
        Assert.Equal(0, page.CurrentSelectedLinesCount);

        // Clear remaining lines with confirmation.
        page.TriggerRequestClearAllLines();
        Assert.True(page.IsConfirmRemoveLinesVisible);
        page.TriggerConfirmRemoveLines();

        Assert.Empty(page.CurrentLines);
        Assert.Equal(0m, page.CurrentTotAmnt);
    }
}
