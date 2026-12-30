// The viewer inside a recording that the DAQiFi app exported as one HTML file.
// It reads the blocks that SharedPageEncoder.cs and SharedPageWriter.cs wrote. It loads nothing and
// sends nothing: the policy in the head of the file refuses every request.
// Text from the sender (names, title) only ever goes into textContent and fillText.
(async () => {
  'use strict';
  const VERSION = 1;
  const TICKS = 10_000_000;                       // in one second
  const EPOCH = 621_355_968_000_000_000n;         // 1970-01-01 in ticks
  const STEP = 16;                                // readings in one step of the fine overview
  const $ = id => document.getElementById(id);

  // ---------------------------------------------------------------- Blocks
  const unpackText = text => {
    if (Uint8Array.fromBase64) return Uint8Array.fromBase64(text);
    const chars = atob(text), bytes = new Uint8Array(chars.length);
    for (let i = 0; i < chars.length; i++) bytes[i] = chars.charCodeAt(i);
    return bytes;
  };
  const unpack = async text => {
    const stream = new Blob([unpackText(text)]).stream().pipeThrough(new DecompressionStream('gzip'));
    return new Uint8Array(await new Response(stream).arrayBuffer());
  };
  const joinPlanes = (bytes, count, width) => {
    const result = new Uint8Array(count * width);
    for (let plane = 0; plane < width; plane++) {
      for (let i = 0, from = plane * count, to = plane; i < count; i++, to += width) result[to] = bytes[from + i];
    }
    return result.buffer;
  };
  const doubles = async text => {
    if (!text || text === '=') return new Float64Array(0);
    const bytes = await unpack(text);
    return new Float64Array(joinPlanes(bytes, bytes.length / 8, 8));
  };
  const readTimes = async text => {
    const bytes = await unpack(text), data = new DataView(bytes.buffer), width = bytes[0], n = data.getUint32(4, true);
    const ticks = new Float64Array(n);
    let at = data.getFloat64(8, true), step = data.getFloat64(16, true);
    if (n > 0) ticks[0] = at;
    if (n > 1) ticks[1] = at += step;
    for (let i = 2, p = 24; i < n; i++, p += width) {
      step += width === 2 ? data.getInt16(p, true) : width === 4 ? data.getInt32(p, true) : data.getFloat64(p, true);
      ticks[i] = at += step;
    }
    return ticks;
  };
  // A sorted list of values at equal distances: a line, and how far each value is from it.
  const readGrid = (bytes, at, size) => {
    const [origin, step, first, odd] = new Float64Array(bytes.slice(at, at + 32).buffer);
    const short = (from, count) => new Uint16Array(joinPlanes(bytes.subarray(from), count, 2));
    const free = short(at + 32, size), off = short(at + 32 + 2 * size, size), list = new Float64Array(size), bits = new BigInt64Array(list.buffer);
    for (let i = 0, place = first - 1; i < size; i++) {
      place += free[i] + 1;
      list[i] = origin + place * step;
      if (off[i]) bits[i] += BigInt(off[i] & 1 ? -(off[i] + 1) / 2 : off[i] / 2);
    }
    at += 32 + 4 * size;
    const where = short(at, odd), exact = new Float64Array(joinPlanes(bytes.subarray(at + 2 * odd), odd, 8));
    for (let i = 0; i < odd; i++) list[where[i]] = exact[i];
    return [list, at + 10 * odd];
  };
  // The readings of one channel in one part: a list of different values and an index for each reading,
  // or the values as they are. `rows` has the row of each reading when some rows have none.
  const readValues = async (text, rowCount) => {
    if (!text) return { count: 0, list: null, index: null, values: new Float64Array(0), rows: new Uint32Array(0) };
    const bytes = await unpack(text), data = new DataView(bytes.buffer);
    const kind = bytes[0], stepped = bytes[1] === 1, count = data.getUint32(4, true), size = data.getUint32(8, true);
    let at = 16, rows = null;
    if (bytes[2]) {
      rows = new Uint32Array(count);
      for (let row = 0, k = 0; row < rowCount; row++) if (bytes[at + (row >> 3)] & (1 << (row & 7))) rows[k++] = row;
      at += (rowCount + 7) >> 3;
    } else if (count !== rowCount) throw new Error('count');
    if (kind === 3) return { count, list: null, index: null, rows, values: new Float64Array(joinPlanes(bytes.subarray(at), count, 8)) };
    let list;
    if (bytes[3]) [list, at] = readGrid(bytes, at, size);
    else { list = new Float64Array(joinPlanes(bytes.subarray(at), size, 8)); at += size * 8; }
    let index;
    if (size === 1) index = new Uint8Array(count);
    else if (kind === 1) index = bytes.slice(at, at + count);
    else index = new Uint16Array(joinPlanes(bytes.subarray(at), count, 2));
    if (stepped) for (let i = 1; i < count; i++) index[i] += index[i - 1];   // wraps, as the writer does
    return { count, list, index, rows, values: null };
  };

  // ---------------------------------------------------------------- Open
  const plain = $('plain'), app = $('app');
  const notice = text => { const box = $('notice'); box.textContent = text; box.hidden = !text; };
  const refuse = text => { $('why').textContent = text; };
  if (typeof DecompressionStream !== 'function' || typeof HTMLDialogElement !== 'function') {
    refuse('This browser is too old for the viewer in this file. Use Chrome or Edge 103, Safari 16.4, Firefox 113 or a later one.');
    return;
  }

  let info, bucketFirst, bucketLast, facts;
  const channels = [];
  try {
    const lines = $('overview').textContent.split('\n');
    info = JSON.parse(new TextDecoder().decode(await unpack(lines[0])));
    if (info.version !== VERSION) throw new Error('version');
    [bucketFirst, bucketLast, facts] = await Promise.all([doubles(lines[1]), doubles(lines[2]), doubles(lines[3])]);
    await Promise.all(info.channels.map(async (channel, c) => {
      const [min, max, gaps] = await Promise.all([doubles(lines[4 + 3 * c]), doubles(lines[5 + 3 * c]), doubles(lines[6 + 3 * c])]);
      channels[c] = { ...channel, c, on: true, min, max, gaps, sameGaps: lines[6 + 3 * c] === '=' };
    }));
    for (const channel of channels) if (channel.sameGaps && channel.c > 0) channel.gaps = channels[channel.c - 1].gaps;
  } catch {
    refuse('The start of this file is damaged, so its viewer cannot open it. Ask the sender for the file again. The facts and the picture here can be damaged too.');
    return;
  }

  const parts = info.parts.map(([rows, first, last, buckets]) => ({ rows, first, last, buckets }));
  let rowSum = 0, bucketSum = 0;
  parts.forEach((part, p) => {
    Object.assign(part, { p, row: rowSum, bucket: bucketSum, state: '' });
    rowSum += part.rows; bucketSum += part.buckets;
  });
  const end = Math.max(1, parts[parts.length - 1].last);
  const PERIOD = Math.max(1, info.period);
  const START_MS = Number((BigInt(info.start) - EPOCH) / 10_000n), START_REST = Number((BigInt(info.start) - EPOCH) % 10_000n);
  let view = { a: 0, b: end }, cursor = null, marks = null, separate = channels.length > 8, fit = true, clock = 'recorded';

  // ---------------------------------------------------------------- Parts, unpacked when they are needed
  const cache = new Map();            // "p:c" and "p:t" -> { size, value }
  const waiting = new Map();          // the same keys -> promise
  let cacheBytes = 0, cacheLimit = 96e6;
  const keep = (key, value, size) => {
    cache.set(key, { value, size });
    cacheBytes += size;
  };
  const peek = key => {
    const entry = cache.get(key);
    if (entry) { cache.delete(key); cache.set(key, entry); }      // now the newest one
    return entry?.value;
  };
  const forget = () => {
    for (const [key, entry] of cache) {
      if (cacheBytes <= cacheLimit) return;
      cache.delete(key);
      cacheBytes -= entry.size;
    }
  };
  const texts = [];                   // the last few parts as lines of text
  const lineOf = (p, line) => {
    let entry = texts.find(t => t.p === p);
    if (!entry) {
      const node = $('p' + p);
      if (!node) throw new Error('missing');
      entry = { p, lines: node.textContent.split('\n') };
      texts.unshift(entry);
      texts.length = Math.min(texts.length, 3);
    }
    if (line >= entry.lines.length) throw new Error('short');
    return entry.lines[line];
  };
  /** False while the browser still reads this part of the file. */
  const arrived = p => document.readyState !== 'loading' || Boolean($('p' + (p + 1)) || $('end'));
  const failed = p => {
    if (parts[p].state === 'bad' || !arrived(p)) return;
    parts[p].state = 'bad';
    tellBad();
    redraw();
  };
  const tellBad = () => {
    const bad = parts.filter(part => part.state === 'bad');
    if (!bad.length) return;
    const where = bad.slice(0, 3).map(part => `${clockText(part.first, 0)} to ${clockText(part.last, 0)}`).join(', ');
    notice(`This file is damaged or not complete. ${bad.length} of ${parts.length} parts cannot be read: ${where}${bad.length > 3 ? ' and more' : ''}. Nothing is shown for them. Ask the sender for the file again.`);
  };
  const load = (key, make) => {
    const have = peek(key);
    if (have) return Promise.resolve(have);
    let promise = waiting.get(key);
    if (!promise) {
      promise = make().finally(() => waiting.delete(key));
      waiting.set(key, promise);
    }
    return promise;
  };
  const partTimes = p => load(p + ':t', async () => {
    const ticks = await readTimes(lineOf(p, 0)), part = parts[p];
    if (ticks.length !== part.rows || ticks[0] !== part.first || ticks[ticks.length - 1] !== part.last) throw new Error('times');
    keep(p + ':t', ticks, ticks.byteLength);
    return ticks;
  });
  // One channel of a part, ready to draw: times, values, and the lowest and highest of each 16 readings.
  const partChannel = (p, c) => load(p + ':' + c, async () => {
    const ticks = await partTimes(p), raw = await readValues(lineOf(p, c + 1), parts[p].rows);
    const { count, list, index, rows } = raw;
    let values = raw.values, times = ticks;
    if (!values) {
      values = new Float64Array(count);
      for (let i = 0; i < count; i++) values[i] = list[index[i]];
    }
    if (rows) {
      times = new Float64Array(count);
      for (let i = 0; i < count; i++) times[i] = ticks[rows[i]];
    }
    const steps = Math.ceil(count / STEP), low = new Float64Array(steps), high = new Float64Array(steps);
    for (let s = 0; s < steps; s++) {
      let min = Infinity, max = -Infinity;
      for (let i = s * STEP, stop = Math.min(count, i + STEP); i < stop; i++) {
        const v = values[i];
        if (v < min && v !== -Infinity) min = v;
        if (v > max && v !== Infinity) max = v;
      }
      low[s] = min; high[s] = max;
    }
    const value = { times, values, low, high };
    keep(p + ':' + c, value, values.byteLength + low.byteLength * 2 + (rows ? times.byteLength : 0));
    return value;
  });
  let wanted = [], running = 0;
  const want = list => { wanted = list; pump(); };
  const pump = () => {
    while (running < 8 && wanted.length) {
      const [p, c] = wanted.shift();
      if (parts[p].state === 'bad' || cache.has(p + ':' + c)) continue;
      running++;
      partChannel(p, c).catch(() => failed(p)).finally(() => { running--; redraw(); pump(); });
    }
    if (!running && !wanted.length) forget();
  };
  /** The first position in a sorted list whose value is >= x. */
  const lower = (list, x, from = 0, to = list.length) => {
    while (from < to) { const mid = (from + to) >> 1; if (list[mid] < x) from = mid + 1; else to = mid; }
    return from;
  };
  const partAt = x => {               // the last part that starts at x or before it
    let from = 0, to = parts.length;
    while (from < to) { const mid = (from + to) >> 1; if (parts[mid].first <= x) from = mid + 1; else to = mid; }
    return Math.max(0, from - 1);
  };

  // ---------------------------------------------------------------- Numbers and times as text
  const number = v => {
    if (v === undefined || v === null) return '';
    if (!Number.isFinite(v)) return Number.isNaN(v) ? 'no number' : v > 0 ? '∞' : '−∞';
    const size = Math.abs(v);
    const text = size !== 0 && (size >= 1e7 || size < 1e-4) ? v.toExponential(5).replace(/\.?0+e/, 'e') : String(+v.toPrecision(6));
    return text.replace('-', '−');
  };
  const two = n => String(n).padStart(2, '0');
  /** Milliseconds since 1970 on the recorded clock, and the ticks below one millisecond. */
  const moment = ticks => {
    const sum = START_REST + ticks, ms = Math.floor(sum / 10_000);
    return [START_MS + ms, sum - ms * 10_000];
  };
  /** The parts of a clock reading, in the zone that the user chose. */
  const reading = ticks => {
    const [ms, rest] = moment(Math.round(ticks));
    if (clock === 'local') {
      const d = new Date(ms - info.offset * 60_000);
      return { y: d.getFullYear(), m: d.getMonth() + 1, d: d.getDate(), h: d.getHours(), min: d.getMinutes(), s: d.getSeconds(), part: d.getMilliseconds() * 10_000 + rest, offset: -d.getTimezoneOffset() };
    }
    const d = new Date(ms);
    return { y: d.getUTCFullYear(), m: d.getUTCMonth() + 1, d: d.getUTCDate(), h: d.getUTCHours(), min: d.getUTCMinutes(), s: d.getUTCSeconds(), part: d.getUTCMilliseconds() * 10_000 + rest, offset: info.offset };
  };
  const zone = minutes => `UTC${minutes < 0 ? '−' : '+'}${two(Math.trunc(Math.abs(minutes) / 60))}:${two(Math.abs(minutes) % 60)}`;
  const elapsed = (ticks, digits) => {
    const sign = ticks < 0 ? '−' : '', scale = 10 ** digits;
    let units = Math.round(Math.abs(ticks) / TICKS * scale);
    const seconds = Math.floor(units / scale), h = Math.floor(seconds / 3600);
    units -= seconds * scale;
    return `${sign}${h}:${two(Math.floor(seconds / 60) % 60)}:${two(seconds % 60)}${digits ? '.' + String(units).padStart(digits, '0') : ''}`;
  };
  const clockText = (ticks, digits) => {
    if (clock === 'elapsed') return elapsed(ticks, digits);
    const t = reading(ticks);
    return `${two(t.h)}:${two(t.min)}:${two(t.s)}${digits ? '.' + String(t.part).padStart(7, '0').slice(0, digits) : ''}`;
  };
  const fullText = ticks => {
    if (clock === 'elapsed') return `${elapsed(ticks, 7)} since the start`;
    const t = reading(ticks);
    return `${t.y}-${two(t.m)}-${two(t.d)} ${two(t.h)}:${two(t.min)}:${two(t.s)}.${String(t.part).padStart(7, '0')} (${zone(t.offset)})`;
  };
  const span = ticks => {
    const s = Math.abs(ticks) / TICKS, sign = ticks < 0 ? '−' : '';
    if (s >= 3600) return sign + elapsed(Math.abs(ticks), 3);
    if (s >= 1) return `${sign}${+s.toFixed(7)} s`;
    return s >= 1e-3 ? `${sign}${+(s * 1e3).toFixed(4)} ms` : `${sign}${+(s * 1e6).toFixed(1)} µs`;
  };

  // ---------------------------------------------------------------- Drawing
  const plot = $('plot'), map = $('map'), pen = plot.getContext('2d'), mapPen = map.getContext('2d');
  const RIGHT = 8, TOP = 14, BOTTOM = 34;
  let LEFT = 62;                      // wider when the names of the lanes stand there
  let colors = {}, box = { w: 0, h: 0 }, mapPicture = null;
  const readColors = () => {
    const style = getComputedStyle(document.documentElement);
    for (const name of ['surface', 'ink', 'quiet', 'rule', 'grid', 'accent', 'gap', 'gap-fill', 'bad-fill', 's1', 's2', 's3', 's4', 's5', 's6', 's7', 's8']) colors[name] = style.getPropertyValue('--' + name).trim();
    mapPicture = null;
  };
  const colorOf = c => colors['s' + (c % 8 + 1)];
  const size = (canvas, context) => {
    const w = canvas.clientWidth, h = canvas.clientHeight, ratio = Math.min(devicePixelRatio || 1, 3);
    if (canvas.width !== Math.round(w * ratio) || canvas.height !== Math.round(h * ratio)) {
      canvas.width = Math.round(w * ratio); canvas.height = Math.round(h * ratio);
    }
    context.setTransform(ratio, 0, 0, ratio, 0, 0);
    return { w, h };
  };
  let asked = false;
  const redraw = () => { if (!asked) { asked = true; requestAnimationFrame(() => { asked = false; draw(); }); } };
  const xOf = t => LEFT + (t - view.a) / (view.b - view.a) * (box.w - LEFT - RIGHT);
  const tOf = x => view.a + (x - LEFT) / (box.w - LEFT - RIGHT) * (view.b - view.a);

  /** Which channels share a lane. A digital line has a small lane of its own. */
  const lanes = () => {
    const shown = channels.filter(channel => channel.on), result = [];
    for (const channel of shown) {
      if (channel.digital || separate) { result.push({ channels: [channel], weight: channel.digital ? 0.45 : 1, unit: channel.unit }); continue; }
      const lane = result.find(l => !l.channels[0].digital && l.unit === channel.unit);
      if (lane) lane.channels.push(channel); else result.push({ channels: [channel], weight: 1, unit: channel.unit });
    }
    const small = separate ? 1 : result.some(l => l.weight === 1) ? 0.16 : 1;
    if (!separate) for (const lane of result) if (lane.channels[0].digital) lane.weight = small;
    const space = box.h - TOP - BOTTOM, sum = result.reduce((s, l) => s + l.weight, 0);
    let y = TOP;
    for (const lane of result) { lane.y = y; lane.h = space * lane.weight / sum; y += lane.h; }
    return result;
  };
  const niceStep = (range, count) => {
    const raw = range / count, power = 10 ** Math.floor(Math.log10(raw)), part = raw / power;
    return (part <= 1 ? 1 : part <= 2 ? 2 : part <= 5 ? 5 : 10) * power;
  };
  const TIME_STEPS = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600, 43200, 86400, 172800, 604800, 2592000];
  const timeStep = seconds => seconds < 1 ? niceStep(seconds, 1) : TIME_STEPS.find(s => s >= seconds) ?? niceStep(seconds, 1);

  /**
   * The lowest and highest value of a channel in each column of the screen, from the finest data that is
   * ready. `points` has the readings themselves when there are few of them.
   */
  const columns = (channel, detail, w) => {
    const low = new Float64Array(w).fill(Infinity), high = new Float64Array(w).fill(-Infinity);
    const scale = w / (view.b - view.a), a = view.a;
    const put = (t0, t1, min, max) => {
      let x0 = Math.floor((t0 - a) * scale), x1 = Math.floor((t1 - a) * scale);
      if (x1 < 0 || t0 > view.b) return;
      x0 = Math.max(0, Math.min(w - 1, x0));
      if (x1 >= w) x1 = w - 1;
      for (let x = x0; x <= x1; x++) { if (min < low[x]) low[x] = min; if (max > high[x]) high[x] = max; }
    };
    const pieces = [], bad = [];        // bad: when each part that cannot be read starts
    let readings = 0, whole = true, cut = false;
    for (let p = detail.from; p <= detail.to; p++) {
      const part = parts[p], ready = detail.fine ? peek(p + ':' + channel.c) : null;
      if (part.state === 'bad') { bad.push(part.first); cut = true; continue; }
      if (ready) {
        // One reading more on each side, so that the line goes on to the edge.
        const from = Math.max(0, lower(ready.times, view.a) - 1), to = Math.min(ready.times.length, lower(ready.times, view.b) + 1);
        readings += to - from;
        pieces.push({ ready, from, to, cut });
        cut = false;
      } else {
        whole = false;
        for (let b = Math.max(part.bucket, lower(bucketLast, view.a, part.bucket, part.bucket + part.buckets)), stop = part.bucket + part.buckets; b < stop && bucketFirst[b] <= view.b; b++) {
          if (channel.min[b] <= channel.max[b]) put(bucketFirst[b], bucketLast[b], channel.min[b], channel.max[b]);
        }
      }
    }
    if (whole && readings <= w * 1.5) return { pieces, readings, bad };
    for (const { ready: { times, values, low: l, high: h }, from, to } of pieces) {
      let i = from;
      if (to - from > w * STEP) {
        for (; i < to && i % STEP; i++) if (Number.isFinite(values[i])) put(times[i], times[i], values[i], values[i]);
        for (; i + STEP <= to; i += STEP) {
          const s = i / STEP, t1 = times[i + STEP - 1];
          // A long step can have a gap in it. Then use its readings one by one.
          if ((t1 - times[i]) * scale > 2) { for (let k = i; k < i + STEP; k++) if (Number.isFinite(values[k])) put(times[k], times[k], values[k], values[k]); }
          else if (l[s] <= h[s]) put(times[i], t1, l[s], h[s]);
        }
      }
      for (; i < to; i++) if (Number.isFinite(values[i])) put(times[i], times[i], values[i], values[i]);
    }
    return { low, high, bad };
  };
  const rangeOf = (lane, drawn) => {
    let min = Infinity, max = -Infinity;
    for (const channel of lane.channels) {
      if (channel.digital) return [-0.15, 1.15];
      const shape = fit ? drawn.get(channel) : null;
      if (shape?.pieces) {
        for (const { ready, from, to } of shape.pieces) for (let i = from; i < to; i++) { const v = ready.values[i]; if (v < min && v !== -Infinity) min = v; if (v > max && v !== Infinity) max = v; }
      } else if (shape) {
        for (let x = 0; x < shape.low.length; x++) { if (shape.low[x] < min) min = shape.low[x]; if (shape.high[x] > max) max = shape.high[x]; }
      } else {
        for (let p = 0; p < parts.length; p++) { const at = (p * channels.length + channel.c) * 5; if (facts[at + 2] < min) min = facts[at + 2]; if (facts[at + 3] > max) max = facts[at + 3]; }
      }
    }
    if (min > max) return [0, 1];
    // Also when only the last bits differ: no axis has steps that small.
    if (max - min <= Math.max(Math.abs(min), Math.abs(max)) * 1e-12) { const pad = Math.abs(min) * 0.05 || 1; return [min - pad, max + pad]; }
    const pad = (max - min) * 0.06;
    return Number.isFinite(max - min) ? [min - pad, max + pad] : [min / 2, max / 2];
  };

  const drawLine = (context, channel, shape, yOf, left, w, a, b) => {
    const scale = w / (b - a), gaps = channel.gaps, dash = channel.c >= 8 && !separate;
    context.strokeStyle = colorOf(channel.c);
    context.fillStyle = context.strokeStyle;
    context.lineWidth = shape.pieces ? 1.75 : 1.25;
    context.beginPath();
    // The gaps are pairs: the last reading before the gap, the first one after it.
    if (shape.pieces) {
      let last = null, yLast = 0, g = 0;
      const dots = shape.readings < w / 8;
      const spots = [];
      for (const { ready: { times, values }, from, to, cut } of shape.pieces) {
        if (cut) last = null;
        for (let i = from; i < to; i++) {
          const t = times[i], v = values[i];
          if (!Number.isFinite(v)) { last = null; continue; }
          let broken = last === null;
          if (!broken) {
            while (2 * g < gaps.length && gaps[2 * g + 1] <= last) g++;
            broken = 2 * g < gaps.length && gaps[2 * g] >= last && gaps[2 * g + 1] <= t;
          }
          const x = left + (t - a) * scale, y = yOf(v);
          if (broken) { context.moveTo(x, y); spots.push(x, y, true); }
          else {
            if (channel.digital) context.lineTo(x, yLast);
            context.lineTo(x, y);
            spots.push(x, y, false);
          }
          last = t; yLast = y;
        }
      }
      if (dash) context.setLineDash([9, 5]);
      context.stroke();
      context.setLineDash([]);
      // A reading on its own has no line, so it always gets a dot.
      for (let i = 0; i < spots.length; i += 3) {
        if (dots || (spots[i + 2] && (i + 3 >= spots.length || spots[i + 5]))) { context.beginPath(); context.arc(spots[i], spots[i + 1], 2.5, 0, 7); context.fill(); }
      }
      return;
    }
    // One rectangle in each column. A line through all columns takes Firefox ten times as long to draw.
    let before = -1, g = 0, topBefore = 0, endBefore = 0;
    const { low, high } = shape, breaks = shape.bad.map(t => Math.floor((t - a) * scale));
    for (let x = 0; x < w; x++) {
      if (!(low[x] <= high[x])) continue;
      let joined = before >= 0;
      // A gap breaks the line when it is over any of the time between the last column and this one.
      while (2 * g < gaps.length && (gaps[2 * g + 1] - a) * scale <= before + 1) g++;
      if (joined && 2 * g < gaps.length && (gaps[2 * g] - a) * scale < x) joined = false;
      if (joined && breaks.some(at => at >= before && at <= x)) joined = false;
      const top = yOf(high[x]) - 0.6, end = yOf(low[x]) + 0.6;
      let from = top, to = end;
      if (joined && x === before + 1) {
        // Up to the last column, or down to it: then the signal has no hole at a step.
        from = Math.min(top, endBefore - 1.2); to = Math.max(end, topBefore + 1.2);
      } else if (joined) {
        // Columns without a reading, where a channel is slower than the others.
        const up = end < topBefore, down = top > endBefore, level = (Math.max(top, topBefore) + Math.min(end, endBefore)) / 2;
        context.beginPath();
        context.moveTo(left + before + 0.5, up ? topBefore + 0.6 : down ? endBefore - 0.6 : level);
        context.lineTo(left + x + 0.5, up ? end - 0.6 : down ? top + 0.6 : level);
        context.stroke();
      }
      context.fillRect(left + x, from, 1, to - from);
      before = x; topBefore = top; endBefore = end;
    }
  };

  const shownGaps = () => [...new Set(channels.filter(channel => channel.on).map(channel => channel.gaps))].filter(list => list.length);

  const FONT = '11px system-ui, sans-serif';
  const laneText = (lane, count) => lane.channels.length === 1 && count > 1 ? lane.channels[0].name + (lane.unit ? ` (${lane.unit})` : '') : lane.unit ?? '';
  /** The text, cut with an ellipsis where it gets wider than the space. */
  const cut = (text, space) => {
    if (pen.measureText(text).width <= space) return text;
    const letters = [...text.slice(0, 200)];
    while (letters.length && pen.measureText(letters.join('') + '…').width > space) letters.pop();
    return letters.join('') + '…';
  };
  let first = true;
  const draw = () => {
    box = size(plot, pen);
    const all = lanes(), shown = all.flatMap(lane => lane.channels), gutter = box.w >= 700;
    pen.font = FONT;
    // A whole number: the columns of the signal are one pixel wide and must not fall between two.
    LEFT = gutter ? 62 + Math.ceil(Math.min(150, Math.max(0, ...all.map(lane => pen.measureText(laneText(lane, all.length).slice(0, 60)).width + 6)))) : 62;
    const w = Math.max(1, Math.floor(box.w - LEFT - RIGHT));
    pen.fillStyle = colors.surface;
    pen.fillRect(0, 0, box.w, box.h);

    // How much detail this view needs, and which parts that is.
    const from = partAt(view.a), to = partAt(view.b), rows = rowAt(view.b) - rowAt(view.a);
    const detail = { from: Math.max(0, view.a <= parts[from].first ? from - 1 : from), to: Math.min(parts.length - 1, view.b >= parts[to].last ? to + 1 : to), fine: rows <= w * 256 };
    const strip = stripNeeds().filter(([p]) => arrived(p));
    if (detail.fine) {
      const need = [];
      for (let p = detail.from; p <= detail.to; p++) if (arrived(p)) for (const channel of shown) if (!peek(p + ':' + channel.c)) need.push([p, channel.c]);
      const middle = (from + to) / 2;
      need.sort((x, y) => Math.abs(x[0] - middle) - Math.abs(y[0] - middle));
      const bytes = (detail.to - detail.from + 1) * (shown.length * 2.2 + 1) * 32768 * 8;      // a channel that misses rows has its own times
      cacheLimit = Math.max(box.w < 600 ? 48e6 : 96e6, bytes * 1.5);
      want(need.concat(strip));
    } else want(strip);

    const drawn = new Map(shown.map(channel => [channel, columns(channel, detail, w)]));
    const fontSize = 11;

    // Parts of the file that cannot be read.
    for (const part of parts) {
      if (part.state !== 'bad' || part.last < view.a || part.first > view.b) continue;
      const x0 = Math.max(LEFT, xOf(part.first)), x1 = Math.min(box.w - RIGHT, xOf(part.last));
      pen.fillStyle = colors['bad-fill'];
      pen.fillRect(x0, TOP, Math.max(1, x1 - x0), box.h - TOP - BOTTOM);
    }

    // Gaps: a mark at the top for each one, at least two pixels wide, and a soft field when there is space.
    for (const gaps of shownGaps()) {
      let drawnTo = -1;
      for (let g = firstGap(gaps, view.a); 2 * g < gaps.length && gaps[2 * g] < view.b; g++) {
        const x0 = Math.max(LEFT, xOf(gaps[2 * g])), x1 = Math.min(box.w - RIGHT, xOf(gaps[2 * g + 1])), width = Math.max(2, x1 - x0);
        if (x0 + width <= drawnTo) continue;
        drawnTo = x0 + width;
        if (width > 3) { pen.fillStyle = colors['gap-fill']; pen.fillRect(x0, TOP, width, box.h - TOP - BOTTOM); }
        pen.fillStyle = colors.gap;
        pen.fillRect(x0, 0, width, 4);
        const text = `no readings, ${span(gaps[2 * g + 1] - gaps[2 * g])}`;
        if (width > pen.measureText(text).width + 8) { pen.textAlign = 'center'; pen.textBaseline = 'top'; pen.fillText(text, x0 + width / 2, TOP + 3); }
      }
    }

    // Time axis.
    pen.textBaseline = 'top';
    const seconds = (view.b - view.a) / TICKS, step = timeStep(seconds / Math.max(2, w / 110)) * TICKS;
    const digits = Math.min(7, Math.max(0, Math.ceil(-Math.log10(step / TICKS) - 1e-9)));
    let shift = 0;
    if (clock !== 'elapsed') { const t = reading(view.a); shift = ((t.h * 60 + t.min) * 60 + t.s) * TICKS + t.part - Math.round(view.a); }
    pen.textAlign = 'center';
    for (let k = Math.ceil((view.a + shift) / step - 1e-9); k * step - shift <= view.b; k++) {
      const t = k * step - shift, x = xOf(t);
      pen.fillStyle = colors.grid;
      pen.fillRect(Math.round(x), TOP, 1, box.h - TOP - BOTTOM);
      pen.fillStyle = colors.quiet;
      const text = clockText(Math.round(t), digits), half = pen.measureText(text).width / 2;
      if (x - half >= LEFT - 30 && x + half <= box.w) pen.fillText(text, x, box.h - BOTTOM + 5);
    }
    pen.textAlign = 'left';
    if (clock !== 'elapsed') {
      const t = reading(view.a), e = reading(view.b);
      const day = r => `${r.y}-${two(r.m)}-${two(r.d)}`;
      pen.fillText(`${day(t)}${day(e) !== day(t) ? ' to ' + day(e) : ''}  ${zone(t.offset)}${e.offset !== t.offset ? ' to ' + zone(e.offset) : ''}${clock === 'local' ? '  (your clock)' : ''}`, LEFT, box.h - 14);
    } else pen.fillText('hours:minutes:seconds since the start', LEFT, box.h - 14);

    // Lanes.
    for (const lane of all) {
      const [min, max] = rangeOf(lane, drawn), y0 = lane.y + lane.h - 3, scale = (lane.h - 6) / (max - min), yOf = v => y0 - (v - min) * scale;
      lane.yOf = yOf;
      pen.fillStyle = colors.rule;
      pen.fillRect(LEFT, Math.round(lane.y + lane.h) - 1, w, 1);
      pen.textAlign = 'right';
      pen.textBaseline = 'middle';
      if (lane.channels[0].digital) {
        pen.fillStyle = colors.quiet;
        for (const v of lane.h > 26 ? [0, 1] : []) pen.fillText(String(v), LEFT - 6, yOf(v));
      } else {
        const small = lane.h < 40;
        if (small && lane.h > 24) {
          pen.fillStyle = colors.quiet;
          pen.fillText(number(+max.toPrecision(3)), LEFT - 6, lane.y + 7);
          pen.fillText(number(+min.toPrecision(3)), LEFT - 6, lane.y + lane.h - 8);
        }
        const tick = niceStep(max - min, Math.max(1, Math.min(8, lane.h / 34)));
        let printed = Infinity;
        for (let k = Math.ceil(min / tick); k * tick <= max; k++) {
          const y = Math.round(yOf(k * tick));
          pen.fillStyle = colors.grid;
          pen.fillRect(LEFT, y, w, 1);
          if (small || printed - y < fontSize + 2 || y < lane.y + 5 || y > lane.y + lane.h - 5) continue;
          printed = y;
          pen.fillStyle = colors.quiet;
          pen.fillText(number(+(k * tick).toPrecision(12)), LEFT - 6, y);
        }
      }
      pen.save();
      pen.beginPath();
      pen.rect(LEFT, lane.y, w, lane.h);
      pen.clip();
      for (const channel of lane.channels) drawLine(pen, channel, drawn.get(channel), yOf, LEFT, w, view.a, view.b);
      pen.restore();
      pen.textAlign = 'left';
      pen.textBaseline = 'top';
      const text = laneText(lane, all.length);
      if (gutter) {
        pen.fillStyle = colors.ink;
        pen.fillText(cut(text, LEFT - 62), 0, lane.h < 40 ? lane.y + lane.h / 2 - 6 : lane.y + 4);
      } else if (lane.h > 16) {
        const text = cut(laneText(lane, all.length), w * 0.7);
        if (text) {
          pen.fillStyle = colors.surface;
          pen.globalAlpha = 0.8;
          pen.fillRect(LEFT + 3, lane.y + 2, pen.measureText(text).width + 6, fontSize + 4);
          pen.globalAlpha = 1;
          pen.fillStyle = colors.ink;
          pen.fillText(text, LEFT + 6, lane.y + 4);
        }
      }
    }
    if (!all.length) {
      pen.fillStyle = colors.quiet;
      pen.textAlign = 'center';
      pen.fillText('No channel is on. Choose a channel in the list.', LEFT + w / 2, box.h / 2);
    }

    // Cursors.
    const upright = (t, name, color) => {
      const x = xOf(t);
      if (x < LEFT - 1 || x > box.w - RIGHT + 1) return;
      pen.fillStyle = color;
      pen.fillRect(Math.round(x), name ? 4 : TOP, name ? 2 : 1, box.h - (name ? 4 : TOP) - BOTTOM);
      if (!name) return;
      pen.fillRect(Math.round(x) - 7, 0, 16, 15);
      pen.fillStyle = colors.surface;
      pen.textAlign = 'center';
      pen.textBaseline = 'top';
      pen.fillText(name, Math.round(x) + 1, 2);
    };
    if (cursor !== null) upright(cursor, '', colors.quiet);
    if (marks) { upright(marks.a, 'A', colors.accent); upright(marks.b, 'B', colors.accent); }
    if (cursor !== null) for (const lane of all) for (const channel of lane.channels) {
      const near = channel.near;
      if (!near || near.gap || !Number.isFinite(near.v) || near.t < view.a || near.t > view.b) continue;
      const y = lane.yOf(near.v);
      if (y < lane.y || y > lane.y + lane.h) continue;
      pen.beginPath();
      pen.arc(xOf(near.t), y, 4, 0, 7);
      pen.fillStyle = colorOf(channel.c);
      pen.fill();
      pen.strokeStyle = colors.surface;
      pen.lineWidth = 1.5;
      pen.stroke();
    }
    drawMap();
    if (first) { first = false; performance.mark('daqifi-first-picture'); }
    if (detail.fine && !wanted.length && !running) performance.mark('daqifi-detail');
  };
  const firstGap = (gaps, t) => {     // the first gap that ends after t
    let from = 0, to = gaps.length / 2;
    while (from < to) { const mid = (from + to) >> 1; if (gaps[2 * mid + 1] <= t) from = mid + 1; else to = mid; }
    return from;
  };
  const rowAt = t => {
    const part = parts[partAt(t)];
    return part.row + (part.last > part.first ? Math.min(1, Math.max(0, (t - part.first) / (part.last - part.first))) : 1) * part.rows;
  };

  // The strip under the graph: the whole recording, with a frame around the part on the screen.
  // Three lines at most: more of them on this height only hide each other.
  const stripChannels = () => {
    const shown = channels.filter(channel => channel.on), analog = shown.filter(channel => !channel.digital);
    return (analog.length ? analog : shown).slice(0, 3);
  };
  const stripKey = (w, h) => `${w}:${h}:${channels.map(channel => +channel.on)}:${parts.filter(part => part.state === 'bad').length}`;
  /**
   * The parts that the strip still waits for. In a short recording the overview has fewer steps than the
   * strip has pixels, so its lowest and highest values make one solid block. Then the strip takes the readings.
   */
  const stripNeeds = () => {
    const w = map.clientWidth, need = [];
    if (rowSum > w * 256 || (mapPicture?.fine && mapPicture.key === stripKey(w, map.clientHeight))) return need;
    for (const part of parts) if (part.state !== 'bad') for (const { c } of stripChannels()) if (!cache.has(part.p + ':' + c)) need.push([part.p, c]);
    return need;
  };
  const drawMap = () => {
    const { w, h } = size(map, mapPen), key = stripKey(w, h), fine = rowSum <= w * 256 && !stripNeeds().length;
    if (!mapPicture || mapPicture.key !== key || (fine && !mapPicture.fine)) {
      const picture = document.createElement('canvas'), context = picture.getContext('2d');
      picture.width = map.width; picture.height = map.height;
      context.setTransform(map.width / w, 0, 0, map.height / h, 0, 0);
      for (const gaps of shownGaps()) {
        let drawnTo = -1;
        context.fillStyle = colors.gap;
        for (let g = 0; 2 * g < gaps.length; g++) {
          const x0 = gaps[2 * g] / end * w, x1 = Math.max(x0 + 1.5, gaps[2 * g + 1] / end * w);
          if (x1 <= drawnTo) continue;
          drawnTo = x1;
          context.fillRect(x0, 0, x1 - x0, 4);
        }
      }
      context.globalAlpha = 0.75;
      const whole = Math.max(1, Math.floor(w)), saved = view;
      for (const channel of stripChannels()) {
        view = { a: 0, b: end };
        const shape = columns(channel, { from: 0, to: parts.length - 1, fine }, whole);
        view = saved;
        let min = Infinity, max = -Infinity;
        const see = (low, high) => { if (low < min && low !== -Infinity) min = low; if (high > max && high !== Infinity) max = high; };
        if (shape.pieces) for (const { ready: { values }, from, to } of shape.pieces) for (let i = from; i < to; i++) see(values[i], values[i]);
        else for (let x = 0; x < whole; x++) see(shape.low[x], shape.high[x]);
        const scale = (h - 12) / ((max - min) || 1);
        if (min <= max) drawLine(context, channel, shape, v => h - 4 - (v - min) * scale, 0, whole, 0, end);
      }
      mapPicture = { key, picture, fine };
    }
    mapPen.clearRect(0, 0, w, h);
    mapPen.drawImage(mapPicture.picture, 0, 0, w, h);
    const x0 = view.a / end * w, x1 = Math.max(x0 + 3, view.b / end * w);
    mapPen.fillStyle = colors.surface;
    mapPen.globalAlpha = 0.65;
    mapPen.fillRect(0, 0, x0, h);
    mapPen.fillRect(x1, 0, w - x1, h);
    mapPen.globalAlpha = 1;
    mapPen.strokeStyle = colors.accent;
    mapPen.lineWidth = 2;
    mapPen.strokeRect(x0 + 1, 1, x1 - x0 - 2, h - 2);
  };

  // ---------------------------------------------------------------- Values
  /** The reading of a channel that is nearest to t: exactly as recorded, with its own time. */
  const nearest = async (channel, t) => {
    let best = null;
    const home = partAt(t);
    const look = async p => {
      if (p < 0 || p >= parts.length) return 0;
      if (parts[p].state === 'bad') return 0;
      if (!facts[(p * channels.length + channel.c) * 5]) return 0;
      const { times, values } = await partChannel(p, channel.c).catch(error => { failed(p); throw error; });
      const i = lower(times, t);
      for (const k of [i - 1, i]) if (k >= 0 && k < times.length && (!best || Math.abs(times[k] - t) < Math.abs(best.t - t))) best = { t: times[k], v: values[k] };
      return i === 0 ? -1 : i === times.length ? 1 : 2;
    };
    const side = await look(home);
    // At the edge of a part the nearest reading can be in the next one.
    if (side !== 2) for (const step of side === 1 ? [1] : side === -1 ? [-1] : [-1, 1]) {
      for (let p = home + step, tries = 0; p >= 0 && p < parts.length && tries < 3; p += step, tries++) if (await look(p)) break;
    }
    if (best && parts[home].state === 'bad' && t >= parts[home].first && t <= parts[home].last) return null;
    if (best) {
      const g = firstGap(channel.gaps, t);
      best.gap = 2 * g < channel.gaps.length && channel.gaps[2 * g] < t && channel.gaps[2 * g + 1] > t;
    }
    return best;
  };
  /** Lowest, highest and mean from t0 to t1. A whole part comes from its stored sums. */
  const between = async (channel, t0, t1, alive) => {
    let n = 0, min = Infinity, max = -Infinity, sum = 0;
    for (let p = partAt(t0); p < parts.length && parts[p].first <= t1; p++) {
      const part = parts[p], at = (p * channels.length + channel.c) * 5;
      if (part.state === 'bad') return null;
      if (part.first >= t0 && part.last <= t1) {
        n += facts[at + 1]; sum += facts[at + 4];
        min = Math.min(min, facts[at + 2]); max = Math.max(max, facts[at + 3]);
      } else {
        const { times, values } = await partChannel(p, channel.c);
        if (!alive()) return null;
        for (let i = lower(times, t0); i < times.length && times[i] <= t1; i++) {
          const v = values[i];
          if (!Number.isFinite(v)) continue;
          n++; sum += v;
          if (v < min) min = v;
          if (v > max) max = v;
        }
      }
    }
    return n ? { n, min, max, mean: sum / n } : null;
  };
  /** The time of the row that is nearest to t, so that a cursor sits on a reading. */
  const snap = async t => {
    const p = partAt(t), ticks = await partTimes(p), i = lower(ticks, t);
    const near = [ticks[i - 1], ticks[i], parts[p + 1]?.first].filter(x => x !== undefined);
    return near.reduce((best, x) => Math.abs(x - t) < Math.abs(best - t) ? x : best);
  };

  const cell = (row, text, title) => { const td = row.insertCell(); td.textContent = text; if (title) td.title = title; return td; };
  const heads = () => {
    const row = $('heads');
    document.querySelector('.view').classList.toggle('measuring', Boolean(marks));
    row.replaceChildren(...['Channel', 'Cursor', ...(marks ? ['A', 'B', 'B − A', 'Min', 'Max', 'Mean'] : [])].map(text => { const th = document.createElement('th'); th.scope = 'col'; th.textContent = text; return th; }));
    if (marks) for (const [i, text] of [[5, 'Lowest value from A to B'], [6, 'Highest value from A to B'], [7, 'Mean from A to B']]) row.children[i].title = text;
  };
  const fillTable = () => {
    for (const channel of channels) {
      const { row } = channel;
      row.classList.toggle('off', !channel.on);
      while (row.cells.length > 1) row.deleteCell(1);
      const show = near => !channel.on || !near ? cell(row, '') : near.gap ? cell(row, 'gap', 'No readings at this time') : cell(row, number(near.v), String(near.v));
      show(channel.near);
      if (!marks) continue;
      show(channel.nearA);
      show(channel.nearB);
      const a = channel.nearA, b = channel.nearB, range = channel.on ? channel.range : null;
      cell(row, channel.on && a && b && !a.gap && !b.gap ? number(b.v - a.v) : '');
      cell(row, range ? number(range.min) : '', range ? String(range.min) : '');
      cell(row, range ? number(range.max) : '', range ? String(range.max) : '');
      cell(row, range ? number(range.mean) : '', range ? `${range.mean} from ${range.n} readings` : '');
    }
    const lines = [];
    if (cursor !== null) lines.push(`Cursor: ${fullText(cursor)}`);
    if (marks) {
      const d = marks.b - marks.a;
      lines.push(`A: ${fullText(marks.a)}`, `B: ${fullText(marks.b)}`, `B − A: ${span(d)}${d ? ` (${number(TICKS / Math.abs(d))} Hz)` : ''}`);
    }
    $('times').textContent = lines.join('\n') || 'Point at the graph to read values.';
  };
  // The values of the last place must not stand beside a new time.
  const forgetCursor = () => { for (const channel of channels) channel.near = null; };
  const forgetMarks = () => { for (const channel of channels) channel.nearA = channel.nearB = channel.range = null; };
  let turn = 0;
  const readCursor = async speak => {
    const mine = ++turn, t = cursor;
    if (t === null) { forgetCursor(); fillTable(); return; }
    try {
      const found = await Promise.all(channels.map(channel => channel.on ? nearest(channel, t) : null));
      if (mine !== turn) return;
      channels.forEach((channel, c) => { channel.near = found[c]; });
    } catch { if (mine === turn) { forgetCursor(); fillTable(); } return; }
    fillTable();
    redraw();
    if (speak) $('spoken').textContent = `${clockText(t, 3)}. ` + channels.filter(channel => channel.on).map(channel => `${channel.name}: ${channel.near ? channel.near.gap ? 'gap' : number(channel.near.v) + ' ' + (channel.unit ?? '') : 'nothing'}`).join(', ');
  };
  let markTurn = 0;
  const readMarks = async () => {
    const mine = ++markTurn, alive = () => mine === markTurn;
    if (!marks) return;
    const { a, b } = marks;
    try {
      await Promise.all(channels.filter(channel => channel.on).map(async channel => {
        const [nearA, nearB] = await Promise.all([nearest(channel, a), nearest(channel, b)]);
        const range = await between(channel, Math.min(a, b), Math.max(a, b), alive);
        if (alive()) Object.assign(channel, { nearA, nearB, range });
      }));
    } catch { if (alive()) { markTurn++; forgetMarks(); fillTable(); } return; }
    if (alive()) { fillTable(); redraw(); }
  };
  const setMark = async (name, t) => {
    if (!marks) marks = { a: view.a + (view.b - view.a) / 4, b: view.a + (view.b - view.a) * 3 / 4 };
    marks[name] = Math.min(end, Math.max(0, t));
    try { const at = await snap(marks[name]); if (marks) marks[name] = at; } catch { /* a damaged part: the cursor stays where it is */ }
    $('measure').setAttribute('aria-pressed', 'true');
    forgetMarks(); heads(); fillTable(); redraw();
    await readMarks();
  };

  // ---------------------------------------------------------------- Moving
  const NARROWEST = Math.max(20, PERIOD * 4);
  const show = (a, b) => {
    let width = Math.min(end * 1.0, Math.max(Math.min(NARROWEST, end), b - a));
    if (!(width > 0)) width = end;
    a = Math.min(end - width, Math.max(0, a + (b - a - width) / 2));
    view = { a, b: a + width };
    redraw();
  };
  const zoom = (factor, about = (view.a + view.b) / 2) => show(about - (about - view.a) * factor, about + (view.b - about) * factor);
  const move = part => { const d = (view.b - view.a) * part; show(view.a + d, view.b + d); };
  const setCursor = (t, speak) => {
    cursor = Math.min(end, Math.max(0, t));
    if (cursor < view.a || cursor > view.b) { const half = (view.b - view.a) / 2; show(cursor - half, cursor + half); }
    forgetCursor(); fillTable(); redraw(); readCursor(speak);
  };

  plot.addEventListener('wheel', event => {
    event.preventDefault();
    const lines = event.deltaMode === 1 ? 16 : event.deltaMode === 2 ? 400 : 1;
    if (Math.abs(event.deltaX) > Math.abs(event.deltaY) && !event.ctrlKey) { move(event.deltaX * lines / box.w); return; }
    zoom(Math.exp(Math.max(-240, Math.min(240, event.deltaY * lines)) * (event.ctrlKey ? 0.01 : 0.002)), tOf(Math.max(LEFT, Math.min(box.w - RIGHT, event.offsetX))));
  }, { passive: false });

  const fingers = new Map();
  let grab = null;
  const markNear = x => marks && ['a', 'b'].map(name => [name, Math.abs(xOf(marks[name]) - x)]).filter(([, d]) => d < 14).sort((p, q) => p[1] - q[1])[0]?.[0];
  plot.addEventListener('pointerdown', event => {
    if (event.button > 0) return;
    plot.setPointerCapture(event.pointerId);
    fingers.set(event.pointerId, event.offsetX);
    grab = fingers.size === 1 ? { x: event.offsetX, view: { ...view }, moved: false, mark: markNear(event.offsetX) }
      : { pinch: [...fingers.values()].slice(0, 2).map(tOf), moved: true };
  });
  plot.addEventListener('pointermove', event => {
    const x = event.offsetX;
    if (!fingers.has(event.pointerId)) {
      if (event.pointerType === 'mouse') { plot.style.cursor = markNear(x) ? 'ew-resize' : ''; setCursor(Math.min(view.b, Math.max(view.a, tOf(x)))); }
      return;
    }
    fingers.set(event.pointerId, x);
    if (grab?.pinch && fingers.size >= 2) {
      const [x0, x1] = [...fingers.values()], [t0, t1] = grab.pinch, w = box.w - LEFT - RIGHT;
      if (Math.abs(x1 - x0) < 8 || (x1 - x0) * (t1 - t0) <= 0) return;
      const scale = (t1 - t0) / (x1 - x0), a = t0 - (x0 - LEFT) * scale;
      show(a, a + w * scale);
    } else if (grab && !grab.pinch) {
      if (Math.abs(x - grab.x) > 3) grab.moved = true;
      if (!grab.moved) return;
      if (grab.mark) { marks[grab.mark] = Math.min(view.b, Math.max(view.a, tOf(x))); markTurn++; forgetMarks(); fillTable(); redraw(); return; }
      const d = (grab.x - x) / (box.w - LEFT - RIGHT) * (grab.view.b - grab.view.a);
      show(grab.view.a + d, grab.view.b + d);
    }
  });
  const release = event => {
    if (!fingers.delete(event.pointerId)) return;
    if (grab?.mark && grab.moved) setMark(grab.mark, marks[grab.mark]);
    else if (grab && !grab.moved && event.type === 'pointerup') setCursor(tOf(Math.max(LEFT, Math.min(box.w - RIGHT, event.offsetX))));
    // One finger of a pinch stays: it goes on as a drag from here.
    grab = fingers.size === 1 ? { x: [...fingers.values()][0], view: { ...view }, moved: true } : null;
  };
  plot.addEventListener('pointerup', release);
  plot.addEventListener('pointercancel', release);
  plot.addEventListener('dblclick', event => zoom(0.4, tOf(event.offsetX)));

  const moveMap = event => {
    const t = event.offsetX / map.clientWidth * end, half = (view.b - view.a) / 2;
    show(t - half, t + half);
  };
  map.addEventListener('pointerdown', event => { map.setPointerCapture(event.pointerId); moveMap(event); });
  map.addEventListener('pointermove', event => { if (event.buttons) moveMap(event); });
  map.addEventListener('wheel', event => { event.preventDefault(); zoom(Math.exp(Math.max(-240, Math.min(240, event.deltaY)) * 0.002)); }, { passive: false });

  /** The cursor goes one pixel, but always at least to the next row. */
  const stepCursor = async direction => {
    if (cursor === null) { setCursor((view.a + view.b) / 2, true); return; }
    const pixel = (view.b - view.a) / (box.w - LEFT - RIGHT);
    let t = cursor + direction * pixel;
    try {
      const p = partAt(cursor), ticks = await partTimes(p), i = lower(ticks, cursor);
      const next = direction > 0 ? (ticks[i] === cursor ? ticks[i + 1] : ticks[i]) ?? parts[p + 1]?.first : ticks[i - 1] ?? parts[p - 1]?.last;
      if (next !== undefined && Math.abs(next - cursor) > pixel) t = next;
    } catch { /* a damaged part: go on by a pixel */ }
    setCursor(t, true);
  };
  plot.addEventListener('keydown', event => {
    if (event.ctrlKey || event.metaKey || event.altKey) return;
    const about = cursor !== null && cursor >= view.a && cursor <= view.b ? cursor : undefined;
    const actions = {
      ArrowLeft: () => event.shiftKey ? move(-0.2) : stepCursor(-1), ArrowRight: () => event.shiftKey ? move(0.2) : stepCursor(1),
      PageUp: () => move(-0.9), PageDown: () => move(0.9), Home: () => setCursor(0, true), End: () => setCursor(end, true),
      '+': () => zoom(0.5, about), '=': () => zoom(0.5, about), '-': () => zoom(2, about), '0': () => show(0, end),
      a: () => setMark('a', cursor ?? view.a), b: () => setMark('b', cursor ?? view.b), Escape: () => { cursor = null; readCursor(); redraw(); },
    };
    const action = actions[event.key.length === 1 ? event.key.toLowerCase() : event.key];
    if (action) { event.preventDefault(); action(); }
  });

  const press = (id, on) => $(id).setAttribute('aria-pressed', String(on));
  $('whole').onclick = () => show(0, end);
  $('in').onclick = () => zoom(0.5, cursor !== null && cursor > view.a && cursor < view.b ? cursor : undefined);
  $('out').onclick = () => zoom(2);
  $('left').onclick = () => move(-0.4);
  $('right').onclick = () => move(0.4);
  $('lanes').onclick = () => { separate = !separate; press('lanes', separate); redraw(); };
  $('fit').onclick = () => { fit = !fit; press('fit', fit); redraw(); };
  $('measure').onclick = () => {
    if (marks) { marks = null; press('measure', false); heads(); fillTable(); redraw(); return; }
    const width = view.b - view.a, a = view.a + width / 4, b = view.a + width * 3 / 4;
    setMark('a', a).then(() => setMark('b', b));
  };
  $('gap').onclick = () => {
    let next = null;
    for (const from of [cursor ?? view.a, -1]) {
      for (const gaps of shownGaps()) { const g = firstGap(gaps, from); if (2 * g < gaps.length && gaps[2 * g] >= from && (!next || gaps[2 * g] < next[0])) next = [gaps[2 * g], gaps[2 * g + 1]]; }
      if (next) break;
    }
    if (!next) return;
    const pad = Math.max((next[1] - next[0]) * 1.5, PERIOD * 40);
    show(next[0] - pad, next[1] + pad);
    setCursor(next[1], true);
  };
  $('clock').onchange = () => { clock = $('clock').value; fillTable(); tellBad(); redraw(); };
  const turnOn = (channel, on) => { channel.on = on; channel.check.checked = on; };
  const channelsChanged = () => { fillTable(); redraw(); readCursor(); readMarks(); $('gap').disabled = !shownGaps().length; };
  $('all').onclick = () => { channels.forEach(channel => turnOn(channel, true)); channelsChanged(); };
  $('none').onclick = () => { channels.forEach(channel => turnOn(channel, false)); channelsChanged(); };

  // ---------------------------------------------------------------- CSV
  /** A number as the app writes it in its CSV: the shortest text that reads back as the same number. */
  const csvNumber = v => {
    if (!Number.isFinite(v)) return Number.isNaN(v) ? 'NaN' : v > 0 ? 'Infinity' : '-Infinity';
    if (v === 0) return Object.is(v, -0) ? '-0' : '0';
    const [digits, power] = v.toExponential().split('e'), exponent = +power;
    return exponent >= 17 || exponent <= -5 ? `${digits}E${exponent < 0 ? '-' : '+'}${two(Math.abs(exponent))}` : String(v);
  };
  const csvZone = `${info.offset < 0 ? '-' : '+'}${two(Math.trunc(Math.abs(info.offset) / 60))}:${two(Math.abs(info.offset) % 60)}`;
  const makeCsv = async (t0, t1, chosen, alive, progress) => {
    const { separator, newLine, headers } = info.csv, whole = chosen.length === channels.length;
    const blobs = [new Blob(['\uFEFF' + [headers[0], ...chosen.map(channel => headers[channel.c + 1])].join(separator) + newLine])];
    const p0 = partAt(t0), p1 = partAt(t1);
    let minute = NaN, prefix = '', written = 0;
    for (let p = p0; p <= p1; p++) {
      if (parts[p].state === 'bad') throw new Error('bad part');
      const ticks = await readTimes(lineOf(p, 0));
      if (ticks.length !== parts[p].rows || ticks[0] !== parts[p].first) throw new Error('bad part');
      const from = lower(ticks, t0), to = lower(ticks, t1 + 1);
      const cells = await Promise.all(chosen.map(async channel => {
        const { count, list, index, rows, values } = await readValues(lineOf(p, channel.c + 1), parts[p].rows);
        const texts = list && Array.from(list, csvNumber);
        const text = i => texts ? texts[index[i]] : csvNumber(values[i]);
        if (!rows) return text;
        const places = new Int32Array(parts[p].rows).fill(-1);
        for (let i = 0; i < count; i++) places[rows[i]] = i;
        return row => places[row] < 0 ? '' : text(places[row]);
      }));
      if (!alive()) return null;
      const lines = [];
      for (let row = from; row < to; row++) {
        const [ms, rest] = moment(ticks[row]), thisMinute = Math.floor(ms / 60_000);
        if (thisMinute !== minute) {
          minute = thisMinute;
          const d = new Date(minute * 60_000);
          prefix = `${String(d.getUTCFullYear()).padStart(4, '0')}-${two(d.getUTCMonth() + 1)}-${two(d.getUTCDate())}T${two(d.getUTCHours())}:${two(d.getUTCMinutes())}:`;
        }
        const seconds = String((ms - minute * 60_000) * 10_000 + rest).padStart(9, '0');
        let line = '', any = whole;
        for (const text of cells) { const value = text(row); if (value) any = true; line += separator + value; }
        // A row that only has channels the user left out is not a row of this file.
        if (any) { lines.push(`${prefix}${seconds.slice(0, 2)}.${seconds.slice(2)}${csvZone}${line}${newLine}`); written++; }
      }
      blobs.push(new Blob([lines.join('')]));
      progress((p - p0 + 1) / (p1 - p0 + 1));
      await new Promise(done => setTimeout(done));      // the page stays alive between two parts
    }
    return { file: new Blob(blobs, { type: 'text/csv' }), written };
  };
  const saving = $('saving');
  let job = 0;
  const saveChoice = () => {
    const range = document.querySelector('input[name=range]:checked').value;
    const [t0, t1] = range === 'view' ? [view.a, view.b] : range === 'cursors' && marks ? [Math.min(marks.a, marks.b), Math.max(marks.a, marks.b)] : [0, end];
    return { range, t0: Math.ceil(t0), t1: Math.floor(t1), chosen: $('onlyshown').checked ? channels.filter(channel => channel.on) : channels };
  };
  const tellSize = () => {
    const { t0, t1, chosen } = saveChoice(), rows = Math.max(1, Math.round(rowAt(t1) - rowAt(t0)));
    const bytes = rows * (34 + chosen.length * 13);
    $('savesize').textContent = chosen.length ? `About ${rows.toLocaleString()} rows and ${bytes >= 1e6 ? Math.round(bytes / 1e6).toLocaleString() + ' MB' : Math.ceil(bytes / 1e3) + ' kB'}.${rows > 1_048_575 ? ' That is more rows than Excel can open (1,048,576).' : ''}` : 'No channel is on.';
    $('savego').disabled = !chosen.length;
  };
  $('save').onclick = () => {
    const cursors = document.querySelector('input[value=cursors]');
    cursors.disabled = !marks;
    if (!marks && cursors.checked) document.querySelector('input[value=all]').checked = true;
    $('savebar').hidden = true;
    tellSize();
    saving.showModal();
  };
  saving.addEventListener('change', tellSize);
  $('savestop').onclick = () => saving.close();
  saving.addEventListener('close', () => { job++; });
  $('savego').onclick = async () => {
    const mine = ++job, { range, t0, t1, chosen } = saveChoice(), bar = $('savebar');
    bar.hidden = false; bar.value = 0;
    $('savego').disabled = true;
    try {
      const made = await makeCsv(t0, t1, chosen, () => mine === job, part => { bar.value = part; });
      if (!made || mine !== job) return;
      const link = document.createElement('a');
      const name = info.title.replace(/[\u0000-\u001f\u007f<>:"/\\|?*\u202a-\u202e\u2066-\u2069]/g, '_').replace(/^[ .]+|[ .]+$/g, '').slice(0, 80) || 'recording';
      link.href = URL.createObjectURL(made.file);
      link.download = `${name}${range === 'all' && chosen.length === channels.length ? '' : ' part'}.csv`;
      link.click();
      setTimeout(() => URL.revokeObjectURL(link.href), 120_000);
      $('spoken').textContent = `The CSV file with ${made.written} rows is ready.`;
      saving.close();
    } catch {
      $('savesize').textContent = 'The CSV file was not made: a part of this file is damaged or missing, or there is not enough memory. Choose a shorter part.';
    } finally { if (mine === job) $('savego').disabled = false; }
  };

  // ---------------------------------------------------------------- Start
  $('title').textContent = info.title;
  // Measured from the times for one board. The rows of two boards mix, so then it is the stored rate.
  const rate = info.boards > 1 ? info.hz : info.rows > 3 ? TICKS / PERIOD : 0;
  $('meta').textContent = [
    fullText(0).replace(/\.\d+ /, ' '), elapsed(end, end < 60 * TICKS ? 3 : 0),
    `${channels.length} channel${channels.length === 1 ? '' : 's'}`, `${info.samples.toLocaleString()} samples`,
    rate ? `${+rate.toPrecision(4) >= 1000 ? +(rate / 1000).toPrecision(4) + ' kHz' : +rate.toPrecision(4) + ' Hz'}` : '',
    'DAQiFi app' + (info.app ? ' ' + info.app : ''),
  ].filter(Boolean).join(' · ');
  for (const channel of channels) {
    const row = channel.row = $('channels').insertRow(), head = document.createElement('th'), label = document.createElement('label');
    const check = channel.check = document.createElement('input'), key = document.createElement('span'), name = document.createElement('bdi');
    head.scope = 'row';
    check.type = 'checkbox';
    check.checked = true;
    check.onchange = () => { channel.on = check.checked; channelsChanged(); };
    key.className = `key k${channel.c % 8 + 1}${channel.c >= 8 ? ' dash' : ''}`;
    name.textContent = channel.name;
    name.title = channel.name;
    label.append(check, key, name);
    if (channel.unit) { const unit = document.createElement('span'); unit.className = 'unit'; unit.textContent = channel.unit; label.append(unit); }
    head.append(label);
    row.append(head);
  }
  press('lanes', separate);
  heads();
  fillTable();
  readColors();
  plain.classList.add('facts');
  app.hidden = false;
  $('gap').disabled = !shownGaps().length;
  matchMedia('(prefers-color-scheme: dark)').addEventListener('change', () => { readColors(); redraw(); });
  new ResizeObserver(redraw).observe(plot);
  draw();

  // A file that was cut has no end mark. The parts that are there still work.
  const check = () => {
    redraw();
    if ($('end')) return;
    for (const part of parts) if (!$('p' + part.p)) part.state = 'bad';
    const last = parts.findLast(part => part.state !== 'bad');
    if (last) partChannel(last.p, channels.length - 1).catch(() => failed(last.p));
    tellBad();
  };
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', check); else check();
})();
