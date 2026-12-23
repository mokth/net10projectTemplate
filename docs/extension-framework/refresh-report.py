"""Summarize observed Gate 0 artifacts without approving a gate."""
from pathlib import Path
import json
import hashlib
import re
import xml.etree.ElementTree as ET
BASE = Path(__file__).resolve().parent
E = BASE / 'evidence'
ns = {'t':'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'}
trx = E / 'test-results/baseline.trx'
unit = dict(status='NOT COMPLETED / INTERRUPTED', passed=0, failed=0, skipped=0)
if trx.exists():
    root = ET.parse(trx).getroot()
    counter = root.find('t:ResultSummary/t:Counters',ns)
    if counter is not None:
        a = counter.attrib
        unit = dict(status='PASS' if all(a.get(k,'0')=='0' for k in ['failed','error','aborted']) else 'FAIL',
            total=int(a['total']), passed=int(a['passed']), failed=int(a['failed']), skipped=int(a.get('notExecuted',0)), counters=a)
        unit['failures']=[dict(name=x.attrib.get('testName'),outcome=x.attrib.get('outcome')) for x in root.findall('t:Results/t:UnitTestResult',ns) if x.attrib.get('outcome') not in ('Passed','NotExecuted')]
if (E/'baseline-interrupted.json').exists() and (not trx.exists() or trx.stat().st_mtime <= (E/'baseline-interrupted.json').stat().st_mtime): unit['status']='NOT COMPLETED / INTERRUPTED'
(E / 'baseline-test-summary.json').write_text(json.dumps(unit,indent=2),encoding='utf-8')
poc = json.loads((E / 'poc-results.json').read_text()) if (E / 'poc-results.json').exists() else {'results':[]}
poc_pass = sum(r['status']=='PASS' for r in poc['results'])
poc_fail = sum(r['status']=='FAIL' for r in poc['results'])
checks=None
for line in (E/'poc-checks.log').read_text().splitlines():
    if line.startswith('{"passed"'): checks=json.loads(line)
inv=json.loads((E/'source-inventory.json').read_text())
focused = dict(status='NOT COMPLETED',passed=0,failed=0,skipped=0)
focused_trx=E/'focused-results/focused.trx'
if focused_trx.exists():
    fc=ET.parse(focused_trx).getroot().find('t:ResultSummary/t:Counters',ns).attrib
    focused=dict(status='PASS' if int(fc.get('executed','0'))>0 and all(fc.get(k,'0')=='0' for k in ['failed','error','aborted']) else 'FAIL',passed=int(fc['passed']),failed=int(fc['failed']),skipped=int(fc.get('notExecuted',0)))
(E/'focused-test-summary.json').write_text(json.dumps(focused,indent=2),encoding='utf-8')
sql=dict(status='NOT RUN',passed=0,failed=0,cleanup='NOT VERIFIED',result_file=None)
local_results=sorted(E.glob('local-sql-result-*.json'),key=lambda p:p.name)
if local_results:
    selected=local_results[-1]
    try:
        record=json.loads(selected.read_text(encoding='utf-8-sig'))
        expected=re.findall(r'await Check\("([^\"]+)"', (BASE/'sql-proofs/Program.cs').read_text(encoding='utf-8-sig'))
        actual=record.get('checks',[])
        core=BASE.parents[1]/'ErpWeb.Core/bin/Release/net10.0/ErpWeb.Core.dll'
        runner_core=BASE/'sql-proofs/bin/Release/net10.0/ErpWeb.Core.dll'
        expected_hash=record.get('coreAssemblySha256','').upper()
        run_log=selected.with_name(selected.name.replace('local-sql-result-','local-sql-run-').replace('.json','.log'))
        log_bytes=run_log.read_bytes()
        log_text=log_bytes.decode('utf-16' if log_bytes.startswith((b'\xff\xfe',b'\xfe\xff')) else 'utf-8-sig')
        valid=(len(expected)==12 and len(actual)==12 and {c['name'] for c in actual}==set(expected)
            and all(c['status']=='PASS' for c in actual)
            and record.get('status')=='SQL PROOFS PASS - NOT GATE 0 APPROVAL'
            and record.get('cleanup')=='PASS - scratch database and owned test files removed'
            and record.get('applicationDatabase')=='ERPWeb NOT OPENED OR MODIFIED'
            and record.get('sourceHead')==inv['head']
            and bool(re.fullmatch(r'Gate0_Extension_[0-9a-f]{32}',record.get('scratchDatabase','')))
            and int(record.get('databaseId',0))>=5
            and all(hashlib.sha256(f.read_bytes()).hexdigest().upper()==expected_hash for f in [core,runner_core])
            and all('PASS '+c['name'] in log_text for c in actual)
            and 'Cleanup: '+record['cleanup'] in log_text)
        if not valid: raise ValueError('SQL proof integrity/source/cleanup checks did not all match.')
        sql=dict(status='PASS - FOCUSED SQL PROOFS ONLY',passed=12,failed=0,cleanup=record['cleanup'],
            result_file=selected.name,run_log=run_log.name,sourceHead=record['sourceHead'],coreAssemblySha256=expected_hash,
            result_sha256=hashlib.sha256(selected.read_bytes()).hexdigest(),coverageLimits=record.get('coverageLimits',[]))
    except Exception as ex:
        sql=dict(status='NOT VERIFIED',passed=0,failed=0,cleanup='NOT VERIFIED',result_file=selected.name,reason=str(ex))
(E/'local-sql-verified.json').write_text(json.dumps(sql,indent=2),encoding='utf-8')
checks_pass=checks['passed'] if checks else 'NOT VERIFIED'
checks_fail=checks['failed'] if checks else 'NOT VERIFIED'
BASE.joinpath('TEST_BASELINE.md').write_text(f'''# Gate 0 test baseline

Baseline main `{inv['head']}`; actual current working tree with user edits preserved. SDK 10.0.402. No product source change.

| Verification | Observed result | Evidence |
|---|---|---|
| Full solution restore | PASS, single-node restore, cached packages, NuGetAudit disabled/offline | evidence/baseline-restore.log |
| Full solution Release build | PASS; 0 errors, 3443 existing warnings | evidence/baseline-build.log |
| Full regression suite | {unit['status']}; no complete result from the interrupted run | evidence/baseline-tests.log; evidence/test-results/baseline.trx; evidence/baseline-test-summary.json |
| Focused SO/PO/quote/numbering/menu/access/navigation checks | {focused['status']}: {focused['passed']} passed, {focused['failed']} failed, {focused['skipped']} skipped | evidence/focused-tests.log; evidence/focused-results/focused.trx |
| Isolated executable checks | {checks_pass} passed; {checks_fail} failed | evidence/poc-checks.log |
| Publish/HTTP runner scenarios | {poc_pass} passed; {poc_fail} failed | evidence/poc-results.json; poc-*.log |
| Protected tracked production source | {inv['protected_files']} files byte-identical to task-start snapshot | evidence/production-source-hashes.json |
| Local SQL runner: numbering/attachment services + synthetic policy adapter | {sql['status']}: {sql['passed']} passed, {sql['failed']} failed; cleanup verified | evidence/{sql['result_file']}; evidence/local-sql-verified.json |
| Full SO/PO/QT/sourcing save/import SQL parity | NOT RUN; focused SQL proofs do not execute these full service paths | sql-proofs/README.md |
| Real IIS/interactive browser and staging ERP | NOT RUN | Acceptance hold |

Exact full-suite command:

```powershell
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build --no-restore --logger "trx;LogFileName=baseline.trx" --results-directory docs/extension-framework/evidence/test-results
```

Prototype entrypoint: `python docs/extension-framework/poc/run-proofs.py`. Each process command and exit is logged. Initial path-reproducibility failure is retained in poc-results-initial.json and was fixed with an artifact PathMap. Initial parallel solution build failed without useful diagnostics; single-node diagnostic build succeeded. Compiler-server pipe restrictions are recorded. Prototype uses UseSharedCompilation=false and no external NuGet dependencies.

Many existing SO/PO/QT tests use test numbering implementations. Passing them does not prove real SQL numbering rollback. Quote snapshot/forced rollback and PR remaining tests are regression baselines, not newly wired extension SQL evidence. Skipped scratch-SQL tests are NOT successful SQL runs. No customer SQL DB was used; normal unit fixtures use their disposable/in-memory SQLite state.

No stock/costing/quantity code changed. This is baseline evidence, not validation of new costing implementation. Gate 0 is not accepted by these counts alone.
''',encoding='utf-8')
BASE.joinpath('GATE0_RESULT.md').write_text(f'''# Customer extension framework - Gate 0 result

**Status: PARTIAL / BLOCKED. Gate 1+ is NOT approved or implemented.**

Implemented the authorized isolated prototype and evidence work from the attached v4.2 plan. Current main: `{inv['head']}`. Remote branch and working-tree evidence: evidence/repository-baseline.json.

- Solution build: PASS (0 errors; existing warnings).
- Full regression: **NOT COMPLETED**; stopped while still progressing after 32+ minutes. No full-suite pass claimed.
- Focused seam regression: **{focused['status']}: {focused['passed']} passed, {focused['failed']} failed, {focused['skipped']} skipped**.
- Local SQL proofs: **{sql['status']}: {sql['passed']} passed, {sql['failed']} failed**; cleanup: **{sql['cleanup']}**.
- Prototype: **{checks_pass} executable checks passed**; runner **{poc_pass} passed / {poc_fail} failed** scenarios.
- Standard/group conditional publish, integrity failure, duplicate literal route rejection, immutable policy interleavings, deny-before-child-read and root plus /erpweb Kestrel SSR/assets exercised. These are isolated feasibility results.
- **{inv['protected_files']} tracked production files unchanged** from task-start hashes. No ERP service/menu/permission/schema/SQL/stock/costing/WIP/invoice/posting/rollback/flag changes.

The full framework and customer transaction screens are not installed. The owner ran the local SQL proof runner successfully from normal Windows PowerShell; the saved JSON, log, pinned source SHA and exact core assembly hash were verified. Real numbering and attachment service mechanics and synthetic SQL policy interleavings passed. These do not execute full SO/PO/quotation/sourced-PO save services or new production rule hooks. Full transaction/approval/PR/CJ parity, IIS and interactive-browser/stale-circuit verification remain outstanding. The pre-existing empty CJ consumption mutation block remains documented and unchanged.

Read [GATE0_EVIDENCE.md](GATE0_EVIDENCE.md) for every acceptance requirement; [TEST_BASELINE.md](TEST_BASELINE.md) for evidence and limits; [README.md](README.md) for reproduction and [sql-proofs/README.md](sql-proofs/README.md) for the local SQL runner and its limits. All requested Gate 0 documents, inventories and disposable prototype are in this directory.

The focused SQL checkpoint is now passed; rerunning connection probes is unnecessary. Remaining work: full service-path evidence where required by the plan, local-development browser execution and independent Gate 0 review. Owner selected local development; IIS deployment remains a separate NOT RUN check. Run `Run-Gate0-Web-Local.cmd` from normal Windows so the browser can reach the fixture; see LOCAL_DEVELOPMENT_BROWSER_PROOF.md. ERPWeb was not opened or modified by the scratch runner. Execute the outstanding proofs and obtain independent evidence review before authorizing any later gate. No source-only PASS, 10/10 or deployment approval is asserted.

Rollback: remove only this task's new docs/extension-framework files. No production or SQL rollback is needed. Existing user changes preserved. No commit/push/deployment performed.
''',encoding='utf-8')
print(json.dumps(dict(baseline=unit,focused=focused,local_sql=sql,prototype_checks=checks,runner_passed=poc_pass,runner_failed=poc_fail,gate='PARTIAL / BLOCKED'),indent=2))
