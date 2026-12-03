"""Loopback-only integration tests with a deterministic timestamped RTSP device.
Runs the real companion with isolated storage. No physical device is contacted.
"""
import hashlib, http.server, json, os, re, select, socket, socketserver, struct
import subprocess, threading, time, urllib.error, urllib.request,io,zipfile
from pathlib import Path

ROOT=Path(__file__).resolve().parents[1]
WORK=ROOT/'build'/'integration'
WORK.mkdir(parents=True,exist_ok=True)
state={'fail_health':False,'status_calls':0,'connections':0,'delay':2.0,'digest_ok':0,'abort_ids':[]}
class Device(http.server.BaseHTTPRequestHandler):
    def log_message(self,*args):pass
    def answer(self,value,status=200):
        data=json.dumps(value).encode();self.send_response(status);self.send_header('Content-Type','application/json');self.send_header('Content-Length',str(len(data)));self.end_headers();self.wfile.write(data)
    def do_GET(self):
        path=self.path.split('?')[0]
        if path.endswith('/version'):
            self.answer({'version':'0.4.0','abort_ownership':'run_id','iperf3_executable':True},503 if state['fail_health'] else 200)
        elif path.endswith('/status'):
            state['status_calls']+=1;self.answer({'run_id':'camera-test','state':'running' if state['status_calls']==1 else 'done'})
        elif path.endswith('/result'):self.answer({'run_id':'camera-test','state':'done','exit_code':0,'output_valid':True,'iperf3':{}})
        elif path.endswith('/metrics'):self.answer({'unix_ms':time.time()*1000,'monotonic_ms':time.monotonic()*1000,'acap_rss_kb':4096,'memory_available_kb':200000,'load_1m':0.5})
        else:self.answer({},404)
    def do_POST(self):
        value=json.loads(self.rfile.read(int(self.headers.get('Content-Length',0))) or b'{}')
        if self.path.endswith('basicdeviceinfo.cgi'):
            self.answer({'data':{'propertyList':{'ProdFullName':'Loopback RTSP fixture','ProdShortName':'Fixture','Architecture':'aarch64','Version':'12.9.57','Soc':'test'}}})
        elif self.path.endswith('/run'):state['status_calls']=0;self.answer({'accepted':True,'run_id':'camera-test'},202)
        elif self.path.endswith('/abort'):state['abort_ids'].append(value.get('run_id'));self.answer({'aborted':True})
        elif self.path.endswith('streamstatus.cgi'):self.answer({'data':{'streams':[{'destination_address':'127.0.0.1','mime':'video/x-h264','transport_protocol':'TCP','user_agent':'test-viewer'}]}})
        else:self.answer({},404)
class Rtsp(socketserver.StreamRequestHandler):
    def read_request(self):
        line=self.rfile.readline(16384).decode().strip()
        if not line:return None,{},''
        method,url,_=line.split(' ',2);headers={}
        while True:
            line=self.rfile.readline(16384).decode().strip()
            if not line:break
            key,value=line.split(':',1);headers[key.lower()]=value.strip()
        return method,headers,url
    def answer(self,headers,extra='',body=b'',code=200):
        self.wfile.write(f'RTSP/1.0 {code} Response\r\nCSeq: {headers.get("cseq","1")}\r\nContent-Length: {len(body)}\r\n{extra}\r\n'.encode()+body);self.wfile.flush()
    def handle(self):
      try:
        while True:
            method,headers,url=self.read_request()
            if not method:return
            if method=='DESCRIBE':
                auth=headers.get('authorization','')
                if not auth:self.answer(headers,'WWW-Authenticate: Digest realm="test", nonce="nonce123", algorithm=SHA-256, qop="auth"\r\nWWW-Authenticate: Basic realm="test"\r\n',code=401);continue
                fields=dict((m[0],m[1] or m[2]) for m in re.findall(r'(\w+)=(?:"([^"]*)"|([^,\s]+))',auth))
                h=lambda x:hashlib.sha256(x.encode()).hexdigest()
                expected=h(f'{h("root:test:test-pass")}:{fields["nonce"]}:{fields["nc"]}:{fields["cnonce"]}:auth:{h("DESCRIBE:"+url)}')
                if fields['response']!=expected:self.answer(headers,code=401);continue
                state['digest_ok']+=1
                body=b'v=0\r\nm=video 0 RTP/AVP 96\r\na=rtpmap:96 H264/90000\r\na=control:trackID=1\r\n'
                self.answer(headers,f'Content-Base: rtsp://127.0.0.1:{self.server.server_address[1]}/axis-media/media.amp/\r\n',body)
            elif method=='SETUP':self.answer(headers,'Session: test-session;timeout=60\r\nTransport: RTP/AVP/TCP;unicast;interleaved=0-1\r\n')
            elif method=='PLAY':
                self.answer(headers,'Session: test-session\r\n');state['connections']+=1
                delay=state['delay'];sequence=0;ntp=lambda seconds:((int(seconds+2208988800)&0xffffffff)<<32)|int((seconds%1)*4294967296)
                while True:
                    wall=time.time();media=int(time.monotonic()*90000)&0xffffffff;timestamp=(media-int(delay*90000))&0xffffffff
                    if sequence%5==0:
                        sr=struct.pack('!BBHIQIII',128,200,6,7,ntp(wall),media,sequence,sequence*5)
                        self.wfile.write(b'$\x01'+struct.pack('!H',len(sr))+sr)
                    packet=struct.pack('!BBHIIHHQI',0x90,0xe0,sequence,timestamp,7,0xabac,3,ntp(wall-delay),0)+b'\x65test'
                    self.wfile.write(b'$\x00'+struct.pack('!H',len(packet))+packet);self.wfile.flush();sequence=(sequence+1)&65535
                    ready,_,_=select.select([self.connection],[],[],0)
                    if ready:
                        command,head,_=self.read_request()
                        if not command or command=='TEARDOWN':return
                        self.answer(head,'Session: test-session\r\n')
                    time.sleep(0.2)
            else:self.answer(headers)
      except (OSError,ValueError,KeyError):pass

http_device=http.server.ThreadingHTTPServer(('127.0.0.1',0),Device)
rtsp_device=socketserver.ThreadingTCPServer(('127.0.0.1',0),Rtsp);rtsp_device.daemon_threads=True
for service in (http_device,rtsp_device):threading.Thread(target=service.serve_forever,daemon=True).start()
with socket.socket() as reserve:reserve.bind(('127.0.0.1',0));port=reserve.getsockname()[1]
base=f'http://127.0.0.1:{port}';token=None
def api(method,path,value=None,headers=None,expected=200):
    body=None if value is None else json.dumps(value).encode()
    h={'Content-Type':'application/json'}
    if token:h['X-Axperf-Token']=token
    if headers:h.update(headers)
    request=urllib.request.Request(base+path,body,h,method=method)
    try:
        with urllib.request.urlopen(request,timeout=15) as response:data=response.read();code=response.status
    except urllib.error.HTTPError as error:data=error.read();code=error.code
    assert code==expected,(method,path,code,data[:500])
    return json.loads(data) if data else None
def until(test,seconds=15):
    end=time.monotonic()+seconds
    while time.monotonic()<end:
        value=test()
        if value:return value
        time.sleep(0.25)
    raise AssertionError('Timed out waiting for expected state')
env=os.environ.copy();env['AXPERF_DATA_DIR']=str(WORK/'data');env['AXPERF_LOCAL_DIR']=str(WORK/'local')
# A unique test directory means prior runs do not contaminate assertions.
tag=str(time.time_ns());env['AXPERF_DATA_DIR']+=tag;env['AXPERF_LOCAL_DIR']+=tag
log=open(WORK/'server.log','w')
exe=ROOT/'src/server-net/bin/Release/net10.0/win-x64/axperf-server.exe'
process=subprocess.Popen([str(exe),'--no-browser','--port',str(port)],env=env,stdout=log,stderr=subprocess.STDOUT,creationflags=getattr(subprocess,'CREATE_NO_WINDOW',0))
try:
    def started():
        try:return api('GET','/api/health')
        except (OSError,urllib.error.URLError):return False
    until(started,30)
    api('POST','/api/profiles',{},expected=403)
    api('GET','/api/session',headers={'Host':f'attacker.example:{port}'},expected=403)
    api('GET','/api/session',headers={'Origin':'https://attacker.example'},expected=403)
    token=api('GET','/api/session')['token']
    accept=api('POST','/api/devices',{'ip':'127.0.0.1','password':'test-pass','scheme':'http','management_port':http_device.server_port,'auto_install':False,'friendly_name':'<img src=x onerror=alert(1)>'},expected=202)
    device=accept['device']['id'];until(lambda:api('GET','/api/jobs/'+accept['job_id'])['state']=='done')
    outside=Path(env['AXPERF_DATA_DIR']).parent/'outside.json';outside.write_text('{"notes":"must remain unchanged"}')
    api('GET','/api/runs/..%5C../outside',expected=404)
    api('PATCH','/api/runs/..%5C../outside',{'notes':'overwrite'},expected=404)
    assert 'must remain unchanged' in outside.read_text()
    api('GET','/api/runs?range=2147483647d',expected=400)
    api('GET',f'/api/devices/{device}/pcap',expected=405)
    api('POST','/api/profiles',{'id':'loopback-test','name':'Loopback','legs':[{'name':'tcp_forward','kind':'tcp','duration_s':1,'parallel':1}]})
    run=api('POST','/api/runs',{'device_id':device,'profile_id':'loopback-test'})
    result=until(lambda:(r if (r:=api('GET','/api/runs/'+run['run_id']))['state']!='running' else None),25)
    assert result['state']=='error' and result['error_count']>0,result
    assert state['abort_ids']==['camera-test']
    history=api('GET','/api/runs');assert len(history)==1 and history[0]['status']=='error'
    state['fail_health']=True
    failed=api('POST','/api/runs',{'device_id':device,'profile_id':'loopback-test'})
    until(lambda:api('GET','/api/runs/'+failed['run_id'])['state']=='error')
    assert len(api('GET','/api/runs'))==2
    state['fail_health']=False
    monitor=api('POST','/api/monitors',{'device_id':device,'rtsp_port':rtsp_device.server_address[1]},expected=202)
    mid=monitor['id'];assert not monitor['options']['automatic_recovery']
    warning=until(lambda:(m if (m:=api('GET','/api/monitors/'+mid))['state']=='warning' else None),20)
    assert 1600<warning['latest']['age_ms']<2400,warning
    time.sleep(6);assert state['connections']==1,'Recovery must remain off by default'
    if os.environ.get('AXPERF_UI_TEST')=='1':subprocess.run(['node',str(ROOT/'tests/ui.cjs'),base,str(WORK)],check=True)
    state['delay']=0.1
    api('PATCH','/api/monitors/'+mid,{'enabled':True})
    until(lambda:state['connections']>=2)
    recovered=until(lambda:(m if (m:=api('GET','/api/monitors/'+mid))['state']=='healthy' else None),20)
    assert recovered['latest']['age_ms']<500 and recovered['reconnects']==1,recovered
    assert state['digest_ok']>=2,'Digest authentication not exercised'
    api('POST','/api/monitors/'+mid+'/events',{'message':'ACS Pro symptom marker'},expected=202)
    exported=api('POST','/api/monitors/'+mid+'/export')
    with urllib.request.urlopen(base+exported['download']) as response:
        with zipfile.ZipFile(io.BytesIO(response.read())) as bundle:
            current=json.loads(bundle.read('current-status.json'));assert any(e['kind']=='operator' for e in current['events'])
    api('DELETE','/api/monitors/'+mid,expected=202);until(lambda:api('GET','/api/monitors/'+mid)['state']=='stopped')
    state['delay']=2
    rtcp=api('POST','/api/monitors',{'device_id':device,'method':'rtcp','rtsp_port':rtsp_device.server_address[1]},expected=202)
    until(lambda:api('GET','/api/monitors/'+rtcp['id'])['state']=='warning',20)
    api('DELETE','/api/monitors/'+rtcp['id'],expected=202);until(lambda:api('GET','/api/monitors/'+rtcp['id'])['state']=='stopped')
    print('PASS: local API guards, traversal, failure reporting/history, ownership cleanup, SHA-256 RTSP Digest, ONVIF/RTCP age, 1-second warning, recovery default-off and opt-in reconnect, evidence ZIP')
finally:
    process.terminate()
    try:process.wait(timeout=10)
    except subprocess.TimeoutExpired:process.kill();process.wait()
    log.close();http_device.shutdown();rtsp_device.shutdown()
