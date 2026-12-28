# Central Report Designer - UI UAT (2026-12-26)

## Result

**PASS: actual built-in editor in a real Chrome browser with synthetic data. Full authenticated ERP end-to-end acceptance is pending.**

- All **35 registered transaction layouts** and **one synthetic dynamic layout** opened and rendered a DevExpress PDF.
- Invoice and PO each passed 14 targeted UI checks: original controls, adding a label, pointer drag, undo, font editing, adding/removing a line, adding an approved company field, invalid position rejection, column-header selection, protected-control removal prevention, permitted caption, PDF creation and unsaved-edits confirmation.
- Exactly **65 browser assertions** passed (28 targeted assertions + target count + 36 report smoke checks).
- Both edited sample PDFs contained "Thank you", "Product Code" and the server-owned "SAMPLE / DESIGN PREVIEW" marking on text extraction.
- The editor, its CSS and JS were copied byte-for-byte from the current ERP sources; the standalone host directly compiled the current layout codec and DevExpress layout builder. The standalone build had zero warnings/errors.
- The standalone host supplies synthetic sample data and a minimal parent, not the real Report Centre persistence and permission facade. There were no ERP database writes.

Evidence: artifacts/reporting-phase0-current/editor-ui-uat/combined-uat.log, pilots-pass.log, inv-editor.png, po-editor.png, inv-sample.pdf, po-sample.pdf, inv-sample.txt, po-sample.txt.

## Not yet accepted

- Actual ERP sign-in, menu visibility, company/branch permissions.
- Draft persistence/reopen after refresh, immutable publication, default assignment, retire/restore.
- Actual transaction Print dialog selecting a custom version and rendering current ERP document data.
- Dynamic reporting live SQL source and permission enforcement.

SQL Express was not reachable from the agent session. The SQL installation and any ERPWeb writes were not performed. Initial full-ERP builds were blocked by concurrent Sales Analysis source changes. Two prerequisite compile-only corrections were made: missing menu namespace import in Sales Inquiry and a PoCj overload of the existing non-SQL row-version helper; neither changes quantity/cost calculation or SQL posting behavior.

Further build-only corrections: added the already-referenced nullable Uom property to SaSalesDetailRow and matched the read-only sales-representative lookups to the actual SrepCode/SrepName entity properties. No calculation or persistence changes were made. The second SQL preflight using shared memory returned access denied (error 5).

Final compilation status: the Core project compiled successfully after the prerequisite corrections. The UI/host build is not complete. The latest 14 UI compilation errors are outside reporting, in PoApprovalInbox, PoCjList, PoSourcingWorkbench and SaPriceInfoDialog. A separate Supplier Price List partial-class base mismatch was corrected via @inherits PageBase. No reporting errors appeared in this compile. See artifacts/reporting-phase0-current/report-centre-final-ui-compile.log.

Continuation: Core compiled, UI build succeeded (14 warnings, 0 errors), and host build succeeded (1 warning, 0 errors). Additional prerequisite changes were limited to Razor popup context names, missing Inventory namespace import, the actual existing supplier PayCode mapping, explicit tuple element names, and two Sales CSV syntax/variable-name fixes. No report data, transaction posting, costing, or quantity formulas changed. SQL authentication read-only preflight against local SQLEXPRESS/ERPWeb also failed to locate the instance. No SQL or ERPWeb writes performed. The local-only launcher scripts/Start-CentralReportDesigner-Uat.ps1 and .cmd are ready; actual authenticated UAT remains blocked.

2026-12-27: The agent session still cannot locate local SQLEXPRESS; the actual local Report Centre URL returned connection refused. Added scripts/Setup-CentralReportDesigner-Uat.cmd and .ps1 for an explicit, user-run local reporting-only install, existing menu synchronization, permission applicability and ERP launch. The script was parsed successfully, but not executed because it requires the user to confirm installation and connect from the normal Windows session. No database changes.
