/*
 * Scroll Saver
 * Scrolls a chat (or any page) a bit at a time, collects the text it sees,
 * and saves it all to a .txt file.
 *
 * Run it from the bookmark made by install.html, or paste this whole file
 * into the browser console (F12 > Console) on the page you want to save.
 */
var scrollSaverMain = function () {
  'use strict';

  if (window.__scrollSaver) { window.__scrollSaver.show(); return; }

  // ---- settings -----------------------------------------------------------
  var SPEEDS = { slow: 2000, normal: 1000, fast: 450 }; // ms between scrolls
  var STEP_FRACTION = 0.6;   // scroll this much of the visible height each time
  var END_WAIT_MS = 7000;    // nothing new for this long at the edge = finished
  var MAX_RETRY = 7;         // tries at re-joining after a jump before giving up
  var MIN_OVERLAP = 4;      // lines that must line up to trust a join
  var WINDOW = 200;          // how many lines to compare when joining
  var FUZZY = 0.75;          // share of those lines that must be identical
  var GAP_MARK = '[... possible gap: the page jumped here ...]';

  var state = {
    target: null,      // the element being scrolled
    dir: 'up',         // 'up' or 'down'
    speed: 'normal',
    running: false,
    lines: [],         // captured lines; stored bottom-first when dir is 'down'
    gaps: 0,
    retry: 0,
    stepFraction: STEP_FRACTION,
    idle: 0,
    lastHeight: 0,
    timer: null,
    dirty: false,
    picking: false
  };

  // ---- joining snapshots --------------------------------------------------
  // "acc" is everything captured so far, "snap" is what is on screen now.
  // We are moving towards the start of acc, so snap normally looks like
  // [new lines][lines we already have]. Find where they line up and add
  // only the new part.
  function merge(acc, snap) {
    var n = snap.length, m = acc.length;
    if (!n) return { lines: acc, added: 0, gap: false };
    if (!m) return { lines: snap.slice(), added: n, gap: false };

    function score(i, k) { // compare snap[i...] with acc[k...]
      var L = Math.min(n - i, m - k), W = Math.min(L, WINDOW), hit = 0;
      for (var j = 0; j < W; j++) if (snap[i + j] === acc[k + j]) hit++;
      return { L: L, ratio: W ? hit / W : 0 };
    }

    var best = null, i, k, s;
    var need = Math.min(MIN_OVERLAP, n, m);

    // 1. snap starts at or before the start of acc (the normal case)
    for (i = 0; i < n; i++) {
      s = score(i, 0);
      if (s.L < need) break;
      if (s.ratio === 1) { best = { i: i, k: 0, ratio: 1 }; break; }
      if (s.ratio >= FUZZY && (!best || s.ratio > best.ratio)) best = { i: i, k: 0, ratio: s.ratio };
    }

    // 2. snap sits inside what we already have (the page bounced back)
    if (!best) {
      var limit = Math.min(m - 1, 5000);
      for (k = 1; k <= limit; k++) {
        s = score(0, k);
        if (s.L < Math.min(MIN_OVERLAP, n)) break;
        if (s.ratio === 1) { best = { i: 0, k: k, ratio: 1 }; break; }
        if (s.ratio >= FUZZY && (!best || s.ratio > best.ratio)) best = { i: 0, k: k, ratio: s.ratio };
      }
    }

    // 3. a very small but exact overlap
    if (!best) {
      for (i = Math.max(0, n - MIN_OVERLAP + 1); i <= n - 2; i++) {
        s = score(i, 0);
        if (s.L >= 2 && s.ratio === 1) { best = { i: i, k: 0, ratio: 1 }; break; }
      }
    }

    // nothing lines up: keep everything and mark the spot
    if (!best) return { lines: snap.concat([GAP_MARK], acc), added: n, gap: true };

    var L = Math.min(n - best.i, m - best.k);   // length of the shared part
    var extra = (n - best.i) - (m - best.k);    // snap runs past the far end of acc
    if (best.i === 0 && extra <= 0 && best.ratio === 1) return { lines: acc, added: 0, gap: false };
    // Where the two disagree, trust what is on screen now. This is what
    // removes temporary lines such as "Loading..." that were captured earlier.
    var out = acc.slice(0, best.k).concat(snap, acc.slice(best.k + L));
    return { lines: out, added: best.i + Math.max(0, extra), gap: false };
  }

  // ---- reading the page ---------------------------------------------------
  function isRoot(el) {
    return el === document.scrollingElement || el === document.documentElement || el === document.body;
  }

  function snapshot() {
    var el = isRoot(state.target) ? document.body : state.target;
    var raw = (el.innerText || el.textContent || '').split('\n');
    var out = [];
    for (var i = 0; i < raw.length; i++) {
      var t = raw[i].replace(/\s+$/, '');
      if (t.trim()) out.push(t);
    }
    if (state.dir === 'down') out.reverse();
    return out;
  }

  function absorb() {
    var r = merge(state.lines, snapshot());
    state.lines = r.lines;
    if (r.gap) state.gaps++;
    if (r.added) state.dirty = true;
    return r.added;
  }

  // ---- finding the thing to scroll ---------------------------------------
  function scrollsVertically(el) {
    if (!el || el.nodeType !== 1) return false;
    if (el.scrollHeight <= el.clientHeight + 10) return false;
    if (isRoot(el)) return true;
    var o = getComputedStyle(el).overflowY;
    return o === 'auto' || o === 'scroll' || o === 'overlay';
  }

  function scrollableAncestor(el) {
    while (el && el !== document.documentElement && el !== document.body) {
      if (scrollsVertically(el)) return el;
      el = el.parentElement;
    }
    return document.scrollingElement || document.documentElement;
  }

  function autoDetect() {
    var best = null, bestArea = 0;
    var vw = window.innerWidth, vh = window.innerHeight;
    var root = document.scrollingElement || document.documentElement;
    if (root.scrollHeight > root.clientHeight + 10) { best = root; bestArea = vw * vh * 0.9; }
    var all = document.body ? document.body.getElementsByTagName('*') : [];
    for (var i = 0; i < all.length; i++) {
      var el = all[i];
      if (el.clientHeight < 150 || el.clientWidth < 200) continue;
      if (el.scrollHeight <= el.clientHeight + 50) continue;
      if (!scrollsVertically(el)) continue;
      var r = el.getBoundingClientRect();
      var w = Math.min(r.right, vw) - Math.max(r.left, 0);
      var h = Math.min(r.bottom, vh) - Math.max(r.top, 0);
      if (w <= 0 || h <= 0) continue;
      if (w * h > bestArea) { best = el; bestArea = w * h; }
    }
    return best || root;
  }

  function canScroll(el, sign) {
    var a = el.scrollTop;
    el.scrollBy({ top: sign * 2, behavior: 'instant' });
    var moved = el.scrollTop !== a;
    el.scrollTop = a;
    return moved;
  }

  // ---- the scroll loop ----------------------------------------------------
  function tick() {
    if (!state.running) return;
    var t = state.target;
    if (!t || !t.isConnected) { stop('That area disappeared. Pick it again.'); return; }

    var sign = state.dir === 'up' ? -1 : 1;
    var r = merge(state.lines, snapshot());
    if (r.gap && state.retry < MAX_RETRY) {
      // What is on screen does not join up with what we have. The page may
      // still be drawing, or it jumped too far. Wait once, then step back
      // towards the part we already have until the two meet again.
      if (state.retry > 0) t.scrollBy({ top: -sign * Math.round(t.clientHeight * 0.3), behavior: 'instant' });
      state.retry++;
      state.stepFraction = 0.35; // take smaller steps from here on
      render('Checking nothing was skipped...');
      schedule();
      return;
    }
    state.retry = 0;
    state.lines = r.lines;
    if (r.gap) state.gaps++;
    if (r.added) state.dirty = true;
    var added = r.added;

    var topBefore = t.scrollTop;
    var step = Math.max(80, Math.round(t.clientHeight * state.stepFraction));
    t.scrollBy({ top: sign * step, behavior: 'instant' });
    var moved = Math.abs(t.scrollTop - topBefore) > 1;
    var grew = t.scrollHeight !== state.lastHeight;
    state.lastHeight = t.scrollHeight;

    state.idle = (added || moved || grew) ? 0 : state.idle + 1;
    var delay = SPEEDS[state.speed];
    if (state.idle >= Math.max(4, Math.ceil(END_WAIT_MS / delay))) {
      absorb();
      stop('Reached the ' + (state.dir === 'up' ? 'top' : 'bottom') + '. Saved to your Downloads.');
      save();
      return;
    }
    render(state.idle > 1 ? 'Waiting for more to load...' : 'Scrolling ' + state.dir + '...');
    schedule();
  }

  // Wait, then let the page draw before looking at it again. Browsers stop
  // drawing background tabs, so this also pauses the run while the tab is hidden.
  function schedule() {
    state.timer = setTimeout(function () {
      if (!state.running) return;
      if (document.hidden) render('Paused while this tab is in the background.');
      requestAnimationFrame(function () {
        requestAnimationFrame(function () { setTimeout(tick, 30); });
      });
    }, SPEEDS[state.speed]);
  }

  function start() {
    if (state.running) return;
    if (!state.target || !state.target.isConnected) setTarget(autoDetect());
    state.running = true;
    state.idle = 0;
    state.lastHeight = state.target.scrollHeight;
    render('Scrolling ' + state.dir + '...');
    tick();
  }

  function stop(message) {
    state.running = false;
    clearTimeout(state.timer);
    render(message || 'Paused.');
  }

  function setDir(dir) {
    if (dir === state.dir) return;
    state.dir = dir;
    state.lines.reverse();
  }

  function setTarget(el, keepDir) {
    state.target = el;
    if (!keepDir && !state.lines.length) {
      state.dir = canScroll(el, -1) ? 'up' : 'down';
    }
    flashHighlight(el);
  }

  // ---- output -------------------------------------------------------------
  function orderedLines() {
    return state.dir === 'down' ? state.lines.slice().reverse() : state.lines;
  }

  function pad(n) { return (n < 10 ? '0' : '') + n; }

  function buildText() {
    var d = new Date();
    var when = d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()) +
      ' ' + pad(d.getHours()) + ':' + pad(d.getMinutes());
    var lines = orderedLines();
    return [
      'Title: ' + document.title,
      'Page:  ' + location.href,
      'Saved: ' + when,
      'Lines: ' + lines.length,
      '----------------------------------------'
    ].concat(lines).join('\r\n') + '\r\n';
  }

  function fileName() {
    var d = new Date();
    var name = (document.title || location.hostname || 'page')
      .replace(/[\\/:*?"<>|\u0000-\u001f]+/g, ' ').replace(/\s+/g, ' ').trim().slice(0, 60);
    return (name || 'page') + ' ' + d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()) +
      ' ' + pad(d.getHours()) + pad(d.getMinutes()) + '.txt';
  }

  function save() {
    if (!state.lines.length && state.target) absorb();
    var blob = new Blob([buildText()], { type: 'text/plain;charset=utf-8' });
    var url = URL.createObjectURL(blob);
    var a = document.createElement('a');
    a.href = url;
    a.download = fileName();
    a.style.display = 'none';
    document.documentElement.appendChild(a);
    a.click();
    setTimeout(function () { a.remove(); URL.revokeObjectURL(url); }, 2000);
    state.dirty = false;
  }

  function copy() {
    if (!state.lines.length && state.target) absorb();
    var text = buildText();
    var done = function () { render('Copied to the clipboard.'); };
    var fail = function () { render('Could not copy. Use Save .txt instead.'); };
    if (navigator.clipboard && navigator.clipboard.writeText) navigator.clipboard.writeText(text).then(done, fail);
    else fail();
  }

  // ---- the little control panel ------------------------------------------
  // Everything is styled with el.style so strict sites do not block it.
  function h(tag, css, text) {
    var el = document.createElement(tag);
    if (css) el.style.cssText = css;
    if (text != null) el.textContent = text;
    return el;
  }

  var host = h('div', 'all:initial;position:fixed;top:0;left:0;z-index:2147483647;');
  var root = host.attachShadow({ mode: 'open' });

  var FONT = 'font:13px/1.4 system-ui,-apple-system,Segoe UI,Roboto,sans-serif;';
  var BTN = FONT + 'cursor:pointer;border:0;border-radius:6px;padding:7px 10px;color:#fff;background:#3a3f4b;';

  var panel = h('div', FONT + 'position:fixed;top:14px;right:14px;width:270px;box-sizing:border-box;' +
    'background:#1e2129;color:#e8eaf0;border:1px solid #444a58;border-radius:10px;' +
    'box-shadow:0 8px 28px rgba(0,0,0,.45);padding:10px 12px 12px;');
  var head = h('div', 'display:flex;align-items:center;justify-content:space-between;cursor:move;user-select:none;margin-bottom:6px;');
  var title = h('div', 'font-weight:600;font-size:14px;', 'Scroll Saver');
  var closeBtn = h('button', BTN + 'background:transparent;padding:0 4px;font-size:18px;line-height:1;color:#aab;', '×');
  closeBtn.title = 'Close';
  head.appendChild(title); head.appendChild(closeBtn);

  var countEl = h('div', 'font-size:20px;font-weight:600;margin:2px 0;', '0 lines');
  var statusEl = h('div', 'color:#aab0c0;min-height:36px;margin-bottom:8px;', '');

  var row1 = h('div', 'display:flex;gap:6px;margin-bottom:6px;');
  var startBtn = h('button', BTN + 'flex:1;background:#2f7d4f;font-weight:600;', 'Start');
  var saveBtn = h('button', BTN + 'flex:1;', 'Save .txt');
  var copyBtn = h('button', BTN, 'Copy');
  row1.appendChild(startBtn); row1.appendChild(saveBtn); row1.appendChild(copyBtn);

  function makeSelect(options, value) {
    var s = h('select', FONT + 'flex:1;min-width:0;background:#2a2e38;color:#e8eaf0;border:1px solid #444a58;border-radius:6px;padding:5px;');
    for (var i = 0; i < options.length; i++) {
      var o = h('option', 'background:#2a2e38;color:#e8eaf0;', options[i][1]);
      o.value = options[i][0];
      s.appendChild(o);
    }
    s.value = value;
    return s;
  }
  var row2 = h('div', 'display:flex;gap:6px;margin-bottom:8px;');
  var dirSel = makeSelect([['up', 'Scroll up'], ['down', 'Scroll down']], state.dir);
  var speedSel = makeSelect([['slow', 'Slow'], ['normal', 'Normal'], ['fast', 'Fast']], state.speed);
  row2.appendChild(dirSel); row2.appendChild(speedSel);

  var pickBtn = h('button', BTN + 'width:100%;background:transparent;border:1px dashed #5a6070;color:#c8cde0;', 'Pick a different area');

  panel.appendChild(head); panel.appendChild(countEl); panel.appendChild(statusEl);
  panel.appendChild(row1); panel.appendChild(row2); panel.appendChild(pickBtn);

  var hl = h('div', 'position:fixed;display:none;pointer-events:none;box-sizing:border-box;' +
    'border:3px solid #4ea1ff;background:rgba(78,161,255,.10);border-radius:4px;');
  root.appendChild(hl);
  root.appendChild(panel);

  var hlTimer = null;
  function showHighlight(el) {
    var r = isRoot(el)
      ? { left: 0, top: 0, width: window.innerWidth, height: window.innerHeight }
      : el.getBoundingClientRect();
    hl.style.left = r.left + 'px'; hl.style.top = r.top + 'px';
    hl.style.width = r.width + 'px'; hl.style.height = r.height + 'px';
    hl.style.display = 'block';
  }
  function flashHighlight(el) {
    showHighlight(el);
    clearTimeout(hlTimer);
    hlTimer = setTimeout(function () { hl.style.display = 'none'; }, 1800);
  }

  function render(message) {
    var n = state.lines.length;
    countEl.textContent = n.toLocaleString() + (n === 1 ? ' line' : ' lines');
    if (message != null) statusEl.textContent = message + (state.gaps ? ' (' + state.gaps + ' possible gap' + (state.gaps > 1 ? 's' : '') + ')' : '');
    startBtn.textContent = state.running ? 'Pause' : (n ? 'Continue' : 'Start');
    startBtn.style.background = state.running ? '#8a5a1f' : '#2f7d4f';
    dirSel.value = state.dir;
    speedSel.value = state.speed;
  }

  // ---- picking an area by clicking it ------------------------------------
  function inPanel(e) {
    var path = e.composedPath ? e.composedPath() : [];
    return path.indexOf(host) !== -1;
  }
  function onPickMove(e) { if (!inPanel(e)) showHighlight(scrollableAncestor(e.target)); }
  function swallow(e) {
    if (inPanel(e)) return;
    e.preventDefault(); e.stopPropagation(); e.stopImmediatePropagation();
  }
  function onPickClick(e) {
    if (inPanel(e)) return;
    swallow(e);
    endPick();
    setTarget(scrollableAncestor(e.target));
    render('Area chosen. Press Start.');
  }
  function onPickKey(e) { if (e.key === 'Escape') { endPick(); hl.style.display = 'none'; render('Pick cancelled.'); } }
  var SWALLOWED = ['mousedown', 'mouseup', 'pointerdown', 'pointerup'];
  function startPick() {
    if (state.running) stop();
    state.picking = true;
    clearTimeout(hlTimer);
    render('Click the conversation you want to save. Esc cancels.');
    document.addEventListener('mousemove', onPickMove, true);
    document.addEventListener('click', onPickClick, true);
    document.addEventListener('keydown', onPickKey, true);
    SWALLOWED.forEach(function (t) { document.addEventListener(t, swallow, true); });
  }
  function endPick() {
    state.picking = false;
    document.removeEventListener('mousemove', onPickMove, true);
    document.removeEventListener('click', onPickClick, true);
    document.removeEventListener('keydown', onPickKey, true);
    SWALLOWED.forEach(function (t) { document.removeEventListener(t, swallow, true); });
  }

  // ---- buttons ------------------------------------------------------------
  startBtn.onclick = function () { if (state.running) stop(); else start(); };
  saveBtn.onclick = function () { save(); render('Saved to your Downloads.'); };
  copyBtn.onclick = copy;
  pickBtn.onclick = startPick;
  dirSel.onchange = function () { setDir(dirSel.value); render(); };
  speedSel.onchange = function () { state.speed = speedSel.value; };
  closeBtn.onclick = function () {
    if (state.dirty && !confirm('Close Scroll Saver without saving the ' + state.lines.length + ' captured lines?')) return;
    stop(); endPick();
    host.remove();
    delete window.__scrollSaver;
  };

  // drag the panel by its header
  head.onmousedown = function (e) {
    if (e.target === closeBtn) return;
    var r = panel.getBoundingClientRect(), dx = e.clientX - r.left, dy = e.clientY - r.top;
    function move(ev) {
      panel.style.left = Math.max(0, Math.min(window.innerWidth - 60, ev.clientX - dx)) + 'px';
      panel.style.top = Math.max(0, Math.min(window.innerHeight - 30, ev.clientY - dy)) + 'px';
      panel.style.right = 'auto';
    }
    function up() { document.removeEventListener('mousemove', move, true); document.removeEventListener('mouseup', up, true); }
    document.addEventListener('mousemove', move, true);
    document.addEventListener('mouseup', up, true);
    e.preventDefault();
  };

  document.documentElement.appendChild(host);
  setTarget(autoDetect());
  render('The highlighted area will be saved. Press Start, or pick a different area.');

  window.__scrollSaver = {
    show: function () { if (!host.isConnected) document.documentElement.appendChild(host); flashHighlight(state.target); },
    start: start,
    stop: stop,
    save: save,
    text: buildText,
    lines: orderedLines,
    state: state,
    merge: merge
  };
};

// install.html sets this flag so it can read the code without running it.
if (!window.__SCROLL_SAVER_NO_AUTORUN__) scrollSaverMain();
