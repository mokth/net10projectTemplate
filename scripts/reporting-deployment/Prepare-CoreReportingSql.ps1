[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateLength(1,128)][string]$TargetServer,
    [Parameter(Mandatory)][ValidateLength(1,128)][string]$TargetDatabase
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if ((& git -C $repo branch --show-current).Trim() -ne 'main') { throw 'Core reporting deployment targets main only.' }
if ($TargetServer -ne $TargetServer.Trim() -or $TargetDatabase -ne $TargetDatabase.Trim() -or
    $TargetServer -match '[\x00-\x1F]' -or $TargetDatabase -match '[\x00-\x1F]' -or
    $TargetServer -match '__(SERVER|DATABASE|PACKAGE)__' -or $TargetDatabase -match '__(SERVER|DATABASE|PACKAGE)__' -or
    $TargetDatabase -match '^(master|model|msdb|tempdb|RptGate0_.*)$') { throw 'Explicit non-system, non-scratch database and exact server name required.' }
# This is an offline generator. It never opens SQL, reads secrets or modifies config.
# Quote values as SQL Unicode literals, not SQLCMD substitutions or identifiers.
$server = "N'" + $TargetServer.Replace("'", "''") + "'"
$database = "N'" + $TargetDatabase.Replace("'", "''") + "'"
$packageId=[Guid]::NewGuid().ToString('N')
$guard = @'
-- DBA must execute this file only after separate release approval and backup.
-- Exact expected names are generated from the owner-approved target.
IF DB_ID() <= 4 OR DB_NAME() COLLATE Latin1_General_100_CI_AS LIKE N'RptGate0[_]%'
 OR DB_NAME() COLLATE Latin1_General_100_BIN2 <> __DATABASE__ COLLATE Latin1_General_100_BIN2
 OR DATALENGTH(DB_NAME()) <> DATALENGTH(__DATABASE__)
 OR ISNULL(CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),N'') COLLATE Latin1_General_100_BIN2 <> __SERVER__ COLLATE Latin1_General_100_BIN2
 OR DATALENGTH(CONVERT(nvarchar(128),SERVERPROPERTY('ServerName'))) <> DATALENGTH(__SERVER__)
 THROW 51500,'Wrong SQL instance or database; no reporting changes made.',1;
IF ISNULL(CONVERT(nvarchar(64),SESSION_CONTEXT(N'RptCoreReleaseApproval')),N'') COLLATE Latin1_General_100_BIN2 <> N'APPROVED_CORE_V2'
 THROW 51501,'Set explicit session approval only after reviewing the deployment package.',1;
IF @@TRANCOUNT<>0 THROW 51502,'Run reporting deployment outside a transaction.',1;
IF NOT EXISTS(SELECT 1 FROM sys.databases WHERE database_id=DB_ID() AND snapshot_isolation_state=1 AND is_read_only=0)
 THROW 51503,'Writable database and ALLOW_SNAPSHOT_ISOLATION ON required; no setting changed.',1;
'@
$guard=$guard.Replace('__DATABASE__',$database).Replace('__SERVER__',$server)
$requirePreflight="IF ISNULL(CONVERT(nvarchar(32),SESSION_CONTEXT(N'RptCorePreflight')),N'') <> N'$packageId' THROW 51510,'Run successful 00-preflight.sql in this same session first.',1;`r`n"
$header="-- Core reporting production deployment CANDIDATE. Generated offline. Do not execute before acceptance.`r`nSET NOCOUNT ON;`r`nSET XACT_ABORT ON;`r`n"
$inputs=@(
    @{Source='create-reporting-framework-v2.sql'; Output='01-reporting-schema-v2.sql'; Error=51300},
    @{Source='create-reporting-views-v1.sql'; Output='02-reporting-views-v1.sql'; Error=51400},
    @{Source='create-reporting-runtime-grants-v2.sql'; Output='03-reporting-runtime-role-v2.sql'; Error=51420},
    @{Source='create-reporting-menu-applicability.sql'; Output='04-reporting-document-applicability.sql'; Error=51430},
    @{Source='create-reporting-management-applicability.sql'; Output='05-reporting-management-applicability.sql'; Error=51440}
)
$preflight=@'
-- Read-only checks: fresh reporting installation only; never upgrade a v1 or partial schema here.
IF EXISTS(SELECT 1 FROM sys.objects WHERE schema_id=SCHEMA_ID(N'dbo') AND name IN
 (N'RptTemplate',N'RptTemplateDraft',N'RptTemplateVersion',N'RptSystemVersion',N'RptAssignment',N'RptExecutionLog',N'RptSchemaManifest',
 N'vw_RptSaInvoiceHdr_v1',N'vw_RptSaInvoiceDtl_v1',N'vw_RptPoOrderHdr_v1',N'vw_RptPoOrderDtl_v1'))
 OR DATABASE_PRINCIPAL_ID(N'RptReportingRuntime') IS NOT NULL
 THROW 51504,'Existing reporting objects/principal require separate migration or recovery review.',1;
DECLARE @required TABLE(Name sysname PRIMARY KEY);
INSERT @required VALUES(N'SaInvoice'),(N'SaInvoiceDetail'),(N'POOrder'),(N'PODetail'),(N'Company'),(N'SaCust'),(N'Menu'),(N'Permission'),(N'MenuPermission'),(N'RoleMenuPermission');
IF EXISTS(SELECT 1 FROM @required WHERE OBJECT_ID(N'dbo.'+QUOTENAME(Name),N'U') IS NULL)
 THROW 51505,'Expected ERP source/security objects absent.',1;
IF EXISTS(SELECT 1 FROM sys.columns c JOIN sys.tables t ON t.object_id=c.object_id
 JOIN @required r ON r.Name=t.name WHERE t.schema_id=SCHEMA_ID(N'dbo') AND c.name IN(N'CompanyCode',N'BranchCode')
 AND c.collation_name IS NOT NULL AND c.collation_name<>CONVERT(sysname,DATABASEPROPERTYEX(DB_NAME(),'Collation')))
 THROW 51506,'ERP scope column collation differs from reporting schema contract; review before installation.',1;
IF (SELECT COUNT(*) FROM dbo.Menu WHERE MenuCode IN(N'SA_INVOICE',N'PO_ORDER') AND IsActive=1)<>2
 THROW 51507,'Required active menu catalogue absent.',1;
IF (SELECT COUNT(*) FROM dbo.Permission WHERE PermissionCode IN(N'PRINT',N'EXPORT',N'VIEW_PRICE',N'VIEW_COST') AND IsActive=1)<>4
 THROW 51508,'Required active document permission catalogue absent.',1;
SELECT DB_NAME() AS TargetDatabase,CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')) AS TargetServer,
 N'PASS: preliminary checks only; DBA must review schema, permissions, backup and staging evidence' AS Status;
'@
$markPreflight="EXEC sys.sp_set_session_context @key=N'RptCorePreflight',@value=N'$packageId',@read_only=1;`r`n"
$files=[ordered]@{'00-preflight.sql'=($header+$guard+"`r`n"+$preflight+"`r`n"+$markPreflight)}
$sourceHashes=[ordered]@{}
foreach($i in $inputs){
    $path=Join-Path $repo ('scripts/'+$i.Source)
    $sql=[System.IO.File]::ReadAllText($path)
    $sourceHashes[$i.Source]=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
    # Extract only the proven body, preserving the scratch source untouched. Fail if its guard changes.
    $pattern='(?ms)^IF DB_NAME\(\).*?\bTHROW\s+'+$i.Error+',[^;]*;\s*\r?\n'
    $matches=[regex]::Matches($sql,$pattern)
    if($matches.Count -ne 1){throw "Unexpected scratch guard in $($i.Source); review before generating."}
    $body=$sql.Substring($matches[0].Index+$matches[0].Length)
    if($body -match 'RptGate0_|SESSION_CONTEXT\(N.RptPhase2'){throw "Unexpected residual scratch guard: $($i.Source)"}
    if($i.Error -eq 51300){
        # First install only. The scratch schema's matching-manifest path is not a trusted upgrade.
        $body="IF OBJECT_ID(N'dbo.RptSchemaManifest') IS NOT NULL THROW 51509,'Existing manifest requires separate review.',1;`r`n"+$body
    }
    if($i.Error -eq 51400){
        # Never overwrite a customer's pre-existing view. All four CREATEs are transactional.
        if(([regex]::Matches($body,'CREATE OR ALTER VIEW dbo\.vw_Rpt')).Count -ne 4){throw 'Unexpected view contract; review.'}
        $body=$body.Replace('CREATE OR ALTER VIEW dbo.vw_Rpt','CREATE VIEW dbo.vw_Rpt')
    }
    if($i.Error -eq 51440){$body=$body.Replace("N'RPTPROOF'","N'RPTCORE'")}
    $files[$i.Output]=$header+$guard+"`r`n"+$requirePreflight+$body
}
$postflight=@'
-- Preliminary DDL verification as the installer, BEFORE separately approved role membership.
IF (SELECT COUNT(*) FROM dbo.RptSchemaManifest WHERE VersionNo=2)<>1
 THROW 51511,'Schema version not installed.',1;
IF (SELECT COUNT(*) FROM dbo.RptSystemVersion WHERE SystemKey='STANDARD_REPX' AND VersionNo=1 AND FieldSchemaVersion=1
 AND ((ReportCode='SA_INVOICE' AND LayoutHash=0xFC0F667EC8B5F034FB0A5511219BC2C8868D45C186F0BE9A5DE64703643A673F)
 OR (ReportCode='PO_ORDER' AND LayoutHash=0x50D1C71C9BC23AF645EC8811DE4433549FEB4615F1D3AC7B5A2A7198DC02D6CE)))<>2
 THROW 51512,'Protected version metadata mismatch.',1;
IF (SELECT COUNT(*) FROM sys.views WHERE schema_id=SCHEMA_ID(N'dbo') AND name IN
 (N'vw_RptSaInvoiceHdr_v1',N'vw_RptSaInvoiceDtl_v1',N'vw_RptPoOrderHdr_v1',N'vw_RptPoOrderDtl_v1'))<>4
 THROW 51513,'Reporting view contract incomplete.',1;
IF (SELECT COUNT(*) FROM sys.triggers WHERE is_disabled=0 AND name IN
 (N'TR_RptTemplateVersion_Immutable',N'TR_RptSystemVersion_Immutable',N'TR_RptExecutionLog_AppendOnly'))<>3
 THROW 51514,'Immutable/audit triggers missing or disabled.',1;
IF DATABASE_PRINCIPAL_ID(N'RptReportingRuntime') IS NULL OR EXISTS(SELECT 1 FROM sys.database_role_members
 WHERE role_principal_id=DATABASE_PRINCIPAL_ID(N'RptReportingRuntime') OR member_principal_id=DATABASE_PRINCIPAL_ID(N'RptReportingRuntime'))
 THROW 51515,'Runtime role absent or already has membership; separate review required.',1;
SELECT o.name AS ObjectName,p.permission_name,p.state_desc,p.minor_id
 FROM sys.database_permissions p LEFT JOIN sys.objects o ON p.major_id=o.object_id
 WHERE p.grantee_principal_id=DATABASE_PRINCIPAL_ID(N'RptReportingRuntime') ORDER BY o.name,p.permission_name,p.minor_id;
SELECT N'PASS: preliminary installation metadata; effective permissions and real staging UAT still required' AS Status;
'@
$files['06-postflight.sql']=$header+$guard+"`r`n"+$requirePreflight+$postflight+"`r`n"
$runtimeCheck=@'
-- Separate session: connect using the intended dedicated ReportingRuntime account,
-- after independently approved provisioning. This is read-only and never grants rights.
IF ISNULL(IS_MEMBER(N'RptReportingRuntime'),0)<>1 OR USER_NAME()=N'dbo'
 OR ISNULL(IS_SRVROLEMEMBER(N'sysadmin'),1)<>0 OR ISNULL(IS_MEMBER(N'db_owner'),1)<>0
 OR ISNULL(IS_MEMBER(N'db_ddladmin'),1)<>0 OR ISNULL(IS_MEMBER(N'db_datareader'),1)<>0
 OR ISNULL(IS_MEMBER(N'db_datawriter'),1)<>0 OR ISNULL(IS_MEMBER(N'db_securityadmin'),1)<>0
 OR ISNULL(HAS_PERMS_BY_NAME(DB_NAME(),N'DATABASE',N'CONTROL'),1)<>0
 OR ISNULL(HAS_PERMS_BY_NAME(DB_NAME(),N'DATABASE',N'ALTER ANY SCHEMA'),1)<>0
 OR ISNULL(HAS_PERMS_BY_NAME(DB_NAME(),N'DATABASE',N'CREATE TABLE'),1)<>0
 OR ISNULL(HAS_PERMS_BY_NAME(DB_NAME(),N'DATABASE',N'SELECT'),1)<>0
 OR ISNULL(HAS_PERMS_BY_NAME(N'dbo.RptTemplateVersion',N'OBJECT',N'UPDATE'),1)<>0
 OR ISNULL(HAS_PERMS_BY_NAME(N'dbo.RptTemplateVersion',N'OBJECT',N'DELETE'),1)<>0
 OR ISNULL(HAS_PERMS_BY_NAME(N'dbo.RptSystemVersion',N'OBJECT',N'INSERT'),1)<>0
 OR ISNULL(HAS_PERMS_BY_NAME(N'dbo.RptExecutionLog',N'OBJECT',N'UPDATE'),1)<>0
 OR ISNULL(HAS_PERMS_BY_NAME(N'dbo.RptExecutionLog',N'OBJECT',N'DELETE'),1)<>0
 THROW 51516,'Runtime identity insufficiently restricted.',1;
DECLARE @business TABLE(Name sysname PRIMARY KEY);
INSERT @business VALUES(N'SaInvoice'),(N'SaInvoiceDetail'),(N'POOrder'),(N'PODetail'),(N'Company'),(N'SaCust'),(N'UserLogin'),(N'Menu'),(N'Permission'),(N'MenuPermission'),(N'RoleMenuPermission');
IF EXISTS(SELECT 1 FROM @business b CROSS JOIN (VALUES(N'SELECT'),(N'INSERT'),(N'UPDATE'),(N'DELETE'),(N'ALTER'),(N'CONTROL')) p(PermissionName)
 WHERE ISNULL(HAS_PERMS_BY_NAME(N'dbo.'+QUOTENAME(b.Name),N'OBJECT',p.PermissionName),0)<>0)
 THROW 51517,'Known ERP business/security object permissions found on reporting writer.',1;
IF (SELECT COUNT(*) FROM dbo.RptSchemaManifest WHERE VersionNo=2)<>1
 THROW 51518,'Reporting schema unavailable to runtime.',1;
SELECT USER_NAME() AS DatabasePrincipal,N'PASS: preliminary runtime role check; DBA full effective permission review still required' AS Status;
'@
$files['07-runtime-check.sql']=$header+$guard+"`r`n"+$runtimeCheck+"`r`n"
$out=Join-Path $repo ('artifacts/reporting-gate0/core-sql-candidate-'+$packageId)
New-Item -Path $out -ItemType Directory | Out-Null
$utf8=New-Object System.Text.UTF8Encoding($true)
$outputHashes=[ordered]@{}
foreach($entry in $files.GetEnumerator()){
    $path=Join-Path $out $entry.Key
    [System.IO.File]::WriteAllText($path,$entry.Value,$utf8)
    $outputHashes[$entry.Key]=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
}
$manifest=[ordered]@{status='CANDIDATE_NOT_EXECUTED';targetServer=$TargetServer;targetDatabase=$TargetDatabase;sourceHashes=$sourceHashes;outputHashes=$outputHashes}
[System.IO.File]::WriteAllText((Join-Path $out 'manifest.json'),($manifest|ConvertTo-Json -Depth 5),$utf8)
Write-Output "Generated offline; no SQL executed: $out"
