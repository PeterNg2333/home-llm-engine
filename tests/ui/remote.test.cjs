const { test } = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { resolve } = require('node:path');
const { runInNewContext } = require('node:vm');
const source = readFileSync(resolve(__dirname, '../../src/HomeLlm.Ui/remote.js'), 'utf8');

const fixture = () => {
  const totals = { requests: 1, promptTokens: 100, cachedTokens: 50, completionTokens: 20, totalCost: .001, cacheSavings: .0005 };
  return { engine: { state: 'ready', profile: 'test/loaded', kvCache: { sessions: 2, usedGib: 1, maxGib: 8 } },
    profiles: [{ reference: 'test/loaded' }], scheduler: { autoLoad: true }, system: { ramUsedGib: 12 },
    traffic: { input: [1, 2], output: [3, 4] }, kvEnabled: true, remoteOff: false, canRestart: true,
    usage: { today: totals, week: totals, month: totals },
    requests: [{ at: '2026-12-11T00:00:00Z', endpoint: 'chat', promptTokens: 100, completionTokens: 20, genTps: 40 }] };
};

const harness = () => {
  const nodes = new Map();
  const element = id => {
    if (!nodes.has(id)) nodes.set(id, Object.assign(new EventTarget(), { value: '', hidden: false, focus() {} }));
    return nodes.get(id);
  };
  const requests = [];
  const context = { window: {}, location: { pathname: '/monitor/' }, EventTarget, MessageEvent, AbortSignal,
    document: { documentElement: { classList: { add() {} } }, getElementById: element, querySelector: element },
    setTimeout() { return 1; }, clearTimeout() {}, confirm: () => true,
    fetch: async (url, options) => { requests.push({ url, ...options }); return { ok: true, json: async () => fixture() }; } };
  runInNewContext(source, context);
  const host = context.window.homellmRemote;
  host.postMessage({ cmd: 'ready' });
  const next = type => {
    return new Promise(resolve => {
      const receive = event => { if (event.data.type === type) resolve(event.data); };
      host.addEventListener('message', receive);
    });
  };
  const connect = async () => {
    const status = next('status');
    element('remoteKey').value = 'synthetic-key';
    element('remoteLoginForm').dispatchEvent(new Event('submit', { cancelable: true }));
    return status;
  };
  return { host, element, requests, connect, next };
};

test('remote adapter maps public metrics to the desktop renderer without storing the key', async () => {
  const h = harness();
  const status = await h.connect();
  assert.equal(status.engine.state, 'Ready');
  assert.equal(status.usage.today.cost, .001);
  assert.equal(status.kv.sessions, 2);
  assert.equal(status.requests[0].tps, 40);
  assert.equal(status.requests[0].session, undefined);
  assert.equal(h.element('remoteKey').value, '');
  assert.equal(h.requests[0].headers.Authorization, 'Bearer synthetic-key');
});

test('desktop commands cannot pass through the remote adapter', async () => {
  const h = harness();
  await h.connect();
  for (const cmd of ['load', 'autoMode', 'download', 'chat', 'kvClear', 'kvDrop', 'tailscale', 'setting', 'revealKey', 'quit', 'restart'])
    h.host.postMessage({ cmd });
  assert.equal(h.requests.length, 1);
});

test('remote actions map only to Off and guarded Restart endpoints', async () => {
  const h = harness();
  await h.connect();
  for (const [cmd, path] of [['unload', 'off'], ['remoteRestart', 'restart']]) {
    const done = h.next('toast');
    h.host.postMessage({ cmd });
    await done;
    assert.equal(h.requests.at(-1).url, '/monitor/' + path);
    assert.equal(h.requests.at(-1).method, 'POST');
  }
});

test('disconnect disables further remote control requests', async () => {
  const h = harness();
  await h.connect();
  h.element('remoteDisconnect').onclick();
  h.host.postMessage({ cmd: 'unload' });
  assert.equal(h.host.connected, false);
  assert.equal(h.element('remoteLogin').hidden, false);
  assert.equal(h.requests.length, 1);
});

test('the remote adapter stays inactive in WebView2 and desktop preview hosts', () => {
  for (const window of [{ chrome: { webview: {} } }, { homellmMock: {} }]) {
    runInNewContext(source, { window });
    assert.equal(window.homellmRemote, undefined);
  }
});
