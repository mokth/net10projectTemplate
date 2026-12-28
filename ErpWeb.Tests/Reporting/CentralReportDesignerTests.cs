using System.Drawing;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Xml.Linq;
using DevExpress.Drawing;
using DevExpress.Utils;
using DevExpress.XtraPrinting;
using DevExpress.XtraReports.UI;
using ErpWeb.Core.Authentication;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Reporting;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Report.Reporting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace ErpWeb.Tests.Reporting;

public sealed class CentralReportDesignerTests
{
    private static readonly MethodInfo BaselineBytesMethod =
        typeof(ReportLayoutCodec).GetMethod("BaselineBytes", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("BaselineBytes method not found.");

    [Fact]
    public async Task All35TransactionBaselines_RoundTripThroughNativeSeedAndRenderSamplePdf()
    {
        var renderer = new DevExpressReportRenderService();
        Assert.Equal(35, ReportRegistry.All.Count);

        foreach (var descriptor in ReportRegistry.All)
        {
            Assert.True(ReportLayoutCodec.Supports(descriptor.Module, descriptor.DocType),
                $"Expected baseline support for {descriptor.Module}/{descriptor.DocType}.");

            var target = ReportLayoutCodec.Target(descriptor.Module, descriptor.DocType);
            var contractHash = ReportLayoutCodec.ContractHash(target);
            Assert.Equal(32, contractHash.Length);

            var baselineBytes = (byte[])BaselineBytesMethod.Invoke(null, [target])!;
            var imported = ReportLayoutCodec.ImportTrusted(target, baselineBytes);
            var json = ReportLayoutCodec.Encode(imported, target);
            var decoded = ReportLayoutCodec.Decode(json, target);

            var seed = await renderer.BuildNativeSeedAsync(decoded, CancellationToken.None);
            Assert.True(seed.Length > 0);

            // Real DevExpress FromXmlStream -> SaveLayoutToXml round-trip (mirrors DxReportDesigner no-change save).
            using var loaded = XtraReport.FromXmlStream(new MemoryStream(seed, writable: false), loadState: true);
            using var saved = new MemoryStream();
            loaded.SaveLayoutToXml(saved);

            var projected = NativeReportDesignerBridge.ProjectNative(decoded, seed, saved.ToArray());
            Assert.Equal(target, projected.Target);

            using var sample = ReportLayoutCodec.CreateSample(projected);
            var pdf = await renderer.RenderLayoutPdfAsync(projected, sample, ReportLayoutRenderMark.Sample, CancellationToken.None);
            Assert.True(pdf.PageCount >= 1);
            Assert.Equal("%PDF-", Encoding.ASCII.GetString(pdf.PdfBytes, 0, 5));
        }
    }

    [Fact]
    public async Task DynamicLayout_RoundTripsThroughNativeSeedAndRendersSamplePdf()
    {
        var renderer = new DevExpressReportRenderService();
        var contract = new ReportDynamicContract(
            "Inventory Stock Summary",
            new string('A', 64),
            new string('B', 64),
            [
                new("ICode", "Item Code", DynamicReportColumnKind.Text),
                new("Qty", "Quantity", DynamicReportColumnKind.Decimal),
                new("TrxDate", "Date", DynamicReportColumnKind.Date)
            ]);

        var layout = ReportLayoutCodec.CreateDynamic("Inventory", "D:STOCK_SUMMARY", contract);
        var seed = await renderer.BuildNativeSeedAsync(layout, CancellationToken.None);

        using var loaded = XtraReport.FromXmlStream(new MemoryStream(seed, writable: false), loadState: true);
        using var saved = new MemoryStream();
        loaded.SaveLayoutToXml(saved);

        var projected = NativeReportDesignerBridge.ProjectNative(layout, seed, saved.ToArray());
        using var sample = ReportLayoutCodec.CreateSample(projected);
        var pdf = await renderer.RenderLayoutPdfAsync(projected, sample, ReportLayoutRenderMark.Sample, CancellationToken.None);

        Assert.True(pdf.PageCount >= 1);
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(pdf.PdfBytes, 0, 5));
    }

    [Fact]
    public async Task NativeDesignerEdits_AcceptStylePriorityToolboxDropsDigitsAndOptionalCompanyFields()
    {
        var renderer = new DevExpressReportRenderService();
        var bytes = (byte[])BaselineBytesMethod.Invoke(null, [ReportLayoutCodec.Invoice])!;
        var layout = ReportLayoutCodec.ImportTrusted(ReportLayoutCodec.Invoice, bytes);
        var seed = await renderer.BuildNativeSeedAsync(layout, CancellationToken.None);

        // 1. Style edits with StylePriority flags (decimal font size, color, alignment)
        var styled = MutateAndProject(layout, seed, rpt =>
        {
            var title = rpt.AllControls<XRLabel>().Single(c => c.Name == "lblTitle");
            title.Font = new DXFont("Arial", 10.5f, DXFontStyle.Bold);
            title.ForeColor = Color.FromArgb(255, 20, 40, 80);
            title.TextAlignment = TextAlignment.TopCenter;
            title.StylePriority.UseFont = false;
            title.StylePriority.UseForeColor = false;
            title.StylePriority.UseTextAlignment = false;
        });
        var styledTitle = styled.Bands.SelectMany(b => b.Controls).Single(c => c.Name == "lblTitle");
        Assert.Equal(10.5f, styledTitle.FontSize);
        Assert.Equal("TopCenter", styledTitle.Alignment);
        Assert.Equal(Color.FromArgb(255, 20, 40, 80).ToArgb(), styledTitle.ForeArgb);

        // 2. Toolbox XRLabel drop with default inherited font, Multiline, Padding, and digits in text
        var withToolboxLabel = MutateAndProject(layout, seed, rpt =>
        {
            var hdr = rpt.Bands.OfType<ReportHeaderBand>().Single();
            hdr.HeightF += 32;
            hdr.Controls.Add(new XRLabel
            {
                Name = "xrLabel1",
                Text = "Tel: 03-1234 5678",
                Multiline = true,
                Padding = new PaddingInfo(2, 2, 0, 0, 100f),
                LocationFloat = new PointFloat(0, hdr.HeightF - 28),
                SizeF = new SizeF(250, 24)
            });
        });
        var addedLabel = withToolboxLabel.Bands.SelectMany(b => b.Controls).Single(c => c.Name == "xrLabel1");
        Assert.Equal("Tel: 03-1234 5678", addedLabel.Text);
        Assert.Equal(9f, addedLabel.FontSize);

        // 3. Dragged optional company field from Field List with default SizeF(100, 23) and no explicit Font
        var withCompanyField = MutateAndProject(layout, seed, rpt =>
        {
            var hdr = rpt.Bands.OfType<ReportHeaderBand>().Single();
            hdr.HeightF += 32;
            var reg = new XRLabel
            {
                Name = "xrLabelReg",
                Text = "",
                LocationFloat = new PointFloat(0, hdr.HeightF - 28),
                SizeF = new SizeF(100, 23)
            };
            reg.ExpressionBindings.Add(new ExpressionBinding("BeforePrint", "Text", "[Header_CompanyRegistrationNo]"));
            hdr.Controls.Add(reg);
        });
        var addedReg = withCompanyField.Bands.SelectMany(b => b.Controls).Single(c => c.Name == "xrLabelReg");
        Assert.Equal("Header_CompanyRegistrationNo", addedReg.Field);
        Assert.Equal(9f, addedReg.FontSize);
    }

    [Fact]
    public async Task NativeDesignerEdits_RejectUnsafeControlsExpressionsLowContrastAndCopyMarkTampering()
    {
        var renderer = new DevExpressReportRenderService();
        var bytes = (byte[])BaselineBytesMethod.Invoke(null, [ReportLayoutCodec.Invoice])!;
        var layout = ReportLayoutCodec.ImportTrusted(ReportLayoutCodec.Invoice, bytes);
        var seed = await renderer.BuildNativeSeedAsync(layout, CancellationToken.None);

        // Reserved words / merge brackets in added labels still rejected
        foreach (var badText in new[] { "ORIGINAL", "TOTAL DUE", "[NetAmount]" })
        {
            Assert.Throws<InvalidDataException>(() => MutateAndProject(layout, seed, rpt =>
            {
                var hdr = rpt.Bands.OfType<ReportHeaderBand>().Single();
                hdr.HeightF += 32;
                hdr.Controls.Add(new XRLabel
                {
                    Name = "xrBadLabel",
                    Text = badText,
                    Font = new DXFont("Arial", 9f),
                    LocationFloat = new PointFloat(0, hdr.HeightF - 28),
                    SizeF = new SizeF(200, 24)
                });
            }));
        }

        // Low contrast text rejected
        Assert.Throws<InvalidDataException>(() => MutateAndProject(layout, seed, rpt =>
        {
            var title = rpt.AllControls<XRLabel>().Single(c => c.Name == "lblTitle");
            title.ForeColor = Color.FromArgb(255, 240, 240, 240);
            title.BackColor = Color.FromArgb(255, 255, 255, 255);
            title.StylePriority.UseForeColor = false;
            title.StylePriority.UseBackColor = false;
        }));

        // Unsupported control types (XRPictureBox, XRSubreport) rejected
        Assert.Throws<InvalidDataException>(() => MutateAndProject(layout, seed, rpt =>
        {
            var hdr = rpt.Bands.OfType<ReportHeaderBand>().Single();
            hdr.HeightF += 32;
            hdr.Controls.Add(new XRPictureBox { Name = "pic1", LocationFloat = new PointFloat(0, hdr.HeightF - 28), SizeF = new SizeF(50, 24) });
        }));
        Assert.Throws<InvalidDataException>(() => MutateAndProject(layout, seed, rpt =>
        {
            var hdr = rpt.Bands.OfType<ReportHeaderBand>().Single();
            hdr.HeightF += 32;
            hdr.Controls.Add(new XRSubreport { Name = "sub1", LocationFloat = new PointFloat(0, hdr.HeightF - 28), SizeF = new SizeF(50, 24) });
        }));

        // NavigateUrl attribute rejected
        Assert.Throws<InvalidDataException>(() => MutateAndProject(layout, seed, rpt =>
        {
            var title = rpt.AllControls<XRLabel>().Single(c => c.Name == "lblTitle");
            title.NavigateUrl = "https://example.invalid";
        }));

        // Rebinding a protected control to another field rejected
        Assert.Throws<InvalidDataException>(() => MutateAndProject(layout, seed, rpt =>
        {
            var net = rpt.AllControls<XRLabel>().Single(c => c.Name == "colVal6");
            net.ExpressionBindings[0].Expression = "[Header_Taxes]";
        }));

        // Removing a protected bound control rejected
        Assert.Throws<InvalidDataException>(() => MutateAndProject(layout, seed, rpt =>
        {
            var detail = rpt.Bands.OfType<DetailBand>().Single();
            var net = detail.Controls.OfType<XRLabel>().Single(c => c.Name == "colVal6");
            detail.Controls.Remove(net);
        }));

        // Modifying ServerCopyMark rejected
        Assert.Throws<InvalidDataException>(() => MutateAndProject(layout, seed, rpt =>
        {
            var mark = rpt.AllControls<XRLabel>().Single(c => c.Name == "ServerCopyMark");
            mark.Text = "ORIGINAL";
        }));

        // XML-level tampering: Scripts / CalculatedFields / ComponentStorage rejected
        foreach (var elementName in new[] { "Scripts", "CalculatedFields", "ObjectStorage" })
        {
            var doc = XDocument.Load(new MemoryStream(seed, writable: false));
            doc.Root!.Add(new XElement(elementName));
            using var ms = new MemoryStream();
            doc.Save(ms, SaveOptions.DisableFormatting);
            Assert.Throws<InvalidDataException>(() => NativeReportDesignerBridge.ProjectNative(layout, seed, ms.ToArray()));
        }
    }

    [Fact]
    public async Task PublishedOptions_AllowsUserClerkWithAccessAndPrintWithoutUnseededExportOrViewCost()
    {
        using var sqlite = new SqliteConnection("Data Source=:memory:");
        sqlite.Open();
        var factory = new SqliteDbContextFactory(sqlite);
        using (var db = factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ReportLayoutPolicy.LayoutsFeatureKey] = "true",
                [ReportLayoutPolicy.DesignerFeatureKey] = "true",
                ["Features:ReportDefaults"] = "false"
            })
            .Build();

        var principal = CreatePrincipal(uid: 42, company: "COMPA", branch: "HQ", canViewPrice: false, level: "USER");
        var currentUser = new StubCurrentUser(principal);
        var scope = new TenantScopeContext(currentUser);
        var security = new StubSecurityValidator(true);

        // Normal USER clerk has ACCESS + PRINT only on SA_QT, INV_GOODS_RECEIPT, PO_SB_INVOICE (no EXPORT, no VIEW_COST).
        var grants = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"{MenuCodes.SalesQuotation}:{PermissionCodes.Access}",
            $"{MenuCodes.SalesQuotation}:{PermissionCodes.Print}",
            $"{MenuCodes.InventoryGoodsReceipt}:{PermissionCodes.Access}",
            $"{MenuCodes.InventoryGoodsReceipt}:{PermissionCodes.Print}",
            $"{MenuCodes.PurchaseSbInvoice}:{PermissionCodes.Access}",
            $"{MenuCodes.PurchaseSbInvoice}:{PermissionCodes.Print}",
            $"{MenuCodes.SalesInvoice}:{PermissionCodes.Access}",
            $"{MenuCodes.SalesInvoice}:{PermissionCodes.Print}"
        };
        var rights = new StubAccessRights(grants);
        var auth = new ReportAuthorizationService(currentUser, scope, security, rights);
        var renderer = new DevExpressReportRenderService();
        var bridge = new NativeReportDesignerBridge(config, renderer);
        var centre = new ReportLayoutCentreService(
            factory,
            config,
            auth,
            rights,
            Mock.Of<IReportCatalogService>(),
            renderer,
            bridge,
            Mock.Of<IDynamicReportService>());

        // Seed one published layout version per target in SQLite
        await using (var db = factory.CreateDbContext())
        {
            foreach (var (module, docType, name) in new[]
            {
                (ReportModules.Sales, ReportDocTypes.Quotation, "QT Custom"),
                (ReportModules.Inventory, ReportDocTypes.GoodsReceipt, "GRN Custom"),
                (ReportModules.Procurement, ReportDocTypes.SelfBilledInvoice, "SBI Custom"),
                (ReportModules.Sales, ReportDocTypes.Invoice, "INV Custom")
            })
            {
                var target = ReportLayoutCodec.Target(module, docType);
                var layoutId = Guid.NewGuid();
                var versionId = Guid.NewGuid();
                db.Set<ErpWeb.Model.Entities.AdReportLayout>().Add(new()
                {
                    CompanyCode = "COMPA",
                    LayoutId = layoutId,
                    ScopeKey = "B:HQ",
                    Kind = "T",
                    Module = module,
                    TargetKey = docType,
                    Name = name,
                    NextVersion = 2,
                    CreatedByUid = 1,
                    CreatedUtc = DateTime.UtcNow,
                    RowVersion = new byte[8]
                });
                db.Set<ErpWeb.Model.Entities.AdReportLayoutVersion>().Add(new()
                {
                    CompanyCode = "COMPA",
                    VersionId = versionId,
                    LayoutId = layoutId,
                    VersionNo = 1,
                    State = "P",
                    SourceKind = "Standard",
                    SourceKey = docType,
                    SourceHash = new byte[32],
                    ContractHash = ReportLayoutCodec.ContractHash(target),
                    FormatVersion = 1,
                    LayoutJson = "{}",
                    LayoutHash = new byte[32],
                    OwnerUid = 1,
                    CreatedUtc = DateTime.UtcNow,
                    ModifiedByUid = 1,
                    ModifiedUtc = DateTime.UtcNow,
                    PublishedByUid = 1,
                    PublishedUtc = DateTime.UtcNow,
                    RowVersion = new byte[8]
                });
            }
            await db.SaveChangesAsync();
        }

        // Clerk CAN see published layouts for Quotation, GRN, and Self-Billed Invoice without EXPORT/VIEW_COST
        Assert.Single(await centre.PublishedOptionsAsync(principal, ReportModules.Sales, ReportDocTypes.Quotation));
        Assert.Single(await centre.PublishedOptionsAsync(principal, ReportModules.Inventory, ReportDocTypes.GoodsReceipt));
        Assert.Single(await centre.PublishedOptionsAsync(principal, ReportModules.Procurement, ReportDocTypes.SelfBilledInvoice));

        // Clerk CANNOT see Sales Invoice published layout because SA_INVOICE requires VIEW_PRICE + CanViewPrice claim
        Assert.Empty(await centre.PublishedOptionsAsync(principal, ReportModules.Sales, ReportDocTypes.Invoice));
    }

    private static ReportLayoutDocument MutateAndProject(ReportLayoutDocument layout, byte[] seed, Action<XtraReport> mutate)
    {
        using var rpt = XtraReport.FromXmlStream(new MemoryStream(seed, writable: false), loadState: true);
        mutate(rpt);
        using var ms = new MemoryStream();
        rpt.SaveLayoutToXml(ms);
        return NativeReportDesignerBridge.ProjectNative(layout, seed, ms.ToArray());
    }

    private static ClaimsPrincipal CreatePrincipal(int uid, string company, string branch, bool canViewPrice, string level)
    {
        var claims = new[]
        {
            new Claim(AppClaimTypes.Subject, uid.ToString()),
            new Claim(AppClaimTypes.UserId, "CLERK01"),
            new Claim(AppClaimTypes.CompanyCode, company),
            new Claim(AppClaimTypes.BranchCode, branch),
            new Claim(AppClaimTypes.Level, level),
            new Claim(AppClaimTypes.ChangePassword, "false"),
            new Claim(AppClaimTypes.CanViewPrice, canViewPrice ? "true" : "false")
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private sealed class SqliteDbContextFactory(SqliteConnection connection) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection)
                .Options;
            return new AppDbContext(options);
        }
    }

    private sealed class StubCurrentUser(ClaimsPrincipal user) : ICurrentUserService
    {
        public bool IsAuthenticated => user.Identity?.IsAuthenticated == true;
        public string? UserId => user.FindFirst(AppClaimTypes.UserId)?.Value;
        public string? LoginId => "clerk01";
        public string? FullName => "Test Clerk";
        public string? CompanyCode => user.FindFirst(AppClaimTypes.CompanyCode)?.Value;
        public string? BranchCode => user.FindFirst(AppClaimTypes.BranchCode)?.Value;
        public string? LocationCode => "LOC1";
        public string? UserLevel => user.FindFirst(AppClaimTypes.Level)?.Value;
        public bool MustChangePassword => false;
        public bool CanViewPrice => string.Equals(user.FindFirst(AppClaimTypes.CanViewPrice)?.Value, "true", StringComparison.OrdinalIgnoreCase);
        public string? SubjectUid => user.FindFirst(AppClaimTypes.Subject)?.Value;
        public bool IsInRole(string role) => string.Equals(UserLevel, role, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class StubSecurityValidator(bool isValid) : IAuthSecurityStateValidator
    {
        public Task<bool> IsValidAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default) =>
            Task.FromResult(isValid);
    }

    private sealed class StubAccessRights(HashSet<string> grants) : IAccessRightService
    {
        public Task<bool> CanAccessAsync(string menuCode, CancellationToken cancellationToken = default) =>
            CanAsync(menuCode, PermissionCodes.Access, cancellationToken);
        public Task<bool> CanAsync(string menuCode, string permissionCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(grants.Contains($"{menuCode}:{permissionCode}"));
        public Task<IReadOnlySet<string>> GetPermissionsAsync(string menuCode, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
        public Task<MenuAccessRight?> GetAccessAsync(string menuCode, CancellationToken cancellationToken = default) =>
            Task.FromResult<MenuAccessRight?>(null);
        public Task<IReadOnlyDictionary<string, MenuAccessRight>> GetAllAccessAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, MenuAccessRight>>(new Dictionary<string, MenuAccessRight>());
        public Task RefreshPermissionsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
