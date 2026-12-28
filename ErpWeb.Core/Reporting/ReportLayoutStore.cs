using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ErpWeb.Model.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace ErpWeb.Core.Reporting;

// Internal persistence boundary, deliberately not registered with DI or exposed
// to HTTP/UI. A future authorized facade must resolve the actor and target from
// live permissions, validate the typed layout/preview and recheck source stamps.
// This layer does NOT make arbitrary JSON safe to render.
internal sealed record ReportLayoutWriteScope(ReportAuthorizedActor Actor, bool CompanyScope)
{
    public string ScopeKey => CompanyScope ? "C:" : "B:" + Actor.BranchCode;
}

internal sealed record ReportLayoutTarget(string Module, string DocType)
{
    public string Kind => ReportLayoutCodec.IsDynamicDocType(DocType)?"D":"T";
    public string Key => Kind=="D"?DocType[2..]:DocType;
}
internal sealed record ReportLayoutPayload(short FormatVersion, string Json, byte[] ContractHash, byte[]? DynamicSourceStamp = null, byte[]? PolicyHash = null)
{
    public byte[] Hash => SHA256.HashData(Encoding.UTF8.GetBytes(Json));

    public ReportLayoutPayload CheckedCopy()
    {
        if (FormatVersion != 1 || string.IsNullOrWhiteSpace(Json) || Json.Length > 1_048_576 ||
            Encoding.Unicode.GetByteCount(Json) > 2_097_152 || Encoding.UTF8.GetByteCount(Json) > 2_097_152 || ContractHash?.Length != 32 || (DynamicSourceStamp is null)!=(PolicyHash is null) || (DynamicSourceStamp is not null && (DynamicSourceStamp.Length!=32 || PolicyHash!.Length!=32)))
            throw ReportLayoutStoreException.Invalid("Invalid layout payload envelope.");
        try
        {
            using var doc = JsonDocument.Parse(Json, new JsonDocumentOptions { MaxDepth = 32 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw ReportLayoutStoreException.Invalid("Layout must be an object.");
            CheckUnique(doc.RootElement);
        }
        catch (JsonException) { throw ReportLayoutStoreException.Invalid("Invalid layout JSON."); }
        return this with { ContractHash = ContractHash.ToArray(), DynamicSourceStamp=DynamicSourceStamp?.ToArray(), PolicyHash=PolicyHash?.ToArray() };

        static void CheckUnique(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject())
                {
                    if (!keys.Add(property.Name)) throw ReportLayoutStoreException.Invalid("Duplicate layout property.");
                    CheckUnique(property.Value);
                }
            }
            else if (value.ValueKind == JsonValueKind.Array)
                foreach (var child in value.EnumerateArray()) CheckUnique(child);
        }
    }
}

internal sealed record ReportLayoutFileSeed(string Kind, string Key, byte[] SourceHash, ReportLayoutPayload Payload);
internal sealed record ReportLayoutParent(Guid VersionId, byte[] ExpectedRowVersion, byte[] ExpectedHash, bool Restore);
internal sealed record ReportLayoutCopy(Guid OperationId, Guid CorrelationId, Guid? FamilyId, string? NewFamilyName,
    ReportLayoutFileSeed? File, ReportLayoutParent? Parent, string? Note);
internal enum ReportLayoutMutationKind { Save, SavePublish, Publish, Retire, Discard }
internal sealed record ReportLayoutConfirmation(Guid VersionId, byte[] ExpectedRowVersion, byte[] LayoutHash, byte[] ContractHash);
internal sealed record ReportLayoutMutation(Guid OperationId, Guid CorrelationId, Guid VersionId, byte[] ExpectedRowVersion,
    ReportLayoutMutationKind Kind, ReportLayoutPayload? Payload, ReportLayoutConfirmation? Confirmation, string? Note = null);
internal sealed record ReportLayoutWriteResult(Guid LayoutId, Guid VersionId, int VersionNo, string State,
    byte[] LayoutHash, byte[] RowVersion, bool Replayed);
internal enum ReportLayoutStoreFailure { Disabled, Invalid, NotFound, Conflict, Busy, OutcomeUnknown }
internal sealed class ReportLayoutStoreException(ReportLayoutStoreFailure failure, string message, Exception? inner = null) : Exception(message, inner)
{
    public ReportLayoutStoreFailure Failure { get; } = failure;
    internal static ReportLayoutStoreException Invalid(string message) => new(ReportLayoutStoreFailure.Invalid, message);
    internal static ReportLayoutStoreException Conflict(string message) => new(ReportLayoutStoreFailure.Conflict, message);
    internal static ReportLayoutStoreException Missing() => new(ReportLayoutStoreFailure.NotFound, "Layout was not found in the authorized scope.");
}

internal sealed class ReportLayoutStore(IDbContextFactory<AppDbContext> factory, IConfiguration configuration)
{
    // Only the two approved pilot transaction targets are supported by this
    // increment. Dynamic layouts require live dynamic-source/policy validation.
    public Task<ReportLayoutWriteResult> CopyAsync(ReportLayoutWriteScope scope, ReportLayoutTarget target,
        ReportLayoutCopy command, CancellationToken ct = default)
    {
        ValidateContext(scope, target, command.OperationId, command.CorrelationId);
        if ((command.FamilyId is null) == (command.NewFamilyName is null) || command.FamilyId == Guid.Empty ||
            (command.File is null) == (command.Parent is null)) throw ReportLayoutStoreException.Invalid("Specify exactly one destination and source.");
        if (command.NewFamilyName is not null) ValidateText(command.NewFamilyName, 100, "family name");
        ValidateNote(command.Note);
        var file = command.File;
        if (file is not null)
        {
            if (file.Kind is not ("Standard" or "Company" or "Dynamic") || file.SourceHash?.Length != 32)
                throw ReportLayoutStoreException.Invalid("Invalid trusted file source.");
            ValidateText(file.Key, 256, "source key");
            file = file with { Payload = file.Payload.CheckedCopy(), SourceHash = file.SourceHash.ToArray() };
        }
        var parent = command.Parent;
        if (parent is not null)
        {
            if (parent.VersionId == Guid.Empty || parent.ExpectedRowVersion?.Length != 8 || parent.ExpectedHash?.Length != 32)
                throw ReportLayoutStoreException.Invalid("Invalid parent version evidence.");
            parent = parent with { ExpectedRowVersion = parent.ExpectedRowVersion.ToArray(), ExpectedHash = parent.ExpectedHash.ToArray() };
        }
        var action = parent?.Restore == true ? "RESTORE" : "COPY";
        var requestHash = RequestHash(scope, target, action, command.FamilyId, command.NewFamilyName, command.Note,
            file?.Kind, file?.Key, Hex(file?.SourceHash), Hex(file?.Payload.Hash), Hex(file?.Payload.ContractHash), file?.Payload.FormatVersion, Hex(file?.Payload.DynamicSourceStamp), Hex(file?.Payload.PolicyHash),
            parent?.VersionId, Hex(parent?.ExpectedRowVersion), Hex(parent?.ExpectedHash));

        return InTransaction(scope, target, command.OperationId, command.CorrelationId, action, requestHash, async (s, token) =>
        {
            VersionRow? source = null;
            if (parent is not null)
            {
                source = await ReadVersion(s, scope, target, parent.VersionId, allowCompanySource: true, token);
                if (source is null) throw ReportLayoutStoreException.Missing();
                if (source.State != (parent.Restore ? "R" : "P") || !Equal(source.RowVersion, parent.ExpectedRowVersion) || !Equal(source.Hash, parent.ExpectedHash))
                    throw ReportLayoutStoreException.Conflict("Source version changed or is not eligible for this copy.");
            }
            var payload = file?.Payload ?? source!.Payload.CheckedCopy();
            if((target.Kind=="D")!=(payload.DynamicSourceStamp is not null) || (file is not null && (file.Kind=="Dynamic")!=(target.Kind=="D"))) throw ReportLayoutStoreException.Invalid("Source kind mismatch.");
            if (source is not null && !Equal(payload.Hash, source.Hash)) throw ReportLayoutStoreException.Conflict("Stored source hash does not match its payload.");
            var family = command.FamilyId ?? Guid.NewGuid();
            if (command.FamilyId is null)
            {
                await s.Execute("""
                    INSERT dbo.AdReportLayout(CompanyCode,LayoutId,ScopeKey,Kind,Module,TargetKey,Name,CreatedByUid)
                    VALUES(@Company,@Family,@Scope,@Kind,@Module,@Target,@Name,@Actor);
                    """, token, Common(scope, target), P("@Family", SqlDbType.UniqueIdentifier, family), P("@Name", SqlDbType.NVarChar, command.NewFamilyName, 100));
            }
            var next = await s.Scalar("""
                SELECT NextVersion FROM dbo.AdReportLayout WITH(UPDLOCK,HOLDLOCK)
                WHERE CompanyCode=@Company AND LayoutId=@Family AND ScopeKey=@Scope AND Kind=@Kind AND Module=@Module AND TargetKey=@Target;
                """, token, Common(scope, target), P("@Family", SqlDbType.UniqueIdentifier, family));
            if (next is not int number) throw ReportLayoutStoreException.Missing();
            if (number == int.MaxValue) throw ReportLayoutStoreException.Conflict("Version number exhausted.");
            await s.Execute("""
                UPDATE dbo.AdReportLayout SET NextVersion=NextVersion+1
                WHERE CompanyCode=@Company AND LayoutId=@Family AND ScopeKey=@Scope AND Kind=@Kind AND Module=@Module AND TargetKey=@Target AND NextVersion=@Number;
                IF @@ROWCOUNT<>1 THROW 51650,'Layout counter changed.',1;
                """, token, Common(scope, target), P("@Family", SqlDbType.UniqueIdentifier, family), P("@Number", SqlDbType.Int, number));
            var version = Guid.NewGuid();
            await s.Execute("""
                DECLARE @now datetime2(3)=SYSUTCDATETIME();
                INSERT dbo.AdReportLayoutVersion(CompanyCode,VersionId,LayoutId,VersionNo,State,ParentVersionId,SourceKind,SourceKey,SourceHash,
                    ContractHash,DynamicSourceStamp,PolicyHash,FormatVersion,LayoutJson,LayoutHash,ChangeNote,OwnerUid,CreatedUtc,ModifiedByUid,ModifiedUtc)
                VALUES(@Company,@Version,@Family,@Number,'D',@Parent,@SourceKind,@SourceKey,@SourceHash,
                    @Contract,@DynamicStamp,@PolicyHash,@Format,@Json,@Hash,@Note,@Actor,@now,@Actor,@now);
                """, token, Common(scope, target), PayloadParams(payload), P("@Version", SqlDbType.UniqueIdentifier, version),
                P("@Family", SqlDbType.UniqueIdentifier, family), P("@Number", SqlDbType.Int, number), P("@Parent", SqlDbType.UniqueIdentifier, parent?.VersionId),
                P("@SourceKind", SqlDbType.VarChar, file?.Kind ?? "User", 20), P("@SourceKey", SqlDbType.NVarChar, file?.Key ?? parent!.VersionId.ToString("D"), 256),
                P("@SourceHash", SqlDbType.Binary, file?.SourceHash ?? source!.Hash, 32), P("@Note", SqlDbType.NVarChar, command.Note, 300));
            var created = await ReadVersion(s, scope, target, version, false, token) ?? throw ReportLayoutStoreException.Missing();
            return (created, source?.Hash);
        }, ct);
    }

    public Task<ReportLayoutWriteResult> MutateAsync(ReportLayoutWriteScope scope, ReportLayoutTarget target,
        ReportLayoutMutation command, CancellationToken ct = default)
    {
        ValidateContext(scope, target, command.OperationId, command.CorrelationId);
        if (command.VersionId == Guid.Empty || command.ExpectedRowVersion?.Length != 8) throw ReportLayoutStoreException.Invalid("An exact draft/version token is required.");
        ValidateNote(command.Note);
        var expected = command.ExpectedRowVersion.ToArray();
        var isSave = command.Kind is ReportLayoutMutationKind.Save or ReportLayoutMutationKind.SavePublish;
        var needsConfirmation = isSave || command.Kind == ReportLayoutMutationKind.Publish;
        if (isSave != (command.Payload is not null) || needsConfirmation != (command.Confirmation is not null) || (!isSave && command.Note is not null))
            throw ReportLayoutStoreException.Invalid("Invalid mutation payload or preview confirmation.");
        var payload = command.Payload?.CheckedCopy();
        var confirmation = command.Confirmation;
        if (confirmation is not null)
        {
            if (confirmation.VersionId != command.VersionId || !Equal(confirmation.ExpectedRowVersion, expected) || confirmation.LayoutHash?.Length != 32 || confirmation.ContractHash?.Length != 32)
                throw ReportLayoutStoreException.Invalid("Preview confirmation is not bound to the requested version.");
            confirmation = confirmation with { ExpectedRowVersion = confirmation.ExpectedRowVersion.ToArray(), LayoutHash = confirmation.LayoutHash.ToArray(), ContractHash = confirmation.ContractHash.ToArray() };
        }
        var action = command.Kind switch
        {
            ReportLayoutMutationKind.Save => "SAVE", ReportLayoutMutationKind.SavePublish => "SAVE_PUBLISH",
            ReportLayoutMutationKind.Publish => "PUBLISH", ReportLayoutMutationKind.Retire => "RETIRE",
            ReportLayoutMutationKind.Discard => "DISCARD", _ => throw ReportLayoutStoreException.Invalid("Unknown mutation.")
        };
        var requestHash = RequestHash(scope, target, action, command.VersionId, Hex(expected), Hex(payload?.Hash), Hex(payload?.ContractHash), payload?.FormatVersion,
            Hex(confirmation?.LayoutHash), Hex(confirmation?.ContractHash), command.Note);
        return InTransaction(scope, target, command.OperationId, command.CorrelationId, action, requestHash, async (s, token) =>
        {
            var current = await ReadVersion(s, scope, target, command.VersionId, false, token) ?? throw ReportLayoutStoreException.Missing();
            var retiring = command.Kind == ReportLayoutMutationKind.Retire;
            if (!Equal(current.RowVersion, expected) || current.State != (retiring ? "P" : "D"))
                throw ReportLayoutStoreException.Conflict("Layout state or revision has changed.");
            if (!retiring && current.Owner != scope.Actor.UserUid) throw ReportLayoutStoreException.Missing();
            if (!Equal(current.Payload.Hash, current.Hash)) throw ReportLayoutStoreException.Conflict("Stored layout hash does not match its payload.");
            if (payload is not null && (!Equal(payload.ContractHash,current.Payload.ContractHash) || (target.Kind=="D" && (!Equal(payload.DynamicSourceStamp,current.Payload.DynamicSourceStamp)||!Equal(payload.PolicyHash,current.Payload.PolicyHash))))) throw ReportLayoutStoreException.Conflict("Layout field contract changed.");
            if (confirmation is not null && (!Equal(confirmation.LayoutHash, (payload ?? current.Payload).Hash) ||
                !Equal(confirmation.ContractHash, (payload ?? current.Payload).ContractHash)))
                throw ReportLayoutStoreException.Invalid("Preview does not match the exact confirmed payload or contract.");

            // Fixed SQL fragments only. Trigger-backed tables are never written using direct OUTPUT.
            var set = command.Kind switch
            {
                ReportLayoutMutationKind.Save => "LayoutJson=@Json,LayoutHash=@Hash,ContractHash=@Contract,FormatVersion=@Format,ChangeNote=@Note,ModifiedByUid=@Actor,ModifiedUtc=@Now",
                ReportLayoutMutationKind.SavePublish => "LayoutJson=@Json,LayoutHash=@Hash,ContractHash=@Contract,FormatVersion=@Format,ChangeNote=@Note,ModifiedByUid=@Actor,ModifiedUtc=@Now,State='P',PublishedByUid=@Actor,PublishedUtc=@Now",
                ReportLayoutMutationKind.Publish => "State='P',PublishedByUid=@Actor,PublishedUtc=@Now,ModifiedByUid=@Actor,ModifiedUtc=@Now",
                ReportLayoutMutationKind.Retire => "State='R',RetiredByUid=@Actor,RetiredUtc=@Now",
                ReportLayoutMutationKind.Discard => "State='X',ModifiedByUid=@Actor,ModifiedUtc=@Now",
                _ => throw ReportLayoutStoreException.Invalid("Unknown mutation.")
            };
            await s.Execute($"""
                DECLARE @Now datetime2(3)=SYSUTCDATETIME();
                UPDATE v SET {set} FROM dbo.AdReportLayoutVersion v JOIN dbo.AdReportLayout f ON f.CompanyCode=v.CompanyCode AND f.LayoutId=v.LayoutId
                WHERE v.CompanyCode=@Company AND v.VersionId=@Version AND v.State=@OldState AND v.RowVersion=@Expected
                    AND f.ScopeKey=@Scope AND f.Kind=@Kind AND f.Module=@Module AND f.TargetKey=@Target AND (@Retiring=1 OR v.OwnerUid=@Actor);
                IF @@ROWCOUNT<>1 THROW 51650,'Layout changed.',1;
                """, token, Common(scope, target), payload is null ? [] : PayloadParams(payload),
                P("@Version", SqlDbType.UniqueIdentifier, command.VersionId), P("@OldState", SqlDbType.Char, current.State, 1), P("@Expected", SqlDbType.Binary, expected, 8),
                P("@Retiring", SqlDbType.Bit, retiring), P("@Note", SqlDbType.NVarChar, command.Note, 300));
            return (await ReadVersion(s, scope, target, command.VersionId, false, token) ?? throw ReportLayoutStoreException.Missing(), current.Hash);
        }, ct);
    }

    private async Task<ReportLayoutWriteResult> InTransaction(ReportLayoutWriteScope scope, ReportLayoutTarget target, Guid operation,
        Guid correlation, string action, byte[] requestHash, Func<Session, CancellationToken, Task<(VersionRow Row, byte[]? Before)>> mutation, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (db.Database.GetDbConnection() is not SqlConnection connection) throw ReportLayoutStoreException.Invalid("The version store requires SQL Server.");
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var s = new Session(connection, transaction);
        try
        {
            // Short reporting-only company lock simplifies multi-family lock ordering
            // for SME installations. It is never held during preview/edit/render and
            // no business table or posting lock is acquired. Different companies run independently.
            var resource = "ReportLayoutWrite:v1:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope.Actor.CompanyCode.ToUpperInvariant())));
            var result = await s.Scalar("DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@Resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000; SELECT @r;",
                ct, [P("@Resource", SqlDbType.NVarChar, resource, 255)]);
            if (result is not int lockResult || lockResult < 0) throw new ReportLayoutStoreException(ReportLayoutStoreFailure.Busy, "Layout storage is busy; retry the same operation.");

            var replay = await s.Read("""
                SELECT f.LayoutId,v.VersionId,v.VersionNo,e.Action,e.AfterHash,e.VersionRowVersion,e.RequestHash,e.OriginBranch,e.ScopeKey,f.Module,f.TargetKey,f.Kind
                FROM dbo.AdReportLayoutEvent e WITH(UPDLOCK,HOLDLOCK)
                JOIN dbo.AdReportLayoutVersion v ON v.CompanyCode=e.CompanyCode AND v.VersionId=e.VersionId
                JOIN dbo.AdReportLayout f ON f.CompanyCode=v.CompanyCode AND f.LayoutId=v.LayoutId
                WHERE e.CompanyCode=@Company AND e.ActorUid=@Actor AND e.OperationId=@Operation;
                """, ct, r => new ReplayRow(r.GetGuid(0),r.GetGuid(1),r.GetInt32(2),r.GetString(3),r.GetFieldValue<byte[]>(4),r.GetFieldValue<byte[]>(5),
                    r.GetFieldValue<byte[]>(6),r.GetString(7),r.GetString(8),r.GetString(9),r.GetString(10),r.GetString(11)),
                Common(scope, target), P("@Operation", SqlDbType.UniqueIdentifier, operation));
            if (replay is not null)
            {
                if (replay.Action != action || replay.Branch != scope.Actor.BranchCode || replay.Scope != scope.ScopeKey || replay.Module != target.Module ||
                    replay.Target != target.Key || replay.Kind != target.Kind || !Equal(replay.RequestHash, requestHash))
                    throw ReportLayoutStoreException.Conflict("Operation ID was used for a different request.");
                await transaction.RollbackAsync(CancellationToken.None); // read-only replay
                return new(replay.LayoutId, replay.VersionId, replay.Number, ResultState(action), replay.Hash, replay.Token, true);
            }
            var (row, before) = await mutation(s, ct);
            if (row.State != ResultState(action)) throw ReportLayoutStoreException.Conflict("Unexpected resulting version state.");
            await s.Execute("""
                INSERT dbo.AdReportLayoutEvent(CompanyCode,ActorUid,OriginBranch,ScopeKey,OperationId,RequestHash,VersionId,Action,BeforeHash,AfterHash,VersionRowVersion,CorrelationId)
                VALUES(@Company,@Actor,@Branch,@Scope,@Operation,@Request,@Version,@Action,@Before,@After,@Token,@Correlation);
                """, ct, Common(scope, target), P("@Operation", SqlDbType.UniqueIdentifier, operation), P("@Request", SqlDbType.Binary, requestHash, 32),
                P("@Version", SqlDbType.UniqueIdentifier, row.Id), P("@Action", SqlDbType.VarChar, action, 24), P("@Before", SqlDbType.Binary, before, 32),
                P("@After", SqlDbType.Binary, row.Hash, 32), P("@Token", SqlDbType.Binary, row.RowVersion, 8), P("@Correlation", SqlDbType.UniqueIdentifier, correlation));
            ct.ThrowIfCancellationRequested();
            try { await transaction.CommitAsync(CancellationToken.None); }
            catch (Exception ex) { throw new ReportLayoutStoreException(ReportLayoutStoreFailure.OutcomeUnknown, "Commit outcome is unknown. Reauthorize and retry the exact operation ID; do not allocate a new one.", ex); }
            return new(row.Family, row.Id, row.Number, row.State, row.Hash, row.RowVersion, false);
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627 or 51650)
        { throw new ReportLayoutStoreException(ReportLayoutStoreFailure.Conflict, "Layout name, version or operation conflicts with an existing change.", ex); }
        catch (SqlException ex) when (ex.Number is 1205 or 1222 or -2)
        { throw new ReportLayoutStoreException(ReportLayoutStoreFailure.Busy, "Layout storage is busy; retry the exact operation after rollback.", ex); }
        // Disposing the transaction rolls back all uncommitted changes, including audit errors.
    }

    public async Task AssignDefaultAsync(ReportLayoutWriteScope scope, ReportLayoutTarget target,
        Guid? version, byte[]? expectedToken, long? previousEvent, Guid operation, CancellationToken ct)
    {
        ValidateContext(scope,target,operation,operation);
        if (!configuration.GetValue<bool>("Features:ReportDefaults") || (version.HasValue && (version==Guid.Empty || expectedToken?.Length!=8)))
            throw ReportLayoutStoreException.Invalid("Invalid default report assignment.");
        var hash=RequestHash(scope,target,"DEFAULT",version,Hex(expectedToken),previousEvent);
        await using var db=await factory.CreateDbContextAsync(ct);
        if(db.Database.GetDbConnection() is not SqlConnection connection) throw ReportLayoutStoreException.Invalid("SQL Server is required.");
        await connection.OpenAsync(ct);
        await using var transaction=(SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        var s=new Session(connection,transaction);
        var resource="ReportLayoutWrite:v1:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope.Actor.CompanyCode.ToUpperInvariant())));
        var acquired=await s.Scalar("DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@Resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000; SELECT @r;",
            ct,[P("@Resource",SqlDbType.NVarChar,resource,255)]);
        if(acquired is not int result || result<0) throw new ReportLayoutStoreException(ReportLayoutStoreFailure.Busy,"Layout storage busy.");
        var replay=await s.Scalar("SELECT RequestHash FROM dbo.AdReportLayoutDefaultEvent WHERE CompanyCode=@Company AND ActorUid=@Actor AND OperationId=@Operation;",
            ct,Common(scope,target),P("@Operation",SqlDbType.UniqueIdentifier,operation));
        if(replay is byte[] stored)
        {
            if(!Equal(stored,hash)) throw ReportLayoutStoreException.Conflict("Operation ID already used.");
            return;
        }
        var latest=await s.Scalar("""
            SELECT MAX(EventId) FROM dbo.AdReportLayoutDefaultEvent WITH(UPDLOCK,HOLDLOCK)
            WHERE CompanyCode=@Company AND ScopeKey=@Scope AND Kind=@Kind AND Module=@Module AND TargetKey=@Target;
            """,ct,Common(scope,target));
        if((latest is long id?(long?)id:null)!=previousEvent) throw ReportLayoutStoreException.Conflict("Default changed; refresh the Report Centre.");
        if(version.HasValue)
        {
            var row=await ReadVersion(s,scope,target,version.Value,false,ct);
            if(row is null || row.State!="P" || !Equal(row.RowVersion,expectedToken) ||
                (target.Kind=="T"&&!Equal(row.Payload.ContractHash,ReportLayoutCodec.ContractHash(ReportLayoutCodec.Target(target.Module,target.DocType)))))
                throw ReportLayoutStoreException.Conflict("Published version changed or is incompatible.");
        }
        await s.Execute("""
            INSERT dbo.AdReportLayoutDefaultEvent(CompanyCode,ScopeKey,Kind,Module,TargetKey,VersionId,PreviousEventId,ActorUid,OriginBranch,OperationId,RequestHash)
            VALUES(@Company,@Scope,@Kind,@Module,@Target,@Version,@Previous,@Actor,@Branch,@Operation,@Request);
            """,ct,Common(scope,target),P("@Version",SqlDbType.UniqueIdentifier,version),P("@Previous",SqlDbType.BigInt,previousEvent),
            P("@Operation",SqlDbType.UniqueIdentifier,operation),P("@Request",SqlDbType.Binary,hash,32));
        ct.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None);
    }
    private static Task<VersionRow?> ReadVersion(Session s, ReportLayoutWriteScope scope, ReportLayoutTarget target,
        Guid id, bool allowCompanySource, CancellationToken ct) => s.Read("""
            SELECT v.VersionId,v.LayoutId,v.VersionNo,v.State,v.OwnerUid,v.RowVersion,v.LayoutHash,v.FormatVersion,v.LayoutJson,v.ContractHash,v.DynamicSourceStamp,v.PolicyHash
            FROM dbo.AdReportLayoutVersion v WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.AdReportLayout f WITH(UPDLOCK,HOLDLOCK) ON f.CompanyCode=v.CompanyCode AND f.LayoutId=v.LayoutId
            WHERE v.CompanyCode=@Company AND v.VersionId=@Version AND f.Kind=@Kind AND f.Module=@Module AND f.TargetKey=@Target
              AND (f.ScopeKey=@Scope OR (@CompanySource=1 AND f.ScopeKey=N'C:'));
            """, ct, r => new VersionRow(r.GetGuid(0),r.GetGuid(1),r.GetInt32(2),r.GetString(3),r.GetInt32(4),r.GetFieldValue<byte[]>(5),r.GetFieldValue<byte[]>(6),
                new(r.GetInt16(7),r.GetString(8),r.GetFieldValue<byte[]>(9),r.IsDBNull(10)?null:r.GetFieldValue<byte[]>(10),r.IsDBNull(11)?null:r.GetFieldValue<byte[]>(11))),
            Common(scope, target), P("@Version", SqlDbType.UniqueIdentifier, id), P("@CompanySource", SqlDbType.Bit, allowCompanySource));

    private void ValidateContext(ReportLayoutWriteScope scope, ReportLayoutTarget target, Guid operation, Guid correlation)
    {
        if (!ReportLayoutPolicy.DesignerRequested(configuration)) throw new ReportLayoutStoreException(ReportLayoutStoreFailure.Disabled, "Report layout editing is disabled.");
        if (scope.Actor.UserUid <= 0 || operation == Guid.Empty || correlation == Guid.Empty) throw ReportLayoutStoreException.Invalid("Invalid authorized actor or operation.");
        ValidateText(scope.Actor.CompanyCode, 5, "company"); ValidateText(scope.Actor.BranchCode, 5, "branch");
        if (target.Kind=="D"?!ReportLayoutCodec.SupportsDynamic(target.Module,target.DocType):!ReportLayoutCodec.Supports(target.Module,target.DocType))
            throw ReportLayoutStoreException.Invalid("Unsupported report layout target.");
    }
    private static void ValidateText(string value, int max, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > max || value != value.Trim() || value.Any(char.IsControl))
            throw ReportLayoutStoreException.Invalid($"Invalid {name}.");
    }
    private static void ValidateNote(string? value) { if (value is not null && (value.Length > 300 || value.Any(char.IsControl))) throw ReportLayoutStoreException.Invalid("Invalid change note."); }
    private static bool Equal(byte[]? a, byte[]? b) => a is not null && b is not null && CryptographicOperations.FixedTimeEquals(a, b);
    private static string? Hex(byte[]? value) => value is null ? null : Convert.ToHexString(value);
    private static byte[] RequestHash(ReportLayoutWriteScope s, ReportLayoutTarget t, string action, params object?[] parts) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new object?[] { 1, s.Actor.CompanyCode,s.Actor.BranchCode,s.Actor.UserUid,s.ScopeKey,t.Module,t.DocType,action,parts }));
    private static string ResultState(string action) => action switch { "PUBLISH" or "SAVE_PUBLISH" => "P", "RETIRE" => "R", "DISCARD" => "X", _ => "D" };
    private sealed record VersionRow(Guid Id, Guid Family, int Number, string State, int Owner, byte[] RowVersion, byte[] Hash, ReportLayoutPayload Payload);
    private sealed record ReplayRow(Guid LayoutId, Guid VersionId, int Number, string Action, byte[] Hash, byte[] Token, byte[] RequestHash, string Branch, string Scope, string Module, string Target, string Kind);

    private static SqlParameter[] Common(ReportLayoutWriteScope s, ReportLayoutTarget t) =>
        [P("@Company",SqlDbType.NVarChar,s.Actor.CompanyCode,5), P("@Branch",SqlDbType.NVarChar,s.Actor.BranchCode,5), P("@Actor",SqlDbType.Int,s.Actor.UserUid),
         P("@Scope",SqlDbType.NVarChar,s.ScopeKey,7), P("@Module",SqlDbType.NVarChar,t.Module,20), P("@Target",SqlDbType.NVarChar,t.Key,64), P("@Kind",SqlDbType.Char,t.Kind,1)];
    private static SqlParameter[] PayloadParams(ReportLayoutPayload p) =>
        [P("@Json",SqlDbType.NVarChar,p.Json,-1), P("@Hash",SqlDbType.Binary,p.Hash,32), P("@Contract",SqlDbType.Binary,p.ContractHash,32), P("@Format",SqlDbType.SmallInt,p.FormatVersion), P("@DynamicStamp",SqlDbType.Binary,p.DynamicSourceStamp,32), P("@PolicyHash",SqlDbType.Binary,p.PolicyHash,32)];
    private static SqlParameter P(string name, SqlDbType type, object? value, int size=0) =>
        new(name,type,size) { Value=value ?? DBNull.Value };
    private sealed class Session(SqlConnection connection, SqlTransaction transaction)
    {
        private SqlCommand Command(string sql, SqlParameter[] common, IEnumerable<SqlParameter> extra)
        {
            var command=connection.CreateCommand(); command.Transaction=transaction; command.CommandText=sql; command.CommandTimeout=15;
            command.Parameters.AddRange(common.Concat(extra).ToArray()); return command;
        }
        public async Task Execute(string sql, CancellationToken ct, SqlParameter[] common, params SqlParameter[] extra)
        { await using var cmd=Command(sql,common,extra); await cmd.ExecuteNonQueryAsync(ct); }
        public Task Execute(string sql,CancellationToken ct,SqlParameter[] common,SqlParameter[] second,params SqlParameter[] extra) => Execute(sql,ct,common,second.Concat(extra).ToArray());
        public async Task<object?> Scalar(string sql,CancellationToken ct,SqlParameter[] common,params SqlParameter[] extra)
        { await using var cmd=Command(sql,common,extra); return await cmd.ExecuteScalarAsync(ct); }
        public async Task<T?> Read<T>(string sql,CancellationToken ct,Func<SqlDataReader,T> map,SqlParameter[] common,params SqlParameter[] extra) where T:class
        { await using var cmd=Command(sql,common,extra); await using var reader=await cmd.ExecuteReaderAsync(ct); return await reader.ReadAsync(ct) ? map(reader) : null; }
    }
}
