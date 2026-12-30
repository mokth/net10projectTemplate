using System.Reflection;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Sales;
using ErpWeb.Purchase;
using ErpWeb.Sales;
using ErpWeb.Tests.Infrastructure.Helpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace ErpWeb.Tests.Sales.Inquiry;

[Trait(TestCategories.Name, TestCategories.Sales)]
public sealed class ExportEndpointAsParametersBindingTests
{
    [Fact]
    public void AllAsParametersExportTypes_OnlyUseNullableBindableProperties()
    {
        var webAssembly = typeof(SaAnalysisExportEndpoints).Assembly;
        var nullabilityContext = new NullabilityInfoContext();
        var violations = new List<string>();

        foreach (var type in webAssembly.GetTypes())
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            foreach (var method in type.GetMethods(flags))
            {
                foreach (var parameter in method.GetParameters())
                {
                    if (parameter.GetCustomAttribute<AsParametersAttribute>() is null)
                    {
                        continue;
                    }

                    foreach (var property in parameter.ParameterType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (!property.CanWrite)
                        {
                            continue;
                        }

                        var propType = property.PropertyType;
                        if (propType.IsValueType && Nullable.GetUnderlyingType(propType) is null)
                        {
                            violations.Add($"{type.Name}.{method.Name} -> {parameter.ParameterType.Name}.{property.Name} ({propType.Name})");
                            continue;
                        }

                        if (!propType.IsValueType)
                        {
                            var info = nullabilityContext.Create(property);
                            if (info.WriteState != NullabilityState.Nullable)
                            {
                                violations.Add($"{type.Name}.{method.Name} -> {parameter.ParameterType.Name}.{property.Name} (non-nullable {propType.Name})");
                            }
                        }
                    }
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "Minimal API [AsParameters] types must use nullable properties so omitted query parameters do not throw BadHttpRequestException:\n"
            + string.Join('\n', violations));
    }

    [Fact]
    public async Task PriceAnalysisExport_OmittingOverridesOnlyAndExportSection_BindsDefaultsWithoutBadRequest()
    {
        SaPriceAnalysisQuery? captured = null;
        var analysis = new Mock<ISaSalesAnalysisService>(MockBehavior.Strict);
        analysis
            .Setup(x => x.GetPriceAnalysisAsync(It.IsAny<SaPriceAnalysisQuery>(), It.IsAny<CancellationToken>()))
            .Callback<SaPriceAnalysisQuery, CancellationToken>((q, _) => captured = q)
            .ReturnsAsync(IvMasterOperationResult<SaPriceAnalysisResult>.Ok(new SaPriceAnalysisResult()));

        await using var host = BuildEndpoint(
            services => services.AddSingleton(analysis.Object),
            app => app.MapSaAnalysisExportEndpoints(),
            "/sales/analysis/price-analysis/export");

        var context = CreateHttpContext(
            host.Endpoint,
            "?dateFrom=2026-04-01&dateTo=2026-04-30",
            host.App.Services);

        await host.Endpoint.RequestDelegate!(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.NotNull(captured);
        Assert.Equal(new DateTime(2026, 4, 1), captured!.DateFrom);
        Assert.Equal(new DateTime(2026, 4, 30), captured.DateTo);
        Assert.False(captured.OverridesOnly);
        Assert.Equal(SaPriceAnalysisExportSection.Items, captured.ExportSection);
    }

    [Fact]
    public async Task PriceAnalysisExport_ExplicitOverridesOnlyTrueAndSalesmenSection_BindsValues()
    {
        SaPriceAnalysisQuery? captured = null;
        var analysis = new Mock<ISaSalesAnalysisService>(MockBehavior.Strict);
        analysis
            .Setup(x => x.GetPriceAnalysisAsync(It.IsAny<SaPriceAnalysisQuery>(), It.IsAny<CancellationToken>()))
            .Callback<SaPriceAnalysisQuery, CancellationToken>((q, _) => captured = q)
            .ReturnsAsync(IvMasterOperationResult<SaPriceAnalysisResult>.Ok(new SaPriceAnalysisResult()));

        await using var host = BuildEndpoint(
            services => services.AddSingleton(analysis.Object),
            app => app.MapSaAnalysisExportEndpoints(),
            "/sales/analysis/price-analysis/export");

        var context = CreateHttpContext(
            host.Endpoint,
            "?dateFrom=2026-04-01&dateTo=2026-04-30&overridesOnly=true&exportSection=Salesmen&itemCode=ITEM-1",
            host.App.Services);

        await host.Endpoint.RequestDelegate!(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.NotNull(captured);
        Assert.True(captured!.OverridesOnly);
        Assert.Equal(SaPriceAnalysisExportSection.Salesmen, captured.ExportSection);
        Assert.Equal("ITEM-1", captured.ItemCode);
    }

    [Fact]
    public async Task GrossProfitExport_OmittingOptionalValueParams_BindsDefaultsWithoutBadRequest()
    {
        SaGrossProfitAnalysisQuery? captured = null;
        var analysis = new Mock<ISaSalesAnalysisService>(MockBehavior.Strict);
        analysis
            .Setup(x => x.GetGrossProfitAnalysisAsync(It.IsAny<SaGrossProfitAnalysisQuery>(), It.IsAny<CancellationToken>()))
            .Callback<SaGrossProfitAnalysisQuery, CancellationToken>((q, _) => captured = q)
            .ReturnsAsync(IvMasterOperationResult<SaGrossProfitAnalysisResult>.Ok(new SaGrossProfitAnalysisResult()));

        await using var host = BuildEndpoint(
            services => services.AddSingleton(analysis.Object),
            app => app.MapSaAnalysisExportEndpoints(),
            "/sales/analysis/gross-profit/export");

        var context = CreateHttpContext(host.Endpoint, "?dateFrom=2026-04-01&dateTo=2026-04-30", host.App.Services);

        await host.Endpoint.RequestDelegate!(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.NotNull(captured);
        Assert.False(captured!.OverridesOnly);
        Assert.Equal(SaGrossProfitExceptionMode.All, captured.ExceptionMode);
        Assert.Equal(SaGrossProfitAnalysisQuery.DefaultLowMarginThresholdPercent, captured.LowMarginThresholdPercent);
        Assert.Equal(SaGrossProfitExportSection.Lines, captured.ExportSection);
    }

    [Fact]
    public async Task OtherAsParametersExportEndpoints_AcceptEmptyQueryStringsWithoutBadRequest()
    {
        SaSalesAnalysisQuery? capturedSummary = null;
        var saAnalysis = new Mock<ISaSalesAnalysisService>();
        saAnalysis
            .Setup(x => x.GetSalesSummaryAsync(It.IsAny<SaSalesAnalysisQuery>(), It.IsAny<CancellationToken>()))
            .Callback<SaSalesAnalysisQuery, CancellationToken>((q, _) => capturedSummary = q)
            .ReturnsAsync(IvMasterOperationResult<SaSalesSummaryResult>.Ok(new SaSalesSummaryResult()));

        SaInquiryQuery? capturedSaInquiry = null;
        var saInquiry = new Mock<ISaSalesInquiryService>();
        saInquiry
            .Setup(x => x.GetSoAgeingAsync(It.IsAny<string>(), It.IsAny<SaInquiryQuery>(), It.IsAny<CancellationToken>()))
            .Callback<string, SaInquiryQuery, CancellationToken>((_, q, _) => capturedSaInquiry = q)
            .ReturnsAsync(IvMasterOperationResult<SaInquiryPage<SaSoAgeingRow>>.Ok(new SaInquiryPage<SaSoAgeingRow>()));

        SaPriceChangeHistoryQuery? capturedPriceHistory = null;
        var priceHistory = new Mock<ISaPriceChangeHistoryService>();
        priceHistory
            .Setup(x => x.ExportAsync(It.IsAny<SaPriceChangeHistoryQuery>(), It.IsAny<CancellationToken>()))
            .Callback<SaPriceChangeHistoryQuery, CancellationToken>((q, _) => capturedPriceHistory = q)
            .ReturnsAsync(IvMasterOperationResult<IReadOnlyList<SaPriceChangeHistoryRow>>.Ok([]));

        SaPriceReviewExportRequest? capturedPriceReview = null;
        var priceMaintenance = new Mock<ISaPriceMaintenanceService>();
        priceMaintenance
            .Setup(x => x.BuildReviewWorkbookAsync(It.IsAny<SaPriceReviewExportRequest>(), It.IsAny<CancellationToken>()))
            .Callback<SaPriceReviewExportRequest, CancellationToken>((r, _) => capturedPriceReview = r)
            .ReturnsAsync(IvMasterOperationResult<byte[]>.Ok([1, 2, 3]));

        PoInquiryQuery? capturedPoInquiry = null;
        var poInquiry = new Mock<IPoPurchaseInquiryService>();
        poInquiry
            .Setup(x => x.GetPoOutstandingAsync(It.IsAny<string>(), It.IsAny<PoInquiryQuery>(), It.IsAny<CancellationToken>()))
            .Callback<string, PoInquiryQuery, CancellationToken>((_, q, _) => capturedPoInquiry = q)
            .ReturnsAsync(IvMasterOperationResult<PoInquiryPage<PoOrderOutstandingRow>>.Ok(new PoInquiryPage<PoOrderOutstandingRow>()));

        PurchaseCostInquiryQuery? capturedCostVariance = null;
        var costInquiry = new Mock<IPurchaseCostInquiryService>();
        costInquiry
            .Setup(x => x.SearchAuthorizedAsync(It.IsAny<string>(), It.IsAny<PurchaseCostInquiryQuery>(), It.IsAny<CancellationToken>()))
            .Callback<string, PurchaseCostInquiryQuery?, CancellationToken>((_, q, _) => capturedCostVariance = q)
            .ReturnsAsync(IvMasterOperationResult<PurchaseCostInquiryPage>.Ok(new PurchaseCostInquiryPage()));

        PoInquiryQuery? capturedKpi = null;
        var poKpi = new Mock<IPoProcurementKpiService>();
        poKpi
            .Setup(x => x.GetSummaryAsync(It.IsAny<PoInquiryQuery>(), It.IsAny<CancellationToken>()))
            .Callback<PoInquiryQuery, CancellationToken>((q, _) => capturedKpi = q)
            .ReturnsAsync(IvMasterOperationResult<PoProcurementKpiSummary>.Ok(new PoProcurementKpiSummary()));

        PoVendorByItemQuery? capturedVendorItems = null;
        var poMasters = new Mock<IPoMasterRefService>();
        poMasters
            .Setup(x => x.ExportVendorByItemsAsync(It.IsAny<PoVendorByItemQuery?>(), It.IsAny<CancellationToken>()))
            .Callback<PoVendorByItemQuery?, CancellationToken>((q, _) => capturedVendorItems = q)
            .ReturnsAsync(IvMasterOperationResult<IReadOnlyList<PoVendorByItemListRow>>.Ok([]));

        var builder = WebApplication.CreateBuilder();
        builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
        builder.Services.AddSingleton(saAnalysis.Object);
        builder.Services.AddSingleton(saInquiry.Object);
        builder.Services.AddSingleton(priceHistory.Object);
        builder.Services.AddSingleton(priceMaintenance.Object);
        builder.Services.AddSingleton(poInquiry.Object);
        builder.Services.AddSingleton(costInquiry.Object);
        builder.Services.AddSingleton(poKpi.Object);
        builder.Services.AddSingleton(poMasters.Object);
        builder.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());

        await using var app = builder.Build();
        app.MapSaAnalysisExportEndpoints();
        app.MapSaInquiryExportEndpoints();
        app.MapSaPriceChangeHistoryExportEndpoints();
        app.MapSaPriceMaintenanceExportEndpoints();
        app.MapPoInquiryExportEndpoints();
        app.MapPoProcurementKpiEndpoints();
        app.MapPoMasterRefExportEndpoints();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(ds => ds.Endpoints)
            .OfType<RouteEndpoint>()
            .ToDictionary(e => e.RoutePattern.RawText!, StringComparer.OrdinalIgnoreCase);

        foreach (var path in new[]
        {
            "/sales/analysis/summary/export",
            "/sales/monitor/so-ageing/export",
            "/sales/inquiry/price-change-history/export",
            "/sales/pricing/review/export",
            "/purchase/inquiry/po-outstanding/export",
            "/purchase/inquiry/cost-variance/export",
            "/purchase/inquiry/kpi/export",
            "/purchase/vendor-items/export"
        })
        {
            var ep = endpoints[path];
            var ctx = CreateHttpContext(ep, string.Empty, app.Services);
            await ep.RequestDelegate!(ctx);
            Assert.Equal(StatusCodes.Status200OK, ctx.Response.StatusCode);
        }

        Assert.Equal(SaSalesSummaryDimension.Salesman, capturedSummary!.Dimension);
        Assert.False(capturedSummary.GroupQtBySalesRep);
        Assert.False(capturedSaInquiry!.OverdueOnly);
        Assert.Equal(SaPriceChangeHistoryLimits.DefaultPageSize, capturedPriceHistory!.Take);
        Assert.Equal(SaPriceMaintenanceTargets.ItemDefault, capturedPriceReview!.Query.TargetType);
        Assert.True(capturedPriceReview.Query.ActiveItemsOnly);
        Assert.True(capturedPriceReview.Query.ActiveCustomersOnly);
        Assert.Equal(3, capturedPoInquiry!.BaselineMonths);
        Assert.Equal(15m, capturedPoInquiry.TargetMarginPct);
        Assert.True(capturedCostVariance!.IncludeUnresolvedRows);
        Assert.Equal(3, capturedKpi!.BaselineMonths);
        Assert.Equal(50, capturedVendorItems!.Take);
    }

    private static EndpointHost BuildEndpoint(
        Action<IServiceCollection> configureServices,
        Action<IEndpointRouteBuilder> mapEndpoints,
        string route)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
        configureServices(builder.Services);

        var app = builder.Build();
        mapEndpoints(app);

        var endpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(ds => ds.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(e => string.Equals(e.RoutePattern.RawText, route, StringComparison.OrdinalIgnoreCase));

        return new EndpointHost(app, endpoint);
    }

    private sealed record EndpointHost(WebApplication App, RouteEndpoint Endpoint) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    private static DefaultHttpContext CreateHttpContext(
        RouteEndpoint endpoint,
        string queryString,
        IServiceProvider services)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services
        };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = endpoint.RoutePattern.RawText;
        context.Request.QueryString = new QueryString(queryString);
        context.Response.Body = new MemoryStream();
        return context;
    }
}
