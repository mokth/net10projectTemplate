using System.Data;
using System.Security.Claims;

namespace ErpWeb.Core.Reporting;

public sealed record ReportLayoutPrintResult(ReportRenderOutput Output, string FileName, string Title);

/// <summary>Read-only protected printing. No user layout can select a view, provider, or document.</summary>
public sealed class ReportLayoutPrintService(ReportLayoutCentreService layouts, IReportAuthorizationService authorization,
    IReportDataProviderResolver providers, ISqlViewReportDataLoader views, IReportLayoutRenderer renderer)
{
    public async Task<ReportLayoutPrintResult> RenderAsync(ClaimsPrincipal principal, ReportDescriptor descriptor,
        ReportDocumentKey key, Guid versionId, CancellationToken ct = default)
    {
        var actor = await Authorize(principal, descriptor, ct);
        var published = await layouts.PublishedAsync(principal, descriptor.Module, descriptor.DocType, versionId, ct);
        var request = new ReportDataRequest { Actor = actor, Descriptor = descriptor, Key = key, UseProtectedStarterView=ReportLayoutCodec.HasProtectedStarter(descriptor.Module,descriptor.DocType) };
        var first = await Read(request, published.Layout, ct);
        using var projection = first.Data;
        var output = await renderer.RenderLayoutPdfAsync(published.Layout, projection, first.Mark, ct);

        // Recheck rights, lifecycle, exact revision and printable data after the PDF
        // completes. Never return a generated file after a detected concurrent change.
        if (await Authorize(principal, descriptor, ct) != actor) throw Denied();
        var current = await layouts.PublishedAsync(principal, descriptor.Module, descriptor.DocType, versionId, ct);
        if (!published.Version.RowVersion.SequenceEqual(current.Version.RowVersion) ||
            !published.Version.LayoutHash.SequenceEqual(current.Version.LayoutHash))
            throw new InvalidDataException("Report version changed. Select a report again.");
        var last = await Read(request, current.Layout, ct);
        using var latest = last.Data;
        if (first.Mark != last.Mark || !Equal(projection, latest))
            throw new InvalidDataException("Document changed while printing. Please refresh and try again.");
        if (await Authorize(principal, descriptor, ct) != actor) throw Denied();
        var finalVersion = await layouts.PublishedAsync(principal, descriptor.Module, descriptor.DocType, versionId, ct);
        if (!current.Version.RowVersion.SequenceEqual(finalVersion.Version.RowVersion) ||
            !current.Version.LayoutHash.SequenceEqual(finalVersion.Version.LayoutHash))
            throw new InvalidDataException("Report version changed. Select a report again.");
        return new(output, first.FileName, $"{published.Version.Name} (v{published.Version.Number})");
    }

    private async Task<ReportAuthorizedActor> Authorize(ClaimsPrincipal principal, ReportDescriptor descriptor, CancellationToken ct)
    {
        var result = await authorization.AuthorizePrintAsync(principal, descriptor, ct);
        return result.Succeeded && result.Actor is not null ? result.Actor : throw Denied();
    }

    private async Task<(DataSet Data, ReportLayoutRenderMark Mark, string FileName)> Read(
        ReportDataRequest request, ReportLayoutDocument layout, CancellationToken ct)
    {
        var provider = providers.Resolve(request.Descriptor.Module, request.Descriptor.DocType)
            ?? throw new InvalidDataException("Document read service is not configured.");
        var authorized = await provider.LoadAsync(request, ct);
        using var serviceData = authorized.DataSet;
        if (authorized.FailureKind == ReportFailureKind.Forbidden) throw Denied();
        if (!authorized.Succeeded || serviceData is null) throw new InvalidDataException("Document is not available.");
        var protectedPilot=layout.Target is ReportLayoutCodec.Invoice or ReportLayoutCodec.PurchaseOrder;
        var mark = protectedPilot?VerifyIdentity(serviceData,request):VerifyStandardIdentity(serviceData,request,false);
        if (mark == ReportLayoutRenderMark.Sample) throw Denied();

        // SQL view is the configured data source for saved versions. The real
        // document service is the permission and value authority, not a fallback.
        var view = await views.TryLoadFromViewAsync(request, ct);
        using var viewData = view?.DataSet;
        if (view?.Succeeded != true || viewData is null)
            throw new InvalidDataException("The approved SQL reporting view is unavailable.");
        if ((protectedPilot?VerifyIdentity(viewData,request):VerifyStandardIdentity(viewData,request,true)) != mark)
            throw new InvalidDataException("SQL reporting view status differs from the document.");
        if(!protectedPilot) AddCompanyFields(serviceData,viewData);
        var actual = ReportLayoutCodec.Project(layout, viewData);
        if (protectedPilot)
        {
            using var expected = ReportLayoutCodec.Project(layout, serviceData);
            if (!Equal(expected, actual))
            {
                actual.Dispose();
                throw new InvalidDataException("SQL reporting data differs from the document. Contact support.");
            }
        }
        else
        {
            // The existing SQL views contain joins/aggregates not present in
            // every document DTO. For non-pilot reports the provider remains
            // the exact read authority; verify available line identities and
            // require an unchanged projected SQL result across rendering.
            try { VerifyLineKeys(serviceData,viewData); ProductionReportDataConsistency.Verify(request.Descriptor,serviceData,viewData); VerifyCommonMoney(serviceData,viewData,layout); }
            catch { actual.Dispose();throw; }
        }
        return (actual, mark, authorized.DownloadFileName);
    }

    private static ReportLayoutRenderMark VerifyStandardIdentity(DataSet data,ReportDataRequest request,bool view)
    {
        var rows=data.Tables["Lines"]??throw new InvalidDataException("Missing report rows.");
        if(rows.Rows.Count is <1 or >2000) throw new InvalidDataException("Unsupported report row count.");
        var recordKey=RequiresRecordId(request.Descriptor);
        var key=recordKey?request.Key.RecordId?.ToString(System.Globalization.CultureInfo.InvariantCulture):request.Key.DocumentNo;
        if(string.IsNullOrWhiteSpace(key)) throw new InvalidDataException("Exact document key required.");
        var expected=$"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{key}"+(request.Key.Revision is int revision?$"|{revision}":"");
        var isSelfBilled=request.Descriptor.Module==ReportModules.Procurement &&
            request.Descriptor.DocType is ReportDocTypes.SelfBilledInvoice or ReportDocTypes.SelfBilledCreditNote or ReportDocTypes.SelfBilledDebitNote;
        string? status=null;
        string? irbmStatus=null;
        foreach(DataRow row in rows.Rows)
        {
            var company=rows.Columns.Contains("Header_CompanyCode")?"Header_CompanyCode":"CompanyCode";
            var branch=rows.Columns.Contains("Header_BranchCode")?"Header_BranchCode":"BranchCode";
            if(!TextEquals(row,company,request.Actor.CompanyCode)||!TextEquals(row,branch,request.Actor.BranchCode))
                throw new InvalidDataException("Report rows do not match the active company/branch.");
            if(view)
            {
                if(!ValueEquals(row,recordKey?"RecordId":"DocumentNo",key)||
                    (request.Key.Revision is int rev&&!ValueEquals(row,"Revision",rev.ToString(System.Globalization.CultureInfo.InvariantCulture)))||
                    (recordKey&&!string.IsNullOrWhiteSpace(request.Key.DocumentNo)&&!ValueEquals(row,"DocumentNo",request.Key.DocumentNo)))
                    throw new InvalidDataException("SQL view rows do not match the exact document key.");
            }
            else if(!TextEquals(row,"DocumentKey",expected))
                throw new InvalidDataException("Service report rows do not match the exact document key.");
            var statusField=rows.Columns.Contains("Header_Status")?"Header_Status":
                rows.Columns.Contains("Header_BatchStatus")?"Header_BatchStatus":rows.Columns.Contains("Header_PrStat")?"Header_PrStat":"Header_DocStatus";
            if(!rows.Columns.Contains(statusField)||row[statusField] is not string value||
                (status is not null&&status!=value.Trim()))
                throw new InvalidDataException("Inconsistent or missing authorized document status.");
            status=value.Trim();
            if(isSelfBilled)
            {
                if(!rows.Columns.Contains("Header_IrbmStatus"))
                    throw new InvalidDataException("Missing e-Invoice status column for self-billed report.");
                var rawIrbm=row["Header_IrbmStatus"];
                var currentIrbm=rawIrbm is null || rawIrbm==DBNull.Value ? string.Empty
                    : rawIrbm is string text ? text.Trim() : throw new InvalidDataException("Invalid e-Invoice status value.");
                if(irbmStatus is not null && !string.Equals(irbmStatus,currentIrbm,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Inconsistent e-Invoice status across report rows.");
                irbmStatus=currentIrbm;
            }
        }
        var copyMark=isSelfBilled
            ? ReportLayoutPolicy.GetSelfBilledCopyMark(status,irbmStatus)
            : ReportLayoutPolicy.GetCopyMark(request.Descriptor.Module,request.Descriptor.DocType,status);
        return copyMark switch
        {
            ReportLayoutPolicy.CopyMark.Draft=>ReportLayoutRenderMark.Draft,
            ReportLayoutPolicy.CopyMark.CurrentCopy=>ReportLayoutRenderMark.CurrentCopy,
            _=>throw Denied()
        };
    }

    public static bool RequiresRecordId(ReportDescriptor d)=>(d.Module==ReportModules.Sales&&d.DocType==ReportDocTypes.DeliveryRequest)||
        (d.Module==ReportModules.Procurement&&d.DocType==ReportDocTypes.Sourcing)||d.Module==ReportModules.Production &&
        d.DocType is ReportDocTypes.DailyProduction or ReportDocTypes.FinishedGoodReceipt or ReportDocTypes.WorkOrderTransfer or ReportDocTypes.ProductionStockReturn or ReportDocTypes.ProductionStockAdjustment;
    private static bool ValueEquals(DataRow row,string column,string expected)=>
        row.Table.Columns.Contains(column)&&row[column] is string or short or int or long &&
        string.Equals(Convert.ToString(row[column],System.Globalization.CultureInfo.InvariantCulture)?.Trim(),expected.Trim(),StringComparison.OrdinalIgnoreCase);

    private static void AddCompanyFields(DataSet service,DataSet view)
    {
        var a=service.Tables["Lines"]!; var b=view.Tables["Lines"]!;
        foreach(var field in new[]{"Header_CompanyLegalName","Header_CompanyRegistrationNo","Header_CompanyAddress3"})
        {
            if(b.Columns.Contains(field)||!a.Columns.Contains(field)||a.Columns[field]!.DataType!=typeof(string)) continue;
            var value=a.Rows[0][field];
            if(a.Rows.Cast<DataRow>().Any(r=>!Equals(r[field],value))) throw new InvalidDataException("Inconsistent company identity.");
            b.Columns.Add(field,typeof(string));
            foreach(DataRow row in b.Rows) row[field]=value;
        }
    }

    private static void VerifyCommonMoney(DataSet service,DataSet view,ReportLayoutDocument layout)
    {
        var a=service.Tables["Lines"]!; var b=view.Tables["Lines"]!;
        var fields=layout.Bands.SelectMany(x=>x.Controls).Select(x=>x.Field).OfType<string>().Distinct(StringComparer.Ordinal);
        var key=a.Columns.Contains("Line")?"Line":a.Columns.Contains("LineNo")?"LineNo":null;
        foreach(var field in fields.Where(f=>f.Contains("Price",StringComparison.OrdinalIgnoreCase)||f.Contains("Amount",StringComparison.OrdinalIgnoreCase)||
            f.Contains("Amnt",StringComparison.OrdinalIgnoreCase)||f.Contains("Tax",StringComparison.OrdinalIgnoreCase)||f.Contains("Cost",StringComparison.OrdinalIgnoreCase)))
        {
            if(!a.Columns.Contains(field)||!b.Columns.Contains(field)||a.Columns[field]!.DataType!=typeof(decimal)||b.Columns[field]!.DataType!=typeof(decimal)) continue;
            if(field.StartsWith("Header_",StringComparison.Ordinal))
            {
                if(a.Rows.Cast<DataRow>().Any(r=>!Equals(r[field],b.Rows[0][field]))||b.Rows.Cast<DataRow>().Any(r=>!Equals(r[field],b.Rows[0][field])))
                    throw new InvalidDataException("SQL report monetary value differs from the document: "+field);
            }
            else if(key is not null&&b.Columns.Contains("Line")&&a.Rows.Cast<DataRow>().All(r=>r[key] is short or int or long)&&b.Rows.Cast<DataRow>().All(r=>r["Line"] is short or int or long))
            {
                var orderedA=a.Rows.Cast<DataRow>().OrderBy(r=>Convert.ToInt64(r[key])).ToArray();
                var orderedB=b.Rows.Cast<DataRow>().OrderBy(r=>Convert.ToInt64(r["Line"])).ToArray();
                if(orderedA.Where((r,i)=>!Equals(r[field],orderedB[i][field])).Any()) throw new InvalidDataException("SQL report monetary line value differs from the document: "+field);
            }
        }
    }
    private static void VerifyLineKeys(DataSet service,DataSet view)
    {
        var a=service.Tables["Lines"]!;var b=view.Tables["Lines"]!;
        if(a.Rows.Count!=b.Rows.Count) throw new InvalidDataException("SQL report line count differs from the document.");
        var key=a.Columns.Contains("Line")?"Line":a.Columns.Contains("LineNo")?"LineNo":null;
        if(key is not null&&b.Columns.Contains("Line")&&a.Rows.Cast<DataRow>().All(r=>r[key] is short or int or long))
        {
            var serviceKeys=a.Rows.Cast<DataRow>().Select(r=>Convert.ToInt64(r[key])).Order().ToArray();
            var sqlKeys=b.Rows.Cast<DataRow>().Select(r=>Convert.ToInt64(r["Line"])).Order().ToArray();
            if(!serviceKeys.SequenceEqual(sqlKeys)||sqlKeys.Distinct().Count()!=sqlKeys.Length)
                throw new InvalidDataException("SQL report line identities differ from the document.");
        }
    }

    private static ReportLayoutRenderMark VerifyIdentity(DataSet data, ReportDataRequest request)
    {
        var lines = data.Tables["Lines"] ?? throw new InvalidDataException("Missing document lines.");
        if (lines.Rows.Count is < 1 or > 2000) throw new InvalidDataException("Unsupported document row count.");
        var po = request.Descriptor.RequiresRevision;
        var numberField = po ? "Header_PoNo" : "Header_InvNo";
        var indexes = new HashSet<int>();
        string? status = null;
        foreach (DataRow row in lines.Rows)
        {
            var companyField = lines.Columns.Contains("Header_CompanyCode") ? "Header_CompanyCode" : "CompanyCode";
            var branchField = lines.Columns.Contains("Header_BranchCode") ? "Header_BranchCode" : "BranchCode";
            if (!TextEquals(row, companyField, request.Actor.CompanyCode) ||
                !TextEquals(row, branchField, request.Actor.BranchCode) ||
                !TextEquals(row, numberField, request.Key.DocumentNo) ||
                (po && (!lines.Columns.Contains("Header_PoRelNo") || row["Header_PoRelNo"] is not short rev || rev != request.Key.Revision)) ||
                !lines.Columns.Contains("Header_Status") || row["Header_Status"] is not string rowStatus ||
                !lines.Columns.Contains("Line") || row["Line"] is not (int or short) ||
                !indexes.Add(Convert.ToInt32(row["Line"])))
                throw new InvalidDataException("Report rows do not match the exact authorized document.");
            status ??= rowStatus;
            if (!string.Equals(status, rowStatus, StringComparison.Ordinal))
                throw new InvalidDataException("Inconsistent document status.");
            foreach (DataColumn column in lines.Columns)
                if (column.ColumnName.StartsWith("Header_", StringComparison.Ordinal) &&
                    !Equals(row[column], lines.Rows[0][column]))
                    throw new InvalidDataException("Inconsistent document header.");
        }
        return ReportLayoutPolicy.GetCopyMark(request.Descriptor.Module, request.Descriptor.DocType, status) switch
        {
            ReportLayoutPolicy.CopyMark.Draft => ReportLayoutRenderMark.Draft,
            ReportLayoutPolicy.CopyMark.CurrentCopy => ReportLayoutRenderMark.CurrentCopy,
            _ => throw Denied()
        };
    }

    private static bool TextEquals(DataRow row, string column, string expected) =>
        row.Table.Columns.Contains(column) && row[column] is string value &&
        string.Equals(value.TrimEnd(), expected.TrimEnd(), StringComparison.OrdinalIgnoreCase);

    private static bool Equal(DataSet first, DataSet second)
    {
        var a = first.Tables["Lines"]!;
        var b = second.Tables["Lines"]!;
        if (a.Rows.Count != b.Rows.Count || a.Columns.Count != b.Columns.Count) return false;
        var orderedA = a.Rows.Cast<DataRow>().OrderBy(r => Convert.ToInt32(r["Line"])).ToArray();
        var orderedB = b.Rows.Cast<DataRow>().OrderBy(r => Convert.ToInt32(r["Line"])).ToArray();
        for (var i = 0; i < orderedA.Length; i++)
            foreach (DataColumn col in a.Columns)
                if (!b.Columns.Contains(col.ColumnName) || b.Columns[col.ColumnName]!.DataType != col.DataType ||
                    !Equals(orderedA[i][col], orderedB[i][col.ColumnName])) return false;
        return true;
    }

    private static UnauthorizedAccessException Denied() => new("Report access is not authorized.");
}
