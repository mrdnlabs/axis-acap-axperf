/* Bounded, non-overlapping monitor polling. All device data is rendered with textContent. */
(() => {
'use strict';
const $=id=>document.getElementById(id);
const api=(method,path,body)=>window.axperfApi(method,path,body);
function node(tag,text,cls){const e=document.createElement(tag);if(text!=null)e.textContent=text;if(cls)e.className=cls;return e;}
function button(text,action){const e=node('button',text,'btn');e.type='button';e.addEventListener('click',async()=>{e.disabled=true;try{await action();await refresh();}catch(err){$('monitor-error').textContent=err.message;}finally{e.disabled=false;}});return e;}
let devices=[],busy=false;
const chartData=new Map();
function draw(canvas,values,threshold){
 const width=Math.max(320,canvas.clientWidth),ratio=window.devicePixelRatio||1;
 const ctx=canvas.getContext('2d');canvas.width=width*ratio;canvas.height=110*ratio;ctx.scale(ratio,ratio);ctx.clearRect(0,0,width,110);
 const valid=values.filter(v=>v.age_ms!=null);const max=Math.max(threshold*1.5,...valid.map(v=>v.age_ms),1);
 ctx.strokeStyle='#a88835';ctx.setLineDash([4,4]);ctx.beginPath();ctx.moveTo(0,100-threshold/max*90);ctx.lineTo(width,100-threshold/max*90);ctx.stroke();ctx.setLineDash([]);
 ctx.strokeStyle='#a3c46b';ctx.lineWidth=2;ctx.beginPath();let pen=false;
 values.forEach((v,i)=>{if(v.age_ms==null){pen=false;return;}const x=i/Math.max(values.length-1,1)*width,y=100-v.age_ms/max*90;if(pen)ctx.lineTo(x,y);else ctx.moveTo(x,y);pen=true;});ctx.stroke();
 if(valid.length===1){ctx.fillStyle='#a3c46b';ctx.beginPath();ctx.arc(3,100-valid[0].age_ms/max*90,3,0,Math.PI*2);ctx.fill();}
 ctx.fillStyle='#999';ctx.font='11px monospace';ctx.fillText(`${Math.round(threshold)} ms threshold · recent observations`,6,12);
}
async function refresh(){
 if(busy)return;busy=true;
 try{
  devices=await api('GET','/api/devices');
  const choice=$('monitor-device'),selected=choice.value;
  choice.replaceChildren(...devices.map(d=>{const o=node('option',`${d.friendly_name} (${d.ip})`);o.value=d.id;return o;}));
  if(devices.some(d=>d.id===selected))choice.value=selected;
  const monitors=await api('GET','/api/monitors');const root=$('monitor-results');root.replaceChildren();
  if(!monitors.length)root.append(node('p','No monitors running. Start a probe or register a viewer timing session.','settings__hint'));
  for(const m of monitors){
   const card=node('article',null,'monitor-card');const name=devices.find(d=>d.id===m.device_id)?.friendly_name||m.device_id;
   card.append(node('h3',`${name} · ${m.options.method==='viewer'?'Viewer-reported display age':'Independent probe arrival age'}`));
   const reading=m.latest,age=reading?.age_ms;
   const status=node('p',`${m.state.toUpperCase()} · ${age==null?'age unknown':(age/1000).toFixed(3)+' s'}${reading?.uncertainty_ms!=null?' ± '+Math.round(reading.uncertainty_ms)+' ms':''}`,`monitor-state monitor-state--${m.state}`);status.setAttribute('aria-live','polite');card.append(status);
   card.append(node('p',`${reading?.method||'Waiting for source timestamps'} · threshold ${m.options.warning_ms/1000} s · ${m.frames} frames · ${(m.bytes/1048576).toFixed(1)} MiB · ${m.reconnects} reconnects`,'settings__hint'));
   if(reading?.reason)card.append(node('p',reading.reason,'settings__hint'));
   if(m.error)card.append(node('p',m.error,'monitor-error'));
   const values=chartData.get(m.id)||[];if(reading && values.at(-1)?.observed_at!==reading.observed_at)values.push(reading);while(values.length>300)values.shift();chartData.set(m.id,values);
   const canvas=node('canvas');canvas.className='monitor-chart';canvas.setAttribute('aria-label','Recent measured image age with warning threshold');card.append(canvas);
   card.append(node('p',`Device available RAM: ${m.camera_available_kb==null?'unavailable':Math.round(m.camera_available_kb/1024)+' MiB'} · axperf ACAP RSS: ${m.acap_rss_kb==null?'unavailable':Math.round(m.acap_rss_kb/1024)+' MiB'} · host axperf private memory: ${Math.round(m.host_private_bytes/1048576)} MiB · handles ${m.host_handles}`,'settings__hint'));
   const controls=node('div',null,'monitor-controls');
   if(m.state!=='stopped'){
    controls.append(button('Stop monitor',()=>api('DELETE',`/api/monitors/${m.id}`)));
    if(m.options.method!=='viewer')controls.append(button('Reconnect probe',()=>api('POST',`/api/monitors/${m.id}/reconnect`)));
    const label=node('label');const toggle=node('input');toggle.type='checkbox';toggle.checked=m.options.automatic_recovery;toggle.disabled=m.options.method==='viewer';
    toggle.addEventListener('change',async()=>{try{await api('PATCH',`/api/monitors/${m.id}`,{enabled:toggle.checked});}catch(err){toggle.checked=!toggle.checked;$('monitor-error').textContent=err.message;}});
    label.append(toggle,document.createTextNode(' Automatic probe reconnect'));controls.append(label);
   }
   controls.append(button('Mark incident',async()=>{const message=prompt('Describe the observed delay or test action (no passwords).','ACS Pro live video appears delayed');if(message)await api('POST',`/api/monitors/${m.id}/events`,{message});}));
   controls.append(button('Export evidence',async()=>{const ready=await api('POST',`/api/monitors/${m.id}/export`);const link=node('a');link.href=ready.download;link.download='';link.click();}));card.append(controls);
   const detail=node('details');detail.append(node('summary',`Recent events / stream destinations · session ${m.id}`));
   const list=node('ul');for(const event of m.events.slice(-8))list.append(node('li',`${new Date(event.at).toLocaleTimeString()} · ${event.kind}: ${event.message}`));detail.append(list);
   if(m.stream_topology)detail.append(node('pre',m.stream_topology));card.append(detail);root.append(card);draw(canvas,values,m.options.warning_ms);
  }
 }catch(err){$('monitor-error').textContent=err.message;}finally{busy=false;}
}
document.addEventListener('DOMContentLoaded',()=>{
 $('monitor-method').addEventListener('change',()=>{const viewer=$('monitor-method').value==='viewer';$('monitor-recovery').checked=false;$('monitor-recovery').disabled=viewer;});
 $('monitor-form').addEventListener('submit',async event=>{
  event.preventDefault();const submit=$('monitor-start');submit.disabled=true;$('monitor-error').textContent='';
  try{await api('POST','/api/monitors',{device_id:$('monitor-device').value,method:$('monitor-method').value,warning_ms:Number($('monitor-threshold').value)*1000,automatic_recovery:$('monitor-recovery').checked,
   fps:Number($('monitor-fps').value),resolution:$('monitor-resolution').value,use_tls:$('monitor-tls').checked,rtsp_port:Number($('monitor-port').value)});await refresh();}
  catch(err){$('monitor-error').textContent=err.message;}finally{submit.disabled=false;}
 });
 $('monitor-tls').addEventListener('change',()=>{$('monitor-port').value=$('monitor-tls').checked?'322':'554';});
 (async function poll(){await refresh();setTimeout(poll,2000);})();
});
})();
