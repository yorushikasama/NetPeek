// Run the actual history UI with a fixed clock and real IANA time zones.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { loadScripts, readUi } from './_harness.mjs';
import { DomEvent, EventTarget, makeEventDocument } from './_event-dom.mjs';

const zone = process.argv[2];
if (!zone) {
  for (const tz of ['Australia/Lord_Howe', 'America/New_York', 'Asia/Kolkata']) {
    const result = spawnSync(process.execPath, [fileURLToPath(import.meta.url), tz], {
      env: { ...process.env, TZ: tz }, stdio: 'inherit',
    });
    if (result.error) throw result.error;
    if (result.status !== 0) process.exitCode = 1;
  }
}

const seconds = (s) => Date.parse(s) / 1000;
const slot = (s) => [seconds(s), s];
const latest = Date.parse('2026-12-15T12:00:00');

function fixture(now, reply) {
  const document = makeEventDocument(readUi('index.html'));
  const events = new EventTarget();
  const calls = [], charts = [], exports = [];
  const create = document.createElement;
  document.createElement = (tag) => {
    const el = create(tag);
    if (tag === 'a') el.click = () => { exports.at(-1).name = el.download; };
    return el;
  };
  const el = (id) => document.getElementById(id);
  loadScripts(['common.js', 'history-ui.js'], {
    document,
    Date: class extends Date {
      constructor(...args) { super(...(args.length ? args : [now])); }
      static now() { return now; }
    },
    addEventListener: events.addEventListener.bind(events), requestAnimationFrame() {}, setTimeout() {},
    Blob, URL: {
      createObjectURL(blob) { exports.push({ blob }); return 'blob:history'; }, revokeObjectURL() {},
    },
    NetPeekCharts: { bars: (_canvas, opts) => (charts.push(opts), { indexAt: (x) => x }) },
    __TAURI__: { core: { async invoke(command, args) {
      if (command === 'history_stats') return '{}';
      calls.push({ command, args: JSON.parse(JSON.stringify(args)) });
      return JSON.stringify(reply);
    } } },
  });
  return {
    calls, charts, exports, el,
    async submit(start, end, startTime, endTime) {
      el('histCustomToggle').click();
      for (const [id, value] of Object.entries({
        histStartDate: start, histEndDate: end, histStartTime: startTime, histEndTime: endTime,
      })) {
        el(id).value = value;
        el(id).dispatchEvent(new DomEvent('change', { bubbles: true }));
      }
      el('histCustomRange').dispatchEvent(new DomEvent('submit', { bubbles: true, cancelable: true }));
      await new Promise((resolve) => setImmediate(resolve));
      assert.deepEqual(document.errors, []);
    },
  };
}

async function check({ day, startTime, endTime, start, end, slots, now = latest, select }) {
  const rows = slots.map(([ts], i) => ({ ts, name: `app${i}.exe`, down: (i + 1) * 10, up: i + 1 }));
  const t = fixture(now, rows);
  await t.submit(day, day, startTime, endTime);
  assert.deepEqual(t.calls, [{ command: 'history_range', args: {
    start: seconds(start), end: Math.ceil(seconds(end)), bucket: 3600, anchor: 0,
    hourStarts: slots.map(([ts]) => ts),
  } }]);
  const { groups, tipTitle } = t.charts.at(-1);
  assert.equal(groups.length, slots.length);
  assert.match(t.el('histGranNote').textContent, new RegExp(`共 ${slots.length} 小时`));
  for (const [i, group] of groups.entries()) {
    assert.equal(group.slots[0], slots[i][1]);
    assert.equal(group.label, slots[i][1].slice(11, 16));
    assert.ok(tipTitle(group).endsWith(`(UTC${slots[i][1].slice(16)})`));
    assert.equal(group.values.join(','), `${rows[i].down},${rows[i].up}`);
  }
  assert.equal(t.el('histSumAll').textContent, `${rows.reduce((sum, r) => sum + r.down + r.up, 0)}B`);
  if (select !== undefined) {
    t.el('histChart').dispatchEvent(new DomEvent('click', { clientX: select }));
    assert.equal(t.el('histSumAll').textContent, `${rows[select].down + rows[select].up}B`);
    assert.equal(t.el('histRank').querySelector('.rank-name').textContent, rows[select].name);
    t.el('histExport').click();
    const [{ blob, name }] = t.exports;
    assert.ok(!name.includes(':'));
    const lines = (await blob.text()).trim().split('\r\n');
    assert.deepEqual(lines, ['小时,应用,下载字节,上传字节',
      `${slots[select][1]},"${rows[select].name}",${rows[select].down},${rows[select].up}`]);
  }
}

if (zone === 'Australia/Lord_Howe') {
  const spring = ['2026-10-04T01:00+10:30', '2026-10-04T02:30+11:00', '2026-10-04T03:00+11:00'];
  await check({ day: '2026-10-04', startTime: '01:00', endTime: '04:00', start: spring[0],
    end: '2026-10-04T04:00+11:00', slots: spring.map(slot), select: 1 });
  // 02:00 does not exist; Date resolves it to 02:30, the exclusive upper boundary.
  await check({ day: '2026-10-04', startTime: '01:00', endTime: '02:00', start: spring[0],
    end: spring[1], slots: spring.slice(0, 1).map(slot) });
  const fall = ['2026-04-05T01:00+11:00', '2026-04-05T01:30+10:30', '2026-04-05T02:00+10:30'];
  await check({ day: '2026-04-05', startTime: '01:00', endTime: '03:00', start: fall[0],
    end: '2026-04-05T03:00+10:30', slots: fall.map(slot), select: 1 });
  // At the exact fold exclude its slot, one millisecond later include it. Compare IPC rounding too.
  for (const ms of [0, 1]) {
    const now = Date.parse(fall[1]) + ms;
    await check({ day: '2026-04-05', startTime: '01:00', endTime: '03:00', start: fall[0],
      end: new Date(now).toISOString(), now, slots: fall.slice(0, ms + 1).map(slot) });
  }
} else if (zone === 'America/New_York') {
  await check({ day: '2026-11-01', startTime: '00:00', endTime: '03:00', start: '2026-11-01T00:00-04:00',
    end: '2026-11-01T03:00-05:00', select: 2, slots: [
      '2026-11-01T00:00-04:00', '2026-11-01T01:00-04:00', '2026-11-01T01:00-05:00', '2026-11-01T02:00-05:00',
    ].map(slot) });
  const empty = fixture(latest, []);
  await empty.submit('2026-03-08', '2026-03-08', '02:00', '03:00');
  assert.equal(empty.calls.length, 0, 'normalized zero-length interval must not fall back to a whole day');
  assert.equal(empty.el('histRangeError').hidden, false);
} else if (zone === 'Asia/Kolkata') {
  await check({ day: '2026-10-01', startTime: '22:00', endTime: '', start: '2026-10-01T22:00+05:30',
    end: '2026-10-02T00:00+05:30', slots: ['2026-10-01T22:00+05:30', '2026-10-01T23:00+05:30'].map(slot) });
  const daily = fixture(latest, [{ day: '2026-10-01', name: 'app.exe', down: 20, up: 5 }]);
  await daily.submit('2026-10-01', '2026-10-05', '', '');
  assert.deepEqual(daily.calls, [{ command: 'history_range_days', args: { start: '2026-10-01', end: '2026-10-05' } }]);
  assert.equal(daily.charts.at(-1).groups.flatMap((g) => g.slots).join(','),
    '2026-10-01,2026-10-02,2026-10-03,2026-10-04,2026-10-05');
  assert.equal(daily.el('histSumAll').textContent, '25B');
}
if (zone) console.log(`PASS history-hours (${zone})`);
