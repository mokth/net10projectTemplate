# Gate 0 UI reuse decision

Measured current sources (see evidence/source-sizes.json) are large: do not treat three SO copies as low maintenance. The attached plan's old '900-line' shorthand is not reliable; current SO code-behind is 1,953 lines and PO 1,670.

| Customer difference | Smallest suitable approach | Preservation requirement |
|---|---|---|
| Notice, read-only customer summary, small extra panel | Bounded typed component slot on standard page | Slot contract in Abstractions/UI, host resolves component; no UI -> Host/RCL reference; guard before component instantiation |
| Label/visibility/input ordering with same document lifecycle | Shared thin configurable entry wrapper if feasible | Same standard toolbar, EntryActionFooter, grid, lookup, confirmation, status/permission and navigation semantics |
| Materially different full workflow | Full RCL page only after documented parity matrix | Existing SO/PO service interfaces remain sole persistence/transaction owners; maintain all modes, rowversion, dirty-state, source import, approval, attachments, audit and return links |

Prefer slot-first for A/B/C until concrete differences justify full pages. Candidate reusable existing UI: Common data grids/column policies, transaction footer/toolbars, smart reference lookups, PageNavigationGuard, validation ordering, AppNavigation, DocumentReturnNavigation, existing confirmation/attachment components. Components still require explicit stable typed contracts and dependency review; accessing private page members through reflection is not acceptable reuse.

The prototype displays one small group-specific notice with scoped CSS and routes. It intentionally does not clone SaSo/PoOrder or implement customer business fields, writable invoice UI or intercompany orchestration. UI-facing ERP wording/layout is unchanged. DevExpress UI changes are later gates, requiring their current module UI standards.
