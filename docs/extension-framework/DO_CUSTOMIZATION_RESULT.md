# DO customization support — 18 December 2026

## Delivered

Owner asked for DO customization after Gate 6. The implementation extends the existing SO/PO/Invoice guarded presentation mechanism to the existing Sales Delivery Order menu (SA_DO). No alternate transaction owner exists. See [DO_CUSTOMIZATION_DESIGN.md](DO_CUSTOMIZATION_DESIGN.md).

| Component | Result |
|---|---|
| Standard DO list | SaDoList, canonical /sales/delivery-orders |
| Standard DO entry | SaDo, new/edit/view with exact DoNo, no revision |
| Company A | DeliveryOrder_CompAList.razor / DeliveryOrder_CompA.razor |
| Company B | DeliveryOrder_CompBList.razor / DeliveryOrder_CompB.razor |
| Company C | DeliveryOrder_CompCList.razor / DeliveryOrder_CompC.razor |
| Binding | Independent LIST and ENTRY company/branch choices; no binding means Standard; mandatory unavailable custom binding fails closed |
| Package | Single GroupABC.Customization RCL, 26 page descriptors (six new DO) |
| Database | No new SQL, no schema/entity changes, no changes to existing SQL scripts |

The examples wrap the standard page, not a full copy or new DO business implementation. They allow customer-specific presentation around the host-owned page. Actual bespoke layouts, additional fields, validation rules, custom posting/rollback, intercompany and data transfer are outside this request. No change to SO/DO/invoice linkage, stock allocation, costing, FIFO, WIP, month-end controls or service transactions. No deployment or activation was performed.

## Future use after release acceptance

1. Edit the appropriate files under GroupABC.Customization, or register a reviewed new presentation descriptor while respecting the package page limit and exact menu/screen allowlist. Preserve ChildContent and the host-owned service and permission boundary. Do not add route attributes, direct database calls or alternate posting.
2. Build/publish the GroupABC package together with the corresponding host release. Use the existing installation and seven foundation SQL scripts if they have not already been applied. DO support requires no extra SQL.
3. Generate and independently review the manifest for the actual publish DLL, embedded page metadata and package version. This is a development candidate at 1.0.0; if that version has ever been approved or deployed with other bytes, allocate a new version as part of controlled release, not an in-place replacement.
4. After the held SQL/browser/IIS acceptance and deployment approval, an explicitly authorized Extension Management administrator selects the correct company, approves the release, enables the package for that company, then selects Delivery order LIST and ENTRY in Commercial page bindings. Set Company scope or a specific branch. Select Standard for the standard page, or reset a branch binding to inherit company policy. Check health before use.
5. Test the complete SO → partial DO → stock allocation → POST → partial invoice → downstream rollback blocking and eligible rollback/repost. Use isolated non-production SQL, test access denial, branch switching, direct link and query bootstrap, then inspect unchanged stock and cost results. Do not activate in production during the hold.

## Verification

- Initial prior compiled baseline: 277 passed, 0 failed, 7 SQL-only skips; do-custom-baseline-tests.log.
- Full candidate Release solution build: 0 errors, 149 warnings on incremental corrected build; do-custom-build-final.log. One earlier test-only signature compilation error was corrected. Existing warnings remain.
- Candidate regression filter (Extension or SaDoServiceTests): 291 passed, 0 failed, 7 SQL-only skips; 14 additional successful cases compared with baseline. Includes strict denied bootstrap, stale route, A/B/C and unbound companies, wrong tenant, branch override, exact lot/rowversion and revocation. do-custom-final-tests.log and test-results/do-custom-final.trx.
- 1,590 protected Core, Model and scripts input hashes: zero differences against baseline; evidence/do-custom-protected-diff.txt.
- Independent Standard and GroupABC local publish, isolation/shared binary layout, fixture exclusion and restoration of default Standard graph: PASS. Four concurrent shared UI edits occurred (CommonDataGridEx, SmartLookupState, SaPriceInfoDialog, SaSo); preserved. Initial exact test/publish UI hash differed; rebuilt test project against the published snapshot (0 errors, 0 warnings). Exact match of all five shared assemblies and GroupABC test/group DLL verified. GroupABC excluded from Standard. Manifest contains 26 total pages including six DO, manifest self-compatibility check PASS. This self-check is not independent release approval.
- Final matched-binary regression and last source inventory comparison recorded below.

Local output root: see evidence/do-custom-publish-root.txt. Publish reproducibility script: Run-DO-Customization-PublishProof.ps1. Proof files in that output root: layout-proof.json, test-shared-hashes.json, manifest-proof.json, manifest-compatibility-self.json.

**Still held:** actual SQL Server transaction scenarios (seven opt-in prior SQL tests skipped), interactive browser parity and IIS acceptance, independent release review and any live customer activation. Gate 5C and intercompany remain deferred. Never interpret this local result as authorization for live posting or production rollout.

## Final matched-binary result

291 passed / 0 failed / 7 held SQL skips, 298 total. Evidence: do-custom-resume-final-tests.log and test-results/do-custom-resume-final.trx. Final source inventory: 2,793 pinned scoped inputs, zero post-test drift. Summary: evidence/do-custom-summary.json.
