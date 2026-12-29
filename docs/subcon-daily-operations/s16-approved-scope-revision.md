# Rev 2 S16 - approved scope revision

Date: 2026-12-29 (Malaysia)
Branch: feat/subcon-daily-operations-rev2

## Decision

The user approved the recommendation to handle WAC receipt corrections in latest-first order where the existing costing engine allows them ("continue with u suggestion"). This is a narrow revision of S16, not permission to change the shared costing/quantity framework, merge, deploy, or begin Wave 2.

Original S16 required reversing an earlier partial receive-back while a later one was still posted, followed by exact repost. The current WAC replay guard rejects the tested cross-custody-transfer shape. The original failed test evidence is retained in wave-1-evidence.md and the earlier TRX files.

## Revised acceptance

- In the original changed-UOM fixture, two posted receive-backs of 40 EA and 30 EA must restore the original dispatch's total 70 EA based on its sealed conversion, not the new UOM master.
- Attempting the unsupported earlier rollback must be refused by the existing engine, with no change to physical stock, custody quantity, carrying value, posting roots, valuation facts, Subcon posting links, document status or returned quantity. Preserve the original error and append actionable latest-first advice.
- Where the existing engine permits it, reverse the later receipt first, then the earlier receipt. Both must pass all existing permissions, stock availability, reservations, QA, date/period and inventory posting controls. Do not automate cascading reversal or bypass rejected transactions.
- Repost in original order using sealed base-quantity evidence; verify each step's stock, custody and value and the final returned quantity. Existing cancellation correction remains available for eligible reversed drafts under its existing authorization/audit controls.
- The evidence applies to the tested fixture and existing supported cases only. Other dependency chains remain subject to engine refusal; escalate to a supervisor and a separately approved costing assessment if latest-first correction is still blocked.

No shared costing, quantity, balance, replay, UOM, production or QA source change is authorized. Do not introduce any blanket restriction on supported rollback paths. Real SQL Server verification and Wave 1 acceptance remain mandatory before Wave 2.
