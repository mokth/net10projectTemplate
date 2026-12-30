# How to Use CJ5 / MySST Schedule C (Sales Tax Exemption)

This guide explains how to set up, use, and audit the **CJ5 / MySST Schedule C Sales Tax Exemption** module in the Procurement workflow for Malaysian SST-registered manufacturers.

It supports both modern **JKDM MySST Schedule C (`C1` / `C3` — Laporan CJ(P) Jadual C-01)** and legacy **Borang C.J.5** tracking and reporting.

---

## Quick Overview

| Role | Screen / Menu Path | What They Do |
|---|---|---|
| **Inventory / Master Data Admin** | `Inventory → Masters → Item Master` | Tick **CJ5 / SST Exempt Item** and enter the **HS / Tariff Code** on exempt raw materials. |
| **Procurement / Compliance Admin** | `Purchase → Masters → CJ5 / SST Exemption` (`/purchase/cj-certificates`) | Register JKDM/MySST exemption certificates, validity dates, and approved quotas (in Base/Std UOM). |
| **Buyer / Purchasing** | `Purchase → Transactions → Purchase Order` (`/purchase/orders`) | Raise POs — system auto-selects the earliest-expiring certificate (FEFO), enforces 0% SST, and guards quota live. |
| **Storekeeper / Receiving** | `Inventory → Transactions → Goods Receipt` | Receive exempt materials against the PO and optionally record the **Customs Form K1 No.** (for imports). |
| **Accounts Payable** | `Purchase → Transactions → Purchase Invoice` | Match GRN/PO — **Customs K1 No.** auto-carries from GRN if left blank. |
| **Finance / Tax / Audit** | `Purchase → Inquiry → CJ5 / Jadual C Report` (`/purchase/inquiry/cj5-report`) | Monitor live quota balance & expiry alerts, and export **Laporan CJ(P) Jadual C-01 (.xlsx)** or **Classic Borang C.J.5 (.xlsx)**. |

---

## Prerequisites (DBA / Admin One-Time Setup)

Before users can access CJ5 screens on an existing database, your administrator/DBA must run the manual SQL scripts (no DDL runs automatically at startup):

1. **Existing database upgrade:**
   - Run `scripts/alter-po-cj-mysst.sql`
   - Run `scripts/init-po-cj-menu.sql`
2. **Fresh database installation:**
   - Run `scripts/create-po-cj.sql`
   - Run `scripts/init-po-cj-menu.sql`
3. **Permissions (`Administration → Role Permissions`):**
   - Grant access/create/edit/delete permissions on **`PO_CJ`** (`CJ5 / SST Exemption`) to Procurement / Compliance admins.
   - Grant access permission on **`PO_CJ_REPORT`** (`CJ5 / Jadual C Report`) to Procurement & Finance users.
   - Grant **`ViewCost`** permission only to users who are authorized to view unit costs and monetary amounts on reports and Excel exports.
4. **Company Profile (`Administration → Company Info`):**
   - Ensure your company's **Legal Name**, **Registration No.**, **SST No. (`EInvSstNo`)**, and **Address** are filled in — these automatically populate the JKDM report headers.
5. **0% Tax Group:**
   - Ensure at least one `0%` Sales Tax / SST Exempt tax group (for example, `EXEMPT` with `Percentage = 0`) exists in Tax Group Master.

---

## Step-by-Step User Guide

### Step 1: Tag Exempt Raw Materials in Item Master

1. Open **Inventory → Masters → Item Master**.
2. Open an existing raw material, component, or packaging item (or create a new one).
3. Tick **`CJ5 / SST Exempt Item`** (`CjItem`).
4. Enter the **`HS / Tariff Code`** (e.g., `3907.30.0000`) as printed on your JKDM/MySST exemption approval.
5. Verify the item's **Standard / Base UOM** (`StdUom`, e.g., `KG` or `PCS`) and **Purchase Pack Size** (`PurStdPackSize`, e.g., `1 DRUM = 200 KG`).
6. Click **Save**.

> **Optional Supplier-Level Override:**  
> If an item is tagged `CJ5 / SST Exempt Item = Yes` in Item Master, but you occasionally buy it from a small non-SST trader where CJ5 does **not** apply, you can set the vendor override (`POVendorByItem.CJItem = false`) for that specific supplier + item. That supplier will then be exempted from mandatory CJ5 selection on POs.

---

### Step 2: Register a CJ5 / MySST Exemption Certificate

1. Open **Purchase → Masters → CJ5 / SST Exemption** (`/purchase/cj-certificates`).
2. Click **New** to create a certificate.
3. Fill in the **Header** fields:
   - **Certificate No. (`CJNo`)**: Enter the exact MySST or JKDM certificate number (up to 50 characters, `/` supported — e.g., `C1-W10-2601-00088`).
   - **Release No. (`RelNo`)**: Default `1` (increment if JKDM issues an amended/supplemental release under the same reference).
   - **Schedule Code**: Select **`C1`** (Schedule C Item 1 — Registered Manufacturer), **`C3`** (Schedule C Item 3 — On Behalf of Registered Manufacturer), or **`CJ5`** (Legacy Borang C.J.5).
   - **Valid From / Valid To**: Enter the exact approval validity period (`Valid To` must be on or after `Valid From`).
   - **Active**: Keep ticked so buyers can use it on POs.
   - **Remark**: Optional note (e.g., JKDM approval reference or factory line).
4. Add **Approved Item Lines**:
   - Pick each approved raw material (`ICode`). Duplicate items on the same certificate release are automatically blocked.
   - Notice that **Approved UOM** snaps automatically to the item's **Standard / Base UOM** (`StdUom`), and **HS Code** defaults from Item Master (you can override it per certificate line if needed).
   - Enter the **Approved Quota** (`CjdOrderQty`) strictly in the item's **Standard / Base UOM** (e.g., `5,000 KG`).
5. Click **Save**.

#### Editing or Retiring a Certificate Later
- **Increasing/decreasing quota:** You can edit `Approved Quota` at any time. The system recalculates `Balance = Approved Quota - Live PO Consumed` automatically and **blocks** reducing the quota below what is already committed on active POs.
- **Deleting vs Deactivating:** Once any PO (even a cancelled PO) references a certificate, the system **blocks deletion** to preserve the JKDM audit trail. Untick **Active** instead to stop future POs from using it.

---

### Step 3: Raise a Purchase Order with CJ5

1. Open **Purchase → Transactions → Purchase Order** (`/purchase/orders`) and click **New**.
2. Select your **Supplier**, **PO Date**, and **Currency**.
3. Add a line and pick a CJ5-tagged item (or import lines from a **Purchase Requisition** or **Copy** an existing PO):
   - **Automatic Certificate Selection (FEFO):** The system automatically picks the **earliest-expiring** active certificate valid on `PODate` that has remaining balance for that item.
   - **Automatic 0% SST:** The line's tax group automatically switches to a `0%` tax group.
   - **Single Clean Dropdown (`CJ5 Cert`):** If multiple valid certificates exist for the item, choose from the dropdown showing:
     `CertNo (Schedule | Exp: dd/MM/yyyy | Bal: X UOM)`
   - **Automatic UOM Conversion:** If you order in Purchase UOM (e.g., `5 DRUM` where `1 DRUM = 200 KG`), the quota checked and deducted is **`1,000 KG`** (Standard/Base UOM).
4. Review the quota hint shown on the line (displays remaining balance or warns if the certificate is near expiry / insufficient).
5. Click **Save**.

#### Automatic Server-Side Protections on PO Save
Even if multiple buyers save POs at the exact same time, the server enforces:
- **Mandatory Certificate:** If the item requires CJ5 (and the supplier is not exempted via vendor override), saving without a valid CJ5 certificate is blocked.
- **Active & Valid Date Window:** `PODate` must fall within `[Valid From, Valid To]` and the certificate must be active.
- **No Over-Quota:** Total consumption across all non-cancelled POs can never exceed the certificate's approved quota.
- **0% Sales Tax Only:** Any CJ5 PO line with a tax group whose rate is `> 0%` is rejected.
- **Received Line Lock:** Once goods have been received against a PO line (`RecvQty > 0`), you cannot change or remove its CJ5 certificate.

---

### Step 4: Receive Goods (GRN) & Post Purchase Invoice (Customs Form K1)

#### Goods Receipt (`Inventory → Transactions → Goods Receipt`)
1. Create a Goods Receipt referencing the CJ5 Purchase Order as usual.
2. For imported raw materials, enter the **`Customs K1 No.`** (`CustomsDocNo`, e.g., `K1-JHB-2026-77123`) in the GRN header. (Optional — leave blank for local SST-exempt purchases.)
3. Post the Goods Receipt.

#### Purchase Invoice (`Purchase → Transactions → Purchase Invoice`)
1. Create a Purchase Invoice matching the PO / GRN as usual.
2. Check the **`Customs K1 No.`** (`CustomsDocNo`) field:
   - If you leave it blank and match a posted GRN that already has a `Customs K1 No.`, the system **automatically fills it from the GRN** when saving.
   - You can also enter or override the `Customs K1 No.` directly on the Purchase Invoice.
3. Post the Purchase Invoice.

> **Note on Inventory & Costing:** CJ5 does **not** alter how stock quantities, FIFO/WAC/Standard costs, WIP, or Purchase Price Variance (PPV) are posted. All costing and stock ledger rules continue to work identically.

---

### Step 5: Monitor Quota & Export JKDM Audit Reports

Open **Purchase → Inquiry → CJ5 / Jadual C Report** (`/purchase/inquiry/cj5-report`).

#### Tab 1: Quota Utilization (Live Dashboard)
Use filters (**Date Range**, **Certificate No.**, **Schedule**, **Item**, **Active / Expiring Only**) to view:
- **Approved Qty** (in Base UOM)
- **PO Committed Qty** (live sum across non-cancelled POs)
- **GRN Received Qty** (total posted receipts linked to that certificate)
- **Remaining Balance** & **% Utilized**
- **Status Badges:** `Active`, `Expiring Soon` (within 30 days), `Expired`, `Depleted`, `Inactive`
- **Over-Received Warning:** Flags if physical GRN receipts exceeded the certificate's approved quota (e.g., due to receiving tolerance).

#### Tab 2: JKDM Exemption Statement & Excel Exports
Select your reporting period (for example, quarterly or bimonthly SST taxable period) and optional Certificate / Item filters, then click **Load** or export directly to Excel (`.xlsx`):

1. **Export `Laporan CJ(P) Jadual C-01` (.xlsx)** — *Modern MySST Compliance Format*
   - Includes your Company Legal Name, Registration No., SST No., Certificate No., Schedule, HS Code, and UOM.
   - Reconciles each exempt item across the selected period:
     - **Opening Stock** (as of start of period)
     - **Exempt Purchases / Receipts** (PO No., GRN Date/No., Invoice Date/No., Supplier Name & SST No., **Customs K1 No.**, Qty Received, Value)
     - **Used in Manufacturing** (from posted Production `Issue to Production` transactions)
     - **Scrap / Other Usage** (from posted Scrap / Misc Issue / Adjustments)
     - **Closing Stock** (as of end of period)
2. **Export Classic `Borang C.J.5` (.xlsx)** — *Legacy 12-Column Customs Register Format*
   - Formatted for auditors or customs officers requesting the traditional Borang C.J.5 columnar layout.

> **Cost Privacy Protection:**  
> If a user does **not** have `ViewCost` permission, all quantities, dates, document numbers, and K1 references remain visible, while unit prices and monetary amounts are blanked/hidden in both the on-screen grids and downloaded Excel workbooks.

---

## How PO Changes Automatically Update CJ5 Quota

The quota engine recalculates consumption live from `PODetail` inside every database transaction — balances never drift out of sync:

| PO Action | What Happens to Certificate Quota |
|---|---|
| **Save New PO** | Deducts `PoQty` (Standard/Base UOM) from the certificate balance. |
| **Edit PO** (change qty, swap cert, or remove line) | Recalculates both the old and new certificates; blocks if the new total exceeds quota. |
| **Revise PO** | Transfers commitment cleanly to the new revision with **no double-deduction**. |
| **Cancel or Delete PO** | Immediately releases **100%** of the PO's quota back to the certificate. |
| **Force-Close PO** (short-closed) | Keeps only `Min(PoQty, NetReceivedStdQty)` consumed and releases the unreceived balance back to the certificate. |
| **Reopen Closed PO** | Re-checks available quota before restoring the full `PoQty` commitment; blocks reopening if another PO already took the released quota. |

---

## Common Questions & Troubleshooting

1. **"PO save failed: CJ5 certificate is required for this item."**
   - The item has `CJ5 / SST Exempt Item` ticked in Item Master, and no certificate is selected on the line.
   - Register an active certificate covering the `PODate` in `Purchase → Masters → CJ5 / SST Exemption`, or set a vendor override (`CJItem = false`) if this supplier is a non-SST vendor that should not use CJ5.
2. **"PO save failed: Tax group must be 0% for CJ5 exempt lines."**
   - A taxable SST group (e.g., 5% or 10%) is selected on the CJ5 line. Change the line tax group to your `0%` / `EXEMPT` tax group (or clear it so the system selects a `0%` tax group automatically).
3. **"PO save failed: PO Date is outside the certificate validity period."**
   - Check the certificate's `Valid From` and `Valid To` dates. If the old certificate expired, register the renewed JKDM certificate and select it on the PO line.
4. **"PO save failed: Insufficient CJ5 quota remaining."**
   - Remember quota is tracked in **Standard / Base UOM** (`StdUom`), not purchase pack UOM. Check `CJ5 / Jadual C Report → Quota Utilization` to see which open POs are holding quota (or force-close/cancel unused open POs to release balance).
5. **"Cannot change CJ5 certificate on a PO line."**
   - Goods have already been received (`RecvQty > 0`) on that line. Roll back the Goods Receipt first if the certificate link must be corrected.
6. **"Cannot delete CJ5 certificate."**
   - At least one PO references it. Untick **Active** and save instead of deleting so audit history remains intact.
