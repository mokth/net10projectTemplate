# ProductionV2 — Customer Customization User Guide

**For:** ERP developers and implementation/support staff  
**Repository:** `C:\wincom\net10projects`  
**Version:** 1.0 | 19 December 2026

**Important:** Framework coding and local verification are complete for the supported capabilities below. Actual SQL Server, browser/IIS acceptance, independent release review and live customer activation are still on hold. This guide explains development and future authorized staging; it is not permission to deploy.

**Quick navigation**

| I want to... | Read |
|---|---|
| Customize an existing SO, DO or invoice screen | Sections 1–4 |
| Add another customer variant | Section 5 |
| Add an extra saved SO/PO field | Section 6 |
| Add a customer-specific validation | Section 7 |
| Customize CN/DN or another ERP module | Sections 8–9 |
| Build, publish, install SQL or select a customer screen | Sections 10–12 |
| Test, troubleshoot or brief an AI coding agent | Sections 13–14 |

## 1. What can I customize?

Keep **one standard ERP and one customer customization project**, GroupABC.Customization. Do not create a new copy of the ERP for every customer.

| Customer request | Approach | Current support |
|---|---|---|
| Customer-specific heading, instructions, surrounding layout/style | Presentation wrapper | Yes, mapped modules |
| Different list and entry presentation for Company A or B | Company/branch binding | Yes, mapped modules |
| Optional extra saved SO/PO header fields | Typed field catalogue | Framework yes; real fields must be declared |
| Make an existing SO Project/PO Supplier Remark mandatory | Server validation rule | Framework yes; register actual GroupABC rule |
| Change individual standard fields/grid columns or add new transaction actions | Reviewed host UI extension point | Not provided by wrapper alone |
| New customer-only informational page/menu | Standalone PAGE framework | Infrastructure/API; protected admin integration needed |
| CN/DN, quotation, GRN, inventory/manufacturing transaction UI | Map and guard that module first | Not yet supported as transaction wrappers |
| Change stock, costing, posting, approval or intercompany behavior | Separate reviewed design | Not a general customization option |

### Supported commercial modules

| Module | Menu | Standard route | Existing list/entry examples | Optional saved fields | Server rules |
|---|---|---|---|---|---|
| Sales Order (SO) | SA_SO | /sales/sales-orders | A, B, C | Yes | Yes |
| Delivery Order (DO) | SA_DO | /sales/delivery-orders | A, B, C | No | No |
| Sales Invoice (INV) | SA_INVOICE | /sales/invoices | A, B | No | No |
| Purchase Order (PO) | PO_ORDER | /purchase/orders | A, B, C | Yes | Yes |
| Purchase Invoice (PI) | PO_INVOICE | /purchase/invoices | A, B | No | No |
| Sales Credit Note (CN) | SA_CN | /sales/credit-notes | Not mapped | No | No |
| Sales Debit Note (DN) | SA_DN | /sales/debit-notes | Not mapped | No | No |

**Understand the distinction:** a wrapper surrounds the standard screen. It is not an editable template of every field inside the standard screen. The existing screen still owns the grid, fields, buttons, lookups and transaction. Optional SO/PO fields and server rules are separate features.

```text
User logs in (actual company and branch)
                 |
         Standard ERP menu
                 |
       Host checks rights + binding
         /                     \
    Standard page          Customer wrapper
         |                     |
         +--- Standard page ---+
                    |
         Existing ERP service
                    |
         Existing DB transaction
       (stock/costing unchanged)
```

An enabled custom binding that is unavailable or incompatible **denies access**. No silent fallback. No binding normally means Standard. Existing action permissions apply in both paths.

## 2. Where do I work?

Open the solution under C:\wincom\net10projects in Visual Studio or VS Code.

```text
net10projects/
  GroupABC.Customization/       Customer-specific code
    GroupABC.Customization.csproj
    Package.cs                  Package identity/version
    pages.json                  Registered page descriptors
    SalesOrder_CompA.razor
    SalesOrder_CompAList.razor
    DeliveryOrder_CompA.razor
    SalesInvoice_CompA.razor
    wwwroot/commercial-pages.css
  ErpWeb.UI/                    Standard screens
  ErpWeb.Core/                  Standard services/business rules
  ErpWeb.Model/                 Database entities
  ErpWeb.Extensions.Abstractions/   Approved contracts
  ErpWeb.Extensions.Host/       Trust/policy/routing
  scripts/extensions/          Manifest and publish tools
  docs/extension-framework/    Documentation
```

For normal presentation customization, change only GroupABC.Customization. Do not reference Core, Model, UI, EF, SQL or host administration from the customer RCL; don't use a service locator, arbitrary route or alternate save/post API. The architecture checks are not a sandbox for arbitrary third-party code.

### Company A file reference

| Module | Entry | Listing |
|---|---|---|
| SO | SalesOrder_CompA.razor | SalesOrder_CompAList.razor |
| DO | DeliveryOrder_CompA.razor | DeliveryOrder_CompAList.razor |
| INV | SalesInvoice_CompA.razor | SalesInvoice_CompAList.razor |
| PO | PurchaseOrder_CompA.razor | PurchaseOrder_CompAList.razor |
| PI | PurchaseInvoice_CompA.razor | PurchaseInvoice_CompAList.razor |

For B replace CompA with CompB. CompC currently exists for SO, DO and PO only. File names do not automatically identify the real ERP company; the administrator assigns the binding.

## 3. Example: customize Company A Sales Order

**Request:** Company A wants a reminder to check its customer's PO reference before saving.

### Step 1 — Edit the presentation wrapper

File: `GroupABC.Customization/SalesOrder_CompA.razor`.

Example complete replacement of this **wrapper only** (illustrative code, not already applied):

```razor
@using Microsoft.AspNetCore.Components
@using ErpWeb.Extensions.Abstractions
@attribute [ExtensionPage("so-comp-a-entry", 1,
    MenuCode = "SA_SO", ScreenKind = "ENTRY")]

<section class="abc-presentation abc-comp-a"
         aria-label="Company A sales order">
    <header class="abc-context">Company A — Sales Order</header>
    <p class="mb-2">Check the customer PO reference before saving.</p>

    @ChildContent
</section>

@code {
    [Parameter, EditorRequired]
    public RenderFragment? ChildContent { get; set; }
}
```

- `so-comp-a-entry`: stable registered page ID.
- `1`: behavior version, matching JSON.
- `SA_SO`: standard logical menu code, not a company or route.
- `ENTRY`: the existing SO entry screen.
- `@ChildContent`: actual standard ERP screen supplied by the trusted host. Render exactly once.
- The reminder is only display text; it isn't mandatory validation. See section 7.

Do not add `@page`, copy SaSo.razor, add a second Save/Post button or hide mandatory controls using CSS.

### Step 2 — Check the descriptor

The existing object in `GroupABC.Customization/pages.json` is:

```json
{
  "pageId": "so-comp-a-entry",
  "menuCode": "SA_SO",
  "label": "Sales order A entry",
  "behaviorVersion": 1,
  "componentType": "GroupABC.Customization.SalesOrder_CompA",
  "sortOrder": 9000,
  "screenKind": "ENTRY"
}
```

Keep the descriptor and marker consistent. A cosmetic change can retain a compatible behavior version with release-owner review; breaking behavior needs a new version and reviewed binding migration.

### Step 3 — Customize the list only if needed

Edit SalesOrder_CompAList.razor; its marker is `so-comp-a-list`, `SA_SO`, `LIST`. Add presentation around ChildContent. Existing search/filter/grid/action behavior remains unchanged. The list and entry bindings are independent.

### Step 4 — Build and select the variant

Follow sections 10–12 for build/version/staging and admin configuration after approval. Expected result: only the company/branch with this binding sees the new reminder. Existing SO revisions, quantities, source links and transaction controls remain standard.

## 4. Example: customize DO and Invoice for the same company

**Request:** Company A dispatch staff need a delivery reminder and its billing staff need an invoice reference reminder.

| Task | File | Page ID | Menu / kind |
|---|---|---|---|
| DO entry | DeliveryOrder_CompA.razor | do-comp-a-entry | SA_DO / ENTRY |
| DO list | DeliveryOrder_CompAList.razor | do-comp-a-list | SA_DO / LIST |
| INV entry | SalesInvoice_CompA.razor | si-comp-a-entry | SA_INVOICE / ENTRY |
| INV list | SalesInvoice_CompAList.razor | si-comp-a-list | SA_INVOICE / LIST |

1. Use the same wrapper pattern as SO, retaining each existing marker and ChildContent.
2. Add the requested instructions or styling.
3. Build one GroupABC release containing all desired wrappers.
4. With approved release, configure each SO/DO/INV LIST and ENTRY binding in Extension Management.

Example selection:

| Company (illustrative) | SO list/entry | DO list/entry | INV list/entry |
|---|---|---|---|
| COMPA | A | A | A |
| COMPB | B | B | B |
| COMPC | C | C | Standard (until INV C is created) |
| Unbound company | Standard | Standard | Standard |

**No business behavior changes.** SO → DO → stock allocation → invoice stays standard. A DO heading does not add a saved field or automatically carry data into the invoice. New saved fields on DO/INV, field propagation and new business validation require separate implementation.

## 5. Example: add a new customer variant D

1. Create SalesOrder_CompD.razor in GroupABC.Customization using the A wrapper in section 3.
2. Give its marker a unique page ID `so-comp-d-entry`, menu `SA_SO`, screen kind `ENTRY`, behavior version 1. Change the heading.
3. Append this object to the existing array in pages.json (do not overwrite the others).

```json
{
  "pageId": "so-comp-d-entry",
  "menuCode": "SA_SO",
  "label": "Sales order D entry",
  "behaviorVersion": 1,
  "componentType": "GroupABC.Customization.SalesOrder_CompD",
  "sortOrder": 9000,
  "screenKind": "ENTRY"
}
```

4. For a separate list, create SalesOrder_CompDList.razor and a descriptor with so-comp-d-list / LIST.
5. Build and generate the reviewed manifest, then bind D in the proper company. Leave list Standard if not needed.

**Catalogue rules:** unique lower-case hyphenated page ID (max 80), distinct compiled public component, no @page. Current count = 26 descriptors; host cap = 32 per package. D list+entry would use 28. Don't simply increase the limit; review if more variants/modules are needed. Invoice C can be added the same way with SalesInvoice_CompC.razor / SalesInvoice_CompCList.razor, si-comp-c-entry / si-comp-c-list and SA_INVOICE.

## 6. Example: add a real saved field to SO or PO

**Request:** Company A wants to save a Customer Job Reference, an optional inspection flag and requested dispatch date on its SO.

This is different from a wrapper. SO and PO already have an optional header-field framework. The real GroupABC package does not yet declare a customer field catalogue. Test fixtures demonstrate the contract but must never be deployed.

### Step 1 — Create a reviewed catalogue

New file: `GroupABC.Customization/so-fields.json` (UTF-8).

```json
[
  {
    "fieldId": "job-reference",
    "label": "Customer Job Reference",
    "kind": "Text",
    "behaviorVersion": 1,
    "maxLength": 50
  },
  {
    "fieldId": "inspection-requested",
    "label": "Inspection Requested",
    "kind": "Boolean",
    "behaviorVersion": 1
  },
  {
    "fieldId": "requested-dispatch-date",
    "label": "Requested Dispatch Date",
    "kind": "Date",
    "behaviorVersion": 1
  }
]
```

These are optional descriptive values, not enforced shipping instructions. Supported kinds: Text, Boolean, Date, Decimal. Decimal supports reviewed minimum/maximum and up to four decimal places; never use this field feature for quantity, amount, tax or costing. Stable lower-case field ID (max 60), label max 100, text length max 200, up to 12 active field definitions per catalogue.

### Step 2 — Embed the catalogue

Add to GroupABC.Customization.csproj without removing existing references:

```xml
<ItemGroup>
  <EmbeddedResource Include="so-fields.json"
                    LogicalName="ErpWeb.Extension.SoHeaderFields.json" />
</ItemGroup>
```

The resource name must match the actual contract exactly.

### Step 3 — Declare the default-disabled setting

Create GroupABC.Customization/settings.json, or append to the existing array:

```json
[
  {
    "key": "so-header-fields.enabled",
    "label": "Enable SO additional references",
    "kind": "Boolean",
    "defaultValue": "false",
    "maxLength": 5,
    "choices": []
  }
]
```

Default must be the string "false". No credentials or secret values in settings.

### Step 4 — Build and generate a field-enabled manifest

Follow section 10. Include both `-SettingDefinitionsPath` and `-SoFieldCataloguePath` when generating the manifest, using the exact file embedded in the assembly. The helper creates schema 2 and binds the resource SHA-256. Do not alter the digest manually.

### Step 5 — Configure after approved release/schema acceptance

1. Authorized admin: Extension Management → Settings → Edit the SO additional references flag.
2. Choose All branches in this company or Current branch, Yes, then Save override.
3. Open a new SO. The existing standard **Additional references** group displays the declared fields.
4. Save normally, reopen, test edit/revision/history/clear/false/zero.

No custom editor or Save button is required. The fields are persisted with the existing owner transaction. The flag controls the **whole declared catalogue** in that scope, not a separate field set per customer. Separate page bindings do not select different field definitions.

### Apply the same approach to PO

| Item | SO | PO |
|---|---|---|
| Example filename | so-fields.json | po-fields.json |
| Embedded resource name | ErpWeb.Extension.SoHeaderFields.json | ErpWeb.Extension.PoHeaderFields.json |
| Default-disabled setting | so-header-fields.enabled | po-header-fields.enabled |
| Manifest argument | -SoFieldCataloguePath | -PoFieldCataloguePath |
| Manifest schema | 2, SO only | 3, PO (include both arguments if both declared) |
| SQL prerequisite | create-extension-so-fields.sql | create-extension-po-fields.sql |

The PO service keeps existing approval, sourcing, revision and PR safeguards. PO copy and sourced-new do not automatically copy extension fields. Disabling field editing retains stored history; do not drop values, change types/meaning in place or downgrade to incompatible writers. A new custom field on DO, INV, CN/DN or a line item, mandatory custom field, reporting integration, or SO-to-DO-to-INV field propagation needs separate design.

## 7. Example: require an existing SO/PO field for one customer

**Request:** Company B requires Project on every affected SO save. A visual reminder is not sufficient.

The server rule framework covers SO and PO saves and their existing supported source/revision paths. GroupABC currently registers no server rules. To use this feature, add an actual reviewed validator and trusted descriptor, then register it in the host's GroupABC compile branch.

New file: `GroupABC.Customization/server-rules.json`:

```json
[
  {
    "ruleId": "so.project-required",
    "label": "Sales order project required",
    "behaviorVersion": 1,
    "documentKind": "SalesOrder",
    "requiredHeaderField": "ProjId",
    "priority": 100
  }
]
```

New file: `GroupABC.Customization/GroupABCRules.cs` (example following the existing SampleGroup validator):

```csharp
using System.Collections.Immutable;
using ErpWeb.Extensions.Abstractions;

namespace GroupABC.Customization;

public static class GroupABCRules
{
    public static IEnumerable<IExtensionRuleValidator> Create() =>
        [new RequiredProjectRule()];

    private sealed class RequiredProjectRule : IExtensionRuleValidator
    {
        public string ExtensionId => "wincom.group-abc";

        public ExtensionRuleDefinition Definition { get; } =
            new("so.project-required", "Sales order project required",
                1, ExtensionDocumentKind.SalesOrder, "ProjId", 100);

        public ExtensionValidationResult Validate(
            ExtensionDocumentSnapshot document,
            ImmutableDictionary<string, string> settings,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!document.Header.TryGetValue("ProjId", out var value))
                throw new InvalidOperationException(
                    "The canonical Project field is unavailable.");

            return string.IsNullOrWhiteSpace(value)
                ? new([new("ProjId", "Project is required.")])
                : ExtensionValidationResult.Valid;
        }
    }
}
```

**Host registration required:** after separate review, in ErpWeb/Program.cs, only the ERP_GROUP_ABC compile branch currently has `compiledExtensionRules = () => [];`. Change its delegate to `GroupABC.Customization.GroupABCRules.Create`, retaining the typed variable. Do not modify Standard/SampleGroup branches or the transaction services.

Build and include `-RuleDefinitionsPath .\GroupABC.Customization\server-rules.json` in the manifest together with all other declared inputs. Re-test the catalogue, rules and canonical owner operations.

After accepted deployment, Company B's authorized admin goes to **Server validation rules → Configure rule**, selects scope, enables the reviewed binding, selects Mandatory as required and saves. An enabled rule rejection/fault blocks the affected save; the Mandatory flag is not a bypass. Verify unrelated companies and new/edit/revise/source conversion.

For PO Supplier Remark, the existing sample uses PurchaseOrder and canonical `SiRemark`. Refer to ErpWeb.Extensions.SampleGroup/SampleGroupRules.cs and server-rules.json. Confirm a header field exists in the canonical snapshot; do not guess field IDs or build arbitrary SQL. Validators are bounded, deterministic, read-only and have no side effects. No DO/invoice/CN/DN rule hooks exist yet.

## 8. CN/DN customization — developer integration required

| Document | Menu | Standard list | Standard entry |
|---|---|---|---|
| Sales CN | SA_CN | SaCdnList.razor | SaCdn.razor |
| Sales DN | SA_DN | SaCdnDebitList.razor (hosts SaCdnList) | SaCdn.razor |

These files are under ErpWeb.UI/Sales/Transactions. The existing shared entry resolves CN vs DN from the standard navigation URL, and separate list page types prevent stale family reuse. A customer extension URL cannot safely resolve the family this way. The registry also rejects unmapped SA_CN/SA_DN.

**Do not just add CN/DN to pages.json.** A separately reviewed developer task must:

1. Trace the existing CN/DN services, routes, document identity and separate menu/action permissions.
2. Add approved explicit CN/DN route mappings in ExtensionPages.cs, CommercialRouteMap.cs and the host route gate/outlet. Pass a host-authorized family to the standard child; never infer it from the extension URL or a caller-supplied database value.
3. Guard list/entry and child data/actions before service access and after awaits. Preserve new/edit/view, escaped document identity, query strings and IIS virtual path.
4. Add separate, registered CN and DN LIST/ENTRY wrappers only after that mapping works, e.g. SalesCreditNote_CompA.razor and SalesDebitNote_CompA.razor. Review the 32-page limit first.
5. Prove standard vs custom parity: invoice reference amounts/quantities, partial and return/reservation handling, tax, stock/costing, posting and rollback, period/future dates, concurrency, permissions and e-Invoice state. Use isolated SQL and non-live e-Invoice.
6. Obtain independent acceptance before configuration or activation.

No CN/DN implementation has been added by this guide. Stored fields and rules are separate extension seams.

## 9. Other modules — choose the right extension type

For quotation, GRN, inventory, production, accounting and other existing transactions:

- If the transaction is already mapped, use the wrapper for surrounding presentation.
- If unmapped, implement a reviewed finite route and exact guarded lifecycle following DO. No generic arbitrary route/class mechanism.
- If internal form layout, extra grid columns or actions are required, design a small host-owned typed UI point or configuration contract. Do not duplicate standard transaction logic for every customer.
- If new saved data is required, use a typed owner-transaction contract with tenant/revision identity, atomicity, concurrency and audit like Gate 5A/5B; not direct independent writes.
- Do not change quantity, reservations, WIP, costing, FIFO/CostLayer, closed-period, future-stock, posting, rollback or document links. Workflow/outbox/intercompany require separate plans.

### New informational page

The standalone PAGE infrastructure supports a unique EXT_ menu and marked, non-routed component. Reference ErpWeb.Extensions.SampleGroup/NoOpPanel.razor and pages.json. A new GroupABC informational page needs a unique page ID, uppercase EXT_ menu, label, behavior version, component type, and `"screenKind": "PAGE"`.

The current admin dropdowns configure commercial LIST/ENTRY, not generic PAGE. Standalone binding uses the protected IExtensionPageBindingAdministration API and needs an authorized host administration workflow, trusted menu sync and normal user grants. No direct policy-row inserts, RCL database access or service locator. For business data, ask for a reviewed minimal host read/command contract.

## 10. Build and prepare a local release

These commands create local output only. They do not configure IIS, connect to a customer database or activate a package. Use the intended branch and verified NuGet sources. If a command fails, stop and fix the error.

### A. Review version and scope

- The current package is `wincom.group-abc`, development version `1.0.0`.
- If the version was approved/released with other DLL bytes, select a new distinct version before releasing changes. Update the package version in Package.cs and Version/AssemblyVersion in GroupABC.Customization.csproj consistently. Use the exact package version in the manifest command.
- Preserve stable page IDs and compatible behavior versions. For a breaking behavior change, update the marker and descriptor versions and review binding migration. Do not remove a still-bound page.
- Count descriptors and review the changed source.

### B. Build and run local regression

From the repository root in PowerShell, leave all real-SQL opt-in test connection variables unset.

```powershell
Set-Location C:\wincom\net10projects

dotnet build ErpWeb.slnx -c Release -m:1 /nr:false -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw "Build failed" }

$filter = 'FullyQualifiedName~Extension|FullyQualifiedName~SaSoServiceTests|FullyQualifiedName~SaDoServiceTests|FullyQualifiedName~SaInvoiceServiceTests|FullyQualifiedName~PoOrderServiceTests|FullyQualifiedName~PoInvoiceServiceTests'
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build --no-restore --filter $filter
if ($LASTEXITCODE -ne 0) { throw "Regression failed" }
```

Add targeted tests for new capabilities. Tests that assert the known sample count/matrix must reflect approved new descriptors; don't weaken/remove coverage. Check pass, fail and skip counts. SQL-only skips are not passes.

### C. Publish separate Standard and GroupABC candidates

The host uses the explicit MSBuild property CustomerGroupPackage. Standard has no customer DLL. GroupABC includes its one referenced RCL. Never mix the two output folders or hot-swap DLLs in a running application.

```powershell
$ErrorActionPreference = 'Stop'
$root = Join-Path (Get-Location).Path ("artifacts/custom-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $root | Out-Null

function Invoke-CheckedDotnet {
    dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed: $args" }
}

try {
    Invoke-CheckedDotnet restore ErpWeb/ErpWeb.csproj -m:1 -nr:false -p:CustomerGroupPackage=
    Invoke-CheckedDotnet publish ErpWeb/ErpWeb.csproj -c Release --no-restore -m:1 -nr:false -p:UseSharedCompilation=false -p:CustomerGroupPackage= -o (Join-Path $root 'standard')

    Invoke-CheckedDotnet restore ErpWeb/ErpWeb.csproj -m:1 -nr:false -p:CustomerGroupPackage=GroupABC
    Invoke-CheckedDotnet publish ErpWeb/ErpWeb.csproj -c Release --no-restore -m:1 -nr:false -p:UseSharedCompilation=false -p:CustomerGroupPackage=GroupABC -o (Join-Path $root 'group')

    & .\scripts\extensions\Test-CommercialPublishLayout.ps1 -StandardDirectory (Join-Path $root 'standard') -GroupDirectory (Join-Path $root 'group') -ResultPath (Join-Path $root 'layout-proof.json')
}
finally {
    Invoke-CheckedDotnet restore ErpWeb/ErpWeb.csproj -m:1 -nr:false -p:CustomerGroupPackage=
    Invoke-CheckedDotnet build ErpWeb/ErpWeb.csproj -c Release --no-restore -m:1 -nr:false -p:UseSharedCompilation=false -p:CustomerGroupPackage=
}
```

**Why two restores?** Each publish must use its matching dependency graph. Verify five shared DLL hashes, tested/published hashes and that no sample or SO/PO field test fixture appears in either output. GroupABC must be absent from Standard. Restore the default Standard graph afterwards. The historical Run-DO-Customization-PublishProof.ps1 uses today's presentation-only 1.0.0 metadata; do not blindly reuse its fixed version and capabilities for a changed release.

### D. Generate the candidate manifest

Use the exact final GroupABC DLL, not a stale bin file. For a presentation-only package:

```powershell
$version = '1.0.0'  # Replace with the exact reviewed package version

& .\scripts\extensions\New-ExtensionReleaseManifest.ps1 `
    -AssemblyPath (Join-Path $root 'group/GroupABC.Customization.dll') `
    -ExtensionId wincom.group-abc `
    -PackageVersion $version `
    -PageDefinitionsPath .\GroupABC.Customization\pages.json `
    -OutputPath (Join-Path $root 'extension-release-candidate.json')
```

For the SO field example in section 6, use this version of the command instead:

```powershell
& .\scripts\extensions\New-ExtensionReleaseManifest.ps1 `
    -AssemblyPath (Join-Path $root 'group/GroupABC.Customization.dll') `
    -ExtensionId wincom.group-abc `
    -PackageVersion $version `
    -PageDefinitionsPath .\GroupABC.Customization\pages.json `
    -SettingDefinitionsPath .\GroupABC.Customization\settings.json `
    -SoFieldCataloguePath .\GroupABC.Customization\so-fields.json `
    -OutputPath (Join-Path $root 'extension-release-so-fields.json')
```

Use `-PoFieldCataloguePath` if a PO catalogue exists and `-RuleDefinitionsPath` if real rules are declared. Include ALL applicable descriptors, settings and catalogues in one generation; omit inputs that are not declared. Compare the previous actual approved manifest using Test-ExtensionRuleReleaseCompatibility.ps1 and record exact-digest owner review if required (Gate 6 runbook). A local manifest or self-comparison is not release approval. Never edit hashes to bypass a mismatch.

## 11. SQL: which scripts do I need?

**No additional SQL script is required simply to modify a wrapper or add a supported page binding, if the current extension schema is already installed and verified.** DO has no separate schema script.

For first installation or upgrade from an earlier gate, the DBA reviews the following scripts under scripts/ in dependency order, for each applicable **business database**. Apply only needed approved scripts after isolated SQL acceptance and maintenance review.

| Order | Script | Purpose |
|---|---|---|
| 1 | create-extension-foundation.sql | Package approval, activation, cache versions and audit |
| 2 | create-extension-settings.sql | Typed settings |
| 3 | create-extension-rule-bindings.sql | Server rule bindings |
| 4 | create-extension-pages.sql | Page binding and extension-owned menus |
| 5 | alter-extension-commercial-pages.sql | Upgrade old PAGE-only schema to include LIST/ENTRY; current fresh create already supports all three |
| 6 | create-extension-so-fields.sql | Optional SO header value storage per exact revision |
| 7 | create-extension-po-fields.sql | Optional PO header value storage per exact revision |

Do not run only a random script or every rollback script. The current shared owner services require both SO and PO field storage even for Standard. Before deploying, back up and check target DB, owner keys, schema, permissions and actual SQL acceptance. No automatic startup migration. DDL by itself enables no package/company.

The rollback-extension-*-empty.sql scripts are controlled empty-only teardown tools, not normal customization removal. Never drop populated data/audit or try to repair missing schema with guessed SQL.

## 12. Administrator guide — configure the company

**For future authorized staging/activation only.** Current live deployment/activation hold remains.

### A. Deployment owner prepares configuration

After independent acceptance, prepare the exact GroupABC host and trusted external manifest in deployment-owned, read-only-to-app locations. Example configuration fragment (replace UID, company code and path with real reviewed values):

```json
{
  "CustomerExtensions": {
    "AllowedPackageIds": ["wincom.group-abc"],
    "ReleaseManifestPath": "C:\\ERPDeploy\\extension-release.json",
    "Administration": {
      "DeploymentOwners": [
        { "SubjectUid": 123, "CompanyCode": "COMPA" }
      ],
      "CompanyAdministrators": [
        { "SubjectUid": 124, "CompanyCode": "COMPA" }
      ]
    }
  }
}
```

Use actual ERP userlogin.uid, not SQL login. Ordinary administrator role does not confer extension grants. These grants are startup configuration, not user-selected identity. Deployment owner approves the package; company administrator manages only own current scope. Standard host has no customer DLL, allowlist or manifest. See Gate 6 IIS runbook for backup, app pools, ACLs, path base and recovery.

### B. Approve and activate the intended company

1. Sign in to the correct company and branch with the authorized account.
2. Open **Extension Management** at /admin/extensions (e.g. /erpweb/admin/extensions on an IIS sub-application). Use existing menu synchronization if needed.
3. Verify the Company and Branch displayed in the header.
4. Click **Run health check**. Check release/version/identity, schema and findings. Health is read-only diagnostics, not release or transaction approval.
5. Deployment owner selects **Approve package** for the reviewed release and confirms.
6. Authorized admin selects **Enable for company**, confirms. Branch activation can be separately enabled/denied. Use company activation removes the branch activation override.

### C. Select the pages (Company A example)

Under **Company page bindings**:

1. Set **Apply to** = All branches in this company, or choose Current branch for one branch only.
2. Select and confirm the SO list and entry choices separately.
3. Select and confirm the DO list and entry choices separately.
4. Select and confirm the sales invoice list and entry choices separately.
5. Leave other modules as Standard unless requested.
6. Refresh, verify effective bindings, and reopen the normal menu as a normal test user.

Conceptual screen representation (not a screenshot; labels correspond to the current UI):

```text
Company COMPA                  Branch MAIN
Apply to: All branches in this company

Sales order list       [ Sales order A list     ] [Reset]
Sales order entry      [ Sales order A entry    ] [Reset]
Delivery order list    [ Delivery order A list  ] [Reset]
Delivery order entry   [ Delivery order A entry ] [Reset]
Sales invoice list     [ Sales Invoice A list   ] [Reset]
Sales invoice entry    [ Sales Invoice A entry  ] [Reset]
```

Repeat for Company B after signing in to the actual B company. Do not change A's binding when configuring B.

### D. Use Standard vs Reset

| Choice | Meaning |
|---|---|
| Standard page at current branch | Explicit opt-out from inherited customer presentation at this branch |
| Reset at current branch | Remove branch override and inherit company selection |
| Standard page at company | Company-wide Standard unless a branch has its own override |
| Reset at company | Remove explicit company binding; existing branch overrides remain |

Check all relevant branches. To safely remove customization, select Standard/reset using the authorized management UI while the compatible package is still available; review settings/rules separately before disabling package. Do not remove the DLL while enabled mandatory bindings still exist. Preserve field values/audit/history and compatible readers/writers. See the recovery SOP.

## 13. Testing and troubleshooting

### Checklist for each customer change

Use isolated staging, not live posting. Compare against Standard and a different company. Record the actual build and manifest hashes and evidence.

- [ ] Correct company/branch, correct bindings; unauthorized tenant/direct URL denied.
- [ ] Default Standard with no binding. Mandatory missing/stale package blocked, not silently bypassed.
- [ ] Both list and entry operate independently: search, filter, new/edit/view, refresh/deep link, back and escaped number; correct responsive and IIS path-base behavior.
- [ ] Existing menu/action permissions and status rules maintained; revocation blocks further calls. Already-dispatched transaction may complete under existing authority.
- [ ] SO saves/revisions, source import, quantities and upstream/downstream document links.
- [ ] DO partial SO fulfillment/manual DO, lot allocation and replacement, stale rowversion, posting/reversal; stock quantity, FIFO/CostLayer/cost valuation match Standard.
- [ ] Invoice source import incl. partial/multiple DO where applicable, standalone invoice, remaining quantities, money/tax/rounding, eligible rollback and downstream blocking; no live e-Invoice submission.
- [ ] If adding fields, clear vs unset/false/zero; retained exact revision/history and permissions.
- [ ] If adding rules, invalid save rejected with no orphan document, number or source link; other companies unaffected.
- [ ] Existing closed-period/future-date, concurrency/duplicate posting, atomicity, WIP/stock/costing, audit, permissions and downstream behavior preserved.
- [ ] Real SQL, browser/IIS and release compatibility accepted independently; customer activation permission recorded.

The historical DO coding proof was 291 passed / 0 failed / 7 opt-in SQL skips. That does not certify a new customer customization. Skips and health checks are not runtime acceptance.

### Common problems

| Problem | Safest action |
|---|---|
| Company still uses Standard | Check actual company/branch, effective activation, LIST vs ENTRY selection and branch override. Confirm GroupABC host, not Standard. |
| New page is not in dropdown | Verify compiled component, page ID/type/marker, reviewed manifest, supported menu and descriptor cap. |
| Page unavailable | Check health, package approval/version, binding, permissions. Restore matching release or approved Standard/reset; no bypass. |
| Extension Management access denied | Verify explicit deployment grant with current ERP UID/company. Ordinary admin role is insufficient. |
| SO/PO optional field not visible | Check embedded resource, catalogue digest, setting default and active override, package authority/activation, schema prerequisites and owner permissions. |
| Need field mandatory or validation | Use supported existing SO/PO canonical header validator if applicable; new custom field rules require review. |
| Need to rearrange standard internal fields | Wrapper cannot do it. Design a typed host presentation extension point instead of hiding controls or copying the transaction. |
| CN/DN descriptor rejected | CN/DN are not mapped. Follow section 8 developer integration. |
| Manifest/schema mismatch | Stop; inspect DBA/health and exact release, do not alter hashes or insert guessed policy rows. |
| Want to remove customization | Standard/reset at proper scope while compatible release present; separately review rule/settings and activation; keep history and audit. |

## 14. Quick reference: instruct your AI coding agent

For a normal customer UI request, use this short brief:

```text
Customer: [actual ERP company and branch]
Module: Sales Order / Delivery Order / Sales Invoice / other
Change type: presentation wrapper only
Screen: ENTRY and/or LIST
Requirement: [precise customer requirement]
Use existing GroupABC templates and pages.json identity.
Render host-owned ChildContent once; preserve menu rights,
service calls and owner transaction. Other companies unchanged.
Do not copy standard transaction code or change protected
quantity, WIP, costing, stock, posting, rollback, period,
future stock, concurrency, approval, numbering or source links.
For fields/rules or an unmapped module, propose a reviewed
extension seam first. Build and test; no live SQL/deployment/
customer activation.
```

### Further reading in this repository

- [RESUME_CHECKPOINT.md](RESUME_CHECKPOINT.md) — latest stage and held acceptance.
- [DO_CUSTOMIZATION_RESULT.md](DO_CUSTOMIZATION_RESULT.md) — DO templates and verification.
- [GATE4A_RUNBOOK.md](GATE4A_RUNBOOK.md) and [GATE4B_RUNBOOK.md](GATE4B_RUNBOOK.md) — commercial list/entry options and publish.
- [GATE5A_RUNBOOK.md](GATE5A_RUNBOOK.md) and [GATE5B_RUNBOOK.md](GATE5B_RUNBOOK.md) — SO/PO field contracts and database prerequisites.
- [GATE3_RUNBOOK.md](GATE3_RUNBOOK.md) — server rules.
- [GATE2_RUNBOOK.md](GATE2_RUNBOOK.md) — deployment grants and settings.
- [GATE6_IIS_RUNBOOK.md](GATE6_IIS_RUNBOOK.md) — release, IIS maintenance and rollback.
- Source: GroupABC.Customization/pages.json, Package.cs, ErpWeb.Extensions.Abstractions/ExtensionPages.cs, ErpWeb/Components/CommercialRouteMap.cs, CommercialExtensionOutlet.razor and ErpWeb.UI/Admin/AdminExtensions.razor.

**Remember:** One standard ERP, one customer customization project, controlled company/branch selection, unchanged core transactions.



