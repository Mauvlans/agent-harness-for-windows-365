import {viewerReason, viewerError} from "./viewer-reasons.js";
// Compatibility seam for Microsoft's measured 1.0.0 legacy constructor.
// No sessionLink guessing, refresh/replay, storage or SDK error text crosses this boundary.
export const nativeContract = Object.freeze({
  viewerUrl:'https://packages.global.cloudinferenceplatform.azure.com/screenshare-sdk/1.0.0',
  scriptUrl:'/vendor/screenshare-embed-1.0.0.js',
  sha256:'e1d91e02bf3fb476946b95fb5b10e567a78ff81778cfa9f28edb96b8cacc3118',
  integrity:'sha384-w4tvT8eNoBvzf5ivfumPKjjddYS2pmU88O6A+/CtqPixYPgnZMP5rTiKTKp0X+FC',
});
let sdkLoad;
async function loadSDK() {
  if(!sdkLoad) sdkLoad=new Promise((resolve,reject)=>{
    const script=document.createElement('script');script.src=nativeContract.scriptUrl;
    script.integrity=nativeContract.integrity;script.crossOrigin='anonymous';script.referrerPolicy='no-referrer';
    const timer=setTimeout(()=>{script.remove();reject(viewerError('sdk_load_timeout'));},10000);
    script.onload=()=>{clearTimeout(timer);typeof window.ScreenShareViewer==='function'?resolve(window.ScreenShareViewer):reject(viewerError('sdk_load_failed'));};
    script.onerror=()=>{clearTimeout(timer);script.remove();reject(viewerError('sdk_load_failed'));};
    document.head.append(script);
  }).catch(e=>{sdkLoad=null;throw viewerError(viewerReason(e,'sdk_load_failed'));});
  return sdkLoad;
}
export async function connect(options) {
  const Viewer=await loadSDK();options.signal.throwIfAborted();return createNativeViewer({Viewer}).connect(options);
}
export function createNativeViewer({Viewer,ackTimeout=8000,pauseTimeout=60000,pollInterval=500}) {
  return {async connect({element,ticket,sessionId,signal,onStatus,api}) {
    let sdk=null,credential=null,lease=null,epoch=0,stopped=false,pending=null,expiry,changing=false,uncertain=false,controlled=false;
    const block=()=>{element.inert=true;element.style.pointerEvents='none';};block();
    const policy=e=>{if(!stopped && e.effectiveDirective==='frame-src')failure('csp_blocked');};
    const disconnect=()=>{
      if(stopped)return;stopped=true;block();clearTimeout(expiry);signal.removeEventListener('abort',disconnect);globalThis.document?.removeEventListener('securitypolicyviolation',policy);
      pending?.reject(new Error('Native control unavailable.'));pending=null;
      try{sdk?.off('statusChanged',status);sdk?.off('error',failure);sdk?.stop();}catch{}
      sdk=null;credential=null;ticket=null;element.replaceChildren();
      // Best effort tab lease retirement. A human/uncertain durable block is never cleared by close.
      if(lease) Promise.resolve(api('close',{sessionId,lease,controlEpoch:epoch})).catch(()=>{});
      lease=null;
    };
    const failure=code=>{uncertain=changing||controlled||uncertain;disconnect();const codes={TOKEN_EXPIRED:'sdk_expired',IFRAME_LOAD_FAILED:'sdk_iframe_load_failed',START_FAILED:'sdk_start_failed',JOIN_FAILED:'sdk_join_failed',RECONNECT_FAILED:'sdk_reconnect_failed'};onStatus({state:'error',native:true,uncertain,reason:codes[code]||viewerReason(code,'sdk_error')});};
    const status=state=>{
      if(stopped)return;
      if(state==='controlling'||state==='view-only') {
        if(pending?.state===state)pending.resolve();
        else if(state==='controlling'){if(uncertain||changing){uncertain=true;block();onStatus({state:'control-ambiguous',native:true});}else failure();}
        return;
      }
      if(state==='disconnected')return failure('sdk_disconnected');
      // Cross-origin SDK Connected is NOT independent visible-frame evidence.
      if(state==='connected')onStatus({state:'connected',native:true,frameObserved:false});
      else if(state==='connecting'){block();if(controlled){uncertain=true;return failure();}onStatus({state:'connecting',native:true,frameObserved:false});}
    };
    function waitAck(state,command) {
      return new Promise((resolve,reject)=>{
        const timer=setTimeout(()=>{pending=null;reject(new Error('Native control acknowledgement timed out.'));},ackTimeout);
        pending={state,resolve(){clearTimeout(timer);pending=null;resolve();},reject(error){clearTimeout(timer);pending=null;reject(error);}};
        try{command();}catch{pending.reject(new Error('Native control unavailable.'));}
      });
    }
    signal.addEventListener('abort',disconnect,{once:true});
    globalThis.document?.addEventListener('securitypolicyviolation',policy);
    try {
      if(signal.aborted)throw new Error('Aborted.');
      credential=await api('redeem',{ticket,sessionId});ticket=null;
      if(stopped||signal.aborted){
        if(credential?.lease)Promise.resolve(api('close',{sessionId,lease:credential.lease,controlEpoch:credential.controlEpoch})).catch(()=>{});
        credential=null;throw new Error('Aborted.');
      }
      let computer;try{computer=new URL(credential?.computerUrl);}catch{}
      if(credential?.sessionId!==sessionId||credential?.viewerUrl!==nativeContract.viewerUrl||credential?.mode!=='interactive'||typeof credential?.ariToken!=='string'||!credential.ariToken||!credential.lease||!Number.isSafeInteger(credential.controlEpoch)||!(Date.parse(credential.expiresAt)>Date.now())||computer?.protocol!=='https:'||computer.username||computer.password||!computer.searchParams.get('api-version'))throw viewerError('sdk_credentials_invalid');
      lease=credential.lease;epoch=credential.controlEpoch;uncertain=credential.recovery===true;
      sdk=new Viewer({container:element,computerUrl:credential.computerUrl,viewerUrl:nativeContract.viewerUrl,mode:'interactive'});
      sdk.on('statusChanged',status);sdk.on('error',failure);
      expiry=setTimeout(()=>failure('sdk_expired'),Math.min(2147483647,Date.parse(credential.expiresAt)-Date.now()));
      await sdk.connect(credential.ariToken);credential=null;
      if(stopped||signal.aborted)throw new Error('Aborted.');
      return {kind:'native',disconnect,get controlReady(){return !stopped&&!uncertain&&!changing;},get recoveryReady(){return !stopped&&!changing;},async changeControl(owner){
        if(stopped||changing||!['human','agent'].includes(owner))throw new Error('Native control unavailable. Reconnect viewer or End the session.');
        changing=true;block();
        try {
          let reconciled=null;
          if(uncertain){reconciled=await api('status',{sessionId,lease});if(!Number.isSafeInteger(reconciled.controlEpoch))throw new Error('Native control unavailable.');epoch=reconciled.controlEpoch;}
          // Lost release ACK may already have committed. Confirm SDK view-only again,
          // then read the current server phase instead of replaying the old turn/ACK.
          if(owner==='agent'&&reconciled?.phase==='view-only'&&reconciled.state==='ready'){
            await waitAck('view-only',()=>sdk.releaseControl());
            const current=await api('status',{sessionId,lease});
            if(current.phase!=='view-only'||current.state!=='ready'||current.controlEpoch!==epoch||stopped||signal.aborted)throw new Error('Native control unavailable.');
            controlled=false;uncertain=false;return;
          }
          let prepared=await api('prepare',{sessionId,lease,controlEpoch:epoch,action:owner==='human'?'take':'release'});
          const started=Date.now();
          while(prepared.state==='pausing'){
            if(stopped||signal.aborted||Date.now()-started>=pauseTimeout)throw new Error('Pause confirmation timed out.');
            onStatus({state:'pausing',native:true,elapsedSeconds:Math.floor((Date.now()-started)/1000)});
            await new Promise(resolve=>setTimeout(resolve,pollInterval));
            if(stopped||signal.aborted)throw new Error('Aborted.');
            prepared=await api('status',{sessionId,lease});
          }
          if(stopped||signal.aborted||prepared.state==='outcome-unknown'||!prepared.transition||!Number.isSafeInteger(prepared.controlEpoch))throw new Error('Native control unavailable.');
          epoch=prepared.controlEpoch;
          await waitAck(owner==='human'?'controlling':'view-only',()=>owner==='human'?sdk.takeControl():sdk.releaseControl());
          if(stopped||signal.aborted)throw new Error('Aborted.');
          const ack=await api('ack',{sessionId,lease,controlEpoch:epoch,transition:prepared.transition,state:owner==='human'?'controlling':'view-only'});
          if(stopped||signal.aborted||ack.accepted!==true||!Number.isSafeInteger(ack.controlEpoch))throw new Error('Native control unavailable.');
          epoch=ack.controlEpoch;
          controlled=owner==='human';uncertain=false;
          if(owner==='human'){element.inert=false;element.style.pointerEvents='auto';element.querySelector?.('iframe')?.focus();}
        }catch{uncertain=true;block();throw new Error('Control outcome ambiguous. Agent remains paused; do not type. Retry take control, Hand back (release), or Reconnect viewer. End is the last resort.');}
        finally{changing=false;}
      }};
    }catch(e) {disconnect();throw viewerError(viewerReason(e,'sdk_connect_failed'));}
    finally {credential=null;ticket=null;}
  }};
}
