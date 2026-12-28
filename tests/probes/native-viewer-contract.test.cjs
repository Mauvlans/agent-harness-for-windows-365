// Offline CLI test. The downloaded vendor bundle is never connected to a PC.
const test = require('node:test');
const assert = require('node:assert/strict');
const { spawnSync } = require('node:child_process');
const path = require('node:path');
const probe = path.join(__dirname, 'check_native_viewer_contract.cjs');
const fixture = `(function(global) {
  global.ScreenShareViewer = class {
    constructor(options) {
      if (!options.computerUrl) throw Error('fixture: computerUrl required');
      this.frame = options.container;
    }
    connect(token) { this.frame.contentWindow.postMessage({type:'connect',bearerToken:token}); return Promise.resolve(); }
    takeControl() { this.frame.contentWindow.postMessage({type:'take-control'}); }
    releaseControl() { this.frame.contentWindow.postMessage({type:'release-control'}); }
    stop() {}
  };
})(window);`;

test('legacy fixture characterizes unsupported sessionLink and epoch-free fire-and-forget control', async () => {
  const { inspectBundle } = require(probe);
  const receipt = await inspectBundle(fixture);
  assert.equal(receipt.sessionLinkConstructor, false);
  assert.equal(receipt.legacyConstructor, true);
  assert.equal(receipt.connectForwardsBearer, true);
  assert.equal(receipt.controlsReturnPromise, false);
  assert.equal(receipt.controlMessagesHaveEpoch, false);
  assert.equal(receipt.takeAfterReleasePostsAgain, true);
  assert.equal(receipt.nativeReady, false);
  assert.equal(receipt.reason, 'session_link_contract_missing');
  assert.doesNotMatch(JSON.stringify(receipt), /fixture-ari-bearer|fixture.invalid/);
});

test('sessionLink support alone cannot claim live or session-scoped authorization', async () => {
  const { inspectBundle } = require(probe);
  const receipt = await inspectBundle(fixture.replace("if (!options.computerUrl) throw Error('fixture: computerUrl required');", ""));
  assert.equal(receipt.sessionLinkConstructor, true);
  assert.equal(receipt.nativeReady, false);
  assert.equal(receipt.reason, 'session_scoped_authorization_unverified');
});

test('unreviewed SDK bytes are not executed and their content is never printed', () => {
  const fs = require('node:fs');
  const os = require('node:os');
  const directory = fs.mkdtempSync(path.join(process.env.TMPDIR || os.tmpdir(), 'native-contract-'));
  try {
    const file = path.join(directory, 'sdk.js');
    fs.writeFileSync(file, 'throw Error("fixture-ari-bearer-not-real");');
    const result = spawnSync(process.execPath, [probe, file], { encoding: 'utf8' });
    assert.equal(result.status, 2);
    assert.equal(JSON.parse(result.stdout).reason, 'sdk_pin_mismatch');
    assert.doesNotMatch(result.stdout + result.stderr, /fixture-ari-bearer/);
    assert.equal(result.stderr, '');
  } finally { fs.rmSync(directory, { recursive: true }); }
});

test('missing SDK evidence refuses release without inventing a contract', () => {
  const result = spawnSync(process.execPath, [probe, '/does-not-exist/native-sdk.js'], { encoding: 'utf8' });
  assert.equal(result.status, 2);
  const receipt = JSON.parse(result.stdout);
  assert.equal(receipt.nativeReady, false);
  assert.equal(receipt.reason, 'sdk_evidence_unavailable');
  assert.equal(result.stderr, '');
});
