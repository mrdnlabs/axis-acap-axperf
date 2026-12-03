/* Bounded, non-overlapping monitor polling. All device data is rendered with textContent. */
(() => {
'use strict';
const $=id=>document.getElementById(id);
const api=(method,path,body)=>window.axperfApi(method,path,body);
function node(tag,text,cls){const e=document.createElement(tag);if(text!=null)e.textContent=text;if(cls)e.className=cls;return e;}
function button(text,action){const e=node('button',text,'btn');e.type='button';e.addEventListener('click',async()=>{e.disabled=true;try{await action();await refresh();}catch(err){$('monitor-error').textContent=err.message;}finally{e.disabled=false;}});return e;}
const ms=v=>v==null?'—':`${Math.round(v)} ms`;
let devices=[],busy=false,profilesFor=null;
const chartData=new Map(),secondData=new Map();
const TITLES={viewer:'Viewer-reported display age',screen:'Displayed-frame age read off this screen'};
function draw(canvas,values,seconds,threshold){
 const width=Math.max(320,canvas.clientWidth),ratio=window.devicePixelRatio||1;
 const ctx=canvas.getContext('2d');canvas.width=width*ratio;canvas.height=110*ratio;ctx.scale(ratio,ratio);ctx.clearRect(0,0,width,110);
 const valid=values.filter(v=>v.age_ms!=null);
 const max=Math.max(threshold*1.5,...valid.map(v=>v.age_ms),...seconds.filter(s=>s.max_age_ms!=null).map(s=>s.max_age_ms),1);
 ctx.strokeStyle='#a88835';ctx.setLineDash([4,4]);ctx.beginPath();ctx.moveTo(0,100-threshold/max*90);ctx.lineTo(width,100-threshold/max*90);ctx.stroke();ctx.setLineDash([]);
 // per-second worst age (every frame counted): shows bursts that the 1 Hz sample line can miss
 ctx.strokeStyle='#c46b6b';ctx.lineWidth=1;ctx.beginPath();let pen=false;
 seconds.forEach((s,i)=>{if(s.max_age_ms==null){pen=false;return;}const x=i/Math.max(seconds.length-1,1)*width,y=100-s.max_age_ms/max*90;if(pen)ctx.lineTo(x,y);else ctx.moveTo(x,y);pen=true;});ctx.stroke();
 ctx.strokeStyle='#a3c46b';ctx.lineWidth=2;ctx.beginPath();pen=false;
 values.forEach((v,i)=>{if(v.age_ms==null){pen=false;return;}const x=i/Math.max(values.length-1,1)*width,y=100-v.age_ms/max*90;if(pen)ctx.lineTo(x,y);else ctx.moveTo(x,y);pen=true;});ctx.stroke();
 if(valid.length===1){ctx.fillStyle='#a3c46b';ctx.beginPath();ctx.arc(3,100-valid[0].age_ms/max*90,3,0,Math.PI*2);ctx.fill();}
 ctx.fillStyle='#999';ctx.font='11px monospace';ctx.fillText(`${Math.round(threshold)} ms threshold · green: 1 Hz age · red: per-second worst`,6,12);
}
function stallText(s){
 let t=`${new Date(s.at).toLocaleTimeString()} · ${s.scope}: no frame for ${Math.round(s.gap_ms)} ms, then ${s.burst_frames} frames in 1 s (steady ≈ ${Math.round(s.expected_frames)})`;
 if(s.peak_age_ms!=null)t+=`, peak age ${Math.round(s.peak_age_ms)} ms`;
 if(s.age_step_ms!=null)t+=`, age ${Math.round(s.age_before_ms)} → ${Math.round(s.age_after_ms)} ms (${s.age_step_ms>=0?'+':''}${Math.round(s.age_step_ms)} ms lasting)`;
 if(s.interpretation)t+=` — ${s.interpretation}`;
 return t;
}
function connectionsTable(m){
 const wrap=node('div');
 wrap.append(node('p',`Other processes' connections to this device: ${(m.connections||[]).length} · extended TCP statistics: ${m.connection_stats||'—'}`,'settings__hint'));
 if(!(m.connections||[]).length)return wrap;
 const table=node('table','', 'monitor-connections');const head=node('tr');
 for(const h of ['Process','Local port','Opened','Rate','Unread by app','Min rwin','RTO','RTT'])head.append(node('th',h));
 table.append(head);
 for(const c of m.connections){const r=node('tr');
  for(const v of [c.process,String(c.local_port),c.created_utc?new Date(c.created_utc).toLocaleTimeString():'—',c.rate_kbps==null?'—':`${Math.round(c.rate_kbps)} kbit/s`,c.app_queue_bytes==null?'—':`${Math.round(c.app_queue_bytes/1024)} KiB`,c.min_rwin_sent==null?'—':String(c.min_rwin_sent),c.timeouts==null?'—':String(c.timeouts),c.rtt_ms==null?'—':`${c.rtt_ms} ms`])r.append(node('td',v));
  table.append(r);}
 wrap.append(table);return wrap;
}
async function loadProfiles(){
 const id=$('monitor-device').value;if(!id||id===profilesFor)return;profilesFor=id;
 const list=$('monitor-profiles');list.replaceChildren();
 try{const profiles=await api('GET',`/api/devices/${id}/stream-profiles`);for(const p of profiles){const o=node('option');o.value=p.name;o.label=p.parameters||p.description||'';list.append(o);}}catch{/* optional */}
}
function methodChanged(){
 const method=$('monitor-method').value,screen=method==='screen',probe=!['viewer','screen'].includes(method);
 document.querySelectorAll('.monitor-probe').forEach(e=>e.hidden=!probe);
 document.querySelectorAll('.monitor-screen').forEach(e=>e.hidden=!screen);
 $('monitor-recovery').checked=probe&&$('monitor-recovery').checked;$('monitor-recovery').disabled=!probe;
}
async function refresh(){
 if(busy)return;busy=true;
 try{
  devices=await api('GET','/api/devices');
  const choice=$('monitor-device'),selected=choice.value;
  choice.replaceChildren(...devices.map(d=>{const o=node('option',`${d.friendly_name} (${d.ip})`);o.value=d.id;return o;}));
  if(devices.some(d=>d.id===selected))choice.value=selected;
  loadProfiles();
  const monitors=await api('GET','/api/monitors');const root=$('monitor-results');root.replaceChildren();
  if(!monitors.length)root.append(node('p','No monitors running. Start a probe, a screen reader, or register a viewer timing session.','settings__hint'));
  for(const m of monitors){
   const card=node('article',null,'monitor-card');const name=devices.find(d=>d.id===m.device_id)?.friendly_name||m.device_id;
   const kind=TITLES[m.options.method]||('Independent probe arrival age'+(m.options.stream_profile?` · profile ${m.options.stream_profile}`:''));
   card.append(node('h3',`${name} · ${kind}`));
   const reading=m.latest,age=reading?.age_ms;
   const status=node('p',`${m.state.toUpperCase()} · ${age==null?'age unknown':(age/1000).toFixed(3)+' s'}${reading?.uncertainty_ms!=null?' ± '+Math.round(reading.uncertainty_ms)+' ms':''}`,`monitor-state monitor-state--${m.state}`);status.setAttribute('aria-live','polite');card.append(status);
   card.append(node('p',`${reading?.method||'Waiting for source timestamps'} · clock ${m.clock?.source||'unknown'} · threshold ${m.options.warning_ms/1000} s · ${m.frames} frames · ${(m.bytes/1048576).toFixed(1)} MiB · ${m.reconnects} reconnects`,'settings__hint'));
   card.append(node('p',`Stalls ≥ ${m.options.stall_ms} ms: ${m.stall_count} · longest ${ms(m.longest_gap_ms)}${m.options.method==='screen'?` · overlay region ${m.screen_region?m.screen_region.join(','):'locating…'}`:''}`,'settings__hint'));
   if(reading?.reason)card.append(node('p',reading.reason,'settings__hint'));
   if(m.error)card.append(node('p',m.error,'monitor-error'));
   const values=chartData.get(m.id)||[];if(reading && values.at(-1)?.observed_at!==reading.observed_at)values.push(reading);while(values.length>300)values.shift();chartData.set(m.id,values);
   const secs=secondData.get(m.id)||[];for(const s of (m.seconds||[]))if(!secs.some(x=>x.at===s.at))secs.push(s);secs.sort((a,b)=>a.at<b.at?-1:1);while(secs.length>300)secs.shift();secondData.set(m.id,secs);
   const canvas=node('canvas');canvas.className='monitor-chart';canvas.setAttribute('aria-label','Recent measured image age with warning threshold');card.append(canvas);
   if((m.stalls||[]).length){const box=node('details');box.open=true;box.append(node('summary',`Recent stalls (${m.stalls.length})`));const ul=node('ul');for(const s of m.stalls.slice(-6).reverse())ul.append(node('li',stallText(s)));box.append(ul);card.append(box);}
   card.append(connectionsTable(m));
   card.append(node('p',`Device available RAM: ${m.camera_available_kb==null?'unavailable':Math.round(m.camera_available_kb/1024)+' MiB'} · axperf ACAP RSS: ${m.acap_rss_kb==null?'unavailable':Math.round(m.acap_rss_kb/1024)+' MiB'} · host axperf private memory: ${Math.round(m.host_private_bytes/1048576)} MiB · handles ${m.host_handles}`,'settings__hint'));
   const controls=node('div',null,'monitor-controls');
   const probe=!['viewer','screen'].includes(m.options.method);
   if(m.state!=='stopped'){
    controls.append(button('Stop monitor',()=>api('DELETE',`/api/monitors/${m.id}`)));
    if(probe)controls.append(button('Reconnect probe',()=>api('POST',`/api/monitors/${m.id}/reconnect`)));
    const label=node('label');const toggle=node('input');toggle.type='checkbox';toggle.checked=m.options.automatic_recovery;toggle.disabled=!probe;
    toggle.addEventListener('change',async()=>{try{await api('PATCH',`/api/monitors/${m.id}`,{enabled:toggle.checked});}catch(err){toggle.checked=!toggle.checked;$('monitor-error').textContent=err.message;}});
    label.append(toggle,document.createTextNode(' Automatic probe reconnect'));controls.append(label);
   }
   controls.append(button('Mark incident',async()=>{const message=prompt('Describe the observed delay or test action (no passwords).','ACS Pro live video appears delayed');if(message)await api('POST',`/api/monitors/${m.id}/events`,{message});}));
   controls.append(button('Export evidence',async()=>{const ready=await api('POST',`/api/monitors/${m.id}/export`);const link=node('a');link.href=ready.download;link.download='';link.click();}));card.append(controls);
   const detail=node('details');detail.append(node('summary',`Recent events / stream destinations · session ${m.id}`));
   const list=node('ul');for(const event of m.events.slice(-8))list.append(node('li',`${new Date(event.at).toLocaleTimeString()} · ${event.kind}: ${event.message}`));detail.append(list);
   if(m.stream_topology)detail.append(node('pre',m.stream_topology));card.append(detail);root.append(card);draw(canvas,values,secs,m.options.warning_ms);
  }
 }catch(err){$('monitor-error').textContent=err.message;}finally{busy=false;}
}
function region(){
 const text=$('monitor-region').value.trim();if(!text||text==='auto')return null;
 const parts=text.split(',').map(Number);if(parts.length!==4||parts.some(n=>!Number.isInteger(n)||n<0))throw new Error('Overlay region must be x,y,w,h or auto');return parts;
}
document.addEventListener('DOMContentLoaded',()=>{
 $('monitor-method').addEventListener('change',methodChanged);methodChanged();
 $('monitor-device').addEventListener('change',loadProfiles);
 $('monitor-locate').addEventListener('click',async()=>{
  $('monitor-error').textContent='';
  try{const found=await api('POST',`/api/screen/locate?output=${Number($('monitor-output').value)||0}`);$('monitor-region').value=found.region.join(',');$('monitor-error').textContent=`Overlay found: ${found.text} at ${found.region.join(',')}`;}
  catch(err){$('monitor-error').textContent=err.message;}
 });
 $('monitor-form').addEventListener('submit',async event=>{
  event.preventDefault();const submit=$('monitor-start');submit.disabled=true;$('monitor-error').textContent='';
  try{await api('POST','/api/monitors',{device_id:$('monitor-device').value,method:$('monitor-method').value,warning_ms:Number($('monitor-threshold').value)*1000,automatic_recovery:$('monitor-recovery').checked,
   fps:Number($('monitor-fps').value),resolution:$('monitor-resolution').value.trim(),use_tls:$('monitor-tls').checked,rtsp_port:Number($('monitor-port').value),
   stream_profile:$('monitor-profile').value.trim()||null,audio:$('monitor-audio').checked,stall_ms:Number($('monitor-stall').value),clock_source:$('monitor-clock').value,
   screen_region:region(),screen_output:Number($('monitor-output').value)||0});await refresh();}
  catch(err){$('monitor-error').textContent=err.message;}finally{submit.disabled=false;}
 });
 $('monitor-tls').addEventListener('change',()=>{$('monitor-port').value=$('monitor-tls').checked?'322':'554';});
 (async function poll(){await refresh();setTimeout(poll,2000);})();
});
})();
