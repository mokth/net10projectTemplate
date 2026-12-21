# Runtime DevExpress Report Templates (`Reports/`) & SQL Views

Support staff can maintain both **SQL Views** and **DevExpress XML `.repx` templates** without recompiling or restarting the application.

## 1. Folder Convention

```text
Reports/
  {Module}/
    {DocType}/
      StandardReport.repx          # Available to ALL companies
      {CompanyCode}/
        CustomReport.repx          # Available ONLY to users logged into {CompanyCode}
```

## 2. SQL View Convention (Preferred Data Source — No Recompile Needed)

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
- Report scripts and embedded `SqlDataSource` connections are stripped/blocked at runtime; the server always queries `dbo.vw_Rpt_*` using parameterized tenant filters and binds the resulting `DataSet`.
- Keep this folder write-protected on the server (administrator/support access only).
