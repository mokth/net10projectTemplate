"""Verify foundation/administration touched only explicit seams in the Gate 0 snapshot."""
from pathlib import Path
import hashlib
import json
import subprocess
import argparse

ROOT = Path(__file__).resolve().parents[2]
EVIDENCE = Path(__file__).resolve().parent / "evidence"
parser = argparse.ArgumentParser()
parser.add_argument("--gate2", action="store_true", help="Include the standard administration menu entry from Gate 2.")
args = parser.parse_args()
ALLOWED = {
    "ErpWeb/Program.cs", "ErpWeb/ErpWeb.csproj", "ErpWeb.Core/ErpWeb.Core.csproj",
    "ErpWeb.Model/Data/AppDbContext.cs", "ErpWeb.Tests/ErpWeb.Tests.csproj",
}
if args.gate2:
    ALLOWED.add("ErpWeb.Core/Menus/MenuCodes.cs")
    ALLOWED.add("ErpWeb/Menus/menus.xml")
baseline = json.loads((EVIDENCE / "production-source-hashes.json").read_text())
changed = [p for p, digest in baseline.items()
           if not (ROOT / p).is_file() or hashlib.sha256((ROOT / p).read_bytes()).hexdigest() != digest]
unexpected = sorted(set(changed) - ALLOWED)

# Existing context behavior must remain unchanged after removing the additive DbSets/comment.
context = "ErpWeb.Model/Data/AppDbContext.cs"
current = (ROOT / context).read_text(encoding="utf-8-sig").splitlines(keepends=True)
restored = "".join(line for line in current if "extension foundation metadata" not in line
                   and "DbSet<ErpWeb.Model.Entities.Extensions." not in line)
original = subprocess.check_output(["git", "show", f"HEAD:{context}"], cwd=ROOT).decode("utf-8-sig")
context_ok = restored.replace("\r\n", "\n").replace("\n\n", "\n") == original.replace("\r\n", "\n").replace("\n\n", "\n")
menu_ok = True
if args.gate2:
    def original_text(path):
        return subprocess.check_output(["git", "show", f"HEAD:{path}"], cwd=ROOT).decode("utf-8-sig").replace("\r\n", "\n")
    code_path = "ErpWeb.Core/Menus/MenuCodes.cs"
    menu_code = (ROOT / code_path).read_text(encoding="utf-8-sig").replace('    public const string AdminExtensions = "ADMIN_EXTENSIONS";\n', '')
    xml_path = "ErpWeb/Menus/menus.xml"
    menu_xml = (ROOT / xml_path).read_text(encoding="utf-8-sig").replace(
        '      <Menu Code="ADMIN_EXTENSIONS" Name="Extension Management" Route="/admin/extensions" SortOrder="8"\n'
        '            Icon="fa-solid fa-puzzle-piece" />\n', '')
    menu_ok = menu_code == original_text(code_path) and menu_xml == original_text(xml_path)
result = {
    "source_head": subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip(),
    "historical_snapshot_files": len(baseline),
    "intentional_foundation_changes": sorted(changed),
    "unexpected_changes": unexpected,
    "existing_context_behavior_unchanged": context_ok,
    "existing_menu_behavior_unchanged": menu_ok,
    "protected_business_source_unchanged": not unexpected and context_ok and menu_ok,
    "scope": "Gate 0 tracked source hashes; new foundation files reviewed and tested separately.",
}
(EVIDENCE / ("gate2-source-boundary.json" if args.gate2 else "gate1-source-boundary.json")).write_text(json.dumps(result, indent=2) + "\n")
print(json.dumps(result, indent=2))
if unexpected or not context_ok or not menu_ok:
    raise SystemExit(1)
