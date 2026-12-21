"""Isolated Gate 0 runner; no ERP configuration, SQL connections or IIS mutations."""
from pathlib import Path
import hashlib
import json
import os
import socket
import subprocess
import time
import urllib.request
import urllib.error

BASE = Path(__file__).resolve().parent
EVIDENCE = BASE.parent / "evidence"
ARTIFACTS = BASE / "artifacts" / time.strftime("run-%Y%m%d-%H%M%S")
ARTIFACTS.mkdir(parents=True)
EVIDENCE.mkdir(exist_ok=True)
ENV = dict(os.environ, DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER="1", DOTNET_CLI_TELEMETRY_OPTOUT="1")
COMMON = ["-c", "Release", "-m:1", "/nr:false", "-p:UseSharedCompilation=false", "-p:NuGetAudit=false", "-p:MSBuildEnableWorkloadResolver=false", "--configfile", str(BASE / "NuGet.Config"), "-v", "minimal"]
results = []

def run(name, args, expected=0, required_text=None):
    log = EVIDENCE / (name + ".log")
    with log.open("w", encoding="utf-8") as f:
        f.write("COMMAND " + subprocess.list2cmdline(args) + "\n"); f.flush()
        try:
            completed = subprocess.run(args, cwd=BASE, env=ENV, stdout=f, stderr=subprocess.STDOUT, timeout=180)
            code = completed.returncode
        except subprocess.TimeoutExpired:
            code = "TIMEOUT"
    passed = code == expected if expected == 0 else isinstance(code,int) and code != 0
    if required_text is not None: passed = passed and required_text in log.read_text(encoding="utf-8", errors="replace")
    results.append(dict(name=name, exit=code, expected=expected, status="PASS" if passed else "FAIL", log=log.name))
    print(name, results[-1]["status"], flush=True)
    if not passed: raise RuntimeError(f"{name} failed; see {log}")

def check(condition, name):
    results.append(dict(name=name,status="PASS" if condition else "FAIL"))
    print(name, results[-1]["status"],flush=True)
    if not condition: raise RuntimeError(name)

def request(url):
    try:
        with urllib.request.urlopen(url,timeout=5) as r: return r.status, r.read().decode("utf-8")
    except urllib.error.HTTPError as e: return e.code,e.read().decode("utf-8")

def smoke(published, name, path_base, group):
    with socket.socket() as s:
        s.bind(("127.0.0.1",0)); port=s.getsockname()[1]
    address=f"http://127.0.0.1:{port}"
    args=["dotnet",str(published/"Probe.Host.dll"),"--urls",address,"--ProbePathBase",path_base]
    if group: args += ["--ProbeManifest",str(ARTIFACTS/"manifest.json")]
    with (EVIDENCE/(name+"-server.log")).open("w",encoding="utf-8") as f:
        child=subprocess.Popen(args,cwd=published,env=ENV,stdout=f,stderr=subprocess.STDOUT)
        try:
            for attempt in range(80):
                if child.poll() is not None: raise RuntimeError(name+" server stopped; inspect server log")
                try:
                    code, html = request(address+path_base+"/")
                    if code == 200: break
                except (OSError,urllib.error.URLError): pass
                time.sleep(.1)
            else: raise RuntimeError(name+" startup timed out")
            check("Standard prototype" in html, name+" root SSR")
            check(f'<base href="{address}{path_base}/"' in html, name+" base path")
            code, html = request(address+path_base+"/extension/company-a?company=COMPB")
            if group:
                check(code==200 and "Company A prototype" in html,name+" direct custom SSR ignores forged company query")
                code, redirected = request(address+path_base+"/standard-entry")
                check(code==200 and "Company A prototype" in redirected and "Standard alias prototype" not in redirected, name+" SSR redirect reaches bound page")
                code, html = request(address+path_base+"/extension/company-b")
                check(code==200 and "Denied before data load" in html and "Company B prototype" not in html,name+" foreign route denied before child SSR")
                for asset in ["_content/GroupABC.Customization/notice.css","Probe.Host.styles.css","_content/GroupABC.Customization/GroupABC.Customization.bundle.scp.css"]:
                    status, body=request(address+path_base+"/"+asset)
                    check(status==200 and bool(body), name+" asset "+asset)
            else:
                check(code==404,name+" no group endpoint")
                code,_=request(address+path_base+"/_content/GroupABC.Customization/notice.css")
                check(code==404,name+" no group asset")
        finally:
            child.terminate()
            try: child.wait(timeout=10)
            except subprocess.TimeoutExpired: child.kill(); child.wait(timeout=5)

try:
    for label, group in [("standard",""),("group","GroupABC")]:
        run("poc-publish-"+label,["dotnet","publish",str(BASE/"Probe.Host/Probe.Host.csproj"),*COMMON,"-p:CustomerGroupPackage="+group,"--artifacts-path",str(ARTIFACTS/label),"-o",str(ARTIFACTS/("publish-"+label))])
    standard=ARTIFACTS/"publish-standard"; group=ARTIFACTS/"publish-group"
    standard_files=[str(p.relative_to(standard)) for p in standard.rglob("*") if p.is_file()]
    group_files=[str(p.relative_to(group)) for p in group.rglob("*") if p.is_file()]
    check(not any("GroupABC" in x for x in standard_files),"Standard publish excludes customer DLL and assets")
    check((group/"GroupABC.Customization.dll").exists(),"Group publish includes approved DLL")
    check("GroupABC.Customization" not in (standard/"Probe.Host.deps.json").read_text(),"Standard dependency graph excludes customer")
    check(hashlib.sha256((standard/"Probe.Contracts.dll").read_bytes()).digest()==hashlib.sha256((group/"Probe.Contracts.dll").read_bytes()).digest(),"Shared contract binary identical across releases")
    dll=group/"GroupABC.Customization.dll"
    manifest=[dict(AssemblyName="GroupABC.Customization",Version="1.0.0.0",Sha256=hashlib.sha256(dll.read_bytes()).hexdigest(),HostContractVersion=1)]
    (ARTIFACTS/"manifest.json").write_text(json.dumps(manifest,indent=2))
    (EVIDENCE/"poc-publish-inventory.json").write_text(json.dumps(dict(standard=standard_files,group=group_files,manifest=manifest),indent=2))
    run("poc-checks-build",["dotnet","build",str(BASE/"Probe.Checks/Probe.Checks.csproj"),*COMMON])
    run("poc-checks",["dotnet",str(BASE/"Probe.Checks/bin/Release/net10.0/Probe.Checks.dll"),str(dll)])
    run("poc-missing-manifest-startup",["dotnet",str(group/"Probe.Host.dll")],expected=1,required_text="Package allowlist mismatch")
    run("poc-unknown-group-build",["dotnet","build",str(BASE/"Probe.Host/Probe.Host.csproj"),*COMMON,"-p:CustomerGroupPackage=Unapproved"],expected=1,required_text="Unapproved customer group")
    for label, published, is_group in [("standard",standard,False),("group",group,True)]:
        for path_base in ["","/erpweb"]: smoke(published,"poc-http-"+label+("-subpath" if path_base else "-root"),path_base,is_group)
except Exception as e:
    results.append(dict(name="runner",status="FAIL",reason=str(e)))
    print(str(e),flush=True)
finally:
    summary=dict(artifact_directory=str(ARTIFACTS),results=results,sqlServer="NOT RUN",iis="NOT RUN",interactiveBrowser="NOT RUN")
    (EVIDENCE/"poc-results.json").write_text(json.dumps(summary,indent=2),encoding="utf-8")
raise SystemExit(1 if any(x["status"]=="FAIL" for x in results) else 0)
