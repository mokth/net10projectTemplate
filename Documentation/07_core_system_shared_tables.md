# Shared Core, System, Numbering, Settings & Security Tables

> [!NOTE]
> Generated directly from `ErpWeb.Model.Data.AppDbContext` EF Core SQL Server metadata (`277` total tables) and entity source annotations.

## Module Summary Points

- **18 Core/System tables** shared across all 6 modules.
- **Tenancy & Organization**: `Company` holds tenant profile, LHDN MyInvois credentials/TIN/BRN, and pricing method. `MsDept` and `MsProject` provide company+branch cost-center and project dimensions used on Sales and Purchase documents.
- **Document Numbering & Dynamic Config**: `AdSmNum`, `AdSmNumDate`, and `MsRunningNo` manage auto-incrementing document numbers. `AdSmParam` stores module/company/branch overrides over code defaults (`AppSettingCatalogue`). `AdLookupValue` stores user-configurable descriptive lookups (Warehouse Type, Machine Type, Work Centre Class, Supplier Type/Subgroup).
- **RBAC Security & Audit**: `userlogin`, `Role`, `UserRoleMapping`, `Menu`, `Permission`, `MenuPermission`, and `RoleMenuPermission` govern UI/action access (`CanViewPrice` controls price visibility). `PasswordResetRequest`, `PasswordResetToken` (SHA-256 hashes only), and `SecurityAuditEvent` handle account recovery and security auditing.

## Table List & Quick Usage

| # | SQL Table | Entity Class | Role | Primary Key | Usage |
|---|---|---|---|---|---|
| 1 | [AdLookupValue](#adlookupvalue) | `AdLookupValue` | Configuration | `Uid` | Company-scoped configurable lookup master (`LookupType`, `Code`, `Description`, e.g., Warehouse Type, Machine Type, Work Centre Class, Supplier Type/Subgroup). |
| 2 | [AdSmNum](#adsmnum) | `AdSmNum` | Numbering | `CompanyCode`, `BranchCode`, `NumCd` | Document auto-numbering definition & counter table per company/branch/module/doc type (`Prefix`, `NextNo`, format). |
| 3 | [AdSmNumDate](#adsmnumdate) | `AdSmNumDate` | Numbering | `uid` | Date/period-segmented document numbering counter (`AdSmNumDate`) for monthly/yearly reset sequences. |
| 4 | [AdSmParam](#adsmparam) | `AdSmParam` | Configuration | `ParamId` | Dynamic key-value parameter override registry (`ModuleCode`, `ParamKey`, scoped to company/branch) backing `AppSettingCatalogue` (absence = code default). |
| 5 | [Company](#company) | `Company` | Master / Tenant | `CompanyId` | Company / tenant master (`CompanyCode`) storing legal name, addresses, LHDN MyInvois TIN/BRN/SST/MSIC/credentials, sales price method, and system defaults. |
| 6 | [Menu](#menu) | `Menu` | Security / UI | `MenuId` | Application navigation menu tree definition (`MenuCode`, parent, route, display order). |
| 7 | [MenuPermission](#menupermission) | `MenuPermission` | Security | `MenuId`, `PermissionId` | Defines which `Permission` actions are applicable to each `Menu`. |
| 8 | [MsDept](#msdept) | `MsDept` | Master | `CompanyCode`, `BranchCode`, `DeptCode` | Department reference master (`DeptCode`) per company/branch, referenced by Sales and Purchase transactions. |
| 9 | [MsProject](#msproject) | `MsProject` | Master | `CompanyCode`, `BranchCode`, `ProjCode` | Project reference master (`ProjCode`, budget) per company/branch, referenced by Sales and Purchase transactions. |
| 10 | [MsRunningNo](#msrunningno) | `MsRunningNo` | Numbering | `CompanyCode`, `DocKey` | Legacy/general running number generator table (`MsRunningNo`) used across modules. |
| 11 | [PasswordResetRequest](#passwordresetrequest) | `PasswordResetRequest` | Security | `PasswordResetRequestId` | Admin-assisted password reset request queue (records request metadata only; never stores passwords/tokens). |
| 12 | [PasswordResetToken](#passwordresettoken) | `PasswordResetToken` | Security | `PasswordResetTokenId` | Time-limited single-use email password-reset token table storing only SHA-256 token hashes (`UsedAtUtc`, `ExpiresAtUtc`). |
| 13 | [Permission](#permission) | `Permission` | Security | `PermissionId` | Granular action permission master (e.g., View, Create, Edit, Delete, Post, Approve). |
| 14 | [Role](#role) | `Role` | Security | `RoleId` | RBAC Role master defining named access roles. |
| 15 | [RoleMenuPermission](#rolemenupermission) | `RoleMenuPermission` | Security | `RoleMenuPermissionId` | Grants specific `Menu` + `Permission` rights to each `Role`. |
| 16 | [SecurityAuditEvent](#securityauditevent) | `SecurityAuditEvent` | Security Audit | `SecurityAuditEventId` | Append-only security audit log recording logins, role changes, and password reset events (never stores secrets). |
| 17 | [UserRoleMapping](#userrolemapping) | `UserRoleMapping` | Security | `UserUid`, `RoleId` | Many-to-many bridge assigning `UserLogin` users to `Role` records. |
| 18 | [userlogin](#userlogin) | `UserLogin` | Security | `uid` | User account master (`dbo.userlogin`) storing login credentials/hashes, company/branch access, active flag, and `CanViewPrice` visibility permission. |

---

## Detailed Table & Column Reference

### AdLookupValue
- **SQL Table:** `dbo.AdLookupValue` | **Entity:** `ErpWeb.Model.Entities.AdLookupValue` | **Role:** Configuration
- **Primary Key:** `Uid`
- **Foreign Keys:** None
- **Usage:** Company-scoped configurable lookup master (`LookupType`, `Code`, `Description`, e.g., Warehouse Type, Machine Type, Work Centre Class, Supplier Type/Subgroup).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Uid` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `Code` | `Code` | `nvarchar(50)` | NOT NULL | - | Code. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `Description` | `Description` | `nvarchar(150)` | NOT NULL | - | Description. |
| `IsActive` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LookupType` | `LookupType` | `nvarchar(40)` | NOT NULL | - | Controlled family name â€” see `AdLookupTypes`. Never freely typed by a user. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SortOrder` | `SortOrder` | `int` | NOT NULL | Def=`0` | Sort order. |

### AdSmNum
- **SQL Table:** `dbo.AdSmNum` | **Entity:** `ErpWeb.Model.Entities.AdSmNum` | **Role:** Numbering
- **Primary Key:** `CompanyCode`, `BranchCode`, `NumCd`
- **Foreign Keys:** None
- **Usage:** Document auto-numbering definition & counter table per company/branch/module/doc type (`Prefix`, `NextNo`, format).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `NumCd` | `NumCd` | `nvarchar(10)` | NOT NULL | PK | Number code. |
| `Created` | `Created` | `datetime` | NULL | - | Timestamp when the record was created. |
| `LocationCode` | `LocationCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `NumDes` | `NumDes` | `nvarchar(30)` | NULL | - | Number des. |
| `Prefix` | `Prefix` | `nvarchar(10)` | NULL | - | Prefix. |
| `Seq` | `Seq` | `bigint` | NOT NULL | Def=`0` | Sequence. |
| `TotLength` | `TotLength` | `smallint` | NOT NULL | Def=`0` | Total length. |
| `Updated` | `Updated` | `datetime` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UpdatedUID` | `UpdatedUID` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `UserID` | `UserID` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |

### AdSmNumDate
- **SQL Table:** `dbo.AdSmNumDate` | **Entity:** `ErpWeb.Model.Entities.AdSmNumDate` | **Role:** Numbering
- **Primary Key:** `uid`
- **Foreign Keys:** None
- **Usage:** Date/period-segmented document numbering counter (`AdSmNumDate`) for monthly/yearly reset sequences.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `uid` | `Uid` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `Created` | `Created` | `datetime` | NULL | - | Timestamp when the record was created. |
| `LocationCode` | `LocationCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `Month` | `Month` | `smallint` | NULL | - | Month. |
| `NumCd` | `NumCd` | `nvarchar(20)` | NULL | - | Number code. |
| `NumDes` | `NumDes` | `nvarchar(30)` | NULL | - | Number des. |
| `NumberingDelimeter` | `NumberingDelimeter` | `nvarchar(5)` | NULL | - | Numbering delimeter. |
| `NumberingFormat` | `NumberingFormat` | `nvarchar(50)` | NULL | - | Numbering format. |
| `Prefix` | `Prefix` | `nvarchar(20)` | NULL | - | Prefix. |
| `RowVersion` | `RowVersion` | `rowversion` | NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Seq` | `Seq` | `bigint` | NULL | - | Sequence. |
| `TotLength` | `TotLength` | `smallint` | NULL | - | Total length. |
| `Updated` | `Updated` | `datetime` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UserID` | `UserID` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Year` | `Year` | `smallint` | NULL | - | Year. |

### AdSmParam
- **SQL Table:** `dbo.AdSmParam` | **Entity:** `ErpWeb.Model.Entities.AdSmParam` | **Role:** Configuration
- **Primary Key:** `ParamId`
- **Foreign Keys:** None
- **Usage:** Dynamic key-value parameter override registry (`ModuleCode`, `ParamKey`, scoped to company/branch) backing `AppSettingCatalogue` (absence = code default).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ParamId` | `ParamId` | `int` | NOT NULL | PK, Identity, Def=`0` | Param id. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NULL | - | Set for BRANCH scope only. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NULL | - | Set for COMPANY and BRANCH scopes; NULL for GLOBAL. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime` | NULL | - | UTC/system timestamp when the record was created. |
| `IsActive` | `IsActive` | `bit` | NOT NULL | Def=`False` | Reserved for a future soft-disable. Clearing a value DELETEs the row rather than deactivating it, so `CK_AdSmParam_OneValue` can never be violated and no inactive rows accumulate behind the filtered unique index. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime` | NULL | - | Timestamp when the record was last modified. |
| `ModuleCode` | `ModuleCode` | `nvarchar(20)` | NOT NULL | - | Module that owns the setting â€” see `AppSettingModules`. Deliberately not constrained by a CHECK, so adding a module later costs no DDL. |
| `ParamKey` | `ParamKey` | `nvarchar(60)` | NOT NULL | - | Key within the module, e.g. `PRICE_METHOD`. Must exist in the catalogue. |
| `Remark` | `Remark` | `nvarchar(400)` | NULL | - | Free-text operational/document remarks. |
| `RowVersion` | `RowVersion` | `rowversion` | NULL | RowVersion/Computed | Optimistic concurrency token. The edit view model must carry the value it loaded and the update path must set it as the original value; without that a concurrent update is undetectable and the second write silently wins. |
| `ScopeCode` | `ScopeCode` | `nvarchar(10)` | NOT NULL | - | `GLOBAL`, `COMPANY` or `BRANCH`. |
| `ValueDate` | `ValueDate` | `date` | NULL | - | Value date. |
| `ValueFlag` | `ValueFlag` | `bit` | NULL | - | Value indicator flag. |
| `ValueNumber` | `ValueNumber` | `decimal(28,10)` | NULL | - | Value number. |
| `ValueText` | `ValueText` | `nvarchar(400)` | NULL | - | Text and token values. Tokens are persisted in canonical UPPER CASE so a stored value can never fail to match its definition because of casing. |

### Company
- **SQL Table:** `dbo.Company` | **Entity:** `ErpWeb.Model.Entities.Company` | **Role:** Master / Tenant
- **Primary Key:** `CompanyId`
- **Foreign Keys:** None
- **Usage:** Company / tenant master (`CompanyCode`) storing legal name, addresses, LHDN MyInvois TIN/BRN/SST/MSIC/credentials, sales price method, and system defaults.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyId` | `CompanyId` | `int` | NOT NULL | PK, Identity, Def=`0` | Company id. |
| `Address1` | `Address1` | `nvarchar(100)` | NULL | - | Address 1. |
| `Address2` | `Address2` | `nvarchar(100)` | NULL | - | Address 2. |
| `Address3` | `Address3` | `nvarchar(100)` | NULL | - | Address 3. |
| `City` | `City` | `nvarchar(50)` | NULL | - | City. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CompanyName` | `CompanyName` | `nvarchar(100)` | NOT NULL | - | Company name. |
| `Country` | `Country` | `nvarchar(50)` | NULL | - | Country. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `CurrencyCode` | `CurrencyCode` | `nvarchar(3)` | NULL | - | Currency code. |
| `EInvBizDescription` | `EInvBizDescription` | `nvarchar(300)` | NULL | - | Business description registered with LHDN (supplier party "biz desc"). |
| `EInvCountryCode` | `EInvCountryCode` | `nvarchar(10)` | NULL | - | LHDN country code for the supplier address. |
| `EInvDocumentVersion` | `EInvDocumentVersion` | `nvarchar(10)` | NULL | - | LHDN document version for this company (e.g. 1.0 / 1.1). Blank falls back to the app setting. |
| `EInvEnabled` | `EInvEnabled` | `bit` | NOT NULL | Def=`False` | Whether LHDN e-Invoice submission is enabled for this company. |
| `EInvMSICCode` | `EInvMsicCode` | `nvarchar(20)` | NULL | - | MSIC code / industry classification code required by the LHDN supplier party. |
| `EInvOnBehalfTin` | `EInvOnBehalfTin` | `nvarchar(50)` | NULL | - | Intermediary on-behalf TIN. Blank when the company submits directly. |
| `EInvRegType` | `EInvRegType` | `nvarchar(20)` | NULL | - | LHDN registration identity type: NRIC, PASSPORT, BRN or ARMY. |
| `EInvSstNo` | `EInvSstNo` | `nvarchar(50)` | NULL | - | SST registration number, when applicable. |
| `EInvStateCode` | `EInvStateCode` | `nvarchar(10)` | NULL | - | LHDN state code for the supplier address. |
| `Email` | `Email` | `nvarchar(100)` | NULL | - | Email. |
| `Fax` | `Fax` | `nvarchar(30)` | NULL | - | Fax. |
| `FiscalYearStartMonth` | `FiscalYearStartMonth` | `tinyint` | NULL | - | Fiscal year start month. |
| `IsActive` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LegalName` | `LegalName` | `nvarchar(150)` | NULL | - | Legal name. |
| `LogoUrl` | `LogoUrl` | `nvarchar(500)` | NULL | - | Logo url. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `Phone` | `Phone` | `nvarchar(30)` | NULL | - | Phone. |
| `PostCode` | `PostCode` | `nvarchar(20)` | NULL | - | Post code. |
| `RegistrationNo` | `RegistrationNo` | `nvarchar(50)` | NULL | - | Registration number. |
| `SalesPriceMethod` | `SalesPriceMethod` | `nvarchar(32)` | NULL | - | Per-company sales pricing method â€” which price SOURCES are eligible when resolving a sales line price (`CUSTOMER_ITEM_AND_LIST` / `CUSTOMER_ITEM_ONLY` / `PRICE_LIST_ONLY` / `ITEM_DEFAULT_ONLY`). NULL or blank means `CUSTOMER_ITEM_AND_LIST` (the full specificity chain), so a company created before this column existed keeps the shipped behaviour. The token list and the mode-to-source map live in `ErpWeb.Core.Sales.SaCompanyPriceMethod`; this entity only carries the value, so the model layer takes no dependency on Core. |
| `State` | `State` | `nvarchar(50)` | NULL | - | State. |
| `TaxNo` | `TaxNo` | `nvarchar(50)` | NULL | - | Tax number. |
| `TimeZoneId` | `TimeZoneId` | `nvarchar(64)` | NULL | - | Time zone id. |
| `Website` | `Website` | `nvarchar(200)` | NULL | - | Website. |

### Menu
- **SQL Table:** `dbo.Menu` | **Entity:** `ErpWeb.Model.Entities.Menu` | **Role:** Security / UI
- **Primary Key:** `MenuId`
- **Foreign Keys:** `(ParentMenuId)` -> `Menu(MenuId)`
- **Usage:** Application navigation menu tree definition (`MenuCode`, parent, route, display order).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `MenuId` | `MenuId` | `int` | NOT NULL | PK, Identity, Def=`0` | Menu id. |
| `AlwaysVisible` | `AlwaysVisible` | `bit` | NOT NULL | Def=`False` | Always visible. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `Icon` | `Icon` | `nvarchar(100)` | NULL | - | Icon. |
| `IsActive` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `MenuCode` | `MenuCode` | `nvarchar(50)` | NOT NULL | - | Menu code. |
| `MenuName` | `MenuName` | `nvarchar(100)` | NOT NULL | - | Menu name. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `ParentMenuId` | `ParentMenuId` | `int` | NULL | FK | Parent menu id. (FK -> `Menu.MenuId`) |
| `Route` | `Route` | `nvarchar(200)` | NULL | - | Route. |
| `SortOrder` | `SortOrder` | `int` | NOT NULL | Def=`0` | Sort order. |

### MenuPermission
- **SQL Table:** `dbo.MenuPermission` | **Entity:** `ErpWeb.Model.Entities.MenuPermission` | **Role:** Security
- **Primary Key:** `MenuId`, `PermissionId`
- **Foreign Keys:** `(MenuId)` -> `Menu(MenuId)`, `(PermissionId)` -> `Permission(PermissionId)`
- **Usage:** Defines which `Permission` actions are applicable to each `Menu`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `MenuId` | `MenuId` | `int` | NOT NULL | PK, FK, Def=`0` | Menu id. (FK -> `Menu.MenuId`) |
| `PermissionId` | `PermissionId` | `int` | NOT NULL | PK, FK, Def=`0` | Permission id. (FK -> `Permission.PermissionId`) |
| `IsActive` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `SortOrder` | `SortOrder` | `int` | NOT NULL | Def=`0` | Sort order. |

### MsDept
- **SQL Table:** `dbo.MsDept` | **Entity:** `ErpWeb.Model.Entities.MsDept` | **Role:** Master
- **Primary Key:** `CompanyCode`, `BranchCode`, `DeptCode`
- **Foreign Keys:** None
- **Usage:** Department reference master (`DeptCode`) per company/branch, referenced by Sales and Purchase transactions.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `DeptCode` | `DeptCode` | `nvarchar(20)` | NOT NULL | PK | Department code (`MsDept.DeptCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `DeptName` | `DeptName` | `nvarchar(100)` | NULL | - | Dept name. |
| `GlCode` | `GlCode` | `nvarchar(20)` | NULL | - | Cost-centre GL code (nvarchar(20), matching the other GL-code columns). |
| `IsActive` | `IsActive` | `bit` | NOT NULL | Def=`False` | Active status flag (`1` = active, `0` = inactive). |
| `ManagerEmpId` | `ManagerEmpId` | `nvarchar(20)` | NULL | - | Free text â€” no employee master exists in this scope. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RowVersion` | `RowVersion` | `rowversion` | NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### MsProject
- **SQL Table:** `dbo.MsProject` | **Entity:** `ErpWeb.Model.Entities.MsProject` | **Role:** Master
- **Primary Key:** `CompanyCode`, `BranchCode`, `ProjCode`
- **Foreign Keys:** None
- **Usage:** Project reference master (`ProjCode`, budget) per company/branch, referenced by Sales and Purchase transactions.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `ProjCode` | `ProjCode` | `nvarchar(20)` | NOT NULL | PK | Project code (`MsProject.ProjCode`). |
| `BudgetAmnt` | `BudgetAmnt` | `decimal(18,4)` | NULL | - | Budget only â€” actual cost is derived from transactions. |
| `CloseDate` | `CloseDate` | `datetime2` | NULL | - | Close date. |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `CustCode` | `CustCode` | `nvarchar(20)` | NULL | - | Customer / contract link, same company scope as SaCust. |
| `DeptCode` | `DeptCode` | `nvarchar(20)` | NULL | - | Default department for the project (logical FK to MsDept). |
| `EndDate` | `EndDate` | `datetime2` | NULL | - | End date. |
| `ManagerEmpId` | `ManagerEmpId` | `nvarchar(20)` | NULL | - | Free text â€” no employee master exists in this scope. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `ProjName` | `ProjName` | `nvarchar(150)` | NULL | - | Proj name. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RowVersion` | `RowVersion` | `rowversion` | NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `StartDate` | `StartDate` | `datetime2` | NULL | - | Start date. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | ACTIVE / CLOSED. |

### MsRunningNo
- **SQL Table:** `dbo.MsRunningNo` | **Entity:** `ErpWeb.Model.Entities.MsRunningNo` | **Role:** Numbering
- **Primary Key:** `CompanyCode`, `DocKey`
- **Foreign Keys:** None
- **Usage:** Legacy/general running number generator table (`MsRunningNo`) used across modules.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `DocKey` | `DocKey` | `nvarchar(20)` | NOT NULL | PK | Doc key. |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `LastNo` | `LastNo` | `int` | NOT NULL | Def=`0` | Last number. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |

### PasswordResetRequest
- **SQL Table:** `dbo.PasswordResetRequest` | **Entity:** `ErpWeb.Model.Entities.PasswordResetRequest` | **Role:** Security
- **Primary Key:** `PasswordResetRequestId`
- **Foreign Keys:** `(UserUid)` -> `userlogin(uid)`
- **Usage:** Admin-assisted password reset request queue (records request metadata only; never stores passwords/tokens).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `PasswordResetRequestId` | `PasswordResetRequestId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Password reset request id. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `RequestedAtUtc` | `RequestedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Requested timestamp (UTC). |
| `ResolvedAtUtc` | `ResolvedAtUtc` | `datetime2` | NULL | - | Resolved timestamp (UTC). |
| `ResolvedBy` | `ResolvedBy` | `nvarchar(10)` | NULL | - | Resolved user ID. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `UserUid` | `UserUid` | `int` | NOT NULL | FK, Def=`0` | User unique ID. (FK -> `userlogin.uid`) |

### PasswordResetToken
- **SQL Table:** `dbo.PasswordResetToken` | **Entity:** `ErpWeb.Model.Entities.PasswordResetToken` | **Role:** Security
- **Primary Key:** `PasswordResetTokenId`
- **Foreign Keys:** `(UserUid)` -> `userlogin(uid)`
- **Usage:** Time-limited single-use email password-reset token table storing only SHA-256 token hashes (`UsedAtUtc`, `ExpiresAtUtc`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `PasswordResetTokenId` | `PasswordResetTokenId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Password reset token id. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `ExpiresAtUtc` | `ExpiresAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Expires timestamp (UTC). |
| `RequestedIp` | `RequestedIp` | `nvarchar(45)` | NULL | - | Requester IP, for abuse investigation. Not used for any authorization decision. |
| `TokenHash` | `TokenHash` | `nvarchar(64)` | NOT NULL | - | Uppercase hex SHA-256 of the raw token. The raw token exists only in the email. |
| `UsedAtUtc` | `UsedAtUtc` | `datetime2` | NULL | - | Null until redeemed. Non-null means the token can never be used again. |
| `UserUid` | `UserUid` | `int` | NOT NULL | FK, Def=`0` | User unique ID. (FK -> `userlogin.uid`) |

### Permission
- **SQL Table:** `dbo.Permission` | **Entity:** `ErpWeb.Model.Entities.Permission` | **Role:** Security
- **Primary Key:** `PermissionId`
- **Foreign Keys:** None
- **Usage:** Granular action permission master (e.g., View, Create, Edit, Delete, Post, Approve).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `PermissionId` | `PermissionId` | `int` | NOT NULL | PK, Identity, Def=`0` | Permission id. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `Description` | `Description` | `nvarchar(250)` | NULL | - | Description. |
| `IsActive` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `PermissionCode` | `PermissionCode` | `nvarchar(50)` | NOT NULL | - | Permission code. |
| `PermissionName` | `PermissionName` | `nvarchar(100)` | NOT NULL | - | Permission name. |
| `PermissionType` | `PermissionType` | `nvarchar(20)` | NOT NULL | - | Permission type. |
| `SortOrder` | `SortOrder` | `int` | NOT NULL | Def=`0` | Sort order. |

### Role
- **SQL Table:** `dbo.Role` | **Entity:** `ErpWeb.Model.Entities.Role` | **Role:** Security
- **Primary Key:** `RoleId`
- **Foreign Keys:** None
- **Usage:** RBAC Role master defining named access roles.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `RoleId` | `RoleId` | `int` | NOT NULL | PK, Identity, Def=`0` | Role id. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `IsActive` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `RoleCode` | `RoleCode` | `nvarchar(20)` | NOT NULL | - | Role code. |
| `RoleName` | `RoleName` | `nvarchar(100)` | NOT NULL | - | Role name. |

### RoleMenuPermission
- **SQL Table:** `dbo.RoleMenuPermission` | **Entity:** `ErpWeb.Model.Entities.RoleMenuPermission` | **Role:** Security
- **Primary Key:** `RoleMenuPermissionId`
- **Foreign Keys:** `(MenuId)` -> `Menu(MenuId)`, `(PermissionId)` -> `Permission(PermissionId)`, `(RoleId)` -> `Role(RoleId)`
- **Usage:** Grants specific `Menu` + `Permission` rights to each `Role`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `RoleMenuPermissionId` | `RoleMenuPermissionId` | `int` | NOT NULL | PK, Identity, Def=`0` | Role menu permission id. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `IsAllowed` | `IsAllowed` | `bit` | NOT NULL | Def=`False` | Flag indicating whether allowed. |
| `MenuId` | `MenuId` | `int` | NOT NULL | FK, Def=`0` | Menu id. (FK -> `Menu.MenuId`) |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `PermissionId` | `PermissionId` | `int` | NOT NULL | FK, Def=`0` | Permission id. (FK -> `Permission.PermissionId`) |
| `RoleId` | `RoleId` | `int` | NOT NULL | FK, Def=`0` | Role id. (FK -> `Role.RoleId`) |

### SecurityAuditEvent
- **SQL Table:** `dbo.SecurityAuditEvent` | **Entity:** `ErpWeb.Model.Entities.SecurityAuditEvent` | **Role:** Security Audit
- **Primary Key:** `SecurityAuditEventId`
- **Foreign Keys:** None
- **Usage:** Append-only security audit log recording logins, role changes, and password reset events (never stores secrets).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `SecurityAuditEventId` | `SecurityAuditEventId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Security audit event id. |
| `ActorUid` | `ActorUid` | `int` | NULL | - | Actor unique ID. |
| `ActorUserId` | `ActorUserId` | `nvarchar(10)` | NULL | - | Actor user id. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `Details` | `Details` | `nvarchar(500)` | NULL | - | Details. |
| `EventType` | `EventType` | `nvarchar(50)` | NOT NULL | - | Event type. |
| `NewValue` | `NewValue` | `nvarchar(200)` | NULL | - | New value. |
| `OccurredAtUtc` | `OccurredAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Occurred timestamp (UTC). |
| `OldValue` | `OldValue` | `nvarchar(200)` | NULL | - | Old value. |
| `Outcome` | `Outcome` | `nvarchar(20)` | NOT NULL | - | Outcome. |
| `TargetUid` | `TargetUid` | `int` | NULL | - | Target unique ID. |

### UserRoleMapping
- **SQL Table:** `dbo.UserRoleMapping` | **Entity:** `ErpWeb.Model.Entities.UserRoleMapping` | **Role:** Security
- **Primary Key:** `UserUid`, `RoleId`
- **Foreign Keys:** `(RoleId)` -> `Role(RoleId)`, `(UserUid)` -> `userlogin(uid)`
- **Usage:** Many-to-many bridge assigning `UserLogin` users to `Role` records.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UserUid` | `UserUid` | `int` | NOT NULL | PK, FK, Def=`0` | User unique ID. (FK -> `userlogin.uid`) |
| `RoleId` | `RoleId` | `int` | NOT NULL | PK, FK, Def=`0` | Role id. (FK -> `Role.RoleId`) |

### userlogin
- **SQL Table:** `dbo.userlogin` | **Entity:** `ErpWeb.Model.Entities.UserLogin` | **Role:** Security
- **Primary Key:** `uid`
- **Foreign Keys:** None
- **Usage:** User account master (`dbo.userlogin`) storing login credentials/hashes, company/branch access, active flag, and `CanViewPrice` visibility permission.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `uid` | `uid` | `int` | NOT NULL | PK, Identity, Def=`0` | Uid. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CanViewPrice` | `CanViewPrice` | `bit` | NOT NULL | Def=`False` | Permission/capability flag for view unit price. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `ImagePath` | `ImagePath` | `nvarchar(100)` | NULL | - | Image path. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NOT NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `Updated` | `Updated` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UpdatedUID` | `UpdatedUID` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `UserID` | `UserID` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `active` | `active` | `bit` | NULL | - | Active status flag (`1` = active, `0` = inactive). |
| `changepass` | `changepass` | `bit` | NOT NULL | Def=`False` | Changepass. |
| `email` | `email` | `nvarchar(50)` | NULL | - | Email. |
| `id` | `id` | `nvarchar(10)` | NOT NULL | - | Id. |
| `mobileno` | `mobileno` | `nvarchar(20)` | NULL | - | Mobileno. |
| `name` | `name` | `nvarchar(50)` | NOT NULL | - | Name. |
| `password` | `password` | `nvarchar(100)` | NOT NULL | - | Password. |
| `userlevel` | `userlevel` | `nvarchar(20)` | NULL | - | Userlevel. |
