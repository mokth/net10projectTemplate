using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Quality;
using ErpWeb.Model.Data;
using Microsoft.EntityFrameworkCore;
using static ErpWeb.Core.Purchase.PoSupplierPerformanceCalc;
using static ErpWeb.Core.Purchase.PoSupplierPerformanceMetric;
using static ErpWeb.Core.Purchase.PoSupplierPerformanceSection;
using static ErpWeb.Core.Purchase.PoSupplierPerformanceState;

namespace ErpWeb.Core.Purchase;

public sealed partial class PoSupplierPerformanceService
{
    private const PoSupplierPerformanceSection QualitySection = PoSupplierPerformanceSection.Quality;
    private sealed record QualityLine(
        long CaseId, long LineId, string CaseNo, string Supplier, string? Name, DateTime Date, string SourceType,
        string Status, string? Decision, long? SourceHeader, int? SourceRevision, long? SourceDetail,
        Guid? DeliveryInstance, string? PoNo, short? PoRelease, short? PoLine, string Item, string Uom,
        byte[] Version);

    private async Task ReadQualityAsync(
        AppDbContext db, PoSupplierPerformanceQuery query, Gate gate, Dataset data, CancellationToken ct)
    {
        var readiness = await QaSchemaReadiness.EvaluateAsync(db, ct);
        if (readiness.ShouldSkipAllQaQueries)
        {
            data.States[QualitySection] = NotApplicable;
            return;
        }
        if (!gate.Read(MenuCodes.QualityInquiry))
        {
            data.States[QualitySection] = Restricted;
            return;
        }
        if (!readiness.ForFeature(readiness.Incoming).CanQuery)
        {
            data.States[QualitySection] = Unavailable;
            return;
        }

        var through = query.DateTo!.Value.AddDays(1);
        var source = from qaCase in db.QaCases.AsNoTracking()
                     from line in qaCase.Lines
                     where qaCase.CompanyCode == gate.Company && qaCase.BranchCode == gate.Branch
                         && qaCase.SupplierCode != null && qaCase.SupplierCode != ""
                         && (query.Mode == PoSupplierPerformanceMode.ByItem || qaCase.SupplierCode == query.SupplierCode)
                         && (query.ItemCode == null || line.ItemCode == query.ItemCode)
                         && qaCase.CaseDate >= query.DateFrom && qaCase.CaseDate < through
                         && (qaCase.SourceType == QaSourceTypes.IncomingPreGrn || qaCase.SourceType == QaSourceTypes.PostedGrn)
                         && qaCase.Status != QaCaseStatuses.Draft && qaCase.Status != QaCaseStatuses.Cancelled
                     orderby qaCase.CaseDate, qaCase.Uid, line.Uid
                     select new QualityLine(qaCase.Uid, line.Uid, qaCase.CaseNo, qaCase.SupplierCode, qaCase.SupplierName,
                         qaCase.CaseDate, qaCase.SourceType, qaCase.Status, qaCase.ReviewDecision, qaCase.SourceHeaderId,
                         qaCase.SourceDocumentRevision, line.SourceLineId, qaCase.DeliveryInstanceId,
                         line.PoNo ?? qaCase.PoNo, line.PoRelNo ?? qaCase.PoRelNo, line.PoLineNo,
                         line.ItemCode, line.Uom, qaCase.RowVersion);
        var lines = await BoundedAsync(source, data, ct);
        var orderAccess = gate.Read(MenuCodes.PurchaseOrder);
        var grAccess = gate.Read(MenuCodes.InventoryGoodsReceipt);
        var orderFacts = new Dictionary<(string, short), OrderFact>();
        if (orderAccess)
        {
            foreach (var keys in lines.Where(line => IsKnownCode(line.PoNo)).Select(line => line.PoNo!).Distinct().Chunk(KeyBatchSize))
            {
                var facts = await BoundedAsync(db.PoOrders.AsNoTracking().Where(order => order.CompanyCode == gate.Company
                        && order.BranchCode == gate.Branch && keys.Contains(order.PoNo))
                    .OrderBy(order => order.PoNo).ThenBy(order => order.PoRelNo)
                    .Select(order => new OrderFact(order.PoNo, order.PoRelNo, order.CreatedBy, order.VendCode,
                        order.VendName, order.Status, order.PoDate, order.PoType, order.OneTime ?? false, order.RowVersion)), data, ct);
                foreach (var row in facts) orderFacts.Add((Clean(row.No)!, row.Release), row);
            }
        }

        var permitted = new List<QualityLine>();
        var restrictedCases = new HashSet<long>();
        foreach (var row in lines)
        {
            if (row.SourceType == QaSourceTypes.PostedGrn && !grAccess)
            {
                restrictedCases.Add(row.CaseId);
                continue;
            }
            if (IsKnownCode(row.PoNo) && (!orderAccess || row.PoRelease is not short release
                || !orderFacts.TryGetValue((Clean(row.PoNo)!, release), out var order)
                || !SameCode(order.Supplier, row.Supplier) || !await CanReadOrderAsync(db, gate, data, order, ct)))
            {
                restrictedCases.Add(row.CaseId);
                continue;
            }
            permitted.Add(row);
        }

        var accepted = new Dictionary<long, (decimal Accept, decimal Reject, string? Note)>();
        foreach (var keys in permitted.Select(row => row.LineId).Chunk(KeyBatchSize))
        {
            var decisions = await BoundedAsync(db.QaDispositionLines.AsNoTracking()
                .Where(row => keys.Contains(row.CaseLineId) && row.Case.CompanyCode == gate.Company && row.Case.BranchCode == gate.Branch)
                .OrderBy(row => row.Uid).Select(row => new { row.CaseLineId, row.Kind, row.Qty, row.ReasonCode, row.Remarks }), data, ct);
            foreach (var group in decisions.GroupBy(row => row.CaseLineId))
            {
                accepted[group.Key] = (IvQty.Round(group.Where(row => row.Kind == QaDispositionKinds.Accept).Sum(row => row.Qty)),
                    IvQty.Round(group.Where(row => row.Kind == QaDispositionKinds.Reject).Sum(row => row.Qty)),
                    string.Join("; ", group.Where(row => row.Kind == QaDispositionKinds.Reject).Select(row => row.ReasonCode ?? row.Remarks)
                        .Where(IsKnownCode).Distinct()));
            }
            var grants = await BoundedAsync(db.QaReceiptGrants.AsNoTracking()
                .Where(row => row.CompanyCode == gate.Company && row.BranchCode == gate.Branch && keys.Contains(row.CaseLineId))
                .OrderBy(row => row.Uid).Select(row => new { row.CaseLineId, row.AcceptedQty, row.RejectedQty }), data, ct);
            foreach (var grant in grants)
                accepted[grant.CaseLineId] = (grant.AcceptedQty, grant.RejectedQty, accepted.GetValueOrDefault(grant.CaseLineId).Note);
        }

        var receiptLinks = new Dictionary<long, QualityReceipt>();
        foreach (var ids in permitted.Where(row => row.SourceType == QaSourceTypes.PostedGrn && row.SourceDetail is > 0 and <= int.MaxValue)
                     .Select(row => (int)row.SourceDetail!.Value).Distinct().Chunk(KeyBatchSize))
        {
            var receipts = await BoundedAsync(from line in db.IvTrxBatchDetails.AsNoTracking()
                join batch in db.IvTrxBatches.AsNoTracking() on line.BatchId equals batch.Id
                where ids.Contains(line.Id) && line.CompanyCode == gate.Company && line.BranchCode == gate.Branch
                    && batch.CompanyCode == gate.Company && batch.BranchCode == gate.Branch
                    && batch.TrxType == IvTrxTypes.GoodsReceive && batch.BatchStatus == IvBatchStatuses.Posted
                    && batch.DeletedAtUtc == null && batch.TrxDtTime < gate.Today.AddDays(1)
                orderby line.Id
                select new QualityReceipt(line.Id, batch.Id, line.DocumentRevision, line.ICode, line.PoNo,
                    line.PoRelNo, line.PoLineNo, batch.PostedCount), data, ct);
            foreach (var receipt in receipts) receiptLinks[receipt.Id] = receipt;
        }

        foreach (var supplier in permitted.GroupBy(row => row.Supplier, StringComparer.OrdinalIgnoreCase))
        {
            var candidate = data.Supplier(supplier.Key, supplier.First().Name);
            var applicable = supplier.Where(row => !restrictedCases.Contains(row.CaseId)).ToArray();
            var partial = applicable.Length != supplier.Count();
            var final = applicable.Where(FinalQualityDecision).ToArray();
            var active = final.Where(row => row.SourceType != QaSourceTypes.PostedGrn || ActiveReceipt(row)).ToArray();
            var ambiguity = active.GroupBy(row => row.SourceType == QaSourceTypes.PostedGrn && row.SourceDetail.HasValue
                    ? $"GR/{row.SourceHeader}/{row.SourceDetail}/{row.SourceRevision}"
                    : row.DeliveryInstance.HasValue && row.PoLine.HasValue
                        ? $"PRE/{row.DeliveryInstance}/{row.PoNo}/{row.PoRelease}/{row.PoLine}" : $"QA/{row.LineId}")
                .Any(group => group.Select(row => row.CaseId).Distinct().Count() > 1);
            var metrics = SummarizeQuality(active.Select(row => DecisionFor(row)));
            var disputed = partial || ambiguity || !metrics.Reconciled;
            candidate.QualityScore = disputed ? new(EvidenceState.Incomplete) : metrics.CleanPercent is decimal clean
                ? Evidence.Available(clean, metrics.FinalCases) : new(EvidenceState.NoData);
            var evidence = applicable.Select(row =>
            {
                var decision = accepted.GetValueOrDefault(row.LineId);
                var basis = row.SourceType == QaSourceTypes.IncomingPreGrn ? "Pre-GRN" : "Posted GRN";
                var valid = final.Contains(row) && (row.SourceType == QaSourceTypes.IncomingPreGrn || ActiveReceipt(row));
                var note = !final.Contains(row) ? "Awaiting final decision" : !valid ? "Historical or unverified receipt link"
                    : decision.Reject > 0m ? "Rejected quantity" : decision.Accept > 0m ? "Accepted quantity" : "Undecided quantity";
                return new PoSupplierPerformanceEvidence($"QA/{row.LineId}", candidate.Key, row.Item, row.Date, "QA", row.CaseNo,
                    null, null, $"{note}{(IsKnownCode(decision.Note) ? $" · {decision.Note}" : string.Empty)}",
                    valid ? [QualityCases, CleanCases, QuantityAcceptance] : [Exceptions])
                {
                    CanNavigate = gate.Read(MenuCodes.QualityWorkbench),
                    Quantity = valid ? decision.Accept : null, Uom = row.Uom,
                    StandardQuantity = valid ? decision.Reject : null, StandardUom = row.Uom, Basis = basis
                };
            }).ToArray();
            var figures = new List<PoSupplierPerformanceFigure>
            {
                new(QualityCases, metrics.FinalCases, "cases"),
                new(CleanCases, disputed ? null : metrics.CleanPercent, "%", metrics.CleanCases, metrics.FinalCases)
            };
            foreach (var group in active.GroupBy(row => (row.Item, row.Uom, row.SourceType)))
            {
                var decisions = group.Select(DecisionFor).ToArray();
                var acceptQty = decisions.Sum(row => row.Accepted);
                var rejectQty = decisions.Sum(row => row.Rejected);
                figures.Add(new(QuantityAcceptance, !disputed && acceptQty + rejectQty > 0m
                    ? 100m * acceptQty / (acceptQty + rejectQty) : null, $"% · {group.Key.Item} {group.Key.Uom} · {group.Key.SourceType}"));
            }
            var menus = new List<string> { MenuCodes.QualityInquiry };
            if (applicable.Any(row => IsKnownCode(row.PoNo))) menus.Add(MenuCodes.PurchaseOrder);
            if (applicable.Any(row => row.SourceType == QaSourceTypes.PostedGrn)) menus.Add(MenuCodes.InventoryGoodsReceipt);
            candidate.Sections[QualitySection] = new(disputed ? Incomplete : evidence.Length > 0 ? Available : NoData, figures,
                evidence, menus, disputed ? "A case has overlapping or restricted evidence." : null);
            foreach (var month in active.GroupBy(row => Month(row.Date)))
            {
                var monthly = SummarizeQuality(month.Select(DecisionFor));
                data.Trends.Add(new(candidate.Key, QualitySection, month.Key, [new(QualityCases, monthly.FinalCases, "cases"),
                    new(CleanCases, disputed ? null : monthly.CleanPercent, "%", monthly.CleanCases, monthly.FinalCases)]));
            }
            data.SourceVersions.AddRange(applicable.Select(row => $"QA/{row.CaseId}/{Convert.ToHexString(row.Version)}"));
        }

        if (restrictedCases.Count > 0)
        {
            data.States[QualitySection] = Restricted;
        }

        QualityDecision DecisionFor(QualityLine row)
        {
            var decision = accepted.GetValueOrDefault(row.LineId);
            return new QualityDecision(row.CaseId, row.LineId, decision.Accept, decision.Reject);
        }

        bool ActiveReceipt(QualityLine row) => row.SourceDetail.HasValue && receiptLinks.TryGetValue(row.SourceDetail.Value, out var receipt)
            && row.SourceHeader == receipt.BatchId && row.SourceRevision == receipt.Revision && SameCode(row.Item, receipt.Item)
            && ((!IsKnownCode(row.PoNo) && !IsKnownCode(receipt.PoNo)) ||
                (SameCode(row.PoNo, receipt.PoNo) && row.PoRelease == receipt.PoRelease && row.PoLine == receipt.PoLine));
    }

    private sealed record QualityReceipt(long Id, int BatchId, int Revision, string? Item, string? PoNo,
        short? PoRelease, short? PoLine, int PostedCount);

    private static bool FinalQualityDecision(QualityLine row) =>
        row.Status is QaCaseStatuses.Approved or QaCaseStatuses.Rejected ||
        (row.Status == QaCaseStatuses.Closed && row.Decision is QaCaseStatuses.Approved or QaCaseStatuses.Rejected);
}
