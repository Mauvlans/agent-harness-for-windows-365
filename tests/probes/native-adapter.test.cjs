const {test}=require('node:test');
const assert=require('node:assert/strict');
const fs=require('node:fs');const path=require('node:path');
const load=()=>import(require('node:url').pathToFileURL(path.resolve(__dirname,'../../src/wwwroot/native-viewer.js')).href);
function fixture(){
 const trace=[],listeners=new Map();let sdk;
 class Viewer {
  constructor(options){sdk=this;this.options=options;trace.push('construct');}
  on(k,f){listeners.set(k,f);}off(k){listeners.delete(k);}connect(){trace.push('connect');listeners.get('statusChanged')('connected');}
  takeControl(){trace.push('take');}releaseControl(){trace.push('release');}stop(){trace.push('stop');}
 }
 const ctl=new AbortController(),element={style:{},replaceChildren(){trace.push('clear');}};
 const api=async(action,body)=>{
  trace.push(action);
  if(action==='redeem')return{sessionId:'sid',ariToken:'SYNTHETIC-BROWSER-TOKEN',computerUrl:'https://ari.fixture.invalid/computers/id?api-version=1',viewerUrl:'https://packages.global.cloudinferenceplatform.azure.com/screenshare-sdk/1.0.0',mode:'interactive',expiresAt:new Date(Date.now()+60000).toISOString(),lease:'fixture',controlEpoch:0};
  if(action==='status')return{state:'ready',phase:'take',transition:'tx',controlEpoch:1};
  if(action==='prepare')return{state:'ready',transition:'tx',controlEpoch:body.action==='take'?1:1};
  if(action==='ack')return{accepted:true,controlEpoch:body.state==='view-only'?2:1};
 };
 return{Viewer,trace,ctl,element,api,ack:s=>listeners.get('statusChanged')?.(s),sdk:()=>sdk};
}
test('native redemption preserves only a closed reason code',async()=>{
 const {createNativeViewer}=await load();const f=fixture();const e=Error('secret credential URL');e.code='viewer_redeem_502';
 await assert.rejects(createNativeViewer({Viewer:f.Viewer}).connect({element:f.element,sessionId:'sid',ticket:'t',signal:f.ctl.signal,api:async()=>{throw e;},onStatus(){}}),error=>error.code==='viewer_redeem_502'&&!error.message.includes('secret'));
});

test('native acknowledgement timeout stays input-blocked and permits explicit hand-back recovery',async()=>{
 const {createNativeViewer}=await load();const f=fixture();const v=await createNativeViewer({Viewer:f.Viewer,ackTimeout:20}).connect({element:f.element,sessionId:'sid',ticket:'t',signal:f.ctl.signal,api:f.api,onStatus(){}});
 await assert.rejects(v.changeControl('human'),/ambiguous/);assert.equal(v.controlReady,false);assert.equal(f.element.inert,true);assert.equal(f.trace.filter(x=>x==='ack').length,0);const back=v.changeControl('agent');await new Promise(r=>setTimeout(r,2));f.ack('view-only');await back;assert.equal(v.controlReady,true);assert.equal(f.element.inert,true);assert.equal(f.trace.filter(x=>x==='prepare').length,2);v.disconnect();
});

test('14 second in-flight action pauses asynchronously without SDK take until drained',async()=>{
 const {createNativeViewer}=await load();const f=fixture();const statuses=[];const start=Date.now();let takes=0;
 const api=async(action,body)=>{if(action==='prepare')return{state:'pausing',transition:'tx',controlEpoch:1};if(action==='status')return{state:Date.now()-start<14000?'pausing':'ready',phase:'take',transition:'tx',controlEpoch:1};return f.api(action,body);};
 const v=await createNativeViewer({Viewer:f.Viewer,ackTimeout:100}).connect({element:f.element,sessionId:'sid',ticket:'t',signal:f.ctl.signal,api,onStatus:s=>statuses.push(s)});
 f.sdk().takeControl=()=>{takes++;assert.ok(Date.now()-start>=14000);f.ack('controlling');};
 try{const take=v.changeControl('human');await new Promise(r=>setTimeout(r,11000));assert.equal(takes,0);assert.equal(f.element.inert,true);assert.ok(statuses.some(s=>s.state==='pausing'&&s.elapsedSeconds>=10));await take;assert.equal(takes,1);assert.equal(v.controlReady,true);assert.equal(f.element.inert,false);}finally{v.disconnect();}
});

test('lost prepare response reconciles the new epoch and retry is explicit',async()=>{
 const {createNativeViewer}=await load();const f=fixture();let first=true;const api=async(action,body)=>{if(action==='prepare'&&first){first=false;throw Error('lost');}if(action==='prepare')assert.equal(body.controlEpoch,1);return f.api(action,body);};
 const v=await createNativeViewer({Viewer:f.Viewer,ackTimeout:100}).connect({element:f.element,sessionId:'sid',ticket:'t',signal:f.ctl.signal,api,onStatus(){}});
 try{await assert.rejects(v.changeControl('human'),/ambiguous/);assert.equal(f.trace.includes('take'),false);const retry=v.changeControl('human');await new Promise(r=>setTimeout(r,2));f.ack('controlling');await retry;assert.equal(f.element.inert,false);}finally{v.disconnect();}
});
test('late controlling acknowledgement remains blocked until explicit hand-back',async()=>{
 const {createNativeViewer}=await load();const f=fixture();const v=await createNativeViewer({Viewer:f.Viewer,ackTimeout:10}).connect({element:f.element,sessionId:'sid',ticket:'t',signal:f.ctl.signal,api:f.api,onStatus(){}});
 try{await assert.rejects(v.changeControl('human'),/ambiguous/);f.ack('controlling');assert.equal(v.recoveryReady,true);assert.equal(f.element.inert,true);const back=v.changeControl('agent');await new Promise(r=>setTimeout(r,1));f.ack('view-only');await back;assert.equal(v.controlReady,true);}finally{v.disconnect();}
});
test('pause budget and unknown desktop outcome never call SDK take',async()=>{
 const {createNativeViewer}=await load();for(const state of ['pausing','outcome-unknown']){const f=fixture();const api=async(action,body)=>['prepare','status'].includes(action)?{state,phase:'take',transition:'tx',controlEpoch:1}:f.api(action,body);
 const v=await createNativeViewer({Viewer:f.Viewer,pauseTimeout:20,pollInterval:5}).connect({element:f.element,sessionId:'sid',ticket:'t',signal:f.ctl.signal,api,onStatus(){}});
 try{await assert.rejects(v.changeControl('human'),/ambiguous/);assert.equal(f.trace.includes('take'),false);assert.equal(f.element.inert,true);assert.equal(v.recoveryReady,true);}finally{v.disconnect();}}
});
test('native abort discards late redemption without constructing or retaining resources',async()=>{
 const {createNativeViewer}=await load();const f=fixture();let finish;const promise=new Promise(r=>{finish=r;});const api=async(action,body)=>action==='redeem'?promise:f.api(action,body);
 const connect=createNativeViewer({Viewer:f.Viewer}).connect({element:f.element,sessionId:'sid',ticket:'t',signal:f.ctl.signal,api,onStatus(){}});f.ctl.abort();finish(await f.api('redeem',{}));await assert.rejects(connect,/unavailable/);await new Promise(r=>setTimeout(r,1));assert.equal(f.trace.includes('construct'),false);assert.equal(f.trace.includes('close'),true);
});
test('native credential validation rejects wrong session expired bearer and unpinned SDK',async()=>{
 const {createNativeViewer}=await load();for(const invalid of [{sessionId:'other'},{viewerUrl:'https://evil.invalid'},{expiresAt:'2000-01-01'},{ariToken:''}]){
 const f=fixture();const api=async(action,body)=>action==='redeem'?{...await f.api(action,body),...invalid}:f.api(action,body);
 await assert.rejects(createNativeViewer({Viewer:f.Viewer}).connect({element:f.element,sessionId:'sid',ticket:'t',signal:f.ctl.signal,api,onStatus(){}}),/unavailable/);assert.equal(f.trace.includes('construct'),false);
 }});

test('native take and return await SDK acknowledgements after durable preparation',async()=>{
 const {createNativeViewer}=await load();const f=fixture();const v=await createNativeViewer({Viewer:f.Viewer,ackTimeout:100}).connect({element:f.element,sessionId:'sid',ticket:'t',signal:f.ctl.signal,api:f.api,onStatus(){}});
 try {
 const take=v.changeControl('human');await new Promise(r=>setTimeout(r,10));assert.deepEqual(f.trace.slice(-2),['prepare','take']);assert.equal(f.element.style.pointerEvents,'none');f.ack('controlling');await take;assert.equal(f.trace.at(-1),'ack');assert.equal(f.element.style.pointerEvents,'auto');
 const release=v.changeControl('agent');await new Promise(r=>setTimeout(r,10));assert.deepEqual(f.trace.slice(-2),['prepare','release']);f.ack('view-only');await release;assert.equal(f.element.style.pointerEvents,'none');
 } finally {v.disconnect();}
});
