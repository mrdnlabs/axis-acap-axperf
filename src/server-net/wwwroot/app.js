/* axperf — single application script
   Vanilla JS, no framework. Drop-in to wwwroot/.
   Handles: routing, state, chart rendering, tweaks panel, /api/* fetches. */

(() => {
'use strict';

/* ============================================================ */
/* App state                                                     */
/* ============================================================ */

const state = {
  view: 'dashboard',          // 'dashboard' | 'detail' | 'compare'
  scope: null,                // null | camera (device) id
  selectedRuns: new Set(),    // run ids selected for compare
  detailRunId: null,          // id of run to render in detail view; "<deviceId>/<file>"
  compareIds: null,           // [aId, bId] when in compare view

  // Server-driven data
  cameras: [],                // [{ id, name, ip, model (soc), arch, os, hue, lastSeen, state, fwd, rev, prevFwd, prevRev }]
  runs: [],                   // [{ id, t, tISO, cam, camName, profile, tag, fwd, rev, udp, status, err }]
  series: {},                 // { [deviceId]: [{ t: Date, v: Mbps, tag? }] }

  // Most-recently-loaded full run record, keyed by id; populated on detail view.
  runDetail: null,            // { id, device_id, device_name, run: <full RunRecord> }

  // App-wide settings, loaded once at boot.  Mirrors what /api/settings returns.
  settings: { default_profile_id: 'quick' },
};

// SVG used for the camera card "more actions" trigger.  Three horizontal
// dots, ~3x the visual weight of the previous "···" text glyph, with a
// generous hit target courtesy of the .btn--more grid track and padding.
const MORE_ICON =
  '<svg viewBox="0 0 24 6" width="22" height="6" fill="currentColor" aria-hidden="true">' +
    '<circle cx="3" cy="3" r="2"/>' +
    '<circle cx="12" cy="3" r="2"/>' +
    '<circle cx="21" cy="3" r="2"/>' +
  '</svg>';

// Tags to seed the suggestion datalist when the user has none yet.
const DEFAULT_TAG_SUGGESTIONS = [
  'morning baseline',
  'after fix',
  'before fix',
  'after switch swap',
  'after reboot',
  'capacity sweep',
];

const NOW = () => new Date();

/* ============================================================ */
/* Helpers                                                       */
/* ============================================================ */

const $  = (sel, root = document) => root.querySelector(sel);
const $$ = (sel, root = document) => Array.from(root.querySelectorAll(sel));

function fmtMbps(v) {
  if (v == null) return '—';
  if (v >= 1000) return (v / 1000).toFixed(2);
  return Math.round(v).toString();
}
function unitFor(v) { return v >= 1000 ? 'Gbps' : 'Mbps'; }
function pctDelta(curr, prev) {
  if (!prev) return 0;
  return ((curr - prev) / prev) * 100;
}
function deltaSign(curr, prev) {
  if (curr == null || prev == null) return 'flat';
  const d = curr - prev;
  if (Math.abs(d) < 5) return 'flat';
  return d > 0 ? 'up' : 'down';
}
function fmtRelTime(d) {
  if (!d) return '—';
  const diff = (NOW() - d) / 1000;
  if (diff < 60) return Math.floor(diff) + 's';
  if (diff < 3600) return Math.floor(diff / 60) + 'm';
  if (diff < 86400) return Math.floor(diff / 3600) + 'h';
  return Math.floor(diff / 86400) + 'd';
}
function fmtTimestamp(iso) {
  // "2026-04-29 09:51"
  const d = new Date(iso);
  if (isNaN(+d)) return iso || '—';
  const pad = n => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}`;
}
const HUE_VARS = ['var(--c1)', 'var(--c2)', 'var(--c3)', 'var(--c4)', 'var(--c5)', 'var(--c6)'];

/* ============================================================ */
/* API fetchers                                                  */
/* ============================================================ */

let sessionPromise;
const activeRuns = new Map();
async function api(method, path, body, retry = true) {
  const headers = body ? { 'Content-Type': 'application/json' } : {};
  if (!['GET','HEAD'].includes(method)) {
    sessionPromise ||= fetch('/api/session').then(r=>{if(!r.ok)throw new Error('Local session unavailable');return r.json();});
    headers['X-Axperf-Token'] = (await sessionPromise).token;
  }
  const r = await fetch(path, {
    method,
    credentials: 'same-origin',
    headers,
    body: body ? JSON.stringify(body) : undefined,
  });
  if(r.status===403 && retry && !['GET','HEAD'].includes(method)){sessionPromise=null;return api(method,path,body,false);}
  let payload = null;
  try { payload = await r.json(); } catch {}
  if (!r.ok) {
    const msg = payload?.error || `${method} ${path} → HTTP ${r.status}`;
    const error=new Error(msg); error.status=r.status; throw error;
  }
  return payload;
}

async function loadDevicesAndRuns({ probeHealth = true } = {}) {
  const [devices, runs, active] = await Promise.all([
    api('GET', '/api/devices'),
    api('GET', '/api/runs?range=14d&limit=200'),
    api('GET', '/api/runs/active'),
  ]);

  for (const run of active) activeRuns.set(run.device_id, run.run_id);
  // Build cameras[] — assign a stable hue by registry order.
  state.cameras = devices.map((d, i) => {
    const camRuns = runs
      .filter(r => r.device_id === d.id)
      .sort((a, b) => (a.generated_at < b.generated_at ? 1 : -1));
    const last  = camRuns[0];
    const prev  = camRuns[1];
    const lastSeen = last ? new Date(last.generated_at) : (d.last_seen_utc ? new Date(d.last_seen_utc) : null);
    const status = active.some(r=>r.device_id===d.id) ? 'running' : last ? last.status : 'idle';
    return {
      id:       d.id,
      name:     d.friendly_name || d.ip,
      ip:       d.ip,
      model:    d.soc || '—',
      arch:     d.arch || '—',
      os:       d.axis_os || '—',
      hue:      HUE_VARS[i % HUE_VARS.length],
      lastSeen: lastSeen,
      state:    status,
      fwd:      last?.fwd_mbps ?? null,
      rev:      last?.rev_mbps ?? null,
      prevFwd:  prev?.fwd_mbps ?? null,
      prevRev:  prev?.rev_mbps ?? null,
      // Unknown until the health probe replies. While unknown, we treat the
      // card as healthy (don't pre-emptively gray out the buttons).
      health:   null,            // null | { reachable, acap_installed, acap_version, error? }
    };
  });

  // Build runs[] — keep both ISO and a friendly display string.
  state.runs = runs.map(r => ({
    id:       r.id,
    t:        fmtTimestamp(r.generated_at),
    tISO:     r.generated_at,
    cam:      r.device_id,
    camName:  r.camera_name,
    profile:  r.profile,
    tag:      r.tag || '',
    fwd:      r.fwd_mbps ?? null,
    rev:      r.rev_mbps ?? null,
    udp:      r.udp_mbps != null
                ? `${r.udp_mbps}M / ${r.udp_jitter_ms ?? 0}ms / ${r.udp_loss_pct ?? 0}%`
                : null,
    status:   r.status,
    err:      r.error,
    retrans:  r.retransmits,
  }));

  // Build per-camera series for the timeline — ascending by time.
  const series = {};
  for (const cam of state.cameras) series[cam.id] = [];
  for (const r of [...state.runs].reverse()) {
    if (r.fwd == null) continue;
    if (!series[r.cam]) series[r.cam] = [];
    series[r.cam].push({ t: new Date(r.tISO), v: r.fwd, tag: r.tag || undefined });
  }
  state.series = series;

  // Refresh the tag suggestion datalist (used by the run-detail tag input).
  refreshTagSuggestions();

  // Probe ACAP health per device in parallel (fire-and-forget; refresh
  // when each one returns).  Expensive so it's optional.
  if (probeHealth) probeAllHealth();
  if(activeRuns.size) watchRun();
}

async function probeAllHealth() {
  await Promise.all(state.cameras.map(async cam => {
    try {
      cam.health = await api('GET', `/api/devices/${encodeURIComponent(cam.id)}/health`);
    } catch (err) {
      cam.health = { reachable: false, acap_installed: false, error: err.message };
    }
    // re-render cards as each probe lands so the user sees the dashboard fill in
    if (state.view === 'dashboard') renderCameras();
  }));
}

async function loadRunDetail(id) {
  // id is "<deviceId>/<filename>"
  const [deviceId, file] = id.split('/');
  const detail = await api('GET', `/api/runs/${encodeURIComponent(deviceId)}/${encodeURIComponent(file)}`);
  state.runDetail = detail;
  return detail;
}

async function patchRun(id, fields) {
  const [deviceId, file] = id.split('/');
  return api('PATCH', `/api/runs/${encodeURIComponent(deviceId)}/${encodeURIComponent(file)}`, fields);
}

async function triggerRun(deviceId, profileId) {
  const accepted = await api('POST', `/api/devices/${encodeURIComponent(deviceId)}/runs`, { profile_id: profileId });
  activeRuns.set(deviceId, accepted.run_id); return accepted;
}

/* ============================================================ */
/* Sparkline                                                     */
/* ============================================================ */

function renderSpark(pts, w, h, accent = false) {
  if (!pts.length) return '';
  const vs = pts.map(p => p.v);
  const min = Math.min(...vs);
  const max = Math.max(...vs);
  const range = max - min || 1;
  const xs = pts.map((_, i) => (i / Math.max(1, pts.length - 1)) * (w - 2) + 1);
  const ys = pts.map(p => h - 2 - ((p.v - min) / range) * (h - 4));
  const d = xs.map((x, i) => (i ? 'L' : 'M') + x.toFixed(1) + ' ' + ys[i].toFixed(1)).join(' ');
  const stroke = accent ? 'var(--accent)' : 'var(--fg-2)';
  const last = `<circle cx="${xs[xs.length - 1].toFixed(1)}" cy="${ys[ys.length - 1].toFixed(1)}" r="1.6" fill="${stroke}"/>`;
  return `<svg viewBox="0 0 ${w} ${h}" preserveAspectRatio="none">
    <path d="${d}" fill="none" stroke="${stroke}" stroke-width="1" vector-effect="non-scaling-stroke"/>
    ${last}
  </svg>`;
}

/* ============================================================ */
/* Timeline chart                                                */
/* ============================================================ */

function renderTimeline() {
  const el = $('#timeline');
  if (!el) return;
  const W = el.clientWidth;
  const H = el.clientHeight;
  if (!W || !H) return;
  const pad = { l: 56, r: 12, t: 16, b: 28 };

  const camsToShow = state.scope ? state.cameras.filter(c => c.id === state.scope) : state.cameras;
  const allPts = camsToShow.flatMap(c => state.series[c.id] || []);
  if (!allPts.length) {
    el.innerHTML = `<div style="display:flex;align-items:center;justify-content:center;height:100%;color:var(--fg-2);font-family:var(--font-mono);font-size:12px">no runs in range — trigger a Quick test on a camera below</div>`;
    return;
  }

  const tmin = Math.min(...allPts.map(p => +p.t));
  const tmax = Math.max(...allPts.map(p => +p.t));
  const tspan = (tmax - tmin) || 1;
  const vmin = 0;
  const vmax = Math.max(1100, Math.max(...allPts.map(p => p.v)) * 1.05);

  const x = t => pad.l + ((t - tmin) / tspan) * (W - pad.l - pad.r);
  const y = v => H - pad.b - ((v - vmin) / (vmax - vmin)) * (H - pad.t - pad.b);

  const lines = camsToShow.map(c => {
    const pts = state.series[c.id] || [];
    if (pts.length === 0) return '';
    const d = pts.map((p, i) => (i ? 'L' : 'M') + x(p.t).toFixed(1) + ' ' + y(p.v).toFixed(1)).join(' ');
    return `<path class="line" data-cam="${escapeHtml(c.id)}" d="${d}" fill="none" stroke="${c.hue}" stroke-width="1" vector-effect="non-scaling-stroke"/>`;
  }).join('');

  // Markers on every run point. Tagged ones are interactive.
  const markers = camsToShow.flatMap(c =>
    (state.series[c.id] || []).map(p =>
      `<circle data-cam="${escapeHtml(c.id)}" data-t="${+p.t}" data-v="${p.v}" data-tag="${escapeHtml(p.tag || '')}" cx="${x(p.t).toFixed(1)}" cy="${y(p.v).toFixed(1)}" r="${p.tag ? 2 : 1.4}" fill="${c.hue}"/>`
    )
  ).join('');

  // y axis
  const yTicks = [0, 250, 500, 750, 1000];
  const yTicksHTML = yTicks.map(v => {
    return `<g><line x1="${pad.l}" x2="${W - pad.r}" y1="${y(v)}" y2="${y(v)}" stroke="var(--rule)" stroke-width="1" stroke-dasharray="${v === 0 ? '' : '1 3'}"/></g>`;
  }).join('');

  const yLabels = yTicks.map(v => {
    return `<div class="chart__ytick" style="top:${y(v)}px">${v}</div>`;
  }).join('') + `<div class="chart__ytick" style="top:${pad.t - 4}px; font-size:9px; letter-spacing:0.1em; text-transform:uppercase">Mbps</div>`;

  // x labels: first / mid / last
  const labels = [tmin, (tmin + tmax) / 2, tmax].map(t => {
    const d = new Date(t);
    return d.toLocaleDateString('en', { month: 'short', day: '2-digit' });
  });

  el.innerHTML = `
    <svg viewBox="0 0 ${W} ${H}" preserveAspectRatio="none">
      ${yTicksHTML}
      ${lines}
      ${markers}
    </svg>
    <div class="chart__yaxis">${yLabels}</div>
    <div class="chart__xaxis"><span>${labels[0]}</span><span>${labels[1]}</span><span>${labels[2]}</span></div>
    <div class="chart__legend">
      ${camsToShow.map(c => `
        <div class="chart__legend-item">
          <span class="chart__legend-swatch" style="background:${c.hue}"></span>
          <span>${escapeHtml(c.name)}</span>
        </div>
      `).join('')}
    </div>
    <div class="chart__tooltip" id="chart-tooltip"></div>
  `;

  // tooltip — only on tagged points (interactive)
  const tooltip = $('#chart-tooltip', el);
  el.querySelectorAll('circle[data-tag]').forEach(circle => {
    const tag = circle.dataset.tag;
    if (!tag) return;
    circle.style.cursor = 'pointer';
    circle.addEventListener('mouseenter', () => {
      const cam = state.cameras.find(c => c.id === circle.dataset.cam);
      const t = new Date(parseInt(circle.dataset.t));
      const v = circle.dataset.v;
      tooltip.innerHTML = `
        <div class="chart__tooltip-row"><span class="chart__tooltip-label">camera</span><span>${escapeHtml(cam?.name || circle.dataset.cam)}</span></div>
        <div class="chart__tooltip-row"><span class="chart__tooltip-label">when</span><span>${t.toLocaleString('en', { month: 'short', day: '2-digit', hour: '2-digit', minute: '2-digit' })}</span></div>
        <div class="chart__tooltip-row"><span class="chart__tooltip-label">tcp fwd</span><span>${v} Mbps</span></div>
        <div class="chart__tooltip-tag">tag: ${escapeHtml(tag)}</div>
      `;
      tooltip.style.left = (parseFloat(circle.getAttribute('cx')) + 12) + 'px';
      tooltip.style.top = (parseFloat(circle.getAttribute('cy')) - 8) + 'px';
      tooltip.classList.add('is-visible');
      circle.setAttribute('r', '4');
      circle.setAttribute('fill', 'var(--accent)');
    });
    circle.addEventListener('mouseleave', () => {
      tooltip.classList.remove('is-visible');
      const cam = state.cameras.find(c => c.id === circle.dataset.cam);
      circle.setAttribute('r', '2');
      circle.setAttribute('fill', cam?.hue || 'var(--c1)');
    });
  });
}

/* ============================================================ */
/* Camera grid                                                   */
/* ============================================================ */

function renderCameras() {
  const el = $('#cams');
  if (!el) return;

  if (state.cameras.length === 0) {
    el.innerHTML = `
      <div style="grid-column:1/-1;padding:var(--s-7);text-align:center;color:var(--fg-2);font-family:var(--font-sans)">
        <div style="font-size:var(--t-md);color:var(--fg-1);margin-bottom:var(--s-3)">no cameras registered</div>
        <div>Click <strong style="color:var(--fg-0)">+ Add camera</strong> in the toolbar above to register one.</div>
      </div>`;
    return;
  }

  el.innerHTML = state.cameras.map(c => {
    const isSelected = state.scope === c.id;
    const dFwd = deltaSign(c.fwd, c.prevFwd);
    const dRev = deltaSign(c.rev, c.prevRev);
    const fwdPct = pctDelta(c.fwd, c.prevFwd);
    const revPct = pctDelta(c.rev, c.prevRev);

    // Resolve the visible pill from health + last-run status.
    // null health = probe still in flight; treat as the last-run status.
    let pillKind = c.state || 'idle';
    let pillLabel = pillKind.toUpperCase();
    let unhealthy = false;
    let healthHint = null;
    if (c.health) {
      if (!c.health.reachable) {
        pillKind = 'offline'; pillLabel = 'OFFLINE'; unhealthy = true;
        healthHint = {
          title: 'Camera unreachable',
          body: c.health.error
                  ? `${c.health.error}`
                  : 'No response from the camera. Check the IP, network connectivity, and that HTTPS is permitted.',
          action: null,  // ··· menu (Refresh / Remove) is the right path here
        };
      } else if (!c.health.acap_installed) {
        pillKind = 'missing'; pillLabel = 'ACAP MISSING'; unhealthy = true;
        healthHint = {
          title: 'axperf not detected on this camera',
          body: 'The bundled axperf .eap will be uploaded and started on this camera. ~10 seconds.',
          action: { kind: 'install', label: 'Install axperf ACAP' },
        };
      }
      // healthy → leave pillKind as the last-run status
    }
    const stateLabel = pillLabel;
    const sparkPts = (state.series[c.id] || []).slice(-20);
    const arrow = s => s === 'up' ? '△' : s === 'down' ? '▽' : '·';

    return `
      <article class="cam ${isSelected ? 'is-selected' : ''} ${unhealthy ? 'is-unhealthy' : ''}" data-cam="${escapeHtml(c.id)}">
        <header class="cam__head">
          <div class="cam__head-l">
            <span class="cam__hue" style="background:${c.hue}"></span>
            <span class="cam__name">${escapeHtml(c.name)}</span>
          </div>
          <span class="pill pill--${pillKind}" title="${escapeHtml(c.health?.error || '')}">
            <span class="pill__dot"></span>
            ${stateLabel}
          </span>
        </header>

        ${healthHint ? `
          <div class="cam__hint cam__hint--${pillKind}">
            <span class="cam__hint-title">${escapeHtml(healthHint.title)}</span>
            <span class="cam__hint-body">${escapeHtml(healthHint.body)}</span>
          </div>
        ` : `
          <div class="cam__numbers">
            <div class="cam__metric">
              <span class="cam__metric-label">Windows → camera TCP</span>
              <span class="cam__metric-value">
                ${fmtMbps(c.fwd)}<span class="cam__metric-unit">${c.fwd ? unitFor(c.fwd) : ''}</span>
              </span>
              <span class="cam__metric-delta cam__metric-delta--${dFwd}">
                ${arrow(dFwd)} ${c.prevFwd != null ? Math.abs(fwdPct).toFixed(1) + '%' : '—'}
              </span>
            </div>
            <div class="cam__metric">
              <span class="cam__metric-label">Camera → Windows TCP</span>
              <span class="cam__metric-value">
                ${fmtMbps(c.rev)}<span class="cam__metric-unit">${c.rev ? unitFor(c.rev) : ''}</span>
              </span>
              <span class="cam__metric-delta cam__metric-delta--${dRev}">
                ${arrow(dRev)} ${c.prevRev != null ? Math.abs(revPct).toFixed(1) + '%' : '—'}
              </span>
            </div>
          </div>

          <div class="cam__spark">${renderSpark(sparkPts, 280, 32, isSelected)}</div>
        `}

        <footer class="cam__foot">
          <div class="cam__foot-meta">
            <span>${escapeHtml(c.ip)}</span>
            <span>${escapeHtml(c.arch)}</span>
            <span>OS ${escapeHtml(c.os)}</span>
          </div>
          <span>${fmtRelTime(c.lastSeen)} ago</span>
        </footer>

        <div class="cam__actions">
          ${activeRuns.has(c.id) ? `<button class="btn" data-act="abort" data-cam="${escapeHtml(c.id)}">Abort run</button>` : ''}
          ${healthHint?.action?.kind === 'install' ? `
            <button class="btn btn--primary cam__actions-install" data-act="install" data-cam="${escapeHtml(c.id)}">
              ${escapeHtml(healthHint.action.label)}
            </button>
            <button class="btn btn--icon" data-act="more" data-cam="${escapeHtml(c.id)}" title="More">···</button>
          ` : healthHint ? `
            <button class="btn" disabled style="grid-column:1/4">${pillLabel}</button>
            <button class="btn btn--icon" data-act="more" data-cam="${escapeHtml(c.id)}" title="More">···</button>
          ` : `
            <button class="btn ${state.settings.default_profile_id === 'quick'    ? 'is-default-profile' : ''}" data-act="quick"    data-cam="${escapeHtml(c.id)}">Quick</button>
            <button class="btn ${state.settings.default_profile_id === 'standard' ? 'is-default-profile' : ''}" data-act="standard" data-cam="${escapeHtml(c.id)}">Standard</button>
            <button class="btn ${state.settings.default_profile_id === 'thorough' ? 'is-default-profile' : ''}" data-act="thorough" data-cam="${escapeHtml(c.id)}">Thorough</button>
            <button class="btn btn--more" data-act="more" data-cam="${escapeHtml(c.id)}" title="More actions" aria-label="More actions">${MORE_ICON}</button>
          `}
        </div>
      </article>
    `;
  }).join('');

  el.querySelectorAll('.cam').forEach(card => {
    card.addEventListener('click', e => {
      if (e.target.closest('.cam__actions')) return;
      const id = card.dataset.cam;
      state.scope = (state.scope === id) ? null : id;
      render();
    });
  });

  el.querySelectorAll('.cam__actions .btn').forEach(b => {
    b.addEventListener('click', async e => {
      e.stopPropagation();
      const act = b.dataset.act;
      const cam = b.dataset.cam;
      if (act === 'more') {
        openCamMenu(cam, b);
        return;
      }
      if(act==='abort'){try{await api('DELETE',`/api/runs/${encodeURIComponent(activeRuns.get(cam))}`);watchRun();}catch(err){toast(err.message,true);}return;}
      if (act === 'install') {
        triggerInstallFor(cam);
        return;
      }
      if (act === 'quick' || act === 'standard' || act === 'thorough') {
        const camRec = state.cameras.find(c => c.id === cam);
        // Block if ACAP isn't healthy. Surface why.
        if (camRec?.health && !camRec.health.acap_installed) {
          toast(camRec.health.reachable
            ? 'ACAP not installed on this camera. Reinstall via the ··· menu.'
            : `camera unreachable: ${camRec.health.error || 'no response'}`, true);
          return;
        }
        // Optimistic state flip — pill goes ARMING → RUNNING immediately so
        // the user sees feedback even before the camera's API answers.
        if (camRec) {
          camRec.state = 'arming';
          renderCameras();
          $('#runstrip').classList.add('is-active');
        }
        try {
          await triggerRun(cam, act);
          toast(`${act} started on ${camRec?.name || cam}`);
          if (camRec) {
            camRec.state = 'running';
            renderCameras();
          }
          watchRun(cam);
        } catch (err) {
          if (camRec) { camRec.state = 'error'; renderCameras(); }
          toast(err.message, true);
        }
      }
    });
  });
}

/* ============================================================ */
/* Camera "···" actions menu                                     */
/* ============================================================ */

let cammenuCamId = null;
function openCamMenu(camId, anchor) {
  cammenuCamId = camId;
  const menu = $('#cammenu');

  // Re-label the install/reinstall item depending on current health.
  const cam = state.cameras.find(c => c.id === camId);
  const installItem = menu.querySelector('[data-cammenu="reinstall"]');
  if (installItem) {
    installItem.textContent = cam?.health?.acap_installed
      ? 'Reinstall axperf ACAP'
      : 'Install axperf ACAP';
  }

  menu.hidden = false;
  // Position just below-right of the trigger button.
  const r = anchor.getBoundingClientRect();
  const w = 200; // matches CSS min-width
  let left = r.right - w;
  if (left < 8) left = 8;
  menu.style.left = `${left}px`;
  menu.style.top  = `${r.bottom + 4}px`;
}

/** Helper: kick off the install job for a specific camera (used by both the
 *  inline "Install axperf ACAP" primary button and the ··· menu's Reinstall). */
async function triggerInstallFor(camId) {
  const cam = state.cameras.find(c => c.id === camId);
  openAddCameraModal();
  const isReinstall = !!cam?.health?.acap_installed;
  $('#add-modal-title').textContent =
    isReinstall ? `Reinstall ACAP on ${cam?.name || camId}`
                : `Install ACAP on ${cam?.name || camId}`;
  $('#add-form').style.display = 'none';
  $('#add-progress').hidden = false;
  $('#add-progress-log').innerHTML = `<li class="is-active">Starting…</li>`;
  $('#add-submit').hidden = true;
  $('#add-cancel').textContent = 'Close';
  $('#add-cancel').disabled = true;
  addModalState.locked = true;
  try {
    const r = await api('POST', `/api/devices/${encodeURIComponent(camId)}/reinstall`);
    await pollAddJob(r.job_id);
  } catch (err) {
    $('#add-progress-log').innerHTML += `<li class="is-error">${escapeHtml(err.message)}</li>`;
    addModalState.locked = false;
  } finally {
    $('#add-cancel').disabled = false;
    // restore the modal for the next manual Add use
    $('#add-cancel').addEventListener('click', () => {
      $('#add-form').style.display = '';
      $('#add-submit').hidden = false;
      $('#add-modal-title').textContent = 'Add camera';
    }, { once: true });
  }
}
function closeCamMenu() {
  $('#cammenu').hidden = true;
  cammenuCamId = null;
}
document.addEventListener('click', e => {
  // close on outside click
  if (!e.target.closest('#cammenu') && !e.target.closest('[data-act="more"]')) {
    closeCamMenu();
  }
});
document.addEventListener('keydown', e => {
  if (e.key === 'Escape') closeCamMenu();
});

window.axperfApi = api;
let watchingRuns = false;
function watchRun() {
  if (watchingRuns) return;
  watchingRuns = true;
  (async () => {
    try {
      while (activeRuns.size) {
        for (const [deviceId,runId] of [...activeRuns]) {
          try {
            const run=await api('GET',`/api/runs/${encodeURIComponent(runId)}`);
            if(run.state!=='running') {activeRuns.delete(deviceId);toast(`${run.state}: ${run.last_message || 'complete'}`,run.state!=='done');}
          } catch(err) {if(err.status===404)activeRuns.delete(deviceId);toast(err.message,true);}
        }
        try {await loadDevicesAndRuns({probeHealth:false}); render();}catch(err){toast(err.message,true);}
        if(activeRuns.size) await sleep(2000);
      }
    } finally { watchingRuns=false; }
  })().catch(err=>toast(err.message,true));
}

/* ============================================================ */
/* Toast                                                         */
/* ============================================================ */

function toast(msg, isErr = false) {
  let t = $('#toast');
  if (!t) {
    t = document.createElement('div');
    t.id = 'toast';
    t.style.cssText = 'position:fixed;bottom:24px;left:50%;transform:translateX(-50%);' +
      'background:var(--bg-3);border:1px solid var(--rule-strong);' +
      'padding:8px 14px;font-family:var(--font-mono);font-size:12px;' +
      'color:var(--fg-0);z-index:60;display:none';
    document.body.appendChild(t);
  }
  t.textContent = msg;
  t.style.borderColor = isErr ? 'var(--state-error)' : 'var(--rule-strong)';
  t.style.display = 'block';
  clearTimeout(toast._t);
  toast._t = setTimeout(() => { t.style.display = 'none'; }, 4500);
}

/* ============================================================ */
/* History table                                                 */
/* ============================================================ */

function renderHistory() {
  const el = $('#history');
  if (!el) return;
  const rows = state.scope ? state.runs.filter(r => r.cam === state.scope) : state.runs;

  if (rows.length === 0) {
    el.innerHTML = `<div style="padding:var(--s-5);color:var(--fg-2);font-family:var(--font-sans);font-size:var(--t-sm)">no runs yet${state.scope ? ' for this camera' : ''}.</div>`;
    return;
  }

  el.innerHTML = `
    <table class="table">
      <thead>
        <tr>
          <th style="width:24px"></th>
          <th class="col-time">When</th>
          <th class="col-cam">Camera</th>
          <th>Profile</th>
          <th class="col-summary">Summary</th>
          <th class="col-tag">Tag</th>
          <th>Status</th>
          <th style="width:80px;text-align:right">Actions</th>
        </tr>
      </thead>
      <tbody>
        ${rows.map(r => {
          const sel = state.selectedRuns.has(r.id);
          const summary = r.status === 'error'
            ? `<span style="color:var(--state-error)">${escapeHtml(r.err || 'error')}</span>`
            : r.udp
              ? `${r.fwd} / ${r.rev} Mbps · UDP ${r.udp}`
              : `${r.fwd} fwd / ${r.rev} rev <span style="color:var(--fg-2)">Mbps</span>`;
          return `
            <tr data-run="${escapeHtml(r.id)}" class="${sel ? 'is-selected' : ''}">
              <td><span class="checkbox ${sel ? 'is-checked' : ''}" data-check="${escapeHtml(r.id)}"></span></td>
              <td class="col-time">${escapeHtml(r.t)}</td>
              <td class="col-cam">${escapeHtml(r.camName)}</td>
              <td>${escapeHtml(r.profile)}</td>
              <td class="col-summary">${summary}</td>
              <td class="col-tag">
                <span class="tag-inline" data-tag-edit="${escapeHtml(r.id)}" tabindex="0"
                      title="click to edit tag">${r.tag
                        ? escapeHtml(r.tag)
                        : '<span style="color:var(--fg-3)">— click to add tag</span>'}</span>
              </td>
              <td><span class="pill pill--${r.status}"><span class="pill__dot"></span>${r.status.toUpperCase()}</span></td>
              <td style="text-align:right">
                <button class="btn btn--ghost" data-act="open" data-run="${escapeHtml(r.id)}">Open</button>
              </td>
            </tr>
          `;
        }).join('')}
      </tbody>
    </table>
  `;

  el.querySelectorAll('[data-check]').forEach(cb => {
    cb.addEventListener('click', e => {
      e.stopPropagation();
      const id = cb.dataset.check;
      if (state.selectedRuns.has(id)) state.selectedRuns.delete(id);
      else if (state.selectedRuns.size < 2) state.selectedRuns.add(id);
      else {
        const first = state.selectedRuns.values().next().value;
        state.selectedRuns.delete(first);
        state.selectedRuns.add(id);
      }
      renderHistory();
      renderCompareBar();
    });
  });
  el.querySelectorAll('tbody tr').forEach(tr => {
    tr.addEventListener('click', e => {
      if (e.target.closest('[data-check]') || e.target.closest('[data-act]')) return;
      openDetail(tr.dataset.run);
    });
  });
  el.querySelectorAll('[data-act="open"]').forEach(b => {
    b.addEventListener('click', e => {
      e.stopPropagation();
      openDetail(b.dataset.run);
    });
  });

  // Inline tag editor: click → swap span for an <input type="text"> with the
  // datalist-backed suggestions; blur / Enter commits via PATCH; Esc reverts.
  el.querySelectorAll('[data-tag-edit]').forEach(span => {
    span.addEventListener('click', e => {
      e.stopPropagation();           // don't trigger the row → openDetail
      startInlineTagEdit(span, span.dataset.tagEdit);
    });
    span.addEventListener('keydown', e => {
      if (e.key === 'Enter' || e.key === ' ') {
        e.preventDefault();
        startInlineTagEdit(span, span.dataset.tagEdit);
      }
    });
  });
}

function startInlineTagEdit(span, runId) {
  if (span.querySelector('input')) return;  // already editing
  const r = state.runs.find(x => x.id === runId);
  const original = r?.tag || '';
  const input = document.createElement('input');
  input.type = 'text';
  input.className = 'tag-inline-input';
  input.value = original;
  input.setAttribute('list', 'tag-suggestions');
  input.setAttribute('autocomplete', 'off');

  span.innerHTML = '';
  span.appendChild(input);
  input.focus();
  input.select();

  let committed = false;
  const commit = async () => {
    if (committed) return;
    committed = true;
    const val = input.value.trim();
    if (val === original) {
      // unchanged — restore the read view without server hit
      restoreTagSpan(span, original);
      return;
    }
    try {
      await patchRun(runId, { tag: val });
      if (r) r.tag = val;
      restoreTagSpan(span, val);
      toast(`tag saved · ${runId.split('/')[0]}`);
      // refresh the datalist so the new tag becomes a future suggestion
      refreshTagSuggestions();
    } catch (err) {
      restoreTagSpan(span, original);
      toast(`tag save failed: ${err.message}`, true);
    }
  };

  input.addEventListener('blur', commit);
  input.addEventListener('keydown', e => {
    if (e.key === 'Enter') { e.preventDefault(); input.blur(); }
    if (e.key === 'Escape') {
      committed = true;
      restoreTagSpan(span, original);
    }
  });
}

function restoreTagSpan(span, value) {
  span.innerHTML = value
    ? escapeHtml(value)
    : '<span style="color:var(--fg-3)">— click to add tag</span>';
}

function renderCompareBar() {
  const bar = $('#compare-bar');
  if (!bar) return;
  const count = state.selectedRuns.size;
  bar.classList.toggle('is-visible', count > 0);
  $('#compare-count').textContent = count;
  $('#compare-btn').disabled = count !== 2;
}

/* ============================================================ */
/* Tag suggestions datalist                                      */
/* ============================================================ */

/** Rebuild the <datalist id="tag-suggestions"> from existing tags + defaults. */
function refreshTagSuggestions() {
  const dl = $('#tag-suggestions');
  if (!dl) return;
  const tags = new Map();   // tag → frequency
  for (const r of state.runs) {
    if (!r.tag) continue;
    tags.set(r.tag, (tags.get(r.tag) || 0) + 1);
  }
  for (const def of DEFAULT_TAG_SUGGESTIONS) {
    if (!tags.has(def)) tags.set(def, 0);
  }
  // Sort by frequency desc, then alpha; surface most-used first.
  const ordered = [...tags.entries()]
    .sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]))
    .map(([t]) => t);
  dl.innerHTML = ordered.map(t => `<option value="${escapeHtml(t)}"></option>`).join('');
}

/* ============================================================ */
/* Crumbs                                                        */
/* ============================================================ */

function renderCrumbs() {
  const el = $('#crumbs');
  if (!el) return;
  const parts = [];
  parts.push(`<button data-go="dashboard">Dashboard</button>`);
  if (state.scope) {
    const c = state.cameras.find(c => c.id === state.scope);
    parts.push(`<span class="crumbs__sep">/</span>`);
    parts.push(`<span class="crumbs__chip">Showing only: ${escapeHtml(c?.name || state.scope)}<span class="crumbs__chip-x" data-clear-scope>×</span></span>`);
  }
  if (state.view === 'detail') {
    const r = state.runs.find(r => r.id === state.detailRunId);
    parts.push(`<span class="crumbs__sep">/</span>`);
    parts.push(`<span>Run · <span class="mono" style="color:var(--fg-0)">${escapeHtml(r?.t || state.detailRunId)}</span></span>`);
  }
  if (state.view === 'compare') {
    parts.push(`<span class="crumbs__sep">/</span>`);
    parts.push(`<span>Compare · <span class="mono" style="color:var(--fg-0)">2 runs</span></span>`);
  }
  if (state.view === 'settings') {
    parts.push(`<span class="crumbs__sep">/</span>`);
    parts.push(`<span>Settings</span>`);
  }
  el.innerHTML = parts.join(' ');
  el.querySelector('[data-go="dashboard"]')?.addEventListener('click', () => {
    state.view = 'dashboard'; render();
  });
  el.querySelector('[data-clear-scope]')?.addEventListener('click', e => {
    e.stopPropagation();
    state.scope = null; render();
  });
}

/* ============================================================ */
/* Run detail                                                    */
/* ============================================================ */

async function openDetail(id) {
  state.detailRunId = id;
  state.view = 'detail';
  $('#detail-head').innerHTML = `<div style="padding:var(--s-5);color:var(--fg-2);font-family:var(--font-mono);font-size:12px">loading…</div>`;
  $('#detail-legs').innerHTML = '';
  $('#detail-json-body').innerHTML = '';
  render();
  try {
    await loadRunDetail(id);
    renderDetail();
  } catch (err) {
    $('#detail-head').innerHTML = `<div style="padding:var(--s-5);color:var(--state-error);font-family:var(--font-mono);font-size:12px">failed to load run: ${escapeHtml(err.message)}</div>`;
  }
}

function renderDetail() {
  const detail = state.runDetail;
  if (!detail) return;
  const r = detail.run;
  const id = detail.id;
  const summary = r.summary || {};

  const fwdSum = summary.tcp_forward;
  const revSum = summary.tcp_reverse;

  const status = r.errors && r.errors.length
    ? (r.errors[0]?.toLowerCase().includes('aborted') ? 'aborted' : 'error')
    : 'done';

  const tStarted = r.generated_at ? fmtTimestamp(r.generated_at) : '—';
  const totalDurS = (r.legs || []).reduce((acc, leg) => {
    const sec = leg.client?.json?.end?.sum_received?.seconds
              ?? leg.client?.json?.end?.sum?.seconds
              ?? leg.client?.json?.end?.sum_sent?.seconds
              ?? 0;
    return acc + (sec || 0);
  }, 0);
  const dur = totalDurS > 0 ? `${totalDurS.toFixed(1)}s` : '—';
  const exit = r.errors?.length ?? 0;

  $('#detail-head').innerHTML = `
    <div class="detail-meta">
      <h1 class="detail-title">${escapeHtml(detail.device_name)} · ${escapeHtml(r.profile_name || r.profile_id || '—')}</h1>
      <div class="detail-meta__row">
        <span>started</span><strong>${tStarted}</strong>
        <span style="margin-left:var(--s-3)">duration</span><strong>${dur}</strong>
        <span style="margin-left:var(--s-3)">errors</span><strong>${exit}</strong>
        <span style="margin-left:var(--s-3)">id</span><strong>${escapeHtml(id)}</strong>
      </div>
      <div class="detail-meta__row" style="align-items:center">
        <span>tag</span>
        <input class="editable editable--tag" type="text"
               data-field="tag"
               list="tag-suggestions"
               placeholder="(no tag — start typing for suggestions)"
               value="${escapeHtml(r.tag || '')}"
               autocomplete="off" />
      </div>
      <span class="editable editable--note" contenteditable="true" data-field="notes">${escapeHtml(r.notes || '')}</span>
    </div>
    <div class="detail-actions">
      <span class="pill pill--${status}"><span class="pill__dot"></span>${status.toUpperCase()}</span>
      <div style="display:flex;gap:var(--s-2);flex-wrap:wrap;justify-content:flex-end">
        <button class="btn" id="detail-pcap" title="Trigger a packet capture on the camera (asks for duration; bundle includes server report — can be hundreds of MB and take minutes)">Capture pcap</button>
        <button class="btn" id="detail-export-json">Export JSON</button>
        <button class="btn" id="detail-export-md">Export Markdown</button>
        <button class="btn" id="detail-copy">Copy</button>
      </div>
    </div>
  `;

  // Editable handlers (blur to commit) — supports BOTH <input> (tag, with
  // datalist) and contenteditable (notes).
  $$('#detail-head [data-field]').forEach(node => {
    const field = node.dataset.field;
    const isInput = node.tagName === 'INPUT';
    const getValue = () => isInput ? node.value : node.textContent;
    const setValue = (v) => { if (isInput) node.value = v; else node.textContent = v; };
    let original = getValue();
    node.addEventListener('focus', () => { original = getValue(); });
    node.addEventListener('blur', async () => {
      const value = getValue().trim();
      if (value === original.trim()) return;
      try {
        await patchRun(id, { [field]: value });
        toast(`${field} saved`);
        // refresh state so other surfaces (history table tag column,
        // tag-suggestions datalist) see the new value
        loadDevicesAndRuns().catch(() => {});
      } catch (err) {
        setValue(original);
        toast(`save failed: ${err.message}`, true);
      }
    });
    node.addEventListener('keydown', e => {
      if (e.key === 'Enter' && field === 'tag') { e.preventDefault(); node.blur(); }
      if (e.key === 'Escape') { setValue(original); node.blur(); }
    });
  });

  $('#detail-export-json').addEventListener('click', () => {
    const blob = new Blob([JSON.stringify(r, null, 2)], { type: 'application/json' });
    const url  = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url; a.download = `axperf-${id.replace('/', '-')}.json`; a.click();
    URL.revokeObjectURL(url);
  });
  $('#detail-export-md').addEventListener('click', () => {
    const md = renderRunMarkdown(detail);
    const blob = new Blob([md], { type: 'text/markdown' });
    const url  = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url; a.download = `axperf-${id.replace('/', '-')}.md`; a.click();
    URL.revokeObjectURL(url);
  });
  $('#detail-copy').addEventListener('click', async () => {
    try {
      await navigator.clipboard.writeText(JSON.stringify(r, null, 2));
      toast('JSON copied to clipboard');
    } catch {
      toast('clipboard write failed', true);
    }
  });

  // Capture pcap from the camera as a "live fire" reference.  Hits the
  // camera's built-in /axis-cgi/debug/debug.tgz?cmd=pcapdump=N endpoint via
  // our server proxy and offers the result as a download.
  //
  // Note on duration: the camera's debug.tgz includes ALL capture data plus a
  // server report.  On a busy multi-camera LAN we observed ~400 MB for a
  // 5-second capture, taking 3-5 minutes to download over HTTPS.  Default
  // here is 10 s — long enough to be useful, short enough that the wait is
  // bounded.  User can extend with the prompt.
  $('#detail-pcap').addEventListener('click', async () => {
    const btn=$('#detail-pcap');btn.disabled=true;
    try {
      const seconds=Number(prompt('Capture seconds (5–60), max 512 MiB.','10'));
      if(!seconds) return;
      let job=await api('POST',`/api/devices/${encodeURIComponent(detail.device_id)}/pcap?seconds=${seconds}`);
      while(job.state==='running') {btn.textContent=`Capturing / downloading ${Math.round(job.bytes/1048576)} MiB…`;await sleep(1500);job=await api('GET',`/api/captures/${job.id}`);}
      if(job.state!=='done') throw new Error(job.error || 'Capture failed');
      const link=document.createElement('a');link.href=`/api/captures/${job.id}/download`;link.download='';link.click();
    }catch(err){toast(err.message,true);}finally{btn.disabled=false;btn.textContent='Capture pcap';}
  });

  $('#detail-legs').innerHTML = legs.map(L => `
    <div class="leg">
      <div class="leg__name">${escapeHtml(L.kind)}<strong>${escapeHtml(L.dir)}</strong></div>
      <div class="leg__numbers">
        <div class="leg__metric">
          <span class="leg__metric-label">throughput</span>
          <span class="leg__metric-value">${L.primary != null ? (L.primary < 100 ? L.primary.toFixed(2) : Math.round(L.primary)) : '—'}<span class="leg__metric-unit"> ${L.unit}</span></span>
        </div>
        ${L.retransmits != null ? `
        <div class="leg__metric">
          <span class="leg__metric-label">retransmits</span>
          <span class="leg__metric-value leg__metric-value--sm" ${L.retransmits > 100 ? 'style="color:var(--state-regress)"' : ''}>${L.retransmits.toLocaleString()}</span>
        </div>` : ''}
        ${L.jitter != null ? `
        <div class="leg__metric">
          <span class="leg__metric-label">jitter</span>
          <span class="leg__metric-value leg__metric-value--sm">${L.jitter.toFixed(2)}<span class="leg__metric-unit"> ms</span></span>
        </div>` : ''}
        ${L.loss != null ? `
        <div class="leg__metric">
          <span class="leg__metric-label">loss</span>
          <span class="leg__metric-value leg__metric-value--sm">${L.loss}<span class="leg__metric-unit"> %</span></span>
        </div>` : ''}
        ${L.duration != null ? `
        <div class="leg__metric">
          <span class="leg__metric-label">duration</span>
          <span class="leg__metric-value leg__metric-value--sm">${L.duration.toFixed(1)}s</span>
        </div>` : ''}
      </div>
      <div class="leg__spark">${renderSpark(L.spark, 200, 56, L.regression)}</div>
    </div>
  `).join('') || `<div style="padding:var(--s-5);color:var(--fg-2);font-family:var(--font-sans);font-size:var(--t-sm)">no legs in this run</div>`;

  // JSON viewer
  const jsonText = JSON.stringify(r, null, 2);
  const hl = jsonText
    .replace(/&/g, '&amp;').replace(/</g, '&lt;')
    .replace(/("(?:\\.|[^"\\])*")(\s*:)/g, '<span class="k">$1</span>$2')
    .replace(/:\s*("(?:\\.|[^"\\])*")/g, ': <span class="s">$1</span>')
    .replace(/:\s*(-?\d+\.?\d*(?:e[+-]?\d+)?)/gi, ': <span class="n">$1</span>')
    .replace(/:\s*(true|false|null)/g, ': <span class="b">$1</span>');

  $('#detail-json-body').innerHTML = hl;
  $('#detail-json-meta').textContent = `${jsonText.length.toLocaleString()} bytes · iperf 3.22`;
}

/**
 * Reshape one of our LegRecord objects (which embeds the iperf3 -J output as
 * client.json) into the per-row view-model the leg layout consumes.
 */
function buildLegView(leg) {
  const name = leg.name || 'leg';
  const dir = (leg.client?.argv || []).includes('-R') ? 'camera → Windows' : 'Windows → camera';
  const kind = name.startsWith('udp') ? 'UDP' : 'TCP';
  const j = leg.client?.json;
  const end = j?.end;

  const bwSrc = end?.sum_received || end?.sum;
  const sentSrc = end?.sum_sent;

  const bps = bwSrc?.bits_per_second;
  let primary = null, unit = 'Mbps';
  if (bps != null) {
    const m = bps / 1e6;
    if (m < 100 && kind === 'UDP') { primary = m; unit = 'Mbps'; }
    else if (m >= 1000) { primary = m / 1000; unit = 'Gbps'; }
    else { primary = m; unit = 'Mbps'; }
  }

  const retransmits = sentSrc?.retransmits ?? null;
  const jitter      = bwSrc?.jitter_ms ?? null;
  const loss        = bwSrc?.lost_percent ?? null;
  const duration    = bwSrc?.seconds ?? null;

  const spark = (j?.intervals || []).map(iv => {
    const v = iv.sum?.bits_per_second ?? iv.sum_received?.bits_per_second;
    return { v: v != null ? v / 1e6 : 0 };
  });

  const regression = retransmits != null && retransmits > 100;

  return { name, kind, dir, primary, unit, retransmits, jitter, loss, duration, spark, regression };
}

function renderRunMarkdown(detail) {
  const r = detail.run;
  const lines = [
    `# axperf run · ${escapeHtml(detail.device_name)}`,
    ``,
    `- id: \`${detail.id}\``,
    `- started: ${r.generated_at}`,
    `- profile: ${r.profile_name || r.profile_id}`,
    `- tag: ${r.tag || '—'}`,
    `- notes: ${r.notes || '—'}`,
    `- errors: ${r.errors?.length || 0}`,
    ``,
    `## Summary`,
    ``,
  ];
  for (const [name, sum] of Object.entries(r.summary || {})) {
    const bps = sum?.bits_per_sec;
    const mbps = bps == null ? '—' : `${(bps / 1e6).toFixed(2)} Mbps`;
    lines.push(`- **${name}**: ${mbps}` +
      (sum?.retransmits != null ? `  (retransmits=${sum.retransmits})` : '') +
      (sum?.jitter_ms != null ? `  (jitter=${sum.jitter_ms.toFixed(2)} ms)` : '') +
      (sum?.lost_percent != null ? `  (lost=${sum.lost_percent}%)` : ''));
  }
  if (r.errors?.length) {
    lines.push('', '## Errors', '');
    for (const e of r.errors) lines.push(`- ${e}`);
  }
  return lines.join('\n');
}

/* ============================================================ */
/* Compare view                                                  */
/* ============================================================ */

async function openCompare(idA, idB) {
  state.view = 'compare';
  state.compareIds = [idA, idB];
  $('#cmp-head').innerHTML = `<div style="padding:var(--s-5);color:var(--fg-2);font-family:var(--font-mono);font-size:12px">loading both runs…</div>`;
  $('#cmp-body').innerHTML = '';
  render();

  try {
    const [a, b] = await Promise.all([
      loadRunDetailById(idA),
      loadRunDetailById(idB),
    ]);
    renderCompare(a, b);
  } catch (err) {
    $('#cmp-head').innerHTML =
      `<div style="padding:var(--s-5);color:var(--state-error);font-family:var(--font-mono);font-size:12px">failed to load: ${escapeHtml(err.message)}</div>`;
  }
}

async function loadRunDetailById(id) {
  const [deviceId, file] = id.split('/');
  return api('GET', `/api/runs/${encodeURIComponent(deviceId)}/${encodeURIComponent(file)}`);
}

function renderCompare(a, b) {
  $('#cmp-head').innerHTML = `
    <div class="cmp-side">
      <span class="cmp-side__label">A · earlier</span>
      <h2 class="cmp-side__title">${escapeHtml(a.device_name)} · ${escapeHtml(a.run.profile_name || a.run.profile_id || '?')}</h2>
      <span class="cmp-side__meta">started <strong>${escapeHtml(fmtTimestamp(a.run.generated_at))}</strong></span>
      <span class="cmp-side__tag">tag: ${a.run.tag ? escapeHtml(a.run.tag) : '<span style="color:var(--fg-3)">—</span>'}</span>
    </div>
    <div class="cmp-side cmp-side--b">
      <span class="cmp-side__label">B · later</span>
      <h2 class="cmp-side__title">${escapeHtml(b.device_name)} · ${escapeHtml(b.run.profile_name || b.run.profile_id || '?')}</h2>
      <span class="cmp-side__meta">started <strong>${escapeHtml(fmtTimestamp(b.run.generated_at))}</strong></span>
      <span class="cmp-side__tag">tag: ${b.run.tag ? escapeHtml(b.run.tag) : '<span style="color:var(--fg-3)">—</span>'}</span>
    </div>
  `;

  // Determine A vs B order by time (older = A).
  const aIsOlder = new Date(a.run.generated_at) <= new Date(b.run.generated_at);
  const olderRun  = aIsOlder ? a.run : b.run;
  const newerRun  = aIsOlder ? b.run : a.run;

  // Union of leg names from both runs.
  const legNames = new Set([
    ...Object.keys(olderRun.summary || {}),
    ...Object.keys(newerRun.summary || {}),
  ]);

  // Sort with TCP first, then UDP, then alphabetical.
  const ordered = [...legNames].sort((x, y) => {
    const rank = n => n.startsWith('tcp_') ? 0 : n.startsWith('udp_') ? 1 : 2;
    const r = rank(x) - rank(y);
    return r !== 0 ? r : x.localeCompare(y);
  });

  const legHtml = ordered.map(name => {
    const sumA = olderRun.summary?.[name];
    const sumB = newerRun.summary?.[name];
    return renderCmpLeg(name, sumA, sumB);
  }).join('');

  $('#cmp-body').innerHTML = legHtml || `
    <div style="padding:var(--s-5);color:var(--fg-2);font-family:var(--font-sans);font-size:var(--t-sm)">
      no overlapping legs to compare
    </div>`;
}

function renderCmpLeg(legName, a, b) {
  const kind = legName.startsWith('udp_') ? 'UDP' : 'TCP';
  const display = legName.replace(/^tcp_|^udp_/, '');

  // Each row: metric, A val, B val, delta
  const rows = [
    cmpRow('throughput', a?.bits_per_sec, b?.bits_per_sec,
           formatMbps, /*isHigherBetter*/ true,  /*tolerancePct*/ 5),
    cmpRow('retransmits', a?.retransmits, b?.retransmits,
           v => v == null ? null : v.toLocaleString(),
           /*isHigherBetter*/ false, /*tolerancePct*/ 0, /*absTolerance*/ 100),
    cmpRow('jitter', a?.jitter_ms, b?.jitter_ms,
           v => v == null ? null : `${v.toFixed(2)} ms`,
           /*isHigherBetter*/ false, /*tolerancePct*/ 25),
    cmpRow('lost %', a?.lost_percent, b?.lost_percent,
           v => v == null ? null : `${v}%`,
           /*isHigherBetter*/ false, /*tolerancePct*/ 0, /*absTolerance*/ 0.5),
    cmpRow('duration', a?.seconds, b?.seconds,
           v => v == null ? null : `${v.toFixed(2)} s`,
           /*isHigherBetter*/ null, /*tolerancePct*/ 999), // never highlight duration deltas
  ];

  // Filter rows where BOTH values are null/undefined (not measured for this leg).
  const visibleRows = rows.filter(r => r.aRaw != null || r.bRaw != null);

  if (visibleRows.length === 0) return '';

  const anyRegress = visibleRows.some(r => r.cls === 'cmp-delta--down');
  const anyImprove = visibleRows.some(r => r.cls === 'cmp-delta--up');

  return `
    <div class="cmp-leg">
      <div class="cmp-leg__name">${kind}<strong>${escapeHtml(display)}</strong></div>
      <table class="cmp-table">
        <thead>
          <tr>
            <th>metric</th>
            <th>A · earlier</th>
            <th>B · later</th>
            <th>delta</th>
          </tr>
        </thead>
        <tbody>
          ${visibleRows.map(r => `
            <tr class="${r.cls === 'cmp-delta--down' && anyRegress ? 'cmp-row--regress'
                       : r.cls === 'cmp-delta--up' && anyImprove   ? 'cmp-row--improve' : ''}">
              <td class="cmp-metric">${r.metric}</td>
              <td class="cmp-val">${r.aDisplay ?? '—'}</td>
              <td class="cmp-val">${r.bDisplay ?? '—'}</td>
              <td class="cmp-delta ${r.cls}">${r.deltaDisplay}</td>
            </tr>
          `).join('')}
        </tbody>
      </table>
    </div>
  `;
}

/**
 * Build a row view-model.  Returns the formatted A/B values, the delta text
 * (signed, including unit) and a CSS class indicating
 * regression/improvement/flat.
 */
function cmpRow(metric, aRaw, bRaw, fmt, isHigherBetter, tolerancePct, absTolerance) {
  // For throughput, fmt expects bps; we pass bps in.  But internally we compare
  // bps too.  Other metrics already in their "natural" unit.
  const aDisplay = aRaw != null ? fmt(aRaw) : null;
  const bDisplay = bRaw != null ? fmt(bRaw) : null;
  let deltaDisplay = '—';
  let cls = 'cmp-delta--flat';

  if (aRaw != null && bRaw != null) {
    const d = bRaw - aRaw;
    const pct = aRaw === 0 ? 0 : (d / Math.abs(aRaw)) * 100;
    const sign = d > 0 ? '+' : (d < 0 ? '' : '±');

    // Format the delta in the same unit as the values.  For throughput
    // (bps), report Mbps.
    let deltaText;
    if (metric === 'throughput') {
      deltaText = `${sign}${(d / 1e6).toFixed(1)} Mbps (${pct >= 0 ? '+' : ''}${pct.toFixed(1)}%)`;
    } else {
      deltaText = `${sign}${typeof d === 'number' && !Number.isInteger(d) ? d.toFixed(2) : d}`;
    }

    // Determine flat / improve / regress.
    const within = absTolerance != null
        ? Math.abs(d) <= absTolerance
        : Math.abs(pct) <= tolerancePct;

    if (within || isHigherBetter == null) {
      cls = 'cmp-delta--flat';
    } else if ((d > 0 && isHigherBetter) || (d < 0 && !isHigherBetter)) {
      cls = 'cmp-delta--up';
      deltaText = '△ ' + deltaText;
    } else {
      cls = 'cmp-delta--down';
      deltaText = '▽ ' + deltaText;
    }
    deltaDisplay = deltaText;
  } else if (aRaw != null || bRaw != null) {
    deltaDisplay = '—';
  }

  return { metric, aRaw, bRaw, aDisplay, bDisplay, deltaDisplay, cls };
}

function formatMbps(bps) {
  if (bps == null) return null;
  const m = bps / 1e6;
  if (m >= 1000) return `${(m / 1000).toFixed(2)} Gbps`;
  return `${m < 100 ? m.toFixed(2) : Math.round(m)} Mbps`;
}

/* ============================================================ */
/* Settings page                                                 */
/* ============================================================ */

let settingsLastLoaded = null;  // baseline used by Revert

async function openSettingsView() {
  state.view = 'settings';
  render();
  $('#settings-status').textContent = '';
  $('#set-err').textContent = '';
  try {
    const data = await api('GET', '/api/settings');
    settingsLastLoaded = data.current;
    $('#set-port').value     = data.current.default_iperf_port;
    $('#set-bitrate').value  = data.current.default_udp_bitrate;
    $('#set-profile').value  = data.current.default_profile_id;
    $('#set-out').value      = data.current.default_output_dir || '';
    $('#set-trust-all').checked = !!data.current.trust_all_device_certs;
    $('#set-path-registry').textContent = data.registry_path;
    $('#set-path-history').textContent  = data.history_path;
    $('#set-path-bin').textContent      = data.bin_path;
  } catch (err) {
    $('#set-err').textContent = `failed to load: ${escapeHtml(err.message)}`;
  }
  await renderProfilesList();
}

/* ============================================================ */
/* Custom test-plan editor                                       */
/* ============================================================ */

let allProfilesCache = [];

async function renderProfilesList() {
  const list = $('#profiles-list');
  if (!list) return;
  try {
    allProfilesCache = await api('GET', '/api/profiles');
  } catch (err) {
    list.innerHTML = `<div class="modal__empty" style="color:var(--state-error)">failed to load: ${escapeHtml(err.message)}</div>`;
    return;
  }
  if (allProfilesCache.length === 0) {
    list.innerHTML = `<div class="modal__empty">no profiles</div>`;
    return;
  }
  list.innerHTML = allProfilesCache.map(p => {
    const tag = p.is_custom
      ? `<span class="profile-tag profile-tag--custom">custom</span>`
      : `<span class="profile-tag">built-in</span>`;
    const legs = p.legs.map(l =>
      `${l.kind}${l.reverse ? '-R' : ''}/${l.duration_s}s${l.parallel > 1 ? '×' + l.parallel : ''}${l.bitrate ? '@' + l.bitrate : ''}`
    ).join(' · ');
    const actions = p.is_custom
      ? `<button class="btn btn--ghost" data-profile-edit="${escapeHtml(p.id)}">Edit</button>
         <button class="btn btn--danger" data-profile-del="${escapeHtml(p.id)}">Remove</button>`
      : `<span class="profile-row__id">${escapeHtml(p.id)}</span>`;
    return `
      <div class="profile-row">
        <div class="profile-row__main">
          <div class="profile-row__name">${tag}<span>${escapeHtml(p.name)}</span><span class="profile-row__id">${escapeHtml(p.id)}</span></div>
          <div class="profile-row__desc">${escapeHtml(p.description || '')}</div>
          <div class="profile-row__legs">${escapeHtml(legs)}</div>
        </div>
        <div></div>
        <div style="display:flex;gap:var(--s-2)">${actions}</div>
      </div>
    `;
  }).join('');

  list.querySelectorAll('[data-profile-edit]').forEach(b => {
    b.addEventListener('click', () => openProfileEditor(b.dataset.profileEdit));
  });
  list.querySelectorAll('[data-profile-del]').forEach(b => {
    b.addEventListener('click', async () => {
      if (!confirm(`Remove custom profile "${b.dataset.profileDel}"?`)) return;
      try {
        await api('DELETE', `/api/profiles/${encodeURIComponent(b.dataset.profileDel)}`);
        toast('profile removed');
        await renderProfilesList();
      } catch (err) { toast(err.message, true); }
    });
  });
}

function openProfileEditor(existingId = null) {
  const target = existingId
    ? allProfilesCache.find(p => p.id === existingId && p.is_custom)
    : null;

  $('#profile-modal-title').textContent = target ? `Edit "${target.name}"` : 'New custom profile';
  $('#profile-id').value   = target?.id || '';
  $('#profile-id').disabled = !!target;  // id is the primary key; don't allow rename mid-edit
  $('#profile-name').value = target?.name || '';
  $('#profile-desc').value = target?.description || '';
  $('#profile-err').textContent = '';

  // Render legs (or one blank starter row).
  const legs = target?.legs?.length ? target.legs : [{
    name: 'tcp_forward', kind: 'tcp', duration_s: 10, parallel: 1, reverse: false, bitrate: null,
  }];
  renderProfileLegs(legs);

  $('#profile-modal').hidden = false;
  setTimeout(() => { (target ? $('#profile-name') : $('#profile-id')).focus(); }, 0);
}

function renderProfileLegs(legs) {
  const root = $('#legs-edit');
  root.innerHTML = legs.map((l, i) => `
    <div class="leg-edit" data-leg-i="${i}">
      <label class="field"><span class="field__label">Name</span>
        <input class="input" data-leg-field="name" value="${escapeHtml(l.name || '')}" placeholder="leg name" />
      </label>
      <label class="field"><span class="field__label">Kind</span>
        <select class="input" data-leg-field="kind">
          <option value="tcp" ${l.kind === 'tcp' ? 'selected' : ''}>TCP</option>
          <option value="udp" ${l.kind === 'udp' ? 'selected' : ''}>UDP</option>
        </select>
      </label>
      <label class="field"><span class="field__label">Dur (s)</span>
        <input class="input" type="number" min="1" max="600" data-leg-field="duration_s" value="${l.duration_s ?? 10}" />
      </label>
      <label class="field"><span class="field__label">Parallel</span>
        <input class="input" type="number" min="1" max="16" data-leg-field="parallel" value="${l.parallel ?? 1}" />
      </label>
      <label class="check" style="grid-column:5/6">
        <input type="checkbox" data-leg-field="reverse" ${l.reverse ? 'checked' : ''} />
        <span>reverse (-R)</span>
      </label>
      <label class="field"><span class="field__label">Bitrate (UDP)</span>
        <input class="input" data-leg-field="bitrate" value="${escapeHtml(l.bitrate || '')}" placeholder="8M" />
      </label>
      <button class="leg-edit__remove" data-leg-remove="${i}" title="Remove">×</button>
    </div>
  `).join('');
  root.querySelectorAll('[data-leg-remove]').forEach(b => {
    b.addEventListener('click', () => {
      const current = collectProfileLegs();
      const idx = parseInt(b.dataset.legRemove, 10);
      current.splice(idx, 1);
      renderProfileLegs(current.length ? current : [defaultLeg()]);
    });
  });
}

function collectProfileLegs() {
  return $$('#legs-edit .leg-edit').map(row => {
    const get = (k) => row.querySelector(`[data-leg-field="${k}"]`);
    return {
      name:       get('name').value.trim(),
      kind:       get('kind').value,
      duration_s: parseInt(get('duration_s').value, 10) || 10,
      parallel:   parseInt(get('parallel').value, 10) || 1,
      reverse:    get('reverse').checked,
      bitrate:    get('bitrate').value.trim() || null,
    };
  });
}

function defaultLeg() {
  return { name: 'tcp_forward', kind: 'tcp', duration_s: 10, parallel: 1, reverse: false, bitrate: null };
}

function camelKindToServer(legs) {
  // The C# enum is { Tcp, Udp } (capitalized).  The server's Newtonsoft/STJ
  // converter on a string-typed enum field accepts both 'tcp' and 'Tcp', but
  // be explicit: send the capitalized form so JsonStringEnumConverter is happy
  // even with the strictest casing setting.
  return legs.map(l => ({ ...l, kind: l.kind === 'udp' ? 'Udp' : 'Tcp' }));
}

document.addEventListener('DOMContentLoaded', () => {
  $('#profile-new')?.addEventListener('click', () => openProfileEditor(null));
  $('#profile-add-leg')?.addEventListener('click', () => {
    const current = collectProfileLegs();
    current.push(defaultLeg());
    renderProfileLegs(current);
  });
  $('#profile-save')?.addEventListener('click', async () => {
    const id   = $('#profile-id').value.trim();
    const name = $('#profile-name').value.trim();
    const desc = $('#profile-desc').value.trim() || null;
    if (!id || !/^[a-z0-9_\-]+$/i.test(id)) {
      $('#profile-err').textContent = 'id must be a-z, 0-9, hyphen or underscore';
      return;
    }
    const legs = collectProfileLegs();
    if (legs.length === 0) { $('#profile-err').textContent = 'add at least one leg'; return; }

    $('#profile-err').textContent = '';
    $('#profile-save').disabled = true;
    try {
      const body = { id, name: name || id, description: desc, legs: camelKindToServer(legs) };
      // PUT if editing (id input is disabled); POST if new
      const editing = $('#profile-id').disabled;
      if (editing) await api('PUT', `/api/profiles/${encodeURIComponent(id)}`, body);
      else         await api('POST', '/api/profiles', body);
      toast(`profile saved: ${escapeHtml(id)}`);
      $('#profile-modal').hidden = true;
      await renderProfilesList();
    } catch (err) {
      $('#profile-err').textContent = err.message;
    } finally {
      $('#profile-save').disabled = false;
    }
  });
});

function settingsCollect() {
  return {
    default_iperf_port:    parseInt($('#set-port').value, 10) || 5201,
    default_udp_bitrate:   $('#set-bitrate').value.trim() || '8M',
    default_profile_id:    $('#set-profile').value,
    default_output_dir:    $('#set-out').value.trim() || null,
    trust_all_device_certs: $('#set-trust-all').checked,
  };
}

async function saveSettings() {
  $('#set-err').textContent = '';
  $('#settings-status').textContent = '';
  $('#set-save').disabled = true;
  try {
    const saved = await api('PUT', '/api/settings', settingsCollect());
    settingsLastLoaded = saved;
    $('#settings-status').innerHTML = `saved · <strong>${escapeHtml(new Date().toLocaleTimeString())}</strong>`;
    toast('settings saved');
  } catch (err) {
    $('#set-err').textContent = err.message;
  } finally {
    $('#set-save').disabled = false;
  }
}

function revertSettings() {
  if (!settingsLastLoaded) return;
  $('#set-port').value     = settingsLastLoaded.default_iperf_port;
  $('#set-bitrate').value  = settingsLastLoaded.default_udp_bitrate;
  $('#set-profile').value  = settingsLastLoaded.default_profile_id;
  $('#set-out').value      = settingsLastLoaded.default_output_dir || '';
  $('#set-trust-all').checked = !!settingsLastLoaded.trust_all_device_certs;
  $('#set-err').textContent = '';
  $('#settings-status').textContent = 'reverted to last-saved';
}

/* ============================================================ */
/* Tweaks panel                                                  */
/* ============================================================ */

const ACCENT_OPTIONS = [
  { id: 'lumen',  name: '#D8E84A', dim: '#8B9528' },
  { id: 'ember',  name: '#E07A4A', dim: '#8C4520' },
  { id: 'cyan',   name: '#5AD3D8', dim: '#287077' },
  { id: 'amber',  name: '#E8A94A', dim: '#946422' },
  { id: 'violet', name: '#B07AE0', dim: '#6E408F' },
  { id: 'green',  name: '#7AE093', dim: '#3F7C4D' },
];

const tweaks = { accent: 'lumen', density: 'normal' };

function applyTweaks() {
  const root = document.documentElement;
  const a = ACCENT_OPTIONS.find(o => o.id === tweaks.accent);
  root.style.setProperty('--accent', a.name);
  root.style.setProperty('--accent-dim', a.dim);
  root.style.setProperty('--state-running', a.name);
  document.body.classList.toggle('is-dense', tweaks.density === 'dense');
  document.body.classList.toggle('is-roomy', tweaks.density === 'roomy');
}

function renderTweaks() {
  const swatches = $('#tweak-swatches');
  swatches.innerHTML = ACCENT_OPTIONS.map(o =>
    `<button class="tweak-swatch ${tweaks.accent === o.id ? 'is-active' : ''}" data-accent="${o.id}" style="background:${o.name}" title="${o.id}"></button>`
  ).join('');
  swatches.querySelectorAll('[data-accent]').forEach(b => {
    b.addEventListener('click', () => {
      tweaks.accent = b.dataset.accent;
      applyTweaks();
      renderTweaks();
      render();
    });
  });
  $$('#tweak-density button').forEach(b => {
    b.classList.toggle('is-active', b.dataset.density === tweaks.density);
    b.onclick = () => { tweaks.density = b.dataset.density; applyTweaks(); renderTweaks(); };
  });
}

/* ============================================================ */
/* Add Camera modal                                              */
/* ============================================================ */

const addModalState = { locked: false }; // 'locked' while a job is in flight

function openAddCameraModal() {
  $('#add-ip').value = '';
  $('#add-user').value = 'root';
  $('#add-pass').value = '';
  $('#add-name').value = '';
  $('#add-trust').checked = true;
  $('#add-install').checked = true;
  $('#add-progress').hidden = true;
  $('#add-progress-log').innerHTML = '';
  $('#add-progress-title').textContent = 'Working…';
  $('#add-submit').disabled = false;
  $('#add-cancel').disabled = false;
  addModalState.locked = false;
  $('#add-modal').hidden = false;
  setTimeout(() => $('#add-ip').focus(), 0);
}

function closeModal(id) {
  if (id === 'add-modal' && addModalState.locked) return; // guard during install
  $('#' + id).hidden = true;
}

async function submitAddCamera() {
  const ip   = $('#add-ip').value.trim();
  const user = $('#add-user').value.trim() || 'root';
  const pass = $('#add-pass').value;
  const name = $('#add-name').value.trim();
  const trust = $('#add-trust').checked;
  const inst  = $('#add-install').checked;
  if (!ip || !pass) return;

  $('#add-submit').disabled = true;
  $('#add-cancel').disabled = true;
  addModalState.locked = true;
  $('#add-progress').hidden = false;
  $('#add-progress-title').textContent = `Registering ${ip}…`;
  const log = $('#add-progress-log');
  log.innerHTML = `<li class="is-active">Submitting…</li>`;

  try {
    const accept = await api('POST', '/api/devices', {
      ip, password: pass, username: user,
      friendly_name: name || null,
      scheme: 'https',
      trust_self_signed_cert: trust,
      auto_install: inst,
    });
    if (!accept?.job_id) {
      log.innerHTML = `<li class="is-error">no job id returned</li>`;
      $('#add-cancel').disabled = false;
      addModalState.locked = false;
      return;
    }
    await pollAddJob(accept.job_id);
  } catch (err) {
    log.innerHTML = `<li class="is-error">submit failed: ${escapeHtml(err.message)}</li>`;
    $('#add-submit').disabled = false;
    $('#add-cancel').disabled = false;
    addModalState.locked = false;
  }
}

async function pollAddJob(jobId) {
  const log = $('#add-progress-log');
  let lastSeenLines = 0;

  while (true) {
    let job;
    try { job = await api('GET', `/api/jobs/${encodeURIComponent(jobId)}`); }
    catch (e) {
      log.innerHTML += `<li class="is-error">poll failed: ${escapeHtml(e.message)}</li>`;
      break;
    }
    // Render the log: every line a list item; mark the last "running" one as is-active.
    const lines = job.log || [];
    const errored = job.state === 'error' || lines.some(l => l.msg.startsWith('ERR:'));
    const html = lines.map((l, i) => {
      let cls = 'is-done';
      if (l.msg.startsWith('ERR:')) cls = 'is-error';
      else if (job.state === 'running' && i === lines.length - 1) cls = 'is-active';
      const text = l.msg.replace(/^ERR:\s*/, '');
      return `<li class="${cls}">${escapeHtml(text)}</li>`;
    }).join('');
    log.innerHTML = html || `<li class="is-active">Working…</li>`;
    lastSeenLines = lines.length;

    if (job.state === 'done' || job.state === 'error') {
      $('#add-progress-title').textContent = job.state === 'done'
        ? 'Done'
        : (job.result?.error || 'Failed');
      $('#add-cancel').textContent = 'Close';
      $('#add-cancel').disabled = false;
      $('#add-submit').disabled = false;
      $('#add-submit').textContent = 'Add another';
      addModalState.locked = false;
      // refresh dashboard data (registry now has the new device)
      loadDevicesAndRuns().then(render).catch(() => {});
      // single-shot: when "Add another" is clicked, reset; rebind on close
      $('#add-cancel').addEventListener('click', () => {
        $('#add-cancel').textContent = 'Cancel';
        $('#add-submit').textContent = 'Add camera';
      }, { once: true });
      return;
    }
    await sleep(700);
  }
}

function sleep(ms) { return new Promise(r => setTimeout(r, ms)); }
function escapeHtml(s) {
  return String(s ?? '').replace(/[&<>"]/g, c => ({ '&':'&amp;', '<':'&lt;', '>':'&gt;', '"':'&quot;' }[c]));
}

/* ============================================================ */
/* ··· menu actions                                              */
/* ============================================================ */

async function onCamMenuAction(action) {
  const camId = cammenuCamId;
  closeCamMenu();
  if (!camId) return;
  const cam = state.cameras.find(c => c.id === camId);

  if (action === 'remove') {
    if (!confirm(`Remove ${cam?.name || camId}?`)) return;
    try {
      await api('DELETE', `/api/devices/${encodeURIComponent(camId)}`);
      toast(`removed ${cam?.name || camId}`);
      await loadDevicesAndRuns();
      render();
    } catch (err) {
      toast(err.message, true);
    }
    return;
  }

  if (action === 'refresh') {
    try {
      await api('POST', `/api/devices/${encodeURIComponent(camId)}/refresh`);
      toast(`refreshed ${cam?.name || camId}`);
      await loadDevicesAndRuns();
      render();
    } catch (err) {
      toast(err.message, true);
    }
    return;
  }

  if (action === 'reinstall') {
    // Same path as the inline "Install / Reinstall" button.
    await triggerInstallFor(camId);
    return;
  }

  if (action === 'schedules') {
    openSchedulesModal(camId);
    return;
  }

  if (action === 'edit') {
    openEditModal(camId);
    return;
  }
}

/* ============================================================ */
/* Edit-credentials modal                                        */
/* ============================================================ */

let editModalState = { camId: null };

function openEditModal(camId) {
  const cam = state.cameras.find(c => c.id === camId);
  if (!cam) return;
  editModalState.camId = camId;
  $('#edit-modal-title').textContent = `Edit · ${cam.name}`;
  $('#edit-name').value  = cam.name || '';
  // Username is exposed in DeviceDto from /api/devices, but our cached
  // state.cameras object doesn't carry it.  Pull from the registry directly
  // so we round-trip the current value rather than always defaulting to 'root'.
  fetch('/api/devices', { credentials: 'same-origin' })
    .then(r => r.json())
    .then(arr => {
      const d = arr.find(x => x.id === camId);
      $('#edit-user').value = d?.username || 'root';
      $('#edit-trust').checked = !!(d?.trust_self_signed_cert);
    })
    .catch(() => {
      $('#edit-user').value = 'root';
      $('#edit-trust').checked = true;
    });
  $('#edit-pass').value = '';
  $('#edit-err').textContent = '';
  $('#edit-modal').hidden = false;
  setTimeout(() => $('#edit-name').focus(), 0);
}

document.addEventListener('DOMContentLoaded', () => {
  $('#edit-form')?.addEventListener('submit', async e => {
    e.preventDefault();
    const camId = editModalState.camId;
    if (!camId) return;
    const body = {
      friendly_name:        $('#edit-name').value.trim() || null,
      username:             $('#edit-user').value.trim() || null,
      password:             $('#edit-pass').value || null,  // empty = keep current
      trust_self_signed_cert: $('#edit-trust').checked,
    };
    $('#edit-err').textContent = '';
    $('#edit-save').disabled = true;
    try {
      await api('PATCH', `/api/devices/${encodeURIComponent(camId)}`, body);
      toast('credentials saved');
      $('#edit-modal').hidden = true;
      await loadDevicesAndRuns();
      render();
    } catch (err) {
      $('#edit-err').textContent = err.message;
    } finally {
      $('#edit-save').disabled = false;
    }
  });
});

/* ============================================================ */
/* Schedules modal                                               */
/* ============================================================ */

let schedModalState = { camId: null };

async function openSchedulesModal(camId) {
  const cam = state.cameras.find(c => c.id === camId);
  schedModalState.camId = camId;
  $('#sched-modal-title').textContent = `Schedules · ${cam?.name || camId}`;
  $('#sched-err').textContent = '';

  // Reset the form
  $('#sched-profile').value = 'quick';
  $('#sched-expr').value = '@hourly';
  $('#sched-custom-field').hidden = true;
  $('#sched-custom').value = '';
  $('#sched-add').disabled = false;

  await renderSchedList(camId);
  $('#sched-modal').hidden = false;
}

async function renderSchedList(camId) {
  let all = [];
  try { all = await api('GET', '/api/schedules'); }
  catch (err) {
    $('#sched-list').innerHTML =
      `<div class="modal__empty" style="color:var(--state-error)">failed to load: ${escapeHtml(err.message)}</div>`;
    return;
  }
  const mine = all.filter(s => s.device_id === camId);
  const target = $('#sched-list');
  if (mine.length === 0) {
    target.innerHTML = `<div class="modal__empty">no schedules for this camera yet.</div>`;
    return;
  }
  target.innerHTML = `
    <table class="table table--compact">
      <thead>
        <tr>
          <th>Profile</th>
          <th>When</th>
          <th>Created</th>
          <th style="text-align:right;width:80px">Actions</th>
        </tr>
      </thead>
      <tbody>
        ${mine.map(s => {
          const errLine = s.last_error
            ? `<div class="err-msg" style="margin-top:4px">${escapeHtml(s.last_error.split('\n')[0])}</div>`
            : '';
          return `
            <tr data-sched-id="${escapeHtml(s.id)}">
              <td>${escapeHtml(s.profile_id)}</td>
              <td>${escapeHtml(s.expression)}</td>
              <td>${escapeHtml(fmtTimestamp(s.created_utc))}${errLine}</td>
              <td style="text-align:right">
                <button class="btn btn--danger" data-sched-del="${escapeHtml(s.id)}">remove</button>
              </td>
            </tr>
          `;
        }).join('')}
      </tbody>
    </table>
  `;
  target.querySelectorAll('button[data-sched-del]').forEach(b => {
    b.addEventListener('click', async e => {
      e.stopPropagation();
      const id = b.dataset.schedDel;
      try {
        await api('DELETE', `/api/schedules/${encodeURIComponent(id)}`);
        toast('schedule removed');
        await renderSchedList(camId);
      } catch (err) {
        toast(err.message, true);
      }
    });
  });
}

document.addEventListener('DOMContentLoaded', () => {
  // Wire dropdown toggle of the custom-expression input.
  $('#sched-expr')?.addEventListener('change', () => {
    const isCustom = $('#sched-expr').value === '__custom__';
    $('#sched-custom-field').hidden = !isCustom;
    if (isCustom) setTimeout(() => $('#sched-custom').focus(), 0);
  });

  $('#sched-add')?.addEventListener('click', async () => {
    const camId = schedModalState.camId;
    if (!camId) return;
    const profile = $('#sched-profile').value;
    const exprSel = $('#sched-expr').value;
    const expression = exprSel === '__custom__' ? $('#sched-custom').value.trim() : exprSel;
    if (!expression) {
      $('#sched-err').textContent = 'expression required';
      return;
    }
    $('#sched-err').textContent = '';
    $('#sched-add').disabled = true;
    try {
      const r = await api('POST', '/api/schedules', {
        device_id:  camId,
        profile_id: profile,
        expression,
        enabled:    true,
      });
      if (r.last_error) {
        $('#sched-err').textContent = r.last_error.split('\n')[0];
      } else {
        toast(`schedule added: ${profile} · ${expression}`);
      }
      await renderSchedList(camId);
    } catch (err) {
      $('#sched-err').textContent = err.message;
    } finally {
      $('#sched-add').disabled = false;
    }
  });
});

/* ============================================================ */
/* Master render                                                 */
/* ============================================================ */

function render() {
  $('#view-dashboard').classList.toggle('is-active', state.view === 'dashboard');
  $('#view-detail').classList.toggle('is-active', state.view === 'detail');
  $('#view-compare').classList.toggle('is-active', state.view === 'compare');
  $('#view-settings').classList.toggle('is-active', state.view === 'settings');
  renderCrumbs();
  if (state.view === 'dashboard') {
    renderTimeline();
    renderCameras();
    renderHistory();
    renderCompareBar();
    $('#runstrip').classList.toggle('is-active', state.cameras.some(c => c.state === 'running'));
    const rows = state.scope ? state.runs.filter(r => r.cam === state.scope) : state.runs;
    $('#history-meta').innerHTML = `<strong>${rows.length}</strong> runs · scope: <strong>${escapeHtml(state.scope ? (state.cameras.find(c => c.id === state.scope)?.name || state.scope) : 'all cameras')}</strong>`;
    $('#chart-meta').innerHTML = `last <strong>14d</strong> · <strong>${state.scope ? 1 : state.cameras.length}</strong> camera${state.scope ? '' : 's'}`;
  }
}

/* ============================================================ */
/* Init                                                          */
/* ============================================================ */

document.addEventListener('DOMContentLoaded', async () => {
  $('#json-toggle').addEventListener('click', () => {
    $('#detail-json').classList.toggle('is-open');
  });
  $('#back-to-dash').addEventListener('click', () => { state.view = 'dashboard'; render(); });
  $('#tweaks-toggle').addEventListener('click', () => $('#tweaks-panel').classList.toggle('is-open'));
  $('#tweaks-close').addEventListener('click', () => $('#tweaks-panel').classList.remove('is-open'));
  $('#open-detail-demo').addEventListener('click', () => {
    if (state.runs.length === 0) { toast('no runs yet'); return; }
    openDetail(state.runs[0].id);
  });
  $('#search').addEventListener('input', e => {
    const q = e.target.value.toLowerCase();
    $$('.cam').forEach(card => {
      const txt = card.textContent.toLowerCase();
      card.style.opacity = (!q || txt.includes(q)) ? '1' : '0.25';
    });
  });
  $('#compare-clear').addEventListener('click', () => {
    state.selectedRuns.clear(); render();
  });
  $('#compare-btn').addEventListener('click', () => {
    if (state.selectedRuns.size !== 2) return;
    const [a, b] = [...state.selectedRuns];
    openCompare(a, b);
  });
  $('#back-from-compare').addEventListener('click', () => {
    state.view = 'dashboard';
    state.compareIds = null;
    render();
  });

  // Settings page wiring
  $('#settings-toggle')?.addEventListener('click', openSettingsView);
  $('#back-from-settings')?.addEventListener('click', () => {
    state.view = 'dashboard';
    render();
  });
  $('#set-save')?.addEventListener('click', saveSettings);
  $('#set-revert')?.addEventListener('click', revertSettings);

  // "+ Add camera" — open the in-design modal.
  $('#btn-add-camera')?.addEventListener('click', openAddCameraModal);

  // Toolbar Refresh — reload device + run lists, re-probe ACAP health.
  // (This was previously a no-op button, which is why a freshly-installed
  // ACAP could keep showing as "ACAP MISSING" until a hard browser refresh.)
  $('#btn-refresh-all')?.addEventListener('click', async () => {
    const btn = $('#btn-refresh-all');
    const original = btn.textContent;
    btn.disabled = true; btn.textContent = 'Refreshing…';
    try {
      await loadDevicesAndRuns();
      render();
      toast('refreshed');
    } catch (err) {
      toast(`refresh failed: ${err.message}`, true);
    } finally {
      btn.disabled = false; btn.textContent = original;
    }
  });

  // Toolbar Run-all — fire the default profile against every healthy camera
  // concurrently.  Skips cameras with `acap_installed: false` (with a note in
  // the toast) so users don't kick off something they know will fail.
  $('#btn-run-all')?.addEventListener('click', async () => {
    const profileId = state.settings?.default_profile_id || 'quick';
    const healthy = state.cameras.filter(c => c.health?.acap_installed);
    const skipped = state.cameras.length - healthy.length;
    if (healthy.length === 0) {
      toast('no healthy cameras to run against', true);
      return;
    }
    toast(`starting ${profileId} on ${healthy.length} camera${healthy.length === 1 ? '' : 's'}` +
          (skipped ? ` (${skipped} unhealthy skipped)` : ''));

    // Optimistic flips so the user sees pills change immediately.
    healthy.forEach(c => { c.state = 'arming'; });
    renderCameras();
    $('#runstrip').classList.add('is-active');

    // Fire all triggers in parallel; collect failures.
    const results = await Promise.allSettled(
      healthy.map(c => triggerRun(c.id, profileId))
    );
    const failed = results
      .map((r, i) => ({ r, c: healthy[i] }))
      .filter(x => x.r.status === 'rejected');
    if (failed.length) {
      toast(`run-all: ${failed.length} of ${healthy.length} failed to start`, true);
      failed.forEach(x => { x.c.state = 'error'; });
      renderCameras();
    } else {
      toast(`${healthy.length} run${healthy.length === 1 ? '' : 's'} started`);
    }

    // Each camera keeps its own polling watchRun loop.
    healthy.forEach(c => watchRun(c.id));
  });

  // Modal close buttons (×, Cancel)
  document.querySelectorAll('[data-modal-close]').forEach(b => {
    b.addEventListener('click', () => closeModal(b.dataset.modalClose));
  });
  // Click on the dim backdrop closes (unless we're mid-install).
  $('#add-modal').addEventListener('click', e => {
    if (e.target.id === 'add-modal' && !addModalState.locked) closeModal('add-modal');
  });

  // Submit the Add Camera form
  $('#add-form').addEventListener('submit', async e => {
    e.preventDefault();
    await submitAddCamera();
  });

  // ··· menu actions
  $$('#cammenu .cammenu__item').forEach(b => {
    b.addEventListener('click', () => onCamMenuAction(b.dataset.cammenu));
  });

  let resizeRaf;
  window.addEventListener('resize', () => {
    cancelAnimationFrame(resizeRaf);
    resizeRaf = requestAnimationFrame(renderTimeline);
  });

  applyTweaks();
  renderTweaks();

  // Settings load once at boot — used to highlight the default profile button.
  // Failure here is non-fatal; the default 'quick' fallback in state covers it.
  try {
    const s = await api('GET', '/api/settings');
    if (s?.current) state.settings = s.current;
  } catch { /* ignored */ }

  try {
    await loadDevicesAndRuns();
  } catch (err) {
    toast(`failed to load data: ${err.message}`, true);
  }
  render();
});

})();
