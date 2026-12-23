# Reporting role policy

User correction supersedes the earlier pilot-only admin-denial and EXPORT-for-print rules.

- Transaction Print uses the existing IAccessRightService: ACCESS + PRINT on the exact menu. Monetary reports additionally respect the built-in VIEW_PRICE (Invoice) or VIEW_COST (PO) action.
- ADMIN/SYSTEM_ADMIN follow AccessRightService's existing behavior. Reporting has no separate admin blacklist or alternate role system.
- EXPORT is not a prerequisite for printing. Browser Print inherently permits saving a PDF.
- Active identity, live security-state validation, trusted company/branch, password-change restrictions, document read/status/revision checks, freshness and durable audit remain enforced. Global user claim changes still invalidate stale sessions through AuthSecurityStateValidator.
- Report Management uses the existing per-report REPORT_* permissions through the same service, including its standard admin behavior.
- Shared grid toolbar puts the optional document Print action in the same toolbar immediately after DELETE. No standalone row above the toolbar. Unsupported report codes remain unavailable until their real source/layout handler exists.

No role or user grants are added automatically by this correction. Existing local development grants remain ordinary role mappings.
