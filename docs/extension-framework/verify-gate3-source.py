"""Verify the exact commercial seam allowlist and unchanged protected ERP source/methods."""
from pathlib import Path
import hashlib
import json
import re
import subprocess

ROOT = Path(__file__).resolve().parents[2]
EVIDENCE = Path(__file__).resolve().parent / "evidence"
baseline = json.loads((EVIDENCE / "gate3-start-source-hashes.json").read_text())
allowed = {"ErpWeb/Program.cs", "ErpWeb.Model/Data/AppDbContext.cs"}
commercial = {
    "ErpWeb.Core/Sales/SaSoService.cs": {"SaSoService", "SaveNewAsync", "UpdateAsync", "ReviseAsync", "ImportQuotationSnapshotAsync", "ApplyHeaderSnapshots"},
    "ErpWeb.Core/Sales/SaQtService.cs": {"SaQtService", "ConvertToSoAsync"},
    "ErpWeb.Core/Purchase/PoOrderService.cs": {"PoOrderService", "SaveNewCoreAsync", "SaveExistingAsync", "ApplyHeaderRequest"},
}
changed = [p for p, h in baseline.items() if not (ROOT / p).is_file() or hashlib.sha256((ROOT / p).read_bytes()).hexdigest() != h]
unexpected = [p for p in changed if p not in allowed and p not in commercial and not p.startswith("ErpWeb.Tests/")]
method_pattern = re.compile(r"^(?:    |\t)(?:public|private|internal|protected)[^\r\n=;{}]*?\b([A-Za-z_]\w*)\s*\(", re.M)

def methods(text):
    matches = [m for m in method_pattern.finditer(text) if not re.search(r"\b(?:record|class)\b", m.group())]
    result = {}
    for index, match in enumerate(matches):
        end = matches[index + 1].start() if index + 1 < len(matches) else len(text)
        result.setdefault(match.group(1), []).append(text[match.start():end].strip())
    return result

altered_methods = {}
unexpected_methods = {}
for path, approved in commercial.items():
    original = subprocess.check_output(["git", "show", f"HEAD:{path}"], cwd=ROOT).decode("utf-8-sig").replace("\r\n", "\n")
    current = (ROOT / path).read_text(encoding="utf-8-sig")
    old, new = methods(original), methods(current)
    differences = sorted(name for name in old.keys() | new.keys() if old.get(name) != new.get(name))
    altered_methods[path] = differences
    unexpected_methods[path] = sorted(set(differences) - approved)
    for token in ["BeginTransactionAsync", "_documentNumbers.NextAsync", "db.SaveChangesAsync", "tx.CommitAsync"]:
        if original.count(token) != current.count(token):
            unexpected_methods[path].append("changed owner operation count: " + token)

result = {
    "baseline_files": len(baseline), "changed_tracked_files": changed,
    "unexpected_production_changes": unexpected, "commercial_methods_changed": altered_methods,
    "unexpected_commercial_methods": unexpected_methods,
    "protected_source_unchanged": not unexpected and not any(unexpected_methods.values()),
    "scope": "Gate 3 task-start tracked source; new extension files reviewed/tested separately. Protected costing/stock/production/numbering and PR/CJ/attachment method bodies must remain unchanged.",
}
(EVIDENCE / "gate3-source-boundary.json").write_text(json.dumps(result, indent=2) + "\n")
print(json.dumps(result, indent=2))
if not result["protected_source_unchanged"]:
    raise SystemExit(1)
