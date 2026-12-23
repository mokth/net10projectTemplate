# ErpWeb Data Protection key ring — operator runbook

## Purpose

Antiforgery tokens and `ErpWeb.Auth` cookies depend on a **stable** Data Protection key ring. Keys must live in an operator-provisioned directory **outside** IIS publish/content roots, configured as `DataProtection:KeysPath` / `DataProtection__KeysPath`.

Application discriminator remains **`ErpWeb`**. Do not change it during migration unless executing an approved separate migration.

## Provision (Phase 1)

1. Choose an absolute path on durable storage (example only: `C:\ProgramData\Wincom\ErpWeb\DataProtection-Keys`).
2. Run as administrator:

```powershell
.\scripts\dataprotection\phase1-provision-directory.ps1 `
  -Path 'C:\ProgramData\Wincom\ErpWeb\DataProtection-Keys' `
  -AppPoolName 'YOUR_APP_POOL_NAME' `
  -ConfirmProvision
```

3. IIS app pool: **Load User Profile = True** (required for current-user DPAPI).
4. Verify the worker identity can read existing keys and create/delete a **test** file in the folder.
5. Take an **encrypted backup** off the deployment volume.

## Configure IIS

Add environment variable on the site or app pool:

| Name | Value |
|------|--------|
| `DataProtection__KeysPath` | Absolute path from step 1 |

Do not store this path in committed `appsettings.Production.json` if it varies by machine.

## Migrate keys (Phase 3)

Stop overlapping writes during copy if possible.

```powershell
.\scripts\dataprotection\phase3-copy-keys.ps1 `
  -SourceDirectories 'C:\inetpub\wwwroot\erpweb\DataProtection-Keys' `
  -DestinationDirectory 'C:\ProgramData\Wincom\ErpWeb\DataProtection-Keys' `
  -ConfirmCopy
```

- Copies **all** `key-*.xml` files; never deletes source.
- Aborts if the same filename appears in two sources with different SHA-256.

Set `DataProtection__KeysPath`, recycle the app pool once, monitor logs and login/POST flows.

Keep the old key folder as rollback until retention criteria are met.

## Deploy applications

- Deployment ZIPs must **not** include `DataProtection-Keys`.
- Extracting a new build must **not** delete the durable key directory.
- `deploy.ps1` strips keys from local publish output only; operators must preserve server keys.

## Recovery: `The key {GUID} was not found in the key ring`

1. Confirm effective `DataProtection__KeysPath` on the running worker (Phase 0 script).
2. List key filenames in that directory; search backups and old release folders for the GUID in the **filename**.
3. Check app pool identity and NTFS ACL (Modify on the key folder).
4. Confirm single-server topology; multiple servers need a shared key store, not per-node DPAPI rings.
5. If the key file is recoverable, restore/copy under approval; retest recycle and login.
6. If the key is **unrecoverable**, users need fresh tokens/sign-in. Do not disable antiforgery or forge key GUIDs.

Tell users to clear cookies **only** when the key cannot be recovered.

## Rollback

Revert `DataProtection__KeysPath` to the previous directory (or content-root ring copy). Do not delete key files as rollback.
