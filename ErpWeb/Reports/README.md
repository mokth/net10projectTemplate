# Runtime DevExpress Report Templates (`Reports/`)

Place XML-serialized DevExpress `.repx` report templates in this directory tree.
New `.repx` files are discovered immediately at runtime without recompiling or restarting the application.

## Folder Convention

```text
Reports/
  {Module}/
    {DocType}/
      StandardReport.repx          # Available to ALL companies
      {CompanyCode}/
        CustomReport.repx          # Available ONLY to users logged into {CompanyCode}
```

Example for Sales Invoice:
- `Reports/Sales/Invoice/Invoice.repx` -> listed for every company as **Invoice (Standard)**
- `Reports/Sales/Invoice/COMPA/InvoiceA.repx` -> listed only for `COMPA` as **InvoiceA (Company: COMPA)**

## Supported Modules & DocTypes

- **Inventory:** `GoodsReceipt`, `MiscIssue`, `MiscReceipt`, `Scrap`, `StockAdjustment`, `StockCount`, `StockReturn`, `StockTransfer`, `VendorReturn`
- **Sales:** `Quotation`, `SalesOrder`, `DeliveryRequest`, `DeliveryOrder`, `Invoice`, `CreditNote`, `DebitNote`
- **Procurement:** `PurchaseRequisition`, `PurchaseOrder`, `PurchaseInvoice`, `PurchaseCreditNote`, `PurchaseDebitNote`, `SelfBilledInvoice`, `SelfBilledCreditNote`, `SelfBilledDebitNote`, `Sourcing`
- **Production:** `WorkOrder`, `MaterialIssue`, `DailyProduction`, `FinishedGoodReceipt`, `WorkOrderTransfer`, `StockReturn`, `StockAdjustment`
- **QA:** `QualityCase`
- **SubCon:** `SendOut`, `ReceiveBack`

## Security Rules

- Only **XML-serialized `.repx`** files are accepted (legacy CodeDOM `.repx` files are rejected).
- Report scripts and embedded `SqlDataSource` connections are stripped/blocked at runtime; the server always binds its own authorized read-only `DataSet`.
- Keep this folder write-protected on the server (administrator/deployment access only).
