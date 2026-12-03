"""Verify the published executable works with no adjacent wwwroot or SDK."""
import hashlib,json,os,shutil,socket,subprocess,tarfile,tempfile,time,urllib.request,zipfile
from pathlib import Path
root=Path(__file__).resolve().parents[1]
folder=Path(tempfile.mkdtemp(prefix='portable-',dir=root/'build'))
exe=folder/'axperf-server.exe';shutil.copy2(root/'build/server-net/axperf-server.exe',exe)
env=os.environ.copy();env['AXPERF_DATA_DIR']=str(folder/'data');env['AXPERF_LOCAL_DIR']=str(folder/'local')
with socket.socket() as sock:sock.bind(('127.0.0.1',0));port=sock.getsockname()[1]
log=open(folder/'server.log','w');process=subprocess.Popen([str(exe),'--no-browser','--port',str(port)],env=env,stdout=log,stderr=subprocess.STDOUT,creationflags=getattr(subprocess,'CREATE_NO_WINDOW',0))
try:
    base=f'http://127.0.0.1:{port}';end=time.monotonic()+30
    while True:
        try:
            with urllib.request.urlopen(base+'/api/health',timeout=3) as r:assert json.load(r)['version']=='0.4.0'
            break
        except OSError:
            if time.monotonic()>end:raise
            time.sleep(.25)
    for path in ('/','/app.js','/app.css','/monitor.js'):
        with urllib.request.urlopen(base+path,timeout=3) as response:
            data=response.read();assert len(data)>1000,(path,len(data))
    assert not (folder/'wwwroot').exists()
    for arch in ('aarch64','armv7hf'):
        with tarfile.open(folder/'local/eap'/f'axperf_{arch}.eap') as package:
            manifest=json.load(package.extractfile('manifest.json'));assert manifest['acapPackageConf']['setup']['version']=='0.4.0'
            assert package.getmember('lib/iperf3').mode&0o111
            assert not any(n.endswith('.a') for n in package.getnames())
    assert hashlib.sha256((folder/'local/bin/iperf3.exe').read_bytes()).hexdigest()=='0c6247dee85c3579eb10177591f003c8494fd0cd5fcb3df6b7b327a0c385ddd9'
    kit=root/'build/axperf-0.4.0-test-kit.zip'
    with zipfile.ZipFile(kit) as archive:
        checks=archive.read('SHA256SUMS.txt').decode('utf-8-sig').splitlines()
        for line in checks:
            digest,name=line.split('  ',1);assert hashlib.sha256(archive.read(name)).hexdigest()==digest,name
    print('PASS: standalone published UI, both embedded ACAPs, pinned Windows client, no bundled static libraries, kit checksums')
finally:
    process.terminate()
    try:process.wait(timeout=10)
    except subprocess.TimeoutExpired:process.kill();process.wait()
    log.close()
