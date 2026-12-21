"""Real published-host loopback HTTP static files only; no browser, SQL or IIS."""
from pathlib import Path
import argparse, json, os, re, shutil, subprocess, time, urllib.request, uuid

parser = argparse.ArgumentParser()
parser.add_argument("--group", type=Path, required=True)
parser.add_argument("--manifest", type=Path, required=True)
parser.add_argument("--extension-id", default="wincom.sample-group")
parser.add_argument("--assembly-name", default="ErpWeb.Extensions.SampleGroup")
parser.add_argument("--asset-name", default="foundation-probe.css")
parser.add_argument("--evidence-prefix", default="gate4")
args = parser.parse_args()
root = Path(__file__).resolve().parent
owned = root / "poc/artifacts" / (args.evidence_prefix + "-http-" + uuid.uuid4().hex)
owned.mkdir(parents=True)
expected = (args.group / "wwwroot/_content" / args.assembly_name / args.asset_name).read_bytes()
results = []
for name, base in [("root", ""), ("erpweb", "/erpweb")]:
    log = root / "evidence" / (args.evidence_prefix + "-static-" + name + ".log")
    env = os.environ.copy()
    for key in list(env):
        if key.startswith(("CustomerExtensions__", "ConnectionStrings__", "Menus__", "DataProtection__")):
            del env[key]
    cmd = [shutil.which("dotnet"), str(args.group.resolve() / "ErpWeb.dll"),
           "--environment", "Development", "--urls", "http://127.0.0.1:0",
           "--Menus:SyncOnStartup=false", "--AppBasePath=" + base,
           "--DataProtection:KeysPath=" + str(owned / name / "keys"),
           "--Serilog:MinimumLevel:Override:Microsoft.Hosting.Lifetime=Information",
           "--ConnectionStrings:DefaultConnection=Server=127.0.0.1,1;Database=ExtensionMetadataAbsent;Integrated Security=True;Connect Timeout=1;TrustServerCertificate=True",
           "--CustomerExtensions:AllowedPackageIds:0=" + args.extension_id,
           "--CustomerExtensions:ReleaseManifestPath=" + str(args.manifest.resolve())]
    result = {"basePath": base or "/", "passed": False, "log": log.name}
    with log.open("w", encoding="utf-8") as out:
        proc = subprocess.Popen(cmd, cwd=args.group.resolve(), env=env, stdout=out, stderr=subprocess.STDOUT)
        try:
            deadline = time.monotonic() + 45
            while time.monotonic() < deadline:
                match = re.search(r"Now listening on: (http://127\.0\.0\.1:\d+)", log.read_text(encoding="utf-8", errors="replace"))
                if match or proc.poll() is not None:
                    break
                time.sleep(.1)
            if not match:
                raise RuntimeError("Published host not listening")
            asset = base + "/_content/" + args.assembly_name + "/" + args.asset_name
            opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
            with opener.open(match.group(1) + asset, timeout=10) as response:
                result.update(status=response.status, contentType=response.headers.get("Content-Type"),
                              exactBytes=response.read() == expected)
                result["passed"] = result["status"] == 200 and result["exactBytes"] and "text/css" in result["contentType"]
        except Exception as ex:
            result["error"] = f"{type(ex).__name__}: {ex}"
        finally:
            if proc.poll() is None:
                proc.terminate()
            proc.wait(timeout=10)
    results.append(result)
    print(("PASS " if result["passed"] else "FAIL ") + name, flush=True)
report = {"scope": "Real local published host static assets only; no browser, IIS, customer database or activation.",
          "checks": results, "all_passed": all(x["passed"] for x in results)}
(root / "evidence" / (args.evidence_prefix + "-static-result.json")).write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
raise SystemExit(0 if report["all_passed"] else 1)
