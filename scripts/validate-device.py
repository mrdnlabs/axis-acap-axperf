"""Lab validation. Reads untracked device credentials without printing or passing them as argv.
Use --deploy to install the supplied package; otherwise all checks are read-only.
"""
import argparse,json,time,xml.etree.ElementTree as ET
from pathlib import Path
import requests
from requests.auth import HTTPDigestAuth
import urllib3
urllib3.disable_warnings(urllib3.exceptions.InsecureRequestWarning)
p=argparse.ArgumentParser();p.add_argument('--deploy',action='store_true');p.add_argument('--info-only',action='store_true');p.add_argument('--eap');p.add_argument('--env',default='.env.devices');p.add_argument('--output',default='build/device-validation.json');args=p.parse_args()
values={}
for line in Path(args.env).read_text().splitlines():
    if '=' in line and not line.lstrip().startswith('#'):
        key,value=line.split('=',1);values[key.strip()]=value.strip().strip('"').strip("'")
base=values.get('DEPLOY_PROTO','https')+'://'+values['DEPLOY_TARGET']
s=requests.Session();s.verify=False;s.auth=HTTPDigestAuth(values['DEPLOY_USER'],values['DEPLOY_PASS'])
def get(path):r=s.get(base+path,timeout=8);r.raise_for_status();return r
def post(path,value):r=s.post(base+path,json=value,timeout=8);r.raise_for_status();return r
def apps():return ET.fromstring(get('/axis-cgi/applications/list.cgi').text)
info=post('/axis-cgi/basicdeviceinfo.cgi',{'apiVersion':'1.3','method':'getAllProperties'}).json()['data']['propertyList']
summary={'model':info.get('ProdFullName'),'axis_os':info.get('Version'),'architecture':info.get('Architecture'),'checks':{}}
if args.info_only:
    summary['axperf_installed']=[a.attrib.get('Version') for a in apps().iter('application') if a.attrib.get('Name')=='axperf']
    print(json.dumps(summary,indent=2));raise SystemExit(0)
if args.deploy:
    if not args.eap:raise SystemExit('--eap required for --deploy')
    package=Path(args.eap)
    for attempt in range(2):
        with package.open('rb') as file:
            upload=s.post(base+'/axis-cgi/applications/upload.cgi',files={'file':(package.name,file,'application/octet-stream')},timeout=90)
        upload.raise_for_status()
        if 'Error:' in upload.text:raise RuntimeError('Upload rejected: '+upload.text.strip()[:200])
        until=time.monotonic()+65;found=False
        while time.monotonic()<until:
            found=any(a.attrib.get('Name')=='axperf' and a.attrib.get('Version')=='0.4.0' for a in apps().iter('application'))
            if found:break
            time.sleep(2)
        if found:break
    if not found:raise RuntimeError('Updated axperf was not registered')
    get('/axis-cgi/applications/control.cgi?action=start&package=axperf')
    until=time.monotonic()+35
    while True:
        try:
            version=get('/local/axperf/api/version').json()
            if version.get('version')=='0.4.0':break
        except (requests.RequestException,ValueError):pass
        if time.monotonic()>until:raise RuntimeError('ACAP did not become ready')
        time.sleep(1)
summary['version']=get('/local/axperf/api/version').json()
summary['metrics']=get('/local/axperf/api/metrics').json()
summary['checks']['precise_clock']=summary['metrics'].get('unix_ms',0)>0
try:
    direct=requests.get('http://'+values['DEPLOY_TARGET']+':8083/health',timeout=2)
    summary['checks']['control_port_blocked']=direct.status_code!=200
except requests.RequestException:summary['checks']['control_port_blocked']=True
if args.deploy:
    accepted=post('/local/axperf/api/run',{'port':53201,'duration_s':1}).json();rid=accepted['run_id']
    wrong=s.post(base+'/local/axperf/api/abort',json={'run_id':'another-run'},timeout=5)
    summary['checks']['abort_ownership']=wrong.status_code==409
    read=s.get(base+'/local/axperf/api/abort',timeout=5);summary['checks']['abort_get_rejected']=read.status_code==405
    post('/local/axperf/api/abort',{'run_id':rid})
    until=time.monotonic()+5
    while time.monotonic()<until:
        status=get('/local/axperf/api/status').json()
        if status['state'] in ('aborted','done','error'):break
        time.sleep(.1)
    summary['checks']['abort_completed']=status['state']=='aborted'
    summary['checks']['result_valid_json']=isinstance(get('/local/axperf/api/result').json(),dict)
Path(args.output).parent.mkdir(parents=True,exist_ok=True);Path(args.output).write_text(json.dumps(summary,indent=2))
print(json.dumps(summary,indent=2))
if not all(summary['checks'].values()):raise SystemExit('One or more device checks failed')
