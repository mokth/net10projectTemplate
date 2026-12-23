# Gate 0 RCL publish matrix

Reproduce from repository root: `python docs/extension-framework/poc/run-proofs.py`. Runner uses fresh isolated artifact directories for standard/group outputs, no NuGet feeds/packages, a known GroupABC build property and explicit rejection of other group names. It never references ErpWeb.slnx, Core, Model, UI or production configuration.

Machine-readable outcomes: `evidence/poc-results.json`; commands/compiler output in `poc-publish-*.log`; package/file inventory and independently computed DLL manifest in `poc-publish-inventory.json`; fixture and negative integrity/duplicate-route checks in `poc-checks.log`.

| Probe | Meaning / acceptance limit |
|---|---|
| Standard publish with CustomerGroupPackage empty | No customer DLL, customer assets or customer deps entry |
| GroupABC publish | Exactly explicitly referenced customer group; loaded once via typeof marker, never AssemblyLoadContext |
| Shared contract bytes | Compare actual SHA256 across fresh outputs; deterministic path normalization needed for intermediate source paths |
| Missing/wrong hash/version manifest | Registry throws before WebApplication.Build/startup; external release-side expected hash, never self-reported assembly attribute |
| Duplicate literal @page route | Negative fixture must throw; route constraint equivalence/overlaps require further production router validation |
| Root + /erpweb HTTP SSR | Kestrel path-base endpoints, literal static asset, host/scoped bundle and RCL CSS retrieval |
| Real IIS / and /erpweb | NOT RUN: no IIS deployment altered |
| Full ERP conditional publish with DevExpress | NOT IMPLEMENTED (would change production build graph); isolated framework feasibility only |
| Multi-group host | NOT RUN / deferred until actual deployment needs it |
| Coordinated multi-node trust/activation | NOT RUN |

First fresh publish revealed different contract hashes due to generated intermediate path inputs (initial result retained). Prototype now maps its artifact root consistently using PathMap; keep production reproducibility requirements explicit rather than claiming every host binary will be identical. Customer-specific host assembly necessarily differs when it conditionally references a group.

The manifest in this prototype is an unsigned test release input. Production needs trusted deployment ACL/signature and approved package ID/capabilities/descriptors/behavior-version inventory; do not promote this file format as completed release security. No plugin source is installed in the standard application.
