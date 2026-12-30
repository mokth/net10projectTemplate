# Subcontracting PO - reference and GRN separation stage

**Status: implementation under verification; not approved for deployment or integration.**

## Implemented scope
- Reuse the existing nullable POOrder.POType column. New explicit SUBCON orders are subcontracting-only; null/other legacy types continue normal purchase behavior. Type is fixed after initial save; copy is a new document, and revisions preserve it.
- Subcon Send for Processing and draft-only Assembly use a paged PO line selector with supplier, order quantity and due date. The selected PO number/revision/line is persisted on the existing dispatch/job fields. PO references remain optional.
- Keep exact tenant/branch, supplier, latest revision, eligible status, positive line balance and approval checks; revalidate under existing PO revision-set and approval locks on draft save and live dispatch post.
- Normal GRN and non-stock GRN exclude explicit SUBCON POs from selection and refuse direct draft/post attempts. Incoming pre-GRN QA excludes the same classification. Existing rollback paths are not blocked by a new classification check.
- Receipt/return-material entries show the inherited PO number from their source dispatch, not a second mutable PO reference.
- Referenced SUBCON PO commercial edits/revision/cancel/delete/force-close/reopen are locked in this intermediate stage. Non-reference normal orders retain prior behavior.
- Restrict SUBCON PO lines to indirect purchasing items or SERVICE items; no normal PR/CJ5 linkage. The current financial stage does not consume these lines automatically.

## Explicitly NOT implemented in this stage
A PO line is a service purchase quantity, not a material movement quantity. Multiple materials/UOMs and lump-sum jobs cannot safely be summed into billable output. This stage therefore records a commercial reference only and leaves all PO received/invoiced balances untouched. Regular Purchase Invoice excludes SUBCON references and refuses direct matching until a dedicated service-fulfilment and invoice integration is accepted. Do not create fake GRNs or bypass the immutable costing settlement. The current user-visible warnings describe this restriction. Assembly is still draft-only.

Before production activation, determine the intended fee accounting treatment (expense-only first or separate capitalization review), define explicit chargeable service quantities, and implement independent PO completion and invoice-allocation evidence with atomic posting/rollback, partial receipts, concurrent claims, and downstream invoice guards. No modifications to shared valuation/FIFO/standard/WAC calculations are authorized. Review existing customer data for any previously populated POType=SUBCON rows before deployment; no customer database script was run.

## Tests
Use the non-SQL Subcon/PO/GRN/QA tests and the dedicated disposable SQL launcher Run-SubconPoSqlConcurrency.cmd. It uses ERPWEB_Subcon_Test_POReference, never a customer catalog. The test includes a linked PO partial receipt/rollback without commercial balance writes and a PO status change racing entry save. Browser UAT and real SQL evidence remain mandatory before integration.

### Local regression evidence — 2026-12-30
- Build and filtered non-SQL regression completed successfully: 373 passed, 2 skipped, 0 failed (375 total; 1m 53s test duration).
- Filter: `(Category=Subcon|Category=PurchaseOrder|FullyQualifiedName~Subcon_po_|FullyQualifiedName~Stale_grn_draft_for_subcon_po|FullyQualifiedName~QaCaseEntryPurchaseOrderTests|FullyQualifiedName~QaPhase1GoodsReceiptCertificationTests)&Category!=SqlServer`.
- `git diff --check`: clean. Real SQL Server execution and browser UAT have not been verified in this session; no deployment or Git commit has been performed.
