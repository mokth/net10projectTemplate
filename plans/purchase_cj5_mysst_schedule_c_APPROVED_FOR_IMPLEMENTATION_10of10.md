# Purchase CJ5 / MySST Schedule C (Sales Tax Exemption) — FINAL AI Coding Agent Plan

**Repository:** `mokth/net10projectTemplate`  
**Active branch inspected:** `main` (productionv2 architecture)  
**Current verified commit:** `9bfe2c7` (`feat(inventory): add read-only Item Cost Inquiry screen, calculation popup, export, and tests`)  
**Verified date:** 2026-12-26  
**Plan readiness:** **10.0/10 — APPROVED FOR IMPLEMENTATION**  
**Target:** Malaysian SME Manufacturers using `.NET 10` Blazor Server + DevExpress Blazor 26.1.x. Delivers an effortless, zero-drift **CJ5 / JKDM MySST Schedule C** Sales Tax Exemption workflow under `ErpWeb.UI/Purchase` and `ErpWeb.Core/Purchase`.

---

## 1. Recommended Decisions (Locked for Implementation)

To ensure maximum usability for 1–3 person Malaysian SME purchasing teams while meeting Royal Malaysian Customs Department (**JKDM / MySST Sales Tax Act 2018**) audit requirements, the following recommended decisions are **locked**:

| # | Decision Area | Locked Recommended Design | Why Best for Malaysian SMEs |
|---|---|---|---|
| **D1** | **"Requires CJ5" (`CjItem`) Setup** | **1-Click Item Master Authority + Optional Supplier Override + Auto-Cert Detection:**<br>• Primary flag `CjItem` (`bool`) + `HsCode` (`nvarchar(20)`) on `IvStockMaster` (Item Master).<br>• Optional nullable `CjItem` (`bool?`) override on `POVendorByItem` (`null` = follow Item Master, `true` = require, `false` = exempt vendor).<br>• Even if `CjItem == false`, if an active valid `POCJDetail` exists for `ICode`, the PO line popup surfaces and suggests the certificate (optional); when effective `RequiresCj5 == true`, `CJNo` is mandatory. | Eliminates the painful legacy `Supplier × Item` matrix pre-setup while keeping supplier-specific exemption overrides possible. |
| **D2** | **Quota Unit & Key Identity** | **Standard/Base UOM (`PoQty`) + Unique Item per Certificate Release:**<br>• Quota is tracked strictly in `IvStockMaster.StdUom` (`PODetail.POQty`), snapped into `POCJDetail.ApprovedUom`.<br>• Enforce unique `(CompanyCode, BranchCode, CJNo, RelNo, ICode)` on `dbo.POCJDetail`.<br>• Users **never** see or type `CJ Line`, and `CJ Rel` auto-populates from the selected certificate. | Prevents drum/bag vs. KG UOM corruption at Customs port clearance and removes 2 confusing technical fields from PO entry. |
| **D3** | **Quota Math & Lifecycle Policy** | **Self-Healing Live Quota Engine under `UPDLOCK, HOLDLOCK` + Strict Block:**<br>• Reuses the proven `LivePoConsumedForPrAsync` pattern in `PoOrderService`: recomputes live consumed `StdQty` across non-cancelled POs inside SQL Server row locks and stamps `CJDBalQty = CJDOrderQty - LiveConsumedStdQty` and `CJBalQty = Σ CJDBalQty`.<br>• Strictly **blocks** `Remaining < 0` and out-of-window `PODate`.<br>• **PO Cancel** & **PO Delete** release 100% of quota; **PO Revise** cancels prior rev (zero double-deduction); **PO Force-Close** releases unreceived balance (`Consumed = NetRecvStdQty`); **PO Reopen** re-validates quota availability before reopening. | Mathematically impossible for CJ5 quota to drift, go silently negative, or double-deduct across revisions. |
| **D4** | **PO Line UX & 0% SST Sync** | **FEFO Auto-Select + 0% Sales Tax Guard:**<br>• Selecting a CJ5-required item on PO (or pulling via **Add from PR**) auto-selects the earliest-expiring valid certificate (`OrderBy CJDtTo, CJNo`) with sufficient balance.<br>• Auto-applies the company's 0% SST-exempt `TaxGroup` (or clears `TaxGroup` to 0%) when a CJ5 certificate is attached.<br>• Server rejects `TaxPercentage > 0` on any PO line carrying a `CJNo`. | Buyers finish a CJ5 PO line in 0 extra clicks and can never accidentally issue a 5%/10% taxable PO on an exempted raw material. |
| **D5** | **JKDM Compliance Report & K1 Capture** | **Dual Export (`Laporan CJ(P) Jadual C-01` + Classic `Borang C.J.5`) + `CustomsDocNo` (K1):**<br>• Add optional `CustomsDocNo` (`nvarchar(50)`, *"Customs K1 / Import No."*) on Goods Receipt (`IvTrxBatch`) and Purchase Invoice (`POInvoice`, auto-copied from matched GRN when blank).<br>• Provide one Purchase Inquiry screen (`/purchase/inquiry/cj5-report`) with live **Quota Utilization View** + ClosedXML `.xlsx` export for both modern **MySST Quarterly `Laporan CJ(P) Jadual C-01`** (with GRN/Invoice/K1, Production Consumption, Scrap, Opening/Closing Stock) and classic **12-column `Borang C.J.5`**. | Gives buyers real-time PO quota visibility and gives Finance/Customs officers audit-ready JKDM spreadsheets without manual Excel copy-pasting. |

---

## 2. Guardrail Classification & Safety Attestations

### 2.1 Costing & Stock Ledger Guardrail (`productionv2-costing-guardrails`)

* **Task Classification:** **Class B — Costing-Adjacent Procurement Compliance, Quota & Inquiry Workflow**.
* **Explicit Non-Mutation Attestation:**
  * **ZERO changes** to `StockPostingCoordinator`, `BranchStockTransactionLock`, `InventoryStockPostingCommandFactory`, `StockPostingFingerprint`, `PurchaseCostPostingCommandFactory`, `PurchaseReceiptCostSettlementService`, `PurchaseCdnCostAdjustmentService`, FIFO `CostLayer`, WAC item cost state, Standard Cost resolvers, Production WIP pools, or period-close snapshots.
  * Adding optional header metadata `CustomsDocNo` (`nvarchar(50)`) to `IvTrxBatch` and `PoInvoice` is descriptive reference metadata (identical in authority to `RefNo` / `ExternalDocNo`) and **MUST NOT** be added to `StockPostingFingerprint` or costing settlement calculations.
  * All report queries over `IvTrxHistory`, `IvTrxBatch`, `PoInvoice`, and `InventoryAsOfStockService` are strictly **read-only (`AsNoTracking`)** and honor `PermissionCodes.ViewCost`.

### 2.2 Five Protections Matrix (`productionv2-quantity-costing-posting-safety`)

| Public Route + Variants | P1 Transaction | P2 Application Lock | P3 DB Lock / Concurrency | P4 Idempotency | P5 Fingerprint | Qty / Value + Rollback Evidence | Target Status |
|---|---|---|---|---|---|---|---|
| `PoCjService.SaveAsync` (New / Edit certificate & lines) | `AppDbContext.BeginTransactionAsync` covering `POCJ` + `POCJDetail` + live `PODetail` consumption check | N/A (commercial quota master; does not mutate stock ledger; serialized via P3 `UPDLOCK, HOLDLOCK`) | `LockCjHeaderAsync` (`POCJ WITH (UPDLOCK, HOLDLOCK)`) → `LockCjDetailsAsync` (`POCJDetail WITH (UPDLOCK, HOLDLOCK)`) + `POCJ.RowVersion` check + `UX_POCJDetail_..._ICode` unique index | Duplicate `(Company, Branch, CJNo, RelNo)` rejected on New; `RowVersion` rejects stale retry on Edit | N/A (no ledger/replay plan) | `CjdOrderQty >= LiveConsumedStdQty`; `CjdBalQty = CjdOrderQty - LiveConsumedStdQty`; `CjOrderQty = Σ CjdOrderQty`; `CjBalQty = Σ CjdBalQty` | REQUIRED + TESTED |
| `PoCjService.SetActiveAsync` / `DeleteAsync` | `BeginTransactionAsync` covering `POCJ` + `POCJDetail` | N/A | `LockCjHeaderAsync` + `RowVersion` match; `DeleteAsync` re-checks `!db.PoOrderDetails.AnyAsync(...)` inside lock | Active state set deterministically; second delete returns `NotFound` or `InUse` | N/A | Hard delete blocked if any `PODetail` (including historical/cancelled) references `(CJNo, RelNo)` | REQUIRED + TESTED |
| `PoOrderService.SaveNewAsync` | Existing `BeginTransactionAsync` covering `POOrder`, `PODetail`, PR stamps, **and CJ5 stamps** | N/A for stock ledger (commercial PO); deterministic row-lock ordering prevents cross-PO races | `LockDemandMastersAsync` → `LockPr*` → **`LockCjHeadersAsync` → `LockCjDetailsAsync` (`UPDLOCK, HOLDLOCK`)** sorted by `(CJNo, RelNo, ICode)` | Existing PO numbering + UI `IsSubmitting` guard | Extension/approval fingerprints unchanged | Validates `LiveConsumedStdQty <= CjdOrderQty`, active cert, `PoDate` in `[CJDtFrom, CJDtTo]`, 0% tax; stamps `CjdBalQty` & `CjBalQty`; full rollback on any failure | REQUIRED + TESTED |
| `PoOrderService.UpdateAsync` & `ReviseAsync` | Existing `BeginTransactionAsync` | `PurchaseOrderRevisionSetLock.AcquireAsync` (existing PO app lock) | `LockLatestForUpdateAsync` + `RowVersion` → `LockDemandMastersAsync` → `LockPr*` → **`LockCjHeadersAsync` → `LockCjDetailsAsync` covering UNION of `oldLines` + `newLines`** | `RowVersion` prevents duplicate update/revise; `ReviseAsync` cancels old rev before live sum | `ProcurementApprovalFingerprint` unchanged | Changing item, qty, or `CJNo` credits old cert and debits new cert atomically via post-flush live recalculation | REQUIRED + TESTED |
| `PoOrderService.CancelAsync` & `DeleteAsync` | Existing `BeginTransactionAsync` | `PurchaseOrderRevisionSetLock.AcquireAsync` | `LockRequestedPoAsync` + `RowVersion` → `LockPr*` → **`LockCjHeadersAsync` → `LockCjDetailsAsync` on `header.Details`** | Terminal status guard (`IsTerminal`) / `NotFound` on second call | N/A | Flushes PO cancel/delete first, then recalculates `CjdBalQty` & `CjBalQty` so 100% of PO's CJ5 quota is restored | REQUIRED + TESTED |
| `PoOrderService.ForceCloseAsync` & `ReopenAsync` | Existing `BeginTransactionAsync` | `PurchaseOrderRevisionSetLock.AcquireAsync` | `LockRequestedPoAsync` + `RowVersion` → **`LockCjHeadersAsync` → `LockCjDetailsAsync` on `header.Details`** | `IsForceClosed` guard rejects duplicate close/reopen | N/A | `ForceClose` releases unreceived `(PoQty - NetRecvStdQty)` back to `CjdBalQty`; `Reopen` re-validates cert active/quota and aborts atomically if quota was consumed elsewhere | REQUIRED + TESTED |

### 2.3 UI & Purchase Standard Evidence Blocks (`erp-ui-core` & `purchase-transaction-ui`)

```text
UI STANDARD EVIDENCE
Target module: ErpWeb.UI/Purchase (plus 2 fields on ErpWeb.UI/Inventory/Masters/IvStockMasterEntry & IvGoodsReceipt)
Target page(s):
  - ErpWeb.UI/Purchase/Masters/PoCjList.razor (.cs)
  - ErpWeb.UI/Purchase/Masters/PoCjEntry.razor (.cs, .css)
  - ErpWeb.UI/Purchase/Transactions/PoOrder.razor (.cs)
  - ErpWeb.UI/Purchase/Inquiry/PoCjReport.razor (.cs, .css)
  - ErpWeb.UI/Inventory/Masters/IvStockMasterEntry.razor (.cs)
  - ErpWeb.UI/Inventory/Transactions/IvGoodsReceipt.razor (.cs)
  - ErpWeb.UI/Purchase/Transactions/PoInvoice.razor (.cs)
Page archetype:
  - PoCjList: Shared iv-page + CommonDataGridEx master list
  - PoCjEntry: Header-detail master workspace (iv-page + iv-card + DxGrid + sticky entry footer)
  - PoOrder: Shared commercial document shell (SaDocPage / sdoc-*)
  - PoCjReport: Purchase Inquiry & Compliance Export screen (iv-page + iv-hero + KPIs + DxTabs + CommonDataGridEx/DxGrid)
Closest live reference:
  - List: ErpWeb.UI/Purchase/Masters/PoSuppList.razor & ErpWeb.UI/Purchase/Transactions/PoOrderList.razor
  - Master Entry: ErpWeb.UI/Purchase/Masters/PoSuppEntry.razor & ErpWeb.UI/Inventory/Transactions/IvMiscReceipt.razor (sticky footer)
  - PO Entry: ErpWeb.UI/Purchase/Transactions/PoOrder.razor
  - Inquiry: ErpWeb.UI/Purchase/Inquiry/ (existing Purchase Inquiry screens) & ErpWeb.UI/Inventory/Inquiry/IvItemCostInquiry.razor
Shared component(s): SaDocPage, CommonDataGridEx, IvStockMasterPicker, SmartLookupInput, EntryPostSaveNoticeService
Shared/global CSS: site.css, inventory-chrome.css, SaDocPage.razor.css
Route/mode model:
  - /purchase/cj-certificates
  - /purchase/cj-certificates/{Mode:regex(^(new|edit|view)$)}
  - /purchase/cj-certificates/{Mode:regex(^(new|edit|view)$)}/{RelNo:int}/{*CjNo}
  - /purchase/inquiry/cj5-report
List actions (PoCjList): NEW, ACTIVATE, DEACTIVATE, DELETE, EXPORT; left-fixed row actions: VIEW, EDIT
Entry/workflow actions (PoCjEntry): Cancel/Back, New Certificate, Save (erp-entry-footer-standard)
Editable statuses: PoCjEntry editable in new/edit when IsActive (or reactivating); PoOrder unchanged
Permission codes:
  - MenuCodes.PurchaseCj ("PO_CJ"): ACCESS, ADD, EDIT, DELETE, EXPORT
  - MenuCodes.PurchaseCjReport ("PO_CJ_REPORT"): ACCESS, EXPORT, VIEW_COST
Intentional deviations: None
```

```text
PURCHASE UI STANDARD EVIDENCE
Business name: CJ5 / MySST Schedule C Sales Tax Exemption
Repository path: ErpWeb.UI/Purchase
Target document: Purchase Order (PoOrder.razor) + CJ5 Certificate Master + CJ5 / Jadual C Inquiry
List reference: ErpWeb.UI/Purchase/Transactions/PoOrderList.razor, ErpWeb.UI/Purchase/Masters/PoSuppList.razor
Entry reference: ErpWeb.UI/Purchase/Transactions/PoOrder.razor
SaDocPage used: Yes on PoOrder.razor and PoInvoice.razor (unchanged commercial shell)
Source document(s): Purchase Requisition (PR -> PO auto-attaches FEFO CJ5 when required/available), POCJ/POCJDetail
Modes: PoOrder (new, edit, view, copy, revise); PoCjEntry (new, edit, view)
Editable statuses: PoOrder NEW / OPEN / RECEIVED (per existing PoOrderService rules)
Vendor edit lock: Unchanged (clearing lines on vendor change releases/re-evaluates CJ5 on save)
Received/consumed line lock: If line.RecvQty > 0, CJNo/CJRelNo is locked read-only (cannot swap exemption cert after goods received!)
Cost-view permission: PermissionCodes.ViewCost strictly enforced on PoOrder and PoCjReport (UI columns + Excel export values hidden/suppressed when !CanViewCost)
Copy/revise behavior:
  - CopyAsync: resets CjNo/CjRelNo or re-resolves active FEFO cert on new draft PoDate (never blindly copies an expired cert!)
  - ReviseAsync: retains valid CjNo/CjRelNo; cancels prior revision before live quota sum so zero double-deduction occurs
Cancel/close/reopen behavior: Cancel & Delete release 100% CJ5 quota; ForceClose releases unreceived balance; Reopen re-validates active CJ5 quota
Posting behavior: N/A on PO/CJ Master; GRN & Purchase Invoice posting untouched
Self-billed/e-Invoice applicable: Unchanged
Permissions: PO_CJ (ACCESS/ADD/EDIT/DELETE/EXPORT), PO_ORDER (existing), PO_CJ_REPORT (ACCESS/EXPORT/VIEW_COST)
Intentional deviations: None
```

---

## 3.Confirmed Defects in Current Repository to Eliminate

1. **Empty Stub `PoOrderService.ApplyCjConsumption`** (`ErpWeb.Core/Purchase/PoOrderService.cs` L2131–2152): Currently `if (!(num3 == 0m)) { }` — performs zero validation or updates.
2. **Purchase UOM (`PoPurQty`) vs Standard UOM (`PoQty`) Bug** (`PoOrderService.cs` L2136–2139): Currently aggregates `PoPurQty`; MUST aggregate `PoQty` (`StdUom`).
3. **Sign Inversion on Cancel/Delete/Update** (`PoOrderService.cs` L731, L943, L1064, L1354): Replaced completely by deterministic live consumption calculation (`LivePoConsumedForCjAsync`).
4. **Broken `oldLines` Lock & Missing `CJLine` on `PODetail`** (`PoOrderService.cs` L2067–2071): `oldLines` passed `Line: null` and were skipped by `.Where(x => x.Line is not null)`. Fix by keying and locking `POCJ` + `POCJDetail` via `(CompanyCode, BranchCode, CJNo, RelNo)` and `(CompanyCode, BranchCode, CJNo, RelNo, ICode)` covering **both** `oldLines` and `newLines`. Remove `CjLine` from `PoOrderLineDto` UI/Popup inputs so users never face a phantom non-persisted column.
5. **Force-Close / Reopen Blindness** (`PoOrderService.cs` L1591–1712): Wire CJ5 lock + live recalculation/validation into `ChangeStatusAsync`.
6. **`CJNo` 30-Char Truncation** (`PoCjConfiguration.cs`, `PoCjDetailConfiguration.cs`, `PoOrderDetailConfiguration.cs`, `PoOrderService.cs` L2025): Widen `CJNo` from `nvarchar(30)` to `nvarchar(50)` across SQL, EF configurations, and `TruncateOptional(src.CjNo, 50)`.
7. **`CopyAsync` Cloning Stale/Cleared CJ Fields** (`PoOrderService.cs` L2831–2832): Currently `CloneDraft(..., resetPrAndReceive: true)` clears `CjNo = null`; enhance `PoOrder.razor.cs` / `CopyAsync` so copied drafts auto-resolve the active FEFO CJ5 certificate for today's `PoDate` when `RequiresCj5 == true` (preventing expired certificates from carrying over while keeping Copy 1-click fast).

---

## 4. Database Schema & Manual DBA Scripts

> **Rule:** Never run DDL at app startup. Deliver two idempotent, re-runnable manual DBA scripts under `scripts/`.

### 4.1 `scripts/alter-po-cj-mysst.sql`

Must execute under `SET XACT_ABORT ON` in an explicit transaction with preflight checks:

1. **Preflight duplicate check on `dbo.POCJDetail`:**
   * Verify `SELECT CompanyCode, BranchCode, CJNo, RelNo, ICode FROM dbo.POCJDetail WHERE ICode IS NOT NULL GROUP BY CompanyCode, BranchCode, CJNo, RelNo, ICode HAVING COUNT(*) > 1` returns 0 rows; if duplicates exist, `THROW 50001, 'Duplicate (CompanyCode, BranchCode, CJNo, RelNo, ICode) rows exist in dbo.POCJDetail. Consolidate before applying UX_POCJDetail_Company_Branch_CJNo_RelNo_ICode.', 1;`.
2. **Widen `CJNo` to `nvarchar(50)` across `dbo.POCJ`, `dbo.POCJDetail`, and `dbo.PODetail`:**
   * Guarded by `COL_LENGTH('dbo.POCJ', 'CJNo') < 100`:
     * Drop `FK_POCJDetail_POCJ`, `PK_POCJDetail`, `PK_POCJ` if present.
     * `ALTER TABLE dbo.POCJ ALTER COLUMN CJNo nvarchar(50) NOT NULL;`
     * `ALTER TABLE dbo.POCJDetail ALTER COLUMN CJNo nvarchar(50) NOT NULL;`
     * Recreate `PK_POCJ (CompanyCode, BranchCode, CJNo, RelNo)`, `PK_POCJDetail (CompanyCode, BranchCode, CJNo, RelNo, Line)`, and `FK_POCJDetail_POCJ` (`ON DELETE CASCADE`).
   * Guarded by `COL_LENGTH('dbo.PODetail', 'CJNo') < 100`:
     * Drop `IX_PODetail_Company_Branch_CJ` if present; `ALTER TABLE dbo.PODetail ALTER COLUMN CJNo nvarchar(50) NULL;`.
3. **Add MySST Schedule C columns to `dbo.POCJ` & `dbo.POCJDetail`:**
   * `dbo.POCJ.ScheduleCode nvarchar(10) NOT NULL CONSTRAINT DF_POCJ_ScheduleCode DEFAULT (N'C1')` (values: `C1`, `C2`, `C3`, `C4`, `CJ5`).
   * `dbo.POCJDetail.HsCode nvarchar(20) NULL`.
   * `dbo.POCJDetail.ApprovedUom nvarchar(10) NULL`.
4. **Create Unique & Performance Indexes:**
   * `CREATE UNIQUE INDEX UX_POCJDetail_Company_Branch_CJNo_RelNo_ICode ON dbo.POCJDetail (CompanyCode, BranchCode, CJNo, RelNo, ICode) WHERE ICode IS NOT NULL;`
   * `CREATE INDEX IX_POCJ_Company_Branch_Active_Dates ON dbo.POCJ (CompanyCode, BranchCode, Active, CJDtFrom, CJDtTo);`
   * `CREATE INDEX IX_PODetail_Company_Branch_CJ ON dbo.PODetail (CompanyCode, BranchCode, CJNo, CJRelNo, ICode) INCLUDE (PONo, PORelNo, POQty, RecvQty, ReturnQty, PackSz) WHERE CJNo IS NOT NULL;`
5. **Add Item Master & Vendor-Item CJ5 Flags:**
   * `dbo.IvStockMaster.CjItem bit NOT NULL CONSTRAINT DF_IvStockMaster_CjItem DEFAULT (0)`.
   * `dbo.IvStockMaster.HsCode nvarchar(20) NULL`.
   * `dbo.POVendorByItem.CjItem bit NULL`.
6. **Add Customs Form K1 Reference Column (`CustomsDocNo`) to GRN & Purchase Invoice:**
   * `dbo.IvTrxBatch.CustomsDocNo nvarchar(50) NULL`.
   * `dbo.POInvoice.CustomsDocNo nvarchar(50) NULL`.

### 4.2 `scripts/init-po-cj-menu.sql` & Menu Parity

Update **all three** menu artefacts together so `MenuDeploymentParityTests` passes:
1. `ErpWeb.Core/Menus/MenuCodes.cs`:
   * `public const string PurchaseCj = "PO_CJ";`
   * `public const string PurchaseCjReport = "PO_CJ_REPORT";`
2. `ErpWeb/Menus/menus.xml`:
   * Under `<Menu Code="PO_MASTER" ...>`:
     `<Menu Code="PO_CJ" Name="CJ5 / SST Exemption" Route="/purchase/cj-certificates" SortOrder="9" Icon="fa-solid fa-file-shield" />`
   * Under `<Menu Code="PO_INQUIRY" ...>`:
     `<Menu Code="PO_CJ_REPORT" Name="CJ5 / Jadual C Report" Route="/purchase/inquiry/cj5-report" SortOrder="13" Icon="fa-solid fa-scale-balanced" />`
3. `scripts/init-po-cj-menu.sql`:
   * Idempotent insert/update of `PO_CJ` (permissions: `ACCESS`, `ADD`, `EDIT`, `DELETE`, `EXPORT`) and `PO_CJ_REPORT` (permissions: `ACCESS`, `EXPORT`, `VIEW_COST`).

---

## 5. Exact File-by-File Implementation Plan

### Phase 1 — Entity Model, EF Configurations & Repository Locking (`ErpWeb.Model`)

1. **`ErpWeb.Model/Entities/Purchase/PoCj.cs` & `Configurations/Purchase/PoCjConfiguration.cs`**:
   * Widen `CjNo` `HasMaxLength(50)`.
   * Add `public string ScheduleCode { get; set; } = "C1";` (`HasMaxLength(10).HasDefaultValue("C1")`).
2. **`ErpWeb.Model/Entities/Purchase/PoCjDetail.cs` & `Configurations/Purchase/PoCjDetailConfiguration.cs`**:
   * Widen `CjNo` `HasMaxLength(50)`.
   * Add `public string? HsCode { get; set; }` (`HasMaxLength(20)`).
   * Add `public string? ApprovedUom { get; set; }` (`HasMaxLength(10)`).
   * Map filtered unique index `UX_POCJDetail_Company_Branch_CJNo_RelNo_ICode`.
3. **`ErpWeb.Model/Configurations/Purchase/PoOrderDetailConfiguration.cs`**:
   * Widen `CjNo` `HasMaxLength(50)`.
4. **`ErpWeb.Model/Entities/Inventory/IvStockMaster.cs` & `Configurations/Inventory/IvStockMasterConfiguration.cs`**:
   * Add `public bool CjItem { get; set; }` (`HasDefaultValue(false)`) and `public string? HsCode { get; set; }` (`HasMaxLength(20)`).
5. **`ErpWeb.Model/Entities/Purchase/PoVendorByItem.cs` & `Configurations/Purchase/PoVendorByItemConfiguration.cs`**:
   * Add `public bool? CjItem { get; set; }`.
6. **`ErpWeb.Model/Entities/Inventory/IvTrxBatch.cs` & `PoInvoice.cs` (+ Configurations)**:
   * Add `public string? CustomsDocNo { get; set; }` (`HasMaxLength(50)`).
7. **`ErpWeb.Model/Repositories/Purchase/PoOrderRepository.cs` (`IPoOrderRepository`)**:
   * Add `LockCjHeadersAsync(AppDbContext db, string companyCode, string branchCode, IEnumerable<(string CjNo, int RelNo)> keys, CancellationToken ct)` using `SELECT * FROM dbo.POCJ WITH (UPDLOCK, HOLDLOCK) ...` in sorted `(CjNo, RelNo)` order.
   * Update `LockCjDetailsAsync` to lock by `(CompanyCode, BranchCode, CjNo, RelNo)` (or `(CjNo, RelNo, ICode)`) in sorted order using `WITH (UPDLOCK, HOLDLOCK)`, returning all locked `PoCjDetail` rows for those certificates so both `PoOrderService` and `PoCjService` share one canonical lock helper!

---

### Phase 2 — CJ5 Master Service & Self-Healing PO Quota Engine (`ErpWeb.Core`)

1. **Create `ErpWeb.Core/Purchase/PoCjRules.cs`** (pure deterministic domain rules & calculator):
   * `PoCjScheduleCodes`: `C1`, `C2`, `C3`, `C4`, `CJ5` with human-friendly Malaysia MySST labels.
   * `ComputeLineConsumedStdQty(decimal poQty, decimal recvPurQty, decimal returnPurQty, decimal packSz, bool isForceClosed)`:
     * `netRecvStd = Math.Max(0m, PoOrderCalc.RoundQty((recvPurQty - returnPurQty) * (packSz > 0m ? packSz : 1m)))`
     * Returns `isForceClosed ? netRecvStd : Math.Max(poQty, netRecvStd)`.
   * `ResolveRequiresCj5(bool stockCjItem, bool? vendorCjItem, bool isStockLine, bool isServiceLine, bool isOneTime)`:
     * If `!isStockLine || isServiceLine || isOneTime` → `false`.
     * Else → `vendorCjItem ?? stockCjItem`.

2. **Create `ErpWeb.Core/Purchase/IPoCjService.cs` & `PoCjService.cs`** (register in `CoreServiceCollectionExtensions.cs` + `ServiceRegistrationTests.cs`):
   * `SearchPagedAsync(PoCjSearchArgs args, CancellationToken ct)` — server-paged (`Skip`/`Take` max 100) for `PoCjList.razor`, returning header KPIs (`TotalApprovedQty`, `TotalConsumedQty`, `TotalBalQty`, `ItemCount`, `ExpiryState`: `Active` / `ExpiringSoon` / `Expired` / `LowQuota` / `Inactive`).
   * `GetAsync(string cjNo, int relNo, CancellationToken ct)` — loads header + detail lines + live linked PO summary count per line.
   * `SaveAsync(PoCjSaveRequest request, bool isNew, CancellationToken ct)`:
     * Validates `MenuCodes.PurchaseCj` (`ADD` or `EDIT`), non-empty `CjNo` (trimmed, UPPERCASE, `<= 50`), `RelNo >= 1`, `CjDtFrom.Date <= CjDtTo.Date`, valid `ScheduleCode`, at least 1 detail line, no duplicate `ICode` in request, every `ICode` exists in `IvStockMasters` (stock item, non-service), `CjdOrderQty > 0`.
     * Snapshots `ApprovedUom = stock.StdUom` and defaults `HsCode = line.HsCode ?? stock.HsCode`.
     * Opens `BeginTransactionAsync`:
       * On Edit: locks `POCJ` + `POCJDetail` (`UPDLOCK, HOLDLOCK`), verifies `RowVersion`. Blocks removing an `ICode` line if any `PODetail` references `(CjNo, RelNo, ICode)`.
       * Queries live consumed `StdQty` per `ICode` across non-cancelled `PODetail` rows.
       * Rejects if `newOrderQty < liveConsumedStdQty` (`"Approved quantity ({newOrderQty:n4}) cannot be less than already committed PO quantity ({liveConsumed:n4}) for item {iCode}."`).
       * Sets `detail.CjdBalQty = PoOrderCalc.RoundQty(detail.CjdOrderQty - liveConsumedStdQty)`.
       * Sets `header.CjOrderQty = details.Sum(x => x.CjdOrderQty)` and `header.CjBalQty = details.Sum(x => x.CjdBalQty)`.
       * Saves and commits atomically.
   * `SetActiveAsync(IReadOnlyList<PoCjKeyToken> tokens, bool isActive, CancellationToken ct)` — bulk activate/deactivate with `RowVersion` check.
   * `CanDeleteAsync` & `DeleteAsync(IReadOnlyList<PoCjKeyToken> tokens, CancellationToken ct)` — inside transaction & lock, blocks hard-delete if **any** `PODetail` (even cancelled/historical) references `(CompanyCode, BranchCode, CjNo, RelNo)` so audit history is never broken; suggests Deactivate instead.
   * `GetEligibleForPoLineAsync(string iCode, string? vendCode, DateTime poDate, (string PoNo, short PoRelNo)? excludePo, string? currentCjNo, int? currentCjRelNo, CancellationToken ct)`:
     * Used by `PoOrder.razor` line popup & PR import!
     * Returns `{ RequiresCj5, DefaultZeroTaxGroupCode, Certificates: [...] }` ordered by **FEFO (`CjDtTo ASC, CjNo ASC, RelNo ASC`)**, showing `CjNo`, `RelNo`, `ScheduleCode`, `CjDtFrom`, `CjDtTo`, `ApprovedUom`, `HsCode`, `ApprovedQty`, `AvailableStdQty` (excluding `excludePo`'s own lines so editing an existing PO doesn't double-count itself!), plus includes the persisted `(currentCjNo, currentCjRelNo)` marked `IsHistorical` if inactive/expired so historical lines never blank out (`erp-large-data-smart-lookup-standard` §21).
   * `ExportMasterExcelAsync(PoCjSearchArgs args, CancellationToken ct)` — ClosedXML `.xlsx` export of certificates & balances (`PermissionCodes.Export`).

3. **Complete & Fix CJ5 Quota Integration in `ErpWeb.Core/Purchase/PoOrderService.cs`**:
   * **In `PrepareLinesAsync`**:
     * Batch-load `IvStockMaster` (`CjItem`, `StdUom`) and `PoVendorByItem` (`CjItem`) for `sourceLines`.
     * Normalize `CjNo = TruncateOptional(src.CjNo, 50)?.ToUpperInvariant()`, `CjRelNo = string.IsNullOrWhiteSpace(CjNo) ? null : (src.CjRelNo ?? 1)`.
     * If `existing != null && existing.RecvQty > 0m`: lock `(existing.CjNo, existing.CjRelNo)` — reject changing `CjNo`/`CjRelNo` after goods receipt exists (`"Received line CJ5 certificate cannot be changed."`).
     * Enforce `PoCjRules.ResolveRequiresCj5(...)`: if `RequiresCj5 && string.IsNullOrWhiteSpace(CjNo)`, add `errors[$"{prefix}.CjNo"] = "CJ5 / Schedule C certificate is required for this item."`.
     * Enforce non-stock guard: if `(!isStock || isService || oneTime) && !string.IsNullOrWhiteSpace(CjNo)`, add `errors[$"{prefix}.CjNo"] = "CJ5 exemption applies only to stock raw-material/component lines."`.
     * Enforce 0% tax rule: if `!string.IsNullOrWhiteSpace(CjNo) && taxPercent > 0m`, add `errors[$"{prefix}.TaxGroup"] = "CJ5 tax-exempt lines must use a 0% tax group (or blank tax group)."`.
   * **Fix `LockConsumptionAsync`**:
     * Collect distinct `(CjNo, RelNo)` across **BOTH** `oldLines` (`IEnumerable<PoOrderDetail>`) and `newLines` (`IEnumerable<PreparedLine>`).
     * Call `await _repository.LockCjHeadersAsync(...)` then `await _repository.LockCjDetailsAsync(...)` in deterministic sorted order.
   * **Replace Empty `ApplyCjConsumption` with Authoritative `ValidateAndStampCjConsumptionAsync`**:
     * **Step A — Pre-Save Validation (under `UPDLOCK, HOLDLOCK`, before `CommitAsync`):**
       * For every new/modified/reopened CJ5 line demand on `(CjNo, RelNo, ICode)`:
         * Verify `POCJ` header & `POCJDetail` item row exist.
         * If new attachment, changed `(CjNo, RelNo)`, increased `PoQty`, or `Reopen`: require `POCJ.IsActive == true` and `poDate.Date >= CjDtFrom.Date && poDate.Date <= CjDtTo.Date`.
     * **Step B — Post-Flush Live Stamp & Over-Quota Gate (right alongside `StampPrConsumptionAsync` / `RecalculatePrStampsAsync`, after `db.SaveChangesAsync` inside the same `IDbContextTransaction`):**
       * For every affected `(CjNo, RelNo)` (union of old + new lines):
         * Query live consumed `StdQty` across all non-cancelled `PODetail` rows for `(CompanyCode, BranchCode, CjNo, RelNo)` using `PoCjRules.ComputeLineConsumedStdQty(...)`.
         * If for any `ICode` whose demand increased on this operation, `liveConsumedStdQty > detail.CjdOrderQty`: **abort & rollback transaction** with `"Insufficient CJ5 quota on {CjNo} (Rel {RelNo}) for item {ICode}: total required {liveConsumed:n4} {StdUom} exceeds approved {detail.CjdOrderQty:n4} {StdUom}."`
         * Update `detail.CjdBalQty = PoOrderCalc.RoundQty(detail.CjdOrderQty - liveConsumedStdQty)` and `header.CjBalQty = details.Sum(x => x.CjdBalQty)`.
         * Persist via final `db.SaveChangesAsync` before `tx.CommitAsync`.
   * **Wire into ALL 7 PO Lifecycle Paths**:
     1. `SaveNewAsync` (locks new CJ keys → flushes PO → validates & stamps CJ balances).
     2. `UpdateAsync` (locks old ∪ new CJ keys → flushes PO sync → validates & stamps old ∪ new CJ balances).
     3. `ReviseAsync` (locks old ∪ new CJ keys → cancels old rev + adds new rev → flushes → validates & stamps old ∪ new CJ balances — zero double-deduction!).
     4. `CancelAsync` (locks old CJ keys → marks PO `CANCELLED` → flushes → recalculates & restores CJ balances).
     5. `DeleteAsync` (locks old CJ keys → removes PO → flushes → recalculates & restores CJ balances).
     6. `ForceCloseAsync` inside `ChangeStatusAsync` (locks PO's CJ keys → stamps `ForceClose` → flushes → recalculates CJ balances using `NetRecvStdQty`, releasing unreceived short-closed quota!).
     7. `ReopenAsync` inside `ChangeStatusAsync` (locks PO's CJ keys → validates cert active & quota sufficient for restored `PoQty` → stamps `Reopen` → recalculates CJ balances; rolls back cleanly if quota was already used by another PO!).

4. **Wire Optional `CustomsDocNo` (Customs K1 No.) in `IvGoodsReceiptService` & `PoInvoiceService`**:
   * Persist trimmed `CustomsDocNo` (`<= 50`) on GRN draft save/update and Purchase Invoice save/update.
   * When adding/matching GRN lines into `PoInvoice`, if `PoInvoice.CustomsDocNo` is blank and the matched `IvTrxBatch.CustomsDocNo` is populated, prefill `CustomsDocNo` for the clerk automatically (zero touch on `StockPostingCoordinator` or costing settlement).

---

### Phase 3 — CJ5 / Jadual C Inquiry & Dual JKDM Excel Report Service (`ErpWeb.Core`)

Create `ErpWeb.Core/Purchase/IPoCjReportService.cs`, `PoCjReportService.cs`, and `PoCjReportWorkbookBuilder.cs` (ClosedXML):

1. **Authorization & Cost Privacy:**
   * Enforces `AccessRights.CanAsync(MenuCodes.PurchaseCjReport, PermissionCodes.Access)` (and `PermissionCodes.Export` for workbook downloads).
   * Evaluates `CanViewCost = await AccessRights.CanAsync(MenuCodes.PurchaseCjReport, PermissionCodes.ViewCost) || await AccessRights.CanAsync(MenuCodes.PurchaseOrder, PermissionCodes.ViewCost)`. When `!CanViewCost`, all unit prices, MYR purchase values, and stock values are `null` / omitted in both UI DTOs and exported Excel cells (`purchase-transaction-ui` §12).
2. **Tab 1 Query — Quota & PO Commitment Summary (`GetQuotaSummaryAsync`)**:
   * Filters: `SearchText` (`CJNo`, `ICode`, `IDesc`, `HsCode`), `StatusFilter` (`ALL`, `ACTIVE`, `EXPIRING_30D`, `LOW_QUOTA_15PCT`, `EXPIRED`, `INACTIVE`), `ScheduleCode`, optional `CjNo`.
   * Returns KPI summary (`ActiveCertificates`, `ExpiringWithin30Days`, `LowQuotaLines`, `TotalRemainingChecks`) + per-line breakdown (`ApprovedQty`, `PoCommittedStdQty`, `GrnReceivedStdQty`, `RemainingStdQty`, `UtilizationPct`, `OverReceivedWarning`) + drill-down list of linked POs & GRNs/Invoices.
3. **Tab 2 Query & ClosedXML Exports — JKDM Compliance Statements (`GetJadualCStatementAsync`, `ExportJadualC01ExcelAsync`, `ExportClassicCj5ExcelAsync`)**:
   * **Period Picker with 1-Click MySST Quarterly Presets:** Automatically calculates 3-month quarters anchored from `POCJ.CjDtFrom` (`Q1`, `Q2`, `Q3`, `Q4`, or custom `DateFrom..DateTo`).
   * **Dynamic Company Header:** Reads `db.Companies.AsNoTracking()` for trusted `CompanyCode`: `LegalName ?? CompanyName`, `RegistrationNo`, `EInvSstNo` (SST Reg No.), and formatted company address — **zero hardcoded company names**.
   * **Inflow (Purchases / Imports) Resolution:**
     * Queries non-cancelled `PODetail` linked to `(CjNo, RelNo)` joined to posted Goods Receipts (`IvTrxBatch` / `IvTrxBatchDetail` where `TrxType == GoodsReceive && BatchStatus == POSTED`) and posted Purchase Invoices (`PoInvoice` / `PoInvoiceDetail` where `Status == POSTED`), falling back cleanly to PO data on the PO-commitment view.
     * Resolves **Document / K1 Reference** automatically in priority order:
       `Customs K1 No. (PoInvoice.CustomsDocNo ?? IvTrxBatch.CustomsDocNo)` + `Invoice No. (PoInvoice.InvNo ?? IvTrxBatchDetail.InvNo)` + `DO No. (PoInvoice.DoNo ?? IvTrxBatchDetail.DoNo)`.
     * Converts foreign-currency purchases to **MYR (`Nilai RM`)** using `PoInvoice.CurrRate` (or `IvTrxBatchDetail.Cost` in base currency).
   * **Utilization (Manufacturing / Scrap / Opening & Closing Stock) Resolution for `Jadual C-01` & `Borang C.J.5`:**
     * Queries posted `IvTrxHistories.AsNoTracking()` for the certificate's `ICode`s within `[DateFrom, DateTo]`:
       * **Opening Stock Qty & Value** as at `DateFrom` (via `IInventoryAsOfStockService` / ledger sum prior to `DateFrom`).
       * **Used in Manufacturing** = posted Production Material Issues ( minus Production Stock Returns) in `[DateFrom, DateTo]`.
       * **Scrap / Other Usage** = posted `Scrap`, `MiscIssue`, or direct RM sales/adjustments in `[DateFrom, DateTo]`.
       * **Closing Stock** = Opening + Receipts − Manufacturing Usage − Other Usage (reconciled against As-Of `DateTo`).
   * **Workbook 1 (`ExportJadualC01ExcelAsync`):** Landscape A4 formatted ClosedXML `.xlsx` matching JKDM **`Laporan CJ(P) Jadual C-01`** (Company & SST Header, Certificate No. & Effective Date, 10 official Bahasa Malaysia columns, totals row, and JKDM officer declaration & signature block).
   * **Workbook 2 (`ExportClassicCj5ExcelAsync`):** Landscape A4 formatted ClosedXML `.xlsx` matching classic 12-column **`Penyata Pembelian, Penggunaan Bahan Mentah / Komponen Bebas Dari Cukai Jualan (C.J.5)`** with all previously blank columns (`K1/Invois/DO`, `Kuantiti Digunakan`, `Sisa`, `Baki Dalam Stok`, `Jenis Barangan`, `Kuantiti Diluluskan`) accurately populated.

---

### Phase 4 — Blazor Server UI Screens & Smart PO Integration (`ErpWeb.UI`)

All Razor components MUST separate `.razor` / `.razor.cs` (`.razor.css` only when genuinely needed) and comply with `erp-inline-search-standard`, `erp-required-field-standard`, `erp-entry-footer-standard`, `erp-grid-row-actions-left`, `devexpress-popup-action-safety`, and `devexpress-blazor-editor-binding-safety`.

1. **Item Master CJ5 Flag (`ErpWeb.UI/Inventory/Masters/IvStockMasterEntry.razor` & `.razor.cs`)**:
   * In the Purchasing section/tab (and read-only View summary), add:
     * `Requires CJ5 / SST Exemption` (`DxCheckBox` `@bind-Checked="Model.CjItem"`).
     * `HS Tariff Code` (`DxTextBox` `@bind-Text="Model.HsCode"`, `MaxLength="20"`, `BindValueMode.OnInput`, hint `"Malaysian Customs HS Tariff Code for MySST Schedule C / K1 declarations"`).

2. **CJ5 / SST Exemption Master List (`ErpWeb.UI/Purchase/Masters/PoCjList.razor` & `.razor.cs`)**:
   * Route: `/purchase/cj-certificates`, `MenuAuthorize` = `MenuCodes.PurchaseCj`.
   * Hero KPI chip showing active certificates & expiring/low-quota alert count.
   * Toolbar search using canonical `iv-toolbar-row__search erp-inline-search` (`InputId="po-cj-list-search"`, `BindValueMode.OnInput`, icon-only `fa-magnifying-glass`, 400 ms debounce) + `FILTER` popup (`ShowFooter="true"`).
   * `CommonDataGridEx` (`GridKey="po-cj-list"`, `ShowSearchBox="false"`, `ShowFilterRow="false"`):
     * Left-anchored row actions (`VIEW`, `EDIT`).
     * Toolbar actions: `NEW`, `ACTIVATE`, `DEACTIVATE`, `DELETE` (with `DxPopup` confirmation `ShowFooter="true"`), `EXPORT`.
     * Columns: `CJ / Certificate No.`, `Rel`, `Schedule`, `Valid From`, `Valid To`, `Items`, `Approved Qty`, `Remaining Qty`, `Usage %`, `Status` (Active / Expiring / Expired / Inactive), `Remark`, Audit columns.

3. **CJ5 / SST Exemption Master Entry (`ErpWeb.UI/Purchase/Masters/PoCjEntry.razor`, `.razor.cs`, `.razor.css`)**:
   * Routes:
     * `@page "/purchase/cj-certificates/{Mode:regex(^(new|edit|view)$)}"`
     * `@page "/purchase/cj-certificates/{Mode:regex(^(new|edit|view)$)}/{RelNo:int}/{*CjNo}"` *(supports `/` inside Malaysian Customs reference numbers!)*.
   * Header form (`DxFormLayout` with `required-field` + trailing ` *` on `Certificate / CJ No. *`, `Release No. *`, `Schedule Type *`, `Effective From *`, `Effective To *`).
   * Approved Items `DxGrid` (`ColumnResizeMode.ColumnsContainer`, `TextWrapEnabled="false"`):
     * Left-fixed command column (`Edit`, `Delete` — hidden in View mode; `Delete` disabled with explanatory tooltip if `ConsumedQty > 0`).
     * Line editor `DxPopup` (`CloseOnOutsideClick="false"`, `ShowFooter="true"`): uses `IvStockMasterPicker` (`IncludeService=false`), auto-fills `IDesc`, `ApprovedUom` (`StdUom`), and `HsCode`; `Approved Qty *` (`DxSpinEdit`, `n4`, `required-field`) live-previews `Remaining Balance = ApprovedQty - ConsumedQty`.
     * Linked PO drill-down popup (`View POs`) per line so buyers can click straight to any consuming PO.
   * Sticky footer (`Cancel` / `Back`, `New Certificate`, `Save`) wired with `EntryPostSaveNoticeService` and discard-changes `DxPopup`.

4. **Smart CJ5 Picker on Purchase Order (`ErpWeb.UI/Purchase/Transactions/PoOrder.razor` & `.razor.cs`)**:
   * **Line Grid (`PoOrder.razor`):** Add compact `CJ5 Cert` column (`Width="145px"`, `MinWidth="130"`) showing `@line.CjDisplay` (e.g. `C1-W10-... (R1)`).
   * **Line Edit Popup (`PoOrder.razor` L857–873):**
     * Remove the raw `CJ no.`, `CJ line`, and `CJ rel` manual text/spin boxes.
     * Replace with one **CJ5 / Exemption cert.** `DxComboBox` (`Caption="@(PopupRequiresCj ? "CJ5 / Exemption cert. *" : "CJ5 / Exemption cert.")"`, `InputCssClass="@(PopupRequiresCj ? "required-field" : null)"`, `Value="@Popup.CjCompositeKey"`, `ValueChanged="@OnPopupCjSelected"`, `ValueExpression="@(() => Popup.CjCompositeKey)"`, `ClearButtonDisplayMode="Auto"`, disabled when `PopupLockedByReceipt` or non-stock/one-time line).
     * **Auto-Match on Item Selection & PR Import:**
       * When `OnPopupItemSelected` runs (or when `AddSelectedPrLines` imports PR lines): call `PoCjService.GetEligibleForPoLineAsync(...)`.
       * If `RequiresCj5 == true` and an active valid certificate has sufficient balance, auto-select the first FEFO certificate and auto-apply the 0% tax group (`DefaultZeroTaxGroupCode` or clear `TaxGroup` if current tax `> 0%`).
       * Render a compact live status banner directly beneath the selector:
         * When valid: `"Schedule C1 · Valid until 31/12/2026 · This line: 1,000.0000 KG · Available: 4,200.0000 / 10,000.0000 KG"`
         * When insufficient quota: alert text `"Line requires 5,000.0000 KG (Std UOM), which exceeds remaining CJ5 quota (4,200.0000 KG)."`
         * When `RequiresCj5 == true` and no active certificate exists: alert text `"This item requires a CJ5 / Schedule C certificate, but none is active for PO date {PoDate:dd/MM/yyyy}."`

5. **Optional Customs Form K1 Input on GRN & Purchase Invoice**:
   * `IvGoodsReceipt.razor` (`.cs`): Add optional `Customs K1 No.` (`DxTextBox` `@bind-Text="Header.CustomsDocNo"`, `MaxLength="50"`, `BindValueMode.OnInput`, `NullText="Optional Form K1 / import ref"`).
   * `PoInvoice.razor` (`.cs`): In the `References` group, add optional `Customs K1 no.` (`DxTextBox` `@bind-Text="Model.CustomsDocNo"`, `MaxLength="50"`, `BindValueMode.OnInput`, `NullText="Optional Form K1 / import ref"`).

6. **CJ5 / Jadual C Inquiry & Export Screen (`ErpWeb.UI/Purchase/Inquiry/PoCjReport.razor`, `.razor.cs`, `.razor.css`)**:
   * Route: `/purchase/inquiry/cj5-report`, `MenuAuthorize` = `MenuCodes.PurchaseCjReport`.
   * Hero header with 4 KPI chips: `Active Certs`, `Expiring ≤ 30d`, `Low Quota (< 15%)`, `Over-Received Alerts`.
   * Two tabs (`DxTabs`):
     * **Tab 1: `QUOTA & PO COMMITMENTS`** — Inline search (`erp-inline-search`) + Filter + `CommonDataGridEx` (`GridKey="po-cj-quota-report"`) + `Export Quota (.xlsx)` button + PO/GRN drill-down popup.
     * **Tab 2: `JKDM STATEMENT (JADUAL C-01 / BORANG C.J.5)`** — Certificate selector + Quick Quarter buttons (`Q1`, `Q2`, `Q3`, `Q4`, `Full Period`) + Date From / Date To + Preview Grid + **`Export Jadual C-01 (.xlsx)`** (Primary) and **`Export Classic CJ5 (.xlsx)`** (Secondary) buttons.

---

## 6. Adversarial Verification & Test Matrix (`ErpWeb.Tests`)

All new and existing tests MUST pass (`dotnet build ErpWeb.slnx` and targeted + full `dotnet test`).

### 6.1 Unit & Domain Service Tests
1. **`ErpWeb.Tests/Procurement/Master/PoCjServiceTests.cs`**:
   * Create/Edit/View certificate with slash in `CJNo` (e.g. `KE.JB(90)650/05-123` and 45-char MySST `C1-W10-...`).
   * Reject duplicate `ICode` on the same `(CJNo, RelNo)` and inverted dates (`CjDtFrom > CjDtTo`).
   * Edit `CjdOrderQty` when `300 KG` is already consumed on PO: changing `1000 → 1200` sets `CjdBalQty = 900` (delta-safe, never resets to `1200`); changing `1000 → 200` fails validation (`< 300`).
   * Delete guard: blocks hard-delete when referenced by any `PODetail` (even `CANCELLED`), allows deactivate/activate, allows hard-delete when unreferenced.
   * Tenant & branch isolation (`CompanyA/Branch1` cannot see, consume, or edit `CompanyB` or `Branch2` certificates).
2. **`ErpWeb.Tests/Procurement/Transaction/PoOrderCjQuotaServiceTests.cs`**:
   * Mandatory check: `IvStockMaster.CjItem == true` blocks PO save without `CjNo`; `PoVendorByItem.CjItem == false` overrides and allows save without `CjNo`; `PoVendorByItem.CjItem == true` enforces `CjNo` even when `IvStockMaster.CjItem == false`.
   * Standard UOM conversion: ordering `5 DRUM` (`PackSz = 200`, `StdUom = KG`) deducts `1,000 KG` (`PoQty`), NOT `5` (`PoPurQty`).
   * Strict over-balance & date-window block: `PoDate < CjDtFrom`, `PoDate > CjDtTo`, inactive cert, or `PoQty > AvailableStdQty` fails atomically.
   * 0% SST rule: `CjNo` with `10%` `TaxGroup` fails validation; `0%` or blank `TaxGroup` succeeds.
   * Full lifecycle round-trip:
     * `SaveNew (400 KG)` → `Bal = 600`
     * `Update (400 → 550 KG)` → `Bal = 450`
     * `Update swapping Cert-A to Cert-B` → `Cert-A Bal = 1000`, `Cert-B Bal = 450`
     * `Revise (Rel 1 → Rel 2, 550 → 500 KG)` → Rel 1 cancelled, `Cert-B Bal = 500` (**proves zero double-deduction!**)
     * Partial GRN (`300 KG` received) → locks `CjNo` on that line (cannot swap cert), then `ForceCloseAsync` → releases unreceived `200 KG` (`Cert-B Bal = 700`)!
     * Another PO consumes `650 KG` (`Cert-B Bal = 50`), then `ReopenAsync` on first PO (needs `200 KG`) → **blocked atomically** (`Insufficient CJ5 quota`)!
     * `CancelAsync` / `DeleteAsync` on unreceived PO → restores 100% balance.
3. **`ErpWeb.Tests/Procurement/Inquiry/PoCjReportServiceTests.cs`**:
   * Verifies `Jadual C-01` and `Classic Borang C.J.5` data aggregation (GRN/Invoice/K1 reference priority, Production consumption, Scrap, Opening/Closing stock reconciliation).
   * Verifies `ClosedXML` workbook generation (dynamic `Company` name/reg no./SST no., headers, row values, signatory block).
   * Verifies **`CanViewCost == false`** strips all price/MYR value columns from both DTOs and generated `.xlsx` bytes!

### 6.2 Mandatory SQL Server Concurrency Tests
4. **`ErpWeb.Tests/Procurement/Transaction/PoCjSqlServerConcurrencyTests.cs`** (`[LegacySqlScratchFact]`):
   * **Race 1 (Two Concurrent POs Competing for Last CJ5 Quota):** Certificate has `100 KG` remaining; `PO-A` (`80 KG`) and `PO-B` (`80 KG`) call `SaveNewAsync` simultaneously via `Task.WhenAll`. Verify **exactly one succeeds and one fails** with insufficient CJ5 quota, and persisted `POCJDetail.CJDBalQty == 20m` and `POCJ.CJBalQty == 20m`!
   * **Race 2 (Concurrent PO Save vs. CJ5 Master Quota Reduction):** `PO-A` (`80 KG`) and `PoCjService.SaveAsync` (reducing `CJDOrderQty` from `100` to `50`) run concurrently via `Task.WhenAll`. Verify **no SQL deadlock escapes unhandled** and final committed state never has `LiveConsumed > CJDOrderQty` or `CJDBalQty < 0`!
   * **Race 3 (Concurrent PO Reopen vs. New PO Competing for Released Force-Close Quota):** Verify `UPDLOCK, HOLDLOCK` prevents over-allocation on simultaneous Reopen + SaveNew.

### 6.3 Mandatory Repository Contract Tests
5. Run and pass:
   * `ServiceRegistrationTests` (including `IPoCjService` and `IPoCjReportService` added to `[Theory]`)
   * `MenuDeploymentParityTests`
   * `ErpInlineSearchContractTests`
   * `ErpRequiredFieldContractTests`
   * `DxPopupFooterContractTests`
   * `ErpFormLayoutContractTests`

---

## 7. Rollback Plan & Release Gates (GO / NO-GO)

### 7.1 Rollback Plan
* **Application Rollback:** Revert the feature commit(s); `MenuSyncService` automatically soft-disables `PO_CJ` and `PO_CJ_REPORT` when absent from `menus.xml`. All new DB columns (`POCJ.ScheduleCode`, `POCJDetail.HsCode`, `POCJDetail.ApprovedUom`, `IvStockMaster.CjItem`, `IvStockMaster.HsCode`, `POVendorByItem.CjItem`, `IvTrxBatch.CustomsDocNo`, `POInvoice.CustomsDocNo`) have safe defaults or `NULL`ability, and widened `CJNo nvarchar(50)` is backward-compatible with older binaries.

### 7.2 Hard Release Gates (NO-GO if any fails)
- [ ] `scripts/alter-po-cj-mysst.sql` and `scripts/init-po-cj-menu.sql` applied twice cleanly (idempotency verified).
- [ ] `dotnet build ErpWeb.slnx` succeeds with 0 errors.
- [ ] All unit tests, UI/Menu/DI contract tests, and SQL Server concurrency tests (`PoCjSqlServerConcurrencyTests` + `PoOrderSqlServerConcurrencyTests`) pass (report actual executed vs. skipped counts).
- [ ] Zero changes to `StockPostingCoordinator`, FIFO/WAC/Standard valuation, or WIP ledger verified via `git diff`.
- [ ] `CanViewCost == false` privacy verified on both `PoCjReport` UI and exported `.xlsx` workbooks.
