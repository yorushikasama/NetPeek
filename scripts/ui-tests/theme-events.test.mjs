// 解析真实页面并原样加载主题 IIFE；只替换 IPC、定时器和图像编解码边界。
import { loadScripts, readUi, eq, ok, section, report } from './_harness.mjs';
import { DomEvent, EventTarget, makeEventDocument } from './_event-dom.mjs';

const scripts = ['common.js', 'vendor/chroma.min.js', 'vendor/color-thief.min.js', 'theme.js', 'theme-ui.js'];
const original = {
  preset: 'anthropic', protocol: 'anthropic', authHeader: 'bearer', fullUrl: true,
  endpoint: 'https://saved.example.invalid/messages', apiKey: 'fake-key-original', model: 'saved-vision',
};
const custom = {
  ...original, preset: 'custom', protocol: 'openai_chat', authHeader: 'auto', fullUrl: false,
  endpoint: 'https://first.example.invalid/v1', apiKey: 'fake-key-custom', model: 'custom-vision',
};
const aiColors = JSON.stringify({
  bg: '#101520', panel: '#272c36', text: '#f1f3f6', accent: '#eaaac4',
  down: '#ee9a55', up: '#74b2e6', ok: '#71c994', warn: '#debf59', error: '#f18b8e',
  panelOpacity: 0.73, blur: 29,
});
const thumbData = 'data:image/jpeg;base64,VEhVTUI=';
const orderedJson = (value) => JSON.stringify(value, (_, item) =>
  item && typeof item === 'object' && !Array.isArray(item)
    ? Object.fromEntries(Object.entries(item).sort(([a], [b]) => a.localeCompare(b))) : item);
const jsonEq = (actual, expected, label) => eq(orderedJson(actual), orderedJson(expected), label);

function installImages(document) {
  const encodes = [];
  class Image {
    width = 1200;
    height = 600;
    naturalWidth = this.width;
    naturalHeight = this.height;
    set src(value) {
      this.url = value;
      queueMicrotask(() => this.onload?.());
    }
  }
  const create = document.createElement;
  document.createElement = (tag) => {
    const el = create(tag);
    if (tag !== 'canvas') return el;
    let source;
    const colors = [[47, 65, 121], [220, 91, 62], [62, 181, 106]];
    const pixels = {
      drawImage(image) { source = image.url; },
      getImageData(_x, _y, width, height) {
        const data = new Uint8ClampedArray(width * height * 4);
        const shift = source.includes('wall-2') ? 1 : 0;
        for (let y = 0; y < height; y++) {
          for (let x = 0; x < width; x++) {
            const [r, g, b] = colors[(Math.floor(3 * x / width) + shift) % colors.length];
            const i = (y * width + x) * 4;
            data[i] = r; data[i + 1] = g; data[i + 2] = b; data[i + 3] = 255;
          }
        }
        return { width, height, data };
      },
    };
    el.getContext = (type) => type === '2d' ? pixels : null;
    el.toDataURL = (type) => {
      encodes.push({ source, width: el.width, height: el.height, type });
      return thumbData;
    };
    return el;
  };
  return { Image, encodes };
}

async function fixture({ provider = original, consented = false, replies = {}, images = false } = {}) {
  const document = makeEventDocument(readUi('index.html'));
  const events = Object.assign(new EventTarget(), { ownerDocument: document });
  const calls = [], saved = [], unexpected = [];
  const timers = new Map();
  let nextTimer = 0;
  const answers = {
    load_theme_config: JSON.stringify({
      skin: 'plain', backgroundImage: '', panelOpacity: 0.45, bgBlur: 0, bgBrightness: 1,
      scrim: 0.3, backdropStyle: 'underlay', wrapOpacity: 0.62, imageMode: 'auto',
      ai: { provider, profiles: { [provider.preset]: provider }, consented },
    }),
    save_theme_config: ({ json }) => { saved.push(JSON.parse(json)); },
    set_tray_theme: undefined,
    ai_resolve_url: ({ provider: p }) => p.endpoint,
    ...replies,
  };
  const { Image, encodes } = images ? installImages(document) : {};
  const ctx = loadScripts(scripts, {
    document, Image, URL, Event: DomEvent, CustomEvent: DomEvent,
    Option: function Option(label, value) {
      const option = document.createElement('option');
      option.textContent = label;
      option.setAttribute('value', value);
      return option;
    },
    matchMedia: (query) => ({ matches: query === '(prefers-reduced-motion: reduce)', addEventListener() {} }),
    addEventListener: events.addEventListener.bind(events),
    dispatchEvent: events.dispatchEvent.bind(events),
    setTimeout(callback, delay) {
      const id = ++nextTimer;
      timers.set(id, { callback, delay });
      return id;
    },
    clearTimeout: (id) => timers.delete(id),
    __TAURI__: {
      event: { emit: async () => {} },
      core: { async invoke(command, args = {}) {
        calls.push({ command, args: structuredClone(args) });
        if (!Object.hasOwn(answers, command)) {
          unexpected.push(command);
          throw new Error(`Unexpected IPC: ${command}`);
        }
        const reply = answers[command];
        return typeof reply === 'function' ? reply(args) : reply;
      } },
    },
  });
  await ctx.NetPeekThemeUI.init();
  const t = {
    ctx, document, unexpected, encodes, saved,
    el: (id) => document.getElementById(id),
    ipc: (command) => calls.filter((call) => call.command === command).map((call) => call.args),
    async runTimers() {
      for (const [id, { callback }] of [...timers].sort((a, b) => a[1].delay - b[1].delay)) {
        if (timers.delete(id)) await callback();
      }
      await settle(t);
    },
  };
  return t;
}

function edit(t, id, value, type = 'change') {
  const el = t.el(id);
  if (typeof value === 'boolean') el.checked = value;
  else el.value = value;
  el.dispatchEvent(new DomEvent(type, { bubbles: true }));
}
function selectSkin(t, id) { t.el('skinCards').querySelector(`[data-skin="${id}"]`).click(); }
function selectWall(t, index) { t.el('wallGrid').querySelectorAll('.wall-card')[index].click(); }
async function settle(t) {
  await new Promise((resolve) => setImmediate(resolve));
  eq(t.document.errors.map(String).join(';'), '', '没有异步事件错误');
  eq(t.unexpected.join(','), '', '没有未声明的 IPC');
}
async function save(t) {
  t.ctx.dispatchEvent(new DomEvent('pagehide'));
  await settle(t);
  return t.saved.at(-1);
}
function deferred() {
  let resolve;
  const reply = new Promise((yes) => { resolve = yes; });
  return { reply, resolve };
}

section('首次切自定义不继承 Key，切回原预设恢复保存配置');
{
  const t = await fixture();
  eq(t.el('aiApiKey').value, original.apiKey, '初始预设读回自己的假 Key');
  edit(t, 'aiPreset', 'custom');
  eq(t.el('aiApiKey').value, '', '首次切自定义时 Key 为空');
  eq((await save(t))?.ai.provider.apiKey, '', '自定义保存时也不继承 Key');
  edit(t, 'aiPreset', original.preset);
  eq(t.el('aiEndpoint').value, original.endpoint, '恢复原地址');
  eq(t.el('aiProtocol').value, original.protocol, '恢复原协议');
  eq(t.el('aiAuthHeader').value, original.authHeader, '恢复原鉴权头');
  eq(t.el('aiFullUrl').checked, original.fullUrl, '恢复原完整地址选项');
  eq(t.el('aiModel').value, original.model, '恢复原模型');
  eq(t.el('aiApiKey').value, original.apiKey, '恢复原预设自己的假 Key');
  jsonEq((await save(t))?.ai.provider, original, '恢复的完整配置可保存');
}

section('切换 URL 来源时，界面、后续 IPC 和保存均不携带旧 Key');
{
  const t = await fixture({ provider: custom, replies: { ai_test: { latencyMs: 12 } } });
  eq(t.el('aiApiKey').value, custom.apiKey, '改地址前有已保存的假 Key');
  const next = 'https://second.example.invalid/v1';
  edit(t, 'aiEndpoint', next, 'input');
  edit(t, 'aiEndpoint', next, 'change');
  eq(t.el('aiApiKey').value, '', '跨来源编辑清空 Key 框');
  t.el('aiTest').click();
  await t.runTimers();
  const probe = t.ipc('ai_test').at(-1)?.provider;
  eq(probe?.endpoint, next, '测试发往新的地址');
  eq(probe?.apiKey, '', '新地址不收到旧 Key');
  const previews = t.ipc('ai_resolve_url').filter(({ provider }) => provider.endpoint === next);
  ok(previews.length, '重新计算新地址预览');
  ok(previews.every(({ provider }) => !provider.apiKey), '新地址预览也不携带旧 Key');
  const state = await save(t);
  eq(state?.ai.provider.apiKey, '', '清空后的活动 Key 被保存');
  eq(state?.ai.profiles.custom?.apiKey ?? '', '', '自定义 profile 不保留旧 Key');
}

for (const [label, command, button, staleValue, freshValue] of [
  ['模型列表', 'ai_models', 'aiFetchModels', ['old-model'], ['new-model']],
  ['测试连接', 'ai_test', 'aiTest', { latencyMs: 999, reply: 'stale' }, { latencyMs: 12, reply: 'fresh' }],
]) {
  section(`供应商切换：迟到的旧${label}不能覆盖新供应商`);
  const old = deferred(), fresh = deferred();
  const t = await fixture({ replies: { [command]: ({ provider }) =>
    provider.endpoint === original.endpoint ? old.reply : fresh.reply } });
  const models = () => t.el('aiModelList').querySelectorAll('button').map((b) => b.textContent);
  t.el(button).click();
  await settle(t);
  eq(t.ipc(command)[0]?.provider.endpoint, original.endpoint, '旧请求从原供应商发出');
  edit(t, 'aiPreset', 'openai');
  eq(t.el(button).disabled, false, '旧请求不阻塞新供应商');
  t.el(button).click();
  await settle(t);
  eq(t.ipc(command).length, 2, '新供应商发出了独立请求');
  const endpoint = t.el('aiEndpoint').value;
  eq(t.ipc(command)[1]?.provider.endpoint, endpoint, '新请求使用切换后的地址');
  fresh.resolve(freshValue);
  await settle(t);
  const status = t.el('aiStatus').textContent;
  ok(status.length && t.el('aiStatus').classList.contains('is-ok'), '新请求已经成功展示');
  if (command === 'ai_models') jsonEq(models(), ['new-model'], '展示新模型列表');
  old.resolve(staleValue);
  await settle(t);
  eq(t.el('aiStatus').textContent, status, '旧请求不能覆盖新状态');
  eq(t.el('aiEndpoint').value, endpoint, '切换后的地址不变');
  if (command === 'ai_models') {
    jsonEq(models(), ['new-model'], '旧模型不能顶掉新列表');
    t.el('aiModelList').querySelector('button')?.click();
    eq(t.el('aiModel').value, 'new-model', '仍可从新列表选择模型');
  }
}

section('非跟随皮肤下色板只改壁纸草稿；切回恢复缩略图和生成');
{
  const t = await fixture({ images: true, consented: true, replies: { ai_complete: aiColors } });
  eq(t.el('aiGenerate').disabled, true, '已有授权，但无图不能生成');
  selectWall(t, 0);
  await settle(t);
  const initial = await save(t);
  const thumb = t.el('bgThumb').style.backgroundImage;
  ok(thumb && thumb.includes(initial?.backgroundImage), '选图后缩略图指向当前壁纸');
  selectSkin(t, 'light');
  await settle(t);
  const before = t.el('cAccent').value;
  const beforeCss = t.document.documentElement.style.getPropertyValue('--accent');
  eq((await save(t))?.skin, 'light', '已切到不跟随壁纸的皮肤');
  eq(t.el('aiGenerate').disabled, true, '非跟随皮肤不能发起生成');
  eq(t.el('palRow').hidden, false, '仍可为闲置的壁纸草稿选色');
  const dot = t.el('palRow').querySelector('.pal-dot[aria-pressed="false"]');
  ok(dot, '合成壁纸经真实取色生成了其他色板候选');
  dot?.click();
  await settle(t);
  const after = await save(t);
  const draft = after?.imageDraft?.tokens;
  const oldDraft = initial?.imageDraft?.tokens;
  ok(draft?.accent && draft.accent !== oldDraft?.accent, '点击只更新壁纸草稿的强调色');
  eq(draft?.bg, oldDraft?.bg, '壁纸草稿的窗口底色不受换强调色影响');
  eq(after?.skin, 'light', '点击色板不会切换当前皮肤');
  eq(t.el('cAccent').value, before, '非跟随皮肤的取色器不跳色');
  eq(t.document.documentElement.style.getPropertyValue('--accent'), beforeCss, '当前皮肤的上屏颜色不变');

  selectSkin(t, 'image');
  await settle(t);
  eq(t.el('bgThumb').hidden, false, '恢复跟随后缩略图可见');
  eq(t.el('bgThumb').style.backgroundImage, thumb, '恢复同一张壁纸的缩略图');
  eq(t.el('aiGenerate').disabled, false, '已有授权，切回后可以生成');
  eq(t.el('cAccent').value, draft?.accent, '切回跟随后才应用所选的壁纸强调色');
  t.el('aiGenerate').click();
  await settle(t);
  eq(t.ipc('ai_complete').length, 1, '生成按钮发出请求');
  eq(t.ipc('ai_complete')[0]?.image, thumbData, '请求使用画布编码的缩略图');
  jsonEq(t.encodes.at(-1), { source: initial?.backgroundImage, width: 1024, height: 512, type: 'image/jpeg' },
    '缩略图取自恢复的壁纸并等比缩小');
  eq((await save(t))?.imageDraft?.source, 'ai', '当前请求正常应用且保存 AI 草稿');
}

const imageState = (state) => ({
  skin: state?.skin, background: state?.backgroundImage, draft: state?.imageDraft,
  opacity: state?.panelOpacity, blur: state?.bgBlur, consented: state?.ai.consented,
});
function imageView(t) {
  return {
    thumb: t.el('bgThumb').style.backgroundImage, hidden: t.el('bgThumb').hidden,
    accent: t.el('cAccent').value, opacity: t.el('stdOpacity').value, blur: t.el('stdBlur').value,
    cssAccent: t.document.documentElement.style.getPropertyValue('--accent'),
  };
}
for (const [action, invalidate, wall, consented, source] of [
  ['换壁纸', (t) => selectWall(t, 1), 1, true, 'standard'],
  ['清除壁纸', (t) => t.el('bgClear').click(), null, true, null],
  ['撤回授权', (t) => edit(t, 'aiConsent', false), 0, false, 'standard'],
]) {
  section(`AI 生成：${action}后迟到的结果不能应用或保存`);
  const late = deferred();
  const t = await fixture({ images: true, consented: true, replies: { ai_complete: () => late.reply } });
  selectWall(t, 0);
  await settle(t);
  t.el('aiGenerate').click();
  await settle(t);
  eq(t.ipc('ai_complete').length, 1, '旧请求已发出且仍在等待');
  invalidate(t);
  await settle(t);
  const baseline = imageState(await save(t));
  const view = imageView(t);
  const savedCount = t.saved.length;
  const expectedWall = wall === null ? '' : t.ctx.NetPeekTheme.WALLPAPERS[wall].src;
  eq(baseline.background, expectedWall, `${action}后的壁纸配置正确`);
  eq(baseline.consented, consented, `${action}后的授权状态正确`);
  eq(baseline.draft?.source ?? null, source, `${action}后的草稿状态正确`);
  late.resolve(aiColors);
  await settle(t);
  for (const write of t.saved.slice(savedCount)) {
    jsonEq(imageState(write), baseline, '迟到请求不能把旧壁纸的 AI 配色或材质写盘');
  }
  jsonEq(imageView(t), view, '迟到请求不能覆盖当前颜色、材质或缩略图');
  eq(t.el('aiStatus').classList.contains('is-ok'), false, '迟到请求不显示应用成功');
  if (wall === null || !consented) eq(t.el('aiGenerate').disabled, true, '不能重新生成');
  // 触发正常保存，连「只改了内存、暂未落盘」的陈旧草稿也能发现。
  edit(t, 'uiOpacity', t.el('uiOpacity').value, 'input');
  jsonEq(imageState(await save(t)), baseline, '下一次正常保存也不带入迟到结果');
}

process.exitCode = report('theme-events');
