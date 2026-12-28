# Central Report Designer - installation and use

## Implemented source

- Administration > Report Centre provides copy-to-draft, native DevExpress Report Designer, synthetic sample preview, explicit save/publish, immutable published versions, copy/new version, retirement, discard and restore-as-draft. Existing report files are never overwritten. The custom editor is no longer presented to ERP users.
- All **35 registered transaction types** are supported in the centre: 9 Inventory, 7 Sales, 9 Procurement, 7 Production, 1 QA, 2 SubCon. The 26 original shipped templates are the frozen field/layout baseline. Nine missing types have protected starter layouts and separate read-only SQL views (see below).
- Existing company-specific original files can be copied when they conform to the reviewed field and layout profile. Unsupported custom controls, arbitrary data sources and unsupported documents fail closed; their legacy Print path is unchanged.
- Users can move/resize existing controls, resize supported bands, change supported font sizes, bold, alignment and colors, edit approved captions and insert safe labels/lines and approved company identity fields. Protected document fields, bindings, monetary captions, copy marks and original field dependencies cannot be removed or replaced. Arbitrary expressions, scripts, external images, data sources, sub-reports and object serialization are not accepted.
- Published versions appear next to original reports in the existing Print dialog. Explicit branch/company defaults pin one published version, never an automatically updated version. Branch default takes priority over company default; a retired or incompatible version is ignored. Clear a default to revert to the other applicable scope or original report. The assignment history is append-only.
- Dynamic reports are supported from the approved SQL-view field catalogue (up to 40 supported fields, 2,000 rows for the protected PDF path). They receive a generated synthetic starter layout, not a deserialized copy of an arbitrary dynamic REPX. Existing configured dynamic REPX, grid and Excel/CSV export remain unchanged. Source and policy stamps are verified against the live definition and authorization before preview/save/print; a changed definition requires a new version.
- Branch/company scope, draft ownership, current access/print/export, monetary permissions and immutable version/hash checks remain enforced. Invoice/PO keep the explicit protected print policy and provider/view parity. Other types use their existing authorized document read service, exact scoped document/revision/status, line identity/count, common monetary checks and unchanged projected SQL data during rendering.
- Native DevExpress designer runs directly in ErpWeb. The editor uses synthetic data; saved layout changes are projected into the approved typed layout contract.

## Manual local development installation

Configuration starts feature-off. Scripts default to review/rollback with an explicit database name; **no automatic schema migration or grants**. Run only on the intended development database first.

1. Build and publish ErpWeb normally. The Report Designer is embedded in the same application. No secondary application, certificate, key or IIS application is required.
2. In SSMS select the development database (e.g. ERPWeb). Set the script's @ExpectedDatabase to N'ERPWeb' and leave @Apply=0 for review. Set @Apply=1 to persist a reviewed installation:
   - scripts/create-report-layouts.sql - reporting-only layout/version/audit schema.
   - scripts/create-report-layout-defaults.sql - pinned default assignments and append-only history.
   - scripts/create-report-layout-additional-views.sql - nine new protected-only views (vw_RptLayout_*); never overwrites a differing existing view. The normal legacy view names are unchanged.
3. Ensure the existing 26 standard reporting views are installed. For the exact released PO view, scripts/upgrade-reporting-po-inclusive-tax.sql corrects only two report-view aggregate expressions. Do not overwrite a customized view; use its existing guarded review/apply process.
4. Synchronize ERP menus. Review/apply scripts/create-report-layout-centre-applicability.sql. Assign ACCESS and REPORT_VIEW using existing role management, optionally REPORT_MANAGE, REPORT_PUBLISH, REPORT_RETIRE, REPORT_ASSIGN and REPORT_COMPANY. Document permissions are still separately required.
5. In the selected environment enable Features:ReportLayouts, Features:ReportDesigner and (after installing the defaults table) Features:ReportDefaults. The Design action opens the native DevExpress Designer; configure the designer service as described below. When unavailable, the Design action is disabled instead of substituting a custom editor.

### Local SQL Express shortcut

From the repository root, run the following after building. The first command is a dry run; the remaining commands deliberately install the indicated reporting objects. Omit `-SqlUser sa` to use Windows authentication. SQL authentication prompts for a password without storing it.

```powershell
.\scripts\Install-CentralReportDesigner.ps1
.\scripts\Install-CentralReportDesigner.ps1 -Apply -ConfirmDatabase ERPWeb -SqlUser sa
# After ERP menu synchronization:
.\scripts\Install-CentralReportDesigner.ps1 -Phase Permissions -Apply -ConfirmDatabase ERPWeb -SqlUser sa
# Optional: exact released PO view correction, after reviewing the guarded upgrade:
.\scripts\Install-CentralReportDesigner.ps1 -Phase PoView -Apply -ConfirmDatabase ERPWeb -SqlUser sa
```

The default server is `.\SQLEXPRESS` and database is `ERPWeb`. The schema phase installs the three new SQL scripts in dependency order. It does not install the existing base reporting framework, activate flags, or grant permissions. Each SQL script has its own transaction; if one fails, earlier successful scripts remain installed and may be safely rerun after resolving the error.
### One-command interactive local setup and UAT

When the agent session cannot connect to local SQL Express, run `scripts/Setup-CentralReportDesigner-Uat.cmd` yourself from Windows. Type the exact database name ERPWeb to approve the reporting-only schema installation, then enter the local SQL login password when prompted. The setup:

1. Connects to the exact local ERPWeb database as sa and applies the existing guarded reporting-only schema scripts.
2. Installs the Report Centre permission catalogue if its menu exists, or starts the normal ERP and waits for its menu synchronization before applying the catalogue.
3. Starts ERP on a loopback-only address, opens Report Centre and leaves its console available for UAT.

The password is never written to a file or passed on a command line. The ERP application uses its existing development DefaultConnection configuration, so that connection must be usable from the Windows account running ERP. No role grants are automatic. Sign in to the existing development account and assign the necessary Report Centre actions to the UAT role through ERP Role Management. The existing PO report view is unchanged by default; optionally run the guarded correction separately using the prior documented command, or explicitly run the setup with `-CorrectPoView`.

For an already compiled current Debug build, run `Setup-CentralReportDesigner-Uat.cmd -NoBuild`. Otherwise the launcher builds the repository normally.

### Start the actual ERP UI for local UAT

After the reporting schema/permissions are installed and the chosen ERP role is assigned, double-click `scripts/Start-CentralReportDesigner-Uat.cmd`, or run:

```powershell
.\scripts\Start-CentralReportDesigner-Uat.ps1
```

Run ErpWeb directly in Visual Studio (F5) or optionally use the local launcher above. Enable Features:ReportLayouts, Features:ReportDesigner and Features:ReportDefaults as needed. Sign in with the existing ERP user and open Administration > Report Centre. No secondary app or key is required. The launcher does not install schema or grant permissions.

### Nine additional protected starter reports

| Module | Report |
| --- | --- |
| Sales | Quotation; Delivery Request (source-line history) |
| Procurement | Self-Billed Invoice, Self-Billed Credit Note, Self-Billed Debit Note; Sourcing (request lines) |
| QA | Quality Case (item inspection summary) |
| SubCon | Send Out; Receive Back |

These starters are available exclusively in Report Centre. Create a draft and publish it to expose the version in regular transaction printing. They are operational/current report copies; the self-billed reports do not produce or modify a legal original, e-invoice submission, or LHDN identity data. Sourcing and QA starter summaries do not replace detailed supplier-comparison/QA-disposition enquiries.

## Native DevExpress designer (single application)

ErpWeb hosts the native DevExpress designer and its authenticated callbacks directly. Use the existing ERP IIS deployment and permissions. No separate app, worker key or launch URL. Only approved synthetic data and supported layout edits are allowed; database connections, file/URL resources and scripts are restricted.

## User workflow

1. Administration > Report Centre. Select the transaction or dynamic report.
2. Choose an original or protected starter, give the report a name, choose current branch or authorized all-branch scope, and Create draft.
3. Click **Design** on the new draft to open the native DevExpress Report Designer inside ERP. Use its canvas, toolbox, Field List and Properties panel. Edit supported layout, approved captions and appearance, and add supported labels, lines or company fields. Save in DevExpress and click **Review changes**. The ERP guard rejects unsupported layout objects, data-source changes and unsafe expressions.
4. Review the sample PDF and Save draft or Publish this version.
5. Optionally select Set default for a published version in its own scope. Clear branch/company default using the corresponding action.
6. Open a transaction's Print dialog, or run a dynamic report and choose its layout. Select an original or published version. Draft documents are marked DRAFT; eligible released documents are CURRENT COPY. Legacy originals retain their existing behavior.

## Completion / remaining verification

The primary editing UI is the actual DevExpress DxReportDesigner, embedded in ErpWeb. The ERP manages authorization, protected typed layout, versioning and sample-PDF confirmation. Native UI save and publish should be verified in the running ERP after rebuilding. No additional reporting SQL installation is required.

No stock, WIP, costing, posting, rollback, approval, e-invoice state or print-counter logic was modified for this reporting change. Existing working changes elsewhere in the repository are not part of this feature.


