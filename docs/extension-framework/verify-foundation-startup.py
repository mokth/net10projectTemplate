"""Bounded process-start checks only; no browser/HTTP request and no reachable ERP SQL target."""
from pathlib import Path
import argparse
import hashlib
import json
import os
import shutil
import subprocess
import time
import uuid

ROOT = Path(__file__).resolve().parents[2]
EVIDENCE = Path(__file__).resolve().parent / "evidence"
parser = argparse.ArgumentParser()
parser.add_argument("--standard", type=Path, required=True)
parser.add_argument("--group", type=Path, required=True)
parser.add_argument("--manifest", type=Path, required=True)
parser.add_argument("--evidence-prefix", choices=["gate1", "gate2", "gate3", "gate4", "gate4a"], default="gate1")
parser.add_argument("--extension-id", default="wincom.sample-group")
parser.add_argument("--assembly-name", default="ErpWeb.Extensions.SampleGroup")
args = parser.parse_args()
standard, group = args.standard.resolve(), args.group.resolve()
owned = ROOT / "docs/extension-framework/poc/artifacts" / ("foundation-startup-" + uuid.uuid4().hex)
owned.mkdir(parents=True)
manifest_path = owned / "trusted-release.json"
manifest_path.write_bytes(args.manifest.resolve().read_bytes())
bad_manifest = owned / "wrong-hash.json"
manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
manifest["packages"][0]["assemblySha256"] = "0" * 64
bad_manifest.write_text(json.dumps(manifest))
results = []

def check(name, directory, extension_args, expected_error=None):
    log_path = EVIDENCE / (args.evidence_prefix + "-startup-" + name + ".log")
    command = [shutil.which("dotnet"), str(directory / "ErpWeb.dll"), "--environment", "Development",
        "--urls", "http://127.0.0.1:0", "--Menus:SyncOnStartup=false",
        "--DataProtection:KeysPath=" + str(owned / name / "keys"),
        "--Serilog:MinimumLevel:Override:Microsoft.Hosting.Lifetime=Information",
        "--ConnectionStrings:DefaultConnection=Server=127.0.0.1,1;Database=ExtensionMetadataAbsent;Integrated Security=True;Connect Timeout=1;TrustServerCertificate=True",
        *extension_args]
    env = os.environ.copy()
    # Do not let inherited customer configuration enable unrelated work in a proof process.
    for key in list(env):
        if key.startswith(("CustomerExtensions__", "ConnectionStrings__", "Menus__", "DataProtection__")):
            del env[key]
    started = False
    with log_path.open("w", encoding="utf-8") as output:
        process = subprocess.Popen(command, cwd=directory, env=env, stdout=output, stderr=subprocess.STDOUT)
        try:
            deadline = time.monotonic() + 45
            while time.monotonic() < deadline:
                contents = log_path.read_text(encoding="utf-8", errors="replace")
                started = "Now listening on:" in contents
                if started or process.poll() is not None:
                    break
                time.sleep(0.1)
            code = process.poll()
            contents = log_path.read_text(encoding="utf-8", errors="replace")
            passed = (started and expected_error is None) or (
                not started and code == 1 and expected_error is not None and expected_error in contents)
            results.append({"name": name, "passed": passed, "listening": started,
                            "exit_before_cleanup": code, "log": log_path.name})
            print(("PASS " if passed else "FAIL ") + name, flush=True)
        finally:
            if process.poll() is None:
                process.terminate()
            process.wait(timeout=10)

allow = "--CustomerExtensions:AllowedPackageIds:0=" + args.extension_id
check("standard-without-metadata", standard, [])
check("sample-trusted", group, [allow, "--CustomerExtensions:ReleaseManifestPath=" + str(manifest_path)])
check("sample-missing-manifest", group, [allow], "release manifest is missing")
check("sample-wrong-hash", group, [allow, "--CustomerExtensions:ReleaseManifestPath=" + str(bad_manifest)], "trusted release hash mismatch")
check("standard-unavailable-package", standard, [allow, "--CustomerExtensions:ReleaseManifestPath=" + str(manifest_path)], "package/allowlist mismatch")
if args.evidence_prefix in ("gate4", "gate4a"):
    incompatible_page = owned / "wrong-page-behavior.json"
    valid_page_manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
    valid_page_manifest["packages"][0]["pages"][0]["behaviorVersion"] += 1
    incompatible_page.write_text(json.dumps(valid_page_manifest))
    check("sample-page-version-mismatch", group, [allow, "--CustomerExtensions:ReleaseManifestPath=" + str(incompatible_page)], "matching behavior version")
report = {"checks": results, "all_passed": all(x["passed"] for x in results),
          "scope": "Process startup only, menu DB sync disabled, unreachable fake SQL endpoint, no HTTP/browser/IIS/service-path SQL checks.",
          "group_assembly_sha256": hashlib.sha256((group / (args.assembly_name + ".dll")).read_bytes()).hexdigest()}
(EVIDENCE / (args.evidence_prefix + "-startup-result.json")).write_text(json.dumps(report, indent=2) + "\n")
raise SystemExit(0 if report["all_passed"] else 1)
