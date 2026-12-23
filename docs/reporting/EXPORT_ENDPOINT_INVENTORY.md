# Export endpoint inventory - main

Baseline commit: 56d1d866a40a99daa3af55b99ae838e32ccf7532

Classification: **KEEP AS-IS** for all 19 existing map-extension files (67 literal GET routes). Each file remains the source of menu/action/filter/workbook semantics. Future reporting providers may reuse authorized underlying services, not replace endpoints.

| Source file | GET routes | ErpAccess uses | Classification |
|---|---|---:|---|
| `ErpWeb/Inventory/IvBalanceLotExportEndpoints.cs` | /inventory/balance-by-lot/export | 1 | KEEP AS-IS |
| `ErpWeb/Inventory/IvStockAlertsExportEndpoints.cs` | /inventory/stock-alerts/export | 1 | KEEP AS-IS |
| `ErpWeb/Inventory/IvStockCardExportEndpoints.cs` | /inventory/stock-card/export | 1 | KEEP AS-IS |
| `ErpWeb/Inventory/IvStockCountVarianceExportEndpoints.cs` | /inventory/stock-count-variance/export | 1 | KEEP AS-IS |
| `ErpWeb/Inventory/IvStockMasterExportEndpoints.cs` | /inventory/items/export | 1 | KEEP AS-IS |
| `ErpWeb/Inventory/IvStockSummaryExportEndpoints.cs` | /inventory/stock-summary/export | 1 | KEEP AS-IS |
| `ErpWeb/Inventory/IvStockValueExportEndpoints.cs` | /inventory/valuation/export | 1 | KEEP AS-IS |
| `ErpWeb/Inventory/IvTrxInquiryExportEndpoints.cs` | /inventory/trx-inquiry/export | 1 | KEEP AS-IS |
| `ErpWeb/Purchase/PoInquiryExportEndpoints.cs` | /purchase/inquiry/po-outstanding/export<br>/purchase/inquiry/pr-status/export<br>/purchase/inquiry/supplier/export<br>/purchase/inquiry/supplier-history/export<br>/purchase/inquiry/invoices/export<br>/purchase/inquiry/cdn/export<br>/purchase/inquiry/document-relationship/export<br>/purchase/inquiry/einvoice/export<br>/purchase/inquiry/einvoice-reconciliation/export<br>/purchase/inquiry/price-history/export<br>/purchase/inquiry/matching/export<br>/purchase/inquiry/delivery-performance/export<br>/purchase/inquiry/delivery-performance/summary/export<br>/purchase/inquiry/workbench/pr-export<br>/purchase/inquiry/workbench/overdue-export<br>/purchase/inquiry/workbench/due-export<br>/purchase/inquiry/workbench/rni-export | 17 | KEEP AS-IS |
| `ErpWeb/Purchase/PoMasterRefExportEndpoints.cs` | /purchase/buyers/export<br>/purchase/buying-terms/export<br>/purchase/categories/export<br>/purchase/authorised/export<br>/purchase/items/export | 5 | KEEP AS-IS |
| `ErpWeb/Purchase/PoSupplierExportEndpoints.cs` | /purchase/suppliers/export | 1 | KEEP AS-IS |
| `ErpWeb/Quality/QaInquiryExportEndpoints.cs` | /quality/inquiry/export | 1 | KEEP AS-IS |
| `ErpWeb/Sales/SaAnalysisExportEndpoints.cs` | /sales/analysis/summary/export<br>/sales/analysis/attainment/export<br>/sales/analysis/qt-conversion/export<br>/sales/analysis/by-item/export<br>/sales/analysis/by-category/export<br>/sales/analysis/by-warehouse/export | 6 | KEEP AS-IS |
| `ErpWeb/Sales/SaCustExportEndpoints.cs` | /sales/customers/export | 1 | KEEP AS-IS |
| `ErpWeb/Sales/SaInquiryExportEndpoints.cs` | /sales/inquiry/customer/export<br>/sales/inquiry/customer-history/export<br>/sales/inquiry/qt-status/export<br>/sales/inquiry/so-outstanding/export<br>/sales/inquiry/do-status/export<br>/sales/inquiry/document-relationship/export<br>/sales/inquiry/cdn/export<br>/sales/inquiry/einvoice/export<br>/sales/inquiry/einvoice-reconciliation/export<br>/sales/inquiry/invoice/export<br>/sales/inquiry/so-transactions/export<br>/sales/inquiry/price-history/export<br>/sales/monitor/so-ageing/export<br>/sales/monitor/delivered-not-fully-invoiced/export<br>/sales/monitor/quotation-expiry/export<br>/sales/monitor/einvoice-action/export | 16 | KEEP AS-IS |
| `ErpWeb/Sales/SaItemFamilyExportEndpoints.cs` | /sales/price-groups/export<br>/sales/price-groups/prices/export<br>/sales/customer-items/export<br>/sales/item-discounts/export | 4 | KEEP AS-IS |
| `ErpWeb/Sales/SaMasterRefExportEndpoints.cs` | /sales/customer-sub-groups/export<br>/sales/ship-vias/export<br>/sales/so-types/export<br>/sales/comments/export<br>/sales/shipping-lead-time/export<br>/sales/lmw/export | 6 | KEEP AS-IS |
| `ErpWeb/Sales/SaPriceChangeHistoryExportEndpoints.cs` | /sales/inquiry/price-change-history/export | 1 | KEEP AS-IS |
| `ErpWeb/Sales/SaPriceMaintenanceExportEndpoints.cs` | /sales/pricing/review/export | 1 | KEEP AS-IS |
