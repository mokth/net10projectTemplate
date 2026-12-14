# ProductionV2 — 227 SQL Scratch Case Inventory (UNCLASSIFIED)

**Source:** User-supplied `run-costing-regression.ps1`, SQL block lines 776–1005; cross-checked against GitHub `productionv2` script (HEAD `f95e0e26`).  
**Purpose:** Exhaustive input inventory for the test-runner refactor; **NOT** approval to omit any test from Stage 1.  
**Case count:** **227**, all unique. **Ordered case-list SHA256:** `66e58afab2dabc6623f54852c26fac2dbd116ed17a28db3bc273073747d8c3c2`.  
**Mandatory:** Review the actual test body and feature flags before assigning `Stage1`, `Stage2` or `Both`. Default `UNREVIEWED` **blocks** selective Stage 1 execution. Never classify from a name alone. A case may run 1+ test methods.  

| # | Exact scratch runner switch | Name-based triage hint (NOT evidence) | Stage disposition | Evidence / reason |
|---:|---|---|---|---|
| 1 | `PeriodCloseReport` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 2 | `CrossEpochClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 3 | `MiscReceiptDraftClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 4 | `GoodsReceiptDraftClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 5 | `MiscIssueDraftClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 6 | `ProductionMiDraftClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 7 | `StockReturningCdnDraftClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 8 | `ShipmentRebuildClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 9 | `ProductionPadjClosedCorrection` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 10 | `WacValuationSnapshotWatermark` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 11 | `StandardValuationSnapshotWatermark` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 12 | `FifoValuationSnapshotWatermark` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 13 | `WacCostStateSnapshotWatermark` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 14 | `StandardCostStateSnapshotWatermark` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 15 | `FifoCostStateSnapshotWatermark` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 16 | `CostStateUnvaluedRefusal` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 17 | `InventoryMissingLedgerServices` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 18 | `InventoryMissingHistoryLockOrder` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 19 | `InventoryOrphanedPosting` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 20 | `ProductionMonthCutoff` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 21 | `ProductionWipValueClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 22 | `ProductionLocationInquiry` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 23 | `OpeningBalanceClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 24 | `RecloseOrder` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 25 | `MonthEndBoundary` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 26 | `ValuationCountBoundary` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 27 | `StandardFinalDepletion` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 28 | `LegacyPartialReclose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 29 | `StockCardReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 30 | `StandardStockCardReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 31 | `FifoStockCardReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 32 | `PurchaseEstimate` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 33 | `SalesEvidenceDirect` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 34 | `SalesEvidenceDelivery` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 35 | `FifoMultilineCustomerReturn` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 36 | `MultiLineGrAggregatePoQty` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 37 | `DeliveryOrderRollbackClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 38 | `DeliveryOrderForceClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 39 | `PoLineIdentity` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 40 | `PoReceiptReference` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 41 | `PoReceiptPostRace` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 42 | `PoReceiptCost` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 43 | `PoReceiptFx` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 44 | `PoInvoiceSourceIdentity` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 45 | `PoLegacyCreditCurrency` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 46 | `PoInvoiceCurrency` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 47 | `PoInvoiceFx` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 48 | `PoCdnFx` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 49 | `SalesCdnFx` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 50 | `SalesDirectInvoiceLock` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 51 | `SalesInvoiceFx` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 52 | `SalesInvoiceFxPrecision` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 53 | `PoInvoiceReference` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 54 | `ZeroVarianceStockCountClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 55 | `WacClosedPeriodCorrection` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 56 | `WacClosedPeriodPurchaseCredit` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 57 | `StandardClosedPeriodPurchaseCredit` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 58 | `FifoClosedPeriodPurchaseCredit` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 59 | `WacFinancialCreditLockOrder` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 60 | `LegacyFinancialNotePostClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 61 | `LegacyFinancialNoteLockSafety` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 62 | `LegacyFinancialNoteRollbackClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 63 | `LegacyClosedPeriodPurchaseInvoice` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 64 | `LegacyPurchaseInvoiceCloseRace` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 65 | `LegacyPurchaseInvoiceCloseRaceNoCoordinator` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 66 | `LegacyPurchaseInvoicePostCloseRace` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 67 | `LegacyPurchaseInvoicePostCloseRaceNoCoordinator` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 68 | `LegacyInvoiceCreditPostCloseRace` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 69 | `LegacyInvoiceCreditRollbackCloseRace` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 70 | `ConfiguredLegacyCreditPostCloseRace` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 71 | `ConfiguredLegacyCreditRollbackCloseRace` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 72 | `LegacyInvoiceCreditLockSafety` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 73 | `MultiLineLegacyCreditPostClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 74 | `MultiLinePurchaseInvoicePostClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 75 | `MultiLinePurchaseInvoiceRollbackClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 76 | `ConfiguredMultiInvoicePostClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 77 | `ConfiguredMultiInvoiceRollbackClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 78 | `MultiLinePurchaseInvoiceLockSafety` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 79 | `WacActiveMultiInvoicePostClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 80 | `WacActiveMultiInvoiceRollbackClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 81 | `StandardActiveMultiInvoicePostClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 82 | `StandardActiveMultiInvoiceRollbackClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 83 | `FifoActiveMultiInvoicePostClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 84 | `FifoActiveMultiInvoiceRollbackClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 85 | `FifoMultiInvoiceReplayRefusal` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 86 | `MultiLineLegacyCreditRollbackClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 87 | `ConfiguredMultiLineCreditPostClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 88 | `ConfiguredMultiLineCreditRollbackClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 89 | `LegacyCreditMissingInvoiceLineRollbackClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 90 | `MultiLineLegacyCreditLockSafety` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 91 | `WacActiveMultiLineCreditPostClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 92 | `WacActiveMultiLineCreditRollbackClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 93 | `StandardActiveMultiLineCreditPostClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 94 | `StandardActiveMultiLineCreditRollbackClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 95 | `FifoActiveMultiLineCreditPostClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 96 | `FifoActiveMultiLineCreditRollbackClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 97 | `FifoPartialLegacyCreditConsumed` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 98 | `ActiveLedgerMissingPurchaseCosting` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 99 | `ActiveLedgerMissingFinancialCdnCosting` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 100 | `ActivePurchaseInvoiceLockOrder` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 101 | `WacActivePurchaseInvoiceClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 102 | `StandardActivePurchaseInvoiceClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 103 | `FifoActivePurchaseInvoiceClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 104 | `WacClosedPeriodSalesCredit` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 105 | `WacClosedPeriodSalesInvoice` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 106 | `WacClosedPeriodLinkedSalesInvoice` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 107 | `WacClosedPeriodOrderDeliveryInvoice` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 108 | `WacClosedPeriodDirectOrderInvoice` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 109 | `WacClosedPeriodMultiLineDeliveryInvoice` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 110 | `WacQaPurchaseReturnClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 111 | `StandardQaPurchaseReturnClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 112 | `FifoQaPurchaseReturnClose` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 113 | `ValuationReportFilters` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 114 | `NeutralLaterPurchaseInvoice` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 115 | `FullyCapitalizedPurchaseVariance` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 116 | `PartialPurchaseVariance` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 117 | `PartialPurchaseVarianceLot` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 118 | `FullyConsumedPurchaseVariance` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 119 | `BackdatedConsumedInvoice` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 120 | `BackdatedInvoiceIssueReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 121 | `BackdatedInvoiceIssueFirst` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 122 | `InvoiceBeforeIssue` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 123 | `BackdatedInvoiceTwoIssues` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 124 | `InvoiceBeforeTwoIssues` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 125 | `BackdatedInvoiceTenIssues` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 126 | `BackdatedInvoiceTenConcurrent` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 127 | `BackdatedInvoiceIssueBoundary` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 128 | `BackdatedInvoiceMixedReceipt` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 129 | `BackdatedInvoiceMixedReceiptFirst` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 130 | `BackdatedInvoiceMixedGoods` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 131 | `BackdatedInvoiceMixedGoodsFirst` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 132 | `BackdatedInvoiceSameOrder` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 133 | `BackdatedInvoiceSameOrderGoodsFirst` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 134 | `BackdatedInvoiceDirectSale` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 135 | `InvoiceBeforeDirectSale` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 136 | `BackdatedInvoiceSaleReturn` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 137 | `BackdatedInvoiceUnbilledDelivery` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 138 | `BackdatedInvoiceBilledDelivery` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 139 | `BackdatedInvoiceDeliveryReturn` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 140 | `BackdatedInvoiceDirectSaleIssue` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 141 | `BackdatedInvoiceDeliveryIssue` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 142 | `BackdatedInvoiceDirectSaleTwoIssues` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 143 | `BackdatedInvoiceSaleIssueBoundary` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 144 | `BackdatedInvoiceSaleIssueReceipt` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 145 | `BackdatedInvoiceDeliveryReceipt` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 146 | `BackdatedInvoiceSaleGoods` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 147 | `BackdatedInvoiceDeliveryGoods` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 148 | `InvoiceBeforeSaleGoods` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 149 | `InvoiceCanceledSaleCycle` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 150 | `BackdatedInvoiceCanceledSaleCycle` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 151 | `InvoiceRollbackCanceledSale` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 152 | `InvoicePostCanceledSale` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 153 | `InvoiceDuringCanceledSale` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 154 | `BackdatedInvoiceDepleted` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 155 | `BackdatedPurchaseInvoice` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 156 | `BackdatedPurchaseCreditNotePost` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 157 | `BackdatedPurchaseCreditNoteRollback` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 158 | `PurchaseCdnLaterIssuePost` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 159 | `PurchaseCdnLaterIssueRollback` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 160 | `PurchaseCdnIssueReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 161 | `PurchaseCdnMultiIssueReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 162 | `PurchaseCdnCanceledIssueReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 163 | `PurchaseCdnSameDayReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 164 | `PurchaseCdnLaterSameDayReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 165 | `PurchaseCdnLaterDayReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 166 | `PurchaseCdnConsumedGuard` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 167 | `CurrentDayCountReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 168 | `IssueBeforeZeroCountReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 169 | `IssueBeforeVarianceCountReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 170 | `ReceiptBeforeVarianceCountReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 171 | `CostChangingReceiptBeforeCountReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 172 | `ReceiptBeforeCountThenIssueReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 173 | `GoodsReceiptBeforeCountThenIssueReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 174 | `StandardGoodsReceiptBeforeCountThenIssueReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 175 | `FifoGoodsReceiptBeforeCountThenIssueReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 176 | `FifoIssueBeforeCountThenIssueReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 177 | `StockReturningCdnReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 178 | `WacStockReturningCdnReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 179 | `StandardStockReturningCdnReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 180 | `FifoChronologicalStockReturningCdn` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 181 | `WacChronologicalStockReturningCdn` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 182 | `StandardChronologicalStockReturningCdn` | Chronological/concurrency/period/report candidate | **UNREVIEWED** | — |
| 183 | `FifoBackdatedInvoiceReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 184 | `StandardGrInvoiceVarianceReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 185 | `FifoGrConsumedInvoiceReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 186 | `BackdatedSalesRootReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 187 | `WacBackdatedSalesRootReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 188 | `StandardBackdatedSalesRootReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 189 | `WacBackdatedSalesReturnCdnReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 190 | `StandardBackdatedSalesReturnCdnReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 191 | `FifoBackdatedSalesReturnCdnReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 192 | `WacBackdatedProductionIssueReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 193 | `StandardBackdatedProductionIssueReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 194 | `FifoBackdatedProductionIssueReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 195 | `WacBackdatedProductionReturnReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 196 | `StandardBackdatedProductionReturnReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 197 | `FifoBackdatedProductionReturnReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 198 | `SubconWacReplay` | Subcon-related | **UNREVIEWED** | — |
| 199 | `SubconStandardReplay` | Subcon-related | **UNREVIEWED** | — |
| 200 | `SubconFifoReplay` | Subcon-related | **UNREVIEWED** | — |
| 201 | `SubconFifoRace` | Subcon-related | **UNREVIEWED** | — |
| 202 | `SubconCount` | Subcon-related | **UNREVIEWED** | — |
| 203 | `SubconNeutralReceipt` | Subcon-related | **UNREVIEWED** | — |
| 204 | `SubconStandardNeutralReceipt` | Subcon-related | **UNREVIEWED** | — |
| 205 | `SubconFifoNeutralReceipt` | Subcon-related | **UNREVIEWED** | — |
| 206 | `SubconNeutralGoodsReceipt` | Subcon-related | **UNREVIEWED** | — |
| 207 | `SubconStandardNeutralGoodsReceipt` | Subcon-related | **UNREVIEWED** | — |
| 208 | `SubconFifoNeutralGoodsReceipt` | Subcon-related | **UNREVIEWED** | — |
| 209 | `SubconReturnWacReceipt` | Subcon-related | **UNREVIEWED** | — |
| 210 | `SubconReturnStandardReceipt` | Subcon-related | **UNREVIEWED** | — |
| 211 | `SubconReturnFifoReceipt` | Subcon-related | **UNREVIEWED** | — |
| 212 | `SubconReturnWacGoodsReceipt` | Subcon-related | **UNREVIEWED** | — |
| 213 | `SubconReturnStandardGoodsReceipt` | Subcon-related | **UNREVIEWED** | — |
| 214 | `SubconReturnFifoGoodsReceipt` | Subcon-related | **UNREVIEWED** | — |
| 215 | `PartlyConsumedNoteReplay` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 216 | `PartlyConsumedNoteIssueRollback` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 217 | `ReversedSaleLate` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 218 | `ReversedSaleLaterReceipts` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 219 | `ReversedSaleMixedReceipts` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 220 | `ReversedSaleLaterIssue` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 221 | `ReversedSaleReceiptFirstIssue` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 222 | `ReversedSaleMultipleIssues` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 223 | `ReversedSaleReceiptFirstMultipleIssues` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 224 | `ReversedSaleMixedReceiptsAndIssues` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 225 | `ReversedSaleReceiptFirstInterleaved` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 226 | `ReversedSaleCycle` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |
| 227 | `ReversedSaleSameTime` | Replay/backdate candidate — verify disabled/closed-period guard | **UNREVIEWED** | — |

## Sign-off policy

- Use actual source code, applicable customer feature flags, current SQL test attributes and business risk to classify each row.
- A Stage 1 exclusion needs specific evidence that it tests only a disabled Stage 2 route, with no Stage 1 fail-closed/chronological/period/cost/quantity safety assertion.
- Retain every case in the **Full** profile. Any missing/duplicated/misnamed case fails the selection test.
- A later code change that affects a deferred case requires a targeted rerun regardless of its assigned release profile.
- No cases have been classified or approved in this generated inventory.
