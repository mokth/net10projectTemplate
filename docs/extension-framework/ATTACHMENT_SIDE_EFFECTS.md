# Gate 0 PO attachment side effects

Source traced and focused real-service SQL/filesystem fault probes PASS in the owned local scratch run. Full PoOrderService save/rejection/approval/sourcing integration remains NOT RUN. No production change.

| Current stage | Database effect | Filesystem effect | Failure contract |
|---|---|---|---|
| Draft upload | Temporary `PoAttachFile` rows owned by user/company/branch | Temporary folder | Separate lifecycle from PO transaction |
| PO new validation rejects | Owning PO transaction rolls back; many branches call `DiscardDraftSafeAsync` | Attachment service may delete temporary files/folder | Rejected save does NOT imply zero temporary attachment changes |
| DiscardDraftAsync (`PoOrderAttachmentService.cs:140`) | Creates its OWN context; selects temp doc ID + trusted company/branch + CreatedBy, removes rows, SaveChanges:175 | Calls DeletePhysicalForDocAsync then folder cleanup | Not rolled back by PO rollback. DB delete may commit while filesystem delete later fails/logs. Preserve and document this window. |
| Accepted PO new | `StampAttachDocIdsInDbAsync` reassigns temp rows to real PO within owning PO transaction before commit | No atomic filesystem move inside SQL transaction | Failed transaction restores DB ownership; new-save cleanup then may remove temp rows/files |
| Postcommit `MoveDraftSafeAsync` | PO already committed | Moves source files to permanent folder with per-file catches/logs | A move failure cannot roll back committed PO; may leave stranded temp files needing support reconciliation |
| PO edit/revise fails core validation | SaveExistingAsync rolls back | Do not assume DiscardDraftSafeAsync runs on all edit errors | Preserve each existing path rather than impose new-save policy globally |

A future custom validation rejection in SaveNewCore must use an explicitly approved existing failure path after rollback. Validate before permanent attachment stamp/numbering. Do not call cleanup after commit or move files before commit. Audit temp deletion separately from rejected business mutation; avoid claiming all rejection effects roll back.

Remaining scratch-DB tests: upload temp file -> forced rule failure -> no PO/number/PR allocation/permanent reassign, observe intended temp deletion; same on sourced PO hook rejection; simulated DB delete failure, physical delete failure, move failure after commit, cancellation and restart reconciliation. Inspect warning logs and actual rows/file locations. These are mandatory Gate 0/Gate 3 evidence, not satisfied by the isolated read-counter fixture.

Verified local run: actual DiscardDraftAsync/MoveDraftToPoAsync passed temporary cleanup, SQL delete failure, locked physical deletion after DB commit and failed postcommit move/retry checks. Owner rollback/permanent stamping were synthetic fixtures. See evidence/local-sql-verified.json; this does not prove the full PO transaction path or authorize new hooks.
