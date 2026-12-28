using System.Collections.Concurrent;
using System.Drawing;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Xml.Linq;
using DevExpress.Blazor.Reporting;
using DevExpress.Drawing;
using DevExpress.Utils;
using DevExpress.XtraPrinting;
using DevExpress.XtraReports.UI;
using DevExpress.XtraReports.Web.ReportDesigner.Services;
using ErpWeb.Core.Authentication;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Reporting;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Report.Reporting;
using ErpWeb.Reporting;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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

        // Copy-status spoofing / raw merge brackets in static labels still rejected
        foreach (var badText in new[] { "ORIGINAL", "[NetAmount]" })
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

        // Binding to an unapproved field name is rejected
        Assert.Throws<InvalidDataException>(() => MutateAndProject(layout, seed, rpt =>
        {
            var net = rpt.AllControls<XRLabel>().Single(c => c.Name == "colVal6");
            net.ExpressionBindings[0].Expression = "[UnapprovedSecretColumn]";
        }));

        // Calculation referencing an unapproved field is rejected
        Assert.Throws<InvalidDataException>(() => MutateAndProject(layout, seed, rpt =>
        {
            var net = rpt.AllControls<XRLabel>().Single(c => c.Name == "colVal6");
            net.ExpressionBindings[0].Expression = "[Qty] * [UnapprovedCost]";
        }));

        // Removing ServerCopyMark is rejected
        Assert.Throws<InvalidDataException>(() => MutateAndProject(layout, seed, rpt =>
        {
            var footer = rpt.Bands.OfType<PageFooterBand>().Single();
            var mark = footer.Controls.OfType<XRLabel>().Single(c => c.Name == "ServerCopyMark");
            footer.Controls.Remove(mark);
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

    [Fact]
    public async Task EmbeddedDesignerStorageAndViewerAuth_DoNotDeadlockOnSingleThreadedBlazorSyncContext()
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

        var principal = CreatePrincipal(uid: 1, company: "DEMO", branch: "HQ", canViewPrice: true, level: "ADMIN");
        var currentUser = new StubCurrentUser(principal);
        var scope = new TenantScopeContext(currentUser);
        var security = new AsyncYieldSecurityValidator(true);
        var grants = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"{MenuCodes.ReportCentre}:{PermissionCodes.Access}",
            $"{MenuCodes.ReportCentre}:{PermissionCodes.ReportView}",
            $"{MenuCodes.ReportCentre}:{PermissionCodes.ReportManage}",
            $"{MenuCodes.SalesInvoice}:{PermissionCodes.Access}",
            $"{MenuCodes.SalesInvoice}:{PermissionCodes.Print}",
            $"{MenuCodes.SalesInvoice}:{PermissionCodes.ViewPrice}"
        };
        var rights = new AsyncYieldAccessRights(grants);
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

        // Seed a valid draft for Sales Invoice
        var target = ReportLayoutCodec.Target(ReportModules.Sales, ReportDocTypes.Invoice);
        var baseline = (byte[])BaselineBytesMethod.Invoke(null, [target])!;
        var layout = ReportLayoutCodec.ImportTrusted(target, baseline);
        var json = ReportLayoutCodec.Encode(layout, target);
        var payload = new ReportLayoutPayload(1, json, ReportLayoutCodec.ContractHash(layout), null, null).CheckedCopy();
        var layoutId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        await using (var db = factory.CreateDbContext())
        {
            db.Set<ErpWeb.Model.Entities.AdReportLayout>().Add(new()
            {
                CompanyCode = "DEMO",
                LayoutId = layoutId,
                ScopeKey = "B:HQ",
                Kind = "T",
                Module = ReportModules.Sales,
                TargetKey = ReportDocTypes.Invoice,
                Name = "Deadlock Test Draft",
                NextVersion = 2,
                CreatedByUid = 1,
                CreatedUtc = DateTime.UtcNow,
                RowVersion = new byte[8]
            });
            db.Set<ErpWeb.Model.Entities.AdReportLayoutVersion>().Add(new()
            {
                CompanyCode = "DEMO",
                VersionId = versionId,
                LayoutId = layoutId,
                VersionNo = 1,
                State = "D",
                SourceKind = "Standard",
                SourceKey = "Invoice",
                SourceHash = new byte[32],
                ContractHash = payload.ContractHash,
                FormatVersion = 1,
                LayoutJson = payload.Json,
                LayoutHash = payload.Hash,
                OwnerUid = 1,
                CreatedUtc = DateTime.UtcNow,
                ModifiedByUid = 1,
                ModifiedUtc = DateTime.UtcNow,
                RowVersion = new byte[8]
            });
            await db.SaveChangesAsync();
        }

        var launch = await centre.OpenNativeAsync(principal, ReportModules.Sales, ReportDocTypes.Invoice, versionId, companyScope: false);

        // Simulate Blazor Interactive Server circuit: HttpContext is null, auth comes from AuthenticationStateProvider
        var httpAccessor = new HttpContextAccessor { HttpContext = null };
        var authProvider = new StubAuthenticationStateProvider(principal);
        var storage = new EmbeddedDesignerStorage(httpAccessor, authProvider, centre);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var tracker = new EmbeddedViewerLeaseTracker(cache);
        var viewerAuth = new EmbeddedViewerAuthorization(httpAccessor, authProvider, bridge, centre, tracker);

        // Execute all synchronous and asynchronous callbacks on a strict single-threaded SynchronizationContext
        // (matching Blazor Server's RendererSynchronizationContext). Previously this deadlocked permanently.
        var completed = await RunOnSingleThreadedSyncContextAsync(async () =>
        {
            Assert.True(storage.IsValidUrl(launch.ReportName));
            Assert.True(storage.CanSetData(launch.ReportName));

            var syncBytes = storage.GetData(launch.ReportName);
            Assert.NotEmpty(syncBytes);

            var asyncBytes = await storage.GetDataAsync(launch.ReportName);
            Assert.Equal(syncBytes, asyncBytes);

            var syncUrls = storage.GetUrls();
            Assert.True(syncUrls.ContainsKey(launch.ReportName));

            var asyncUrls = await storage.GetUrlsAsync();
            Assert.True(asyncUrls.ContainsKey(launch.ReportName));

            using var report = XtraReport.FromXmlStream(new MemoryStream(asyncBytes, writable: false), loadState: true);
            // SetDataAsync / SetData persist directly to ReportLayoutStore (SQL Server only);
            // on SQLite they must reach the store without deadlocking on the sync context.
            try { await storage.SetDataAsync(report, launch.ReportName); }
            catch (Exception ex) when (ex.Message.Contains("SQL Server", StringComparison.Ordinal)) { }
            try { storage.SetData(report, launch.ReportName); }
            catch (Exception ex) when (ex.Message.Contains("SQL Server", StringComparison.Ordinal)) { }

            Assert.True(viewerAuth.CanCreateReport());
            Assert.True(viewerAuth.CanCreateDocument());
            viewerAuth.ReportOpening("rpt-1", "doc-1", report);
            Assert.True(viewerAuth.CanReadReport("rpt-1"));
            Assert.True(viewerAuth.CanReadDocument("doc-1"));
        }, TimeSpan.FromSeconds(10));

        Assert.True(completed, "EmbeddedDesignerStorage / EmbeddedViewerAuthorization deadlocked on a single-threaded SynchronizationContext.");
    }

    [Fact]
    public async Task WebDesignerJsonRoundTrip_WithRenumberedRefsExtensionsAndBenignRootAttrs_Succeeds()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddMvc();
        services.AddDevExpressBlazorReporting();
        await using var sp = services.BuildServiceProvider();
        var serializer = sp.GetRequiredService<IReportJsonSerializer>();

        var renderer = new DevExpressReportRenderService();
        var target = ReportLayoutCodec.Target(ReportModules.Sales, ReportDocTypes.Invoice);
        var baseline = (byte[])BaselineBytesMethod.Invoke(null, [target])!;
        var layout = ReportLayoutCodec.ImportTrusted(target, baseline);
        var seed = await renderer.BuildNativeSeedAsync(layout, CancellationToken.None);

        // Stamp Name just like NativeReportDesignerBridge.OpenAsync does
        var draftName = NativeReportDesignerBridge.ReportName(Guid.NewGuid());
        var seedDoc = XDocument.Load(new MemoryStream(seed, writable: false));
        seedDoc.Root!.SetAttributeValue("Name", draftName);
        using (var ms = new MemoryStream()) { seedDoc.Save(ms, SaveOptions.DisableFormatting); seed = ms.ToArray(); }

        // 1. Round-trip through DevExpress Web Report Designer's IReportJsonSerializer + realistic user edits:
        //    edit document title (lblTitle), rename caption, move label freely, change font size/family, nudge column header.
        using var loaded = XtraReport.FromXmlStream(new MemoryStream(seed, writable: false), loadState: true);
        var json = serializer.SerializeToJson(loaded);
        using var roundTripped = serializer.DeserializeFromJson(json.ReportLayoutJson);
        var titleLbl = roundTripped.AllControls<XRLabel>().First(c => c.Name == "lblTitle");
        titleLbl.Text = "TAX INVOICE";
        titleLbl.Font = new DXFont("Calibri", 18f, DXFontStyle.Bold);
        var lbl = roundTripped.AllControls<XRLabel>().First(c => c.Name == "lblRightVal2");
        lbl.LocationFloat = new PointFloat(lbl.LocationFloat.X - 2f, lbl.LocationFloat.Y);
        var colHdr = roundTripped.AllControls<XRLabel>().First(c => c.Name == "colHdr2");
        colHdr.Text = "Goods Description";
        colHdr.LocationFloat = new PointFloat(colHdr.LocationFloat.X + 2f, colHdr.LocationFloat.Y);
        using var savedMs = new MemoryStream();
        roundTripped.SaveLayoutToXml(savedMs);

        // 2. Also simulate the browser JS client's benign serialization artifacts:
        //    renumbered Ref/DataSource="#Ref-99", <Extensions>, LF-only DataSourceSchema,
        //    SnapGridSize, rounded PageWidth/PageHeight, compact Margins, and StylePriority on ServerCopyMark.
        var editedDoc = XDocument.Load(new MemoryStream(savedMs.ToArray(), writable: false));
        var root = editedDoc.Root!;
        root.SetAttributeValue("Ref", "0");
        root.SetAttributeValue("DataSource", "#Ref-99");
        root.Element("ComponentStorage")!.Element("Item1")!.SetAttributeValue("Ref", "99");
        root.SetAttributeValue("Margins", "50,50,50,50");
        root.SetAttributeValue("PageWidthF", "826.77");
        root.SetAttributeValue("PageHeightF", "1169.29");
        root.SetAttributeValue("PageWidth", "827");
        root.SetAttributeValue("PageHeight", "1169");
        root.SetAttributeValue("SnapGridSize", "12.5");
        root.SetAttributeValue("SnappingMode", "SnapLines");
        root.SetAttributeValue("ReportUnit", "HundredthsOfAnInch");
        root.SetAttributeValue("Dpi", "100");
        root.SetAttributeValue("RequestParameters", "false");
        root.SetAttributeValue("DataSourceSchema", root.Attribute("DataSourceSchema")!.Value.Replace("\r\n", "\n"));
        root.Add(new XElement("Extensions",
            new XElement("Item1",
                new XAttribute("Ref", "100"),
                new XAttribute("Key", "DataSerializationExtension"),
                new XAttribute("Value", "XtraReport"))));
        var copyMark = root.Descendants().Single(e => (string?)e.Attribute("Name") == "ServerCopyMark");
        copyMark.SetAttributeValue("Multiline", "true");
        copyMark.SetAttributeValue("Padding", "2,2,0,0,100");
        copyMark.Add(new XElement("StylePriority", new XAttribute("Ref", "101"), new XAttribute("UseFont", "false")));

        // Simulate DevExpress Web Report Designer serializing Bands in visual order
        // (TopMargin, PageHeader, ReportHeader, Detail, ReportFooter, PageFooter, BottomMargin)
        // plus benign web-designer band/control attributes (BackColor="Transparent", TextFormatString="", Expanded="true").
        var bandsEl = root.Element("Bands")!;
        var visualOrder = new[]
        {
            "TopMarginBand", "PageHeaderBand", "ReportHeaderBand", "DetailBand",
            "ReportFooterBand", "PageFooterBand", "BottomMarginBand"
        };
        var reordered = visualOrder
            .Select(kind => bandsEl.Elements().Single(b => (string?)b.Attribute("ControlType") == kind))
            .ToArray();
        var bandIdx = 0;
        foreach (var b in reordered)
        {
            b.Name = "Item" + (++bandIdx);
            b.SetAttributeValue("Expanded", "true");
            b.SetAttributeValue("Visible", "true");
        }
        bandsEl.ReplaceNodes(reordered);
        var movedLabelEl = root.Descendants().Single(e => (string?)e.Attribute("Name") == "lblRightVal2");
        movedLabelEl.SetAttributeValue("BackColor", "Transparent");
        movedLabelEl.SetAttributeValue("TextFormatString", "");
        movedLabelEl.SetAttributeValue("ProcessDuplicatesMode", "Leave");

        // Save indented XML (SaveOptions.None), matching XtraReport.SaveLayoutToXml(Stream),
        // while seed was saved with SaveOptions.DisableFormatting (matching OpenAsync).
        using var candidateMs = new MemoryStream();
        editedDoc.Save(candidateMs, SaveOptions.None);

        var projected = NativeReportDesignerBridge.ProjectNative(layout, seed, candidateMs.ToArray());
        Assert.NotNull(projected);

        // 3. Also verify omitting DataSourceSchema entirely (when ComponentStorage matches) succeeds
        root.Attribute("DataSourceSchema")?.Remove();
        using var noSchemaMs = new MemoryStream();
        editedDoc.Save(noSchemaMs, SaveOptions.None);
        Assert.NotNull(NativeReportDesignerBridge.ProjectNative(layout, seed, noSchemaMs.ToArray()));

        // 4. Tampering ComponentStorage Base64 or adding an unknown Extension is still rejected
        var tamperedDoc = new XDocument(editedDoc);
        tamperedDoc.Root!.Element("Extensions")!.Add(
            new XElement("Item2", new XAttribute("Ref", "102"), new XAttribute("Key", "CustomEvilExt"), new XAttribute("Value", "Evil")));
        using var tamperedMs = new MemoryStream();
        tamperedDoc.Save(tamperedMs, SaveOptions.DisableFormatting);
        Assert.Throws<InvalidDataException>(() => NativeReportDesignerBridge.ProjectNative(layout, seed, tamperedMs.ToArray()));
    }

    [Fact]
    public async Task ComprehensiveUserWorkflow_CaptionResizeRemoveAddCalculationSummaryMarginBorders_SavesAndRendersPdf()
    {
        var renderer = new DevExpressReportRenderService();
        var target = ReportLayoutCodec.Target(ReportModules.Sales, ReportDocTypes.Invoice);
        var baseline = (byte[])BaselineBytesMethod.Invoke(null, [target])!;
        var layout = ReportLayoutCodec.ImportTrusted(target, baseline);
        var seed = await renderer.BuildNativeSeedAsync(layout, CancellationToken.None);

        var draftName = NativeReportDesignerBridge.ReportName(Guid.NewGuid());
        var seedDoc = XDocument.Load(new MemoryStream(seed, writable: false));
        seedDoc.Root!.SetAttributeValue("Name", draftName);
        using (var ms = new MemoryStream()) { seedDoc.Save(ms, SaveOptions.DisableFormatting); seed = ms.ToArray(); }

        var projected = MutateAndProject(layout, seed, rpt =>
        {
            // 1. Change Margins & margin band heights
            rpt.Margins = new(35, 35, 30, 30);
            rpt.Bands.OfType<TopMarginBand>().Single().HeightF = 30;
            rpt.Bands.OfType<BottomMarginBand>().Single().HeightF = 30;

            var hdr = rpt.Bands.OfType<ReportHeaderBand>().Single();
            var detail = rpt.Bands.OfType<DetailBand>().Single();
            var footer = rpt.Bands.OfType<ReportFooterBand>().Single();

            // 2. Change Caption + Font family/Italic + Borders
            var title = rpt.AllControls<XRLabel>().Single(c => c.Name == "lblTitle");
            title.Text = "TAX INVOICE (SST)";
            title.Font = new DXFont("Calibri", 16f, DXFontStyle.Bold | DXFontStyle.Italic);
            title.Borders = BorderSide.Bottom;
            title.BorderWidth = 2f;

            // 3. Resize a field
            var desc = detail.Controls.OfType<XRLabel>().Single(c => c.Name == "colVal2");
            desc.SizeF = new SizeF(desc.SizeF.Width + 20f, 18f);

            // 4. Remove a static caption AND remove a bound field
            var shipLabel = hdr.Controls.OfType<XRLabel>().FirstOrDefault(c => c.Name == "lblShipHdr");
            if (shipLabel is not null) hdr.Controls.Remove(shipLabel);
            var shipAddr2 = hdr.Controls.OfType<XRLabel>().Single(c => c.Name == "lblRightVal2");
            hdr.Controls.Remove(shipAddr2);

            // 5. Add new static caption, new approved field, vertical line, and date PageInfo
            hdr.HeightF += 35;
            hdr.Controls.Add(new XRLabel
            {
                Name = "lblCustomNote",
                Text = "Total Due (Approved By Finance):",
                Font = new DXFont("Arial", 9f, DXFontStyle.Bold),
                LocationFloat = new PointFloat(0, hdr.HeightF - 28),
                SizeF = new SizeF(240, 20)
            });
            var regField = new XRLabel
            {
                Name = "lblRegNo",
                Text = "lblRegNo",
                LocationFloat = new PointFloat(250, hdr.HeightF - 28),
                SizeF = new SizeF(180, 20)
            };
            regField.ExpressionBindings.Add(new ExpressionBinding("BeforePrint", "Text", "[Header_CompanyRegistrationNo]"));
            hdr.Controls.Add(regField);
            hdr.Controls.Add(new XRLine
            {
                Name = "lnDividerVert",
                LineDirection = LineDirection.Vertical,
                LineWidth = 2f,
                LocationFloat = new PointFloat(244, hdr.HeightF - 28),
                SizeF = new SizeF(4, 20)
            });
            hdr.Controls.Add(new XRPageInfo
            {
                Name = "piPrintDate",
                PageInfo = PageInfo.DateTime,
                TextFormatString = "{0:dd-MMM-yyyy}",
                LocationFloat = new PointFloat(500, hdr.HeightF - 28),
                SizeF = new SizeF(140, 20)
            });

            // 6. Change calculation expression + add Summary label in ReportFooter
            var net = detail.Controls.OfType<XRLabel>().Single(c => c.Name == "colVal6");
            net.ExpressionBindings[0].Expression = "[Qty] * [UnitPrice]";
            net.TextFormatString = "RM {0:#,##0.00}";

            footer.HeightF += 30;
            var grandSum = new XRLabel
            {
                Name = "lblCalcTotal",
                TextFormatString = "{0:N2}",
                Font = new DXFont("Arial", 10f, DXFontStyle.Bold),
                Borders = BorderSide.All,
                LocationFloat = new PointFloat(500, footer.HeightF - 24),
                SizeF = new SizeF(160, 22)
            };
            grandSum.ExpressionBindings.Add(new ExpressionBinding("BeforePrint", "Text", "sumSum([NetAmount])"));
            grandSum.Summary.Running = SummaryRunning.Report;
            grandSum.Summary.Func = SummaryFunc.Sum;
            footer.Controls.Add(grandSum);
        });

        Assert.Equal(35f, projected.Left);
        Assert.Equal(35f, projected.Right);
        Assert.Equal(30f, projected.Top);
        Assert.Equal(30f, projected.Bottom);
        Assert.DoesNotContain(projected.Bands.SelectMany(b => b.Controls), c => c.Name == "lblRightVal2");
        var calcNet = projected.Bands.SelectMany(b => b.Controls).Single(c => c.Name == "colVal6");
        Assert.Equal("[Qty] * [UnitPrice]", calcNet.Expression);
        Assert.Equal("RM {0:#,##0.00}", calcNet.Format);
        var sumCtrl = projected.Bands.SelectMany(b => b.Controls).Single(c => c.Name == "lblCalcTotal");
        Assert.Equal("Sum", sumCtrl.SummaryFunc);
        Assert.Equal("Report", sumCtrl.SummaryRunning);

        // Verify JSON encode/decode round-trip + real PDF rendering
        var encoded = ReportLayoutCodec.Encode(projected, target);
        var decoded = ReportLayoutCodec.Decode(encoded, target);
        using var sample = ReportLayoutCodec.CreateSample(decoded);
        var pdf = await renderer.RenderLayoutPdfAsync(decoded, sample, ReportLayoutRenderMark.Sample, CancellationToken.None);
        Assert.True(pdf.PdfBytes.Length > 1000);
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(pdf.PdfBytes, 0, 5));
    }

    private static async Task<bool> RunOnSingleThreadedSyncContextAsync(Func<Task> work, TimeSpan timeout)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var queue = new BlockingCollection<(SendOrPostCallback Callback, object? State)>();
            var ctx = new QueuedSynchronizationContext(queue);
            SynchronizationContext.SetSynchronizationContext(ctx);

            _ = ExecuteAsync();
            async Task ExecuteAsync()
            {
                try
                {
                    await work();
                    done.TrySetResult();
                }
                catch (Exception ex)
                {
                    done.TrySetException(ex);
                }
                finally
                {
                    queue.CompleteAdding();
                }
            }

            foreach (var (cb, state) in queue.GetConsumingEnumerable())
            {
                cb(state);
            }
        })
        {
            IsBackground = true
        };
        thread.Start();

        var finished = await Task.WhenAny(done.Task, Task.Delay(timeout));
        if (finished != done.Task)
            return false;

        await done.Task;
        return true;
    }

    private sealed class QueuedSynchronizationContext(
        BlockingCollection<(SendOrPostCallback Callback, object? State)> queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            if (!queue.IsAddingCompleted)
                queue.Add((d, state));
        }
    }

    private sealed class StubAuthenticationStateProvider(ClaimsPrincipal principal) : AuthenticationStateProvider
    {
        public override async Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            await Task.Delay(5);
            return new AuthenticationState(principal);
        }
    }

    private sealed class AsyncYieldSecurityValidator(bool isValid) : IAuthSecurityStateValidator
    {
        public async Task<bool> IsValidAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default)
        {
            await Task.Delay(5, cancellationToken);
            return isValid;
        }
    }

    private sealed class AsyncYieldAccessRights(HashSet<string> grants) : IAccessRightService
    {
        public Task<bool> CanAccessAsync(string menuCode, CancellationToken cancellationToken = default) =>
            CanAsync(menuCode, PermissionCodes.Access, cancellationToken);
        public async Task<bool> CanAsync(string menuCode, string permissionCode, CancellationToken cancellationToken = default)
        {
            await Task.Delay(5, cancellationToken);
            return grants.Contains($"{menuCode}:{permissionCode}");
        }
        public Task<IReadOnlySet<string>> GetPermissionsAsync(string menuCode, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
        public Task<MenuAccessRight?> GetAccessAsync(string menuCode, CancellationToken cancellationToken = default) =>
            Task.FromResult<MenuAccessRight?>(null);
        public Task<IReadOnlyDictionary<string, MenuAccessRight>> GetAllAccessAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, MenuAccessRight>>(new Dictionary<string, MenuAccessRight>());
        public Task RefreshPermissionsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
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
