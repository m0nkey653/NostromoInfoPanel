// Renders panel state. Data arrives through nostromo.apply(message): from the
// desktop host as WebView2 messages, or from demo.js in a plain browser.
// The page can ask the host for brightness, the settings window, and closing. It has no Discord commands.
const nostromo = (() => {
  const $ = id => document.getElementById(id);
  const PROCESSORS = [
    { name: 'CPU', temp: 'cpuTemp', load: 'cpuLoad', clock: 'cpuClock', power: 'cpuPower' },
    { name: 'GPU', temp: 'gpuTemp', load: 'gpuLoad', clock: 'gpuClock', power: 'gpuPower' },
  ];
  const GAUGES = [
    { id: 'memory', label: 'Memory', unit: '%', max: 100 },
    { id: 'vram', label: 'GPU memory', unit: '%', max: 100 },
    { id: 'diskLoad', label: 'Disk', unit: '%', max: 100 },
    { id: 'diskTemp', label: 'SSD temp', unit: '°C', max: 100 },
    { id: 'netDown', label: 'Net down', unit: ' MB/s', max: 125 },
    { id: 'netUp', label: 'Net up', unit: ' MB/s', max: 125 },
  ];
  const LIMITS = {
    cpuTemp: { label: 'CPU temp', unit: '°C', warn: 80, crit: 90 },
    gpuTemp: { label: 'GPU temp', unit: '°C', warn: 78, crit: 88 },
    diskTemp: { label: 'SSD temp', unit: '°C', warn: 70, crit: 80 },
    memory: { label: 'Memory', unit: '%', warn: 85, crit: 95 },
  };
  const HYSTERESIS = 3; // a reading must fall this far below a limit to clear it
  const LEVELS = ['Nominal', 'Caution', 'Warning'];
  const CLASSES = ['', 'warn', 'crit'];
  const HISTORY = 120; // seconds shown per graph, one sample each
  const LOG_LIMIT = 30;
  const CONTROLS_TIMEOUT = 8000; // ms without a touch
  const MAX_CHANNELS = 3;
  const BUSY = 6; // more people than this and the lists use two columns
  const host = window.chrome?.webview;
  const latest = {};
  const levels = {};
  let channels = null;

  function el(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined) node.textContent = text;
    return node;
  }
  const known = v => Number.isFinite(v); // null means the sensor is unavailable
  const show = (v, unit = '', digits = 0) => known(v) ? v.toFixed(digits) + unit : '--';

  // Places a decoration inside a graph, positioned by percentage.
  function mark(graph, className, position, text) {
    const node = el('span', className, text);
    Object.assign(node.style, position);
    graph.append(node);
    return node;
  }

  function drawScales(graph, limit) {
    for (let v = 0; v <= 100; v += 10) {
      const top = `${100 - v}%`;
      if (v % 20 === 0) {
        if (v) mark(graph, 'grid', { top });
        mark(graph, 'scale y', { top }, String(v));
      }
      mark(graph, 'tick y', { top });
    }
    for (let s = 0; s <= HISTORY; s += 10) {
      const left = `${100 - s / HISTORY * 100}%`;
      const major = s % 30 === 0;
      mark(graph, `tick x${major ? ' major' : ''}`, { left });
      if (major) mark(graph, 'scale x', { left }, s ? `-${s}s` : '0');
    }
    mark(graph, 'limit warn', { top: `${100 - limit.warn}%` }).dataset.value = limit.warn;
    mark(graph, 'limit crit', { top: `${100 - limit.crit}%` }).dataset.value = limit.crit;
  }

  for (const p of PROCESSORS) {
    const card = el('section', 'processor');
    card.setAttribute('aria-label', p.name);
    card.innerHTML = `
      <div class="plate"><h2>${p.name}</h2><span data-f="model"></span></div>
      <div class="readout">
        <b><span data-f="temp">--</span><small>°C</small></b>
        <div class="facts">
          <div><span>Load</span><em data-f="load">--</em></div>
          <div><span>Clock</span><em data-f="clock">--</em></div>
          <div><span>Power</span><em data-f="power">--</em></div>
        </div>
      </div>
      <div class="graph"><svg viewBox="0 0 ${HISTORY} 100" preserveAspectRatio="none">
        <path class="load"/><path class="temp"/></svg></div>
      <div class="key"><span><i class="k-temp"></i>Temp °C</span><span><i class="k-load"></i>Load %</span></div>`;
    $('processors').append(card);
    p.big = card.querySelector('b');
    p.graph = card.querySelector('svg');
    p.field = name => card.querySelector(`[data-f="${name}"]`);
    p.history = [];
    drawScales(card.querySelector('.graph'), LIMITS[p.temp]);
  }
  for (const g of GAUGES) {
    g.row = el('div', 'gauge');
    const top = el('div');
    const bar = el('div', 'bar');
    g.fill = el('i');
    g.value = el('span', 'value', '--');
    top.append(el('span', 'label', g.label), g.value);
    bar.append(g.fill);
    const limit = LIMITS[g.id];
    if (limit) for (const key of ['warn', 'crit']) mark(bar, `mark ${key}`, { left: `${limit[key] / g.max * 100}%` });
    g.row.append(top, bar);
    $('gauges').append(g.row);
  }

  function log(text) {
    const li = el('li');
    li.append(el('time', '', new Date().toTimeString().slice(0, 5)), el('span', '', text));
    $('log').append(li);
    while ($('log').children.length > LOG_LIMIT) $('log').firstChild.remove();
  }

  function duration(seconds) {
    if (!known(seconds)) return '--';
    const minutes = Math.floor(seconds / 60);
    const pad = n => String(n).padStart(2, '0');
    return `${Math.floor(minutes / 1440)}d ${pad(Math.floor(minutes / 60) % 24)}:${pad(minutes % 60)}`;
  }

  function hardware(names) {
    for (const p of PROCESSORS) p.field('model').textContent = names[p.name.toLowerCase()] ?? '';
  }

  function updateLevels() {
    for (const [id, limit] of Object.entries(LIMITS)) {
      const v = latest[id];
      const was = levels[id] ?? 0;
      const above = (threshold, level) => v >= threshold - (was >= level ? HYSTERESIS : 0);
      const level = !known(v) ? 0 : above(limit.crit, 2) ? 2 : above(limit.warn, 1) ? 1 : 0;
      if (level > was) log(`${limit.label} ${LEVELS[level].toLowerCase()}: ${show(v, limit.unit)}`);
      if (was && !level && known(v)) log(`${limit.label} back to nominal`);
      levels[id] = level;
    }
    const worst = Math.max(0, ...Object.values(levels));
    $('sys-state').textContent = LEVELS[worst];
    $('sys-state').className = CLASSES[worst];
  }

  function drawGraph(p) {
    const offset = HISTORY + 1 - p.history.length;
    const y = v => (100 - Math.min(100, Math.max(0, v))).toFixed(1);
    let line = '', pen = 'M';
    p.history.forEach((s, i) => {
      if (known(s.temp)) { line += `${pen}${offset + i} ${y(s.temp)}`; pen = 'L'; } else pen = 'M';
    });
    const area = p.history.map((s, i) => `L${offset + i} ${y(known(s.load) ? s.load : 0)}`).join('');
    p.graph.querySelector('.temp').setAttribute('d', line);
    p.graph.querySelector('.load').setAttribute('d', `M${offset} 100${area}L${HISTORY} 100Z`);
  }

  function sensors(values) {
    Object.assign(latest, values);
    updateLevels();
    $('uptime').textContent = duration(latest.uptime);
    for (const p of PROCESSORS) {
      const level = CLASSES[levels[p.temp] ?? 0];
      p.field('temp').textContent = show(latest[p.temp]);
      p.field('load').textContent = show(latest[p.load], '%');
      p.field('clock').textContent = show(latest[p.clock], ' GHz', 1);
      p.field('power').textContent = show(latest[p.power], ' W');
      p.big.className = level;
      p.graph.setAttribute('class', level);
      p.history.push({ temp: latest[p.temp], load: latest[p.load] });
      if (p.history.length > HISTORY + 1) p.history.shift();
      drawGraph(p);
    }
    for (const g of GAUGES) {
      const v = latest[g.id];
      g.value.textContent = show(v, g.unit);
      g.fill.style.transform = `scaleX(${known(v) ? Math.min(1, Math.max(0, v / g.max)) : 0})`;
      g.row.className = `gauge ${CLASSES[levels[g.id] ?? 0]}`;
    }
  }

  // Each channel: { id, name, members: [{ id, name, muted, deafened }] }
  function voice(next) {
    next = next.slice(0, MAX_CHANNELS);
    for (const c of next) {
      const old = channels?.find(o => o.id === c.id);
      if (!old) continue; // first sight of a channel: don't log everyone in it
      for (const m of c.members) if (!old.members.some(o => o.id === m.id)) log(`${m.name} joined ${c.name}`);
      for (const m of old.members) if (!c.members.some(o => o.id === m.id)) log(`${m.name} left ${c.name}`);
    }
    channels = next;
    $('channels').className = channels.reduce((n, c) => n + c.members.length, 0) > BUSY ? 'busy' : '';
    $('channels').replaceChildren(...channels.map(c => {
      const box = el('div', 'channel');
      const head = el('header');
      const list = el('ul');
      head.append(el('h2', '', c.name), el('span', '', c.members.length ? String(c.members.length) : 'Empty'));
      for (const m of c.members) {
        const quiet = m.deafened ? 'Deafened' : m.muted ? 'Muted' : '';
        const li = el('li');
        li.append(el('b', '', m.name), el('span', '', quiet));
        list.append(li);
      }
      box.append(head, list);
      return box;
    }));
  }

  // Control bar: a tap opens it, and it closes after a while. The slider's level is remembered.
  // gameLevel applies only until a full-screen game ends; moving the slider then changes it for that game alone.
  const display = { brightness: 100, gameLevel: null, blank: false, backlight: false };
  let hideTimer;

  function showControls(open) {
    $('controls').hidden = !open;
    clearTimeout(hideTimer);
    if (open) hideTimer = setTimeout(showControls, CONTROLS_TIMEOUT, false);
  }
  function drawDisplay() {
    const level = display.gameLevel ?? display.brightness;
    $('blank').hidden = !display.blank;
    // Without backlight control, darken the picture instead; never so far that the controls disappear.
    $('shade').style.opacity = display.backlight ? 0 : Math.min(.9, 1 - level / 100);
    $('level').value = level;
    $('level-value').textContent = `${level}%`;
  }
  function changeDisplay(change, save = false) {
    Object.assign(display, change);
    drawDisplay();
    const now = display.blank ? 0 : display.gameLevel ?? display.brightness;
    host?.postMessage({ type: 'display', now, brightness: display.brightness, save });
  }
  function game(playing, level) {
    if (playing && level < display.brightness) {
      changeDisplay({ gameLevel: level });
      log('Full screen: dimmed');
    } else if (!playing) changeDisplay({ gameLevel: null });
  }

  $('stage').addEventListener('click', e => {
    if (!e.target.closest('#controls')) return showControls($('controls').hidden);
    showControls(true);
    const { send } = e.target.dataset;
    if (send) { showControls(false); host?.postMessage({ type: send }); }
  });
  $('blank-now').addEventListener('click', e => { e.stopPropagation(); showControls(false); changeDisplay({ blank: true }); });
  $('blank').addEventListener('click', () => changeDisplay({ blank: false }));
  $('level').addEventListener('input', e => {
    showControls(true);
    changeDisplay({ [display.gameLevel === null ? 'brightness' : 'gameLevel']: Number(e.target.value) });
  });
  $('level').addEventListener('change', () => changeDisplay({}, display.gameLevel === null));
  for (const b of document.querySelectorAll('[data-send]')) b.hidden = !host;

  function apply(message) {
    if (message.type === 'sensors') sensors(message.values);
    else if (message.type === 'hardware') hardware(message.names);
    else if (message.type === 'voice') voice(message.channels);
    else if (message.type === 'log') log(message.text);
    else if (message.type === 'link') $('link').textContent = message.text;
    else if (message.type === 'game') game(message.playing, message.level);
    else if (message.type === 'display') {
      const { brightness, backlight } = message;
      Object.assign(display, { brightness, backlight });
      drawDisplay();
    }
  }

  function tick() {
    const now = new Date();
    $('clock').textContent = now.toTimeString().slice(0, 8);
    $('date').textContent = now.toLocaleDateString(undefined, { day: '2-digit', month: 'short', year: 'numeric' });
  }
  function fit() {
    const scale = Math.min(innerWidth / 2560, innerHeight / 733);
    const x = (innerWidth - 2560 * scale) / 2;
    const y = (innerHeight - 733 * scale) / 2;
    $('stage').style.transform = `translate(${x}px, ${y}px) scale(${scale})`;
  }

  addEventListener('resize', fit);
  addEventListener('contextmenu', e => e.preventDefault());
  host?.addEventListener('message', e => apply(e.data));
  fit(); tick(); drawDisplay();
  setInterval(tick, 1000);

  return { apply, hosted: Boolean(host) };
})();
