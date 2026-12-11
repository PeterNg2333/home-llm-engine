const remote = !!window.homellmRemote;
const host = window.chrome?.webview ?? window.homellmRemote ?? window.homellmMock;
const $ = (s, r = document) => r.querySelector(s);
const $$ = (s, r = document) => [...r.querySelectorAll(s)];
const send = (cmd, data = {}) => host?.postMessage({ cmd, ...data });
const icon = (name, cls = '') => `<svg class="i ${cls}"><use href="#i-${name}"/></svg>`;
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);
const fmt = n => n == null ? '–' : n >= 1e6 ? (n / 1e6).toFixed(1) + 'M' : n >= 1e4 ? Math.round(n / 1e3) + 'K' : n >= 1e3 ? (n / 1e3).toFixed(1) + 'K' : String(Math.round(n));
const ctxK = n => n == null ? '–' : Math.round(n / 1024) + 'K';
const num = n => n == null ? '–' : Math.round(n).toLocaleString('en-US');
const ago = s => s < 60 ? `${s}s` : s < 3600 ? `${Math.floor(s / 60)}m` : s < 86400 ? `${Math.floor(s / 3600)}h` : `${Math.floor(s / 86400)}d`;
const pct = (a, b) => b > 0 ? Math.round(a / b * 100) : null;
const store = { get: k => { try { return localStorage.getItem(k); } catch { return null; } }, set: (k, v) => { try { localStorage.setItem(k, v); } catch { } } };

let S = null;
let page = remote ? 'dashboard' : 'model';
let range = 60;
let period = 'today';
let selected = null;
const memory = { ram: [], vram: [] };
const keys = {};
const changed = (name, value) => { const k = JSON.stringify(value); if (keys[name] === k) return false; keys[name] = k; return true; };

const tip = $('#tip');
document.addEventListener('mouseover', e => {
  const el = e.target.closest('[data-tip]');
  if (!el || !el.dataset.tip) { tip.classList.remove('show'); return; }
  tip.textContent = el.dataset.tip;
  tip.classList.add('show');
  const r = el.getBoundingClientRect(), tw = tip.offsetWidth, th = tip.offsetHeight;
  let x = r.left + r.width / 2 - tw / 2, y = r.top - th - 8;
  if (el.dataset.tipSide === 'right') { x = r.right + 10; y = r.top + r.height / 2 - th / 2; }
  else if (y < 4) y = r.bottom + 8;
  tip.style.left = Math.max(6, Math.min(innerWidth - tw - 6, x)) + 'px';
  tip.style.top = y + 'px';
});
document.addEventListener('mouseleave', () => tip.classList.remove('show'));

function toast(text, error) {
  const t = $('#toast');
  t.className = 'toast show' + (error ? ' error' : '');
  t.innerHTML = icon(error ? 'alert' : 'check') + `<span>${esc(text)}</span>`;
  clearTimeout(toast.timer);
  toast.timer = setTimeout(() => t.className = 'toast' + (error ? ' error' : ''), error ? 4000 : 1600);
}

const titles = { model: 'Model', dashboard: 'Dashboard', resources: 'Resources', connection: 'Connection', settings: 'Settings' };
function go(name) {
  if (remote && !['model', 'dashboard', 'resources'].includes(name)) return;
  page = name;
  $$('#nav button').forEach(b => {
    b.classList.toggle('active', b.dataset.page === name);
    if (b.dataset.page === name) b.setAttribute('aria-current', 'page');
    else b.removeAttribute('aria-current');
  });
  $$('.page').forEach(p => p.classList.toggle('active', p.id === 'page-' + name));
  $('#title').textContent = titles[name];
  $('#modelSeg').hidden = remote || name !== 'model';
  $('#rangeSeg').hidden = name !== 'dashboard';
  render();
}
$$('#nav button').forEach(b => b.onclick = () => go(b.dataset.page));
$$('#modelSeg button').forEach(b => b.onclick = () => {
  $$('#modelSeg button').forEach(x => x.classList.toggle('active', x === b));
  $('#sub-manage').hidden = b.dataset.sub !== 'manage';
  $('#sub-chat').hidden = b.dataset.sub !== 'chat';
  if (b.dataset.sub === 'chat') $('#chatInput').focus();
});
$$('#rangeSeg button').forEach(b => b.onclick = () => {
  range = +b.dataset.range;
  $$('#rangeSeg button').forEach(x => {
    x.classList.toggle('active', x === b);
    x.setAttribute('aria-pressed', String(x === b));
  });
  render();
});
$$('#usageSeg button').forEach(b => b.onclick = () => {
  period = b.dataset.period;
  $$('#usageSeg button').forEach(x => {
    x.classList.toggle('active', x === b);
    x.setAttribute('aria-pressed', String(x === b));
  });
  render();
});

const media = matchMedia('(prefers-color-scheme: dark)');
function applyTheme(choice) {
  store.set('theme', choice);
  const dark = choice === 'dark' || (choice === 'system' && media.matches);
  document.documentElement.dataset.theme = dark ? 'dark' : 'light';
  $$('#themeSeg button').forEach(b => b.classList.toggle('active', b.dataset.t === choice));
  $('#themeBtn use').setAttribute('href', dark ? '#i-sun' : '#i-moon');
  send('theme', { dark, caption: getComputedStyle(document.documentElement).getPropertyValue('--bg').trim() });
  render();
}
$$('#themeSeg button').forEach(b => b.onclick = () => applyTheme(b.dataset.t));
$('#themeBtn').onclick = () => applyTheme(document.documentElement.dataset.theme === 'dark' ? 'light' : 'dark');
media.onchange = () => store.get('theme') === 'system' && applyTheme('system');

function stateClass(state) {
  return state === 'Ready' ? 'good' : state === 'Failed' ? 'bad' : state === 'Stopped' ? '' : 'warn';
}

function render() {
  if (!S) return;
  const e = S.engine;
  $('#stateDot').className = 'dot ' + stateClass(e.state);
  $('#stateText').textContent = e.profile ?? (S.scheduler.autoLoad ? 'Auto · idle' : 'No model');
  $('#statePill').dataset.tip = e.state + (e.error ? ` · ${e.error}` : '') + (e.restarts ? ` · ${e.restarts} restart(s)` : '');
  $('#liveOut').textContent = fmt(S.traffic.out.at(-1));
  if (page === 'model') renderModel();
  if (page === 'dashboard') renderDashboard();
  if (page === 'resources') renderResources();
  if (page === 'connection') renderConnection();
  if (page === 'settings') renderSettings();
}

function profileChips(p) {
  return `<span class="chip" data-tip="Context window">${icon('layers')}${ctxK(p.context)}</span>`
    + (p.vision ? `<span class="chip" data-tip="Vision">${icon('eye')}</span>` : '')
    + (p.kvCache ? `<span class="chip" data-tip="Disk KV cache">${icon('db')}</span>` : '');
}

function renderModel() {
  const e = S.engine;
  const scheduler = S.scheduler;
  $$('#engineMode button').forEach(b => {
    const active = (b.dataset.auto === 'true') === scheduler.autoLoad;
    b.classList.toggle('active', active);
    b.setAttribute('aria-pressed', String(active));
    b.disabled = remote || scheduler.changingMode;
  });
  $('#schedulerHint').textContent = scheduler.changingMode ? 'Waiting for the current response before changing mode…'
    : scheduler.autoLoad ? 'Requests load the model named by your agent. Models switch between complete responses.'
    : 'Requests use the loaded model. Enable Auto to switch models from API requests.';
  if (remote) $('#schedulerHint').textContent = S.remote.off
    ? 'Model is Off. Turn it On at the model PC to resume.'
    : 'Model On and selection are local only. Off finishes active work and disables Auto. Restart restores the same model and mode.';
  $('#schedulerActive').textContent = scheduler.activeProfile
    ? `${e.state === 'Ready' && e.profile === scheduler.activeProfile ? 'Serving' : 'Loading'} ${scheduler.activeProfile}`
    : scheduler.nextProfile ? `Next: ${scheduler.nextProfile}` : 'Idle';
  if (changed('schedule', scheduler.queue.map(q => [q.profile, q.requests, Math.floor(q.oldestWaitSeconds)]))) {
    $('#schedulerRows').innerHTML = scheduler.queue.length ? scheduler.queue.map(q => `<div class="item">
      ${icon('queue', 'muted')}<div class="item-main"><div class="item-title">${esc(q.profile)}</div></div>
      <span class="chip">${num(q.requests)} waiting</span><span class="muted">${ago(Math.floor(q.oldestWaitSeconds))}</span></div>`).join('')
      : '<div class="item muted">No requests waiting</div>';
  }
  const running = e.state !== 'Stopped' && e.state !== 'Failed';
  selected ??= e.profile ?? S.settings.defaultProfile ?? S.profiles[0]?.reference;
  const sel = S.profiles.find(p => p.reference === selected);
  const loaded = S.profiles.find(p => p.reference === e.profile);
  $('#heroName').textContent = running ? e.profile : scheduler.autoLoad ? 'Auto · waiting for requests' : 'No model loaded';
  if (changed('hero', [e.state, e.profile])) {
    $('#heroChips').innerHTML = `<span class="badge ${stateClass(e.state)}"><span class="dot ${stateClass(e.state)}"></span>${e.state}</span>`
      + (running && loaded ? profileChips(loaded) : '');
  }
  $('#heroError').hidden = !e.error;
  $('#heroError span').textContent = e.error ?? '';
  $('#loadBtn').disabled = (!scheduler.autoLoad && running) || !sel?.downloaded || !!S.download.profile || scheduler.changingMode;
  $('#unloadBtn').disabled = (!scheduler.autoLoad && e.state === 'Stopped') || scheduler.changingMode;
  if (remote) {
    $('#unloadBtn').innerHTML = icon('stop') + 'Turn model Off';
    $('#unloadBtn').disabled = !host.connected || host.busy || scheduler.changingMode || S.remote.off;
    $('#remoteRestart').disabled = !host.connected || host.busy || !S.remote.canRestart;
  }
  $('#mRam').textContent = e.ramGib?.toFixed(2) ?? '–';
  $('#mCtx').textContent = fmt(e.contextUsed);
  $('#mCtxMax').textContent = e.context ? '/ ' + ctxK(e.context) : '';
  $('#mTps').textContent = S.requests[0]?.tps?.toFixed(1) ?? '–';
  $('#mQueue').textContent = e.queued;
  $('#mQueueMax').textContent = '/ ' + (e.maxQueue + 1);

  if (changed('profiles', [S.profiles, selected, e.state, e.profile, S.download])) {
    $('#profiles').innerHTML = S.profiles.map(p => {
      const isLoaded = p.reference === e.profile && e.state !== 'Stopped';
      const dl = S.download.profile === p.reference;
      const right = isLoaded
        ? `<span class="badge ${stateClass(e.state)}"><span class="dot ${stateClass(e.state)}"></span>${e.state}</span>`
        : dl ? `<button class="icon danger" data-cancel data-tip="Pause download">${icon('x')}</button>`
        : !p.downloaded ? (remote ? '<span class="muted">Not downloaded</span>' : `<button class="icon" data-download="${esc(p.reference)}" data-tip="Download">${icon('download')}</button>`)
        : `<span class="icon muted" data-tip="Downloaded">${icon('check')}</span>`;
      return `<div class="item ${remote ? '' : `selectable ${p.reference === selected ? 'sel' : ''}`}" ${remote ? '' : `data-ref="${esc(p.reference)}"`}>
        ${remote ? '' : '<span class="radio"></span>'}
        <div class="item-main">
          <div class="item-title" data-tip="${esc(p.description)}">${esc(p.reference)}</div>
          ${dl ? `<div class="progress"><span></span></div><div class="muted mono">${esc(S.download.text)}</div>` : `<div class="chips">${profileChips(p)}</div>`}
        </div>${right}</div>`;
    }).join('');
  } else if (S.download.profile) {
    const t = $('#profiles .item-main .mono');
    if (t) t.textContent = S.download.text ?? '';
  }
  if (changed('chatProfiles', S.profiles)) {
    $('#chatProfile').innerHTML = S.profiles.map(p => `<option value="${esc(p.reference)}" ${p.downloaded ? '' : 'disabled'}>${esc(p.reference)}</option>`).join('');
  }
  chat.profile ??= S.settings.defaultProfile ?? selected;
  $('#chatProfile').value = chat.profile;
  $('#chatProfile').disabled = chat.messages.length > 0 || !!chat.busy;
  $('#chatModel').textContent = scheduler.autoLoad ? 'Send a message to load the selected model' : e.state === 'Ready' ? e.profile : 'Load a model to chat';
  $('#chatRoute').textContent = chat.busy ? 'Queued or generating…' : 'Fixed for this conversation';
}

$$('#engineMode button').forEach(b => b.onclick = () => send('autoMode', { enabled: b.dataset.auto === 'true' }));
$('#chatProfile').onchange = () => { chat.profile = $('#chatProfile').value; };

$('#profiles').onclick = ev => {
  const dl = ev.target.closest('[data-download]');
  if (dl) { send('download', { profile: dl.dataset.download }); return; }
  if (ev.target.closest('[data-cancel]')) { send('cancelDownload'); return; }
  const item = ev.target.closest('[data-ref]');
  if (item) { selected = item.dataset.ref; renderModel(); }
};
$('#profiles').ondblclick = ev => {
  const item = ev.target.closest('[data-ref]');
  if (item && !$('#loadBtn').disabled) send('load', { profile: item.dataset.ref });
};
$('#loadBtn').onclick = () => send('load', { profile: selected });
$('#unloadBtn').onclick = () => send('unload');
$('#remoteRestart').onclick = () => send('remoteRestart');

const hover = new Map();
function nice(v) {
  const p = Math.pow(10, Math.floor(Math.log10(v)));
  return [1, 2, 2.5, 5, 10].map(m => m * p).find(m => m >= v * 1.1) ?? 10 * p;
}
function chart(el, data, color, opts) {
  const w = el.clientWidth, h = el.clientHeight, n = data.length;
  if (!w || n < 2) return;
  const padL = 34, padB = 18, padT = 6;
  const top = opts.max ?? nice(Math.max(...data, opts.floor ?? 1));
  const x = i => padL + i / (n - 1) * (w - padL - 2);
  const y = v => padT + (1 - Math.min(v, top) / top) * (h - padT - padB);
  const id = 'g-' + el.id;
  let s = `<svg viewBox="0 0 ${w} ${h}"><defs><linearGradient id="${id}" x1="0" y1="0" x2="0" y2="1"><stop offset="0" style="stop-color:${color};stop-opacity:.3"/><stop offset="1" style="stop-color:${color};stop-opacity:0"/></linearGradient></defs>`;
  for (const t of [0, top / 2, top]) {
    s += `<line x1="${padL}" x2="${w}" y1="${y(t)}" y2="${y(t)}" style="stroke:var(--grid)"/><text class="axis" x="${padL - 8}" y="${y(t) + 3.5}" text-anchor="end">${opts.tick(t)}</text>`;
  }
  const span = opts.seconds(n);
  s += `<text class="axis" x="${padL}" y="${h - 3}">-${span}</text><text class="axis" x="${w - 2}" y="${h - 3}" text-anchor="end">now</text>`;
  const pts = data.map((v, i) => `${x(i).toFixed(1)},${y(v).toFixed(1)}`).join(' ');
  s += `<polygon points="${x(0)},${y(0)} ${pts} ${x(n - 1)},${y(0)}" fill="url(#${id})"/>`;
  s += `<polyline points="${pts}" fill="none" style="stroke:${color}" stroke-width="2" stroke-linejoin="round" stroke-linecap="round"/>`;
  s += `<g class="hv" visibility="hidden"><line y1="${padT}" y2="${h - padB}" style="stroke:var(--line-2)"/><circle r="4" style="fill:${color};stroke:var(--surface)" stroke-width="2"/></g>`;
  s += `<rect x="${padL}" y="0" width="${w - padL}" height="${h}" fill="transparent"/></svg><div class="chart-tip"></div>`;
  el.innerHTML = s;
  const g = $('.hv', el), box = $('.chart-tip', el), rect = $('rect', el);
  const show = px => {
    const i = Math.max(0, Math.min(n - 1, Math.round((px - padL) / (w - padL - 2) * (n - 1))));
    g.setAttribute('visibility', 'visible');
    $('line', g).setAttribute('x1', x(i)); $('line', g).setAttribute('x2', x(i));
    $('circle', g).setAttribute('cx', x(i)); $('circle', g).setAttribute('cy', y(data[i]));
    box.innerHTML = `<span>${ago(n - i)} ago</span>${opts.value(data[i])}`;
    box.style.display = 'block';
    box.style.left = (x(i) + 12 + box.offsetWidth > w ? x(i) - 12 - box.offsetWidth : x(i) + 12) + 'px';
  };
  rect.onmousemove = ev => { const px = ev.clientX - el.getBoundingClientRect().left; hover.set(el.id, px); show(px); };
  rect.onmouseleave = () => { hover.delete(el.id); g.setAttribute('visibility', 'hidden'); box.style.display = 'none'; };
  if (hover.has(el.id)) show(hover.get(el.id));
}
const cssVar = n => getComputedStyle(document.documentElement).getPropertyValue(n).trim();
const sum = a => a.reduce((x, y) => x + y, 0);
const quantile = (a, q) => { if (!a.length) return null; const s = [...a].sort((x, y) => x - y); return s[Math.min(s.length - 1, Math.floor(s.length * q))]; };

function renderDashboard() {
  const usage = S.usage[period];
  $('#uCost').textContent = hkd(usage.cost);
  $('#uSaved').textContent = hkd(usage.savings);
  $('#uReq').textContent = num(usage.requests);
  $('#uIn').textContent = fmt(usage.prompt);
  $('#uIn').title = num(usage.prompt);
  $('#uOut').textContent = fmt(usage.completion);
  $('#uOut').title = num(usage.completion);
  $('#uHit').textContent = pct(usage.cached, usage.prompt) ?? '–';
  $('#uCacheDetail').textContent = `${num(usage.cached)} of ${num(usage.prompt)} input tokens reused`;
  $('#usageEmpty').hidden = usage.requests !== 0;
  $('#usageEmpty').textContent = { today: 'No requests today.', week: 'No requests this week.', month: 'No requests this month.' }[period];
  const inData = S.traffic.in.slice(-range), outData = S.traffic.out.slice(-range);
  $('#kIn').textContent = fmt(S.traffic.in.at(-1));
  $('#kOut').textContent = (S.traffic.out.at(-1) ?? 0).toFixed(1);
  const now = Date.now();
  $('#kReq').textContent = S.requests.filter(r => now - r.at < 60000).length;
  $('#kReqTile').dataset.tip = `Requests in the last minute · ${num(S.today.requests)} today`;
  const ttft = S.requests.map(r => r.ttftMs).filter(v => v != null);
  const p50 = quantile(ttft, .5), p95 = quantile(ttft, .95);
  $('#kTtft').textContent = p50 == null ? '–' : (p50 / 1000).toFixed(2);
  $('#kTtftTile').dataset.tip = p50 == null ? 'Time to first token' : `Time to first token · p50 ${(p50 / 1000).toFixed(2)} s · p95 ${(p95 / 1000).toFixed(2)} s · last ${ttft.length} requests`;
  const hit = pct(S.today.cached, S.today.prompt);
  $('#kHit').textContent = hit ?? '–';
  $('#kHitTile').dataset.tip = `Prompt tokens served from the KV cache today · ${fmt(S.today.cached)} of ${fmt(S.today.prompt)}`;
  $('#inSum').textContent = fmt(sum(inData)) + ' tok';
  $('#outSum').textContent = fmt(sum(outData)) + ' tok';
  const opts = { tick: fmt, value: v => `${num(v)} tok/s`, seconds: n => ago(n) };
  chart($('#inChart'), inData, cssVar('--in'), { ...opts, floor: 100 });
  chart($('#outChart'), outData, cssVar('--out'), { ...opts, floor: 10 });

  if (changed('requests', S.requests.map(r => r.at))) {
    const fresh = keys.topAt !== undefined && S.requests[0]?.at !== keys.topAt;
    keys.topAt = S.requests[0]?.at;
    $('#reqRows').innerHTML = S.requests.length ? S.requests.slice(0, 12).map((r, i) => {
      const ok = r.status >= 200 && r.status < 300;
      const tipText = `HTTP ${r.status}` + (r.cache ? ` · cache: ${r.cache}` : '') + (r.waitMs ? ` · waited ${(r.waitMs / 1000).toFixed(2)} s` : '') + (r.totalMs ? ` · total ${(r.totalMs / 1000).toFixed(2)} s` : '') + (r.error ? ` · ${r.error}` : '');
      return `<tr class="${fresh && i === 0 ? 'new' : ''}">
        <td><span class="dot ${ok ? 'good' : 'bad'}" data-tip="${esc(tipText)}"></span></td>
        <td class="muted">${new Date(r.at).toLocaleTimeString('en-GB')}</td>
        <td>${r.endpoint === 'chat' ? icon('chat', 'muted') : icon('zap', 'muted')} ${esc(r.endpoint)}</td>
        <td class="mono muted">${esc(r.session ?? '—')}</td>
        <td class="num">${num(r.prompt)}</td><td class="num muted">${num(r.cached)}</td><td class="num">${num(r.completion)}</td>
        <td class="num">${r.ttftMs == null ? '–' : (r.ttftMs / 1000).toFixed(2)}</td><td class="num">${r.tps?.toFixed(1) ?? '–'}</td></tr>`;
    }).join('') : `<tr class="empty-row"><td colspan="9">No recent requests. Send a message to see traffic here.</td></tr>`;
  }
}

function ring(id, value) {
  $('#' + id).style.strokeDashoffset = 201 * (1 - Math.max(0, Math.min(1, (value ?? 0) / 100)));
  $('#' + id + 'Text').textContent = value == null ? '–' : Math.round(value) + '%';
}
function meter(bar, label, used, total) {
  $(label).textContent = total ? `${used.toFixed(1)} / ${total.toFixed(1)} GiB` : '–';
  const b = $(bar);
  b.style.width = total ? used / total * 100 + '%' : '0';
  b.className = total && used / total > .92 ? 'warn' : '';
}

function renderResources() {
  const sys = S.system, gpu = sys.gpu;
  meter('#ramBar', '#ramText', sys.ramUsedGib, sys.ramTotalGib);
  meter('#vramBar', '#vramText', gpu?.usedGib ?? 0, gpu?.totalGib ?? 0);
  const memOpts = total => ({ max: total, tick: t => t.toFixed(0), value: v => v.toFixed(1) + ' GiB', seconds: n => ago(n * (remote ? 2 : 1)) });
  chart($('#ramChart'), memory.ram, cssVar('--accent'), memOpts(sys.ramTotalGib));
  if (gpu) chart($('#vramChart'), memory.vram, cssVar('--accent'), memOpts(gpu.totalGib));
  ring('gpuRing', gpu?.utilization);
  $('#gpuCard').dataset.tip = gpu ? gpu.name ?? 'GPU' : 'nvidia-smi not found';
  $('#gpuTemp').textContent = gpu?.temperatureC != null ? gpu.temperatureC + '°' : '–';
  $('#gpuPower').textContent = gpu?.powerW != null ? Math.round(gpu.powerW) + ' W' : '–';
  const e = S.engine;
  ring('ctxRing', e.context && e.contextUsed != null ? e.contextUsed / e.context * 100 : null);
  $('#ctxText').textContent = e.context ? `${fmt(e.contextUsed ?? 0)} / ${ctxK(e.context)}` : '–';
  const hit = pct(S.today.cached, S.today.prompt);
  ring('hitRing', hit);
  $('#hitText').textContent = `${fmt(S.today.cached)} / ${fmt(S.today.prompt)}`;

  const kv = S.kv;
  $('#kvText').textContent = `${kv.sessions ?? kv.entries.length} · ${kv.usedGib.toFixed(2)} / ${kv.maxGib} GiB`;
  $('#kvBar').style.width = Math.max(kv.usedGib > 0 ? 1 : 0, kv.usedGib / kv.maxGib * 100) + '%';
  if (changed('kv', kv.entries.map(x => [x.id, x.mib, Math.floor(x.ageSeconds / 60), x.inSlot]))) {
    $('#kvRows').innerHTML = kv.entries.length ? kv.entries.map(x => `<div class="item">
      ${icon(x.inSlot ? 'zap' : 'db', x.inSlot ? 'c-in' : 'muted')}
      <div class="item-main"><div class="item-title" data-tip="${esc(x.id)}">${esc(x.model)}</div></div>
      ${x.inSlot ? '<span class="badge good" data-tip="Also loaded in the model\'s memory">in slot</span>' : ''}
      <span class="chip" data-tip="Size on disk">${icon('db')}${x.mib >= 1024 ? (x.mib / 1024).toFixed(2) + ' GiB' : Math.round(x.mib) + ' MiB'}</span>
      <span class="chip" data-tip="Last used">${icon('clock')}${ago(x.ageSeconds)}</span>
      <button class="icon danger" data-drop="${esc(x.id)}" data-tip="Delete">${icon('trash')}</button></div>`).join('')
      : `<div class="item muted">${icon('db')}<span>${remote ? 'Session details are available on the model PC.' : 'Empty'}</span></div>`;
  }
  const t = S.today;
  $('#tIn').textContent = fmt(t.prompt);
  $('#tOut').textContent = fmt(t.completion);
  $('#tReq').textContent = num(t.requests);
  $('#tSaved').textContent = hkd(t.savings);
  $('#tSavedTile').dataset.tip = `Estimated KV cache savings today · cloud equivalent ${hkd(t.cost)} · 1 USD = 7.80 HKD`;
}
$('#kvRows').onclick = ev => { const b = ev.target.closest('[data-drop]'); if (b) send('kvDrop', { id: b.dataset.drop }); };
$('#kvClear').onclick = () => confirm('Delete all KV cache files?') && send('kvClear');

let keyShown = false;
function renderConnection() {
  const ts = S.tailscale;
  const badge = !ts.installed ? ['bad', 'Not installed'] : !ts.connected ? ['warn', 'Offline'] : ts.serving ? ['good', 'Serving'] : ['', 'Stopped'];
  $('#tsBadge').className = 'badge ' + badge[0];
  $('#tsBadge').innerHTML = `<span class="dot"></span>${badge[1]}`;
  $('#tsBadge').dataset.tip = ts.error ?? '';
  $('#tsUrl').textContent = ts.url ?? '—';
  $('#tsToggle').innerHTML = ts.serving ? icon('stop') + 'Stop' : icon('play') + 'Serve';
  $('#tsToggle').disabled = !ts.installed || !ts.connected;
  $('#tsIp').textContent = [ts.dnsName, ts.ip].filter(Boolean).join(' · ');
  $('#apiUrl').textContent = S.gateway;
  $('#monitorUrl').textContent = S.monitor;
  const model = (S.engine.profile ?? S.settings.defaultProfile ?? '').split('/')[0];
  $('#curl').textContent = `curl ${S.gateway}/chat/completions \\\n  -H "Authorization: Bearer $HOMELLM_KEY" \\\n  -H "Content-Type: application/json" \\\n  -d '{"model":"${model}","messages":[{"role":"user","content":"hi"}]}'`;
}
$('#tsToggle').onclick = () => send('tailscale');
$$('[data-copy]').forEach(b => b.onclick = () => send('copy', { what: b.dataset.copy }));
$('#copyCurl').onclick = () => send('copy', { what: 'text', text: $('#curl').textContent });
$('#revealKey').onclick = () => {
  keyShown = !keyShown;
  if (keyShown) send('revealKey');
  else $('#apiKey').textContent = '••••••••••••••••••••••••';
};

function renderSettings() {
  const st = S.settings;
  $$('[data-setting]').forEach(b => b.classList.toggle('on', !!st[b.dataset.setting]));
  if (changed('defaultProfiles', S.profiles.map(p => p.reference))) {
    $('#defaultProfile').innerHTML = S.profiles.map(p => `<option>${esc(p.reference)}</option>`).join('');
  }
  if (document.activeElement !== $('#defaultProfile')) $('#defaultProfile').value = st.defaultProfile;
  if (document.activeElement !== $('#kvMax')) $('#kvMax').value = st.kvMaxGib;
  $('#kvMaxText').textContent = $('#kvMax').value + ' GiB';
  if (document.activeElement !== $('#maxQueue')) $('#maxQueue').value = st.maxQueue;
  $('#restartBanner').hidden = !st.restartNeeded;
}
const setting = (key, value) => { S.settings[key] = value; send('setting', { key, value }); renderSettings(); };
$$('[data-setting]').forEach(b => b.onclick = () => setting(b.dataset.setting, !b.classList.contains('on')));
$('#defaultProfile').onchange = e => setting('defaultProfile', e.target.value);
$('#kvMax').oninput = e => $('#kvMaxText').textContent = e.target.value + ' GiB';
$('#kvMax').onchange = e => setting('kvMaxGib', +e.target.value);
$('#maxQueue').onchange = e => setting('maxQueue', Math.max(1, Math.min(64, Math.round(+e.target.value || 1))));
$$('[data-action]').forEach(b => b.onclick = () => {
  const action = b.dataset.action;
  if (action === 'quit' && !confirm('Quit HomeLlm and unload the model?')) return;
  send(action);
});

const chat = { session: newSession(), profile: null, messages: [], images: [], think: false, busy: null };
function newSession() { return 'ui-' + Math.random().toString(16).slice(2, 10); }
function addBubble(cls, html) {
  $('#chatEmpty').hidden = true;
  const el = document.createElement('div');
  el.className = 'msg ' + cls;
  el.innerHTML = html;
  $('#chatLog').append(el);
  $('#chatLog').scrollTop = 1e9;
  return el;
}
function renderAttach() {
  $('#attachRow').hidden = !chat.images.length;
  $('#attachRow').innerHTML = chat.images.map((src, i) => `<div class="thumb"><img src="${src}"><button data-unattach="${i}">${icon('x')}</button></div>`).join('');
}
$('#attachRow').onclick = e => { const b = e.target.closest('[data-unattach]'); if (b) { chat.images.splice(+b.dataset.unattach, 1); renderAttach(); } };
$('#imageInput').onchange = e => {
  for (const file of e.target.files) {
    const reader = new FileReader();
    reader.onload = () => { chat.images.push(reader.result); renderAttach(); };
    reader.readAsDataURL(file);
  }
  e.target.value = '';
};
$('#thinkBtn').onclick = () => { chat.think = !chat.think; $('#thinkBtn').classList.toggle('on', chat.think); };
$('#newChat').onclick = () => {
  if (chat.busy) send('chatStop', { id: chat.busy.id });
  Object.assign(chat, { session: newSession(), messages: [], images: [], busy: null });
  $$('#chatLog .msg').forEach(m => m.remove());
  $('#chatEmpty').hidden = false;
  renderAttach();
  setBusy(false);
  if (S) renderModel();
};
function setBusy(busy) {
  $('#sendBtn use').setAttribute('href', busy ? '#i-stop' : '#i-send');
  $('#sendBtn').dataset.tip = busy ? 'Stop' : 'Send';
  $('#chatProfile').disabled = chat.messages.length > 0 || busy;
  $('#chatRoute').textContent = busy ? 'Queued or generating…' : 'Fixed for this conversation';
}
const input = $('#chatInput');
input.oninput = () => { input.style.height = 'auto'; input.style.height = Math.min(160, input.scrollHeight) + 'px'; };
input.onkeydown = e => { if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); sendChat(); } };
$('#sendBtn').onclick = () => chat.busy ? send('chatStop', { id: chat.busy.id }) : sendChat();

function sendChat() {
  const text = input.value.trim();
  if (!text && !chat.images.length) return;
  if (!S || (!S.scheduler.autoLoad && S.engine.state !== 'Ready')) { toast('Load a model or enable Auto first', true); return; }
  const profile = $('#chatProfile').value;
  if (!profile || !S.profiles.find(p => p.reference === profile)?.downloaded) { toast('Download the selected model first', true); return; }
  if (!S.scheduler.autoLoad && profile !== S.engine.profile) { toast('Load the selected model or enable Auto first', true); return; }
  chat.profile = profile;
  const content = chat.images.length
    ? [...(text ? [{ type: 'text', text }] : []), ...chat.images.map(url => ({ type: 'image_url', image_url: { url } }))]
    : text;
  addBubble('me', `<div class="bubble">${chat.images.map(src => `<img src="${src}">`).join('')}${esc(text)}</div>`);
  chat.messages.push({ role: 'user', content });
  chat.images = [];
  renderAttach();
  input.value = '';
  input.oninput();
  const id = Math.random().toString(16).slice(2);
  const el = addBubble('ai', `<details class="think" hidden><summary>${icon('brain')}Thinking</summary><div></div></details><div class="bubble typing"></div><div class="meta"></div>`);
  chat.busy = { id, el, text: '', reasoning: '' };
  setBusy(true);
  const body = { model: chat.profile, messages: chat.messages, session_id: chat.session };
  if (chat.think) body.reasoning_effort = 'high';
  send('chat', { id, body });
}

function onChat(m) {
  const b = chat.busy;
  if (!b || b.id !== m.id) return;
  if (m.type === 'chatDelta') {
    if (m.reasoning) { b.reasoning += m.reasoning; $('.think', b.el).hidden = false; $('.think div', b.el).textContent = b.reasoning; }
    if (m.text) { b.text += m.text; $('.bubble', b.el).textContent = b.text; }
    $('#chatLog').scrollTop = 1e9;
    return;
  }
  $('.bubble', b.el).classList.remove('typing');
  chat.busy = null;
  setBusy(false);
  if (m.type === 'chatError') {
    b.el.classList.add('err');
    $('.bubble', b.el).textContent = m.error;
    chat.messages.pop();
    return;
  }
  if (!b.text && !b.reasoning) $('.bubble', b.el).textContent = m.stopped ? '…' : '';
  chat.messages.push({ role: 'assistant', content: b.text });
  const u = m.usage ?? {}, t = m.timings ?? {};
  const cached = u.prompt_tokens_details?.cached_tokens ?? t.cache_n;
  const chips = m.stopped ? [`<span class="chip">${icon('stop')}stopped</span>`] : [
    u.prompt_tokens != null && `<span class="chip" data-tip="Prompt tokens${cached ? ` · ${num(cached)} cached` : ''}">${icon('in')}${num(u.prompt_tokens)}</span>`,
    u.completion_tokens != null && `<span class="chip" data-tip="Generated tokens">${icon('out')}${num(u.completion_tokens)}</span>`,
    t.prompt_ms != null && `<span class="chip" data-tip="Prompt processing time">${icon('clock')}${(t.prompt_ms / 1000).toFixed(2)}s</span>`,
    t.predicted_per_second != null && `<span class="chip" data-tip="Generation speed">${icon('zap')}${t.predicted_per_second.toFixed(1)} tok/s</span>`,
  ].filter(Boolean);
  $('.meta', b.el).innerHTML = chips.join('');
}

host?.addEventListener('message', ev => {
  const m = ev.data;
  if (m.type === 'status') {
    S = m;
    memory.ram.push(m.system.ramUsedGib);
    memory.vram.push(m.system.gpu?.usedGib ?? 0);
    for (const k in memory) if (memory[k].length > 300) memory[k].shift();
    render();
  } else if (m.type === 'remoteConnection') render();
  else if (m.type === 'toast') toast(m.text, m.error);
  else if (m.type === 'apiKey') $('#apiKey').textContent = m.value;
  else if (m.type.startsWith('chat')) onChat(m);
});
window.addEventListener('resize', render);
applyTheme(store.get('theme') ?? 'light');
if (remote) go('dashboard');
send('ready');
