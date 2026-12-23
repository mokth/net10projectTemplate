# ProductionV2 — Complete MR Posting Example (Start to End)

**Module:** Inventory — Miscellaneous Receipt (MR)  
**Example date:** 24 November 2026  
**Costing method:** Weighted Average Cost (WAC)  
**Purpose:** Explain how an MR moves from NEW to POSTED, how the historical-impact check works, when replay is required, and what happens on failure, concurrency, or rollback.

> **Important:** The quantities and cost calculations below are a teaching example, not a claim that every backdated MR can be posted successfully. ProductionV2 supports specific replay scenarios; unsupported historical cases must be rejected without changing stock or valuation. The actual valuation/correction records are governed by the existing costing framework.

---

## 1. Our Starting Situation

Today is **24 November 2026**.

Your company has an item:

| Field | Value |
|---|---|
| Item Code | ITEM-A |
| Warehouse | MAIN |
| Location | A01 |
| Base UOM | PCS |
| Costing Method | WAC |
| Current Stock | 50 PCS |
| Current Average Cost | RM10 |
| Current Stock Value | RM500 |

Why is the current stock only 50 PCS?

Because these transactions were already posted:

| Date | Transaction | In | Out | Stock Balance | WAC |
|---|---|---:|---:|---:|---:|
| 1 Nov | GRN | 100 | — | 100 | RM10 |
| 10 Nov | MI | — | 50 | 50 | RM10 |

The 10 November MI consumed:

**50 × RM10 = RM500**

Today's stock is **50 PCS, valued at RM500**.

---

## 2. User Creates an MR

The warehouse staff discovers that 100 PCS were received on **5 November**, but the receipt was never entered into the system.

They create an MR.

### MR Document

| Field | Value |
|---|---|
| MR Number | MR-0001 |
| Transaction Date | 5 Nov 2026 |
| Item Code | ITEM-A |
| Warehouse | MAIN |
| Location | A01 |
| Quantity | 100 PCS |
| Unit Cost | RM20 |
| Reason | Previously unrecorded stock receipt |
| Status | NEW |

For this example, assume RM20 is valid cost evidence accepted by the existing costing framework.

The user clicks **SAVE**.

### What happens?

The system saves the MR document, but **does not update stock or costing**.

| Information | Before Save | After Save |
|---|---:|---:|
| MAIN Stock | 50 | 50 |
| Stock Value | RM500 | RM500 |
| MR Status | — | NEW |

**Remember:** Saving an MR does not mean stock has been received into the inventory balance. Only posting does that.

---

## 3. User Clicks POST

The user opens MR-0001 and clicks **POST**.

The system sees:

- **MR transaction date:** 5 November
- **Current date:** 24 November

It must determine whether any transactions happened **after the MR date**.

This is where the earlier `ReadAsync()` method becomes relevant.

### Check A — Find the MR

The system finds MR-0001 and confirms that the document is currently **NEW**.

It reads the transaction date: **5 November 2026**.

Everything in the historical-impact check is compared with this date.

### Check B — Find the Stock Balance

The MR receives ITEM-A into **MAIN / A01**.

The system locates the corresponding `IvBalLoc` record. Imagine its ID is **101**.

| IvBalLoc ID | Item | Warehouse | Location | Current Qty |
|---|---|---|---|---:|
| 101 | ITEM-A | MAIN | A01 | 50 |

The system now knows which stock balance the MR will increase.

### Check C — Has This Stock Moved After 5 November?

The system examines the movement history of balance 101:

| Date | Transaction | Movement |
|---|---|---:|
| 1 Nov | GRN | +100 |
| 10 Nov | MI | −50 |

**Found: MI on 10 November.**

**Later physical movement = YES.**

**Why?** Posting the 5 November MR changes the historical quantity that existed before the 10 November MI.

### Check D — Has Costing Happened After 5 November?

The system checks the valuation history for ITEM-A:

| Date | Transaction | Cost |
|---|---|---:|
| 1 Nov | GRN | RM1,000 |
| 10 Nov | MI | RM500 |

Assume the 10 November MI has an active, sealed valuation fact.

**Later valuation = YES.**

**Why?** The MI was originally valued using WAC RM10, but an earlier receipt of 100 units at RM20 could change the historical average cost.

### Check E — Is the Stock Balance Date Later?

The MAIN/A01 stock balance has:

**Last transaction date = 10 November.**

The MR is dated **5 November**.

**Later balance date = YES.**

---

## 4. The Three Checks Are Complete

Your `ReadAsync()` method has finished its job.

| Check | Result | Reason |
|---|---|---|
| Later Physical | YES | MI happened on 10 Nov |
| Later Valuation | YES | MI costing exists on 10 Nov |
| Later Balance Date | YES | Balance date is 10 Nov |

### What happens next?

The method reports these findings to the posting service.

**It does not post the MR and does not recalculate WAC.**

The posting service must decide:

> Can the existing costing framework safely insert this MR into the historical transaction sequence?

There are two possible outcomes:

1. **Replay supported:** Perform the proven historical replay with full quantity and valuation checks.
2. **Replay unsupported or unsafe:** Reject the MR without changing stock, valuation, or status.

---

## 5. Outcome A — Historical Replay Is Supported

Assume the existing WAC replay framework supports this particular MR and its later MI.

The system reconstructs the transaction sequence in date order.

### Original Historical Transactions

| Date | Transaction | Qty In | Qty Out | Balance | WAC |
|---|---|---:|---:|---:|---:|
| 1 Nov | GRN | 100 | — | 100 | RM10 |
| 10 Nov | MI | — | 50 | 50 | RM10 |

Now the system inserts MR-0001 dated 5 November.

### New Historical Sequence

| Date | Transaction | Qty In | Qty Out | Balance |
|---|---|---:|---:|---:|
| 1 Nov | GRN | 100 | — | 100 |
| **5 Nov** | **MR-0001** | **100** | — | **200** |
| 10 Nov | MI | — | 50 | 150 |

The historical stock quantity is valid: there is no negative balance.

The new final quantity should be **150 PCS**.

However, quantity is only half the problem. The system must also handle costing.

---

## 6. Historical Replay Recalculates WAC

### 1 November — GRN

100 PCS received at RM10.

| Information | Value |
|---|---:|
| Quantity | 100 |
| Total Value | RM1,000 |
| WAC | RM10 |

### 5 November — MR

MR-0001 brings in **100 PCS at RM20**.

Additional receipt value:

**100 × RM20 = RM2,000**.

| Information | Value |
|---|---:|
| Previous Quantity | 100 |
| Previous Value | RM1,000 |
| MR Quantity | 100 |
| MR Value | RM2,000 |
| **Total Quantity** | **200** |
| **Total Value** | **RM3,000** |

New WAC:

**RM3,000 ÷ 200 = RM15 per PCS**.

### 10 November — MI

The MI was originally posted at RM10:

**50 × RM10 = RM500**.

With the newly inserted receipt, the historical WAC before that issue is RM15:

**50 × RM15 = RM750**.

The difference in issue valuation is:

**RM750 − RM500 = RM250**.

A supported replay must account for this change through the existing valuation framework; merely adding quantity to `IvBalLoc` would be insufficient.

### Final Stock After Replay

| Information | Value |
|---|---:|
| Stock Before 10 Nov MI | 200 PCS |
| MI Quantity | −50 PCS |
| **Final Quantity** | **150 PCS** |
| WAC | RM15 |
| **Final Stock Value** | **RM2,250** |

**Reconciliation:** RM3,000 receipt value − RM750 issue value = **RM2,250**.

This simplified calculation illustrates the expected WAC result under the stated assumptions. The actual replay process must also meet all framework and ledger invariants.

---

## 7. What Does ProductionV2 Save After Successful Posting?

Once replay has been validated, the system must commit the complete transaction.

| Database Area | Purpose | Expected Result |
|---|---|---|
| `IvTrxBatch` | MR document header | Status becomes POSTED |
| `IvTrxBatchDetail` | MR item detail | Destination stock-balance reference is recorded |
| `IvBalLoc` | Current physical stock | ITEM-A becomes 150 PCS |
| `IvTrxHistory` | Physical transaction history | MR movement is recorded |
| `StockPosting` | Authoritative posting evidence | Posting is completed and sealed |
| `StockValuationFacts` | Valuation history | Active valuation reflects the accepted replay |
| `StockCostState` and applicable costing records | Costing state | Consistent with the accepted WAC result |

The precise correction generations depend on the replay implementation.

**Critical requirement:** Stock, costing, document status, and posting evidence must commit together. If any required step fails, the transaction must roll back without leaving a partially posted MR.

---

## 8. Outcome B — Historical Replay Is NOT Supported

Suppose the historical checks find later transactions, but the replay framework does not support that combination.

**Posting is rejected.**

| Information | Before | After Rejected Posting |
|---|---:|---:|
| MR Status | NEW | NEW |
| Stock Quantity | 50 | 50 |
| Stock Value | RM500 | RM500 |
| Existing MI Cost | RM500 | RM500 |

Nothing should change.

The user receives a message explaining that the historical transaction cannot currently be posted safely.

**Rejecting an unsupported MR is safer than corrupting historical stock and costing.**

---

## 9. What If Two Users Post at the Same Time?

Imagine two users click POST simultaneously:

- **User A:** Posts MR-0001.
- **User B:** Posts another MR for ITEM-A.

The existing framework uses a branch stock transaction lock for participating stock writers.

| Sequence | User A | User B |
|---|---|---|
| 1 | Starts posting | Starts posting |
| 2 | Acquires branch lock | Waits |
| 3 | Rechecks historical stock and costing | Waits |
| 4 | Posts and commits MR-0001 | Waits |
| 5 | Releases lock | Acquires lock |
| 6 | — | Rechecks the latest committed data |
| 7 | — | Posts safely or rejects |

**Why must User B recheck?** User A might have changed stock and WAC. User B cannot rely on a historical-impact decision obtained before User A committed.

This is why the authoritative posting path must validate against current data while protected by the existing transaction/locking protocol.

---

## 10. What If the User Wants to ROLLBACK MR-0001?

Assume MR-0001 was successfully posted:

| Date | Transaction | Balance |
|---|---|---:|
| 1 Nov | GRN +100 | 100 |
| 5 Nov | MR +100 | 200 |
| 10 Nov | MI −50 | 150 |

The user selects MR-0001 and clicks **ROLLBACK**.

The system **cannot simply subtract 100 from today's balance** because MR-0001 changed the WAC of the 10 November MI.

### Historical Result if MR-0001 Is Rolled Back Successfully

| Date | Transaction | Balance | WAC |
|---|---|---:|---:|
| 1 Nov | GRN +100 | 100 | RM10 |
| 10 Nov | MI −50 | 50 | RM10 |

| Information | Before Rollback | After Successful Rollback |
|---|---:|---:|
| Current Quantity | 150 | 50 |
| Current Stock Value | RM2,250 | RM500 |
| Historical MI Cost | RM750 | RM500 |
| MR Status | POSTED | NEW |

The historical valuation changes must be handled through the existing replay/reversal mechanism.

Whether rollback succeeds depends on the supported replay route, downstream dependencies, and open-period rules. If the system cannot safely reverse all affected quantities and valuation, **rollback must be rejected**.

---

## 11. What If the MR Date Is 20 November Instead?

Use the same starting situation:

| Date | Transaction | Stock |
|---|---|---:|
| 1 Nov | GRN +100 | 100 |
| 10 Nov | MI −50 | 50 |
| 20 Nov | MR +100 (NEW) | Not posted |

Assume there are no subsequent stock movements or valuation facts after 20 November, and all other posting validations pass.

The historical-impact check finds no later activity.

The normal posting path may proceed.

### Normal Posting WAC

Before the MR:

**50 PCS × RM10 = RM500**.

The MR adds:

**100 PCS × RM20 = RM2,000**.

| Information | Value |
|---|---:|
| Quantity | 150 PCS |
| Value | RM2,500 |
| WAC | Approximately RM16.6667 |

The 10 November MI **remains valued at RM500**.

**Why?** A receipt dated 20 November does not change the historical WAC that applied on 10 November.

This illustrates the difference between ordinary posting and backdated replay.

---

## 12. Complete MR Posting Flow

| Step | What ProductionV2 Does | Why |
|---|---|---|
| 1 | User creates MR | Record a receipt |
| 2 | User saves MR as NEW | Save a document without moving stock |
| 3 | User clicks POST | Request physical stock posting |
| 4 | Check permissions | Only authorized users can post |
| 5 | Check document status | Only eligible NEW documents can post |
| 6 | Check transaction date | Future dates and closed periods must be rejected |
| 7 | Check later physical movements | Detect possible historical quantity impact |
| 8 | Check later valuation | Detect possible historical costing impact |
| 9 | Check later balance dates | Detect chronology concerns |
| 10 | Select normal posting or supported replay | Use the correct posting route |
| 11 | Acquire transaction lock and revalidate | Prevent unsafe concurrent changes |
| 12 | Validate item, warehouse, location, quantity, reason and cost evidence | Prevent invalid receipts |
| 13 | Update authoritative stock balance | Increase received quantity |
| 14 | Existing costing framework applies valuation | Preserve correct WAC, FIFO or Standard Cost |
| 15 | Record posting and movement history | Preserve audit trail |
| 16 | Change MR status to POSTED | Complete the business transaction |
| 17 | Commit everything together | Avoid partial posting |
| 18 | If any step fails, roll back transaction | Preserve quantity and costing accuracy |

### Flow at a Glance

```text
Create MR → Save NEW → Click POST
                        |
                        v
           Permissions / status / date checks
                        |
                        v
               Historical-impact checks
                        |
              +---------+---------+
              |                   |
              v                   v
       No later impact      Later impact found
              |                   |
              v                   v
        Normal route       Supported replay?
              |             /           \
              |           YES            NO
              |            |              |
              |            v              v
              |         Replay         Reject;
              |            |         no changes
              +------------+
                     |
                     v
            Stock lock + revalidation
                     |
                     v
           Post stock and valuation
                     |
                     v
         History + status + audit records
                     |
                     v
                 COMMIT
           (or ROLLBACK on failure)
```

---

## Three Things to Remember

1. **SAVE is not POST.** Saving an MR keeps the document as NEW and does not change stock or costing.
2. **`ReadAsync()` is a detector, not a calculator.** It checks whether later stock movements, valuation facts or balance dates exist. It does not perform replay or approve posting by itself.
3. **A backdated MR can affect later costing.** An MR dated 5 November may require correction of an MI dated 10 November. The existing costing framework must perform a proven replay or reject the posting.

### Example in One Sentence

**MR dated 5 Nov → MI dated 10 Nov → Historical MI WAC may change → Recalculate safely using approved replay, or reject.**

---

### Repository Note

This explanation was cross-checked against the checked-in ProductionV2 branch of `mokth/net10projectTemplate` at commit `5c4f87f` (24 November 2026). The current MR route includes specific WAC/FIFO/Standard historical replay handlers and an unsupported-case refusal; it does **not** establish universal historical replay support for every transaction sequence.
