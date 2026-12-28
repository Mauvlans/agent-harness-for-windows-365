// Deliberately no SDK import or network side effects. See docs/same-page-viewer-seam.md.
export const viewerContract = Object.freeze({
  viewerUrl: "https://packages.global.cloudinferenceplatform.azure.com/screenshare-sdk/1.0.0",
  bundle: "screenshare-embed.js",
  mode: "viewOnly",
});
export const availability = Object.freeze({
  ready: false,
  reason: "The pinned viewer SDK requires an iframe and has no verified frame observation. Same-page viewing remains disabled.",
});
export async function connect() {
  throw new Error(availability.reason);
}

// Dependency-injected lifecycle only. No production caller supplies these dependencies:
// the pinned SDK itself cannot satisfy the no-iframe/frame-proof release gate.
// redeem must be an owner/session-bound same-origin POST bridge, never a URL ticket.
// observeFrames must be independently verified media evidence, NOT statusChanged.
export function createViewerAdapter({ Viewer, redeem, observeFrames }) {
  return {
    async connect({ element, ticket, sessionId, signal, onStatus }) {
      if (signal.aborted) throw new DOMException('Viewer connection aborted.', 'AbortError');
      let session, viewer, unobserve, expiryTimer, stopped = false, connected = false, frameObserved = false;
      let interrupt;
      const interrupted = new Promise((_, reject) => { interrupt = reject; });
      const disconnect = () => {
        if (stopped) return;
        stopped = true;
        clearTimeout(expiryTimer);
        signal.removeEventListener('abort', abort);
        // Cleanup is best effort, but every local resource must be attempted.
        try { unobserve?.(); } catch { /* Do not expose SDK errors or tokens. */ }
        try { viewer?.off('statusChanged', status); viewer?.off('error', sdkError); } catch { /* Local teardown only. */ }
        try { viewer?.stop(); } catch { /* Not EndSession or agent resume. */ }
        viewer = null;
        session = null;
        ticket = null;
        element.replaceChildren();
      };
      const abort = () => {
        disconnect();
        // Never propagate signal.reason, which may contain sensitive input.
        interrupt(new DOMException('Viewer connection aborted.', 'AbortError'));
      };
      const terminal = state => {
        if (stopped) return;
        disconnect();
        interrupt(new Error('Viewer connection failed.'));
        onStatus({ state, frameObserved: false });
      };
      const report = () => {
        if (!stopped) onStatus({ state: connected ? 'connected' : 'connecting', frameObserved: connected && frameObserved });
      };
      const status = state => {
        if (stopped) return;
        if (state === 'disconnected') return terminal('disconnected');
        if (state === 'controlling') return terminal('error');
        connected = ['connected', 'view-only'].includes(state);
        if (!connected) frameObserved = false;
        report();
      };
      const sdkError = code => terminal(code === 'TOKEN_EXPIRED' ? 'expired' : 'error');
      signal.addEventListener('abort', abort, { once: true });
      try {
        session = await Promise.race([redeem({ ticket, sessionId, signal }), interrupted]);
        ticket = null;
        signal.throwIfAborted();
        let computer;
        try { computer = new URL(session?.computerUrl); } catch { /* Reject below without exposing input. */ }
        if (!session || session.sessionId !== sessionId || session.mode !== 'viewonly' ||
            session.viewerUrl !== viewerContract.viewerUrl || typeof session.ariToken !== 'string' || !session.ariToken ||
            !(Date.parse(session.expiresAt) > Date.now()) || computer?.protocol !== 'https:' ||
            computer.username || computer.password || !computer.searchParams.get('api-version')?.trim()) {
          throw new Error('Viewer credentials could not be verified.');
        }
        viewer = new Viewer({
          container: element, computerUrl: session.computerUrl,
          viewerUrl: viewerContract.viewerUrl, mode: viewerContract.mode,
        });
        viewer.on('statusChanged', status);
        viewer.on('error', sdkError);
        unobserve = observeFrames({ element, viewer, signal, onFrame() { frameObserved = true; report(); } });
        expiryTimer = setTimeout(() => terminal('expired'), Math.min(2147483647, Date.parse(session.expiresAt) - Date.now()));
        await Promise.race([viewer.connect(session.ariToken), interrupted]);
        return { disconnect };
      } catch (error) {
        disconnect();
        if (signal.aborted) throw new DOMException('Viewer connection aborted.', 'AbortError');
        if (error?.message === 'Viewer credentials could not be verified.') throw new Error(error.message);
        throw new Error('Viewer connection failed.');
      } finally {
        session = null;
        ticket = null;
      }
    },
  };
}
