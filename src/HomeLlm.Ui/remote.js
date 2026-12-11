(() => {
  if (window.chrome?.webview || window.homellmMock || !/^\/monitor(?:\/|$)/.test(location.pathname)) return;
  document.documentElement.classList.add('remote');
  const events = new EventTarget();
  const element = id => document.getElementById(id);
  let key = '', generation = 0, timer, connected = false, busy = false;
  const emit = data => events.dispatchEvent(new MessageEvent('message', { data }));
  const totals = u => ({ requests: u.requests, prompt: u.promptTokens, cached: u.cachedTokens, completion: u.completionTokens, cost: u.totalCost, savings: u.cacheSavings });

  const snapshot = raw => {
    return {
      type: 'status', scheduler: raw.scheduler,
      engine: { ...raw.engine, state: raw.engine.state[0].toUpperCase() + raw.engine.state.slice(1), error: null },
      profiles: raw.profiles, system: raw.system,
      settings: { defaultProfile: raw.engine.profile ?? raw.profiles[0]?.reference },
      download: { profile: null, text: null },
      kv: { ...raw.engine.kvCache, enabled: raw.kvEnabled, entries: [] },
      traffic: { in: raw.traffic.input, out: raw.traffic.output },
      requests: raw.requests.map(r => ({ at: Date.parse(r.at), endpoint: r.endpoint, status: r.status,
        stream: r.stream, prompt: r.promptTokens, cached: r.cachedTokens, completion: r.completionTokens,
        waitMs: r.waitMs, totalMs: r.totalMs, ttftMs: r.ttftMs, tps: r.genTps })),
      today: totals(raw.usage.today),
      usage: Object.fromEntries(['today', 'week', 'month'].map(period => [period, totals(raw.usage[period])])),
      remote: { off: raw.remoteOff, canRestart: raw.canRestart },
    };
  };

  const request = async (path, method = 'GET') => {
    const response = await fetch('/monitor/' + path, {
      method, headers: { Authorization: 'Bearer ' + key }, cache: 'no-store', signal: AbortSignal.timeout(120000),
    });
    const body = await response.json().catch(() => null);
    if (!response.ok) {
      const error = new Error(body?.error?.message ?? `Request failed (${response.status})`);
      error.status = response.status;
      throw error;
    }
    return body;
  };

  const connection = (value, message) => {
    connected = value;
    element('remoteStatus').textContent = message;
    emit({ type: 'remoteConnection' });
  };

  const disconnect = (message = 'Copy the monitor key from Connection on the model PC.') => {
    generation++;
    clearTimeout(timer);
    key = ''; busy = false;
    element('remoteKey').value = '';
    element('remoteLoginMessage').textContent = message;
    element('remoteLogin').hidden = false;
    document.querySelector('.app').inert = true;
    connection(false, 'Disconnected');
    element('remoteKey').focus();
  };

  const poll = async () => {
    const current = generation;
    try {
      const raw = await request('status');
      if (current !== generation) return;
      connection(true, busy ? 'Finishing active work…' : 'Connected · remote monitor');
      emit(snapshot(raw));
    } catch (error) {
      if (current !== generation) return;
      if (error.status === 401) { disconnect('Monitor key was rejected. Copy the monitor key from the model PC.'); return; }
      connection(false, 'Reconnecting · displayed data may be out of date');
    }
    if (current === generation && key) timer = setTimeout(poll, 2000);
  };

  const action = async name => {
    if (!connected || busy) return;
    const prompt = name === 'off'
      ? 'Turn the model Off? Active work will finish first. You must turn it On at the model PC.'
      : 'Restart HomeLlm and its model? Active work will finish first. The same model and mode will be restored.';
    if (!confirm(prompt)) return;
    const current = generation;
    busy = true;
    connection(true, 'Finishing active work…');
    try {
      await request(name, 'POST');
      if (current === generation) emit({ type: 'toast', text: name === 'off' ? 'Model turned Off. Turn On locally to resume.' : 'Restart requested. Reconnecting…' });
    } catch (error) {
      if (current === generation) emit({ type: 'toast', error: true,
        text: error.status ? error.message : 'Connection interrupted. Check status before retrying the action.' });
    } finally {
      if (current === generation) { busy = false; emit({ type: 'remoteConnection' }); }
    }
  };

  window.homellmRemote = {
    get connected() { return connected; },
    get busy() { return busy; },
    addEventListener: events.addEventListener.bind(events),
    postMessage(message) {
      if (message.cmd === 'theme') return;
      if (message.cmd === 'ready') {
        document.querySelector('.brand small').textContent = 'Remote monitor';
        element('remoteDisconnect').onclick = () => disconnect();
        element('remoteLoginForm').addEventListener('submit', event => {
          event.preventDefault();
          const value = element('remoteKey').value.trim();
          if (!value) return;
          generation++; clearTimeout(timer);
          key = value; element('remoteKey').value = '';
          element('remoteLogin').hidden = true;
          document.querySelector('.app').inert = false;
          connection(false, 'Connecting…');
          poll();
        });
        disconnect();
      } else if (message.cmd === 'unload') action('off');
      else if (message.cmd === 'remoteRestart') action('restart');
      else emit({ type: 'toast', error: true, text: 'This action is available on the model PC only.' });
    },
  };
})();
