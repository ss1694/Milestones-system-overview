// Milestone Oversikt: plain JS, no build step. Hash routes:
//   #/                     dashboard (miljøoversikt)
//   #/servers?tab&status&q&mgmt
//   #/server/{id}          management or recording server
//   #/cameras?status&mgmt&rec&q&page
//   #/camera/{id}
//   #/changes?type&kind&mgmt&q&page
//   #/alerts?severity
//   #/last24h              siste 24 timer (døgnrapport)
//   #/users                brukere (admin only)
// Not logged in: the server sends the browser to /login.html (or /setup.html when there are no users yet).

const view = document.getElementById('view');
const esc = v => String(v ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const enc = encodeURIComponent;
const num = n => n == null ? '—' : Number(n).toLocaleString('nb-NO');
const pct = n => n == null ? '—' : `${Math.round(n)}%`;
const dt = t => t ? new Date(t).toLocaleString('nb-NO', { day: 'numeric', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' }) : '—';
const day = t => new Date(t).toLocaleDateString('nb-NO', { weekday: 'long', day: 'numeric', month: 'long' });
function uptime(sec) {
  if (sec == null) return '—';
  const d = Math.floor(sec / 86400), h = Math.floor(sec % 86400 / 3600), m = Math.floor(sec % 3600 / 60);
  return d ? `${d}d ${h}t ${m}m` : `${h}t ${m}m`;
}

/** Thrown on 403. Already shown to the user as a toast. */
class NoAccess extends Error {}

async function api(url, opts) {
  const r = await fetch(url, opts);
  if (r.status === 401) { location.href = '/login.html'; return new Promise(() => {}); } // logged out or session expired
  if (r.status === 403) { toast('Du har ikke tilgang (krever Admin)'); throw new NoAccess('Du har ikke tilgang (krever Admin)'); }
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
window.addEventListener('unhandledrejection', e => { if (!(e.reason instanceof NoAccess)) toast(e.reason?.message || 'Noe gikk galt'); });

// ---------- logged-in user (the server checks the role on every call; this only hides what a Viewer can't use)
let me = { username: '', role: '' };
const isAdmin = () => me.role === 'Admin';
const ROLE = { Admin: 'Admin', Viewer: 'Leser' };
async function loadMe() {
  me = await api('/api/me');
  document.getElementById('user-info').innerHTML = `<b>${esc(me.username)}</b><span class="role">${esc(ROLE[me.role] || me.role)}</span>
    <div><button class="btn" data-act="logout">Logg ut</button></div>`;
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
  if (!view.innerHTML) view.innerHTML = '<div class="loading">LASTER</div>';
  try {
    const pages = { '': dashboard, servers, server, cameras, camera, changes, alerts, last24h, users };
    const html = await (pages[page] || notFound)(id, params);
    if (token !== renderToken) return;
    view.innerHTML = html;
  } catch (e) {
    if (token !== renderToken) return;
    view.innerHTML = `<div class="panel"><h2>${e instanceof NoAccess ? 'Ingen tilgang' : 'Feil'}</h2><p>${esc(e.message)}</p></div>`;
  }
  if (focused) {
    const el = document.getElementById(focused);
    if (el) { el.focus(); if (caret != null && el.setSelectionRange) el.setSelectionRange(caret, caret); }
  }
}
window.addEventListener('hashchange', () => { render(); window.scrollTo(0, 0); });

// ---------- shared pieces
const STATUS = { online: 'Online', warning: 'Advarsel', offline: 'Offline', unstable: 'Ustabil', pending: 'Venter', removed: 'Fjernet', critical: 'Kritisk' };
const pill = s => `<span class="pill ${s}">${STATUS[s] || s}</span>`;
const dot = s => `<span class="dot ${s}"></span>`;

/** Ring gauge whose colour moves gradually from cyan (0%) through yellow/orange (50%) to red (100%). */
function gaugeColor(v) {
  const stops = [[0, [0, 240, 255]], [50, [255, 176, 0]], [100, [255, 51, 88]]];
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
  if (pages <= 1) return `<div class="pager">${num(total)} treff</div>`;
  return `<div class="pager"><button class="btn" data-set="page" data-value="${page - 1}" ${page <= 1 ? 'disabled' : ''}>‹ Forrige</button>
    <span>Side ${page} av ${pages} · ${num(total)} treff</span>
    <button class="btn" data-set="page" data-value="${page + 1}" ${page >= pages ? 'disabled' : ''}>Neste ›</button></div>`;
}

const KIND = { Camera: 'Kamera', RecordingServer: 'Recording-server', ManagementServer: 'Management-server' };
const TYPE = {
  Added: 'lagt til', Removed: 'fjernet', WentOffline: 'gikk offline', BackOnline: 'tilbake online',
  PossibleReplacement: 'mulig byttet ut', Moved: 'flyttet', FirmwareChanged: 'fikk ny firmware',
};
const TYPE_FILTER = [['', 'Alle'], ['Added', 'Nye'], ['Removed', 'Fjernet'], ['WentOffline', 'Offline'], ['BackOnline', 'Tilbake'], ['Replaced', 'Byttet'], ['Moved', 'Flyttet'], ['FirmwareChanged', 'Firmware']];

function unitLink(kind, id) { return kind === 'Camera' ? `#/camera/${enc(id)}` : `#/server/${enc(id)}`; }
function changeTitle(c) { return `${KIND[c.kind]} ${TYPE[c.type]}`; }
function changeDetail(c) {
  if (c.type === 'PossibleReplacement') return `Kan ha erstattet et kamera som forsvant fra samme recording-server`;
  if (c.type === 'Moved') return `Fra ${esc(c.detailName)} til ${esc(c.recordingServerName)}`;
  if (c.type === 'FirmwareChanged') return `Firmware ${esc(c.detail)}`;
  return '';
}
/** "Gjelder: CAM-x · REC-y · MGMT-z": the unit and its parents. */
function appliesTo(c) {
  const parts = [`<b>${esc(c.name)}</b>`];
  if (c.kind === 'Camera' && c.recordingServerName) parts.push(esc(c.recordingServerName));
  if (c.kind !== 'ManagementServer' && c.managementServerName) parts.push(esc(c.managementServerName));
  return parts.join(' · ');
}
function alertParent(a) {
  return a.kind === 'RecordingServer' ? `Recording-server · ${esc(a.managementServerName)}` : 'Management-server';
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
        ${c.updatedAt ? `<span>Sist endret ${dt(c.updatedAt)} · ${esc(c.updatedBy)}</span><a data-act="hist">Vis historikk (${c.history.length})</a>` : ''}
        <a data-act="edit">Rediger</a><a data-act="del">Slett</a></div>
      ${c.history.length ? `<ul class="hist" hidden>${[...c.history].reverse().map(h =>
        `<li>${dt(h.changedAt)} · ${esc(h.changedBy)}<div class="txt">${esc(h.text)}</div></li>`).join('')}</ul>` : ''}
    </div>`).join('')}</div>`;
}
const plusButton = (target, title = 'Legg til kommentar') => `<button class="plus" data-act="add" data-target="${esc(target)}" title="${title}">+</button>`;

function commentForm(target, id, text = '') {
  const f = document.createElement('form');
  f.className = 'cform';
  f.innerHTML = `<textarea placeholder="Skriv en kommentar…" required>${esc(text)}</textarea>
    <div class="row"><button class="btn primary">${id ? 'Lagre endring' : 'Lagre kommentar'}</button><button type="button" class="btn" data-act="cancel">Avbryt</button></div>`;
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
        if (confirm('Slette kommentaren?')) { await send('DELETE', `/api/comments/${comment.dataset.id}`); await loadComments(); render(); }
        return;
      case 'add-server': openConnect(); return;
      case 'remove-server': {
        const { id, name } = act.dataset;
        if (!confirm(`Fjerne ${name}?\n\nServeren og alle recording-servere og kameraer under den skjules fra oversikten. Det kan angres under Servere → Management.`)) return;
        await send('DELETE', `/api/servers/${enc(id)}`);
        toast(`${name} er fjernet`);
        if (parse().page === 'server') location.hash = link('servers', { tab: 'management' }); else render();
        return;
      }
      case 'restore-server':
        await send('POST', `/api/servers/${enc(act.dataset.id)}/restore`);
        toast('Serveren er tilbake');
        render();
        return;
      case 'refresh': render(); toast('Oppdatert'); return;
      case 'logout': await send('POST', '/api/logout'); location.href = '/login.html'; return;
      case 'del-user':
        if (!confirm(`Slette brukeren ${act.dataset.name}?`)) return;
        await send('DELETE', `/api/users/${enc(act.dataset.name)}`);
        toast(`${act.dataset.name} er slettet`);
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
    toast(`${added} er lagt til`);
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
  <div class="head"><div class="grow"><h1>Miljøoversikt</h1>
    <p class="sub">Siste innsamling ${dt(d.takenAt)} · ${d.snapshotCount} innsamlinger siden ${dt(d.firstTakenAt)}</p></div>
    <a class="btn primary" href="${link('last24h')}">◷ Siste 24 timer</a>
    <button class="btn" data-act="refresh">⟳ Oppdater</button></div>

  <div class="tiles">
    <a class="tile" href="${link('servers', { tab: 'management' })}"><div class="label">Management-servere</div>
      <div class="big">${num(d.management.total)}</div><div class="note">${num(d.management.online)} online · ${num(d.management.warning)} advarsel · ${num(d.management.offline)} offline</div>
      <div class="ver">${d.management.versions.map(v => 'v' + esc(v)).join(' · ')}</div></a>
    <a class="tile" href="${link('servers', { tab: 'recording' })}"><div class="label">Recording-servere</div>
      <div class="big">${num(r.total)}</div><div class="note">${num(r.online)} online · ${num(r.warning)} advarsel · ${num(r.offline)} offline</div>
      <div class="ver">${r.versions.map(v => 'v' + esc(v)).join(' · ')}</div></a>
    <a class="tile" href="${link('cameras')}"><div class="label">Kameraer</div>
      <div class="big">${num(c.total)}</div><div class="note">${num(c.online)} online · ${num(c.unstable)} ustabile · ${num(c.offline)} offline</div></a>
    <a class="tile" href="${link('alerts')}"><div class="label">Aktive varsler</div>
      <div class="big ${d.alertCount ? 'bad' : ''}">${num(d.alertCount)}</div><div class="note">Uløste hendelser · ${num(d.criticalCount)} kritiske</div></a>
  </div>

  <div class="grid2" style="margin-bottom:16px">
    <div class="panel"><h2>Serverhelse <span class="right">${num(r.total)} recording-servere</span></h2>
      <div class="bar"><i class="online" style="width:${w(r.online, r.total)}"></i><i class="warning" style="width:${w(r.warning, r.total)}"></i><i class="offline" style="width:${w(r.offline, r.total)}"></i></div>
      <div class="legend">
        <a class="online" href="${link('servers', { tab: 'recording', status: 'online' })}"><b>${num(r.online)}</b>${dot('online')}Online</a>
        <a class="warning" href="${link('servers', { tab: 'recording', status: 'warning' })}"><b>${num(r.warning)}</b>${dot('warning')}Advarsel</a>
        <a class="offline" href="${link('servers', { tab: 'recording', status: 'offline' })}"><b>${num(r.offline)}</b>${dot('offline')}Offline</a>
      </div></div>
    <div class="panel"><h2>Kamerahelse <span class="right">${num(c.total)} kameraer</span></h2>
      <div class="bar"><i class="online" style="width:${w(c.online, c.total)}"></i><i class="unstable" style="width:${w(c.unstable, c.total)}"></i><i class="offline" style="width:${w(c.offline, c.total)}"></i></div>
      <div class="legend">
        <a class="online" href="${link('cameras', { status: 'online' })}"><b>${num(c.online)}</b>${dot('online')}Online</a>
        <a class="unstable" href="${link('cameras', { status: 'unstable' })}"><b>${num(c.unstable)}</b>${dot('unstable')}Ustabil</a>
        <a class="offline" href="${link('cameras', { status: 'offline' })}"><b>${num(c.offline)}</b>${dot('offline')}Offline</a>
      </div></div>
  </div>

  <div class="panel"><h2>Ressursbruk <span class="right">snitt for recording-servere som er online</span></h2>${gauges(d.resources, 96)}</div>

  <div class="grid2">
    <div class="panel"><h2>Siste varsler <a class="right" href="${link('alerts')}">Se alle ›</a></h2>${alertFeed(d.alerts)}</div>
    <div class="panel"><h2>Siste endringer i miljøet <a class="right" href="${link('last24h')}">Siste 24 timer ›</a><a class="right" href="${link('changes')}">Se alle ›</a></h2>
      <ul class="feed">${d.changes.map(ch => `<li><a href="${unitLink(ch.kind, ch.id)}">
        <span class="dot ${ch.type === 'WentOffline' ? 'offline' : ch.type === 'Removed' ? 'removed' : ch.type === 'PossibleReplacement' ? 'warning' : 'online'}" style="margin-top:5px"></span>
        <div class="what"><div class="t">${changeTitle(ch)}</div><div class="meta">${appliesTo(ch)}</div></div>
        <div class="when">${dt(ch.detectedAt)}</div></a></li>`).join('') || '<li class="empty">Ingen endringer ennå</li>'}</ul></div>
  </div>`;
}

function alertFeed(list) {
  if (!list.length) return '<div class="empty">Ingen aktive varsler</div>';
  return `<ul class="feed">${list.map(a => `<li><a href="#/server/${enc(a.id)}">
    <span class="dot ${a.severity}" style="margin-top:5px"></span>
    <div class="what"><div class="t">${esc(a.name)} · ${esc(a.message)}</div><div class="meta">${alertParent(a)}</div></div>
    <div class="when">siden ${dt(a.since)}</div></a></li>`).join('')}</ul>`;
}

async function setFooter(d) {
  d = d || await api('/api/dashboard');
  if (!d) return;
  document.getElementById('snapshot-info').innerHTML = `Siste innsamling<br>${dt(d.takenAt)}`;
  document.getElementById('alert-badge').textContent = d.alertCount || '';
}

// ---------- SERVERE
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
  <div class="crumbs"><a href="${link('servers', { tab: 'management' })}">Management-servere</a>${mgmt ? ` / ${esc(mgmtName)} / Recording-servere` : ''}</div>
  <div class="head"><div class="grow"><h1>Servere</h1></div>
    ${tab === 'management' && isAdmin() ? '<button class="btn primary" data-act="add-server">+ Legg til server</button>' : ''}
    <a class="btn" href="/api/servers.csv?${qs}">⇩ Eksporter CSV</a>
    <button class="btn" data-act="refresh">⟳ Oppdater</button></div>

  <div class="tabs">
    <a class="${tab === 'management' ? 'on' : ''}" href="${link('servers', { tab: 'management' })}">Management (${num(mgmtList.items.length)})</a>
    <a class="${tab === 'recording' ? 'on' : ''}" href="${link('servers', { tab: 'recording' })}">Recording</a>
  </div>
  <div class="toolbar">
    ${seg('status', status, [['', 'Alle', k.all], ['online', 'Online', k.online], ['warning', 'Advarsel', k.warning], ['offline', 'Offline', k.offline]])}
    ${search('server-search', q, 'Søk navn, hostname, IP…')}
    ${tab === 'recording' ? `<select data-select="mgmt"><option value="">Alle management-servere</option>${mgmtList.items.filter(m => !m.pending).map(m =>
      `<option value="${m.id}" ${m.id === mgmt ? 'selected' : ''}>${esc(m.name)}</option>`).join('')}</select>` : ''}
    ${mgmt ? `<span class="filterchip">Under ${esc(mgmtName)} <a href="#" data-set="mgmt" data-value="">✕</a></span>` : ''}
  </div>
  <div class="cards">${data.items.map(s => tab === 'management' ? mgmtCard(s) : recCard(s)).join('') || '<div class="empty">Listen er tom</div>'}</div>
  ${removed.length ? `<div class="panel" style="margin-top:20px"><h2>Fjernede management-servere</h2>
    <p class="note">Disse er skjult fra oversikten sammen med alt under dem.</p>
    <div class="minis">${removed.map(r => `<span class="mini">${dot('removed')}${esc(r.name)}${isAdmin() ? `<button class="btn" style="margin-left:10px;padding:2px 8px" data-act="restore-server" data-id="${r.id}">Gjenopprett</button>` : ''}</span>`).join('')}</div></div>` : ''}`;
}

const removeButton = (id, name) => isAdmin() ? `<button class="btn danger" data-act="remove-server" data-id="${esc(id)}" data-name="${esc(name)}">Fjern server</button>` : '';

function mgmtCard(s) {
  if (s.pending) return `<div class="card pending">
    <div class="top">${dot('pending')}<span class="name">${esc(s.address)}</span>${pill('pending')}</div>
    <div class="note">Lagt til. Venter på første innsamling, så her vises ingen data ennå.</div>
    <div class="actions"><span class="note">Pålogging lagret kryptert</span>
      ${removeButton(s.id, s.address)}</div></div>`;
  return `<div class="card link" data-href="#/server/${enc(s.id)}">
    <div class="top">${dot(s.health)}<span class="name">${esc(s.name)}</span>${pill(s.health)}</div>
    ${gauges(s)}
    <dl class="kv"><dt>Milestone version</dt><dd>${esc(s.version || '—')}</dd><dt>Server uptime</dt><dd>${uptime(s.uptimeSeconds)}</dd></dl>
    <div class="actions"><a href="${link('servers', { tab: 'recording', mgmt: s.id })}">${num(s.recordingServers)} recording-servere ›</a>
      <a href="${link('cameras', { mgmt: s.id })}">${num(s.cameras)} kameraer ›</a></div>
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
    <div class="actions"><a href="${link('cameras', { rec: s.id })}">${num(s.cameras)} kameraer ›</a>
      ${s.camerasOffline ? `<span style="color:var(--red)">${num(s.camerasOffline)} offline</span>` : ''}
      ${s.camerasUnstable ? `<span style="color:var(--amber)">${num(s.camerasUnstable)} ustabile</span>` : ''}</div></div>`;
}

// ---------- SERVER DETAIL
async function server(id) {
  const [d] = await Promise.all([api(`/api/servers/${enc(id)}`), loadComments()]);
  if (!d) return `<a class="back" href="${link('servers')}">‹ Tilbake til servere</a><div class="panel"><h2>Server ikke funnet</h2>
    <p class="note">Serveren finnes ikke i siste innsamling. Den kan være fjernet fra Milestone eller skjult her.</p></div>`;
  const s = d.server, isMgmt = s.kind === 'management';
  const cams = isMgmt ? null : await api(`/api/cameras?rec=${enc(id)}&pageSize=1000`);

  return `
  <div class="crumbs"><a href="${link('servers', { tab: 'management' })}">Management-servere</a> /
    ${isMgmt ? esc(s.name) : `<a href="#/server/${enc(s.managementServerId)}">${esc(s.managementServerName)}</a> / <a href="${link('servers', { tab: 'recording', mgmt: s.managementServerId })}">Recording-servere</a> / ${esc(s.name)}`}</div>
  <div class="head"><div class="grow"><h1>${esc(s.name)} <small>${isMgmt ? 'Management-server' : 'Recording-server'}</small></h1>
    <p class="sub">${pill(s.health)} ${!s.online && s.lastSeenOnline ? `&nbsp;Sist sett online ${dt(s.lastSeenOnline)}` : ''}</p></div>
    <button class="btn" data-act="refresh">⟳ Oppdater</button>
    ${isMgmt ? removeButton(s.id, s.name) : ''}</div>

  <div class="detailgrid">
    <div class="panel"><h2>Ressursbruk</h2>${gauges(s, 96)}</div>
    <div class="panel"><h2>Windows</h2><dl class="info">
      <div><dt>Hostname</dt><dd>${esc(s.hostName || '—')}</dd></div><div><dt>IP-adresse</dt><dd>${esc(s.ipAddress || '—')}</dd></div>
      <div><dt>Windows-versjon</dt><dd>${esc(s.windowsVersion || '—')}</dd></div><div><dt>Oppetid</dt><dd>${s.online ? uptime(s.uptimeSeconds) : 'offline'}</dd></div></dl></div>
    <div class="panel"><h2>Milestone</h2><dl class="info">
      <div><dt>Milestone-versjon</dt><dd>${esc(s.version || '—')}</dd></div>
      ${isMgmt ? `<div><dt>Recording-servere</dt><dd>${num(s.recordingServers)}</dd></div>` :
        `<div><dt>Device pack</dt><dd>${esc(s.devicePack || '—')}</dd></div><div><dt>Legacy pack</dt><dd>${esc(s.legacyPack || '—')}</dd></div>`}
      <div><dt>Antall kameraer</dt><dd>${num(s.cameras)} <span class="note">(${num(s.camerasOffline)} offline)</span></dd></div>
      <div><dt>Sist oppdatert</dt><dd>${dt(d.takenAt)}</dd></div>
      ${isMgmt ? '' : `<div><dt>Management-server</dt><dd><a href="#/server/${enc(s.managementServerId)}" style="color:var(--cyan)">${esc(s.managementServerName)}</a></dd></div>`}
    </dl></div>
  </div>

  <div class="grid2" style="margin-bottom:16px">
    <div class="panel"><h2>Varsler for denne serveren</h2>${alertFeed([...d.alerts])}</div>
    <div class="panel"><h2>Endringshistorikk</h2>${changeEntries(d.changes, { compact: true })}</div>
  </div>

  ${isMgmt ? `<div class="panel"><h2>Recording-servere <a class="right" href="${link('servers', { tab: 'recording', mgmt: s.id })}">Vis som kort ›</a></h2>
    <div class="minis">${d.recordingServers.map(r => `<a class="mini" href="#/server/${enc(r.id)}" title="CPU ${pct(r.cpu)} · RAM ${pct(r.ram)} · Disk ${pct(r.disk)}">${dot(r.health)}${esc(r.name)}<small>${num(r.cameras)} kam</small></a>`).join('')}</div></div>`
  : `<div class="panel"><h2>Kameraer <a class="right" href="${link('cameras', { rec: s.id })}">Åpne i kameralisten ›</a></h2>${cameraTable(cams.items)}</div>`}`;
}

/** Change entries with a (+) on each for the user's own comments. Used on camera and server pages. */
function changeEntries(list, { compact } = {}) {
  if (!list.length) return '<div class="empty">Ingen endringer registrert</div>';
  return `<ul class="timeline">${list.map(c => {
    const target = `change:${c.key}`;
    return `<li class="c-${c.type}"><div class="entry"><div class="entryhead"><div>
      <a class="t" href="${unitLink(c.kind, c.id)}">${changeTitle(c)}</a>
      ${compact ? `<div class="d">${appliesTo(c)}</div>` : ''}
      ${changeDetail(c) ? `<div class="d">${changeDetail(c)}</div>` : ''}
      ${c.type === 'PossibleReplacement' ? `<div class="d"><a style="color:var(--cyan)" href="#/camera/${enc(c.replacedId)}">Se kameraet som forsvant ›</a></div>` : ''}
      <div class="meta">${dt(c.detectedAt)}</div></div>${plusButton(target)}</div>
      ${commentList(target)}</div></li>`;
  }).join('')}</ul>`;
}

function cameraTable(items) {
  if (!items.length) return '<div class="empty">Ingen kameraer</div>';
  return `<div class="tablewrap"><table><thead><tr><th>Status</th><th>Navn</th><th>Modell</th><th>IP-adresse</th><th>Recording-server</th><th>Management-server</th></tr></thead><tbody>
    ${items.map(c => `<tr class="link" data-href="#/camera/${enc(c.id)}"><td>${dot(c.status)}${STATUS[c.status]}</td><td>${esc(c.name)}</td>
      <td>${esc(c.model || '—')}</td><td>${esc(c.ipAddress || '—')}</td><td>${esc(c.recordingServerName)}</td><td>${esc(c.managementServerName)}</td></tr>`).join('')}
  </tbody></table></div>`;
}

// ---------- KAMERAER
async function cameras(_, p) {
  const status = p.get('status') || '', q = p.get('q') || '', mgmt = p.get('mgmt') || '', rec = p.get('rec') || '';
  const page = Math.max(1, +p.get('page') || 1);
  const qs = new URLSearchParams({ status, q, mgmt, rec });
  const [d, mgmtList, recInfo] = await Promise.all([
    api(`/api/cameras?${qs}&page=${page}&pageSize=100`), api('/api/servers?kind=management'), rec ? api(`/api/servers/${enc(rec)}`) : null]);
  const recName = recInfo?.server.name || rec;
  const k = d.counts;
  return `
  ${rec ? `<div class="crumbs"><a href="${link('servers', { tab: 'recording' })}">Recording-servere</a> / <a href="#/server/${enc(rec)}">${esc(recName)}</a> / Kameraer</div>` : ''}
  <div class="head"><div class="grow"><h1>Kameraer</h1></div>
    <a class="btn" href="/api/cameras.csv?${qs}">⇩ Eksporter CSV</a><button class="btn" data-act="refresh">⟳ Oppdater</button></div>
  <div class="tiles">
    ${[['', 'Totalt', k.all], ['online', 'Online', k.online], ['unstable', 'Ustabile', k.unstable], ['offline', 'Offline', k.offline]].map(([v, label, n]) =>
      `<a class="tile" href="#" data-set="status" data-value="${v}" style="${status === v ? 'border-color:var(--cyan)' : ''}"><div class="label">${v ? dot(v) : ''}${label}</div>
        <div class="big ${v === 'offline' && n ? 'bad' : ''}" style="${v === 'unstable' ? 'color:var(--amber);text-shadow:none' : ''}">${num(n)}</div></a>`).join('')}
  </div>
  <div class="toolbar">
    ${seg('status', status, [['', 'Alle'], ['online', 'Online'], ['unstable', 'Ustabil'], ['offline', 'Offline']])}
    ${search('camera-search', q, 'Søk navn, IP, MAC, modell…')}
    <select data-select="mgmt"><option value="">Alle management-servere</option>${mgmtList.items.filter(m => !m.pending).map(m =>
      `<option value="${m.id}" ${m.id === mgmt ? 'selected' : ''}>${esc(m.name)}</option>`).join('')}</select>
    ${rec ? `<span class="filterchip">På ${esc(recName)} <a href="#" data-set="rec" data-value="">✕</a></span>` : ''}
  </div>
  ${cameraTable(d.items)}
  ${pager(d.total, d.page, d.pageSize)}`;
}

// ---------- KAMERA DETAIL
async function camera(id) {
  const [d] = await Promise.all([api(`/api/cameras/${enc(id)}`), loadComments()]);
  const back = `<a class="back" href="${link('cameras')}">‹ Tilbake til kameraer</a>`;
  if (!d) return `${back}<div class="panel"><h2>Kamera ikke funnet</h2></div>`;
  const c = d.camera;
  const offlineTarget = `camera-offline:${c.id}`;
  const lastSeen = c.lastSeenOnline ? dt(c.lastSeenOnline) : `før første innsamling (${dt(d.firstTakenAt)})`;
  const banner = c.status === 'offline' ? `
    <div class="alertbox"><div class="entryhead"><div><div class="t">⚠ Kamera offline</div>
      <div>Sist sett online: ${lastSeen}</div></div>${plusButton(offlineTarget)}</div>
      ${commentList(offlineTarget)}</div>`
    : c.status === 'removed' ? `<div class="alertbox removed"><div class="t">Kameraet er ikke lenger i Milestone</div>
      <div>Det finnes ikke i siste innsamling. Vist med siste kjente data.</div></div>` : '';

  return `${back}
  <div class="head"><div class="grow"><h1>${esc(c.name)}</h1><p class="sub">${pill(c.status)}</p></div>
    <button class="btn" data-act="refresh">⟳ Oppdater</button></div>
  ${banner}
  <div class="detailgrid">
    <div class="panel"><h2>Live</h2><div class="live">Live-strøm ikke tilgjengelig i portal<br><br>Bruk XProtect Smart Client</div></div>
    <div class="panel"><h2>Kamerainformasjon</h2><dl class="info">
      <div><dt>Modell</dt><dd>${esc(c.model || '—')}</dd></div><div><dt>IP-adresse</dt><dd>${esc(c.ipAddress || '—')}</dd></div>
      <div><dt>MAC-adresse</dt><dd>${esc(c.macAddress || '—')}</dd></div><div><dt>Oppløsning</dt><dd>${esc(c.resolution || '—')}</dd></div>
      <div><dt>Firmware</dt><dd>${esc(c.firmware || '—')}</dd></div><div><dt>Status</dt><dd>${dot(c.status)}${STATUS[c.status]}</dd></div>
      <div><dt>Recording-server</dt><dd><a style="color:var(--cyan)" href="#/server/${enc(c.recordingServerId)}">${esc(c.recordingServerName)}</a></dd></div>
      <div><dt>Management-server</dt><dd><a style="color:var(--cyan)" href="#/server/${enc(c.managementServerId)}">${esc(c.managementServerName)}</a></dd></div>
      <div><dt>Sist sett online</dt><dd>${c.status === 'online' || c.status === 'unstable' ? dt(d.takenAt) : lastSeen}</dd></div>
    </dl></div>
  </div>
  <div class="panel"><h2>Varsler for dette kameraet</h2>${d.alerts.length ? alertFeed(d.alerts) : '<div class="empty">Ingen aktive varsler på kameraet eller serveren det tilhører</div>'}</div>
  <div class="panel"><h2>Endringshistorikk</h2>${changeEntries(d.changes)}</div>`;
}

// ---------- ENDRINGER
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
      <div class="meta"><span>Gjelder: ${appliesTo(c)}</span><span>${dt(c.detectedAt)}</span></div></a></li>`;
  }).join('');
  return `
  <div class="head"><div class="grow"><h1>Endringshistorikk</h1><p class="sub">Hva som er nytt, fjernet, byttet eller har endret status mellom innsamlingene</p></div>
    <a class="btn" href="/api/changes.csv?${qs}">⇩ Eksporter CSV</a><button class="btn" data-act="refresh">⟳ Oppdater</button></div>
  <div class="toolbar">${seg('type', type, TYPE_FILTER)}</div>
  <div class="toolbar">
    ${seg('kind', kind, [['', 'Alle enheter'], ['Camera', 'Kameraer'], ['RecordingServer', 'Recording'], ['ManagementServer', 'Management']])}
    ${search('change-search', q, 'Søk kamera eller server…')}
    <select data-select="mgmt"><option value="">Alle management-servere</option>${mgmtList.items.filter(m => !m.pending).map(m =>
      `<option value="${m.id}" ${m.id === mgmt ? 'selected' : ''}>${esc(m.name)}</option>`).join('')}</select>
  </div>
  ${items ? `<ul class="timeline">${items}</ul>` : '<div class="empty">Ingen endringer med dette filteret</div>'}
  ${pager(d.total, d.page, d.pageSize)}`;
}

// ---------- VARSLER
async function alerts(_, p) {
  const severity = p.get('severity') || '';
  const [all, list] = await Promise.all([api('/api/alerts'), api(`/api/alerts?severity=${severity}`)]);
  return `
  <div class="head"><div class="grow"><h1>Aktive varsler</h1><p class="sub">Servere som er offline eller bruker mye CPU, RAM eller disk (advarsel fra 85 %, kritisk fra 95 %)</p></div>
    <button class="btn" data-act="refresh">⟳ Oppdater</button></div>
  <div class="toolbar">${seg('severity', severity, [['', 'Alle', all.length], ['critical', 'Kritisk', all.filter(a => a.severity === 'critical').length], ['warning', 'Advarsel', all.filter(a => a.severity === 'warning').length]])}</div>
  <div class="panel">${alertFeed(list)}</div>`;
}

// ---------- SISTE 24 TIMER
const TYPE_LABEL = {
  Added: 'Lagt til', Removed: 'Fjernet', WentOffline: 'Gikk offline', BackOnline: 'Tilbake online',
  PossibleReplacement: 'Mulig byttet ut', Moved: 'Flyttet', FirmwareChanged: 'Ny firmware',
};
async function last24h() {
  const [d] = await Promise.all([api('/api/last24h'), loadComments()]);
  const types = Object.keys(TYPE_LABEL);
  return `
  <div class="head"><div class="grow"><h1>Siste 24 timer</h1>
    <p class="sub">Fra ${dt(d.from)} til ${dt(d.to)} (siste innsamling) · ${num(d.changes.length)} endringer · ${num(d.alerts.length)} aktive varsler</p></div>
    <a class="btn" href="/api/last24h.csv">⇩ Eksporter døgnrapport (CSV)</a><button class="btn" data-act="refresh">⟳ Oppdater</button></div>

  <div class="tiles">
    ${types.map(t => `<div class="tile"><div class="label">${TYPE_LABEL[t]}</div>
      <div class="big ${t === 'WentOffline' && d.byType[t] ? 'bad' : ''}">${num(d.byType[t])}</div></div>`).join('')}
    <a class="tile" href="${link('alerts')}"><div class="label">Aktive varsler</div>
      <div class="big ${d.alerts.length ? 'bad' : ''}">${num(d.alerts.length)}</div></a>
  </div>

  <div class="panel"><h2>Per management-server</h2>
    <div class="tablewrap"><table><thead><tr><th>Management-server</th>${types.map(t => `<th>${TYPE_LABEL[t]}</th>`).join('')}<th>Endringer totalt</th><th>Aktive varsler</th></tr></thead><tbody>
      ${d.servers.map(s => `<tr class="link" data-href="#/server/${enc(s.id)}"><td>${esc(s.name)}</td>${types.map(t => `<td>${s.changes[t] ? num(s.changes[t]) : '<span class="note">0</span>'}</td>`).join('')}
        <td><b>${num(s.totalChanges)}</b></td><td style="${s.activeAlerts ? 'color:var(--red)' : ''}">${num(s.activeAlerts)}</td></tr>`).join('')}
    </tbody></table></div></div>

  <div class="grid2">
    <div class="panel"><h2>Aktive varsler <a class="right" href="${link('alerts')}">Se alle ›</a></h2>${alertFeed(d.alerts)}</div>
    <div class="panel"><h2>Endringer <a class="right" href="${link('changes')}">Hele historikken ›</a></h2>${changeEntries(d.changes, { compact: true })}</div>
  </div>`;
}

// ---------- BRUKERE (admin)
async function users() {
  if (!isAdmin()) return '<div class="panel"><h2>Ingen tilgang</h2><p>Du har ikke tilgang (krever Admin)</p></div>';
  const list = await api('/api/users');
  const opts = list.map(u => `<option>${esc(u.username)}</option>`).join('');
  return `
  <div class="head"><div class="grow"><h1>Brukere</h1><p class="sub">Admin kan legge til og fjerne servere og administrere brukere. Leser kan se alt og skrive kommentarer.</p></div></div>
  <div class="panel"><div class="tablewrap"><table><thead><tr><th>Brukernavn</th><th>Rolle</th><th>Opprettet</th><th>Opprettet av</th><th></th></tr></thead><tbody>
    ${list.map(u => `<tr><td>${esc(u.username)}${u.username === me.username ? ' <span class="note">(deg)</span>' : ''}</td><td>${esc(ROLE[u.role] || u.role)}</td>
      <td>${dt(u.createdAt)}</td><td>${esc(u.createdBy || 'Førstegangsoppsett')}</td>
      <td>${u.username === me.username ? '' : `<button class="btn danger" style="padding:2px 8px" data-act="del-user" data-name="${esc(u.username)}">Slett</button>`}</td></tr>`).join('')}
  </tbody></table></div></div>
  <div class="grid2">
    <div class="panel"><h2>Ny bruker</h2>
      <form class="userform" id="user-form" autocomplete="off">
        <label>Brukernavn<input name="username" required></label>
        <label>Passord (minst 10 tegn)<input name="password" type="password" autocomplete="new-password" minlength="10" required></label>
        <label>Rolle<select name="role"><option value="Viewer">Leser</option><option value="Admin">Admin</option></select></label>
        <button class="btn primary">Opprett bruker</button>
        <p class="error"></p>
      </form></div>
    <div class="panel"><h2>Nytt passord</h2>
      <form class="userform" id="password-form" autocomplete="off">
        <label>Bruker<select name="username">${opts}</select></label>
        <label>Nytt passord (minst 10 tegn)<input name="password" type="password" autocomplete="new-password" minlength="10" required></label>
        <button class="btn primary">Sett passord</button>
        <p class="error"></p>
      </form>
      <p class="note">Brukeren logges ut overalt og må logge inn med det nye passordet.</p></div>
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
      toast(`${f.username.value.trim()} er opprettet`);
    } else {
      await send('PUT', `/api/users/${enc(f.username.value)}/password`, { password: f.password.value });
      toast(`Nytt passord er satt for ${f.username.value}`);
    }
    render();
  } catch (err) { if (!(err instanceof NoAccess)) error.textContent = err.message; }
});

async function notFound() { return '<div class="panel"><h2>Siden finnes ikke</h2><a class="back" href="#/">‹ Til dashboard</a></div>'; }

loadMe().then(() => { setFooter(); render(); });
