# Runtime DevExpress Report Templates (`Reports/`) & SQL Views

Support staff can maintain both **SQL Views** and **DevExpress XML `.repx` templates** without recompiling or restarting the application.

## 1. Folder Convention (Transaction Print Reports)

```text
Reports/
  {Module}/
    {DocType}/
      StandardReport.repx          # Available to ALL companies
      {CompanyCode}/
        CustomReport.repx          # Available ONLY to users logged into {CompanyCode}
```

## 2. SQL View Convention (Transaction Print Reports)

For every `(Module, DocType)`, the print endpoint checks for a matching SQL view first:

```text
dbo.vw_Rpt_{Module}_{DocType}
```

Examples:
- `Sales / Invoice` → `dbo.vw_Rpt_Sales_Invoice`
- `Sales / SalesOrder` → `dbo.vw_Rpt_Sales_SalesOrder`
- `Procurement / PurchaseOrder` → `dbo.vw_Rpt_Procurement_PurchaseOrder`
- `Inventory / GoodsReceipt` → `dbo.vw_Rpt_Inventory_GoodsReceipt`
- `Production / WorkOrder` → `dbo.vw_Rpt_Production_WorkOrder`
- `QA / QualityCase` → `dbo.vw_Rpt_QA_QualityCase`
- `SubCon / SendOut` → `dbo.vw_Rpt_SubCon_SendOut`

### Mandatory Columns in Every `dbo.vw_Rpt_*` View
1. `CompanyCode` (`NVARCHAR`) — always filtered server-side from the logged-in user
2. `BranchCode` (`NVARCHAR`) — always filtered server-side from the logged-in user
3. `DocumentNo` (`NVARCHAR`) — or `RecordId` (`BIGINT`) for ID-keyed transactions
4. `Revision` (`INT`) — required for revisioned documents (`SalesOrder`, `Quotation`, `PurchaseOrder`)
5. Optional `Line` or `LineNo` — used automatically for `ORDER BY`

**Any extra column added by support staff to `dbo.vw_Rpt_*` is immediately available in `.repx` expressions (e.g., `[MyCustomColumn]`) without changing C# or recompiling.**

If a `dbo.vw_Rpt_*` view does not exist yet in SQL Server, the engine automatically falls back to the built-in C# read-only data provider for that transaction.

## 3. Security Rules
- Only **XML-serialized `.repx`** files are accepted (legacy CodeDOM `.repx` files are rejected).
- Report scripts and embedded `SqlDataSource` connections are stripped/blocked at runtime; the server always queries views using parameterized tenant filters and binds the resulting `DataSet`.
- Keep this folder write-protected on the server (administrator/support access only).

---

## 4. Dynamic Reports Onboarding (`rpt_dynamic` & `Reports/Dynamic/`)

Dynamic Reports allow support to deploy reviewed read-only SQL Server views under schema `rpt_dynamic` and allow a `SYSTEM_ADMIN` to register them at `/admin/dynamic-reports` without rebuilding the application.

### 4.1 Database & Identity Setup
1. Apply `scripts/create-dynamic-reporting.sql` (creates `dbo.AdDynamicReport` and `CREATE SCHEMA rpt_dynamic AUTHORIZATION dbo;`).
2. Sync ERP menus (`Menus/menus.xml`), then run `scripts/create-dynamic-reporting-menu-applicability.sql` (adds `PRINT` applicability for the 7 `DYN_RPT_*` reader menus; never grants roles automatically).
3. Create a dedicated read-only SQL Server login/user targeting the same ERP database as `DefaultConnection` and configure `ConnectionStrings:DynamicReportingRead`.
   - Do **not** grant base-table `SELECT`, DML, or DDL to this login.
   - Because `rpt_dynamic` is owned by `dbo`, cross-schema ownership chaining permits `GRANT SELECT ON OBJECT::rpt_dynamic.<ViewName> TO [<ReadUser>];` without granting `SELECT` on underlying `dbo` tables.
4. Enable `Features:DynamicReports` (`true`) only after staging verification.

### 4.2 Scoped Sample View Contract
Every dynamic report view must live in `rpt_dynamic`, expose non-truncating Unicode `CompanyCode` and `BranchCode` columns (`nvarchar`/`nchar`, length ≥ 5), join tenant/branch keys throughout (including before any `GROUP BY`), and use `WITH SCHEMABINDING` where possible:

```sql
CREATE VIEW rpt_dynamic.vw_Dyn_Sales_OrderSummary
WITH SCHEMABINDING
AS
SELECT
    h.CompanyCode,
    h.BranchCode,
    h.SoNo          AS DocNo,
    h.SoDate        AS DocDate,
    h.CustCode,
    d.ICode         AS ItemCode,
    d.OrderQty      AS Qty,
    d.NetAmount     AS Amount,
    h.Status
FROM dbo.SaSo h
INNER JOIN dbo.SaSoDetail d
    ON d.CompanyCode = h.CompanyCode
   AND d.BranchCode  = h.BranchCode
   AND d.SoNo        = h.SoNo
   AND d.CustRel     = h.CustRel;
GO
GRANT SELECT ON OBJECT::rpt_dynamic.vw_Dyn_Sales_OrderSummary TO [erp_dyn_rpt_read];
GO
```

- **Upstream changes (`sp_refreshview`):** SQL Server does not automatically refresh `sys.views.modify_date` or `sys.columns` on non-schemabound views when upstream views/tables change. Always use `WITH SCHEMABINDING` where possible, or run `EXEC sp_refreshview N'rpt_dynamic.<ViewName>';` whenever an upstream object changes, then republish the report.
- **Supported SQL types:** `date`, `datetime`, `datetime2`, `smalldatetime`, `tinyint`, `smallint`, `int`, `bigint`, `decimal`/`numeric` (precision ≤ 28), `money`, `smallmoney`, bounded `char`/`varchar`/`nchar`/`nvarchar`, `bit`, `uniqueidentifier`. Unbounded `MAX`/LOB, binary, `xml`, spatial, and `sql_variant` columns are rejected at validation — remove or cast them in the adapter view.

### 4.3 Lookup Aliases & `PolicyJson`
- Automatic exact-alias lookups (for bounded text columns): `CustCode`/`CustomerCode`/`Header_CustCode` (`CUSTOMER`), `SuppCode`/`SupplierCode`/`VendorCode` (`SUPPLIER`), `ICode`/`ItemCode` (`STOCK_ITEM`), `WarehouseCode`/`WhCode` (`WAREHOUSE`), `Uom`/`UomCode` (`UOM`).
- Explicit overrides in `PolicyJson.columns.<ColumnName>.lookupKey` win over aliases. Supported keys include `CUSTOMER`, `SUPPLIER`, `STOCK_ITEM`, `PURCHASING_ITEM`, `WAREHOUSE`, `UOM`, `AD_LOOKUP:<MaintainableFamily>`, and registered status enums (`ENUM:DOCUMENT_STATUS`, `ENUM:WO_STATUS`, `ENUM:APPROVAL_STATUS`, `ENUM:QA_STATUS`, `ENUM:EINVOICE_STATUS`).
- Unmapped bounded text columns with declared width ≤ 128 characters receive debounced, scoped `DISTINCT TOP (51)` prefix suggestions (50-result cap, 5s timeout, 2-slot suggestion gate).
- **Approval & source permission review:** `PolicyJson.sourceGrants` must list every source ERP leaf menu (`ACCESS` plus `VIEW_PRICE`, `VIEW_COST`, `VIEW_PROFIT`, and `requiresPriceClaim` where applicable). Views that cannot preserve source row-level restrictions (such as `SelfViewEdit`) must not be published in the general reader catalogue.
- **Row ordering:** Configure `PolicyJson.sort` (or REPX sorting) whenever row order is contractual. Views without an explicit sort have non-deterministic ordering between grid preview and re-queried PDF.

### 4.4 Optional Company REPX Layout
Deploy company-specific XML `.repx` templates (bound to flat single table `Lines`) under:

```text
Reports/Dynamic/{CompanyCode}/{ReportId}/{ReportFile}.repx
```

- Files must be read-only for the ERP worker process, with no symlinks/reparse points in any directory segment or file.
- Changing a view or `.repx` invalidates the SHA-256 `ApprovedSourceStamp` and fails closed until republished.

### 4.5 Limits, Maintenance & Rollback
- **Limits:** max 100 columns, max 8 KiB declared row width, max 100 filter fields, max 32 KiB policy/filter JSON, max 2,000 returned rows (over-limit asks operator to refine filters; 0 rows shows empty grid preview and blocks PDF), 30s query timeout, 4 concurrent full runs, 2 concurrent suggestion queries.
- **Safe change procedure:** Disable the report in `/admin/dynamic-reports` → deploy view (`sp_refreshview` if needed) / `.repx` → Validate Draft → Publish.
- **Emergency rollback:** Disable the affected report or set `Features:DynamicReports` to `false` and restart. Definitions are preserved for repair and no business data is modified.
