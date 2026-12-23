# Phase 3B.2B — Runtime containment baseline (main only)

## Decision and status — 20 December 2026

Phase 3B.2A passed the trusted real-browser lifecycle on both root and `/erpweb`. The native designer is still feature-off in ERP. This checkpoint is **not** approval to deploy, attach a customer database, or submit hostile native layout/preview/callback inputs. The owner asked to continue the next gate, but declined starting Docker Desktop. Do not start it, install WSL or change machine configuration on the owner's behalf. Local Docker CLI 29.1.3 is installed; the local Linux engine named pipe is unavailable in this execution environment and WSL reports access denied. No actual containment run has occurred.

Status: **implementation candidate built, policy self-tests PASS, runtime containment BLOCKED, native adversarial proof NOT RUN**.

## Candidate containment

The new standalone `scripts/testing/ReportingDesignerContainmentProof` console and launcher deliberately have no DevExpress/ERP project reference, database client, customer settings, data, or hostile payload. They verify a disposable **Linux container** (not the Windows workstation's existing designer process). No arbitrary start from the host is accepted. The Docker engine must be an already-running local Linux engine, with an explicitly reviewed, already-loaded immutable .NET 10 Linux runtime image ID. Do not pull an image, mount the repository, forward host ports, or pass tenant data, user secrets or ERP variables into this lab. The selected base image must be a clean, approved stock .NET 10 runtime image with no embedded customer data, credentials, custom volumes, or unreviewed startup hooks. Its immutable ID, contents and provenance must be independently reviewed; a local image ID alone does not establish trust.

Before starting, the launcher checks actual `docker inspect` metadata against an exact allowlist: non-root UID/GID, `--network none`, zero published ports, no privileged mode, read-only root, all capabilities dropped, no-new-privileges, no external bind/volume/device, disabled image healthcheck, private PID/UTS/cgroup/IPC configuration, only bounded `/tmp` with `noexec,nosuid,nodev`, 512 MiB memory and no swap, 1 CPU, 128 PIDs, no restart, and bounded logs. It copies only three managed probe runtime files and the harmless synthetic marker into the stopped container layer, not via a host mount. A fresh container ID is captured from `docker create`; a mismatch or missing required field prevents the process from starting. The launch is limited to 30 seconds and the exact created container is removed in `finally`; no other container is touched. After exit, the policy, clean exit state, probe completion marker, and host stage hash are checked; cleanup must also succeed. A failure, timeout, missing engine/base image or unconfirmed cleanup cannot be reported as PASS. The engine itself and approved image are a trusted prerequisite, not a boundary protecting against a malicious engine or container escape.

The Linux process independently checks actual `/proc` identity, capabilities, seccomp and no-new-privileges; loopback-only interfaces and IPv4 routes; read-only root and `/tmp` mount flags/capacity; harmless read-only fixture write-open denial and scratch write; absence of conventional Docker socket/Windows host directories; cgroup-v2 memory/swap, CPU and PID limits; and local loopback socket connectivity. A non-Linux direct launch fails closed. No real host canaries, external endpoint probing, application file reads or customer identities are involved. This baseline does not prove resource-exhaustion resistance of the native reporting object graph, full OS containment of an arbitrary workload, or a safe ERP reverse-proxy path. Docker-provided standard pseudo-filesystems/configuration mounts are not a mount of the ERP source.

Documentation informing the candidate:

- [Docker none network driver](https://docs.docker.com/engine/network/drivers/none/): isolated network namespace with loopback only.
- [Docker runtime flags](https://docs.docker.com/reference/cli/docker/container/run/) and [resource constraints](https://docs.docker.com/engine/containers/resource_constraints/): explicitly configure capability, resource and filesystem limits.
- [DevExpress ASP.NET Core reporting on Linux](https://docs.devexpress.com/XtraReports/401730/web-reporting/asp-net-core-reporting/use-the-devexpress-drawing-library) and [Linux drawing support](https://docs.devexpress.com/XtraReports/404221/common-information/dot-net-and-net-core-support/use-reporting-on-linux): the future designer image must separately verify the matching DevExpress 26.1.4 Linux drawing/runtime graph (including any necessary Skia native dependencies/fonts). The harmless probe intentionally does not claim that the current Windows designer build runs in Linux.

## Reproducible commands

```powershell
# Build and validate policy fixture self-tests, without Docker.
& "C:\wincom\net10projects\scripts\testing\ReportingDesignerContainmentProof\Run-ContainmentProof.ps1" -Mode SelfTest

# Check an already-running local Linux Docker engine; never starts/pulls anything.
& "C:\wincom\net10projects\scripts\testing\ReportingDesignerContainmentProof\Run-ContainmentProof.ps1" -Mode Preflight

# Only after engine availability and image provenance are approved:
# replace <reviewed-local-image-id> with the actual sha256:... image ID already present.
& "C:\wincom\net10projects\scripts\testing\ReportingDesignerContainmentProof\Run-ContainmentProof.ps1" -Mode Containment -ApprovedLocalImageId '<reviewed-local-image-id>'
```

No daemon or image approval step may be silently bypassed. No hostile payloads may be sent to the existing Windows host, even when the harmless Linux baseline eventually passes. The container and actual -Mode Containment path have **not yet been executed**; treat any future runtime compatibility discrepancy as a blocker to fix and re-run, not as reason to weaken containment.

## Executed evidence

| Check | Result |
|---|---|
| Standalone .NET 10 project build | PASS, 0 warnings / 0 errors |
| Restrictive inspect fixture | PASS |
| Unsafe inspect mutations (wrong ID/root, host network/mount, privileged, missing caps and limits, etc.) | PASS, 32 rejected |
| Direct Windows probe | PASS fail-closed (`Linux runtime required`) |
| Local Linux Docker preflight | **BLOCKED**, named pipe unavailable |
| Actual Linux probe, attach timeout, cleanup, worker packaging, native command isolation | **NOT RUN** |

Final self-test evidence: `artifacts/reporting-gate0/designer-containment/e7d4bbbac61c4aac9422b1982acfc046/self-test.log`. Preflight evidence: `artifacts/reporting-gate0/designer-containment/da8357ae474a4dd3ae75c46e33f0a8da/` (Windows PowerShell 5.1). Earlier intermediate preflight `5d9dc7a8abb8495f9aaacb9b7e0ce53a` was also blocked. Fixture acceptance is not actual runtime isolation evidence.

## Remaining gate (strict ordering)

1. Provide a reviewed local engine and approved immutable runtime image; run harmless containment with all checks, including verified cleanup. Review the actual inspect and in-guest evidence. Also test timeout/termination and denied access to a disposable host-only synthetic canary without exposing actual customer paths.
2. Prepare a clean pinned Linux DevExpress/Skia designer + browser lab inside that network-none isolation boundary. It must re-prove the trusted root/subpath edit/preview/save restriction on the exact versions and prove the containment configuration of the **actual** designer worker, not infer it from the standalone probe. Add an explicit worker/session lease and one-worker/one-session mapping; no real ERP credentials, DB, or native artifacts from customers. The browser can test through in-container loopback; no host port exposure.
3. Before any adversarial native test, independently verify constrained worker identity, read/write allowlist, outbound network denial, per-command authorization/revocation (including existing circuit), exact scope/cache ownership, hard resource limits/termination and failure cleanup. Native Save As/new/import/connection/resource actions and arbitrary callback ingress remain unproven. Only after this boundary passes may synthetic hostile specimens be submitted inside it.
4. Establish strict quarantine/validation/handoff of inert layouts; reuse the existing authorization, draft CAS, immutable publish/assign, controlled rendering, SQL-view schema, and audit logic. Design the real ERP-to-worker narrow communication channel and independently test it; no direct host exposure or customer activation is assumed by a network-none browser lab. Resolve dependency vulnerability warnings and rerun the existing SQL-backed report release regressions before production consideration.

**ERP designer stays disabled.** No database migration, automatic grants, ERP business tables, costing/FIFO/quantity/WIP, accounting, posting/rollback or production IIS configuration changes.

While the owner defers Docker, the [Phase 3B.2C disconnected handoff candidate](PHASE3B2C_DISCONNECTED_HANDOFF.md) provides independent inert lease/quarantine/confirmation assertions (70 passed). It uses the actual strict parser and a synthetic draft gateway only. This does not waive the runtime ordering or allow native adversarial tests.
