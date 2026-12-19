# Antiforgery / Data Protection key ring

## Symptom

```
Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException: The antiforgery token could not be decrypted.
---> System.Security.Cryptography.CryptographicException: The key {GUID} was not found in the key ring.
```

The processing worker could not find that key ID in its **effective** key ring. That does not always mean the key file was deleted—publish folder swaps, wrong content root, ACL/identity issues, or incomplete migration can cause the same error.

## Historical context

Earlier deployments used in-memory keys (lost on recycle). That was addressed by filesystem persistence under `ContentRootPath\DataProtection-Keys`. **Current production architecture** moves keys to a **durable path outside publish directories**, configured via `DataProtection:KeysPath`.

## Application configuration

`ErpWeb/Program.cs` registers Data Protection through `AddErpWebDataProtection`:

- **Production (Windows IIS):** requires absolute `DataProtection:KeysPath`, pre-provisioned directory, path outside content/wwwroot/temp; optional **DPAPI at rest** for newly generated keys.
- **Development:** defaults to `{ContentRootPath}/DataProtection-Keys` when unset.
- **Application name:** always `ErpWeb` (required for existing cookies/tokens during migration).

Antiforgery remains enabled (`UseAntiforgery()`). Do not disable CSRF validation as a workaround.

## Operator responsibilities

1. Provision and ACL the durable key directory — see [DATA_PROTECTION_KEY_RING_RUNBOOK.md](DATA_PROTECTION_KEY_RING_RUNBOOK.md).
2. Set `DataProtection__KeysPath` in IIS (not in source-controlled production secrets files).
3. **Do not** package `DataProtection-Keys` in deployment ZIPs.
4. **Do not** delete old key XML when rotating or migrating; expired keys must remain readable.
5. Back up key files securely (encrypted, restricted access).

## What not to do

- Do not include key XML in git or deployment packages from dev machines.
- Do not grant `Everyone` write access; prefer **Modify** for `IIS AppPool\<PoolName>` only.
- Do not use Full Control on `C:\inetpub\wwwroot\...\DataProtection-Keys` as a substitute for a durable store.

## Multi-server

Per-machine DPAPI + local folders is **single-server only**. Web farms require a shared key repository and compatible encryption (certificate or managed key service). See Microsoft Learn web farm guidance.

## Diagnostics

Run read-only collection on the IIS host:

```powershell
.\scripts\dataprotection\phase0-diagnose-readonly.ps1 -SiteName "..." -AppPath "/erpweb" -OutputFile .\phase0-evidence.txt
```

## Files

| File | Role |
|------|------|
| `ErpWeb/Hosting/DataProtectionKeyRing.cs` | Path resolution, registration, validation |
| `ErpWeb/Program.cs` | Host wiring |
| `DATA_PROTECTION_KEY_RING_RUNBOOK.md` | Operator procedures |
| `scripts/dataprotection/*.ps1` | Phase 0/1/3 automation |

**Status:** Architecture updated for durable key ring; production cutover requires operator Phase 0–4 evidence.
