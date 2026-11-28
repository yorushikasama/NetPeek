// 图表坐标标注格式化（charts.js 的 axisBytes / axisRate）。
//
// 为什么值得单测：这两个函数只出现在 canvas 里，DOM 断言够不着，而它们出错的
// 表现是「看着有点怪」而不是崩 —— 历史上就真出过两回：
//   1) 单位缩写成 K/M/G，实时图轴标注写「6.0M/s」，与顶栏的「5.12 MB/s」两套写法；
//   2) 空态占位量程取 1 字节，interval=0.5，0.5 和 1 都格式化成同一个字符串，
//      坐标轴上出现两个一模一样的刻度。
// 两条都在这里钉住。

import echarts from '../../src/NetPeek.App/ui/vendor/echarts.min.js';
import { loadScripts, eq, ok, section, report } from './_harness.mjs';

// 使用项目自带的 ECharts 做无 DOM 布局，捕获配置以直接验证悬浮格式化器。
const el = { clientWidth: 400, clientHeight: 120, getBoundingClientRect: () => ({ left: 10 }) };
const chart = echarts.init(null, null, { renderer: 'svg', ssr: true, width: el.clientWidth, height: el.clientHeight });
let option;
const ctx = loadScripts(['charts.js'], {
  echarts: { init: () => ({
    getWidth: () => chart.getWidth(), getHeight: () => chart.getHeight(),
    setOption(next, opts) { option = next; chart.setOption(next, opts); },
    dispose: () => chart.dispose(),
  }) },
  ResizeObserver: class { observe() {} disconnect() {} },
  getComputedStyle: () => ({ getPropertyValue: () => '' }),
  document: { createElement: () => ({ getContext: () => ({ measureText: (s) => ({ width: s.length * 7 }) }) }) },
  matchMedia: () => ({ matches: true }),
});
const C = ctx.NetPeekCharts;

if (!C) {
  console.log('FAIL charts.test —— charts.js 没有挂上 window.NetPeekCharts');
  process.exit(1);
}

const { axisBytes, axisRate } = C;

section('字节量程（柱图 y 轴）');
eq(axisBytes(0), '0', '0 不带单位');
eq(axisBytes(999), '999 B', '不足 1 KB 带 B');
eq(axisBytes(1e3), '1.0 KB', '1e3 进 KB');
eq(axisBytes(1.5e6), '1.5 MB', 'MB 一档一位小数');
eq(axisBytes(1e9), '1.0 GB', '1e9 进 GB');
eq(axisBytes(40e9), '40 GB', '≥10 不带小数');
eq(axisBytes(1e12), '1.0 TB', '1e12 进 TB');

section('速率量程（折线 y 轴）');
eq(axisRate(0), '0', '0 不带单位');
eq(axisRate(500), '500 B/s', '不足 1 KB 写 B/s');
eq(axisRate(6e6), '6.0 MB/s', '实时图上限');
eq(axisRate(6e6 / 2), '3.0 MB/s', '实时图中位档');
eq(axisRate(1e12), '1.0 TB/s', '极大值进 TB/s');

section('单位必须与界面其它地方同源');
// fmtBytes / fmtRate 写的是「1.00 MB/s」「999.0 MB」；轴上不许再出现 K/M/G 这种
// 只说量级不说单位的缩写 —— 「6.0M/s」会被读成米每秒。
for (const s of [axisBytes(40e9), axisBytes(1.5e6), axisBytes(1e3), axisBytes(1e12)]) {
  ok(/\d (B|KB|MB|GB|TB)$/.test(s), `字节标注带完整单位：${s}`);
}
for (const s of [axisRate(6e6), axisRate(500), axisRate(1e12)]) {
  ok(/\d (B|KB|MB|GB|TB)\/s$/.test(s), `速率标注带完整单位：${s}`);
}

section('空态占位量程不得叠字');
// 空态的 yMax 与它分出来的中位档必须是两个不同的字符串，否则坐标轴上
// 会出现两条文字相同的刻度线（旧实现的「1/s」配「1/s」）。
const IDLE_RATE = 1e6;
const IDLE_BYTES = 1e9;
ok(axisRate(IDLE_RATE) !== axisRate(IDLE_RATE / 2), `速率待机量程两档可区分：${axisRate(IDLE_RATE)} / ${axisRate(IDLE_RATE / 2)}`);
ok(axisBytes(IDLE_BYTES) !== axisBytes(IDLE_BYTES / 2), `字节待机量程两档可区分：${axisBytes(IDLE_BYTES)} / ${axisBytes(IDLE_BYTES / 2)}`);

section('实时横轴和提示按真实采样间隔');
const end = 1_800_000_003_400;
const times = [end - 3400, end - 2900, end];
const series = [
  { label: '下载', color: '#f0963f', values: [4200, 1250, 0] },
  { label: '上传', color: '#62a9e8', values: [null, 500, 0] },
];
const live = { times, series, tipSuffix: '/s' };
const tip = (s, v) => ({ seriesName: s.label, value: v, marker: '' });
C.line(el, live);
eq(option.xAxis.type, 'value', '横轴为连续数值轴');
eq(option.xAxis.min, end - 60_000, '起点距最新帧整 60 秒');
eq(option.xAxis.max, end, '末端对齐最新帧');
const [x0, x1, x2] = times.map((t) => chart.convertToPixel({ xAxisIndex: 0 }, t));
ok(Math.abs((x1 - x0) / (x2 - x1) - 500 / 2900) < 1e-9, '引擎按实际时间间隔布局，不按帧等分');
let svg = chart.renderToSVGString();
ok(svg.includes('60 秒前') && svg.includes('现在'), '横轴保留两端标注');
let format = option.tooltip.formatter;
ok(format([tip(series[0], [times[0], 4200]), tip(series[1], [times[0], null])])
  .includes('3.4 秒前'), '提示使用毫秒时间差，不按帧数');
const card = format([tip(series[0], [times[1], 1250]), tip(series[1], [times[1], 500])]);
ok(card.includes('2.9 秒前') && card.includes('1.25 KB/s') && card.includes('500/s'), '同一时刻显示真实秒差和两路速率');
ok(format([tip(series[0], [end, 0])]).includes('现在'), '零速率的新帧仍显示「现在」');
eq(format([tip(series[0], [times[0], null])]), '', '缺帧不显示虚构零速率');

section('暂停虚线起点与采样时间一致');
C.line(el, { ...live, pausedAt: times[1] });
eq(option.series[0].data.at(-1)[0], times[1], '实线结束在暂停采样处');
eq(option.series[1].data[0][0], times[1], '虚线在同一点开始');
ok(Array.isArray(option.series[1].lineStyle.type), '尾段使用虚线');
format = option.tooltip.formatter;
const seam = tip(series[0], [times[1], 1250]);
eq(format([seam, seam]).split('下载').length - 1, 1, '实线和虚线共享的点不重复显示');
C.line(el, { ...live, pausedAt: end - 61_000 });
eq(option.series[0].data.length, 0, '暂停时刻滑出窗口后不保留实线');
eq(option.series[1].data.length, times.length, '窗口内所有样本都走虚线');
C.line(el, live);
eq(chart.getOption().series.length, 2, '恢复后引擎移除虚线系列');
C.line(el, { axesOnly: true });
eq(chart.getOption().series.length, 0, '离线只留坐标轴');
svg = chart.renderToSVGString();
ok(svg.includes('60 秒前') && svg.includes('现在'), '空态保留实时轴端点');

section('历史和 30 天图仍是日期分组的字节柱');
const groups = [{ label: '4 月 25 日', values: [2500, 400] }, { label: '5 月 24 日', values: [1200, 600] }];
const bars = C.bars(el, { groups, seriesNames: ['下载', '上传'] });
eq(option.xAxis.type, 'category', '历史仍用分类轴');
eq(option.xAxis.data.join('|'), '4 月 25 日|5 月 24 日', '历史沿用日期标签');
eq(bars.indexAt(el.getBoundingClientRect().left + el.clientWidth / 2), 0, '历史柱图仍按分类位置命中');
const historyCard = option.tooltip.formatter([{ dataIndex: 0, value: 2500, seriesName: '下载', marker: '' }]);
ok(historyCard.includes('4 月 25 日') && historyCard.includes('2.50 KB') && !historyCard.includes('/s'), '历史提示是日期和累计字节');
C.bars(el, { groups: groups.map((g) => ({ ...g, values: [g.values[0]] })), seriesNames: ['下载'] });
eq(option.series.length, 1, '30 天图仍只画下载柱');
eq(option.series[0].data[0].value, 2500, '30 天图不把累计字节换成速率');
C.disposeAll();

process.exit(report('charts.test'));
