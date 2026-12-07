// Milestone Overview: plain JS, no build step. Hash routes:
//   #/                     dashboard (environment overview)
//   #/servers?tab&status&q&mgmt
//   #/server/{id}          management or recording server
//   #/cameras?status&mgmt&rec&q&page
//   #/camera/{id}
//   #/changes?type&kind&mgmt&q&page
//   #/alerts?severity
//   #/last24h              last 24 hours (daily report)
//   #/users                users (admin only)
// Not logged in: the server sends the browser to /login.html (or /setup.html when there are no users yet).
//   #/settings

const view = document.getElementById('view');
const esc = v => String(v ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const enc = encodeURIComponent;
const num = n => n == null ? '—' : Number(n).toLocaleString('en-GB');
const pct = n => n == null ? '—' : `${Math.round(n)}%`;
const dt = t => t ? new Date(t).toLocaleString('en-GB', { day: 'numeric', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' }) : '—';
const day = t => new Date(t).toLocaleDateString('en-GB', { weekday: 'long', day: 'numeric', month: 'long' });
function uptime(sec) {
  if (sec == null) return '—';
  const d = Math.floor(sec / 86400), h = Math.floor(sec % 86400 / 3600), m = Math.floor(sec % 3600 / 60);
  return d ? `${d}d ${h}h ${m}m` : `${h}h ${m}m`;
}

/** Thrown on 403. Already shown to the user as a toast. */
class NoAccess extends Error {}

async function api(url, opts) {
  const r = await fetch(url, opts);
  if (r.status === 401) { location.href = '/login.html'; return new Promise(() => {}); } // logged out or session expired
  if (r.status === 403) { toast('No access (requires Admin)'); throw new NoAccess('No access (requires Admin)'); }
  if (r.status === 404) return null;
  if (!r.ok) {
    const text = await r.text();
    let msg = text;
    try { msg = JSON.parse(text).error || text; } catch { /* plain text */ }
    throw new Error(msg || r.statusText);
  }
  return r.status === 204 ? true : r.json();
}
const send = (method, url, body) => api(url, { method, headers: { 'Content-Type': 'application/json' }, body: body && JSON.stringify(body) });

function toast(msg) {
  const el = Object.assign(document.createElement('div'), { className: 'toast', textContent: msg });
  document.body.append(el);
  setTimeout(() => el.remove(), 2600);
}
window.addEventListener('unhandledrejection', e => { if (!(e.reason instanceof NoAccess)) toast(e.reason?.message || 'Something went wrong'); });

// ---------- logged-in user (the server checks the role on every call; this only hides what a Viewer can't use)
let me = { username: '', role: '' };
const isAdmin = () => me.role === 'Admin';
const ROLE = { Admin: 'Admin', Viewer: 'Viewer' };
async function loadMe() {
  me = await api('/api/me');
  document.getElementById('user-info').innerHTML = `<b>${esc(me.username)}</b><span class="role">${esc(ROLE[me.role] || me.role)}</span>
    <div><button class="btn" data-act="logout">Log out</button></div>`;
  document.getElementById('nav-users').hidden = !isAdmin();
}

// ---------- routing
function parse() {
  const [path, query] = location.hash.slice(2).split('?');
  const [page = '', id] = path.split('/');
  return { page, id: id && decodeURIComponent(id), params: new URLSearchParams(query || '') };
}
function link(page, params = {}) {
  const q = new URLSearchParams(Object.entries(params).filter(([, v]) => v != null && v !== ''));
  return `#/${page}${q.toString() ? '?' + q : ''}`;
}
/** Changes one or more filters in the current URL. Resets paging unless the page itself changes. */
function setParams(changes) {
  const { page, id, params } = parse();
  if (!('page' in changes)) params.delete('page');
  for (const [k, v] of Object.entries(changes)) v == null || v === '' ? params.delete(k) : params.set(k, v);
  const q = params.toString();
  location.hash = `#/${page}${id ? '/' + enc(id) : ''}${q ? '?' + q : ''}`;
}

let renderToken = 0;
async function render() {
  const token = ++renderToken;
  const { page, id, params } = parse();
  document.querySelectorAll('nav a').forEach(a => a.classList.toggle('active', a.dataset.nav.split(' ').includes(page)));
  const focused = document.activeElement?.id;
  const caret = document.activeElement?.selectionStart;
  if (!view.innerHTML) view.innerHTML = '<div class="loading">LOADING</div>';
  try {
    const pages = { '': dashboard, servers, server, cameras, camera, changes, alerts, last24h, users, settings };
    const html = await (pages[page] || notFound)(id, params);
    if (token !== renderToken) return;
    view.innerHTML = html;
  } catch (e) {
    if (token !== renderToken) return;
    view.innerHTML = `<div class="panel"><h2>${e instanceof NoAccess ? 'No access' : 'Error'}</h2><p>${esc(e.message)}</p></div>`;
  }
  if (focused) {
    const el = document.getElementById(focused);
    if (el) { el.focus(); if (caret != null && el.setSelectionRange) el.setSelectionRange(caret, caret); }
  }
}
window.addEventListener('hashchange', () => { render(); window.scrollTo(0, 0); });

// ---------- shared pieces
const STATUS = { online: 'Online', warning: 'Warning', offline: 'Offline', unstable: 'Unstable', pending: 'Pending', removed: 'Removed', critical: 'Critical' };
const pill = s => `<span class="pill ${s}">${STATUS[s] || s}</span>`;
const dot = s => `<span class="dot ${s}"></span>`;

/** Ring gauge whose colour moves gradually from cyan (0%) through yellow/orange (50%) to red (100%). Darker tones in light mode. */
function gaugeColor(v) {
  const stops = document.documentElement.dataset.theme === 'light'
    ? [[0, [0, 120, 138]], [50, [168, 98, 0]], [100, [204, 31, 67]]]
    : [[0, [0, 240, 255]], [50, [255, 176, 0]], [100, [255, 51, 88]]];
  const x = Math.max(0, Math.min(100, v));
  const [a, b] = x <= 50 ? [stops[0], stops[1]] : [stops[1], stops[2]];
  const t = (x - a[0]) / (b[0] - a[0]);
  return `rgb(${a[1].map((c, i) => Math.round(c + (b[1][i] - c) * t)).join(',')})`;
}
function gauge(label, value, size = 54) {
  const r = size / 2 - 5, c = 2 * Math.PI * r, na = value == null;
  const col = na ? 'var(--muted)' : gaugeColor(value);
  return `<div class="gauge ${size > 60 ? 'lg' : ''} ${na ? 'na' : ''}" title="${label} ${pct(value)}">
    <div class="ring"><svg width="${size}" height="${size}"><circle class="track" cx="${size / 2}" cy="${size / 2}" r="${r}" fill="none" stroke-width="5"/>
    <circle class="val" cx="${size / 2}" cy="${size / 2}" r="${r}" fill="none" stroke-width="5" stroke="${col}" stroke-dasharray="${c}"
      stroke-dashoffset="${na ? c : c * (1 - value / 100)}" style="filter:drop-shadow(0 0 3px ${col})"/></svg>
    <div class="num" style="color:${col}">${na ? '—' : Math.round(value) + '%'}</div></div><div class="cap">${label}</div></div>`;
}
const gauges = (s, size) => `<div class="gauges">${gauge('CPU', s.cpu, size)}${gauge('RAM', s.ram, size)}${gauge('DISK', s.disk, size)}</div>`;

function seg(key, current, options) {
  return `<div class="seg">${options.map(([v, label, count]) =>
    `<button class="${(current || '') === v ? 'on' : ''}" data-set="${key}" data-value="${v}">${label}${count != null ? `<span>${num(count)}</span>` : ''}</button>`).join('')}</div>`;
}
const search = (id, value, placeholder) => `<input type="search" id="${id}" data-search="q" value="${esc(value)}" placeholder="${placeholder}">`;

function pager(total, page, size) {
  const pages = Math.max(1, Math.ceil(total / size));
  if (pages <= 1) return `<div class="pager">${num(total)} results</div>`;
  return `<div class="pager"><button class="btn" data-set="page" data-value="${page - 1}" ${page <= 1 ? 'disabled' : ''}>‹ Previous</button>
    <span>Page ${page} of ${pages} · ${num(total)} results</span>
    <button class="btn" data-set="page" data-value="${page + 1}" ${page >= pages ? 'disabled' : ''}>Next ›</button></div>`;
}

const KIND = { Camera: 'Camera', RecordingServer: 'Recording server', ManagementServer: 'Management server' };
const TYPE = {
  Added: 'added', Removed: 'removed', WentOffline: 'went offline', BackOnline: 'back online',
  PossibleReplacement: 'possibly replaced', Moved: 'moved', FirmwareChanged: 'got new firmware',
};
const TYPE_FILTER = [['', 'All'], ['Added', 'New'], ['Removed', 'Removed'], ['WentOffline', 'Offline'], ['BackOnline', 'Back'], ['Replaced', 'Replaced'], ['Moved', 'Moved'], ['FirmwareChanged', 'Firmware']];

function unitLink(kind, id) { return kind === 'Camera' ? `#/camera/${enc(id)}` : `#/server/${enc(id)}`; }
function changeTitle(c) { return `${KIND[c.kind]} ${TYPE[c.type]}`; }
function changeDetail(c) {
  if (c.type === 'PossibleReplacement') return `May have replaced a camera that disappeared from the same recording server`;
  if (c.type === 'Moved') return `From ${esc(c.detailName)} to ${esc(c.recordingServerName)}`;
  if (c.type === 'FirmwareChanged') return `Firmware ${esc(c.detail)}`;
  return '';
}
/** "Applies to: CAM-x · REC-y · MGMT-z": the unit and its parents. */
function appliesTo(c) {
  const parts = [`<b>${esc(c.name)}</b>`];
  if (c.kind === 'Camera' && c.recordingServerName) parts.push(esc(c.recordingServerName));
  if (c.kind !== 'ManagementServer' && c.managementServerName) parts.push(esc(c.managementServerName));
  return parts.join(' · ');
}
function alertParent(a) {
  return a.kind === 'RecordingServer' ? `Recording server · ${esc(a.managementServerName)}` : 'Management server';
}

// ---------- comments (stored on the server, with edit history)
let commentCache = [];
async function loadComments() { commentCache = await api('/api/comments') || []; }
function commentList(target) {
  const list = commentCache.filter(c => c.target === target);
  return `<div class="comments" data-target="${esc(target)}">${list.map(c => `
    <div class="comment" data-id="${c.id}">
      <div class="txt">${esc(c.text)}</div>
      <div class="by"><span>${dt(c.createdAt)} · ${esc(c.createdBy)}</span>
        ${c.updatedAt ? `<span>Last edited ${dt(c.updatedAt)} · ${esc(c.updatedBy)}</span><a data-act="hist">Show history (${c.history.length})</a>` : ''}
        <a data-act="edit">Edit</a><a data-act="del">Delete</a></div>
      ${c.history.length ? `<ul class="hist" hidden>${[...c.history].reverse().map(h =>
        `<li>${dt(h.changedAt)} · ${esc(h.changedBy)}<div class="txt">${esc(h.text)}</div></li>`).join('')}</ul>` : ''}
    </div>`).join('')}</div>`;
}
const plusButton = (target, title = 'Add comment') => `<button class="plus" data-act="add" data-target="${esc(target)}" title="${title}">+</button>`;

function commentForm(target, id, text = '') {
  const f = document.createElement('form');
  f.className = 'cform';
  f.innerHTML = `<textarea placeholder="Write a comment…" required>${esc(text)}</textarea>
    <div class="row"><button class="btn primary">${id ? 'Save changes' : 'Save comment'}</button><button type="button" class="btn" data-act="cancel">Cancel</button></div>`;
  f.addEventListener('submit', async e => {
    e.preventDefault();
    const value = f.querySelector('textarea').value.trim();
    if (!value) return;
    if (id) await send('PUT', `/api/comments/${id}`, { text: value });
    else await send('POST', '/api/comments', { target, text: value });
    await loadComments();
    render();
  });
  return f;
}

document.addEventListener('click', async e => {
  const act = e.target.closest('[data-act]');
  if (act) {
    e.preventDefault(); e.stopPropagation();
    const comment = act.closest('.comment');
    switch (act.dataset.act) {
      case 'add': {
        const box = act.closest('.entryhead')?.parentElement.querySelector(`.comments[data-target="${CSS.escape(act.dataset.target)}"]`);
        if (box && !box.querySelector('form')) { const f = commentForm(act.dataset.target); box.append(f); f.querySelector('textarea').focus(); }
        return;
      }
      case 'cancel': act.closest('form').remove(); return;
      case 'hist': comment.querySelector('.hist').hidden ^= true; return;
      case 'edit': {
        const c = commentCache.find(x => x.id === comment.dataset.id);
        if (!comment.querySelector('form')) { const f = commentForm(c.target, c.id, c.text); comment.append(f); f.querySelector('textarea').focus(); }
        return;
      }
      case 'del':
        if (confirm('Delete this comment?')) { await send('DELETE', `/api/comments/${comment.dataset.id}`); await loadComments(); render(); }
        return;
      case 'add-server': openConnect(); return;
      case 'remove-server': {
        const { id, name } = act.dataset;
        if (!confirm(`Remove ${name}?\n\nThe server and all recording servers and cameras under it are hidden from the overview. You can undo this under Servers → Management.`)) return;
        await send('DELETE', `/api/servers/${enc(id)}`);
        toast(`${name} was removed`);
        if (parse().page === 'server') location.hash = link('servers', { tab: 'management' }); else render();
        return;
      }
      case 'restore-server':
        await send('POST', `/api/servers/${enc(act.dataset.id)}/restore`);
        toast('The server is back');
        render();
        return;
      case 'refresh': await poll(); render(); toast('Updated'); return;
      case 'collect': collectNow(); return;
      case 'theme': setTheme(act.dataset.value); return;
      case 'logout': await send('POST', '/api/logout'); location.href = '/login.html'; return;
      case 'del-user':
        if (!confirm(`Delete the user ${act.dataset.name}?`)) return;
        await send('DELETE', `/api/users/${enc(act.dataset.name)}`);
        toast(`${act.dataset.name} was deleted`);
        render();
        return;
    }
  }
  const set = e.target.closest('[data-set]');
  if (set) { e.preventDefault(); setParams({ [set.dataset.set]: set.dataset.value }); return; }
  const row = e.target.closest('[data-href]');
  if (row && !e.target.closest('a, button, form')) location.hash = row.dataset.href;
});

let searchTimer;
document.addEventListener('input', e => {
  if (!e.target.dataset.search) return;
  clearTimeout(searchTimer);
  searchTimer = setTimeout(() => setParams({ [e.target.dataset.search]: e.target.value.trim() }), 250);
});
document.addEventListener('change', e => { if (e.target.dataset.select) setParams({ [e.target.dataset.select]: e.target.value }); });

// ---------- add management server dialog
const dlg = document.getElementById('connect-dialog');
const form = document.getElementById('connect-form');
function syncAuth() {
  const current = form.authType.value === 'windows-current';
  form.username.disabled = form.password.disabled = form.rememberPassword.disabled = current;
}
form.authType.addEventListener('change', syncAuth);
function openConnect() { form.reset(); document.getElementById('connect-error').textContent = ''; syncAuth(); dlg.showModal(); form.address.focus(); }
form.addEventListener('submit', async e => {
  if (e.submitter?.value !== 'connect') return;
  e.preventDefault();
  try {
    await send('POST', '/api/servers', {
      address: form.address.value, authType: form.authType.value, username: form.username.value, password: form.password.value,
      secureCommunication: form.secureCommunication.checked, rememberPassword: form.rememberPassword.checked, autoLogin: form.autoLogin.checked,
    });
    const added = form.address.value;
    form.reset();
    dlg.close();
    toast(`${added} was added`);
    render();
  } catch (err) { document.getElementById('connect-error').textContent = err.message; }
});

// ---------- DASHBOARD
async function dashboard() {
  const d = await api('/api/dashboard');
  setFooter(d);
  const r = d.recording, c = d.cameras;
  const w = (n, t) => t ? (100 * n / t).toFixed(2) + '%' : 0;
  return `
  <div class="head"><div class="grow"><h1>Environment overview</h1>
    <p class="sub">Last collection ${dt(d.takenAt)} · ${d.snapshotCount} collections since ${dt(d.firstTakenAt)}</p></div>
    <a class="btn primary" href="${link('last24h')}">◷ Last 24 hours</a>
    <button class="btn" data-act="refresh">⟳ Refresh</button></div>

  <div class="tiles">
    <a class="tile" href="${link('servers', { tab: 'management' })}"><div class="label">Management servers</div>
      <div class="big">${num(d.management.total)}</div><div class="note">${num(d.management.online)} online · ${num(d.management.warning)} warning · ${num(d.management.offline)} offline</div>
      <div class="ver">${d.management.versions.map(v => 'v' + esc(v)).join(' · ')}</div></a>
    <a class="tile" href="${link('servers', { tab: 'recording' })}"><div class="label">Recording servers</div>
      <div class="big">${num(r.total)}</div><div class="note">${num(r.online)} online · ${num(r.warning)} warning · ${num(r.offline)} offline</div>
      <div class="ver">${r.versions.map(v => 'v' + esc(v)).join(' · ')}</div></a>
    <a class="tile" href="${link('cameras')}"><div class="label">Cameras</div>
      <div class="big">${num(c.total)}</div><div class="note">${num(c.online)} online · ${num(c.unstable)} unstable · ${num(c.offline)} offline</div></a>
    <a class="tile" href="${link('alerts')}"><div class="label">Active alerts</div>
      <div class="big ${d.alertCount ? 'bad' : ''}">${num(d.alertCount)}</div><div class="note">Unresolved · ${num(d.criticalCount)} critical</div></a>
  </div>

  <div class="grid2" style="margin-bottom:16px">
    <div class="panel"><h2>Server health <span class="right">${num(r.total)} recording servers</span></h2>
      <div class="bar"><i class="online" style="width:${w(r.online, r.total)}"></i><i class="warning" style="width:${w(r.warning, r.total)}"></i><i class="offline" style="width:${w(r.offline, r.total)}"></i></div>
      <div class="legend">
        <a class="online" href="${link('servers', { tab: 'recording', status: 'online' })}"><b>${num(r.online)}</b>${dot('online')}Online</a>
        <a class="warning" href="${link('servers', { tab: 'recording', status: 'warning' })}"><b>${num(r.warning)}</b>${dot('warning')}Warning</a>
        <a class="offline" href="${link('servers', { tab: 'recording', status: 'offline' })}"><b>${num(r.offline)}</b>${dot('offline')}Offline</a>
      </div></div>
    <div class="panel"><h2>Camera health <span class="right">${num(c.total)} cameras</span></h2>
      <div class="bar"><i class="online" style="width:${w(c.online, c.total)}"></i><i class="unstable" style="width:${w(c.unstable, c.total)}"></i><i class="offline" style="width:${w(c.offline, c.total)}"></i></div>
      <div class="legend">
        <a class="online" href="${link('cameras', { status: 'online' })}"><b>${num(c.online)}</b>${dot('online')}Online</a>
        <a class="unstable" href="${link('cameras', { status: 'unstable' })}"><b>${num(c.unstable)}</b>${dot('unstable')}Unstable</a>
        <a class="offline" href="${link('cameras', { status: 'offline' })}"><b>${num(c.offline)}</b>${dot('offline')}Offline</a>
      </div></div>
  </div>

  <div class="panel"><h2>Resource usage <span class="right">average for recording servers that are online</span></h2>${gauges(d.resources, 96)}</div>

  <div class="grid2">
    <div class="panel"><h2>Latest alerts <a class="right" href="${link('alerts')}">See all ›</a></h2>${alertFeed(d.alerts)}</div>
    <div class="panel"><h2>Latest changes in the environment <a class="right" href="${link('last24h')}">Last 24 hours ›</a><a class="right" href="${link('changes')}">See all ›</a></h2>
      <ul class="feed">${d.changes.map(ch => `<li><a href="${unitLink(ch.kind, ch.id)}">
        <span class="dot ${ch.type === 'WentOffline' ? 'offline' : ch.type === 'Removed' ? 'removed' : ch.type === 'PossibleReplacement' ? 'warning' : 'online'}" style="margin-top:5px"></span>
        <div class="what"><div class="t">${changeTitle(ch)}</div><div class="meta">${appliesTo(ch)}</div></div>
        <div class="when">${dt(ch.detectedAt)}</div></a></li>`).join('') || '<li class="empty">No changes yet</li>'}</ul></div>
  </div>`;
}

function alertFeed(list) {
  if (!list.length) return '<div class="empty">No active alerts</div>';
  return `<ul class="feed">${list.map(a => `<li><a href="#/server/${enc(a.id)}">
    <span class="dot ${a.severity}" style="margin-top:5px"></span>
    <div class="what"><div class="t">${esc(a.name)} · ${esc(a.message)}</div><div class="meta">${alertParent(a)}</div></div>
    <div class="when">since ${dt(a.since)}</div></a></li>`).join('')}</ul>`;
}

function setFooter(d) {
  if (!d) return;
  status = { ...status, takenAt: d.takenAt, alertCount: d.alertCount };
  paintFooter();
}

// ---------- auto-refresh
// Open screens ask the server (cheaply) whether a new snapshot has arrived, every ScreenRefreshSeconds,
// and redraw only when it has. Nothing here talks to Milestone.
let status = null, pollTimer, pendingRedraw = false;
const ago = t => {
  const min = Math.round((Date.now() - new Date(t)) / 60000);
  return min < 1 ? 'just now' : min < 60 ? `${min} min ago` : min < 48 * 60 ? `${Math.round(min / 60)} h ago` : `${Math.round(min / 1440)} days ago`;
};
/** True while the user is typing, has a dialog open, or is in the middle of a form: don't redraw under them. */
const busy = () => !!(document.querySelector('dialog[open]') || view.querySelector('form') ||
  document.activeElement?.matches('textarea, input:not([type=search]), select'));

function paintFooter() {
  if (!status?.takenAt) return;
  const expectedMin = status.canCollect && status.collectEveryMinutes > 0 ? status.collectEveryMinutes : 20;
  const stale = Date.now() - new Date(status.takenAt) > 3 * expectedMin * 60000;
  document.getElementById('snapshot-info').innerHTML = `Last collection<br>${dt(status.takenAt)}
    <div class="${stale ? 'stale' : 'fresh'}">${ago(status.takenAt)}</div>
    ${status.collecting ? '<div class="fresh">⟳ Collecting…</div>'
      : status.canCollect && isAdmin() ? '<button class="btn small" data-act="collect">⟳ Collect now</button>' : ''}`;
  document.getElementById('alert-badge').textContent = status.alertCount || '';
  document.getElementById('demo-badge').hidden = !status.demo;
}

async function poll() {
  clearTimeout(pollTimer);
  try {
    if (!document.hidden) {
      const s = await api('/api/status');
      const changed = status?.takenAt && s.takenAt !== status.takenAt;
      status = s;
      paintFooter();
      if (changed || pendingRedraw) { if (busy()) pendingRedraw = true; else { pendingRedraw = false; render(); } }
    }
  } catch { /* server restarting: try again next round */ }
  pollTimer = setTimeout(poll, (status?.screenRefreshSeconds || 30) * 1000);
}
document.addEventListener('visibilitychange', () => { if (!document.hidden) poll(); });
setInterval(paintFooter, 30000); // keeps "x min ago" current

async function collectNow() {
  try {
    await send('POST', '/api/collect');
    toast('Collection started. New data shows up as soon as it is ready.');
    for (const sec of [1, 5, 15, 30, 60, 120]) setTimeout(poll, sec * 1000);
    if (parse().page === 'settings') setTimeout(async () => { view.innerHTML = await settings(); }, 1500);
  } catch (e) { if (!(e instanceof NoAccess)) toast(e.message); }
}

// ---------- theme (dark / light / follow the computer), remembered in this browser
function applyTheme() {
  const pref = localStorage.getItem('theme') || 'dark';
  const light = pref === 'light' || (pref === 'system' && matchMedia('(prefers-color-scheme: light)').matches);
  document.documentElement.dataset.theme = light ? 'light' : 'dark';
  const t = document.getElementById('theme-toggle');
  if (t) t.textContent = light ? '☾ Dark mode' : '☀ Light mode';
}
function setTheme(pref) { localStorage.setItem('theme', pref); applyTheme(); render(); }
matchMedia('(prefers-color-scheme: light)').addEventListener('change', applyTheme);
document.getElementById('theme-toggle').addEventListener('click', () => setTheme(document.documentElement.dataset.theme === 'light' ? 'dark' : 'light'));
applyTheme();

// ---------- SETTINGS
const time = t => t ? new Date(t).toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit', second: '2-digit' }) : '—';
function runLine(r) {
  if (!r) return 'No collection has run since the dashboard started.';
  const secs = r.finishedAt ? Math.round((new Date(r.finishedAt) - new Date(r.startedAt)) / 1000) : null;
  return `${dt(r.startedAt)} (${r.trigger === 'schedule' ? 'scheduled' : 'started by ' + esc(r.trigger)}) ·
    ${r.ok ? `<span style="color:var(--cyan)">OK in ${secs} s</span>` : `<span style="color:var(--red)">Failed: ${esc(r.message)}</span>`}`;
}
async function settings() {
  const d = await api('/api/settings');
  const s = d.settings, l = d.limits, c = d.collector, theme = localStorage.getItem('theme') || 'dark';
  const ro = isAdmin() ? '' : 'disabled';
  return `
  <div class="head"><div class="grow"><h1>Settings</h1><p class="sub">How often data is collected and how often the screens update${isAdmin() ? '' : ' (only an Admin can change these)'}</p></div></div>
  <form class="panel settings" id="settings-form">
    <h2>Data collection</h2>
    <label>Collect new data every
      <span class="unit"><input type="number" name="collectEveryMinutes" min="0" max="${l.maxCollectMinutes}" value="${s.collectEveryMinutes}" ${ro}> minutes</span></label>
    <p class="note">The dashboard runs the read-only collector itself on this interval (0 = off), so no Windows scheduled task is needed.
      A run that is still going is never started twice. For large installations, 5 minutes or more is recommended.</p>
    <dl class="info collector">
      <div><dt>Collector</dt><dd>${c.available ? (c.running ? `<span style="color:var(--cyan)">Running since ${time(c.running.startedAt)}</span>` : 'Ready')
        : `<span style="color:var(--amber)">${esc(c.reason)}</span>`}</dd></div>
      <div><dt>Last run</dt><dd>${runLine(c.last)}</dd></div>
      <div><dt>Next run</dt><dd>${c.nextRun ? dt(c.nextRun) : '—'}</dd></div>
      <div><dt>Script</dt><dd class="note">${esc(c.scriptPath)}</dd></div>
      <div><dt>Server list</dt><dd class="note">${esc(c.configPath)}</dd></div>
    </dl>
    ${c.available && isAdmin() ? '<p><button type="button" class="btn" data-act="collect">⟳ Collect now</button></p>' : ''}
    <h2>Screen refresh</h2>
    <label>Check for new data every
      <span class="unit"><input type="number" name="screenRefreshSeconds" min="${l.minScreenSeconds}" max="${l.maxScreenSeconds}" value="${s.screenRefreshSeconds}" ${ro}> seconds</span></label>
    <p class="note">Open screens redraw by themselves when a new collection has arrived. This check is light and does not contact Milestone.</p>
    ${isAdmin() ? '<div class="row"><button class="btn primary">Save settings</button></div>' : ''}
  </form>
  <div class="panel settings"><h2>Appearance</h2>
    ${seg('theme', theme, [['dark', 'Dark (cyberpunk)'], ['light', 'Light'], ['system', 'Follow computer']]).replaceAll('data-set="theme"', 'data-act="theme"')}
    <p class="note" style="margin-top:10px">Saved in this browser.</p>
  </div>`;
}
document.addEventListener('submit', async e => {
  if (e.target.id !== 'settings-form') return;
  e.preventDefault();
  const f = e.target;
  try {
    await send('PUT', '/api/settings', { collectEveryMinutes: +f.collectEveryMinutes.value, screenRefreshSeconds: +f.screenRefreshSeconds.value });
    toast('Settings saved');
    document.activeElement?.blur();
    await poll();
    view.innerHTML = await settings();
  } catch (err) { if (!(err instanceof NoAccess)) toast(err.message); }
});

// ---------- SERVERS
async function servers(_, p) {
  const tab = p.get('tab') === 'management' ? 'management' : 'recording';
  const status = p.get('status') || '', q = p.get('q') || '', mgmt = tab === 'recording' ? p.get('mgmt') || '' : '';
  const qs = new URLSearchParams({ kind: tab, status, q, mgmt });
  const [data, mgmtList, removed] = await Promise.all([
    api(`/api/servers?${qs}`),
    api('/api/servers?kind=management'),
    tab === 'management' ? api('/api/servers/removed') : [],
  ]);
  const mgmtName = mgmt && (mgmtList.items.find(m => m.id === mgmt)?.name || mgmt);
  const k = data.counts;

  return `
  <div class="crumbs"><a href="${link('servers', { tab: 'management' })}">Management servers</a>${mgmt ? ` / ${esc(mgmtName)} / Recording servers` : ''}</div>
  <div class="head"><div class="grow"><h1>Servers</h1></div>
    ${tab === 'management' && isAdmin() ? '<button class="btn primary" data-act="add-server">+ Add server</button>' : ''}
    <a class="btn" href="/api/servers.csv?${qs}">⇩ Export CSV</a>
    <button class="btn" data-act="refresh">⟳ Refresh</button></div>

  <div class="tabs">
    <a class="${tab === 'management' ? 'on' : ''}" href="${link('servers', { tab: 'management' })}">Management (${num(mgmtList.items.length)})</a>
    <a class="${tab === 'recording' ? 'on' : ''}" href="${link('servers', { tab: 'recording' })}">Recording</a>
  </div>
  <div class="toolbar">
    ${seg('status', status, [['', 'All', k.all], ['online', 'Online', k.online], ['warning', 'Warning', k.warning], ['offline', 'Offline', k.offline]])}
    ${search('server-search', q, 'Search name, hostname, IP…')}
    ${tab === 'recording' ? `<select data-select="mgmt"><option value="">All management servers</option>${mgmtList.items.filter(m => !m.pending).map(m =>
      `<option value="${m.id}" ${m.id === mgmt ? 'selected' : ''}>${esc(m.name)}</option>`).join('')}</select>` : ''}
    ${mgmt ? `<span class="filterchip">Under ${esc(mgmtName)} <a href="#" data-set="mgmt" data-value="">✕</a></span>` : ''}
  </div>
  <div class="cards">${data.items.map(s => tab === 'management' ? mgmtCard(s) : recCard(s)).join('') || '<div class="empty">The list is empty</div>'}</div>
  ${removed.length ? `<div class="panel" style="margin-top:20px"><h2>Removed management servers</h2>
    <p class="note">These are hidden from the overview together with everything under them.</p>
    <div class="minis">${removed.map(r => `<span class="mini">${dot('removed')}${esc(r.name)}${isAdmin() ? `<button class="btn" style="margin-left:10px;padding:2px 8px" data-act="restore-server" data-id="${r.id}">Restore</button>` : ''}</span>`).join('')}</div></div>` : ''}`;
}

const removeButton = (id, name) => isAdmin() ? `<button class="btn danger" data-act="remove-server" data-id="${esc(id)}" data-name="${esc(name)}">Remove server</button>` : '';

function mgmtCard(s) {
  if (s.pending) return `<div class="card pending">
    <div class="top">${dot('pending')}<span class="name">${esc(s.address)}</span>${pill('pending')}</div>
    <div class="note">Added. Waiting for the first collection, so there is no data here yet.</div>
    <div class="actions"><span class="note">Login stored encrypted</span>
      ${removeButton(s.id, s.address)}</div></div>`;
  return `<div class="card link" data-href="#/server/${enc(s.id)}">
    <div class="top">${dot(s.health)}<span class="name">${esc(s.name)}</span>${pill(s.health)}</div>
    ${gauges(s)}
    <dl class="kv"><dt>Milestone version</dt><dd>${esc(s.version || '—')}</dd><dt>Server uptime</dt><dd>${uptime(s.uptimeSeconds)}</dd></dl>
    <div class="actions"><a href="${link('servers', { tab: 'recording', mgmt: s.id })}">${num(s.recordingServers)} recording servers ›</a>
      <a href="${link('cameras', { mgmt: s.id })}">${num(s.cameras)} cameras ›</a></div>
    <div class="actions"><span class="note">${esc(s.hostName || '')}</span>
      ${removeButton(s.id, s.name)}</div></div>`;
}

function recCard(s) {
  return `<div class="card link" data-href="#/server/${enc(s.id)}">
    <div class="top">${dot(s.health)}<span class="name">${esc(s.name)}</span>${pill(s.health)}</div>
    <div class="parent">${esc(s.managementServerName)}</div>
    ${gauges(s)}
    <dl class="kv"><dt>Milestone version</dt><dd>${esc(s.version || '—')}</dd><dt>Server uptime</dt><dd>${s.online ? uptime(s.uptimeSeconds) : 'offline'}</dd>
      <dt>Devicepack</dt><dd>${esc(s.devicePack || '—')}</dd><dt>Legacypack</dt><dd>${esc(s.legacyPack || '—')}</dd></dl>
    <div class="actions"><a href="${link('cameras', { rec: s.id })}">${num(s.cameras)} cameras ›</a>
      ${s.camerasOffline ? `<span style="color:var(--red)">${num(s.camerasOffline)} offline</span>` : ''}
      ${s.camerasUnstable ? `<span style="color:var(--amber)">${num(s.camerasUnstable)} unstable</span>` : ''}</div></div>`;
}

// ---------- SERVER DETAIL
async function server(id) {
  const [d] = await Promise.all([api(`/api/servers/${enc(id)}`), loadComments()]);
  if (!d) return `<a class="back" href="${link('servers')}">‹ Back to servers</a><div class="panel"><h2>Server not found</h2>
    <p class="note">The server is not in the latest collection. It may have been removed from Milestone or hidden here.</p></div>`;
  const s = d.server, isMgmt = s.kind === 'management';
  const cams = isMgmt ? null : await api(`/api/cameras?rec=${enc(id)}&pageSize=1000`);

  return `
  <div class="crumbs"><a href="${link('servers', { tab: 'management' })}">Management servers</a> /
    ${isMgmt ? esc(s.name) : `<a href="#/server/${enc(s.managementServerId)}">${esc(s.managementServerName)}</a> / <a href="${link('servers', { tab: 'recording', mgmt: s.managementServerId })}">Recording servers</a> / ${esc(s.name)}`}</div>
  <div class="head"><div class="grow"><h1>${esc(s.name)} <small>${isMgmt ? 'Management server' : 'Recording server'}</small></h1>
    <p class="sub">${pill(s.health)} ${!s.online && s.lastSeenOnline ? `&nbsp;Last seen online ${dt(s.lastSeenOnline)}` : ''}</p></div>
    <button class="btn" data-act="refresh">⟳ Refresh</button>
    ${isMgmt ? removeButton(s.id, s.name) : ''}</div>

  <div class="detailgrid">
    <div class="panel"><h2>Resource usage</h2>${gauges(s, 96)}</div>
    <div class="panel"><h2>Windows</h2><dl class="info">
      <div><dt>Hostname</dt><dd>${esc(s.hostName || '—')}</dd></div><div><dt>IP address</dt><dd>${esc(s.ipAddress || '—')}</dd></div>
      <div><dt>Windows version</dt><dd>${esc(s.windowsVersion || '—')}</dd></div><div><dt>Uptime</dt><dd>${s.online ? uptime(s.uptimeSeconds) : 'offline'}</dd></div></dl></div>
    <div class="panel"><h2>Milestone</h2><dl class="info">
      <div><dt>Milestone version</dt><dd>${esc(s.version || '—')}</dd></div>
      ${isMgmt ? `<div><dt>Recording servers</dt><dd>${num(s.recordingServers)}</dd></div>` :
        `<div><dt>Device pack</dt><dd>${esc(s.devicePack || '—')}</dd></div><div><dt>Legacy pack</dt><dd>${esc(s.legacyPack || '—')}</dd></div>`}
      <div><dt>Cameras</dt><dd>${num(s.cameras)} <span class="note">(${num(s.camerasOffline)} offline)</span></dd></div>
      <div><dt>Last updated</dt><dd>${dt(d.takenAt)}</dd></div>
      ${isMgmt ? '' : `<div><dt>Management server</dt><dd><a href="#/server/${enc(s.managementServerId)}" style="color:var(--cyan)">${esc(s.managementServerName)}</a></dd></div>`}
    </dl></div>
  </div>

  <div class="grid2" style="margin-bottom:16px">
    <div class="panel"><h2>Alerts for this server</h2>${alertFeed([...d.alerts])}</div>
    <div class="panel"><h2>Change history</h2>${changeEntries(d.changes, { compact: true })}</div>
  </div>

  ${isMgmt ? `<div class="panel"><h2>Recording servers <a class="right" href="${link('servers', { tab: 'recording', mgmt: s.id })}">Show as cards ›</a></h2>
    <div class="minis">${d.recordingServers.map(r => `<a class="mini" href="#/server/${enc(r.id)}" title="CPU ${pct(r.cpu)} · RAM ${pct(r.ram)} · Disk ${pct(r.disk)}">${dot(r.health)}${esc(r.name)}<small>${num(r.cameras)} cam</small></a>`).join('')}</div></div>`
  : `<div class="panel"><h2>Cameras <a class="right" href="${link('cameras', { rec: s.id })}">Open in camera list ›</a></h2>${cameraTable(cams.items)}</div>`}`;
}

/** Change entries with a (+) on each for the user's own comments. Used on camera and server pages. */
function changeEntries(list, { compact } = {}) {
  if (!list.length) return '<div class="empty">No changes recorded</div>';
  return `<ul class="timeline">${list.map(c => {
    const target = `change:${c.key}`;
    return `<li class="c-${c.type}"><div class="entry"><div class="entryhead"><div>
      <a class="t" href="${unitLink(c.kind, c.id)}">${changeTitle(c)}</a>
      ${compact ? `<div class="d">${appliesTo(c)}</div>` : ''}
      ${changeDetail(c) ? `<div class="d">${changeDetail(c)}</div>` : ''}
      ${c.type === 'PossibleReplacement' ? `<div class="d"><a style="color:var(--cyan)" href="#/camera/${enc(c.replacedId)}">See the camera that disappeared ›</a></div>` : ''}
      <div class="meta">${dt(c.detectedAt)}</div></div>${plusButton(target)}</div>
      ${commentList(target)}</div></li>`;
  }).join('')}</ul>`;
}

function cameraTable(items) {
  if (!items.length) return '<div class="empty">No cameras</div>';
  return `<div class="tablewrap"><table><thead><tr><th>Status</th><th>Name</th><th>Model</th><th>IP address</th><th>Recording server</th><th>Management server</th></tr></thead><tbody>
    ${items.map(c => `<tr class="link" data-href="#/camera/${enc(c.id)}"><td>${dot(c.status)}${STATUS[c.status]}</td><td>${esc(c.name)}</td>
      <td>${esc(c.model || '—')}</td><td>${esc(c.ipAddress || '—')}</td><td>${esc(c.recordingServerName)}</td><td>${esc(c.managementServerName)}</td></tr>`).join('')}
  </tbody></table></div>`;
}

// ---------- CAMERAS
async function cameras(_, p) {
  const status = p.get('status') || '', q = p.get('q') || '', mgmt = p.get('mgmt') || '', rec = p.get('rec') || '';
  const page = Math.max(1, +p.get('page') || 1);
  const qs = new URLSearchParams({ status, q, mgmt, rec });
  const [d, mgmtList, recInfo] = await Promise.all([
    api(`/api/cameras?${qs}&page=${page}&pageSize=100`), api('/api/servers?kind=management'), rec ? api(`/api/servers/${enc(rec)}`) : null]);
  const recName = recInfo?.server.name || rec;
  const k = d.counts;
  return `
  ${rec ? `<div class="crumbs"><a href="${link('servers', { tab: 'recording' })}">Recording servers</a> / <a href="#/server/${enc(rec)}">${esc(recName)}</a> / Cameras</div>` : ''}
  <div class="head"><div class="grow"><h1>Cameras</h1></div>
    <a class="btn" href="/api/cameras.csv?${qs}">⇩ Export CSV</a><button class="btn" data-act="refresh">⟳ Refresh</button></div>
  <div class="tiles">
    ${[['', 'Total', k.all], ['online', 'Online', k.online], ['unstable', 'Unstable', k.unstable], ['offline', 'Offline', k.offline]].map(([v, label, n]) =>
      `<a class="tile" href="#" data-set="status" data-value="${v}" style="${status === v ? 'border-color:var(--cyan)' : ''}"><div class="label">${v ? dot(v) : ''}${label}</div>
        <div class="big ${v === 'offline' && n ? 'bad' : ''}" style="${v === 'unstable' ? 'color:var(--amber);text-shadow:none' : ''}">${num(n)}</div></a>`).join('')}
  </div>
  <div class="toolbar">
    ${seg('status', status, [['', 'All'], ['online', 'Online'], ['unstable', 'Unstable'], ['offline', 'Offline']])}
    ${search('camera-search', q, 'Search name, IP, MAC, model…')}
    <select data-select="mgmt"><option value="">All management servers</option>${mgmtList.items.filter(m => !m.pending).map(m =>
      `<option value="${m.id}" ${m.id === mgmt ? 'selected' : ''}>${esc(m.name)}</option>`).join('')}</select>
    ${rec ? `<span class="filterchip">On ${esc(recName)} <a href="#" data-set="rec" data-value="">✕</a></span>` : ''}
  </div>
  ${cameraTable(d.items)}
  ${pager(d.total, d.page, d.pageSize)}`;
}

// ---------- CAMERA DETAIL
async function camera(id) {
  const [d] = await Promise.all([api(`/api/cameras/${enc(id)}`), loadComments()]);
  const back = `<a class="back" href="${link('cameras')}">‹ Back to cameras</a>`;
  if (!d) return `${back}<div class="panel"><h2>Camera not found</h2></div>`;
  const c = d.camera;
  const offlineTarget = `camera-offline:${c.id}`;
  const lastSeen = c.lastSeenOnline ? dt(c.lastSeenOnline) : `before the first collection (${dt(d.firstTakenAt)})`;
  const banner = c.status === 'offline' ? `
    <div class="alertbox"><div class="entryhead"><div><div class="t">⚠ Camera offline</div>
      <div>Last seen online: ${lastSeen}</div></div>${plusButton(offlineTarget)}</div>
      ${commentList(offlineTarget)}</div>`
    : c.status === 'removed' ? `<div class="alertbox removed"><div class="t">The camera is no longer in Milestone</div>
      <div>It is not in the latest collection. Shown with the last known data.</div></div>` : '';

  return `${back}
  <div class="head"><div class="grow"><h1>${esc(c.name)}</h1><p class="sub">${pill(c.status)}</p></div>
    <button class="btn" data-act="refresh">⟳ Refresh</button></div>
  ${banner}
  <div class="detailgrid">
    <div class="panel"><h2>Live</h2><div class="live">Live stream not available in the portal<br><br>Use XProtect Smart Client</div></div>
    <div class="panel"><h2>Camera information</h2><dl class="info">
      <div><dt>Model</dt><dd>${esc(c.model || '—')}</dd></div><div><dt>IP address</dt><dd>${esc(c.ipAddress || '—')}</dd></div>
      <div><dt>MAC address</dt><dd>${esc(c.macAddress || '—')}</dd></div><div><dt>Resolution</dt><dd>${esc(c.resolution || '—')}</dd></div>
      <div><dt>Firmware</dt><dd>${esc(c.firmware || '—')}</dd></div><div><dt>Status</dt><dd>${dot(c.status)}${STATUS[c.status]}</dd></div>
      <div><dt>Recording server</dt><dd><a style="color:var(--cyan)" href="#/server/${enc(c.recordingServerId)}">${esc(c.recordingServerName)}</a></dd></div>
      <div><dt>Management server</dt><dd><a style="color:var(--cyan)" href="#/server/${enc(c.managementServerId)}">${esc(c.managementServerName)}</a></dd></div>
      <div><dt>Last seen online</dt><dd>${c.status === 'online' || c.status === 'unstable' ? dt(d.takenAt) : lastSeen}</dd></div>
    </dl></div>
  </div>
  <div class="panel"><h2>Alerts for this camera</h2>${d.alerts.length ? alertFeed(d.alerts) : '<div class="empty">No active alerts on the camera or the server it belongs to</div>'}</div>
  <div class="panel"><h2>Change history</h2>${changeEntries(d.changes)}</div>`;
}

// ---------- CHANGES
async function changes(_, p) {
  const type = p.get('type') || '', kind = p.get('kind') || '', mgmt = p.get('mgmt') || '', q = p.get('q') || '';
  const page = Math.max(1, +p.get('page') || 1);
  const qs = new URLSearchParams({ type, kind, mgmt, q });
  const [d, mgmtList] = await Promise.all([api(`/api/changes?${qs}&page=${page}&pageSize=100`), api('/api/servers?kind=management')]);
  let lastDay = '';
  const items = d.items.map(c => {
    const dayLabel = day(c.detectedAt);
    const sep = dayLabel !== lastDay ? `<li class="daysep">${dayLabel}</li>` : '';
    lastDay = dayLabel;
    return `${sep}<li class="c-${c.type}"><a class="entry" href="${unitLink(c.kind, c.id)}">
      <div class="t">${changeTitle(c)}</div>
      ${changeDetail(c) ? `<div class="d">${changeDetail(c)}</div>` : ''}
      <div class="meta"><span>Applies to: ${appliesTo(c)}</span><span>${dt(c.detectedAt)}</span></div></a></li>`;
  }).join('');
  return `
  <div class="head"><div class="grow"><h1>Change history</h1><p class="sub">What is new, removed, replaced or changed status between collections</p></div>
    <a class="btn" href="/api/changes.csv?${qs}">⇩ Export CSV</a><button class="btn" data-act="refresh">⟳ Refresh</button></div>
  <div class="toolbar">${seg('type', type, TYPE_FILTER)}</div>
  <div class="toolbar">
    ${seg('kind', kind, [['', 'All units'], ['Camera', 'Cameras'], ['RecordingServer', 'Recording'], ['ManagementServer', 'Management']])}
    ${search('change-search', q, 'Search camera or server…')}
    <select data-select="mgmt"><option value="">All management servers</option>${mgmtList.items.filter(m => !m.pending).map(m =>
      `<option value="${m.id}" ${m.id === mgmt ? 'selected' : ''}>${esc(m.name)}</option>`).join('')}</select>
  </div>
  ${items ? `<ul class="timeline">${items}</ul>` : '<div class="empty">No changes with this filter</div>'}
  ${pager(d.total, d.page, d.pageSize)}`;
}

// ---------- ALERTS
async function alerts(_, p) {
  const severity = p.get('severity') || '';
  const [all, list] = await Promise.all([api('/api/alerts'), api(`/api/alerts?severity=${severity}`)]);
  return `
  <div class="head"><div class="grow"><h1>Active alerts</h1><p class="sub">Servers that are offline or use a lot of CPU, RAM or disk (warning from 85%, critical from 95%)</p></div>
    <button class="btn" data-act="refresh">⟳ Refresh</button></div>
  <div class="toolbar">${seg('severity', severity, [['', 'All', all.length], ['critical', 'Critical', all.filter(a => a.severity === 'critical').length], ['warning', 'Warning', all.filter(a => a.severity === 'warning').length]])}</div>
  <div class="panel">${alertFeed(list)}</div>`;
}

// ---------- LAST 24 HOURS
const TYPE_LABEL = {
  Added: 'Added', Removed: 'Removed', WentOffline: 'Went offline', BackOnline: 'Back online',
  PossibleReplacement: 'Possibly replaced', Moved: 'Moved', FirmwareChanged: 'New firmware',
};
async function last24h() {
  const [d] = await Promise.all([api('/api/last24h'), loadComments()]);
  const types = Object.keys(TYPE_LABEL);
  return `
  <div class="head"><div class="grow"><h1>Last 24 hours</h1>
    <p class="sub">From ${dt(d.from)} to ${dt(d.to)} (last collection) · ${num(d.changes.length)} changes · ${num(d.alerts.length)} active alerts</p></div>
    <a class="btn" href="/api/last24h.csv">⇩ Export daily report (CSV)</a><button class="btn" data-act="refresh">⟳ Refresh</button></div>

  <div class="tiles">
    ${types.map(t => `<div class="tile"><div class="label">${TYPE_LABEL[t]}</div>
      <div class="big ${t === 'WentOffline' && d.byType[t] ? 'bad' : ''}">${num(d.byType[t])}</div></div>`).join('')}
    <a class="tile" href="${link('alerts')}"><div class="label">Active alerts</div>
      <div class="big ${d.alerts.length ? 'bad' : ''}">${num(d.alerts.length)}</div></a>
  </div>

  <div class="panel"><h2>Per management server</h2>
    <div class="tablewrap"><table><thead><tr><th>Management server</th>${types.map(t => `<th>${TYPE_LABEL[t]}</th>`).join('')}<th>Total changes</th><th>Active alerts</th></tr></thead><tbody>
      ${d.servers.map(s => `<tr class="link" data-href="#/server/${enc(s.id)}"><td>${esc(s.name)}</td>${types.map(t => `<td>${s.changes[t] ? num(s.changes[t]) : '<span class="note">0</span>'}</td>`).join('')}
        <td><b>${num(s.totalChanges)}</b></td><td style="${s.activeAlerts ? 'color:var(--red)' : ''}">${num(s.activeAlerts)}</td></tr>`).join('')}
    </tbody></table></div></div>

  <div class="grid2">
    <div class="panel"><h2>Active alerts <a class="right" href="${link('alerts')}">See all ›</a></h2>${alertFeed(d.alerts)}</div>
    <div class="panel"><h2>Changes <a class="right" href="${link('changes')}">Full history ›</a></h2>${changeEntries(d.changes, { compact: true })}</div>
  </div>`;
}

// ---------- USERS (admin)
async function users() {
  if (!isAdmin()) return '<div class="panel"><h2>No access</h2><p>No access (requires Admin)</p></div>';
  const list = await api('/api/users');
  const opts = list.map(u => `<option>${esc(u.username)}</option>`).join('');
  return `
  <div class="head"><div class="grow"><h1>Users</h1><p class="sub">Admins can add and remove servers, change settings and manage users. Viewers can see everything and write comments.</p></div></div>
  <div class="panel"><div class="tablewrap"><table><thead><tr><th>User name</th><th>Role</th><th>Created</th><th>Created by</th><th></th></tr></thead><tbody>
    ${list.map(u => `<tr><td>${esc(u.username)}${u.username === me.username ? ' <span class="note">(you)</span>' : ''}</td><td>${esc(ROLE[u.role] || u.role)}</td>
      <td>${dt(u.createdAt)}</td><td>${esc(u.createdBy || 'First-time setup')}</td>
      <td>${u.username === me.username ? '' : `<button class="btn danger" style="padding:2px 8px" data-act="del-user" data-name="${esc(u.username)}">Delete</button>`}</td></tr>`).join('')}
  </tbody></table></div></div>
  <div class="grid2">
    <div class="panel"><h2>New user</h2>
      <form class="userform" id="user-form" autocomplete="off">
        <label>User name<input name="username" required></label>
        <label>Password (at least 10 characters)<input name="password" type="password" autocomplete="new-password" minlength="10" required></label>
        <label>Role<select name="role"><option value="Viewer">Viewer</option><option value="Admin">Admin</option></select></label>
        <button class="btn primary">Create user</button>
        <p class="error"></p>
      </form></div>
    <div class="panel"><h2>New password</h2>
      <form class="userform" id="password-form" autocomplete="off">
        <label>User<select name="username">${opts}</select></label>
        <label>New password (at least 10 characters)<input name="password" type="password" autocomplete="new-password" minlength="10" required></label>
        <button class="btn primary">Set password</button>
        <p class="error"></p>
      </form>
      <p class="note">The user is logged out everywhere and must log in with the new password.</p></div>
  </div>`;
}

document.addEventListener('submit', async e => {
  const f = e.target;
  if (f.id !== 'user-form' && f.id !== 'password-form') return;
  e.preventDefault();
  const error = f.querySelector('.error');
  error.textContent = '';
  try {
    if (f.id === 'user-form') {
      await send('POST', '/api/users', { username: f.username.value.trim(), password: f.password.value, role: f.role.value });
      toast(`${f.username.value.trim()} was created`);
    } else {
      await send('PUT', `/api/users/${enc(f.username.value)}/password`, { password: f.password.value });
      toast(`New password set for ${f.username.value}`);
    }
    render();
  } catch (err) { if (!(err instanceof NoAccess)) error.textContent = err.message; }
});

async function notFound() { return '<div class="panel"><h2>Page not found</h2><a class="back" href="#/">‹ To dashboard</a></div>'; }

loadMe().then(() => { render(); poll(); });
