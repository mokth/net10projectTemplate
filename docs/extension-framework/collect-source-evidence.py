"""Read-only Gate 0 inventory. Never opens application configuration or a database."""
from pathlib import Path
import csv
import hashlib
import json
import re
import subprocess

ROOT = Path(__file__).resolve().parents[2]
OUT = Path(__file__).resolve().parent / "evidence"
OUT.mkdir(exist_ok=True)

def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT, text=True).strip()

paths = git("ls-files").splitlines()
sources = [(p, (ROOT / p).read_text(encoding="utf-8-sig")) for p in paths
           if p.endswith((".cs", ".razor", ".csproj")) and (ROOT / p).is_file()]
patterns = {
    "callers": r"(?:ImportQuotationSnapshotAsync|SaveNewFromSourcingAsync|SaveNewCoreAsync|SaveExistingAsync|BeforeDocumentLocksAsync|BeforeCommitAsync)\s*\(|(?:new|class)\s+(?:SaSoService|PoOrderService|PoSourcingPoSaveHook)|(?:AddScoped|GetRequiredService)<(?:I?SaSoService|I?PoOrderService)",
    "navigation": r"NavigateTo\s*\(|DocumentReturnNavigation|/sales/(?:orders|so)|/purchase/(?:orders|po)|/procurement/(?:orders|po)",
    "lifecycle": r"OnInitializedAsync|OnPageInitializedAsync|OnParametersSetAsync|MenuAuthorize|LoadAsync|Create.*DataSource|Attachment|EInvoice",
}
counts = {}
for kind, pattern in patterns.items():
    rows = []
    for path, content in sources:
        if kind != "callers" and not path.startswith(("ErpWeb.UI/", "ErpWeb/")):
            continue
        if kind == "lifecycle" and not any(s in path for s in ("SaSo", "SaQt", "PoOrder", "SaInvoice", "PageBase", "MenuAuthorize")):
            continue
        rows.extend((path, i, line.strip()) for i, line in enumerate(content.splitlines(), 1)
                    if re.search(pattern, line))
    with (OUT / f"{kind}.csv").open("w", newline="", encoding="utf-8") as handle:
        writer = csv.writer(handle)
        writer.writerow(("path", "line", "source"))
        writer.writerows(rows)
    counts[kind] = len(rows)

protected = {p: hashlib.sha256((ROOT / p).read_bytes()).hexdigest() for p in paths
             if p.startswith(("ErpWeb/", "ErpWeb.Core/", "ErpWeb.Model/", "ErpWeb.UI/", "ErpWeb.Tests/"))
             and (ROOT / p).is_file()}
baseline = OUT / "production-source-hashes.json"
if baseline.exists():
    previous = json.loads(baseline.read_text())
    changes = [p for p in previous.keys() | protected.keys() if previous.get(p) != protected.get(p)]
    if changes:
        raise SystemExit("Production source changed: " + ", ".join(changes))
else:
    baseline.write_text(json.dumps(protected, indent=2), encoding="utf-8")

summary = {"head": git("rev-parse", "HEAD"), "branch": git("branch", "--show-current"),
           "inventory_counts": counts, "protected_files": len(protected),
           "production_bytes_unchanged": True,
           "scope": "Tracked source text; dynamic/computed URLs require manual review."}
(OUT / "source-inventory.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
print(json.dumps(summary, indent=2))
