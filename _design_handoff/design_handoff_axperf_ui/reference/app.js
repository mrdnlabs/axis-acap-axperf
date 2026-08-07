/* axperf — single application script
   Vanilla JS, no framework. Drop-in to wwwroot/.
   Handles: routing, state, chart rendering, tweaks panel, mock data. */

(() => {
'use strict';

/* ============================================================ */
/* Mock data — replace with /api/* fetches in production         */
/* ============================================================ */

const NOW = new Date('2026-04-29T09:51:00');

const cameras = [
  {
    id: 'q3538',
    name: 'AXIS Q3538-SLVE',
    ip: '192.0.2.10',
    model: 'Artpec-8',
    arch: 'aarch64',
    os: '12.9.57',
    hue: 'var(--c1)',
    lastSeen: '0m',
    state: 'running',
    fwd: 880, rev: 318, prevFwd: 920, prevRev: 940,
  },
  {
    id: 'i8116',
    name: 'AXIS I8116-E',
    ip: '192.0.2.11',
    model: 'Artpec-8',
    arch: 'aarch64',
    os: '12.9.57',
    hue: 'var(--c2)',
    lastSeen: '4h',
    state: 'done',
    fwd: 942, rev: 936, prevFwd: 938, prevRev: 933,
  },
];

// generate 14d of throughput per camera at irregular intervals
function genSeries(seed, base, amp) {
  const pts = [];
  let r = seed;
  const start = new Date(NOW); start.setDate(start.getDate() - 14);
  for (let i = 0; i < 60; i++) {
    r = (r * 1103515245 + 12345) & 0x7fffffff;
    const t = new Date(start.getTime() + (i * 14 * 86400000) / 60 + (r % 600000));
    const v = base + ((r >> 8) % amp) - amp / 2 + Math.sin(i / 4) * (amp / 4);
    pts.push({ t, v: Math.max(50, Math.round(v)) });
  }
  // pin the last few points to the values described in the brief
  return pts;
}

const series = {
  q3538: genSeries(7, 880, 180).concat([
    { t: new Date('2026-04-28T23:35:00'), v: 872, tag: 'overnight idle' },
    { t: new Date('2026-04-29T09:35:00'), v: 920, tag: 'morning baseline' },
    { t: new Date('2026-04-29T09:48:00'), v: 923, tag: 'after switch reboot' },
    { t: new Date('2026-04-29T09:51:00'), v: 880, tag: 'asymmetric reproduce' },
  ]),
  i8116: genSeries(13, 935, 80),
};

const runs = [
  { id: 'r1', t: '2026-04-29 09:51', tISO: '2026-04-29T09:51:00', cam: 'q3538', camName: 'AXIS Q3538-SLVE',
    profile: 'Quick', tag: 'asymmetric reproduce', fwd: 880, rev: 318, status: 'done', err: 0 },
  { id: 'r2', t: '2026-04-29 09:48', tISO: '2026-04-29T09:48:00', cam: 'q3538', camName: 'AXIS Q3538-SLVE',
    profile: 'Quick', tag: 'after switch reboot', fwd: 923, rev: 939, status: 'done' },
  { id: 'r3', t: '2026-04-29 09:35', tISO: '2026-04-29T09:35:00', cam: 'q3538', camName: 'AXIS Q3538-SLVE',
    profile: 'Quick', tag: 'morning baseline', fwd: 920, rev: 940, status: 'done' },
  { id: 'r4', t: '2026-04-29 06:02', tISO: '2026-04-29T06:02:00', cam: 'i8116', camName: 'AXIS I8116-E',
    profile: 'Quick', tag: 'pre-shift check', fwd: 942, rev: 936, status: 'done' },
  { id: 'r5', t: '2026-04-28 23:35', tISO: '2026-04-28T23:35:00', cam: 'q3538', camName: 'AXIS Q3538-SLVE',
    profile: 'Standard', tag: 'overnight idle', fwd: 872, rev: 907, udp: '8M / 0.05ms / 0%', status: 'done' },
  { id: 'r6', t: '2026-04-28 22:00', tISO: '2026-04-28T22:00:00', cam: 'i8116', camName: 'AXIS I8116-E',
    profile: 'Quick', tag: '', fwd: 938, rev: 933, status: 'done' },
  { id: 'r7', t: '2026-04-28 14:12', tISO: '2026-04-28T14:12:00', cam: 'q3538', camName: 'AXIS Q3538-SLVE',
    profile: 'Thorough', tag: 'capacity sweep', fwd: 916, rev: 928, status: 'aborted' },
  { id: 'r8', t: '2026-04-28 09:00', tISO: '2026-04-28T09:00:00', cam: 'q3538', camName: 'AXIS Q3538-SLVE',
    profile: 'Quick', tag: 'rmm scheduled', fwd: 0, rev: 0, status: 'error', err: 'connect: io timeout' },
];

/* ============================================================ */
/* App state                                                     */
/* ============================================================ */

const state = {
  view: 'dashboard',     // 'dashboard' | 'detail'
  scope: null,           // null | camera id
  selectedRuns: new Set(),
  detailRunId: 'r1',
};

/* ============================================================ */
/* Helpers                                                       */
/* ============================================================ */

const $ = (sel, root = document) => root.querySelector(sel);
const $$ = (sel, root = document) => Array.from(root.querySelectorAll(sel));

function fmtMbps(v) {
  if (v >= 1000) return (v / 1000).toFixed(2);
  return Math.round(v).toString();
}
function unitFor(v) { return v >= 1000 ? 'Gbps' : 'Mbps'; }
function pctDelta(curr, prev) {
  if (!prev) return 0;
  return ((curr - prev) / prev) * 100;
}
function deltaSign(curr, prev) {
  const d = curr - prev;
  if (Math.abs(d) < 5) return 'flat';
  return d > 0 ? 'up' : 'down';
}

function fmtRelTime(d) {
  const diff = (NOW - d) / 1000;
  if (diff < 60) return Math.floor(diff) + 's';
  if (diff < 3600) return Math.floor(diff / 60) + 'm';
  if (diff < 86400) return Math.floor(diff / 3600) + 'h';
  return Math.floor(diff / 86400) + 'd';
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
  const xs = pts.map((_, i) => (i / (pts.length - 1)) * (w - 2) + 1);
  const ys = pts.map(p => h - 2 - ((p.v - min) / range) * (h - 4));
  const d = xs.map((x, i) => (i ? 'L' : 'M') + x.toFixed(1) + ' ' + ys[i].toFixed(1)).join(' ');
  const stroke = accent ? 'var(--accent)' : 'var(--fg-2)';
  const last = `<circle cx="${xs[xs.length-1].toFixed(1)}" cy="${ys[ys.length-1].toFixed(1)}" r="1.6" fill="${stroke}"/>`;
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
  const pad = { l: 56, r: 12, t: 16, b: 28 };

  const camsToShow = state.scope ? cameras.filter(c => c.id === state.scope) : cameras;
  const allPts = camsToShow.flatMap(c => series[c.id]);
  if (!allPts.length) return;

  const tmin = Math.min(...allPts.map(p => +p.t));
  const tmax = Math.max(...allPts.map(p => +p.t));
  const vmin = 0;
  const vmax = Math.max(1100, Math.max(...allPts.map(p => p.v)) * 1.05);

  const x = t => pad.l + ((t - tmin) / (tmax - tmin)) * (W - pad.l - pad.r);
  const y = v => H - pad.b - ((v - vmin) / (vmax - vmin)) * (H - pad.t - pad.b);

  const lines = camsToShow.map(c => {
    const pts = series[c.id];
    const d = pts.map((p, i) => (i ? 'L' : 'M') + x(p.t).toFixed(1) + ' ' + y(p.v).toFixed(1)).join(' ');
    return `<path class="line" data-cam="${c.id}" d="${d}" fill="none" stroke="${c.hue}" stroke-width="1" vector-effect="non-scaling-stroke"/>`;
  }).join('');

  // dot markers on tagged points (visible runs from the brief)
  const markers = camsToShow.flatMap(c => series[c.id].filter(p => p.tag).map(p =>
    `<circle data-cam="${c.id}" data-t="${+p.t}" data-v="${p.v}" data-tag="${p.tag}" cx="${x(p.t).toFixed(1)}" cy="${y(p.v).toFixed(1)}" r="2" fill="${c.hue}"/>`
  )).join('');

  // y axis ticks at sensible Mbps marks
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
    const m = d.toLocaleDateString('en', { month: 'short', day: '2-digit' });
    return m;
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
          <span>${c.name}</span>
        </div>
      `).join('')}
    </div>
    <div class="chart__tooltip" id="chart-tooltip"></div>
  `;

  // tooltip
  const tooltip = $('#chart-tooltip', el);
  el.querySelectorAll('circle[data-tag]').forEach(circle => {
    circle.addEventListener('mouseenter', e => {
      const cam = cameras.find(c => c.id === circle.dataset.cam);
      const t = new Date(parseInt(circle.dataset.t));
      const v = circle.dataset.v;
      tooltip.innerHTML = `
        <div class="chart__tooltip-row"><span class="chart__tooltip-label">camera</span><span>${cam.name}</span></div>
        <div class="chart__tooltip-row"><span class="chart__tooltip-label">when</span><span>${t.toLocaleString('en', { month: 'short', day: '2-digit', hour: '2-digit', minute: '2-digit' })}</span></div>
        <div class="chart__tooltip-row"><span class="chart__tooltip-label">tcp fwd</span><span>${v} Mbps</span></div>
        <div class="chart__tooltip-tag">tag: ${circle.dataset.tag}</div>
      `;
      const rect = el.getBoundingClientRect();
      tooltip.style.left = (parseFloat(circle.getAttribute('cx')) + 12) + 'px';
      tooltip.style.top = (parseFloat(circle.getAttribute('cy')) - 8) + 'px';
      tooltip.classList.add('is-visible');
      circle.setAttribute('r', '4');
      circle.setAttribute('fill', 'var(--accent)');
    });
    circle.addEventListener('mouseleave', () => {
      tooltip.classList.remove('is-visible');
      const cam = cameras.find(c => c.id === circle.dataset.cam);
      circle.setAttribute('r', '2');
      circle.setAttribute('fill', cam.hue);
    });
  });
}

/* ============================================================ */
/* Camera grid                                                   */
/* ============================================================ */

function renderCameras() {
  const el = $('#cams');
  if (!el) return;
  el.innerHTML = cameras.map(c => {
    const isSelected = state.scope === c.id;
    const dFwd = deltaSign(c.fwd, c.prevFwd);
    const dRev = deltaSign(c.rev, c.prevRev);
    const fwdPct = pctDelta(c.fwd, c.prevFwd);
    const revPct = pctDelta(c.rev, c.prevRev);
    const stateLabel = c.state.toUpperCase();
    const sparkPts = series[c.id].slice(-20);
    const arrow = s => s === 'up' ? '△' : s === 'down' ? '▽' : '·';
    return `
      <article class="cam ${isSelected ? 'is-selected' : ''}" data-cam="${c.id}">
        <header class="cam__head">
          <div class="cam__head-l">
            <span class="cam__hue" style="background:${c.hue}"></span>
            <span class="cam__name">${c.name}</span>
          </div>
          <span class="pill pill--${c.state}">
            <span class="pill__dot"></span>
            ${stateLabel}
          </span>
        </header>

        <div class="cam__numbers">
          <div class="cam__metric">
            <span class="cam__metric-label">TCP fwd</span>
            <span class="cam__metric-value">
              ${fmtMbps(c.fwd)}<span class="cam__metric-unit">${unitFor(c.fwd)}</span>
            </span>
            <span class="cam__metric-delta cam__metric-delta--${dFwd}">
              ${arrow(dFwd)} ${Math.abs(fwdPct).toFixed(1)}%
            </span>
          </div>
          <div class="cam__metric">
            <span class="cam__metric-label">TCP rev</span>
            <span class="cam__metric-value">
              ${fmtMbps(c.rev)}<span class="cam__metric-unit">${unitFor(c.rev)}</span>
            </span>
            <span class="cam__metric-delta cam__metric-delta--${dRev}">
              ${arrow(dRev)} ${Math.abs(revPct).toFixed(1)}%
            </span>
          </div>
        </div>

        <div class="cam__spark">${renderSpark(sparkPts, 280, 32, isSelected)}</div>

        <footer class="cam__foot">
          <div class="cam__foot-meta">
            <span>${c.ip}</span>
            <span>${c.arch}</span>
            <span>OS ${c.os}</span>
          </div>
          <span>${c.lastSeen} ago</span>
        </footer>

        <div class="cam__actions">
          <button class="btn" data-act="quick">Quick</button>
          <button class="btn" data-act="standard">Standard</button>
          <button class="btn" data-act="thorough">Thorough</button>
          <button class="btn btn--icon" data-act="more" title="More">···</button>
        </div>
      </article>
    `;
  }).join('');

  el.querySelectorAll('.cam').forEach(card => {
    card.addEventListener('click', e => {
      // ignore clicks on action buttons
      if (e.target.closest('.cam__actions')) return;
      const id = card.dataset.cam;
      state.scope = (state.scope === id) ? null : id;
      render();
    });
  });

  el.querySelectorAll('.cam__actions .btn').forEach(b => {
    b.addEventListener('click', e => e.stopPropagation());
  });
}

/* ============================================================ */
/* History table                                                 */
/* ============================================================ */

function renderHistory() {
  const el = $('#history');
  if (!el) return;
  const rows = state.scope ? runs.filter(r => r.cam === state.scope) : runs;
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
            ? `<span style="color:var(--state-error)">${r.err}</span>`
            : r.udp
              ? `${r.fwd} / ${r.rev} Mbps · UDP ${r.udp}`
              : `${r.fwd} fwd / ${r.rev} rev <span style="color:var(--fg-2)">Mbps</span>`;
          return `
            <tr data-run="${r.id}" class="${sel ? 'is-selected' : ''}">
              <td><span class="checkbox ${sel ? 'is-checked' : ''}" data-check="${r.id}"></span></td>
              <td class="col-time">${r.t}</td>
              <td class="col-cam">${r.camName}</td>
              <td>${r.profile}</td>
              <td class="col-summary">${summary}</td>
              <td class="col-tag">${r.tag || '<span style="color:var(--fg-3)">—</span>'}</td>
              <td><span class="pill pill--${r.status}"><span class="pill__dot"></span>${r.status.toUpperCase()}</span></td>
              <td style="text-align:right">
                <button class="btn btn--ghost" data-act="open" data-run="${r.id}">Open</button>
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
        // replace oldest
        const first = state.selectedRuns.values().next().value;
        state.selectedRuns.delete(first);
        state.selectedRuns.add(id);
      }
      renderHistory();
      renderCompareBar();
    });
  });
  el.querySelectorAll('tbody tr').forEach(tr => {
    tr.addEventListener('click', () => {
      state.detailRunId = tr.dataset.run;
      state.view = 'detail';
      render();
    });
  });
  el.querySelectorAll('[data-act="open"]').forEach(b => {
    b.addEventListener('click', e => {
      e.stopPropagation();
      state.detailRunId = b.dataset.run;
      state.view = 'detail';
      render();
    });
  });
}

function renderCompareBar() {
  const bar = $('#compare-bar');
  const count = state.selectedRuns.size;
  bar.classList.toggle('is-visible', count > 0);
  $('#compare-count').textContent = count;
  $('#compare-btn').disabled = count !== 2;
}

/* ============================================================ */
/* Crumbs                                                        */
/* ============================================================ */

function renderCrumbs() {
  const el = $('#crumbs');
  const parts = [];
  parts.push(`<button data-go="dashboard">Dashboard</button>`);
  if (state.scope) {
    const c = cameras.find(c => c.id === state.scope);
    parts.push(`<span class="crumbs__sep">/</span>`);
    parts.push(`<span class="crumbs__chip">Showing only: ${c.name}<span class="crumbs__chip-x" data-clear-scope>×</span></span>`);
  }
  if (state.view === 'detail') {
    const r = runs.find(r => r.id === state.detailRunId);
    parts.push(`<span class="crumbs__sep">/</span>`);
    parts.push(`<span>Run · <span class="mono" style="color:var(--fg-0)">${r.t}</span></span>`);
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

function renderDetail() {
  const r = runs.find(r => r.id === state.detailRunId);
  if (!r) return;

  const titleFwd = r.fwd;
  const titleRev = r.rev;

  // intra-run sample series — fake intervals for the chart
  function intervalSeries(target, vol) {
    const pts = [];
    for (let i = 0; i < 10; i++) {
      const v = target + (Math.sin(i * 1.7 + target) * vol) + ((i * 13) % vol) - vol / 2;
      pts.push({ v: Math.max(0, Math.round(v)) });
    }
    return pts;
  }

  $('#detail-head').innerHTML = `
    <div class="detail-meta">
      <h1 class="detail-title">${r.camName} · ${r.profile}</h1>
      <div class="detail-meta__row">
        <span>started</span><strong>${r.t}</strong>
        <span style="margin-left:var(--s-3)">duration</span><strong>11.2s</strong>
        <span style="margin-left:var(--s-3)">exit</span><strong>${r.err || 0}</strong>
        <span style="margin-left:var(--s-3)">id</span><strong>${r.id}</strong>
      </div>
      <div class="detail-meta__row" style="align-items:center">
        <span>tag</span>
        <span class="editable" contenteditable="true" data-field="tag">${r.tag || ''}</span>
      </div>
      <span class="editable editable--note" contenteditable="true" data-field="note">${r.tag === 'asymmetric reproduce' ? 'Reverse path tanked after we moved the camera VLAN to the new core. Forward is fine. Sending to network team — see compare with morning baseline.' : 'Add notes…'}</span>
    </div>
    <div class="detail-actions">
      <span class="pill pill--${r.status}"><span class="pill__dot"></span>${r.status.toUpperCase()}</span>
      <div style="display:flex;gap:var(--s-2)">
        <button class="btn">Export JSON</button>
        <button class="btn">Export Markdown</button>
        <button class="btn">Copy</button>
      </div>
    </div>
  `;

  // legs
  const legs = [
    { name: 'TCP', dir: 'forward', primary: titleFwd, retrans: 12, jitter: null, loss: null, dur: '5.0s', spark: intervalSeries(titleFwd, 60) },
    { name: 'TCP', dir: 'reverse', primary: titleRev, retrans: r.id === 'r1' ? 1842 : 18, jitter: null, loss: null, dur: '5.0s', spark: intervalSeries(titleRev, r.id === 'r1' ? 240 : 60) },
  ];
  if (r.udp) legs.push({ name: 'UDP', dir: '8 Mbps target', primary: 8.00, retrans: null, jitter: 0.05, loss: 0, dur: '1.2s', spark: intervalSeries(8, 1), unit: 'Mbps' });

  $('#detail-legs').innerHTML = legs.map(L => {
    const pSparkW = 200, pSparkH = 56;
    return `
      <div class="leg">
        <div class="leg__name">${L.name}<strong>${L.dir}</strong></div>
        <div class="leg__numbers">
          <div class="leg__metric">
            <span class="leg__metric-label">throughput</span>
            <span class="leg__metric-value">${L.primary < 100 ? L.primary.toFixed(2) : L.primary}<span class="leg__metric-unit"> ${L.unit || 'Mbps'}</span></span>
          </div>
          ${L.retrans !== null ? `
          <div class="leg__metric">
            <span class="leg__metric-label">retransmits</span>
            <span class="leg__metric-value leg__metric-value--sm" ${L.retrans > 100 ? 'style="color:var(--state-regress)"' : ''}>${L.retrans.toLocaleString()}</span>
          </div>` : ''}
          ${L.jitter !== null ? `
          <div class="leg__metric">
            <span class="leg__metric-label">jitter</span>
            <span class="leg__metric-value leg__metric-value--sm">${L.jitter}<span class="leg__metric-unit"> ms</span></span>
          </div>` : ''}
          ${L.loss !== null ? `
          <div class="leg__metric">
            <span class="leg__metric-label">loss</span>
            <span class="leg__metric-value leg__metric-value--sm">${L.loss}<span class="leg__metric-unit"> %</span></span>
          </div>` : ''}
          <div class="leg__metric">
            <span class="leg__metric-label">duration</span>
            <span class="leg__metric-value leg__metric-value--sm">${L.dur}</span>
          </div>
        </div>
        <div class="leg__spark">${renderSpark(L.spark, pSparkW, pSparkH, L.dir === 'reverse' && r.id === 'r1')}</div>
      </div>
    `;
  }).join('');

  // json viewer
  const jsonText = JSON.stringify({
    start: { connected: [{ socket: 5, local_host: '198.51.100.10', local_port: 51822, remote_host: '192.0.2.10', remote_port: 5201 }], version: 'iperf 3.16', system_info: 'Linux axis-q3538 5.15.0-axis aarch64', timestamp: { time: r.t, timesecs: 1745918100 }, test_start: { protocol: 'TCP', num_streams: 1, blksize: 131072, omit: 0, duration: 5, bytes: 0, blocks: 0, reverse: 0, tos: 0 } },
    intervals: legs[0].spark.map((p, i) => ({ sum: { start: i * 0.5, end: (i + 1) * 0.5, seconds: 0.5, bytes: p.v * 125000, bits_per_second: p.v * 1e6, retransmits: 0 } })),
    end: { sum_sent: { start: 0, end: 5, seconds: 5, bytes: titleFwd * 5 * 125000, bits_per_second: titleFwd * 1e6, retransmits: 12 }, sum_received: { start: 0, end: 5, seconds: 5, bytes: titleFwd * 5 * 125000, bits_per_second: titleFwd * 1e6 } },
  }, null, 2);

  // syntax-highlight (cheap)
  const hl = jsonText
    .replace(/&/g, '&amp;').replace(/</g, '&lt;')
    .replace(/("(?:\\.|[^"\\])*")(\s*:)/g, '<span class="k">$1</span>$2')
    .replace(/:\s*("(?:\\.|[^"\\])*")/g, ': <span class="s">$1</span>')
    .replace(/:\s*(-?\d+\.?\d*(?:e[+-]?\d+)?)/gi, ': <span class="n">$1</span>')
    .replace(/:\s*(true|false|null)/g, ': <span class="b">$1</span>');

  $('#detail-json-body').innerHTML = hl;
  $('#detail-json-meta').textContent = `${jsonText.length.toLocaleString()} bytes · iperf 3.16`;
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
/* Master render                                                 */
/* ============================================================ */

function render() {
  $('#view-dashboard').classList.toggle('is-active', state.view === 'dashboard');
  $('#view-detail').classList.toggle('is-active', state.view === 'detail');
  renderCrumbs();
  if (state.view === 'dashboard') {
    renderTimeline();
    renderCameras();
    renderHistory();
    renderCompareBar();
    $('#runstrip').classList.toggle('is-active', cameras.some(c => c.state === 'running'));
    // update history meta
    const rows = state.scope ? runs.filter(r => r.cam === state.scope) : runs;
    $('#history-meta').innerHTML = `<strong>${rows.length}</strong> runs · scope: <strong>${state.scope ? cameras.find(c => c.id === state.scope).name : 'all cameras'}</strong>`;
    $('#chart-meta').innerHTML = `last <strong>14d</strong> · <strong>${state.scope ? 1 : cameras.length}</strong> camera${state.scope ? '' : 's'}`;
  } else {
    renderDetail();
  }
}

/* ============================================================ */
/* Init                                                          */
/* ============================================================ */

document.addEventListener('DOMContentLoaded', () => {
  // wire static controls
  $('#json-toggle').addEventListener('click', () => {
    $('#detail-json').classList.toggle('is-open');
  });
  $('#back-to-dash').addEventListener('click', () => { state.view = 'dashboard'; render(); });
  $('#tweaks-toggle').addEventListener('click', () => $('#tweaks-panel').classList.toggle('is-open'));
  $('#tweaks-close').addEventListener('click', () => $('#tweaks-panel').classList.remove('is-open'));
  $('#open-detail-demo').addEventListener('click', () => {
    state.detailRunId = 'r1'; state.view = 'detail'; render();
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

  // resize
  let resizeRaf;
  window.addEventListener('resize', () => {
    cancelAnimationFrame(resizeRaf);
    resizeRaf = requestAnimationFrame(renderTimeline);
  });

  applyTweaks();
  renderTweaks();
  render();
});

})();
