"""Temporary loopback-only fixture servers for real-browser Gate 0 checks."""
from pathlib import Path
import json, os, socket, subprocess, time, urllib.request
BASE=Path(__file__).resolve().parent
E=BASE.parent/'evidence'
result=json.loads((E/'poc-results.json').read_text())
artifacts=Path(result['artifact_directory'])
published=artifacts/'publish-group'
manifest=artifacts/'manifest.json'
lease=BASE/'artifacts'/('browser-'+time.strftime('%Y%m%d-%H%M%S'))
lease.mkdir(parents=True)
stop=lease/'stop'
children=[];handles=[];surfaces=[]
try:
    for label,path_base in [('root',''),('subpath','/erpweb')]:
        with socket.socket() as s: s.bind(('127.0.0.1',0));port=s.getsockname()[1]
        address=f'http://127.0.0.1:{port}'
        log=lease/(label+'.log');h=log.open('w',encoding='utf-8');handles.append(h)
        cmd=['dotnet',str(published/'Probe.Host.dll'),'--urls',address,'--ProbeManifest',str(manifest),'--ProbePathBase',path_base]
        child=subprocess.Popen(cmd,cwd=published,stdout=h,stderr=subprocess.STDOUT);children.append(child)
        for attempt in range(100):
            if child.poll() is not None: raise RuntimeError('Fixture stopped: '+str(log))
            try:
                with urllib.request.urlopen(address+path_base+'/',timeout=2) as response:
                    body=response.read().decode()
                    if 'Gate 0 local development fixture' in body: break
            except OSError: pass
            time.sleep(.1)
        else: raise RuntimeError('Fixture startup timed out')
        surfaces.append(dict(label=label,base_url=address+path_base,pid=child.pid,log=str(log)))
    metadata=dict(surfaces=surfaces,stop_file=str(stop),published=str(published),manifest=str(manifest),source='isolated prototype, no ERP services or SQL')
    (E/'browser-fixture-lease.json').write_text(json.dumps(metadata,indent=2))
    print(json.dumps(metadata,indent=2),flush=True)
    expiry=time.monotonic()+1200
    while not stop.exists() and time.monotonic()<expiry: time.sleep(.2)
except KeyboardInterrupt:
    print('Stop requested; cleaning up fixture servers.',flush=True)
finally:
    for child in children:
        if child.poll() is None:
            child.terminate()
            try:child.wait(timeout=5)
            except subprocess.TimeoutExpired:child.kill();child.wait(timeout=5)
    for handle in handles:handle.close()
    if (E/'browser-fixture-lease.json').exists():
        saved=json.loads((E/'browser-fixture-lease.json').read_text())
        if saved.get('stop_file')==str(stop):
            saved['status']='STOPPED'
            (E/'browser-fixture-lease.json').write_text(json.dumps(saved,indent=2))
    print('Temporary fixture servers stopped.',flush=True)
