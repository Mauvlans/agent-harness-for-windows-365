// Read-only, offline contract probe. Never authenticate, fetch, or connect a PC.
// VM execution observes a downloaded wrapper against fake DOM/postMessage only.
const fs = require('node:fs');
const crypto = require('node:crypto');
const vm = require('node:vm');
const PIN = 'e1d91e02bf3fb476946b95fb5b10e567a78ff81778cfa9f28edb96b8cacc3118';
const TOKEN = 'fixture-ari-bearer-not-real';
const COMPUTER = 'https://fixture.invalid/computers/saved?api-version=fixture';

async function inspectBundle(source) {
  const messages = [];
  const listeners = new Map();
  class Element {
    constructor() {
      this.style = {};
      this.contentWindow = { postMessage(message) { messages.push(structuredClone(message)); } };
      this.parentNode = null;
    }
    setAttribute() {}
    focus() {}
    appendChild(child) { child.parentNode = this; }
    removeChild(child) { child.parentNode = null; }
  }
  const window = {
    crypto: { randomUUID: () => '00000000-0000-4000-8000-000000000000' },
    location: { origin: 'https://fixture.invalid' },
    addEventListener(name, callback) { listeners.set(name, callback); },
    removeEventListener(name) { listeners.delete(name); },
  };
  const context = vm.createContext({ window, HTMLElement: Element, URL,
    document: { createElement() { return new Element(); } },
    setTimeout() { return 1; }, clearTimeout() {}, Uint8Array });
  vm.runInContext(source, context, { timeout: 1000 });
  const Viewer = window.ScreenShareViewer;
  if (typeof Viewer !== 'function') throw Error('sdk_contract_invalid');
  let sessionLinkConstructor = false;
  try {
    const sessionViewer = new Viewer({ container: new Element(), sessionLink: COMPUTER, mode: 'interactive' });
    sessionLinkConstructor = true;
    sessionViewer.stop();
  } catch { /* Fixed boolean evidence only; never expose vendor exceptions. */ }
  const container = new Element();
  const viewer = new Viewer({ container, computerUrl: COMPUTER,
    viewerUrl: 'https://fixture.invalid/sdk/1.0.0', mode: 'interactive' });
  const connect = viewer.connect(TOKEN);
  // Actual wrapper's readiness handshake. Fixture has no listener and resolves immediately.
  listeners.get('message')?.({ origin: 'https://fixture.invalid', data: {
    source: 'screenshare-viewer', instanceId: '00000000-0000-4000-8000-000000000000', version: 1, type: 'iframe-ready' },
  });
  await Promise.race([connect, new Promise((_, reject) => setTimeout(() => reject(Error('sdk_probe_timeout')), 100))]);
  const take = viewer.takeControl();
  const release = viewer.releaseControl();
  const afterRelease = messages.length;
  viewer.takeControl(); // Logical Return does not invalidate this wrapper instance.
  const controls = messages.filter(message => ['take-control', 'release-control'].includes(message.type));
  const receipt = {
    sessionLinkConstructor,
    legacyConstructor: true,
    connectForwardsBearer: messages.some(message => message.type === 'connect' && message.bearerToken === TOKEN),
    controlsReturnPromise: !!take?.then && !!release?.then,
    controlMessagesHaveEpoch: controls.length > 0 && controls.every(message => Number.isSafeInteger(message.controlEpoch)),
    takeAfterReleasePostsAgain: messages.slice(afterRelease).some(message => message.type === 'take-control'),
    nativeReady: false,
    reason: sessionLinkConstructor ? 'session_scoped_authorization_unverified' : 'session_link_contract_missing',
  };
  viewer.stop();
  return receipt;
}
async function main(file) {
  let bytes;
  try { bytes = fs.readFileSync(file); } catch {
    console.log(JSON.stringify({ nativeReady: false, reason: 'sdk_evidence_unavailable' }));
    return 2;
  }
  const sha256 = crypto.createHash('sha256').update(bytes).digest('hex');
  if (sha256 !== PIN) {
    console.log(JSON.stringify({ nativeReady: false, reason: 'sdk_pin_mismatch', sha256 }));
    return 2;
  }
  try {
    console.log(JSON.stringify({ sha256, ...await inspectBundle(bytes.toString('utf8')) }));
  } catch {
    console.log(JSON.stringify({ nativeReady: false, reason: 'sdk_contract_probe_failed', sha256 }));
  }
  return 2; // Characterization is NEVER live acceptance or authorization proof.
}
module.exports = { inspectBundle };
if (require.main === module) main(process.argv[2]).then(code => { process.exitCode = code; });
