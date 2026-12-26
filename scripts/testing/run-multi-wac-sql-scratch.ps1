param(
    [string]$Server = '.\SQLEXPRESS',
    [switch]$NoBuild,
    [switch]$SameItem,
    [switch]$RepeatedAndOther,
    [switch]$TwoPiles,
    [switch]$MoreLines,
    [switch]$MixedLocations,
    [switch]$BothItems,
    [switch]$EditRace,
    [switch]$InjectFailure,
    [switch]$SalesReturn,
    [switch]$SalesReturnRolledBack,
    [switch]$SalesReturnFailure,
    [switch]$ReversedSale,
    [switch]$ReversedSaleEdit,
    [switch]$ReversedSaleBusy,
    [switch]$ReversedSaleSingle,
    [switch]$ReversedSaleGoods,
    [switch]$ReversedSaleCorrection,
    [switch]$ReversedSaleCycle,
    [switch]$ReversedSaleSameTime,
    [switch]$ReversedSaleLate,
    [switch]$ReversedSaleLaterReceipt,
    [switch]$ReversedSaleLaterReceipts,
    [switch]$ReversedSaleMixedReceipts,
    [switch]$ReversedSaleLaterIssue,
    [switch]$ReversedSaleReceiptFirstIssue,
    [switch]$ReversedSaleMultipleIssues,
    [switch]$ReversedSaleReceiptFirstMultipleIssues,
    [switch]$ReversedSaleMixedReceiptsAndIssues,
    [switch]$ReversedSaleReceiptFirstInterleaved,
    [switch]$NeutralLaterPurchaseInvoice,
    [switch]$FullyCapitalizedPurchaseVariance,
    [switch]$PartialPurchaseVariance,
    [switch]$PartialPurchaseVarianceLot,
    [switch]$FullyConsumedPurchaseVariance,
    [switch]$BackdatedConsumedInvoice,
    [switch]$BackdatedInvoiceIssueReplay,
    [switch]$BackdatedInvoiceIssueFirst,
    [switch]$InvoiceBeforeIssue,
    [switch]$BackdatedInvoiceTwoIssues,
    [switch]$BackdatedInvoiceTenIssues,
    [switch]$BackdatedInvoiceTenConcurrent,
    [switch]$BackdatedInvoiceIssueBoundary,
    [switch]$BackdatedInvoiceMixedReceipt,
    [switch]$BackdatedInvoiceMixedReceiptFirst,
    [switch]$BackdatedInvoiceMixedGoods,
    [switch]$BackdatedInvoiceMixedGoodsFirst,
    [switch]$BackdatedInvoiceSameOrder,
    [switch]$BackdatedInvoiceSameOrderGoodsFirst,
    [switch]$BackdatedInvoiceDirectSale,
    [switch]$InvoiceBeforeDirectSale,
    [switch]$BackdatedInvoiceSaleReturn,
    [switch]$BackdatedInvoiceUnbilledDelivery,
    [switch]$BackdatedInvoiceBilledDelivery,
    [switch]$BackdatedInvoiceDeliveryReturn,
    [switch]$BackdatedInvoiceDirectSaleIssue,
    [switch]$BackdatedInvoiceDeliveryIssue,
    [switch]$BackdatedInvoiceDirectSaleTwoIssues,
    [switch]$BackdatedInvoiceSaleIssueBoundary,
    [switch]$BackdatedInvoiceSaleIssueReceipt,
    [switch]$BackdatedInvoiceDeliveryReceipt,
    [switch]$BackdatedInvoiceSaleGoods,
    [switch]$BackdatedInvoiceDeliveryGoods,
    [switch]$InvoiceBeforeSaleGoods,
    [switch]$InvoiceCanceledSaleCycle,
    [switch]$BackdatedInvoiceCanceledSaleCycle,
    [switch]$InvoiceRollbackCanceledSale,
    [switch]$InvoicePostCanceledSale,
    [switch]$InvoiceDuringCanceledSale,
    [switch]$InvoiceBeforeTwoIssues,
    [switch]$BackdatedInvoiceDepleted,
    [switch]$BackdatedPurchaseInvoice,
    [switch]$BackdatedPurchaseCreditNotePost,
    [switch]$BackdatedPurchaseCreditNoteRollback,
    [switch]$PurchaseCdnLaterIssuePost,
    [switch]$PurchaseCdnLaterIssueRollback,
    [switch]$PurchaseCdnIssueReplay,
    [switch]$PurchaseCdnMultiIssueReplay,
    [switch]$PurchaseCdnCanceledIssueReplay,
    [switch]$PurchaseCdnSameDayReplay,
    [switch]$PurchaseCdnLaterSameDayReplay,
    [switch]$PurchaseCdnLaterDayReplay,
    [switch]$CurrentDayCountReplay,
    [switch]$IssueBeforeZeroCountReplay,
    [switch]$IssueBeforeVarianceCountReplay,
    [switch]$ReceiptBeforeVarianceCountReplay,
    [switch]$CostChangingReceiptBeforeCountReplay,
    [switch]$ReceiptBeforeCountThenIssueReplay,
    [switch]$GoodsReceiptBeforeCountThenIssueReplay,
    [switch]$StandardGoodsReceiptBeforeCountThenIssueReplay,
    [switch]$FifoGoodsReceiptBeforeCountThenIssueReplay,
    [switch]$FifoIssueBeforeCountThenIssueReplay,
    [switch]$SubconWacReplay,
    [switch]$SubconStandardReplay,
    [switch]$SubconFifoReplay,
    [switch]$SubconFifoRace,
    [switch]$SubconCount,
    [switch]$SubconNeutralReceipt,
    [switch]$SubconStandardNeutralReceipt,
    [switch]$SubconFifoNeutralReceipt,
    [switch]$SubconNeutralGoodsReceipt,
    [switch]$SubconStandardNeutralGoodsReceipt,
    [switch]$SubconFifoNeutralGoodsReceipt,
    [switch]$SubconReturnWacReceipt,
    [switch]$SubconReturnStandardReceipt,
    [switch]$SubconReturnFifoReceipt,
    [switch]$SubconReturnWacGoodsReceipt,
    [switch]$SubconReturnStandardGoodsReceipt,
    [switch]$SubconReturnFifoGoodsReceipt,
    [switch]$PartlyConsumedNoteReplay,
    [switch]$PartlyConsumedNoteIssueRollback,
    [switch]$PurchaseCdnConsumedGuard,
    [switch]$StockReturningCdnReplay,
    [switch]$WacStockReturningCdnReplay,
    [switch]$StandardStockReturningCdnReplay,
    [switch]$FifoChronologicalStockReturningCdn,
    [switch]$WacChronologicalStockReturningCdn,
    [switch]$StandardChronologicalStockReturningCdn,
    [switch]$FifoBackdatedInvoiceReplay,
    [switch]$BackdatedSalesRootReplay,
    [switch]$WacBackdatedSalesRootReplay,
    [switch]$StandardBackdatedSalesRootReplay,
    [switch]$WacBackdatedSalesReturnCdnReplay,
    [switch]$StandardBackdatedSalesReturnCdnReplay,
    [switch]$FifoBackdatedSalesReturnCdnReplay,
    [switch]$WacBackdatedProductionIssueReplay,
    [switch]$StandardBackdatedProductionIssueReplay,
    [switch]$FifoBackdatedProductionIssueReplay,
    [switch]$WacBackdatedProductionReturnReplay,
    [switch]$StandardBackdatedProductionReturnReplay,
    [switch]$FifoBackdatedProductionReturnReplay,
    [switch]$StandardGrInvoiceVarianceReplay,
    [switch]$FifoGrConsumedInvoiceReplay,
    [switch]$ValuationReportFilters,
    [switch]$WacQaPurchaseReturnClose,
    [switch]$StandardQaPurchaseReturnClose,
    [switch]$FifoQaPurchaseReturnClose,
    [switch]$WacClosedPeriodCorrection,
    [switch]$WacClosedPeriodPurchaseCredit,
    [switch]$StandardClosedPeriodPurchaseCredit,
    [switch]$FifoClosedPeriodPurchaseCredit,
    [switch]$WacFinancialCreditLockOrder,
    [switch]$LegacyFinancialNotePostClose,
    [switch]$LegacyFinancialNoteLockSafety,
    [switch]$LegacyFinancialNoteRollbackClose,
    [switch]$LegacyClosedPeriodPurchaseInvoice,
    [switch]$LegacyPurchaseInvoiceCloseRace,
    [switch]$LegacyPurchaseInvoiceCloseRaceNoCoordinator,
    [switch]$LegacyPurchaseInvoicePostCloseRace,
    [switch]$LegacyPurchaseInvoicePostCloseRaceNoCoordinator,
    [switch]$ActiveLedgerMissingPurchaseCosting,
    [switch]$ActiveLedgerMissingFinancialCdnCosting,
    [switch]$ActivePurchaseInvoiceLockOrder,
    [switch]$LegacyInvoiceCreditPostCloseRace,
    [switch]$LegacyInvoiceCreditRollbackCloseRace,
    [switch]$ConfiguredLegacyCreditPostCloseRace,
    [switch]$ConfiguredLegacyCreditRollbackCloseRace,
    [switch]$LegacyInvoiceCreditLockSafety,
    [switch]$MultiLineLegacyCreditPostClose,
    [switch]$MultiLinePurchaseInvoicePostClose,
    [switch]$MultiLinePurchaseInvoiceRollbackClose,
    [switch]$ConfiguredMultiInvoicePostClose,
    [switch]$ConfiguredMultiInvoiceRollbackClose,
    [switch]$MultiLinePurchaseInvoiceLockSafety,
    [switch]$WacActiveMultiInvoicePostClose,
    [switch]$WacActiveMultiInvoiceRollbackClose,
    [switch]$StandardActiveMultiInvoicePostClose,
    [switch]$StandardActiveMultiInvoiceRollbackClose,
    [switch]$FifoActiveMultiInvoicePostClose,
    [switch]$FifoActiveMultiInvoiceRollbackClose,
    [switch]$FifoMultiInvoiceReplayRefusal,
    [switch]$MultiLineLegacyCreditRollbackClose,
    [switch]$ConfiguredMultiLineCreditPostClose,
    [switch]$ConfiguredMultiLineCreditRollbackClose,
    [switch]$LegacyCreditMissingInvoiceLineRollbackClose,
    [switch]$MultiLineLegacyCreditLockSafety,
    [switch]$WacActiveMultiLineCreditPostClose,
    [switch]$WacActiveMultiLineCreditRollbackClose,
    [switch]$StandardActiveMultiLineCreditPostClose,
    [switch]$StandardActiveMultiLineCreditRollbackClose,
    [switch]$FifoActiveMultiLineCreditPostClose,
    [switch]$FifoActiveMultiLineCreditRollbackClose,
    [switch]$FifoPartialLegacyCreditConsumed,
    [switch]$WacActivePurchaseInvoiceClose,
    [switch]$StandardActivePurchaseInvoiceClose,
    [switch]$FifoActivePurchaseInvoiceClose,
    [switch]$WacClosedPeriodSalesCredit,
    [switch]$WacClosedPeriodSalesInvoice,
    [switch]$WacClosedPeriodLinkedSalesInvoice,
    [switch]$WacClosedPeriodOrderDeliveryInvoice,
    [switch]$WacClosedPeriodDirectOrderInvoice,
    [switch]$WacClosedPeriodMultiLineDeliveryInvoice,
    [switch]$SalesEvidenceDirect,
    [switch]$SalesEvidenceDelivery,
    [switch]$FifoMultilineCustomerReturn,
    [switch]$MultiLineGrAggregatePoQty,
    [switch]$DeliveryOrderRollbackClose,
    [switch]$DeliveryOrderForceClose,
    [switch]$PoLineIdentity,
    [switch]$PoReceiptReference,
    [switch]$PoReceiptPostRace,
    [switch]$PoReceiptCost,
    [switch]$PoReceiptFx,
    [switch]$PoInvoiceSourceIdentity,
    [switch]$PoLegacyCreditCurrency,
    [switch]$PoInvoiceCurrency,
    [switch]$PoInvoiceFx,
    [switch]$PoCdnFx,
    [switch]$SalesCdnFx,
    [switch]$SalesDirectInvoiceLock,
    [switch]$SalesInvoiceFxPrecision,
    [switch]$SalesInvoiceFx,
    [switch]$PoInvoiceReference,
    [switch]$ZeroVarianceStockCountClose,
    [switch]$PurchaseEstimate,
    [switch]$PeriodCloseReport,
    [switch]$CrossEpochClose,
    [switch]$MiscReceiptDraftClose,
    [switch]$GoodsReceiptDraftClose,
    [switch]$MiscIssueDraftClose,
    [switch]$ProductionMiDraftClose,
    [switch]$StockReturningCdnDraftClose,
    [switch]$ShipmentRebuildClose,
    [switch]$ProductionPadjClosedCorrection,
    [switch]$WacValuationSnapshotWatermark,
    [switch]$StandardValuationSnapshotWatermark,
    [switch]$FifoValuationSnapshotWatermark,
    [switch]$WacCostStateSnapshotWatermark,
    [switch]$StandardCostStateSnapshotWatermark,
    [switch]$FifoCostStateSnapshotWatermark,
    [switch]$CostStateUnvaluedRefusal,
    [switch]$InventoryMissingLedgerServices,
    [switch]$InventoryMissingHistoryLockOrder,
    [switch]$InventoryOrphanedPosting,
    [switch]$ProductionMonthCutoff,
    [switch]$ProductionWipValueClose,
    [switch]$ProductionLocationInquiry,
    [switch]$OpeningBalanceClose,
    [switch]$RecloseOrder,
    [switch]$MonthEndBoundary,
    [switch]$ValuationCountBoundary,
    [switch]$StandardFinalDepletion,
    [switch]$StandardOperatorRevaluation,
    [switch]$CostingMenuSetup,
    [switch]$ItemCostMenu,
    [switch]$ItemCostRead,
    [switch]$LegacyPartialReclose,
    [switch]$StockCardReplay,
    [switch]$StandardStockCardReplay,
    [switch]$FifoStockCardReplay
)

$ErrorActionPreference = 'Stop'
if ($CostingMenuSetup -or $ItemCostMenu -or $ItemCostRead) {
    $cases = @($PSBoundParameters.Keys | Where-Object { $_ -notin @('NoBuild', 'Server') })
    if ($cases.Count -ne 1) { throw 'Choose this SQL case on its own.' }
}
if ($CrossEpochClose -or $ProductionPadjClosedCorrection -or $MiscReceiptDraftClose -or $GoodsReceiptDraftClose -or $MiscIssueDraftClose -or $ProductionMiDraftClose -or $StockReturningCdnDraftClose -or $ShipmentRebuildClose) {
    $cases = @($PSBoundParameters.Keys | Where-Object { $_ -notin @('NoBuild', 'Server') })
    if ($cases.Count -ne 1) { throw 'Choose this SQL case on its own.' }
}
if ($StandardOperatorRevaluation -or $StandardFinalDepletion -or $FifoMultilineCustomerReturn -or $MultiLineGrAggregatePoQty -or $DeliveryOrderRollbackClose -or $DeliveryOrderForceClose -or $PoLineIdentity -or $PoReceiptReference -or $PoReceiptPostRace -or $PoReceiptCost -or $PoReceiptFx -or $PoInvoiceSourceIdentity -or $PoLegacyCreditCurrency -or $PoInvoiceCurrency -or $PoInvoiceFx -or $PoCdnFx -or $SalesCdnFx -or $SalesDirectInvoiceLock -or $SalesInvoiceFxPrecision -or $SalesInvoiceFx -or $PoInvoiceReference -or $ZeroVarianceStockCountClose) {
    $cases = @($PSBoundParameters.Keys | Where-Object { $_ -notin @('NoBuild', 'Server') })
    if ($cases.Count -ne 1) { throw 'Choose this SQL case on its own.' }
}
if ($WacValuationSnapshotWatermark -or $StandardValuationSnapshotWatermark -or $FifoValuationSnapshotWatermark -or $WacCostStateSnapshotWatermark -or $StandardCostStateSnapshotWatermark -or $FifoCostStateSnapshotWatermark -or $CostStateUnvaluedRefusal -or $InventoryMissingLedgerServices -or $InventoryMissingHistoryLockOrder -or $InventoryOrphanedPosting -or $ProductionMonthCutoff -or $ProductionWipValueClose -or $ProductionLocationInquiry -or $OpeningBalanceClose -or $RecloseOrder -or $MonthEndBoundary -or $ValuationCountBoundary) {
    $cases = @($PSBoundParameters.Keys | Where-Object { $_ -notin @('NoBuild', 'Server') })
    if ($cases.Count -ne 1) { throw 'Choose this SQL case on its own.' }
}
if ($LegacyFinancialNotePostClose -or $LegacyFinancialNoteRollbackClose -or $LegacyFinancialNoteLockSafety) {
    $cases = @($PSBoundParameters.Keys | Where-Object { $_ -notin @('NoBuild', 'Server') })
    if ($cases.Count -ne 1) { throw 'Choose this SQL case on its own.' }
}
if ($MultiLinePurchaseInvoicePostClose -or $MultiLinePurchaseInvoiceRollbackClose -or $ConfiguredMultiInvoicePostClose -or $ConfiguredMultiInvoiceRollbackClose -or $MultiLinePurchaseInvoiceLockSafety -or $WacActiveMultiInvoicePostClose -or $WacActiveMultiInvoiceRollbackClose -or $StandardActiveMultiInvoicePostClose -or $StandardActiveMultiInvoiceRollbackClose -or $FifoActiveMultiInvoicePostClose -or $FifoActiveMultiInvoiceRollbackClose -or $FifoMultiInvoiceReplayRefusal) {
    $cases = @($PSBoundParameters.Keys | Where-Object { $_ -notin @('NoBuild', 'Server') })
    if ($cases.Count -ne 1) { throw 'Choose this SQL case on its own.' }
}
if ($MultiLineLegacyCreditPostClose -or $MultiLineLegacyCreditRollbackClose -or $ConfiguredMultiLineCreditPostClose -or $ConfiguredMultiLineCreditRollbackClose -or $LegacyCreditMissingInvoiceLineRollbackClose -or $MultiLineLegacyCreditLockSafety -or $WacActiveMultiLineCreditPostClose -or $WacActiveMultiLineCreditRollbackClose -or $StandardActiveMultiLineCreditPostClose -or $StandardActiveMultiLineCreditRollbackClose -or $FifoActiveMultiLineCreditPostClose -or $FifoActiveMultiLineCreditRollbackClose -or $FifoPartialLegacyCreditConsumed) {
    $cases = @($PSBoundParameters.Keys | Where-Object { $_ -notin @('NoBuild', 'Server') })
    if ($cases.Count -ne 1) { throw 'Choose this SQL case on its own.' }
}
if ($ConfiguredLegacyCreditPostCloseRace -or $ConfiguredLegacyCreditRollbackCloseRace -or $LegacyInvoiceCreditLockSafety) {
    $cases = @($PSBoundParameters.Keys | Where-Object { $_ -notin @('NoBuild', 'Server') })
    if ($cases.Count -ne 1) { throw 'Choose this SQL case on its own.' }
}
if ($WacClosedPeriodPurchaseCredit -or $StandardClosedPeriodPurchaseCredit -or $FifoClosedPeriodPurchaseCredit -or $WacFinancialCreditLockOrder -or $LegacyClosedPeriodPurchaseInvoice -or $LegacyPurchaseInvoiceCloseRace -or $LegacyPurchaseInvoiceCloseRaceNoCoordinator -or $LegacyPurchaseInvoicePostCloseRace -or $LegacyPurchaseInvoicePostCloseRaceNoCoordinator -or $ActiveLedgerMissingPurchaseCosting -or $ActiveLedgerMissingFinancialCdnCosting -or $ActivePurchaseInvoiceLockOrder -or $LegacyInvoiceCreditPostCloseRace -or $LegacyInvoiceCreditRollbackCloseRace -or $WacActivePurchaseInvoiceClose -or $StandardActivePurchaseInvoiceClose -or $FifoActivePurchaseInvoiceClose -or $WacClosedPeriodSalesCredit -or $WacClosedPeriodSalesInvoice -or $WacClosedPeriodLinkedSalesInvoice -or $WacClosedPeriodOrderDeliveryInvoice -or $WacClosedPeriodDirectOrderInvoice -or $WacClosedPeriodMultiLineDeliveryInvoice) {
    $cases = @($PSBoundParameters.Keys | Where-Object { $_ -notin @('NoBuild', 'Server') })
    if ($cases.Count -ne 1) { throw 'Choose this SQL case on its own.' }
}
if ($StandardGrInvoiceVarianceReplay -or $FifoGrConsumedInvoiceReplay -or $FifoChronologicalStockReturningCdn -or $WacChronologicalStockReturningCdn -or $StandardChronologicalStockReturningCdn -or $ValuationReportFilters -or $WacQaPurchaseReturnClose -or $StandardQaPurchaseReturnClose -or $FifoQaPurchaseReturnClose -or $WacClosedPeriodCorrection -or $SalesEvidenceDirect -or $SalesEvidenceDelivery -or $PurchaseEstimate -or $PeriodCloseReport -or $LegacyPartialReclose -or $StockCardReplay -or $StandardStockCardReplay -or $FifoStockCardReplay) {
    $cases = @($PSBoundParameters.Keys | Where-Object { $_ -notin @('NoBuild', 'Server') })
    if ($cases.Count -ne 1) { throw 'Choose this SQL case on its own.' }
}
if ($ReceiptBeforeCountThenIssueReplay -or $GoodsReceiptBeforeCountThenIssueReplay -or $StockReturningCdnReplay -or $WacStockReturningCdnReplay -or $StandardStockReturningCdnReplay -or $FifoBackdatedInvoiceReplay -or $BackdatedSalesRootReplay -or $WacBackdatedSalesRootReplay -or $StandardBackdatedSalesRootReplay -or $WacBackdatedSalesReturnCdnReplay -or $StandardBackdatedSalesReturnCdnReplay -or $FifoBackdatedSalesReturnCdnReplay -or $WacBackdatedProductionIssueReplay -or $StandardBackdatedProductionIssueReplay -or $FifoBackdatedProductionIssueReplay -or $WacBackdatedProductionReturnReplay -or $StandardBackdatedProductionReturnReplay -or $FifoBackdatedProductionReturnReplay -or $SubconWacReplay -or $SubconStandardReplay -or $SubconFifoReplay -or $SubconFifoRace -or $SubconCount -or $SubconNeutralReceipt -or $SubconStandardNeutralReceipt -or $SubconFifoNeutralReceipt -or $SubconNeutralGoodsReceipt -or $SubconStandardNeutralGoodsReceipt -or $SubconFifoNeutralGoodsReceipt -or $SubconReturnWacReceipt -or $SubconReturnStandardReceipt -or $SubconReturnFifoReceipt -or $SubconReturnWacGoodsReceipt -or $SubconReturnStandardGoodsReceipt -or $SubconReturnFifoGoodsReceipt) {
    $cases = @($PSBoundParameters.Keys | Where-Object { $_ -notin @('NoBuild', 'Server') })
    if ($cases.Count -ne 1) { throw 'Choose this replay case on its own.' }
}
if ($ReversedSaleSameTime -or $BackdatedInvoiceSaleGoods -or $BackdatedInvoiceDeliveryGoods -or $InvoiceBeforeSaleGoods -or $InvoiceCanceledSaleCycle -or $BackdatedInvoiceCanceledSaleCycle -or $InvoiceRollbackCanceledSale -or $InvoicePostCanceledSale -or $InvoiceDuringCanceledSale -or $PurchaseCdnLaterIssuePost -or $PurchaseCdnLaterIssueRollback -or $PurchaseCdnIssueReplay -or $PurchaseCdnMultiIssueReplay -or $PurchaseCdnCanceledIssueReplay -or $PurchaseCdnSameDayReplay -or $PurchaseCdnLaterSameDayReplay -or $PurchaseCdnLaterDayReplay -or $PurchaseCdnConsumedGuard -or $CurrentDayCountReplay -or $IssueBeforeZeroCountReplay -or $IssueBeforeVarianceCountReplay -or $ReceiptBeforeVarianceCountReplay -or $CostChangingReceiptBeforeCountReplay -or $PartlyConsumedNoteReplay -or $PartlyConsumedNoteIssueRollback) {
    $cases = @($PSBoundParameters.Keys | Where-Object { $_ -notin @('NoBuild', 'Server') })
    if ($cases.Count -ne 1) { throw 'Choose this replay case on its own.' }
}
if ($BackdatedPurchaseCreditNotePost -or $BackdatedPurchaseCreditNoteRollback -or $PartialPurchaseVarianceLot -or $FullyConsumedPurchaseVariance -or $BackdatedConsumedInvoice -or $BackdatedInvoiceIssueReplay -or $BackdatedInvoiceIssueFirst -or $InvoiceBeforeIssue -or $BackdatedInvoiceTwoIssues -or $BackdatedInvoiceTenIssues -or $BackdatedInvoiceTenConcurrent -or $BackdatedInvoiceIssueBoundary -or $BackdatedInvoiceMixedReceipt -or $BackdatedInvoiceMixedReceiptFirst -or $BackdatedInvoiceMixedGoods -or $BackdatedInvoiceMixedGoodsFirst -or $BackdatedInvoiceSameOrder -or $BackdatedInvoiceSameOrderGoodsFirst -or $BackdatedInvoiceDirectSale -or $InvoiceBeforeDirectSale -or $BackdatedInvoiceSaleReturn -or $BackdatedInvoiceUnbilledDelivery -or $BackdatedInvoiceBilledDelivery -or $BackdatedInvoiceDeliveryReturn -or $BackdatedInvoiceDirectSaleIssue -or $BackdatedInvoiceDeliveryIssue -or $BackdatedInvoiceDirectSaleTwoIssues -or $BackdatedInvoiceSaleIssueBoundary -or $BackdatedInvoiceSaleIssueReceipt -or $BackdatedInvoiceDeliveryReceipt -or $InvoiceBeforeTwoIssues -or $BackdatedInvoiceDepleted) {
    $cases = @($PSBoundParameters.Keys | Where-Object { $_ -notin @('NoBuild', 'Server') })
    if ($cases.Count -ne 1) { throw 'Choose one purchase replay case on its own.' }
}
if ($SameItem -and $RepeatedAndOther) { throw 'Choose one receipt shape.' }
if ($TwoPiles -and ($SameItem -or $RepeatedAndOther)) { throw 'Two-pile tests use their own receipt shape.' }
if ($MixedLocations -and ($SameItem -or $RepeatedAndOther -or $TwoPiles -or $MoreLines)) { throw 'Mixed-location tests use their own receipt shape.' }
if ($BothItems -and (-not $MixedLocations -or $EditRace -or $InjectFailure)) { throw 'The both-item concurrency case requires only -MixedLocations.' }
if ($MoreLines -and -not $TwoPiles) { throw 'The multi-line case requires -TwoPiles.' }
if ($InjectFailure -and ($EditRace -or -not ($RepeatedAndOther -or $TwoPiles -or $MixedLocations))) { throw 'Choose a receipt shape for failure injection.' }
if ($NeutralLaterPurchaseInvoice -and @($SameItem, $RepeatedAndOther, $TwoPiles, $MoreLines, $MixedLocations, $BothItems, $EditRace, $InjectFailure, $SalesReturn, $SalesReturnRolledBack, $SalesReturnFailure, $ReversedSale, $ReversedSaleEdit, $ReversedSaleBusy, $ReversedSaleSingle, $ReversedSaleGoods, $ReversedSaleCorrection, $ReversedSaleCycle, $ReversedSaleLate, $ReversedSaleLaterReceipt, $ReversedSaleLaterReceipts, $ReversedSaleMixedReceipts, $ReversedSaleLaterIssue, $ReversedSaleReceiptFirstIssue, $ReversedSaleMultipleIssues, $ReversedSaleReceiptFirstMultipleIssues, $ReversedSaleMixedReceiptsAndIssues, $ReversedSaleReceiptFirstInterleaved).Where({ $_ }).Count -gt 0) { throw 'Choose the purchase invoice case on its own.' }
if ($FullyCapitalizedPurchaseVariance -and @($NeutralLaterPurchaseInvoice, $SameItem, $RepeatedAndOther, $TwoPiles, $MoreLines, $MixedLocations, $BothItems, $EditRace, $InjectFailure, $SalesReturn, $SalesReturnRolledBack, $SalesReturnFailure, $ReversedSale, $ReversedSaleEdit, $ReversedSaleBusy, $ReversedSaleSingle, $ReversedSaleGoods, $ReversedSaleCorrection, $ReversedSaleCycle, $ReversedSaleLate, $ReversedSaleLaterReceipt, $ReversedSaleLaterReceipts, $ReversedSaleMixedReceipts, $ReversedSaleLaterIssue, $ReversedSaleReceiptFirstIssue, $ReversedSaleMultipleIssues, $ReversedSaleReceiptFirstMultipleIssues, $ReversedSaleMixedReceiptsAndIssues, $ReversedSaleReceiptFirstInterleaved).Where({ $_ }).Count -gt 0) { throw 'Choose the purchase variance case on its own.' }
if ($PartialPurchaseVariance -and @($FullyCapitalizedPurchaseVariance, $NeutralLaterPurchaseInvoice, $SameItem, $RepeatedAndOther, $TwoPiles, $MoreLines, $MixedLocations, $BothItems, $EditRace, $InjectFailure, $SalesReturn, $SalesReturnRolledBack, $SalesReturnFailure, $ReversedSale, $ReversedSaleEdit, $ReversedSaleBusy, $ReversedSaleSingle, $ReversedSaleGoods, $ReversedSaleCorrection, $ReversedSaleCycle, $ReversedSaleLate, $ReversedSaleLaterReceipt, $ReversedSaleLaterReceipts, $ReversedSaleMixedReceipts, $ReversedSaleLaterIssue, $ReversedSaleReceiptFirstIssue, $ReversedSaleMultipleIssues, $ReversedSaleReceiptFirstMultipleIssues, $ReversedSaleMixedReceiptsAndIssues, $ReversedSaleReceiptFirstInterleaved).Where({ $_ }).Count -gt 0) { throw 'Choose the partial purchase variance case on its own.' }
if ($BackdatedPurchaseInvoice -and @($PartialPurchaseVariance, $FullyCapitalizedPurchaseVariance, $NeutralLaterPurchaseInvoice, $SameItem, $RepeatedAndOther, $TwoPiles, $MoreLines, $MixedLocations, $BothItems, $EditRace, $InjectFailure, $SalesReturn, $SalesReturnRolledBack, $SalesReturnFailure, $ReversedSale, $ReversedSaleEdit, $ReversedSaleBusy, $ReversedSaleSingle, $ReversedSaleGoods, $ReversedSaleCorrection, $ReversedSaleCycle, $ReversedSaleLate, $ReversedSaleLaterReceipt, $ReversedSaleLaterReceipts, $ReversedSaleMixedReceipts, $ReversedSaleLaterIssue, $ReversedSaleReceiptFirstIssue, $ReversedSaleMultipleIssues, $ReversedSaleReceiptFirstMultipleIssues, $ReversedSaleMixedReceiptsAndIssues, $ReversedSaleReceiptFirstInterleaved).Where({ $_ }).Count -gt 0) { throw 'Choose the backdated purchase invoice case on its own.' }
if (@($SalesReturn, $SalesReturnRolledBack, $SalesReturnFailure, $ReversedSale, $ReversedSaleEdit, $ReversedSaleBusy, $ReversedSaleSingle, $ReversedSaleGoods, $ReversedSaleCorrection, $ReversedSaleCycle, $ReversedSaleLate, $ReversedSaleLaterReceipt, $ReversedSaleLaterReceipts, $ReversedSaleMixedReceipts, $ReversedSaleLaterIssue, $ReversedSaleReceiptFirstIssue, $ReversedSaleMultipleIssues, $ReversedSaleReceiptFirstMultipleIssues, $ReversedSaleMixedReceiptsAndIssues, $ReversedSaleReceiptFirstInterleaved).Where({ $_ }).Count -gt 1) { throw 'Choose one Sales case.' }
if (($SalesReturn -or $SalesReturnRolledBack -or $SalesReturnFailure -or $ReversedSale -or $ReversedSaleEdit -or $ReversedSaleBusy -or $ReversedSaleSingle -or $ReversedSaleGoods -or $ReversedSaleCorrection -or $ReversedSaleCycle -or $ReversedSaleLate -or $ReversedSaleLaterReceipt -or $ReversedSaleLaterReceipts -or $ReversedSaleMixedReceipts -or $ReversedSaleLaterIssue -or $ReversedSaleReceiptFirstIssue -or $ReversedSaleMultipleIssues -or $ReversedSaleReceiptFirstMultipleIssues -or $ReversedSaleMixedReceiptsAndIssues -or $ReversedSaleReceiptFirstInterleaved) -and ($SameItem -or $RepeatedAndOther -or $TwoPiles -or $MoreLines -or $MixedLocations -or $BothItems -or $EditRace -or $InjectFailure)) { throw 'Choose the Sales case on its own.' }
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$scratch = 'Codex_ReplayNeutral_Test_' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
if ($scratch -cnotmatch '^Codex_ReplayNeutral_Test_[0-9a-f]{12}$') {
    throw 'Unexpected scratch database name.'
}

Push-Location -LiteralPath $repo
$created = $false
$scratchId = $null
$originalConnection = [Environment]::GetEnvironmentVariable('ERPWEB_MULTI_WAC_SQL_TEST_CONNECTION', 'Process')
$originalDefaultConnection = [Environment]::GetEnvironmentVariable('ConnectionStrings__DefaultConnection', 'Process')
$originalSqlServerConnection = [Environment]::GetEnvironmentVariable('ConnectionStrings__SqlServerTestConnection', 'Process')
$originalRequireSqlServer = [Environment]::GetEnvironmentVariable('ERPWEB_REQUIRE_SQLSERVER_TESTS', 'Process')
try {
    $existing = & sqlcmd -S $Server -d master -E -b -h -1 -W -Q "SET NOCOUNT ON; SELECT COALESCE(CONVERT(varchar(12), DB_ID(N'$scratch')), 'NULL')"
    if ($LASTEXITCODE -ne 0 -or ($existing | Out-String).Trim() -ne 'NULL') {
        throw 'Could not verify that the scratch database name is unused.'
    }
    & sqlcmd -S $Server -d master -E -b -Q "CREATE DATABASE [$scratch]"
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the scratch database.' }
    $created = $true
    $scratchId = (& sqlcmd -S $Server -d master -E -b -h -1 -W -Q "SET NOCOUNT ON; SELECT CONVERT(varchar(12), DB_ID(N'$scratch'))" | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $scratchId -notmatch '^\d+$') {
        throw 'Could not verify the new scratch database.'
    }

    [Environment]::SetEnvironmentVariable('ERPWEB_MULTI_WAC_SQL_TEST_CONNECTION',
        "Server=$Server;Database=$scratch;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=true", 'Process')
    if ($FifoGrConsumedInvoiceReplay -or $StandardGrInvoiceVarianceReplay -or $SubconWacReplay -or $SubconStandardReplay -or $SubconFifoReplay -or $SubconFifoRace -or $SubconCount -or $SubconNeutralReceipt -or $SubconStandardNeutralReceipt -or $SubconFifoNeutralReceipt -or $SubconNeutralGoodsReceipt -or $SubconStandardNeutralGoodsReceipt -or $SubconFifoNeutralGoodsReceipt -or $SubconReturnWacReceipt -or $SubconReturnStandardReceipt -or $SubconReturnFifoReceipt -or $SubconReturnWacGoodsReceipt -or $SubconReturnStandardGoodsReceipt -or $SubconReturnFifoGoodsReceipt) {
        [Environment]::SetEnvironmentVariable('ConnectionStrings__DefaultConnection',
            'Server=127.0.0.1,1;Database=Codex_Disabled_Test;Connect Timeout=1;TrustServerCertificate=True', 'Process')
        [Environment]::SetEnvironmentVariable('ConnectionStrings__SqlServerTestConnection',
            "Server=$Server;Database=$scratch;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=true", 'Process')
        [Environment]::SetEnvironmentVariable('ERPWEB_REQUIRE_SQLSERVER_TESTS', '1', 'Process')
    }
    if ($WacClosedPeriodPurchaseCredit -or $StandardClosedPeriodPurchaseCredit -or $FifoClosedPeriodPurchaseCredit -or $WacFinancialCreditLockOrder -or $LegacyClosedPeriodPurchaseInvoice -or $LegacyPurchaseInvoiceCloseRace -or $LegacyPurchaseInvoiceCloseRaceNoCoordinator -or $LegacyPurchaseInvoicePostCloseRace -or $LegacyPurchaseInvoicePostCloseRaceNoCoordinator -or $ActiveLedgerMissingPurchaseCosting -or $ActiveLedgerMissingFinancialCdnCosting -or $ActivePurchaseInvoiceLockOrder -or $LegacyInvoiceCreditPostCloseRace -or $LegacyInvoiceCreditRollbackCloseRace -or $WacActivePurchaseInvoiceClose -or $StandardActivePurchaseInvoiceClose -or $FifoActivePurchaseInvoiceClose -or $WacClosedPeriodSalesCredit -or $WacClosedPeriodSalesInvoice -or $WacClosedPeriodLinkedSalesInvoice -or $WacClosedPeriodOrderDeliveryInvoice -or $WacClosedPeriodDirectOrderInvoice -or $WacClosedPeriodMultiLineDeliveryInvoice -or
        $StockReturningCdnReplay -or $WacStockReturningCdnReplay -or $StandardStockReturningCdnReplay -or
        $FifoChronologicalStockReturningCdn -or $WacChronologicalStockReturningCdn -or $StandardChronologicalStockReturningCdn -or
        $WacBackdatedSalesReturnCdnReplay -or $StandardBackdatedSalesReturnCdnReplay -or $FifoBackdatedSalesReturnCdnReplay -or $ValuationReportFilters -or $WacQaPurchaseReturnClose -or $StandardQaPurchaseReturnClose -or $FifoQaPurchaseReturnClose -or $WacClosedPeriodCorrection -or $SalesEvidenceDirect -or $SalesEvidenceDelivery -or $PurchaseEstimate -or $PeriodCloseReport -or $LegacyPartialReclose -or $StockCardReplay -or $StandardStockCardReplay -or $FifoStockCardReplay -or $PartialPurchaseVariance) {
        [Environment]::SetEnvironmentVariable('ConnectionStrings__DefaultConnection',
            'Server=127.0.0.1,1;Database=Codex_Disabled_Test;Connect Timeout=1;TrustServerCertificate=True', 'Process')
        [Environment]::SetEnvironmentVariable('ConnectionStrings__SqlServerTestConnection',
            "Server=$Server;Database=$scratch;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=true", 'Process')
        [Environment]::SetEnvironmentVariable('ERPWEB_REQUIRE_SQLSERVER_TESTS', '1', 'Process')
    }
    if ($ConfiguredLegacyCreditPostCloseRace -or $ConfiguredLegacyCreditRollbackCloseRace -or $LegacyInvoiceCreditLockSafety -or $MultiLineLegacyCreditPostClose -or $MultiLineLegacyCreditRollbackClose -or $ConfiguredMultiLineCreditPostClose -or $ConfiguredMultiLineCreditRollbackClose -or $LegacyCreditMissingInvoiceLineRollbackClose -or $MultiLineLegacyCreditLockSafety -or $WacActiveMultiLineCreditPostClose -or $WacActiveMultiLineCreditRollbackClose -or $StandardActiveMultiLineCreditPostClose -or $StandardActiveMultiLineCreditRollbackClose -or $FifoActiveMultiLineCreditPostClose -or $FifoActiveMultiLineCreditRollbackClose -or $FifoPartialLegacyCreditConsumed -or $MultiLinePurchaseInvoicePostClose -or $MultiLinePurchaseInvoiceRollbackClose -or $ConfiguredMultiInvoicePostClose -or $ConfiguredMultiInvoiceRollbackClose -or $MultiLinePurchaseInvoiceLockSafety -or $WacActiveMultiInvoicePostClose -or $WacActiveMultiInvoiceRollbackClose -or $StandardActiveMultiInvoicePostClose -or $StandardActiveMultiInvoiceRollbackClose -or $FifoActiveMultiInvoicePostClose -or $FifoActiveMultiInvoiceRollbackClose -or $FifoMultiInvoiceReplayRefusal) {
        [Environment]::SetEnvironmentVariable('ConnectionStrings__DefaultConnection',
            'Server=127.0.0.1,1;Database=Codex_Disabled_Test;Connect Timeout=1;TrustServerCertificate=True', 'Process')
        [Environment]::SetEnvironmentVariable('ConnectionStrings__SqlServerTestConnection',
            "Server=$Server;Database=$scratch;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=true", 'Process')
        [Environment]::SetEnvironmentVariable('ERPWEB_REQUIRE_SQLSERVER_TESTS', '1', 'Process')
    }
    if ($LegacyFinancialNotePostClose -or $LegacyFinancialNoteRollbackClose -or $LegacyFinancialNoteLockSafety) {
        [Environment]::SetEnvironmentVariable('ConnectionStrings__DefaultConnection',
            'Server=127.0.0.1,1;Database=Codex_Disabled_Test;Connect Timeout=1;TrustServerCertificate=True', 'Process')
        [Environment]::SetEnvironmentVariable('ConnectionStrings__SqlServerTestConnection',
            "Server=$Server;Database=$scratch;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=true", 'Process')
        [Environment]::SetEnvironmentVariable('ERPWEB_REQUIRE_SQLSERVER_TESTS', '1', 'Process')
    }
    if ($WacValuationSnapshotWatermark -or $StandardValuationSnapshotWatermark -or $FifoValuationSnapshotWatermark -or $WacCostStateSnapshotWatermark -or $StandardCostStateSnapshotWatermark -or $FifoCostStateSnapshotWatermark -or $CostStateUnvaluedRefusal -or $InventoryMissingLedgerServices -or $InventoryMissingHistoryLockOrder -or $InventoryOrphanedPosting -or $ProductionMonthCutoff -or $ProductionWipValueClose -or $ProductionLocationInquiry -or $OpeningBalanceClose -or $RecloseOrder -or $MonthEndBoundary -or $ValuationCountBoundary) {
        [Environment]::SetEnvironmentVariable('ConnectionStrings__DefaultConnection',
            'Server=127.0.0.1,1;Database=Codex_Disabled_Test;Connect Timeout=1;TrustServerCertificate=True', 'Process')
        [Environment]::SetEnvironmentVariable('ConnectionStrings__SqlServerTestConnection',
            "Server=$Server;Database=$scratch;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=true", 'Process')
        [Environment]::SetEnvironmentVariable('ERPWEB_REQUIRE_SQLSERVER_TESTS', '1', 'Process')
    }
    if ($StandardOperatorRevaluation -or $StandardFinalDepletion -or $FifoMultilineCustomerReturn -or $MultiLineGrAggregatePoQty -or $DeliveryOrderRollbackClose -or $DeliveryOrderForceClose -or $PoLineIdentity -or $PoReceiptReference -or $PoReceiptPostRace -or $PoReceiptCost -or $PoReceiptFx -or $PoInvoiceSourceIdentity -or $PoLegacyCreditCurrency -or $PoInvoiceCurrency -or $PoInvoiceFx -or $PoCdnFx -or $SalesCdnFx -or $SalesDirectInvoiceLock -or $SalesInvoiceFxPrecision -or $SalesInvoiceFx -or $PoInvoiceReference -or $ZeroVarianceStockCountClose) {
        [Environment]::SetEnvironmentVariable('ConnectionStrings__DefaultConnection',
            'Server=127.0.0.1,1;Database=Codex_Disabled_Test;Connect Timeout=1;TrustServerCertificate=True', 'Process')
        [Environment]::SetEnvironmentVariable('ConnectionStrings__SqlServerTestConnection',
            "Server=$Server;Database=$scratch;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=true", 'Process')
        [Environment]::SetEnvironmentVariable('ERPWEB_REQUIRE_SQLSERVER_TESTS', '1', 'Process')
    }
    if ($CrossEpochClose -or $ProductionPadjClosedCorrection -or $MiscReceiptDraftClose -or $GoodsReceiptDraftClose -or $MiscIssueDraftClose -or $ProductionMiDraftClose -or $ItemCostRead) {
        [Environment]::SetEnvironmentVariable('ConnectionStrings__DefaultConnection',
            'Server=127.0.0.1,1;Database=Codex_Disabled_Test;Connect Timeout=1;TrustServerCertificate=True', 'Process')
        [Environment]::SetEnvironmentVariable('ConnectionStrings__SqlServerTestConnection',
            "Server=$Server;Database=$scratch;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=true", 'Process')
        [Environment]::SetEnvironmentVariable('ERPWEB_REQUIRE_SQLSERVER_TESTS', '1', 'Process')
    }
    $resultName = "multi-wac-sql-$scratch.trx"
    $resultDirectory = 'ErpWeb.Tests\TestResults\MultiWacScratch'
    $testName = if ($CostingMenuSetup) { 'SqlServer_costing_menu_setup_requires_permissions_and_is_atomic' }
        elseif ($ItemCostMenu) { 'SqlServer_item_cost_menu_setup_is_atomic' }
        elseif ($ItemCostRead) { 'SqlServer_item_cost_read_is_consistent' }
        elseif ($CrossEpochClose) { 'SqlServer_cross_epoch_valuation_and_competing_closes_refuse_atomically' }
        elseif ($MiscReceiptDraftClose) { 'SqlServer_misc_receipt_drafts_serialize_with_period_close' }
        elseif ($GoodsReceiptDraftClose) { 'SqlServer_goods_receipt_drafts_serialize_with_period_close' }
        elseif ($MiscIssueDraftClose) { 'SqlServer_misc_issue_drafts_serialize_with_period_close' }
        elseif ($ProductionMiDraftClose) { 'SqlServer_production_material_issue_drafts_serialize_with_period_close' }
        elseif ($StockReturningCdnDraftClose) { 'SqlServer_stock_returning_purchase_note_draft_serializes_with_period_close' }
        elseif ($ShipmentRebuildClose) { 'SqlServer_delivery_shipment_rebuild_serializes_with_period_close' }
        elseif ($ProductionPadjClosedCorrection) { 'SqlServer_closed_month_padj_correction_is_atomic_and_idempotent' }
        elseif ($ZeroVarianceStockCountClose) { 'SqlServer_zero_variance_stock_count_serializes_with_period_close' }
        elseif ($PoLegacyCreditCurrency) { 'SqlServer_legacy_purchase_credit_rechecks_invoice_currency_and_rolls_back_failure' }
        elseif ($PoInvoiceCurrency) { 'SqlServer_purchase_invoice_rechecks_and_locks_fallback_currency' }
        elseif ($PoInvoiceFx) { 'SqlServer_purchase_invoice_rechecks_and_locks_approved_exchange_rate' }
        elseif ($PoCdnFx) { 'SqlServer_purchase_cdn_rechecks_source_and_locks_approved_exchange_rate' }
        elseif ($SalesCdnFx) { 'SqlServer_sales_cdn_locks_exchange_rate_and_preserves_retry_and_rollback' }
        elseif ($SalesDirectInvoiceLock) { 'SqlServer_direct_stock_invoice_waits_for_branch_before_source_locks' }
        elseif ($SalesInvoiceFxPrecision) { 'SqlServer_sales_invoice_fractional_rate_local_amount_matches_stored_rate' }
        elseif ($SalesInvoiceFx) { 'SqlServer_sales_invoice_locks_approved_rate_and_reconciles_stock_and_sales' }
        elseif ($PoInvoiceReference) { 'SqlServer_purchase_invoice_drafts_serialize_with_po_edits_and_failure' }
        elseif ($PoInvoiceSourceIdentity) { 'SqlServer_purchase_invoice_rechecks_order_identity_and_rolls_back_failure' }
        elseif ($PoReceiptPostRace) { 'SqlServer_goods_receipt_edit_cannot_change_po_during_posting' }
        elseif ($PoReceiptCost) { 'SqlServer_goods_receipt_rechecks_po_cost_and_serializes_with_edits' }
        elseif ($PoReceiptFx) { 'SqlServer_goods_receipt_rechecks_and_locks_approved_exchange_rate' }
        elseif ($PoReceiptReference) { 'SqlServer_goods_receipt_drafts_serialize_with_po_identity_edits_and_failure' }
        elseif ($PoLineIdentity) { 'SqlServer_po_line_identity_survives_concurrent_receipt_and_failure' }
        elseif ($DeliveryOrderForceClose) { 'SqlServer_delivery_force_close_serializes_with_close_and_invoice' }
        elseif ($DeliveryOrderRollbackClose) { 'SqlServer_delivery_order_rollback_blocks_linked_invoice_and_serializes_with_close' }
        elseif ($MultiLineGrAggregatePoQty) { 'SqlServer_multiline_gr_same_po_line_enforces_aggregate_po_limits' }
        elseif ($FifoMultilineCustomerReturn) { 'SqlServer_fifo_multiline_customer_return_allocates_each_sale_split_once' }
        elseif ($StandardFinalDepletion) { 'SqlServer_standard_revision_requires_revaluation_before_final_issue' }
        elseif ($StandardOperatorRevaluation) { 'SqlServer_authorized_standard_revaluation_is_atomic_locked_and_idempotent' }
        elseif ($StandardStockCardReplay) { 'SqlServer_standard_stock_card_shows_replay_and_rollback_movements_with_operational_estimates' }
        elseif ($FifoStockCardReplay) { 'SqlServer_fifo_stock_card_shows_replay_and_rollback_movements_with_operational_estimates' }
        elseif ($StockCardReplay) { 'SqlServer_wac_stock_card_shows_replay_and_rollback_movements_with_operational_estimates' }
        elseif ($LegacyPartialReclose) { 'SqlServer_legacy_partial_reclose_snapshot_is_not_used_as_a_full_month' }
        elseif ($PeriodCloseReport) { 'SqlServer_month_end_report_totals_match_snapshot_and_serialize_reclose' }
        elseif ($WacValuationSnapshotWatermark) { 'SqlServer_wac_valuation_snapshot_includes_earlier_sequence_later_movement' }
        elseif ($StandardValuationSnapshotWatermark) { 'SqlServer_standard_valuation_snapshot_includes_earlier_sequence_later_movement' }
        elseif ($FifoValuationSnapshotWatermark) { 'SqlServer_fifo_valuation_snapshot_includes_earlier_sequence_later_movement' }
        elseif ($WacCostStateSnapshotWatermark) { 'SqlServer_wac_cost_state_snapshot_watermark_rebuild' }
        elseif ($StandardCostStateSnapshotWatermark) { 'SqlServer_standard_cost_state_snapshot_watermark_rebuild' }
        elseif ($FifoCostStateSnapshotWatermark) { 'SqlServer_fifo_cost_state_snapshot_watermark_rebuild' }
        elseif ($CostStateUnvaluedRefusal) { 'SqlServer_cost_state_rebuild_refuses_unvalued_after_preview' }
        elseif ($InventoryMissingLedgerServices) { 'SqlServer_inventory_missing_ledger_services_refuse_post_and_rollback_atomically' }
        elseif ($InventoryMissingHistoryLockOrder) { 'SqlServer_missing_inventory_history_waits_for_branch_before_epoch_lock' }
        elseif ($InventoryOrphanedPosting) { 'SqlServer_inventory_receipt_refuses_concurrent_unreversed_reposts' }
        elseif ($ProductionMonthCutoff) { 'SqlServer_production_month_close_uses_period_end_wip_after_later_return' }
        elseif ($ProductionWipValueClose) { 'SqlServer_production_month_close_refuses_mismatched_verified_wip_value_atomically' }
        elseif ($ProductionLocationInquiry) { 'SqlServer_production_location_inquiry_tracks_output_post_rollback_and_repost' }
        elseif ($OpeningBalanceClose) { 'SqlServer_opening_balance_close_is_serialized_and_save_failure_is_atomic' }
        elseif ($RecloseOrder) { 'SqlServer_reclose_order_serializes_and_save_failure_is_atomic' }
        elseif ($MonthEndBoundary) { 'SqlServer_partial_close_keeps_receipt_open_and_full_close_is_atomic' }
        elseif ($ValuationCountBoundary) { 'SqlServer_stock_valuation_includes_selected_day_stock_count' }
        elseif ($PurchaseEstimate) { 'SqlServer_purchase_cost_estimate_respects_pack_and_currency' }
        elseif ($SalesEvidenceDirect) { 'SqlServer_direct_sales_cost_evidence_mismatch_is_unresolved' }
        elseif ($SalesEvidenceDelivery) { 'SqlServer_split_delivery_cost_evidence_mismatch_is_unresolved' }
        elseif ($WacClosedPeriodCorrection) { 'SqlServer_closed_period_inventory_correction_preserves_closed_snapshot' }
        elseif ($WacClosedPeriodPurchaseCredit) { 'SqlServer_wac_closed_month_purchase_credit_preserves_original_snapshot_through_rollback' }
        elseif ($StandardClosedPeriodPurchaseCredit) { 'SqlServer_standard_closed_month_purchase_credit_preserves_original_snapshot_through_rollback' }
        elseif ($FifoClosedPeriodPurchaseCredit) { 'SqlServer_fifo_closed_month_purchase_credit_preserves_original_snapshot_through_rollback' }
        elseif ($WacFinancialCreditLockOrder) { 'SqlServer_financial_purchase_credit_does_not_hold_documents_while_waiting_for_branch' }
        elseif ($LegacyFinancialNotePostClose) { 'SqlServer_financial_purchase_note_post_waits_for_period_close' }
        elseif ($LegacyFinancialNoteLockSafety) { 'SqlServer_financial_purchase_note_busy_sources_and_failure_are_atomic' }
        elseif ($LegacyFinancialNoteRollbackClose) { 'SqlServer_financial_purchase_note_rollback_waits_for_period_close' }
        elseif ($LegacyClosedPeriodPurchaseInvoice) { 'SqlServer_closed_period_legacy_purchase_invoice_and_credit_refuse_rollback' }
        elseif ($LegacyPurchaseInvoiceCloseRace) { 'SqlServer_legacy_purchase_invoice_rollback_waits_for_period_close' }
        elseif ($LegacyPurchaseInvoiceCloseRaceNoCoordinator) { 'SqlServer_legacy_purchase_invoice_without_coordinator_waits_for_period_close' }
        elseif ($LegacyPurchaseInvoicePostCloseRace) { 'SqlServer_legacy_purchase_invoice_post_waits_for_period_close' }
        elseif ($LegacyPurchaseInvoicePostCloseRaceNoCoordinator) { 'SqlServer_legacy_purchase_invoice_post_without_coordinator_waits_for_period_close' }
        elseif ($ActiveLedgerMissingPurchaseCosting) { 'SqlServer_active_ledger_missing_purchase_costing_refuses_atomically' }
        elseif ($ActiveLedgerMissingFinancialCdnCosting) { 'SqlServer_active_ledger_missing_financial_cdn_costing_refuses_atomically' }
        elseif ($ActivePurchaseInvoiceLockOrder) { 'SqlServer_active_purchase_invoice_does_not_hold_sources_while_waiting_for_branch' }
        elseif ($LegacyInvoiceCreditPostCloseRace) { 'SqlServer_legacy_invoice_credit_post_waits_for_close' }
        elseif ($LegacyInvoiceCreditRollbackCloseRace) { 'SqlServer_legacy_invoice_credit_rollback_waits_for_close' }
        elseif ($ConfiguredLegacyCreditPostCloseRace) { 'SqlServer_configured_legacy_credit_post_waits_for_close' }
        elseif ($ConfiguredLegacyCreditRollbackCloseRace) { 'SqlServer_configured_legacy_credit_rollback_waits_for_close' }
        elseif ($LegacyInvoiceCreditLockSafety) { 'SqlServer_legacy_invoice_credit_lock_safety_and_atomicity' }
        elseif ($MultiLineLegacyCreditPostClose) { 'SqlServer_multi_line_legacy_credit_post_waits_for_close' }
        elseif ($MultiLinePurchaseInvoicePostClose) { 'SqlServer_multi_line_purchase_invoice_post_waits_for_close' }
        elseif ($MultiLinePurchaseInvoiceRollbackClose) { 'SqlServer_multi_line_purchase_invoice_rollback_waits_for_close' }
        elseif ($ConfiguredMultiInvoicePostClose) { 'SqlServer_configured_multi_line_purchase_invoice_post_waits_for_close' }
        elseif ($ConfiguredMultiInvoiceRollbackClose) { 'SqlServer_configured_multi_line_purchase_invoice_rollback_waits_for_close' }
        elseif ($MultiLinePurchaseInvoiceLockSafety) { 'SqlServer_multi_line_purchase_invoice_lock_safety_and_atomicity' }
        elseif ($WacActiveMultiInvoicePostClose) { 'SqlServer_active_wac_multi_line_purchase_invoice_post_waits_for_close' }
        elseif ($WacActiveMultiInvoiceRollbackClose) { 'SqlServer_active_wac_multi_line_purchase_invoice_rollback_waits_for_close' }
        elseif ($StandardActiveMultiInvoicePostClose) { 'SqlServer_active_standard_multi_line_purchase_invoice_post_waits_for_close' }
        elseif ($StandardActiveMultiInvoiceRollbackClose) { 'SqlServer_active_standard_multi_line_purchase_invoice_rollback_waits_for_close' }
        elseif ($FifoActiveMultiInvoicePostClose) { 'SqlServer_active_fifo_multi_line_purchase_invoice_post_waits_for_close' }
        elseif ($FifoActiveMultiInvoiceRollbackClose) { 'SqlServer_active_fifo_multi_line_purchase_invoice_rollback_waits_for_close' }
        elseif ($FifoMultiInvoiceReplayRefusal) { 'SqlServer_fifo_backdated_multi_line_purchase_invoice_with_later_issue_remains_blocked' }
        elseif ($MultiLineLegacyCreditRollbackClose) { 'SqlServer_multi_line_legacy_credit_rollback_waits_for_close' }
        elseif ($ConfiguredMultiLineCreditPostClose) { 'SqlServer_configured_multi_line_credit_post_waits_for_close' }
        elseif ($ConfiguredMultiLineCreditRollbackClose) { 'SqlServer_configured_multi_line_credit_rollback_waits_for_close' }
        elseif ($LegacyCreditMissingInvoiceLineRollbackClose) { 'SqlServer_legacy_credit_without_invoice_line_rollback_waits_for_close' }
        elseif ($MultiLineLegacyCreditLockSafety) { 'SqlServer_multi_line_legacy_credit_lock_safety_and_atomicity' }
        elseif ($WacActiveMultiLineCreditPostClose) { 'SqlServer_active_wac_multi_line_legacy_credit_post_waits_for_close' }
        elseif ($WacActiveMultiLineCreditRollbackClose) { 'SqlServer_active_wac_multi_line_legacy_credit_rollback_waits_for_close' }
        elseif ($StandardActiveMultiLineCreditPostClose) { 'SqlServer_active_standard_multi_line_legacy_credit_post_waits_for_close' }
        elseif ($StandardActiveMultiLineCreditRollbackClose) { 'SqlServer_active_standard_multi_line_legacy_credit_rollback_waits_for_close' }
        elseif ($FifoActiveMultiLineCreditPostClose) { 'SqlServer_active_fifo_multi_line_legacy_credit_post_waits_for_close' }
        elseif ($FifoActiveMultiLineCreditRollbackClose) { 'SqlServer_active_fifo_multi_line_legacy_credit_rollback_waits_for_close' }
        elseif ($FifoPartialLegacyCreditConsumed) { 'SqlServer_fifo_partial_legacy_credit_reconciles_partly_consumed_receipt' }
        elseif ($WacActivePurchaseInvoiceClose) { 'SqlServer_wac_purchase_invoice_close_reopen_repost_reconciles' }
        elseif ($StandardActivePurchaseInvoiceClose) { 'SqlServer_standard_purchase_invoice_close_reopen_repost_reconciles' }
        elseif ($FifoActivePurchaseInvoiceClose) { 'SqlServer_fifo_purchase_invoice_close_reopen_repost_reconciles' }
        elseif ($WacClosedPeriodSalesCredit) { 'SqlServer_closed_month_sales_financial_credit_reconciles_through_rollback' }
        elseif ($WacClosedPeriodSalesInvoice) { 'SqlServer_standalone_service_invoice_serializes_with_period_close' }
        elseif ($WacClosedPeriodLinkedSalesInvoice) { 'SqlServer_delivery_linked_invoice_serializes_with_period_close' }
        elseif ($WacClosedPeriodOrderDeliveryInvoice) { 'SqlServer_order_delivery_linked_invoice_serializes_with_period_close' }
        elseif ($WacClosedPeriodDirectOrderInvoice) { 'SqlServer_direct_order_non_stock_invoice_serializes_with_period_close' }
        elseif ($WacClosedPeriodMultiLineDeliveryInvoice) { 'SqlServer_multi_line_delivery_linked_invoice_serializes_with_period_close' }
        elseif ($WacQaPurchaseReturnClose) { 'SqlServer_qa_hold_purchase_return_close_reopen_and_rollback' }
        elseif ($StandardQaPurchaseReturnClose) { 'SqlServer_standard_qa_hold_purchase_return_close_reopen_and_rollback' }
        elseif ($FifoQaPurchaseReturnClose) { 'SqlServer_fifo_qa_hold_purchase_return_close_reopen_and_rollback' }
        elseif ($ValuationReportFilters) { 'SqlServer_stock_valuation_filters_reconcile_branch_allocation_after_replay_close_and_rollback' }
        elseif ($FifoGrConsumedInvoiceReplay) { 'SqlServer_fifo_gr_remaps_fully_consumed_pi_variance_atomically' }
        elseif ($StandardGrInvoiceVarianceReplay) { 'SqlServer_standard_gr_remaps_posted_pi_variance_atomically' }
        elseif ($SubconWacReplay) { 'Backdated_wac_custody_transfer_replay_is_atomic_and_serializes_duplicates' }
        elseif ($SubconStandardReplay) { 'Backdated_standard_custody_transfer_replay_is_atomic_and_serializes_duplicates' }
        elseif ($SubconFifoReplay) { 'Backdated_fifo_custody_transfer_replay_is_atomic_and_serializes_duplicates' }
        elseif ($SubconFifoRace) { 'Fifo_backdated_new_destination_receive_back_races_another_issue_without_lost_stock' }
        elseif ($SubconCount) { 'Subcon_custody_replay_handles_independent_count_with_destination_issue' }
        elseif ($SubconNeutralReceipt) { 'Wac_receipt_before_neutral_subcon_dispatch_is_atomic_and_serializes_duplicates' }
        elseif ($SubconStandardNeutralReceipt) { 'Standard_receipt_before_neutral_subcon_dispatch_is_atomic_and_serializes_duplicates' }
        elseif ($SubconFifoNeutralReceipt) { 'Fifo_receipt_before_neutral_subcon_dispatch_is_atomic_and_serializes_duplicates' }
        elseif ($SubconNeutralGoodsReceipt) { 'Wac_goods_receipt_before_neutral_subcon_dispatch_is_atomic_and_serializes_duplicates' }
        elseif ($SubconStandardNeutralGoodsReceipt) { 'Standard_goods_receipt_before_neutral_subcon_dispatch_is_atomic_and_serializes_duplicates' }
        elseif ($SubconFifoNeutralGoodsReceipt) { 'Fifo_goods_receipt_before_neutral_subcon_dispatch_is_atomic_and_serializes_duplicates' }
        elseif ($SubconReturnWacReceipt) { 'Wac_receipt_before_neutral_subcon_receive_back_is_atomic_and_serializes_duplicates' }
        elseif ($SubconReturnStandardReceipt) { 'Standard_receipt_before_neutral_subcon_receive_back_is_atomic_and_serializes_duplicates' }
        elseif ($SubconReturnFifoReceipt) { 'Fifo_receipt_before_neutral_subcon_receive_back_is_atomic_and_serializes_duplicates' }
        elseif ($SubconReturnWacGoodsReceipt) { 'Wac_goods_receipt_before_neutral_subcon_receive_back_is_atomic_and_serializes_duplicates' }
        elseif ($SubconReturnStandardGoodsReceipt) { 'Standard_goods_receipt_before_neutral_subcon_receive_back_is_atomic_and_serializes_duplicates' }
        elseif ($SubconReturnFifoGoodsReceipt) { 'Fifo_goods_receipt_before_neutral_subcon_receive_back_is_atomic_and_serializes_duplicates' }
        elseif ($BackdatedInvoiceDepleted) { 'SqlServer_backdated_invoice_reprices_depleted_later_issue' }
        elseif ($CurrentDayCountReplay) { 'SqlServer_current_day_zero_count_anchors_once_and_rolls_back_atomically' }
        elseif ($IssueBeforeZeroCountReplay) { 'SqlServer_issue_before_zero_count_posts_and_rolls_back_atomically' }
        elseif ($IssueBeforeVarianceCountReplay) { 'SqlServer_issue_before_variance_count_posts_and_rolls_back_atomically' }
        elseif ($ReceiptBeforeVarianceCountReplay) { 'SqlServer_receipt_before_variance_count_posts_and_rolls_back_atomically' }
        elseif ($CostChangingReceiptBeforeCountReplay) { 'SqlServer_cost_changing_receipt_before_count_posts_and_rolls_back_atomically' }
        elseif ($ReceiptBeforeCountThenIssueReplay) { 'SqlServer_receipt_before_count_reprices_later_issue_atomically' }
        elseif ($GoodsReceiptBeforeCountThenIssueReplay) { 'SqlServer_goods_receipt_before_count_reprices_later_issue_and_po_atomically' }
        elseif ($StandardGoodsReceiptBeforeCountThenIssueReplay) { 'SqlServer_standard_goods_receipt_before_count_replays_later_issue_and_po_atomically' }
        elseif ($FifoGoodsReceiptBeforeCountThenIssueReplay) { 'SqlServer_fifo_goods_receipt_before_count_reprices_later_issue_and_po_atomically' }
        elseif ($FifoIssueBeforeCountThenIssueReplay) { 'SqlServer_fifo_issue_before_count_reprices_later_issue_atomically' }
        elseif ($StockReturningCdnReplay) { 'SqlServer_stock_returning_purchase_credit_note_replays_later_issue_atomically' }
        elseif ($WacStockReturningCdnReplay) { 'SqlServer_wac_stock_returning_purchase_credit_note_replays_later_issue_atomically' }
        elseif ($StandardStockReturningCdnReplay) { 'SqlServer_standard_stock_returning_purchase_credit_note_replays_later_issue_atomically' }
        elseif ($FifoChronologicalStockReturningCdn) { 'SqlServer_fifo_chronological_purchase_credit_stock_return_updates_po_atomically' }
        elseif ($WacChronologicalStockReturningCdn) { 'SqlServer_wac_chronological_purchase_credit_stock_return_updates_po_atomically' }
        elseif ($StandardChronologicalStockReturningCdn) { 'SqlServer_standard_chronological_purchase_credit_stock_return_updates_po_atomically' }
        elseif ($FifoBackdatedInvoiceReplay) { 'SqlServer_fifo_backdated_purchase_invoice_replays_later_issue_atomically' }
        elseif ($BackdatedSalesRootReplay) { 'SqlServer_backdated_sales_do_and_invoice_replay_later_issue_atomically' }
        elseif ($WacBackdatedSalesRootReplay) { 'SqlServer_wac_backdated_sales_do_and_invoice_replay_later_issue_atomically' }
        elseif ($StandardBackdatedSalesRootReplay) { 'SqlServer_standard_backdated_sales_do_and_invoice_replay_later_issue_atomically' }
        elseif ($WacBackdatedSalesReturnCdnReplay) { 'SqlServer_wac_backdated_sales_return_cdn_replays_later_issue_atomically' }
        elseif ($StandardBackdatedSalesReturnCdnReplay) { 'SqlServer_standard_backdated_sales_return_cdn_replays_later_issue_atomically' }
        elseif ($FifoBackdatedSalesReturnCdnReplay) { 'SqlServer_fifo_backdated_sales_return_cdn_replays_later_issue_atomically' }
        elseif ($WacBackdatedProductionIssueReplay) { 'SqlServer_wac_backdated_production_material_issue_replays_later_issue_atomically' }
        elseif ($StandardBackdatedProductionIssueReplay) { 'SqlServer_standard_backdated_production_material_issue_replays_later_issue_atomically' }
        elseif ($FifoBackdatedProductionIssueReplay) { 'SqlServer_fifo_backdated_production_material_issue_replays_later_issue_atomically' }
        elseif ($WacBackdatedProductionReturnReplay) { 'SqlServer_wac_backdated_production_stock_return_replays_later_issue_atomically' }
        elseif ($StandardBackdatedProductionReturnReplay) { 'SqlServer_standard_backdated_production_stock_return_replays_later_issue_atomically' }
        elseif ($FifoBackdatedProductionReturnReplay) { 'SqlServer_fifo_backdated_production_stock_return_replays_later_issue_atomically' }
        elseif ($PartlyConsumedNoteReplay) { 'SqlServer_partly_consumed_purchase_note_replays_later_issue' }
        elseif ($PartlyConsumedNoteIssueRollback) { 'SqlServer_issue_rollback_reprices_partly_consumed_purchase_note' }
        elseif ($PurchaseCdnConsumedGuard) { 'SqlServer_issue_rollback_rejects_fully_consumed_later_note' }
        elseif ($PurchaseCdnLaterDayReplay) { 'SqlServer_issue_rollback_replays_credit_note_on_later_open_period_day' }
        elseif ($PurchaseCdnLaterSameDayReplay) { 'SqlServer_issue_rollback_replays_later_same_day_credit_note' }
        elseif ($PurchaseCdnSameDayReplay) { 'SqlServer_purchase_cdn_and_issue_rollback_share_business_date' }
        elseif ($PurchaseCdnCanceledIssueReplay) { 'SqlServer_purchase_cdn_and_issues_replay_after_a_canceled_issue' }
        elseif ($PurchaseCdnMultiIssueReplay) { 'SqlServer_purchase_cdn_replays_multiple_later_issues_and_repeats_rollback' }
        elseif ($PurchaseCdnIssueReplay) { 'SqlServer_purchase_cdn_replays_later_issue_and_repeats_rollback' }
        elseif ($PurchaseCdnLaterIssuePost) { 'SqlServer_purchase_cdn_post_rejects_unreplayed_later_issue' }
        elseif ($PurchaseCdnLaterIssueRollback) { 'SqlServer_purchase_cdn_rollback_rejects_unreplayed_later_issue' }
        elseif ($BackdatedInvoiceCanceledSaleCycle) { 'SqlServer_backdated_purchase_invoice_after_canceled_sale_posts_and_rolls_back_atomically' }
        elseif ($InvoiceCanceledSaleCycle) { 'SqlServer_purchase_invoice_before_canceled_sale_rolls_back_and_reposts_atomically' }
        elseif ($InvoiceDuringCanceledSale) { 'SqlServer_purchase_invoice_during_canceled_sale_is_blocked_atomically' }
        elseif ($InvoiceRollbackCanceledSale) { 'SqlServer_purchase_invoice_rollback_after_sale_cancellation_is_blocked_atomically' }
        elseif ($InvoicePostCanceledSale) { 'SqlServer_backdated_purchase_invoice_after_sale_cancellation_is_blocked_atomically' }
        elseif ($InvoiceBeforeSaleGoods) { 'SqlServer_purchase_invoice_before_sale_and_goods_receipt_rolls_back_atomically' }
        elseif ($BackdatedInvoiceSaleGoods) { 'SqlServer_backdated_purchase_invoice_reprices_sale_and_goods_receipt_atomically' }
        elseif ($BackdatedInvoiceDeliveryGoods) { 'SqlServer_backdated_purchase_invoice_reprices_delivery_and_goods_receipt_atomically' }
        elseif ($BackdatedInvoiceSaleIssueReceipt) { 'SqlServer_backdated_purchase_invoice_reprices_sale_issue_and_receipt_atomically' }
        elseif ($BackdatedInvoiceDeliveryReceipt) { 'SqlServer_backdated_purchase_invoice_reprices_delivery_and_receipt_atomically' }
        elseif ($BackdatedInvoiceSaleIssueBoundary) { 'SqlServer_backdated_purchase_invoice_replays_sale_and_ninety_nine_issues_at_boundary' }
        elseif ($BackdatedInvoiceDirectSaleTwoIssues) { 'SqlServer_backdated_purchase_invoice_reprices_sale_and_two_issues_atomically' }
        elseif ($BackdatedInvoiceDeliveryIssue) { 'SqlServer_backdated_purchase_invoice_reprices_billed_delivery_and_issue_atomically' }
        elseif ($BackdatedInvoiceDirectSaleIssue) { 'SqlServer_backdated_purchase_invoice_reprices_direct_sale_and_issue_atomically' }
        elseif ($BackdatedInvoiceDeliveryReturn) { 'SqlServer_sales_return_after_backdated_purchase_invoice_uses_corrected_delivery_cost' }
        elseif ($BackdatedInvoiceBilledDelivery) { 'SqlServer_backdated_purchase_invoice_reprices_billed_delivery_atomically' }
        elseif ($BackdatedInvoiceUnbilledDelivery) { 'SqlServer_backdated_purchase_invoice_reprices_unbilled_delivery_atomically' }
        elseif ($BackdatedInvoiceSaleReturn) { 'SqlServer_sales_return_after_backdated_purchase_invoice_uses_corrected_cost' }
        elseif ($InvoiceBeforeDirectSale) { 'SqlServer_purchase_invoice_before_direct_sale_rolls_back_atomically' }
        elseif ($BackdatedInvoiceDirectSale) { 'SqlServer_backdated_purchase_invoice_reprices_direct_sale_atomically' }
        elseif ($BackdatedInvoiceSameOrderGoodsFirst) { 'SqlServer_same_order_goods_receipt_rolls_back_before_invoice_atomically' }
        elseif ($BackdatedInvoiceSameOrder) { 'SqlServer_backdated_invoice_reprices_later_goods_on_same_order_atomically' }
        elseif ($BackdatedInvoiceMixedGoodsFirst) { 'SqlServer_backdated_invoice_rolls_back_after_later_goods_receipt' }
        elseif ($BackdatedInvoiceMixedGoods) { 'SqlServer_backdated_invoice_reprices_issues_around_later_goods_receipt_atomically' }
        elseif ($BackdatedInvoiceMixedReceiptFirst) { 'SqlServer_backdated_invoice_rolls_back_after_later_receipt' }
        elseif ($BackdatedInvoiceMixedReceipt) { 'SqlServer_backdated_invoice_reprices_issues_around_later_receipt_atomically' }
        elseif ($BackdatedInvoiceTenConcurrent) { 'SqlServer_concurrent_backdated_invoice_with_ten_issues_posts_once' }
        elseif ($BackdatedInvoiceIssueBoundary) { 'SqlServer_backdated_invoice_replays_one_hundred_issues_and_rejects_more' }
        elseif ($BackdatedInvoiceTenIssues) { 'SqlServer_backdated_invoice_reprices_ten_issues_atomically' }
        elseif ($InvoiceBeforeTwoIssues) { 'SqlServer_invoice_before_two_issues_reprices_rollback_atomically' }
        elseif ($BackdatedInvoiceTwoIssues) { 'SqlServer_backdated_invoice_reprices_two_later_issues_atomically' }
        elseif ($InvoiceBeforeIssue) { 'SqlServer_invoice_posted_before_later_issue_reprices_issue_on_rollback' }
        elseif ($BackdatedInvoiceIssueFirst) { 'SqlServer_backdated_invoice_rolls_back_after_later_issue' }
        elseif ($BackdatedInvoiceIssueReplay) { 'SqlServer_backdated_invoice_reprices_later_issue_and_rolls_back' }
        elseif ($BackdatedConsumedInvoice) { 'SqlServer_backdated_consumed_invoice_posts_and_rolls_back_with_later_issue' }
        elseif ($FullyConsumedPurchaseVariance) { 'SqlServer_receipt_replays_fully_consumed_purchase_variance' }
        elseif ($PartialPurchaseVarianceLot) { 'SqlServer_lot_receipt_replays_changed_purchase_variance_split' }
        elseif ($BackdatedPurchaseCreditNotePost) { 'SqlServer_backdated_purchase_credit_note_post_rejects_later_issue_atomically' }
        elseif ($BackdatedPurchaseCreditNoteRollback) { 'SqlServer_backdated_purchase_credit_note_rollback_rejects_later_issue_atomically' }
        elseif ($BackdatedPurchaseInvoice) { 'SqlServer_backdated_purchase_invoice_variance_rejects_later_active_issue' }
        elseif ($PartialPurchaseVariance) { 'SqlServer_misc_receipt_replays_changed_purchase_variance_split_atomically' }
        elseif ($FullyCapitalizedPurchaseVariance) { 'SqlServer_misc_receipt_before_purchase_variance_is_atomic_and_avoids_busy_po' }
        elseif ($NeutralLaterPurchaseInvoice) { 'SqlServer_misc_receipt_before_neutral_purchase_invoice_is_atomic_and_avoids_busy_po' }
        elseif ($ReversedSaleReceiptFirstInterleaved) { 'SqlServer_receipt_first_rollback_reprices_issues_around_later_receipt_atomically' }
        elseif ($ReversedSaleMixedReceiptsAndIssues) { 'SqlServer_late_receipt_reprices_canceled_sale_and_mixed_receipts_and_issues_atomically' }
        elseif ($ReversedSaleReceiptFirstMultipleIssues) { 'SqlServer_receipt_first_rollback_reprices_canceled_sale_and_multiple_later_issues_atomically' }
        elseif ($ReversedSaleMultipleIssues) { 'SqlServer_late_receipt_reprices_canceled_sale_and_multiple_later_issues_atomically' }
        elseif ($ReversedSaleReceiptFirstIssue) { 'SqlServer_receipt_first_rollback_reprices_canceled_sale_and_later_issue_atomically' }
        elseif ($ReversedSaleLaterIssue) { 'SqlServer_late_receipt_reprices_canceled_sale_and_later_issue_atomically' }
        elseif ($ReversedSaleMixedReceipts) { 'SqlServer_late_receipt_before_mixed_later_receipts_repeats_atomically' }
        elseif ($ReversedSaleLaterReceipts) { 'SqlServer_late_receipt_before_multiple_later_receipts_repeats_atomically' }
        elseif ($ReversedSaleLaterReceipt) { 'SqlServer_late_receipt_before_later_receipt_repeats_atomically' }
        elseif ($ReversedSaleLate) { 'SqlServer_late_receipt_reprices_canceled_sale_and_repeats_atomically' }
        elseif ($ReversedSaleSameTime) { 'SqlServer_same_time_receipt_and_reversed_sale_remain_blocked_atomically' }
        elseif ($ReversedSaleCycle) { 'SqlServer_receipt_repost_reverses_sale_correction_once_and_is_atomic' }
        elseif ($ReversedSaleCorrection) { 'SqlServer_receipt_rollback_reprices_reversed_sale_once_and_is_atomic' }
        elseif ($ReversedSaleGoods) { 'SqlServer_goods_receipt_with_neutral_reversed_sale_posts_and_rolls_back' }
        elseif ($ReversedSaleSingle) { 'SqlServer_singleline_receipt_with_reversed_sale_waits_safely' }
        elseif ($ReversedSaleBusy) { 'SqlServer_backdated_reversed_sale_does_not_wait_for_invoice_lock' }
        elseif ($ReversedSaleEdit) { 'SqlServer_backdated_reversed_sale_rejects_changed_invoice' }
        elseif ($ReversedSale) { 'SqlServer_backdated_receipt_with_reversed_sale_and_later_issue' }
        elseif ($SalesReturnFailure) { 'SqlServer_backdated_receipt_sales_return_is_atomic_on_failure' }
        elseif ($SalesReturnRolledBack) { 'SqlServer_backdated_receipt_after_rolled_back_return' }
        elseif ($SalesReturn) { 'SqlServer_backdated_receipt_reprices_two_sales_and_one_return' }
        elseif ($BothItems) { 'Concurrent_both_item_locations_receipt_posts_and_rolls_back_once' }
        elseif ($MixedLocations -and $InjectFailure) { 'Mixed_item_location_receipt_rolls_back_database_failures_atomically' }
        elseif ($MixedLocations -and $EditRace) { 'Mixed_item_location_receipt_rejects_draft_edit_after_planning' }
        elseif ($MixedLocations) { 'Concurrent_mixed_item_location_receipt_posts_and_rolls_back_once' }
        elseif ($MoreLines -and $InjectFailure) { 'Multi_line_multi_pile_receipt_rolls_back_database_failures_atomically' }
        elseif ($MoreLines -and $EditRace) { 'Multi_line_multi_pile_receipt_rejects_draft_edit_after_planning' }
        elseif ($MoreLines) { 'Concurrent_multi_line_multi_pile_receipt_posts_and_rolls_back_once' }
        elseif ($TwoPiles -and $InjectFailure) { 'Two_pile_receipt_rolls_back_database_failures_atomically' }
        elseif ($TwoPiles -and $EditRace) { 'Two_pile_receipt_rejects_draft_edit_after_planning' }
        elseif ($TwoPiles) { 'Concurrent_two_pile_receipt_posts_and_rolls_back_once' }
        elseif ($InjectFailure) { 'Repeated_and_other_items_roll_back_database_failures_atomically' }
        elseif ($EditRace -and $RepeatedAndOther) { 'Repeated_and_other_items_reject_draft_edit_after_planning' }
        elseif ($EditRace -and $SameItem) { 'Same_item_receipt_rejects_draft_edit_after_planning' }
        elseif ($EditRace) { 'Multi_item_receipt_rejects_draft_edit_after_planning' }
        elseif ($RepeatedAndOther) { 'Concurrent_repeated_and_other_items_post_and_rollback_apply_each_line_once' }
        elseif ($SameItem) { 'Concurrent_same_item_post_and_rollback_apply_each_line_once' }
        else { 'Concurrent_multi_item_post_and_rollback_apply_each_line_once' }
    $arguments = @('test', 'ErpWeb.Tests\ErpWeb.Tests.csproj', '--no-restore', '-m:1', '-clp:ErrorsOnly',
        '--filter', "FullyQualifiedName~$testName",
        '--logger', "trx;LogFileName=$resultName", '--results-directory', $resultDirectory)
    if ($NoBuild) { $arguments += '--no-build' }
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw 'The isolated SQL Server test failed.' }
    [xml]$result = Get-Content -LiteralPath (Join-Path $resultDirectory $resultName)
    $counts = $result.TestRun.ResultSummary.Counters
    $expectedPassed = if ($SubconFifoReplay) { 9 } elseif ($SubconCount) { 12 } elseif ($SubconWacReplay -or $SubconStandardReplay) { 4 } else { 1 }
    if ([int]$counts.passed -ne $expectedPassed -or [int]$counts.failed -ne 0 -or [int]$counts.notExecuted -ne 0) {
        throw "The isolated SQL Server test did not pass all $expectedPassed expected cases."
    }
}
finally {
    [Environment]::SetEnvironmentVariable('ERPWEB_MULTI_WAC_SQL_TEST_CONNECTION', $originalConnection, 'Process')
    [Environment]::SetEnvironmentVariable('ConnectionStrings__DefaultConnection', $originalDefaultConnection, 'Process')
    [Environment]::SetEnvironmentVariable('ConnectionStrings__SqlServerTestConnection', $originalSqlServerConnection, 'Process')
    [Environment]::SetEnvironmentVariable('ERPWEB_REQUIRE_SQLSERVER_TESTS', $originalRequireSqlServer, 'Process')
    if ($created) {
        if ($scratch -cnotmatch '^Codex_ReplayNeutral_Test_[0-9a-f]{12}$' -or $scratchId -notmatch '^\d+$') {
            throw "Scratch database identity could not be verified; cleanup was not attempted: $scratch"
        }
        $currentId = (& sqlcmd -S $Server -d master -E -b -h -1 -W -Q "SET NOCOUNT ON; SELECT COALESCE(CONVERT(varchar(12), DB_ID(N'$scratch')), 'NULL')" | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $currentId -ne $scratchId) {
            throw "Scratch database identity changed; cleanup was not attempted: $scratch"
        }
        & sqlcmd -S $Server -d master -E -b -Q "ALTER DATABASE [$scratch] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$scratch]"
        if ($LASTEXITCODE -ne 0) { throw "Could not remove scratch database $scratch." }
        $remaining = (& sqlcmd -S $Server -d master -E -b -h -1 -W -Q "SET NOCOUNT ON; SELECT COALESCE(CONVERT(varchar(12), DB_ID(N'$scratch')), 'NULL')" | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $remaining -ne 'NULL') { throw "Could not verify removal of $scratch." }
        Write-Output "Removed isolated scratch database $scratch."
    }
    Pop-Location
}
