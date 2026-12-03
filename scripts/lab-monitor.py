"""Short low-rate validation against the configured lab device; isolated local storage."""
import json,os,socket,subprocess,time,urllib.request
from pathlib import Path
ROOT=Path(__file__).resolve().parents[1];WORK=ROOT/'build'/'lab-monitor';WORK.mkdir(parents=True,exist_ok=True)
values={}
for line in (ROOT/'.env.devices').read_text().splitlines():
    if '=' in line and not line.lstrip().startswith('#'):
        key,value=line.split('=',1);values[key.strip()]=value.strip().strip('"').strip("'")
with socket.socket() as sock:sock.bind(('127.0.0.1',0));port=sock.getsockname()[1]
base=f'http://127.0.0.1:{port}';token=None
def api(method,path,data=None):
    headers={'Content-Type':'application/json'}
    if token:headers['X-Axperf-Token']=token
    request=urllib.request.Request(base+path,None if data is None else json.dumps(data).encode(),headers,method=method)
    with urllib.request.urlopen(request,timeout=15) as response:
        body=response.read();return json.loads(body) if body else None
def until(test,seconds=30):
    end=time.monotonic()+seconds
    while time.monotonic()<end:
        result=test()
        if result:return result
        time.sleep(.5)
    raise TimeoutError('Expected state was not reached')
env=os.environ.copy();tag=str(time.time_ns());env['AXPERF_DATA_DIR']=str(WORK/('data-'+tag));env['AXPERF_LOCAL_DIR']=str(WORK/('local-'+tag))
log=open(WORK/'server.log','w');process=subprocess.Popen([str(ROOT/'src/server-net/bin/Release/net10.0/win-x64/axperf-server.exe'),'--port',str(port),'--no-browser'],env=env,stdout=log,stderr=subprocess.STDOUT,creationflags=getattr(subprocess,'CREATE_NO_WINDOW',0))
summary={}
try:
    def started():
        try:return api('GET','/api/health')
        except OSError:return False
    until(started);token=api('GET','/api/session')['token']
    registration=api('POST','/api/devices',{'ip':values['DEPLOY_TARGET'],'username':values['DEPLOY_USER'],'password':values['DEPLOY_PASS'],'scheme':values.get('DEPLOY_PROTO','https'),'auto_install':False,'friendly_name':'Lab device'})
    until(lambda:api('GET','/api/jobs/'+registration['job_id'])['state']!='running')
    device=next(d for d in api('GET','/api/devices') if d['id']==registration['device']['id']);summary['device']={key:device.get(key) for key in ('model','axis_os','arch')}
    api('POST','/api/profiles',{'id':'lab-uplink','name':'Lab UDP uplink 1 Mbit/s','legs':[{'name':'udp_uplink_1M','kind':'udp','duration_s':2,'parallel':1,'reverse':True,'bitrate':'1M'}]})
    run=api('POST','/api/runs',{'device_id':device['id'],'profile_id':'lab-uplink'})
    summary['iperf']=until(lambda:(r if (r:=api('GET','/api/runs/'+run['run_id']))['state']!='running' else None),35)
    print('Lab UDP uplink:',summary['iperf']['state'],flush=True)
    monitor=api('POST','/api/monitors',{'device_id':device['id'],'method':'auto','warning_ms':1000,'automatic_recovery':False})
    mid=monitor['id'];observations=[]
    for _ in range(12):
        time.sleep(5);status=api('GET','/api/monitors/'+mid)
        observations.append({key:status.get(key) for key in ('state','latest','clock','frames','bytes','acap_rss_kb','camera_available_kb','reconnects','error')})
        if status['state']=='error':break
    summary['observations']=observations;summary['last_monitor']=api('GET','/api/monitors/'+mid)
    export=api('POST','/api/monitors/'+mid+'/export')
    with urllib.request.urlopen(base+export['download'],timeout=10) as response:(WORK/'evidence.zip').write_bytes(response.read())
    api('DELETE','/api/monitors/'+mid);until(lambda:api('GET','/api/monitors/'+mid)['state']=='stopped')
    status=summary['last_monitor'];print('Lab monitor:',status['state'],'method=',(status.get('latest') or {}).get('method'),'age_ms=',(status.get('latest') or {}).get('age_ms'),'frames=',status['frames'],flush=True)
    assert summary['iperf']['state']=='done',summary['iperf']
    assert status.get('latest') and status['latest']['age_ms'] is not None and status['state'] in ('healthy','warning'),status
    assert status['reconnects']==0 and not status['options']['automatic_recovery']
finally:
    (WORK/'results.json').write_text(json.dumps(summary,indent=2));process.terminate()
    try:process.wait(timeout=10)
    except subprocess.TimeoutExpired:process.kill();process.wait()
    log.close()
