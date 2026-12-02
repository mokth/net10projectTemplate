# Productionv2 Backdated Replay — SQL Server Benchmark Baseline

> **Updated 2 December 2026:** Re-instrumented `BranchStockTransactionLock` first-acquisition timing and full transaction lock-hold duration (`BranchStockTransactionLock.Observe` + `DbTransactionInterceptor`), upgraded `scripts/testing/ReplayBenchmark` to fail strictly on missing Showplan XML or any `Table Scan` / `Clustered Index Scan` / nonclustered `Index Scan` (and to capture and verify actual EF-generated `SELECT` SQL plans for `WAC-100`, `FIFO-100`, and `STD-100`), fixed three performance defects uncovered during validation, and re-ran the full 5M-row disposable `.\SQLEXPRESS` benchmark. These results validate the measured Inventory `MR` replay workloads under synthetic 5M-row background volume; they do **not** certify unmeasured cross-module dependent routes (Procurement/Production/Sales/QA) or production enablement. Retain the existing **100-event** online affected-tail limit, **15,000 ms** `sp_getapplock` timeout, and `OpenPeriodBackdatedReplayEnabled = false` default.

## Fixes Landed Before This Baseline (2 December 2026)

1. **WAC interleaved-receipt N+1 batching (`StockReplayWacTailRepricingWriter.cs`):** Fixed `AppendTailAsync` so ordinary fixed-value receipts (`MR`/`GR`, with no Sales/Production return dependency) no longer flush `pendingIssues` prematurely. Alternating `MR`/`MI` tails now batch all outbound issues into a single `StockReplayWacIssueRepricingWriter.AppendManyAsync` call, dropping `WAC-100` public E2E query count from **815** to **191** (`WAC-10` = `189`, `WAC-50` = `190`, `WAC-100` = `191`).
2. **FIFO tail projection allocation (`StockReplayFifoLayerAllocator.cs`, `StockReplayFifoTailProjector.cs`):** Replaced per-issue `O(L)` array cloning, dictionary rebuilds, and re-sorting in `StockReplayFifoTailProjector.Replay` with an internal sorted-index cursor (`StockReplayFifoReplayCursor`) preserving identical validation, allocation, conservation, and `FinalLayers` ordering. `FIFO-10K` planning dropped from **13,794.7 ms / 6,484.77 MB** (2026-11-27 baseline) to **1,270.6 ms / 568.51 MB** (**~10.9× faster, 11.4× less memory**).
3. **`StockValuationFact` reversal lookup full-table scan (`StockReplayValuationGenerationResolver.cs`, `StockReplayFifoActiveLayerReader.cs`):** Strict captured-EF Showplan verification caught SQL Server falling back to a full `Clustered Index Scan` on `PK_StockValuationFact` (`7,122` logical reads on a 124K-row DB, scaling linearly into hundreds of thousands of reads on 5M rows) when single-ID or multi-ID `ReversesValuationFactId` lookups failed filtered-index matching on `UQ_StockValuationFact_Reversal`. Adding tenant + `ItemCode` predicates (matching the existing `IX_StockValuationFact_ItemEffectiveAt` index with zero schema changes) eliminated all full-table and filtered-index scans across all 300 captured EF `SELECT` statements.

---

## Environment & Volume

Recorded on **2026-12-02 01:38:58 UTC** on branch `productionv2` using disposable `.\SQLEXPRESS` scratch database `ErpWeb_Bench_f0b9cc15af9` (SQL Server 2022 Express Edition 64-bit, `RECOVERY SIMPLE`; live `ERPWeb` untouched; scratch database dropped on exit and verified `0` remaining `ErpWeb_Bench_%` / `Codex_ReplayNeutral_Test_%` databases).

- **Reproducible Harness:** `scripts/testing/ReplayBenchmark/ReplayBenchmark.csproj` (`--sql-server .\SQLEXPRESS --background-rows 5000000`, exit code `0`)
- **Background Database Volume (`sys.dm_db_partition_stats`):**
  - `IvTrxHistory`: **5,073,983 rows**
  - `StockValuationFact`: **5,073,983 rows**
  - `StockPosting`: **323,983 rows**
  - `StockFifoLayer`: **55,687 rows**
  - `StockFifoLayerConsumption`: **105,674 rows**
  - Database footprint: **9,224.0 MB** data + **2,824.0 MB** log (seeded in **374.2s**)

---

## 1. Strict Query Plan Verification (`SET STATISTICS XML ON` + `SET STATISTICS IO ON`)

The harness fails with non-zero exit code if any probe or captured query returns missing/empty Showplan XML, if any of the 7 targeted index probes uses `Table Scan`, `Clustered Index Scan`, or nonclustered `Index Scan`, or if any captured EF replay `SELECT` performs a `Table Scan` or a `Clustered`/`Index Scan` on a scalable table exceeding 10 logical reads or 100 rows.

### 1a. Targeted Index Probes (7 / 7 PASS — 0 Missing XML, 0 Scans)

| Query | Elapsed (ms) | Logical Reads | Plan Status | Primary Physical Operator / Index |
| --- | ---: | ---: | --- | --- |
| `StockPosting.LatestSealed` | 28.50 | 84 | PASS (Seek) | `Index Seek [StockPosting][UQ_StockPosting_BranchSequence]` + `Clustered Index Seek [PK_StockPosting]` |
| `PhysicalTimeline.ReadLater(N=100)` | 10.60 | 425 | PASS (Seek) | `Index Seek [IX_IvTrxHistory_ReplayFromPile]` + `[IX_IvTrxHistory_ReplayToPile]` + `[PK_IvTrxHistory]` |
| `PhysicalTimeline.ReadLater(N=10K)` | 24.88 | 40,697 | PASS (Seek) | `Index Seek [IX_IvTrxHistory_ReplayFromPile]` + `[IX_IvTrxHistory_ReplayToPile]` + `[PK_IvTrxHistory]` |
| `ValuationFact.ItemEffectiveAtSeek` | 6.55 | 76 | PASS (Seek) | `Index Seek [StockValuationFact][IX_StockValuationFact_ItemEffectiveAt]` (10,000 rows) |
| `ValuationFact.ByHistorySeek` | 6.37 | 9 | PASS (Seek) | `Index Seek [StockValuationFact][IX_StockValuationFact_History]` + `Clustered Index Seek [PK_StockValuationFact]` |
| `ValuationFact.PeriodSnapshotSeek` | 322.27 | 12,575 | PASS (Seek) | `Index Seek [StockValuationFact][IX_StockValuationFact_Period]` (73,983 period rows) |
| `FifoLayerConsumption.ByLayerSeek` | 80.59 | 3 | PASS (Seek) | `Index Seek [StockFifoLayerConsumption][IX_StockFifoLayerConsumption_Layer]` |

### 1b. Captured Actual EF Replay `SELECT` Plans (`WAC-100` / `FIFO-100` / `STD-100`: 300 / 300 PASS)

- **Distinct EF `SELECT` statements captured & re-executed with Showplan XML:** **300**
- **Missing / empty Showplan XML:** **0**
- **Forbidden scalable-table scans (`Table Scan`, `Clustered Index Scan`, or nonclustered `Index Scan`):** **0**
- **Total / max logical reads across all 300 captured EF `SELECT`s:** **32,807** total / **1,733** max

---

## 2. Planner & Locked Validation Scaling (`100` / `1,000` / `10,000` / `50,000` Events)

| Workload | Item | Tail Events | Planning (ms) | Lock-Validation (ms) | Plan Queries | Lock Queries | Alloc (MB) |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `WAC_PLAN_AND_VAL` | `WAC-100` | 100 | 1,114.6 | 73.2 | 37 | 27 | 16.47 |
| `WAC_PLAN_AND_VAL` | `WAC-1K` | 1,000 | 2,463.9 | 297.1 | 37 | 27 | 56.66 |
| `WAC_PLAN_AND_VAL` | `WAC-10K` | 10,000 | 1,697.5 | 712.5 | 37 | 27 | 401.40 |
| `WAC_PLAN_AND_VAL` | `WAC-50K` | 50,000 | 5,221.1 | 2,825.2 | 37 | 27 | 1,979.62 |
| `FIFO_PLAN_AND_VAL` | `FIFO-100` | 100 | 317.4 | 18.6 | 26 | 15 | 11.90 |
| `FIFO_PLAN_AND_VAL` | `FIFO-1K` | 1,000 | 863.5 | 168.5 | 26 | 15 | 71.39 |
| `FIFO_PLAN_AND_VAL` | `FIFO-10K` | 10,000 | 1,270.6 | 548.1 | 26 | 15 | 568.51 |

*(First-case `WAC-100` planning ms includes one-time EF query compilation/JIT warm-up.)*

---

## 3. End-to-End Public `IvInventoryPostingService.PostAsync` on 5M Database (True First-Acquisition Lock Hold)

Measured from `PostAsync` entry through `BranchStockTransactionLock` **first** `sp_getapplock` acquisition (`Lock Calls = 2`: initial Inventory service acquisition + re-entrant `StockPostingCoordinator` call) to `DbTransactionInterceptor` commit/rollback completion:

| Method | Item | Tail Events | Expected | Actual | Pre-Lock Plan (ms) | First Lock Wait (ms) | True First-to-Commit Hold (ms) | Lock Calls | Total (ms) | Queries | Alloc (MB) | Outcome |
| --- | --- | ---: | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| `WAC` | `WAC-10` | 10 | PASS | PASS | 1,139.5 | 0.6 | 1,744.8 | 2 | 2,906.6 | 189 | 37.62 | `POSTED` *(cold JIT/plan cache)* |
| `WAC` | `WAC-50` | 50 | PASS | PASS | 177.0 | 0.5 | 768.2 | 2 | 947.6 | 190 | 25.24 | `POSTED` |
| `WAC` | `WAC-100` | 100 | PASS | PASS | 164.2 | 0.4 | 573.9 | 2 | 739.6 | 191 | 43.81 | `POSTED` |
| `WAC` | `WAC-101` | 101 | REFUSE | REFUSED | 203.7 | 0.0 | 0.0 | 0 | 203.7 | 74 | 9.87 | Refused before lock (`<= 100` limit) |
| `WAC` | `WAC-1K` | 1,000 | REFUSE | REFUSED | 696.7 | 0.0 | 0.0 | 0 | 696.7 | 74 | 68.70 | Refused before lock (`<= 100` limit) |
| `FIFO` | `FIFO-10` | 10 | PASS | PASS | 322.1 | 0.3 | 946.8 | 2 | 1,270.1 | 248 | 25.95 | `POSTED` *(cold FIFO write path)* |
| `FIFO` | `FIFO-50` | 50 | PASS | PASS | 159.1 | 0.6 | 390.0 | 2 | 551.2 | 248 | 41.13 | `POSTED` |
| `FIFO` | `FIFO-100` | 100 | PASS | PASS | 195.4 | 0.4 | 341.7 | 2 | 538.7 | 248 | 72.73 | `POSTED` |
| `FIFO` | `FIFO-101` | 101 | REFUSE | REFUSED | 79.2 | 0.0 | 0.0 | 0 | 79.2 | 72 | 10.89 | Refused before lock (`<= 100` limit) |
| `FIFO` | `FIFO-1K` | 1,000 | REFUSE | REFUSED | 474.1 | 0.0 | 0.0 | 0 | 474.1 | 72 | 82.35 | Refused before lock (`<= 100` limit) |
| `STANDARD` | `STD-10` | 10 | PASS | PASS | 342.7 | 0.5 | 636.9 | 2 | 981.4 | 174 | 11.71 | `POSTED` *(cold Standard write path)* |
| `STANDARD` | `STD-50` | 50 | PASS | PASS | 102.6 | 0.5 | 94.6 | 2 | 198.6 | 174 | 14.60 | `POSTED` |
| `STANDARD` | `STD-100` | 100 | PASS | PASS | 126.2 | 0.5 | 101.5 | 2 | 229.1 | 174 | 23.24 | `POSTED` |
| `STANDARD` | `STD-101` | 101 | REFUSE | REFUSED | 98.1 | 0.0 | 0.0 | 0 | 98.1 | 77 | 8.03 | Refused before lock (`<= 100` limit) |
| `STANDARD` | `STD-1K` | 1,000 | REFUSE | REFUSED | 707.2 | 0.0 | 0.0 | 0 | 707.2 | 77 | 51.97 | Refused before lock (`<= 100` limit) |

Query counts are flat across `10` / `50` / `100` alternating `MR`/`MI` tail events: `WAC` = `189 / 190 / 191` (the +1/+2 delta is EF Core batching 50–100 `StockValuationFact` inserts into batched SQL statements), `FIFO` = `248 / 248 / 248`, `STANDARD` = `174 / 174 / 174`.

---

## 4. True First-Acquisition Competing-Writer Contention vs 15,000 ms `sp_getapplock` Timeout

Three concurrent normal `MR` writers were released the exact moment the 100-event replay's **first** `sp_getapplock` succeeded (before locked revalidation, batch lock, root write, tail repricing, or seal). All 3 competing writers in both `WAC-100` and `FIFO-100` returned `sp_getapplock = 1` (confirming real blocking behind the replay's exclusive branch lock):

| Scenario | Replay OK | Replay True Hold (ms) | Replay Lock Calls | Timeout Budget (ms) | Min Writer Wait (ms) | Max Writer Wait (ms) | Writers Blocked (`sp_getapplock=1`) | Mean Writer Total (ms) | Timeouts / Failures | True Headroom % |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- | ---: |
| `WAC-100` | `True` | 326.3 | 2 | 15,000 | 264.7 | 980.3 | 3 / 3 | 1,038.3 | 0 / 0 | **93.5%** |
| `FIFO-100` | `True` | 283.6 | 2 | 15,000 | 271.9 | 386.0 | 3 / 3 | 397.3 | 0 / 0 | **97.4%** |

- **Configured `BranchStockTransactionLock` Timeout:** `15,000 ms` (retained unchanged).
- **Online Tail Cap:** Retain the existing **100-event** online affected-tail limit until cross-module dependent replay routes (Procurement/Production/Sales/QA) are similarly validated under representative production load.
