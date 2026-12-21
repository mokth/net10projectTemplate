# Gate 0 database delta

**Applied production DDL: NONE. EF/entity changes: NONE. Production SQL writes: NONE.** The isolated prototype has no SQL dependency. No migration, table, trigger, flag, stock/cost/WIP/financial change or customer activation was installed.

Future gates must separately approve additive metadata and EF mappings. Proposed Gate 1 tables: AdExtensionPackage, AdExtensionActivation, AdExtensionOperationAudit, AdExtensionCacheState. Settings belongs to Gate 2; rule bindings Gate 3; menu ownership Gate 4; page bindings Gate 4A. Use same host business DefaultConnection database, not inferred central tenancy database.

Design requirements before DDL: package `(ExtensionId, Version)` uniqueness/FK; tenant+branch activation unique key and valid '*' wildcard; rowversion; one valid installed active version; cache ScopeKey company/GLOBAL uniqueness and monotonic bigint; immutable audit; explicit disabled-branch precedence; actor authority outside ordinary ADMIN bypass; behavior-version bindings independent from package hashes. Atomic activation/audit/cache transaction with rowversion conflict tests. Unknown/missing mandatory metadata rejects rather than silently routing to standard or empty validators.

Unextended old host may ignore additive tables; no mandatory extension can be enabled until all serving nodes support them. Rollback must restore compatible host/RCL/assets/config and binding behavior versions. Never drop metadata needed for mandatory bindings to make startup appear healthy. Back up approved metadata before future rollout; do not alter core business tables or SaveChanges ownership guards.

Pending: executable idempotent SQL + mappings are Gate 1 work, not Gate 0 authorization. SQL concurrency/numbering and attachment proofs remain blocked by unavailable scratch SQL Server.

Existing baseline unit fixtures may use disposable/in-memory SQLite; no customer SQL database was used.

Local test-only delta: the owner-created Gate0_Extension_00878acf4c2f4b109f545cb51a93a636 scratch database contained copies of the three required EF table shapes plus synthetic policy/document fixture tables and a temporary fault-injection trigger. The runner verified its ownership and removed the entire scratch database and owned files. ERPWeb was not opened, seeded, copied or modified. Verified result: evidence/local-sql-verified.json.
