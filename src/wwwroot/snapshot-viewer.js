// Same-origin PNG observation. No vendor SDK, iframe, credentials, URL tickets or input controls.
export async function connect({element, sessionId, signal, capture, onStatus}) {
  const lifetime = new AbortController();
  let stopped = false, timer, objectUrl = null, frame = 0, transientFailures = 0;
  const disconnect = () => {
    if(stopped) return;
    stopped = true; clearTimeout(timer); lifetime.abort(); signal.removeEventListener('abort', disconnect);
    if(objectUrl) URL.revokeObjectURL(objectUrl);
    objectUrl = null; element.replaceChildren();
  };
  if(signal.aborted) throw new DOMException('Aborted','AbortError');
  signal.addEventListener('abort',disconnect,{once:true});
  async function update() {
    const requestSignal = AbortSignal.any([signal,lifetime.signal,AbortSignal.timeout(10000)]);
    const result = await capture(requestSignal);
    if(stopped || requestSignal.aborted) throw new Error('Frame unavailable.');
    const observed = Date.parse(result.observedAt);
    if(!Number.isFinite(observed) || Date.now()-observed>15000 || observed-Date.now()>5000 ||
       !(result.blob instanceof Blob) || result.blob.type!=='image/png' || result.blob.size>3*1024*1024)
      throw new Error('Frame unavailable.');
    const url = URL.createObjectURL(result.blob), image = new Image();
    try {
      image.src = url;
      await image.decode();
      if(stopped || requestSignal.aborted || Date.now()-observed>15000) throw new Error('Frame unavailable.');
      image.alt = `Cloud PC snapshot captured ${new Date(observed).toISOString()}. View only.`;
      image.dataset.observedAt = String(observed);
      image.dataset.frameNumber = String(++frame);
      image.className = 'snapshot-image';
      element.replaceChildren(image);
      if(objectUrl) URL.revokeObjectURL(objectUrl);
      objectUrl = url;
      onStatus({state:'connected',frameObserved:true,sessionId});
    } catch { URL.revokeObjectURL(url); throw new Error('Frame unavailable.'); }
  }
  async function poll() {
    try { await update(); transientFailures = 0; if(!stopped) timer = setTimeout(poll,3000); }
    catch (error) {
      if(stopped) return;
      // Retry only read-only frame reads, never desktop actions. Auth/stale-session
      // failures still tear down immediately; stop reporting old pixels as live.
      if([429,502,503].includes(error?.status) && ++transientFailures <= 5) {
        if(objectUrl) URL.revokeObjectURL(objectUrl);
        objectUrl = null; element.replaceChildren();
        onStatus({state:'connecting',frameObserved:false,sessionId});
        timer = setTimeout(poll,3000);
      } else { disconnect(); onStatus({state:'disconnected',frameObserved:false}); }
    }
  }
  try { await update(); if(!stopped) timer = setTimeout(poll,3000); return {disconnect}; }
  catch { disconnect(); throw new Error('Frame unavailable.'); }
}
