// 极清前端外壳 + 首页/隔离区/历史/设置。分析页在 analysis.js。
// 所有系统能力只走 B.call 白名单桥接；确认语义与 WPF 版逐项一致（见 doClean）。
'use strict';

// ---------------- 工具 ----------------
window.LANG = 'zh';
function L(zh, en) { return window.LANG === 'en' ? en : zh; }
const $ = (sel, root) => (root || document).querySelector(sel);
const $$ = (sel, root) => Array.from((root || document).querySelectorAll(sel));
function esc(s) {
  return String(s == null ? '' : s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}
function icon(name, cls) { return `<svg class="${cls || 'ic'}"><use href="#i-${name}"/></svg>`; }
function extOf(name) { const m = /\.[^.\\]+$/.exec(name || ''); return m ? m[0].toLowerCase() : ''; }
function badge(tier) {
  const t = tier === 1 ? ['t1', L('放心清','Safe to clean')] : tier === 2 ? ['t2', L('需确认','Check first')] : ['t3', L('仅报告','Report only')];
  return `<span class="badge ${t[0]}">${t[1]}</span>`;
}
function toast(msg) {
  // 同文案去重（v0.2.0.4）：同一句提示正在显示时只续期、不再叠一条——旧行为下
  // 反复点同一个按钮能叠满屏同文案胶囊（明细弹窗「先点选一行。」叠罗汉即此）。
  const root = $('#toastRoot');
  const dup = Array.from(root.children).find((el) => el.textContent === msg);
  if (dup) {
    clearTimeout(dup._toastTimer);
    dup._toastTimer = setTimeout(() => dup.remove(), 3600);
    return;
  }
  const t = document.createElement('div');
  t.className = 'toast'; t.textContent = msg;
  root.appendChild(t);
  t._toastTimer = setTimeout(() => t.remove(), 3600);
}

// 对话框：confirmDlg → Promise<boolean>；choiceDlg 已并入 confirm 语义（确定/取消）
function showModal({ title, body, okText, cancelText, danger, wide, iconName, plain }) {
  return new Promise((resolve) => {
    const root = $('#modalRoot');
    root.innerHTML = `
      <div class="modal-mask">
        <div class="modal${wide ? ' wide' : ''}">
          <div class="modal-h">${iconName ? icon(iconName) : ''}${esc(title)}</div>
          <div class="modal-b${plain ? ' plain' : ''}">${plain ? body : esc(body)}</div>
          <div class="modal-f">
            <button class="btn" data-act="cancel">${esc(cancelText || L('取消','Cancel'))}</button>
            <button class="btn ${danger ? 'danger' : 'primary'}" data-act="ok">${esc(okText || L('确定','OK'))}</button>
          </div>
        </div>
      </div>`;
    const close = (v) => { root.innerHTML = ''; resolve(v); };
    $('[data-act="cancel"]', root).onclick = () => close(false);
    $('[data-act="ok"]', root).onclick = () => close(true);
    $('.modal-mask', root).addEventListener('mousedown', (e) => { if (e.target.classList.contains('modal-mask')) close(false); });
  });
}
function alertDlg(title, body) {
  return showModal({ title, body, okText: L('知道了','Got it'), cancelText: L('关闭','Close') }).then(() => {});
}
function promptDlg(title, label, initial) {
  return new Promise((resolve) => {
    const root = $('#modalRoot');
    root.innerHTML = `
      <div class="modal-mask">
        <div class="modal">
          <div class="modal-h">${esc(title)}</div>
          <div class="modal-b plain"><div style="color:var(--muted);margin-bottom:7px">${esc(label)}</div>
            <input type="text" id="promptInput"></div>
          <div class="modal-f">
            <button class="btn" data-act="cancel">${L('取消','Cancel')}</button>
            <button class="btn primary" data-act="ok">${L('确定','OK')}</button>
          </div>
        </div>
      </div>`;
    const input = $('#promptInput', root);
    input.value = initial || '';
    input.focus();
    const dot = (initial || '').lastIndexOf('.');
    if (dot > 0) input.setSelectionRange(0, dot); else input.select();
    const close = (v) => { root.innerHTML = ''; resolve(v); };
    $('[data-act="cancel"]', root).onclick = () => close(null);
    $('[data-act="ok"]', root).onclick = () => close(input.value);
    input.addEventListener('keydown', (e) => { if (e.key === 'Enter') close(input.value); if (e.key === 'Escape') close(null); });
  });
}
// 多选对话框（v0.3.8.6）：buttons = [{id, text, primary?, danger?}]，点哪个
// resolve 哪个 id；点遮罩/关不掉（没有右上角叉）一律 resolve(null) 当取消。
// showModal 只有确定/取消两键，隔离区改址这种「搬 / 不搬 / 取消」三选走这里。
function pickDlg({ title, body, iconName, buttons }) {
  return new Promise((resolve) => {
    const root = $('#modalRoot');
    root.innerHTML = `
      <div class="modal-mask">
        <div class="modal">
          <div class="modal-h">${iconName ? icon(iconName) : ''}${esc(title)}</div>
          <div class="modal-b">${esc(body)}</div>
          <div class="modal-f">
            ${buttons.map((b) => `<button class="btn ${b.danger ? 'danger' : b.primary ? 'primary' : ''}" data-pick="${esc(b.id)}">${esc(b.text)}</button>`).join('')}
          </div>
        </div>
      </div>`;
    const close = (v) => { root.innerHTML = ''; resolve(v); };
    $$('[data-pick]', root).forEach((btn) => { btn.onclick = () => close(btn.dataset.pick); });
    $('.modal-mask', root).addEventListener('mousedown', (e) => { if (e.target.classList.contains('modal-mask')) close(null); });
  });
}
// 右键菜单：items = [{label, icon, danger, action} | {sep:true}]
function showMenu(x, y, items) {
  const root = $('#menuRoot');
  root.innerHTML = `<div class="ctx-menu">${items.map((it, i) =>
    it.sep ? '<div class="sep"></div>' : `<button data-i="${i}" class="${it.danger ? 'danger' : ''}">${it.icon ? icon(it.icon) : ''}${esc(it.label)}</button>`).join('')}</div>`;
  const menu = $('.ctx-menu', root);
  menu.style.left = Math.min(x, innerWidth - 230) + 'px';
  menu.style.top = Math.min(y, innerHeight - items.length * 34 - 30) + 'px';
  $$('button', menu).forEach((b) => {
    b.onclick = () => { const it = items[+b.dataset.i]; root.innerHTML = ''; if (it && it.action) it.action(); };
  });
  const dismiss = (e) => { if (!menu.contains(e.target)) { root.innerHTML = ''; document.removeEventListener('mousedown', dismiss); } };
  setTimeout(() => document.addEventListener('mousedown', dismiss), 0);
}

// ---------------- 全局状态 ----------------
const S = {
  init: null, home: null, cards: [], checked: new Set(), shaderSel: {},
  scanning: false, cleaning: false, view: 'home', report: null,
  theme: { family: 'forestdew', mode: 'light', systemDark: false },
  // 内置 AI（v0.3.0）：ai＝配置状态；uf＝用户文件区数据，ufChecked＝本次勾选，
  // ufText＝AI 讲解原文（解锁后保留展示，看着讲解挑文件）
  ai: null, uf: null, ufChecked: new Set(), ufText: '',
  // 残留识别（v0.3.4）：res＝最近一次扫描结果，resChecked＝本次勾选，
  // resText＝AI 讲解原文；解锁口径与用户文件区一致（讲解成功才解锁、关软件失效）
  res: null, resChecked: new Set(), resText: '', resScanning: false, resSending: false, ufSending: false
};

// ---------------- 多主题（v0.2.4） ----------------
// 两维：配色家族 family × 明暗模式 mode（dark/light/system 跟随系统）。html 的
// data-theme 永远写「实际生效」的明暗、data-family 写家族——CSS 变量按这两维
// 拆分，语义色（放心清绿/需确认橙/危险红/信息蓝/已跳过橙）只随明暗走、绝不
// 随家族变。老四套（藏青/墨绿/石墨/酒红）品牌青绿也只随明暗走；v0.3.10.0 新
// 四套参考 Suwayomi 预设主题，其强调色随家族走（主色即主题身份，见 app.css）。
// 家族名单与宿主 WebState.ThemeFamilies 对应；样本色只用于设置页预览块。
const THEME_FAMILIES = [
  { id: 'navy', name: '藏青', nameEn: 'Navy', darkSf: '#162A47', lightBg: '#F2F5F9' },
  { id: 'ink', name: '墨绿', nameEn: 'Ink green', darkSf: '#183626', lightBg: '#EFF5F0' },
  { id: 'graphite', name: '石墨', nameEn: 'Graphite', darkSf: '#28292E', lightBg: '#F3F3F4' },
  { id: 'wine', name: '酒红', nameEn: 'Wine red', darkSf: '#37222D', lightBg: '#F8F1F3' },
  { id: 'suwayomi', name: '雾蓝', nameEn: 'Suwayomi', darkSf: '#1A1F3D', lightBg: '#F1F3FC' },
  { id: 'lavender', name: '薰衣草', nameEn: 'Lavender', darkSf: '#1D193B', lightBg: '#EDE2FF' },
  { id: 'forestdew', name: '林露', nameEn: 'Forest Dew', darkSf: '#14261D', lightBg: '#EDF5F0' },
  { id: 'rosegold', name: '玫瑰金', nameEn: 'Rosegold', darkSf: '#2A1A1D', lightBg: '#F3EFEE' }
];
function themeDark() {
  const t = S.theme;
  return t.mode === 'system' ? t.systemDark : t.mode !== 'light';
}
function applyTheme() {
  const dark = themeDark();
  const root = document.documentElement;
  root.dataset.family = S.theme.family;
  root.dataset.theme = dark ? 'dark' : 'light';
  // 宿主窗口边带底色同步：把当前 --bg 原色传过去，宿主不认识配色也能跟上；
  // bg 传空时宿主回落深/浅藏青（SetTheme 的兜底口径）。
  const bg = getComputedStyle(root).getPropertyValue('--bg').trim();
  B.call('window.setTheme', { dark, bg }).catch(() => {});
  // 分析页在场时树图按新底色重绘（画布读 CSS 变量，见 analysis.js）
  if (window.AnalysisView && window.AnalysisView.onThemeChanged) window.AnalysisView.onThemeChanged();
}
// 系统外观变更（宿主监听 Windows 个性化设置后推送）：只在跟随模式下重应用。
B.on('theme.system', (d) => {
  if (!S.theme) return;
  S.theme.systemDark = !!d.systemDark;
  if (S.theme.mode === 'system') applyTheme();
});

// ---------------- 窗口外壳 ----------------
function initShell() {
  const tb = $('#titlebar');
  // 拖拽自 v0.2.0.2 起主走 WebView2 官方 app-region：标题栏 CSS 已标 drag、按钮区
  // no-drag（见 app.css），宿主开 NonClientRegionSupport 后拖动/双击全由运行时＋系统
  // 接管，事件到不了页面。宿主开启失败降级时回到 v0.2.0.1 的宿主 NCHITTEST 方案，
  // 靠 reportDragRect 上报的几何判定；那条路下未最大化时标题栏事件同样被非客户区
  // 消费，最大化时宿主回 HTCLIENT、事件照常进页面，下面的 dblclick 负责还原。
  tb.addEventListener('dblclick', (e) => { if (!e.target.closest('.tb-btns')) toggleMax(); });
  $('#btnMin').onclick = () => B.call('window.minimize');
  $('#btnMax').onclick = () => toggleMax();
  $('#btnClose').onclick = () => B.call('window.close');
  reportDragRect();
  window.addEventListener('resize', reportDragRect);
  B.on('window.state', (d) => setMaxIcon(d.isMaximized));
  $$('#nav .nav-item').forEach((b) => b.onclick = () => switchView(b.dataset.view));
}
// 把标题栏矩形与窗口按钮区左界（CSS px，相对 viewport）报给宿主：
// 仅降级路径（宿主 NCHITTEST）的命中测试消费——宿主据此在标题栏区回 HTCAPTION、
// 按钮区回 HTCLIENT（按钮可点）；官方 app-region 路径下宿主存而不用，无副作用。
function reportDragRect() {
  const tb = $('#titlebar');
  if (!tb) return;
  const r = tb.getBoundingClientRect();
  const b = $('.tb-btns').getBoundingClientRect();
  B.call('window.setDragRect', { y: r.y, h: r.height, btnX: b.x }).catch(() => {});
}
function toggleMax() {
  B.call('window.toggleMaximize').then((r) => setMaxIcon(r.isMaximized)).catch(() => {});
}
function setMaxIcon(max) { $('#btnMax').innerHTML = icon(max ? 'restore-win' : 'max'); $('#btnMax').title = max ? L('还原','Restore') : L('最大化','Maximize'); }
function renderAdmin() {
  const el = $('#sbAdmin');
  if (!S.init) { el.innerHTML = ''; return; }
  if (S.init.isAdmin) {
    el.innerHTML = `<div class="adm-line">${icon('shield')}${L('已以管理员身份运行','Running as administrator')}</div>`;
  } else {
    el.innerHTML = `<div class="adm-line">${icon('shield')}${L('当前为普通权限','Running with standard rights')}</div>
      <button class="btn small" id="btnElevate">${L('以管理员身份重启','Restart as administrator')}</button>`;
    $('#btnElevate').onclick = async () => {
      try { await B.call('app.relaunchAdmin'); } catch (e) { toast(e.message); }
    };
  }
}
// 给 Promise 加超时：桥接请求「永不落定」是最危险的哑火形态（v0.2.0 的根因就是
// app.init 挂死、初始化代码一行不跑、整页空白还没日志）。快速的本地调用统一套
// 超时，超时按失败处理、落到错误态，不许无限干等。
function withTimeout(promise, ms, label) {
  return Promise.race([
    promise,
    new Promise((_, reject) => setTimeout(
      () => reject(new Error(`${label}${L('超时（','timed out after ')}${Math.round(ms / 1000)}${L(' 秒没等到回应）','s with no reply)')}`)), ms))
  ]);
}
// 统一的页面级错误态：人话说明＋错误信息＋「重试」按钮，永不许整页空白无提示。
// 异常同时经 B.logError 写进宿主启动日志（[前端异常] 行）。
function viewErrorState(title, err, retry) {
  const view = $('#view');
  if (!view) return;
  if (window.B && B.logError) B.logError('view', err);
  view.innerHTML = `<div class="empty"><div class="big">${esc(title)}</div>${esc((err && err.message) || err || '')}
    <div style="margin-top:14px"><button class="btn primary" id="btnViewRetry">${L('重试','Retry')}</button></div></div>`;
  const b = $('#btnViewRetry', view);
  if (b) b.onclick = retry;
}
// 视图代际（v0.3.7.3）：每次切页代际 +1，是全前端统一的「页面就绪信号」。
// 各页渲染器与页内异步装载器在入口捕获代际，每次 await 之后、碰 DOM 之前
// 必须先验 epochAlive——过期的续体直接收手。根治的竞态（v0.3.7.1 真机实证）：
// 装载器进门抓的元素引用在 await 期间随旧页 innerHTML 一起被换掉，续体拿
// 游离节点写 innerHTML 不报错、紧接着用 $('#…') 去新文档找旧页元素得到
// null 再挂 onclick 当场抛错（analysis.js loadResidue 的 resToggle 事件）。
// 判空只是兜底，代际校验才是时序本身的理顺：旧页的续体根本不许再碰 DOM。
let _viewEpoch = 0;
function viewEpoch() { return _viewEpoch; }
function epochAlive(ep) { return ep === _viewEpoch; }

function switchView(v) {
  S.view = v;
  _viewEpoch++;
  const viewEl = $('#view');
  if (viewEl) viewEl.classList.remove('fill');   // 分析页的整高填充模式由它自己进页时加，离页必撤
  $$('#nav .nav-item').forEach((b) => b.classList.toggle('active', b.dataset.view === v));
  // 切页面包屑（v0.3.7.3）：开始/完成两行落宿主诊断日志。再冻死时：有开始
  // 没完成＝冻在那一页的渲染或桥接里；两行齐全＝冻因在切页之外。
  if (window.B && B.stage) B.stage(`[切页] 开始 ${v}`);
  const t0 = performance.now();
  const run = () => {
    if (v === 'home') return renderHome();
    if (v === 'analysis') return window.AnalysisView.render();
    if (v === 'sysspace') return renderSysSpace();
    if (v === 'residue') return renderResidue();
    if (v === 'clinic') return renderClinic();
    if (v === 'quarantine') return renderQuarantine();
    if (v === 'history') return renderHistory();
    if (v === 'settings') return renderSettings();
    if (v === 'about') return renderAbout();
  };
  // 各页内部已有自己的数据错误态；这里兜住渲染期未预期的抛错，统一落错误态＋上报，
  // 不许任何一页因为数据形态意外而静默空白。
  Promise.resolve().then(run).then(() => {
    if (S.view === v && window.B && B.stage) B.stage(`[切页] 完成 ${v} ${Math.round(performance.now() - t0)}ms`);
  }).catch((e) => { if (S.view === v) viewErrorState(L('这一页没能打开','This page could not open'), e, () => switchView(v)); });
}

// ---------------- 首页 ----------------
async function loadHomeData() {
  S.home = await B.call('app.getHome');
  const last = await B.call('scan.getLast');
  if (last.hasScan) setCards(last.cards);
  if (!S.report) { const r = await B.call('report.get'); if (r) S.report = r; }
  // AI 配置状态顺手取一份（本地调用，失败就当未配置，AI 区不出现、不拖累首页）
  try { S.ai = await B.call('ai.status'); } catch (_) { S.ai = null; }
}
function setCards(cards) {
  S.cards = cards || [];
  S.checked = new Set();
  S.cards.forEach((c) => c.rows.forEach((r) => { if (r.checked && r.canCheck) S.checked.add(r.ruleId); }));
}
function allRows() { return S.cards.flatMap((c) => c.rows.map((r) => ({ card: c, row: r }))); }
function selectedRows() { return allRows().filter((x) => x.row.canCheck && S.checked.has(x.row.ruleId)).map((x) => x.row); }
function shaderSelFor(row) {
  if (!row || !row.shader) return null;
  const st = S.shaderSel[row.ruleId];
  if (st) return st;
  const b = row.shader.buckets || [];
  return { mode: 'age30', months: b.slice(1).map((x) => x.key) };
}
function shaderEff(row) {
  if (!row || !row.shader) return { bytes: row ? row.totalSize : 0, count: row ? row.fileCount : 0 };
  const st = shaderSelFor(row);
  const sh = row.shader;
  if (st.mode === 'all') return { bytes: sh.totalBytes, count: sh.totalCount };
  if (st.mode === 'months') {
    let bytes = 0, count = 0;
    (sh.buckets || []).forEach((x) => { if (st.months.includes(x.key)) { bytes += x.bytes; count += x.count; } });
    return { bytes, count };
  }
  return { bytes: sh.age30Bytes, count: sh.age30Count };
}
function shaderCtlHtml(r) {
  const st = shaderSelFor(r);
  const sh = r.shader;
  return `<div class="shader-ctl"><select class="sh-mode" data-shader-mode="${esc(r.ruleId)}"><option value="age30" ${st.mode === 'age30' ? 'selected' : ''}>${L('仅删 30 天前','Only files older than 30 days')}</option><option value="all" ${st.mode === 'all' ? 'selected' : ''}>${L('全部删除','Delete all')}</option><option value="months" ${st.mode === 'months' ? 'selected' : ''}>${L('按月清理','Clean by month')}</option></select>${st.mode === 'months' ? `<div class="shader-months">${(sh.buckets || []).map((b) => { const on = st.months.includes(b.key); return `<label class="${on ? 'on' : ''}"><input type="checkbox" data-shader-month="${esc(r.ruleId)}" value="${esc(b.key)}" ${on ? 'checked' : ''}> ${esc(b.label)} · ${esc(b.sizeText)}</label>`; }).join('')}</div>` : ''}</div>`;
}
function bindShaderCtls(root) {
  $$('.shader-ctl', root || document).forEach((el) => el.addEventListener('click', (e) => e.stopPropagation()));
  $$('select[data-shader-mode]', root || document).forEach((sel) => {
    sel.onchange = () => {
      const row = selectedRows().concat(allRows().map((x) => x.row)).find((r) => r.ruleId === sel.dataset.shaderMode);
      const cur = row ? shaderSelFor(row) : { mode: 'age30', months: [] };
      S.shaderSel[sel.dataset.shaderMode] = { mode: sel.value, months: cur.months || [] };
      refreshCardsAndBar();
    };
  });
  $$('input[data-shader-month]', root || document).forEach((cb) => {
    cb.onchange = () => {
      const id = cb.dataset.shaderMonth;
      const row = allRows().map((x) => x.row).find((r) => r.ruleId === id);
      const cur = row ? shaderSelFor(row) : { mode: 'months', months: [] };
      const months = new Set(cur.months || []);
      if (cb.checked) months.add(cb.value); else months.delete(cb.value);
      S.shaderSel[id] = { mode: 'months', months: [...months] };
      refreshCardsAndBar();
    };
  });
}

// ---------------- 更新提醒（v0.3.8.2） ----------------
// 宿主启动时异步查一次 GitHub 最新版，结果经 app.init 与更新推送事件到这里
// （S.update = {hasUpdate, latestTag, current, dismissed}）。只提醒：首页顶上一行
// 可关闭的小条，点了「查看」才用浏览器打开下载页——不弹窗、不自动下载。
// 查不到网时宿主什么都不推，这一行就永远不出现，界面当没这回事。
function updateBarHtml() {
  const u = S.update;
  if (!u || !u.hasUpdate || u.dismissed) return '';
  return `<div class="update-bar" id="updateBar">${icon('download')}<span class="upd-text">${L('有新版本 ','New version ')}${esc(u.latestTag)}${L(' 可用',' available')}</span><button class="btn small" id="updView">${L('查看','View')}</button><button class="upd-close" id="updClose" ${L('title="关闭这个版本的提示"','title="${L(’关闭这个版本的提示’,’Dismiss this version’)}"')}>${icon('close')}</button></div>`;
}
function bindUpdateBar() {
  const uv = $('#updView');
  if (uv) uv.onclick = async () => {
    try {
      const r = await B.call('app.openUrl', { url: 'https://github.com/xiyanwanjiaa/jiqing/releases/latest' });
      if (r && r.ok === false) toast(r.message);
    } catch (e) { toast(L('没能打开浏览器：','Could not open the browser: ') + ((e && e.message) || e)); }
  };
  const uc = $('#updClose');
  if (uc) uc.onclick = async () => {
    try { S.update = await B.call('app.dismissUpdate', { tag: S.update.latestTag }); } catch (_) { /* 关不掉也先把条撤了，下次启动再说 */ if (S.update) S.update.dismissed = true; }
    applyUpdateUi();
  };
}
// 检查结果迟到（首页已渲染完才查到）时补上/撤下提示条，只动这一行 DOM，
// 不重渲染整页——别把用户正在看的列表冲掉。关于页在场时同步它的「有新版」标记。
function applyUpdateUi() {
  const want = !!(S.update && S.update.hasUpdate && !S.update.dismissed);
  const bar = $('#updateBar');
  if (want && !bar && S.view === 'home') {
    const view = $('#view');
    if (view) {
      const tmp = document.createElement('div');
      tmp.innerHTML = updateBarHtml();
      if (tmp.firstElementChild) { view.prepend(tmp.firstElementChild); bindUpdateBar(); }
    }
  } else if (!want && bar) bar.remove();
  const mark = $('#abUpdateMark');
  if (mark) {
    mark.style.display = (S.update && S.update.hasUpdate) ? '' : 'none';
    if (S.update && S.update.hasUpdate) mark.textContent = L('有新版 ','New version ') + S.update.latestTag;
  }
}
B.on('update.changed', (d) => { S.update = d; applyUpdateUi(); });

async function renderHome() {
  const ep = viewEpoch();
  const view = $('#view');
  if (!S.home) {
    try { await withTimeout(loadHomeData(), 15000, L('读取首页数据','loading home data')); }
    catch (e) { if (epochAlive(ep)) viewErrorState(L('首页加载失败','Failed to load home'), e, () => renderHome()); return; }
    // 等数据期间用户已切走：本续体收手，不许拿首页 HTML 盖掉当前页
    // （#view 元素本身跨页不变，写它就是写当前页）。
    if (!epochAlive(ep)) return;
  }
  const h = S.home;
  const R = 52, CIRC = 2 * Math.PI * R;
  const usedPct = h.totalBytes > 0 ? (h.usedBytes / h.totalBytes) : 0;
  let html = updateBarHtml() + `
  <div class="hero">
    <div class="donut">
      <svg width="118" height="118" viewBox="0 0 118 118">
        <circle cx="59" cy="59" r="${R}" fill="none" stroke="var(--border-soft)" stroke-width="10"/>
        <circle cx="59" cy="59" r="${R}" fill="none" stroke="url(#donutGrad)" stroke-width="10" stroke-linecap="round"
          stroke-dasharray="${(CIRC * usedPct).toFixed(1)} ${CIRC.toFixed(1)}"/>
        <defs><linearGradient id="donutGrad" x1="0" y1="0" x2="1" y2="1"><stop offset="0" style="stop-color:var(--accent)"/><stop offset="1" style="stop-color:var(--accent2)"/></linearGradient></defs>
      </svg>
      <div class="d-center"><div class="d-pct">${esc(h.usedPctText)}</div><div class="d-cap">${L('已用','Used')}</div></div>
    </div>
    <div class="hero-main">
      <div class="hero-drive">${esc(h.driveText)}</div>
      <div class="hero-detail">${esc(h.driveDetail)}</div>
      ${S.cards.length ? `<div class="hero-total">${esc(totalCleanableText())}</div><div class="hero-totals">${esc(h.totalText2 || '')}</div>`
        : `<div class="hero-total">${L('还没扫描过','Not scanned yet')}<span class="unit-note">　${L('点右边「开始扫描」，先看看能清出多少','Click Start scan on the right to see how much can be freed')}</span></div>`}
      <div class="hero-promise">${icon('shield')}<span>${L('只清缓存、临时文件和卸载残留——你的照片、文档、下载与聊天记录，一律不碰。','Only caches, temp files and uninstall leftovers — your photos, documents, downloads and chats are never touched.')}</span></div>
      <div class="meta-line">${esc(h.lastCleanText)} · ${esc(h.quarantineText)}</div>
    </div>
    <div class="hero-actions">
      <button class="btn primary" id="btnScan">${icon('scan')}${S.scanning ? L('扫描中…','Scanning…') : L('开始扫描','Start scan')}</button>
      ${S.scanning ? '<button class="btn" id="btnScanCancel">' + L('取消扫描','Cancel scan') + '</button>' : ''}
      <div class="progress-line" id="scanProg"></div>
    </div>
  </div>`;
  html += censusPanelHtml();
  if (h.warnings && h.warnings.length)
    html += `<div class="warn-list">${h.warnings.map((w) => `<div class="warn-item">${icon('warn')}${esc(w)}</div>`).join('')}</div>`;
  if (S.report) html += reportHtml(S.report);
  if (S.cards.length) html += aiPanelHtml();
  html += '<div id="cardsWrap">' + cardsHtml() + '</div>';
  html += selbarHtml();
  // 用户文件区只在 AI 已配置时存在（用户定版：无 AI 时该区在产品里不存在）
  if (S.ai && S.ai.configured) html += userFilesHtml();
  // 残留识别自 v0.3.4.4 起是独立页（左侧导航），首页只管扫描清理，不再拼它
  view.innerHTML = html;
  bindUpdateBar();
  $('#btnScan').onclick = doScan;
  const bc = $('#btnScanCancel'); if (bc) bc.onclick = () => B.call('scan.cancel');
  bindCards(view);
  bindShaderCtls(view);
  bindSelbar(view);
  hydrateAppIcons(view);
  const bai = $('#btnAiInterpret'); if (bai) bai.onclick = () => {
    if (!(S.ai && S.ai.configured)) { switchView('settings'); return; }
    doAiInterpret();
  };
  const bce = $('#btnCensus'); if (bce) bce.onclick = doCensus;
  const bul = $('#btnUfLoad'); if (bul) bul.onclick = loadUserFiles;
}
function totalCleanableText() {
  let t = 0;
  S.cards.forEach((c) => { if (c.visible) t += c.totalSize; });
  return t > 0 ? fmtBytes(t) : L('干干净净','All clean');
}
function fmtBytes(n) {
  const u = ['B', 'KB', 'MB', 'GB', 'TB']; let v = n || 0, i = 0;
  while (v >= 1024 && i < u.length - 1) { v /= 1024; i++; }
  return v.toFixed(2) + ' ' + u[i];
}
function reportHtml(r) {
  return `<div class="report-box">
    <div class="r-sum">${r.dryRun ? L('演习清理报告','Dry-run report') : L('清理报告','Cleanup report')}：${esc(r.summary)}</div>
    ${(r.lines || []).map((l) => `<div class="r-line">${esc(l)}</div>`).join('')}
    ${(r.skipLines || []).map((l) => `<div class="r-line">${esc(l)}</div>`).join('')}
    ${(r.failures && r.failures.length) ? r.failures.map((f) => `<div class="r-fail">${L('失败：','Failed: ')}${esc(f)}</div>`).join('') : '<div class="r-line">' + L('没有失败项。','No failures.') + '</div>'}
  </div>`;
}
// ---------------- 内置 AI（v0.3.0） ----------------
// 红线：AI 只出文字建议，界面上没有任何「按 AI 说的删」的通道；verdict（规则
// 结论）与 AI 回答分开展示，冲突时以 verdict 为准并红字标注（宿主已判定）。
function aiPanelHtml() {
  const cfg = S.ai && S.ai.configured;
  return `<div class="ai-panel">
    <div class="ai-head">${icon('chat')}<div class="ai-titles"><div class="ai-title">${L('AI 解读','AI review')}</div>
      <div class="ai-sub">${cfg ? L('让 AI 讲讲这次扫描：能清什么、哪些别动、预计腾多少','Let the AI explain this scan: what can go, what to leave, how much you’d free') : L('在设置里填好 AI 的接口和 Key 后，扫描完可以让 AI 帮你解读一次','Once you’ve added an AI endpoint and Key in Settings, the AI can review each scan for you')}</div></div>
      <button class="btn small" id="btnAiInterpret">${cfg ? L('AI 解读本次扫描','AI review of this scan') : L('去配置 AI','Set up AI')}</button>
    </div>
    <div class="ai-body" id="aiBody" style="display:none"></div>
  </div>`;
}
async function doAiInterpret() {
  const body = $('#aiBody'); const btn = $('#btnAiInterpret');
  if (!body) return;
  body.style.display = '';
  body.innerHTML = '<div class="ai-note">' + L('正在问 AI…（只发这次扫描的名称和大小，不发任何文件内容）','Asking the AI… (only this scan’s names and sizes are sent, never file contents)') + '</div>';
  if (btn) btn.disabled = true;
  try {
    const ip = await B.call('ai.interpretScan');
    if (!ip.ok) { body.innerHTML = `<div class="ai-err">${esc(ip.error)}</div>`; return; }
    let h = `<div class="ai-text">${esc(ip.text)}</div>`;
    (ip.conflicts || []).forEach((n) => {
      h += `<div class="ai-conflict">${icon('warn')}${L('注意：AI 提到了可以清理「','Note: the AI said “')}${esc(n)}${L('」，但它在极清规则里是「仅报告」项——以规则为准，不要删。','” can be cleaned, but JiQing rules mark it Report only — trust the rules, do not delete it.')}</div>`;
    });
    h += '<div class="ai-note">' + L('AI 只提供建议，不会替你删任何东西；清理仍按上面的勾选与确认流程走。','The AI only advises — it never deletes anything; cleanup still follows the tick-and-confirm flow above.') + '</div>';
    body.innerHTML = h;
  } catch (e) {
    body.innerHTML = `<div class="ai-err">${esc(e.message)}</div>`;
  } finally { if (btn) btn.disabled = false; }
}
// ---------------- 一键询问 AI（v0.3.7） ----------------
// 不依赖扫描结果：点一下先做全盘只读盘点（只统计路径和大小，不读文件
// 内容），盘点数据附在内置提问模板后面组成询问包。配了 AI 就直接送
// 内置 AI 解读；没配就导出询问包文件，丢给任意 AI 也是同一套问法。
// 红线同 AI 面板：AI 只出文字，界面上没有任何「按 AI 说的删」的通道。
function censusPanelHtml() {
  const cfg = S.ai && S.ai.configured;
  return `<div class="ai-panel">
    <div class="ai-head">${icon('chat')}<div class="ai-titles"><div class="ai-title">${L('一键询问 AI','Ask the AI in one click')}</div>
      <div class="ai-sub">${cfg
        ? L('一键完成本机只读盘点：大文件夹、大文件、临时/缓存/下载/回收站逐项量，系统大头单列；结果连同分析要求一起发给 AI 解读','One-click read-only inventory of this PC: big folders, big files, temp/cache/downloads/recycle bin measured item by item, system hogs listed separately; the results go to the AI with the analysis brief')
        : L('一键完成本机只读盘点（只统计路径和大小，不读文件内容）；还没配 AI 时，把盘点结果导出成询问包文件，可以丢给任何 AI 问','One-click read-only inventory of this PC (paths and sizes only, never file contents); with no AI configured, export the results as a question pack you can give to any AI')}</div></div>
      <button class="btn small" id="btnCensus">${cfg ? L('盘点并问 AI','Inventory & ask AI') : L('盘点并导出询问包','Inventory & export a question pack')}</button>
    </div>
    <div class="ai-body" id="censusBody" style="display:none"></div>
  </div>`;
}
async function doCensus() {
  const body = $('#censusBody'); const btn = $('#btnCensus');
  if (!body) return;
  body.style.display = '';
  body.innerHTML = '<div class="ai-note">' + L('正在盘点这台电脑…（全盘只读统计，只看路径和大小，不读任何文件内容，可能要小半分钟）','Taking inventory of this PC… (read-only, paths and sizes only, never file contents — may take half a minute or so)') + '</div>';
  if (btn) btn.disabled = true;
  try {
    if (S.ai && S.ai.configured) {
      const r = await B.call('ai.censusAsk');
      if (!r.configured) { body.innerHTML = '<div class="ai-err">' + L('尚未配置 AI。','AI is not configured yet.') + '</div>'; return; }
      if (!r.ok) { body.innerHTML = `<div class="ai-err">${esc(r.error)}</div>`; return; }
      body.innerHTML = `<div class="ai-text">${esc(r.text)}</div><div class="ai-note">${L('AI 只提供建议，不会替你删任何东西；要清理请回到上面的卡片勾选、按确认流程走。','The AI only advises — it never deletes anything; to clean, go back to the cards above and follow the confirm flow.')}</div>`;
    } else {
      const redact = !(S.ai && S.ai.redact === false);
      const r = await B.call('ai.censusExport', { redact });
      if (r.saved) body.innerHTML = `<div class="ai-note">${L('询问包已导出到：','Question pack exported to: ')}${esc(r.path)}${L('<br>把这个文件发给任何 AI（或把内容粘贴过去），它会按里面的要求先给汇总、再给明细。文件里只有路径和大小，没有任何文件内容。','<br>Send this file to any AI (or paste its contents) — it will answer with a summary first, then details. The file holds only paths and sizes, no file contents.')}</div>`;
      else body.innerHTML = '<div class="ai-note">' + L('已取消导出。','Export cancelled.') + '</div>';
    }
  } catch (e) {
    body.innerHTML = `<div class="ai-err">${esc(e.message)}</div>`;
  } finally { if (btn) btn.disabled = false; }
}
// verdict 等级 → 语义色类（与全站徽标同一套语义色，家族配色不许改语义）
function verdictCls(level) {
  return { TierOne: 'v-ok', TierTwo: 'v-warn', TierThree: 'v-info', Protected: 'v-bad', Caution: 'v-warn', Neutral: 'v-neutral' }[level] || 'v-neutral';
}
// 选中行提问的回答块（首页明细与分析页共用）：冲突标注在最前，然后是规则
// 结论条，最后才是 AI 原文——顺序即口径：规则在前、AI 在后。
function aiAnswerHtml(ai) {
  if (!ai.configured) return '<div class="ai-err">' + L('还没配置 AI：先去「设置 → AI 分析」填上接口地址和你的 API Key，填好回来就能问。','AI is not configured: go to Settings → AI analysis, fill in the endpoint and your API Key, then come back and ask.') + '</div>';
  if (!ai.ok) return `<div class="ai-err">${esc(ai.error)}</div>`;
  return `${ai.conflict ? `<div class="ai-conflict">${icon('warn')}${esc(ai.conflictNote)}</div>` : ''}
    <div class="ai-verdict ${verdictCls(ai.verdictLevel)}">${esc(ai.verdictText)}</div>
    <div class="ai-text">${esc(ai.text)}</div>
    <div class="ai-note">${L('AI 只提供建议，不会替你删任何东西。','The AI only advises — it never deletes anything.')}</div>`;
}

// ---------------- 用户文件区（v0.3.0） ----------------
// 用户定版逻辑：无 AI 不出现；有 AI 时先讲解、看完才解锁本次勾选（关软件
// 失效）；勾选后也只是送进普通清理列表，照常确认＋隔离区。
function userFilesHtml() {
  return `<div class="ai-panel">
    <div class="ai-head">${icon('folder')}<div class="ai-titles"><div class="ai-title">${L('用户文件 · 照片 / 文档 / 下载','User files · Photos / Documents / Downloads')}</div>
      <div class="ai-sub">${L('这些是你的个人文件，极清永远不会自动清，也没有一键清理。要动它们，先让 AI 讲清是什么，你看完再亲手挑。','These are your personal files. JiQing never cleans them automatically and there is no one-click cleanup. To touch them, let the AI explain what they are first, then pick them yourself.')}</div></div>
      <button class="btn small" id="btnUfLoad">${L('看看里面有什么','See what is inside')}</button>
    </div>
    <div class="ai-body" id="ufBody" style="display:none"></div>
  </div>`;
}
async function loadUserFiles() {
  const ep = viewEpoch();
  const body = $('#ufBody');
  if (!body) return;
  body.style.display = '';
  body.innerHTML = '<div class="ai-note">' + L('正在盘点照片 / 文档 / 下载…','Taking stock of Photos / Documents / Downloads…') + '</div>';
  try {
    const uf = await B.call('userfiles.get');
    if (!epochAlive(ep)) return;   // 已切走：paintUserFiles 是现查文档的，过期不许画
    S.uf = uf;
    S.ufChecked = new Set();
    paintUserFiles();
  } catch (e) { if (epochAlive(ep)) body.innerHTML = `<div class="ai-err">${esc(e.message)}</div>`; }
}
function paintUserFiles() {
  const body = $('#ufBody');
  if (!body || !S.uf) return;
  const unlocked = !!S.uf.unlocked;
  let h = '';
  S.uf.folders.forEach((fo) => {
    h += `<div class="uf-folder"><div class="uf-fhead"><span class="uf-label">${esc(fo.label)}</span><span class="uf-root" title="${esc(fo.rootPath)}">${esc(fo.rootPath)}</span><span class="uf-total">${esc(fo.totalText)}</span></div>`;
    h += fo.items.length ? fo.items.map((it) => `
      <label class="uf-row"><input type="checkbox" data-ufpath="${esc(it.path)}" ${unlocked ? '' : 'disabled'} ${S.ufChecked.has(it.path) ? 'checked' : ''}>
        <span class="uf-name" title="${esc(it.path)}">${it.isDir ? `<span class="d-ic" data-dpath="${esc(it.path)}">${icon('foldery')}</span>` : `<span class="f-ic" data-fext="${esc(extOf(it.name))}" data-fpath="${esc(it.path)}">${icon('other')}</span>`}${esc(it.name)}</span>
        <span class="uf-size">${esc(it.sizeText)}</span><span class="uf-time">${esc(it.timeText)}</span></label>`).join('')
      : '<div class="uf-row"><span class="uf-name">' + L('（空的）','(empty)') + '</span></div>';
    h += '</div>';
  });
  if (!unlocked) {
    h += `<div class="ai-note">${L('先让 AI 把这些都是什么讲一遍——听完讲解，在这次打开软件期间你才能勾选。','Let the AI explain what these are first — after the explanation you can tick items, for this run of the app only.')}</div>
      <div class="ai-actions"><button class="btn primary" id="btnUfExplain">${L('让 AI 先讲一遍','Let the AI explain first')}</button><span class="ai-note" id="ufExplainState"></span></div>
      ${S.ufText ? `<div class="ai-text">${esc(S.ufText)}</div>` : ''}`;
  } else {
    h += `${S.ufText ? `<div class="ai-text">${esc(S.ufText)}</div>` : ''}
      <div class="ai-note">${L('已解锁（关掉软件就失效，下次要重新听讲解）：勾选后点下面按钮送去清理，之后在上面的列表里勾选「手动选择（来自用户文件）」按普通流程清理——文件先进隔离区，可还原。','Unlocked (closing the app locks it again — you will need the explanation next time): tick items, send them to cleanup below, then tick “Manual selection (from user files)” in the list above and clean as usual — files go to quarantine first and can be restored.')}</div>
      <div class="ai-actions"><button class="btn primary" id="btnUfSend">${L('把勾选的送去清理','Send ticked items to cleanup')}</button></div>`;
  }
  body.innerHTML = h;
  hydrateDirIcons(body);
  hydrateFileIcons(body);
  $$('input[data-ufpath]', body).forEach((cb) => cb.onchange = () => {
    if (cb.checked) S.ufChecked.add(cb.dataset.ufpath); else S.ufChecked.delete(cb.dataset.ufpath);
  });
  const ex = $('#btnUfExplain', body); if (ex) ex.onclick = doUfExplain;
  const sd = $('#btnUfSend', body); if (sd) sd.onclick = doUfSend;
}
async function doUfExplain() {
  const st = $('#ufExplainState');
  if (st) st.textContent = L('正在问 AI…','Asking the AI…');
  try {
    const ex = await B.call('userfiles.explain');
    if (!ex.ok) { toast(ex.error); if (st) st.textContent = ''; return; }
    S.ufText = ex.text;
    if (S.uf) S.uf.unlocked = ex.unlocked;
    paintUserFiles();
  } catch (e) { toast(e.message); if (st) st.textContent = ''; }
}
// ---------------- 残留识别（v0.3.4；v0.3.4.4 起独立成页） ----------------
// 引擎先认亲（文件夹 × 在装清单，清单只在本地匹配、绝不外传），分三堆：
// 有主：认得出归属的只报占地方大的，小的不列；系统本体、系统组件不碰；
// 没主的才是疑似残留。疑似残留先「仅报告不动手」，
// 解锁后才可勾选，送去清理照常走确认＋隔离区。解锁两条路并存（v0.3.4.4
// 用户裁决）：AI 照经验规则库讲清后解锁，或手动解锁（平话确认认下风险）；
// 都是按次的，重新扫描/关软件后回到锁定。看不懂清单时还有「导出给 AI
// 分析」：把残留清单存成文件丢给任意 AI 讲（在装清单不进报告）。
// v0.3.4.4 起整块从首页搬到左侧导航的独立页「残留识别」，首页只管扫描清理。
// ---------------- 删不掉会诊（v0.3.8） ----------------
// 输入一个删不掉的路径：宿主查占用（Restart Manager）与所有者，引擎判
// 类别给分级处置。处置动作只有「移入隔离区」一个，走既有安全模型；
// 强杀进程、夺权改 ACL 这类事只给指引、极清不代劳。
function renderClinic() {
  const ep = viewEpoch();
  const view = $('#view');
  view.innerHTML = `<div class="ai-panel">
    <div class="ai-head">${icon('shield')}<div class="ai-titles"><div class="ai-title">${L('删不掉会诊','Can’t-delete clinic')}</div>
      <div class="ai-sub">${L('文件删不掉，先别急着找强删工具。把路径填进来（或选一个），极清先查清楚：是被程序占着、被资源管理器抓着、被系统服务锁着，还是重装系统留下的旧账户权限问题——再按类型给你处置办法。','Can’t delete a file? Don’t reach for a force-delete tool yet. Enter a path (or pick one) and JiQing checks what is going on — held by a program, Explorer, a system service, or old-account permissions left by a reinstall — then gives the right remedy for that type.')}</div></div></div>
    <div class="ai-body" style="display:block">
      <div class="set-row"><label>${L('路径','Path')}</label>
        <input type="text" id="clinicPath" placeholder="${L('如','e.g.')} C:\\${L('某文件夹','folder')}\\${L('删不掉的文件','file-that-wont-delete')}.dat" style="flex:1;min-width:280px">
        <button class="btn small" id="clinicPickFile">${L('选文件…','Pick file…')}</button>
        <button class="btn small" id="clinicPickFolder">${L('选文件夹…','Pick folder…')}</button>
        <button class="btn primary" id="clinicGo">${L('开始会诊','Diagnose')}</button>
      </div>
      <div id="clinicResult"></div>
    </div>
  </div>`;
  const input = $('#clinicPath');
  $('#clinicPickFile').onclick = async () => {
    try { const r = await B.call('clinic.pickFile'); if (r && r.path) input.value = r.path; } catch (e) { toast(e.message); }
  };
  $('#clinicPickFolder').onclick = async () => {
    try { const r = await B.call('clinic.pickFolder'); if (r && r.path) input.value = r.path; } catch (e) { toast(e.message); }
  };
  $('#clinicGo').onclick = async () => {
    const path = input.value.trim();
    if (!path) { toast(L('先填一个路径，或用右边的按钮选。','Enter a path first, or pick one with the buttons.')); return; }
    const box = $('#clinicResult');
    box.innerHTML = '<div class="ai-note">' + L('正在查占用与权限…','Checking locks and permissions…') + '</div>';
    try {
      const d = await B.call('clinic.diagnose', { path });
      if (!epochAlive(ep)) return;
      box.innerHTML = `
        <div class="uf-folder"><div class="uf-fhead"><span class="uf-label">${esc(d.title)}</span><span class="uf-root">${esc(d.path)}</span></div>
          <div class="ai-note" style="margin-top:6px">${esc(d.explanation)}</div>
          ${d.lockers && d.lockers.length ? `<div class="ai-note" style="margin-top:4px">${L('查到的占用进程：','Locking processes found: ')}${d.lockers.map(esc).join('、')}</div>` : ''}
          <div style="margin-top:8px">${(d.steps || []).map((s, i) => `<div class="ai-note">${i + 1}. ${esc(s)}</div>`).join('')}</div>
          ${d.canTryQuarantine ? `<div class="ai-actions"><button class="btn primary" id="clinicQuarantine">${L('移入隔离区试试','Try moving to quarantine')}</button><span class="ai-note" id="clinicQState"></span></div>` : ''}
        </div>`;
      const qb = $('#clinicQuarantine');
      if (qb) qb.onclick = async () => {
        const days = (S.home && S.home.retentionDays) || 7;
        const ok = await showModal({
          title: L('移入隔离区','Move to quarantine'), iconName: 'warn', okText: L('移入隔离区','Move to quarantine'),
          body: `${L('将试着把这一项移入隔离区（保留 ','Will try to move this item into quarantine (kept for ')}${days}${L(' 天，期间能在「隔离区」页还原）。\n\n还被程序占着的话可能移不动——那不是极清不努力，是 Windows 不让动打开中的文件，按会诊步骤先把占用放开再来。继续吗？',' days, restorable from the Quarantine page).\n\nIf a program still holds it, the move may fail — that is Windows refusing to move an open file, not JiQing slacking. Release the lock per the steps above and try again. Continue?')}`
        });
        if (!ok) return;
        const st = $('#clinicQState'); if (st) st.textContent = L('正在移动…','Moving…');
        qb.disabled = true;
        try {
          const r = await B.call('clinic.quarantine', { path: d.path });
          if (st) st.textContent = '';
          await alertDlg(L('移入隔离区','Move to quarantine'), r.message);
        } catch (e) { if (st) st.textContent = ''; await alertDlg(L('移入隔离区','Move to quarantine'), e.message); }
        finally { qb.disabled = false; }
      };
    } catch (e) {
      if (epochAlive(ep)) box.innerHTML = `<div class="ai-err">${esc(e.message)}</div>`;
    }
  };
}

function renderResidue() {
  const ep = viewEpoch();
  const view = $('#view');
  view.innerHTML = residueHtml();
  const brs = $('#btnResScan'); if (brs) brs.onclick = doResidueScan;
  if (S.res) paintResidue();
  // AI 配置状态供讲解入口与导出脱敏口径用；首页一般已经取过，直奔本页时补取
  // 一次（失败就当未配置，手动解锁与导出报告照样能用），回来后按新状态重绘。
  if (!S.ai) {
    B.call('ai.status').then((ai) => { S.ai = ai; if (epochAlive(ep) && S.res) paintResidue(); }).catch(() => {});
  }
}
function residueHtml() {
  return `<div class="ai-panel">
    <div class="ai-head">${icon('search')}<div class="ai-titles"><div class="ai-title">${L('残留识别 · AppData 与 ProgramData','Leftover finder · AppData & ProgramData')}</div>
      <div class="ai-sub">${L('把数据文件夹逐个跟在装软件对一遍：认得出归属的，只挑占地方大的报，小的不列；系统本体、系统组件不碰；认不出的就是疑似卸载残留，先报告不动手，AI 讲清了你再决定。','Each data folder is matched against your installed apps: folders with an owner are only listed when they take real space; Windows itself and system components are never touched; unrecognised folders are suspected uninstall leftovers — reported first, never touched, and the AI explains them before you decide.')}</div></div>
      <button class="btn small" id="btnResScan">${S.resScanning ? L('扫描中…','Scanning…') : L('扫描残留','Scan for leftovers')}</button>
    </div>
    <div class="ai-body" id="resBody" style="display:none"></div>
  </div>`;
}
async function doResidueScan() {
  const ep = viewEpoch();
  const body = $('#resBody');
  if (!body || S.resScanning) return;
  S.resScanning = true;
  const btn = $('#btnResScan'); if (btn) { btn.disabled = true; btn.textContent = L('扫描中…','Scanning…'); }
  body.style.display = '';
  body.innerHTML = '<div class="ai-note" id="resProg">' + L('正在逐个认亲…','Matching owners one by one…') + '</div>';
  try {
    const res = await B.call('residue.scan');
    S.res = res;
    S.resChecked = new Set();
    S.resText = '';
    if (epochAlive(ep)) paintResidue();
  } catch (e) {
    if (epochAlive(ep)) body.innerHTML = `<div class="ai-err">${esc(e.message)}</div>`;
  } finally {
    S.resScanning = false;
    if (btn) { btn.disabled = false; btn.textContent = L('重新扫描残留','Rescan for leftovers'); }
  }
}
B.on('residue.progress', (d) => { const p = $('#resProg'); if (p) p.textContent = d.text || ''; });
function paintResidue() {
  const body = $('#resBody');
  if (!body || !S.res) return;
  body.style.display = '';
  const r = S.res;
  const unlocked = !!r.unlocked;
  const cfg = S.ai && S.ai.configured;
  let h = '';
  h += `<div class="ai-actions"><button class="btn" id="btnResExport">${icon('export')}${L('导出给 AI 分析','Export for AI analysis')}</button><span class="ai-note">${L('看不懂这些文件夹名？把残留清单存成文件，丢给任意 AI 逐个讲清——你装了哪些软件不会写进报告，报告里只有残留文件夹，不含你的个人文件。','Don’t recognise these folder names? Save the leftover list to a file and let any AI explain each one — what you have installed is NOT in the report; it lists only leftover folders, never your personal files.')}</span></div>`;
  h += `<div class="uf-folder"><div class="uf-fhead"><span class="uf-label">${L('疑似残留','Suspected leftovers')}</span><span class="uf-root">${L('没认出在装软件还占着地方的文件夹','Folders taking space with no installed owner found')}</span><span class="uf-total">${esc(r.orphanTotalText)}</span></div>`;
  h += r.orphans.length ? r.orphans.map((it) => `
    <label class="uf-row"><input type="checkbox" data-respath="${esc(it.path)}" ${unlocked ? '' : 'disabled'} ${S.resChecked.has(it.path) ? 'checked' : ''}>
      <span class="uf-name" title="${esc(it.path)}"><span class="d-ic" data-dpath="${esc(it.path)}">${icon('foldery')}</span><span class="uf-nm">${esc(it.name)}</span><span class="uf-sub"> · ${esc(it.rootLabel)}</span></span>
      <span class="uf-size">${esc(it.sizeText)}</span><span class="uf-time">${it.fileCount}${L(' 个文件',' file(s)')}</span></label>`).join('')
    : '<div class="uf-row"><span class="uf-name">' + L('（没有——每个文件夹都认出了主人）','(None — every folder found its owner)') + '</span></div>';
  h += '</div>';
  if (r.ownedBig && r.ownedBig.length) {
    h += `<div class="uf-folder"><div class="uf-fhead"><span class="uf-label">${L('有主的大户','Big folders with an owner')}</span><span class="uf-root">${L('在装软件的数据，只报告、不动','Data of installed apps — report only, never touched')}</span><span class="uf-total">${esc(r.ownedTotalText)}</span></div>`;
    h += r.ownedBig.map((it) => `
      <div class="uf-row"><span class="uf-name" title="${esc(it.path)}"><span class="d-ic" data-dpath="${esc(it.path)}">${icon('foldery')}</span><span class="uf-nm">${esc(it.name)}</span><span class="uf-sub"> · ${esc(it.rootLabel)}${it.matchedApp ? ' · ' + esc(it.matchedApp) : ''}</span></span>
        <span class="uf-size">${esc(it.sizeText)}</span></div>`).join('');
    h += '</div>';
  }
  if (r.clinics && r.clinics.length) {
    h += `<div class="uf-folder"><div class="uf-fhead"><span class="uf-label">${L('重装失败会诊','Failed-reinstall clinic')}</span><span class="uf-root">${L('专业软件的残留：文件夹侧归极清，安装器/注册侧走官方出路','Leftovers of pro software: JiQing handles the folders; installers/registry go the official route')}</span></div>`;
    h += r.clinics.map((c) => `
      <div class="uf-row" style="display:block">
        <div><span class="uf-nm">${esc(c.family)}</span><span class="uf-sub">${L(' · 残留 ',' · leftover ')}${esc(c.totalText)}</span></div>
        <div class="ai-note" style="margin-top:4px">${c.folders.map((f) => esc(f.name) + '（' + esc(f.sizeText) + '）').join('、')}</div>
        <div class="ai-note" style="margin-top:2px">${L('官方出路：','Official route: ')}${esc(c.officialRoute)}</div>
      </div>`).join('');
    h += `<div class="ai-note">${esc(r.clinicBoundary || '')}</div></div>`;
  }
  h += `<div class="ai-note">${L('这次共认亲：有主 ','Matched this time: ')}${r.ownedCount}${L(' 个文件夹、系统与公共组件 ',' folder(s) with owners, ')}${r.systemCount}${L(' 个（不显示、不会动）。在装清单只在这台电脑本地匹配，没有发给任何人。',' system/shared component(s) (not shown, never touched). The installed-app list is matched only on this PC and sent to nobody.')}</div>`;
  if (r.orphans.length) {
    if (!unlocked) {
      h += cfg
        ? `<div class="ai-note">${L('先让 AI 把这些疑似残留讲一遍——听完讲解，在这次打开软件期间你才能勾选；不想用 AI，也可以手动解锁，自己确认风险。','Let the AI explain these suspected leftovers first — after the explanation you can tick items for this run; or unlock manually and accept the risk yourself.')}</div>
          <div class="ai-actions"><button class="btn primary" id="btnResExplain">${L('让 AI 先讲一遍','Let the AI explain first')}</button><button class="btn" id="btnResManualUnlock">${L('手动解锁（不用 AI）','Unlock manually (no AI)')}</button><span class="ai-note" id="resExplainState"></span></div>
          ${S.resText ? `<div class="ai-text">${esc(S.resText)}</div>` : ''}`
        : `<div class="ai-note">${L('没配 AI 也能动这些残留：点「手动解锁」、确认一次风险就能勾选。想先听人讲一遍，就去「设置 → AI 分析」配好 AI，回来用「让 AI 先讲一遍」。','You can work on these leftovers without AI: click Unlock manually and confirm the risk once to tick items. Want an explanation first? Set up AI in Settings → AI analysis, then use Let the AI explain first.')}</div>
          <div class="ai-actions"><button class="btn primary" id="btnResManualUnlock">${L('手动解锁（不用 AI）','Unlock manually (no AI)')}</button></div>`;
    } else {
      const viaNote = r.unlockVia === 'manual'
        ? L('已手动解锁（关掉软件或重新扫描就失效，下次要重新解锁）','Unlocked manually (closing the app or rescanning locks it again)')
        : L('已解锁（关掉软件就失效，下次要重新听讲解）','Unlocked (closing the app locks it again — explanation needed next time)');
      h += `${S.resText ? `<div class="ai-text">${esc(S.resText)}</div>` : ''}
        <div class="ai-note">${viaNote}${L('：勾选后送去清理，之后回首页在列表里勾选「手动选择（来自残留识别）」按普通流程清理——文件先进隔离区，可还原。',': tick items and send them to cleanup, then on Home tick “Manual selection (from leftover finder)” and clean as usual — files go to quarantine first and can be restored.')}</div>
        <div class="ai-actions"><button class="btn primary" id="btnResSend">${L('把勾选的送去清理','Send ticked items to cleanup')}</button><button class="btn" id="btnResSendCancel" style="display:none">${L('取消收集','Cancel collecting')}</button><span class="ai-note" id="resSendState"></span></div>`;
    }
  }
  body.innerHTML = h;
  hydrateDirIcons(body);
  $$('input[data-respath]', body).forEach((cb) => cb.onchange = () => {
    if (cb.checked) S.resChecked.add(cb.dataset.respath); else S.resChecked.delete(cb.dataset.respath);
  });
  const ex = $('#btnResExplain', body); if (ex) ex.onclick = doResidueExplain;
  const sd = $('#btnResSend', body); if (sd) sd.onclick = doResidueSend;
  const sc = $('#btnResSendCancel', body); if (sc) sc.onclick = () => { B.call('residue.sendCancel').catch(() => {}); };
  const eb = $('#btnResExport', body); if (eb) eb.onclick = doResidueExport;
  const mu = $('#btnResManualUnlock', body); if (mu) mu.onclick = doResidueManualUnlock;
}
B.on('residue.sendProgress', (d) => { const s = $('#resSendState'); if (s && S.resSending) s.textContent = d.text || ''; });
async function doResidueExplain() {
  const st = $('#resExplainState');
  if (st) st.textContent = L('正在问 AI…（只发疑似残留的名称和大小，在装清单不外传）','Asking the AI… (only leftover names and sizes are sent — your installed-app list never leaves this PC)');
  try {
    const ex = await B.call('residue.explain');
    if (!ex.ok) { toast(ex.error); if (st) st.textContent = ''; return; }
    S.resText = ex.text;
    if (S.res) S.res.unlocked = ex.unlocked;
    paintResidue();
  } catch (e) { toast(e.message); if (st) st.textContent = ''; }
}
// 手动解锁（v0.3.4.4，用户裁决）：不用 AI——先弹一次平话确认把风险说清
// （认错可能、丢设置/存档、先进隔离区可还原），确认了才调宿主解锁；解锁后
// 的勾选与送清流程与 AI 讲解解锁完全一致。
async function doResidueManualUnlock() {
  const days = (S.home && S.home.retentionDays) || 7;
  const ok = await showModal({
    title: L('手动解锁','Unlock manually'), iconName: 'warn', okText: L('确认解锁','Unlock'), cancelText: L('再想想','Not now'),
    body: `${L('这些文件夹是极清认不出主人的：可能是卸载残留，也可能是在装软件的数据——极清认错了也有可能。\n\n解锁后你就能勾选它们、送去清理。删错了，可能让某个软件丢设置、丢存档。\n\n清理时文件会先进隔离区，保留 ','These are folders JiQing cannot find an owner for: they may be uninstall leftovers, or data of an installed app — JiQing can be wrong.\n\nAfter unlocking you can tick them and send them to cleanup. Deleting the wrong one may cost an app its settings or saves.\n\nCleaned files go to quarantine first, kept for ')}${days}${L(' 天，期间随时能还原。确认要手动解锁吗？',' days and restorable at any time. Unlock manually?')}`
  });
  if (!ok) return;
  try {
    const res = await B.call('residue.manualUnlock');
    S.res = res;
    paintResidue();
    toast(L('已解锁，勾选后就能送去清理。','Unlocked — tick items to send them to cleanup.'));
  } catch (e) { toast(e.message); }
}
// 残留清单导出给 AI（v0.3.4.4，与分析页导出口径一致）：同一脱敏开关（跟
// 设置里 AI 的脱敏走，默认开）、导出前说清内容与隐私边界、导出后弹三步用法。
async function doResidueExport() {
  const redact = !(S.ai && S.ai.redact === false);
  const ok = await showModal({
    title: L('导出残留识别报告','Export residue report'), iconName: 'export', okText: L('选保存位置','Choose save location'),
    body: `${L('将把这次的残留清单生成一份报告：疑似残留逐个列出（名称、在哪个数据区、大小、文件数），有主和系统组件只写总数。\n\n你装了哪些软件不会写进报告——在装清单只在这台电脑本地认亲用。发给 AI 之前，请自己先检查一遍内容。\n\n用户名脱敏：','Will generate a report from this leftover list: suspected leftovers listed one by one (name, data area, size, file count); owned and system components appear as totals only.\n\nWhat you have installed is NOT in the report — the installed list is only used for local matching on this PC. Check the contents yourself before sending it to an AI.\n\nUsername redaction: ')}${redact ? L('开着——路径里的用户名会换成 <用户>','On — your username in paths is replaced with <user>') : L('已关——路径里会带你的真实用户名','Off — paths will contain your real username')}。`
  });
  if (!ok) return;
  try {
    const exp = await B.call('residue.export', { redact });
    if (exp.saved) await showModal({
      title: L('报告已导出，拿去问 AI','Report exported — ask an AI'), iconName: 'export', okText: L('知道了','Got it'), cancelText: L('关闭','Close'),
      body: `${L('报告已存到：\n','Report saved to:\n')}${exp.path}${L('\n\n怎么用（文件开头已经写好了问法，直接发就行）：\n1. 打开你常用的 AI，比如 ChatGPT、DeepSeek、豆包；\n2. 把这个文件发给它（发不了文件，就打开文件、全选复制、粘贴过去）；\n3. 它会逐个告诉你：这些文件夹是什么、原来是哪个软件的、删了有什么代价。','\n\nHow to use it (the question is written at the top of the file — just send it):\n1. Open your usual AI, e.g. ChatGPT, DeepSeek or Doubao;\n2. Send it this file (if you cannot send files, open it, select all, copy and paste);\n3. It will explain each folder: what it is, which app it belonged to, and what deleting it costs.')}`
    });
  } catch (e) { toast(e.message); }
}
async function doResidueSend() {
  if (S.resSending) return; // 收集进行中不许重入：两趟全树收集叠加是假死放大器
  const paths = [...S.resChecked];
  if (!paths.length) { toast(L('先勾选要清理的残留。','Tick the leftovers to clean first.')); return; }
  const ok = await showModal({
    title: L('送去清理','Send to cleanup'), iconName: 'warn', okText: L('送去清理','Send to cleanup'),
    body: `${L('将把勾选的 ','Will send the ticked ')}${paths.length}${L(' 个疑似残留送到首页的清理列表里（这一步还不会删任何东西）。\n\n送完会自动跳到首页，之后勾选「手动选择（来自残留识别）」并点清理，照常确认、先进隔离区。继续吗？',' suspected leftover(s) to the Home cleanup list (nothing is deleted at this step).\n\nYou will be taken to Home afterwards; then tick “Manual selection (from leftover finder)” and clean as usual — confirm, quarantine first. Continue?')}`
  });
  if (!ok) return;
  // 收集走后台线程（v0.3.7.1 假死修复）：大文件夹要逐个量文件，可能等一会儿，
  // 期间界面照常能动，进度显示在按钮旁，可随时取消。
  S.resSending = true;
  const btn = $('#btnResSend'); if (btn) { btn.disabled = true; btn.textContent = L('正在收集文件…','Collecting files…'); }
  const cc = $('#btnResSendCancel'); if (cc) cc.style.display = '';
  const st = $('#resSendState'); if (st) st.textContent = L('正在逐个收集勾选文件夹的文件…','Collecting files from the ticked folders…');
  try {
    const sd = await B.call('residue.sendToClean', { paths });
    const last = await B.call('scan.getLast');
    if (last.hasScan) setCards(last.cards);
    S.resChecked.clear();
    toast(`${L('已送到首页清理列表（共 ','Sent to the Home cleanup list (')}${sd.count}${L(' 个文件），勾选后点清理。',' file(s) in total) — tick it and click Clean.')}`);
    switchView('home');
  } catch (e) { toast(e.message); }
  finally {
    S.resSending = false;
    const b2 = $('#btnResSend'); if (b2) { b2.disabled = false; b2.textContent = L('把勾选的送去清理','Send ticked items to cleanup'); }
    const c2 = $('#btnResSendCancel'); if (c2) c2.style.display = 'none';
    const s2 = $('#resSendState'); if (s2) s2.textContent = '';
  }
}

async function doUfSend() {
  if (S.ufSending) return; // 同残留侧：收集进行中不许重入
  const paths = [...S.ufChecked];
  if (!paths.length) { toast(L('先勾选要清理的文件。','Tick the files to clean first.')); return; }
  const ok = await showModal({
    title: L('送去清理','Send to cleanup'), iconName: 'warn', okText: L('送去清理','Send to cleanup'),
    body: `${L('将把勾选的 ','Will send the ticked ')}${paths.length}${L(' 项送到上面的清理列表里（这一步还不会删任何东西）。\n\n之后勾选「手动选择（来自用户文件）」并点清理，照常确认、先进隔离区。继续吗？',' item(s) to the cleanup list above (nothing is deleted at this step).\n\nThen tick “Manual selection (from user files)” and clean as usual — confirm, quarantine first. Continue?')}`
  });
  if (!ok) return;
  S.ufSending = true;
  try {
    const sd = await B.call('userfiles.sendToClean', { paths });
    toast(`${L('已送去清理（共 ','Sent to cleanup (')}${sd.count}${L(' 个文件），在上面的列表里勾选后清理。',' file(s) in total) — tick it in the list above to clean.')}`);
    const last = await B.call('scan.getLast');
    if (last.hasScan) setCards(last.cards);
    S.ufChecked.clear();
    refreshCardsAndBar();
    window.scrollTo({ top: 0, behavior: 'smooth' });
  } catch (e) { toast(e.message); }
  finally { S.ufSending = false; }
}

function cardsHtml() {
  if (!S.cards.length)
    return `<div class="empty"><div class="big">${L('还没有扫描结果','No scan results yet')}</div>${L('点「开始扫描」后，这里会按类别列出能清的东西，每项都写清大小和代价。','After you click Start scan, cleanable items are listed here by category, each with its size and cost.')}</div>`;
  const visible = S.cards.filter((c) => c.visible);
  const normal = visible.filter((c) => !c.foldClean);
  const clean = visible.filter((c) => c.foldClean);
  let html = '<div class="cards">' + normal.map(cardHtml).join('') + '</div>';
  if (clean.length) {
    html += `<div class="fold-head" id="foldHead">${icon('chev')}<span>${L('已干净 · ','All clean · ')}${clean.length}${L(' 项（点开看看）',' item(s) — click to look')}</span></div>
      <div class="cards" id="foldCards" style="display:none">${clean.map(cardHtml).join('')}</div>`;
  }
  return html;
}
// 专项易混行专属色（v0.3.10.1）：QQ/微信专项四类长得像的行按规则 ID 赋色，
// 行模板据此挂 data-acc，CSS 给标题着色＋行首同色竖条（见 app.css .crow[data-acc]）。
// 映射只认规则 ID、绝不按标题文本匹配（改名/双语切换都不失效）。
// 语义：alert 玫红＝聊天图片/视频（个人内容、最不能误点，给最醒目的色）；
// slate 蓝灰＝缓存；teal 青绿＝群文件；violet 紫＝接收文件。
// 微信无独立群规则，其余三行与 QQ 同语义同色，跨专项也分得清。
const RULE_ACCENT = {
  'qq.cache': 'slate', 'qq.media': 'alert', 'qq.group': 'teal', 'qq.files': 'violet',
  'wechat.cache': 'slate', 'wechat.media': 'alert', 'wechat.files': 'violet'
};
function cardHtml(c) {
  const checkable = c.rows.some((r) => r.canCheck);
  const allChecked = checkable && c.rows.filter((r) => r.canCheck).every((r) => S.checked.has(r.ruleId));
  const rowsHtml = c.rows.filter((r) => r.hasContent).map((r) => `
    <div class="crow wrap${r.skipped ? ' skipped' : ''}"${RULE_ACCENT[r.ruleId] ? ` data-acc="${RULE_ACCENT[r.ruleId]}"` : ''}>
      <span class="r-name">${esc(r.name)}</span>${r.skipped ? `<span class="badge skip">${esc(r.skipText || L('已跳过','Skipped'))}</span>` : badge(r.tier)}
      <span class="r-size">${r.skipped ? '' : (r.shader ? esc(fmtBytes(shaderEff(r).bytes)) + ' · ' + shaderEff(r).count + ' ' + L('个文件','file(s)') : esc(r.sizeText))}</span>
      <button class="link-btn" data-detail="${esc(r.ruleId)}">${icon('detail')}${L('明细','Details')}</button>
      ${r.note ? `<span class="r-note">${esc(r.note)}</span>` : ''}
      ${(r.warnings || []).map((w) => `<span class="r-note">${L('注意：','Note: ')}${esc(w)}</span>`).join('')}
      ${r.shader ? shaderCtlHtml(r) : ''}
    </div>`).join('');
  return `<div class="card${allChecked ? ' checked' : ''}${checkable ? '' : ' notcheck'}" data-card="${c.id}">
    <div class="card-top">
      <span class="c-ic"${c.appKey ? ` data-appkey="${esc(c.appKey)}"` : ''}>${icon(c.icon)}</span>
      <span class="card-title" title="${esc(c.title)}">${esc(c.title)}</span>
      ${badge(c.worstTier)}
      ${checkable ? `<span class="card-check">${icon('check')}</span>` : ''}
    </div>
    ${c.skipText
      ? `<div class="card-size skip">${esc(c.skipText)}</div>`
      : `<div class="card-size${c.totalSize === 0 ? ' clean' : ''}">${esc(c.sizeText)}</div>`}
    <div class="card-rows">${rowsHtml}</div>
    <div class="card-foot"><span class="card-desc" title="${esc(c.desc)}">${esc(c.desc)}</span></div>
  </div>`;
}
// 应用品牌图标（v0.2.2）：卡片渲染后懒取——向宿主 app.icons 批量要本机已装程序的
// 真图标（微信/QQ/网易云等），取到换 <img>；没装/取不到用品牌色字母块兜底；
// 再不行保留卡上原有的对位语义图标。全程在首屏渲染之后异步进行，失败静默。
const BRAND_TILES = {
  wechat: ['#07C160', '微'], qq: ['#12B7F5', 'Q'], cloudmusic: ['#E60012', '云'], qqmusic: ['#31C27C', 'Q'],
  telegram: ['#229ED9', 'T'], whatsapp: ['#25D366', 'W'], dingtalk: ['#3296FA', '钉'], feishu: ['#3370FF', '飞'],
  wxwork: ['#2F7DE1', '企'], line: ['#06C755', 'L'], chrome: ['#4285F4', 'C'], edge: ['#0C88CE', 'e'],
  firefox: ['#FF7139', 'F'], brave: ['#FB542B', 'B'], vivaldi: ['#EF3939', 'V'], chromium: ['#5B8DEF', 'C'],
  jianying: ['#161823', '剪'], capcut: ['#161823', 'C'], vscode: ['#007ACC', 'V']
};
// 图标缓存上限（F23，v0.3.8.1）：三张 Map 旧口径只增不减，长会话浏览大量
// exe 后内存缓慢膨胀。Map 按插入序迭代，超限删最旧的即可（近似 LRU）。
function trimIconCache(map, cap) {
  while (map.size > cap) map.delete(map.keys().next().value);
}
const appIconCache = new Map();
async function hydrateAppIcons(root) {
  const els = $$('.c-ic[data-appkey]', root || document).filter((el) => !el.dataset.done);
  if (!els.length) return;
  const keys = [...new Set(els.map((el) => el.dataset.appkey))];
  const missing = keys.filter((k) => !appIconCache.has(k));
  if (missing.length) {
    try {
      const r = await B.call('app.icons', { keys: missing });
      (r.items || []).forEach((it) => appIconCache.set(it.key, it.data || null));
    } catch (_) { /* 取图标失败静默走兜底 */ }
    missing.forEach((k) => { if (!appIconCache.has(k)) appIconCache.set(k, null); });
    trimIconCache(appIconCache, 256);
  }
  els.forEach((el) => {
    el.dataset.done = '1';
    const data = appIconCache.get(el.dataset.appkey);
    if (data) { el.innerHTML = `<img class="app-ic" src="${data}" alt="">`; el.classList.add('has-app'); return; }
    const b = BRAND_TILES[el.dataset.appkey];
    if (b) el.innerHTML = `<span class="brand-tile" style="background:${b[0]}">${b[1]}</span>`;
  });
}
// 文件真图标（v0.2.6，对标 WizTree）：文件行先用通用符号占位，渲染后向宿主
// file.icons 懒批量取 Windows 真图标（dll/cab/zip 各归各的，exe 用自身图标），
// 取到换 <img>；取不到保留符号。键：自身图标类（exe/ico/lnk）按路径、其余按扩展名。
// 全程渲染后异步进行、分块请求、进程内缓存，失败静默，不拖树的展开与滚动。
const fileIconCache = new Map();
async function hydrateFileIcons(root) {
  const els = $$('.f-ic[data-fext]', root || document).filter((el) => !el.dataset.done);
  if (!els.length) return;
  const want = new Map();
  els.forEach((el) => {
    const ext = el.dataset.fext || '';
    const path = el.dataset.fpath || '';
    const key = (ext === '.exe' || ext === '.ico' || ext === '.lnk') && path ? 'p:' + path : 'e:' + ext;
    el.dataset.fkey = key;
    if (!fileIconCache.has(key) && !want.has(key)) want.set(key, { key, ext, path });
  });
  const pending = [...want.values()];
  for (let i = 0; i < pending.length; i += 60) {
    const chunk = pending.slice(i, i + 60);
    try {
      const res = await B.call('file.icons', { items: chunk });
      (res.items || []).forEach((ic) => fileIconCache.set(ic.key, ic.data || null));
    } catch (_) { /* 取图标失败静默走兜底 */ }
    chunk.forEach((c) => { if (!fileIconCache.has(c.key)) fileIconCache.set(c.key, null); });
  }
  trimIconCache(fileIconCache, 1024);
  els.forEach((el) => {
    el.dataset.done = '1';
    const data = fileIconCache.get(el.dataset.fkey);
    if (data) el.innerHTML = `<img class="f-img" src="${data}" alt="">`;
  });
}
// 文件夹代表图标（v0.2.6）：文件夹行角标槽——直属有 exe 的目录，向宿主
// folder.icons 懒取直属最大 exe 的真图标作角标（文件夹打底＋程序角标），
// 一眼认出这是哪个程序的目录；取不到角标不显示，文件夹图标照旧。
const folderIconCache = new Map();
async function hydrateFolderIcons(root) {
  const els = $$('.badge-ic[data-fexe]', root || document).filter((el) => !el.dataset.done);
  if (!els.length) return;
  const want = new Map();
  els.forEach((el) => {
    const exePath = el.dataset.fexe;
    const key = 'd:' + exePath.toLowerCase();
    el.dataset.fkey = key;
    if (!folderIconCache.has(key) && !want.has(key)) want.set(key, { key, exePath });
  });
  const pending = [...want.values()];
  for (let i = 0; i < pending.length; i += 60) {
    const chunk = pending.slice(i, i + 60);
    try {
      const res = await B.call('folder.icons', { items: chunk });
      (res.items || []).forEach((ic) => folderIconCache.set(ic.key, ic.data || null));
    } catch (_) { /* 静默走兜底 */ }
    chunk.forEach((c) => { if (!folderIconCache.has(c.key)) folderIconCache.set(c.key, null); });
  }
  trimIconCache(folderIconCache, 1024);
  els.forEach((el) => {
    el.dataset.done = '1';
    const data = folderIconCache.get(el.dataset.fkey);
    if (data) el.innerHTML = `<img class="f-img" src="${data}" alt="">`;
  });
}
// 文件夹系统图标（v0.3.8.5，用户拍板）：目录行本体换资源管理器同款系统
// 图标——普通目录是黄色文件夹、特殊目录是专属图标；宿主 dir.icons 按真实
// 路径提取，与 file/folder 图标共用缓存与上限纪律。只替换 .d-ic 里的线条
// svg 本体，右下角的程序角标（badge-ic）不动；取不到就保留线条图标。
const dirIconCache = new Map();
async function hydrateDirIcons(root) {
  const els = $$('.d-ic[data-dpath]', root || document).filter((el) => !el.dataset.done);
  if (!els.length) return;
  const want = new Map();
  els.forEach((el) => {
    const p = el.dataset.dpath;
    const key = 'dir:' + p.toLowerCase();
    el.dataset.fkey = key;
    if (!dirIconCache.has(key) && !want.has(key)) want.set(key, { key, path: p });
  });
  const pending = [...want.values()];
  for (let i = 0; i < pending.length; i += 60) {
    const chunk = pending.slice(i, i + 60);
    try {
      const res = await B.call('dir.icons', { items: chunk });
      (res.items || []).forEach((ic) => dirIconCache.set(ic.key, ic.data || null));
    } catch (_) { /* 静默走兜底 */ }
    chunk.forEach((c) => { if (!dirIconCache.has(c.key)) dirIconCache.set(c.key, null); });
  }
  trimIconCache(dirIconCache, 1024);
  els.forEach((el) => {
    el.dataset.done = '1';
    const data = dirIconCache.get(el.dataset.fkey);
    if (!data) return;
    el.innerHTML = `<img class="f-img" src="${data}" alt="">`;
    const img = el.querySelector('img');
    if (img) img.onerror = () => { el.innerHTML = icon('foldery'); };
  });
}
function bindCards(view) {
  $$('.card', view).forEach((cardEl) => {
    cardEl.addEventListener('click', (e) => {
      if (e.target.closest('[data-detail]')) return;
      const c = S.cards.find((x) => x.id === +cardEl.dataset.card);
      if (!c) return;
      const checkable = c.rows.filter((r) => r.canCheck);
      if (!checkable.length) return;
      const all = checkable.every((r) => S.checked.has(r.ruleId));
      checkable.forEach((r) => all ? S.checked.delete(r.ruleId) : S.checked.add(r.ruleId));
      refreshCardsAndBar();
    });
  });
  $$('[data-detail]', view).forEach((b) => b.onclick = (e) => { e.stopPropagation(); showDetail(b.dataset.detail); });
  const fh = $('#foldHead', view);
  if (fh) fh.onclick = () => {
    const fc = $('#foldCards', view);
    const open = fc.style.display !== 'none';
    fc.style.display = open ? 'none' : '';
    fh.classList.toggle('open', !open);
  };
}
function refreshCardsAndBar() {
  const wrap = $('#cardsWrap');
  if (wrap) { wrap.innerHTML = cardsHtml(); bindCards(wrap); bindShaderCtls(wrap); hydrateAppIcons(wrap); }
  const bar = $('#selbar');
  if (bar) { bar.outerHTML = selbarHtml(); bindSelbar($('#view')); }
}
function selbarHtml() {
  const sel = selectedRows();
  const total = sel.reduce((a, r) => a + shaderEff(r).bytes, 0);
  return `<div class="selbar" id="selbar">
    <span class="s-info">${L('已选 ','Selected ')}<b>${sel.length}</b>${L(' 项 · 合计 ',' item(s) · total ')}<b>${fmtBytes(total)}</b></span>
    <button class="btn small" id="btnSelAll">${L('全选可清','Select all cleanable')}</button>
    <button class="btn small" id="btnSelNone">${L('清空选择','Clear selection')}</button>
    <button class="btn primary" id="btnClean" ${S.cleaning ? 'disabled' : ''}>${icon('trash')}${S.home && S.home.dryRun ? L('演习清理选中项','Dry-run the selected') : L('清理选中项','Clean the selected')}</button>
    ${S.cleaning ? '<button class="btn small" id="btnCleanCancel">' + L('取消清理','Cancel cleanup') + '</button>' : ''}
    <span class="progress-line" id="cleanProg"></span>
  </div>`;
}
function bindSelbar(view) {
  const all = $('#btnSelAll', view); if (all) all.onclick = () => { allRows().forEach((x) => { if (x.row.canCheck) S.checked.add(x.row.ruleId); }); refreshCardsAndBar(); };
  const none = $('#btnSelNone', view); if (none) none.onclick = () => { S.checked.clear(); refreshCardsAndBar(); };
  const clean = $('#btnClean', view); if (clean) clean.onclick = doClean;
  const cc = $('#btnCleanCancel', view); if (cc) cc.onclick = () => B.call('clean.cancel');
}

async function doScan() {
  if (S.scanning) return;
  S.scanning = true;
  const btn = $('#btnScan'); if (btn) { btn.disabled = true; btn.innerHTML = icon('scan') + L('扫描中…','Scanning…'); }
  const prog = $('#scanProg');
  try {
    const r = await B.call('scan.start');
    setCards(r.cards);
    S.home = await B.call('app.getHome');
    toast(L('扫描完成。','Scan complete.'));
  } catch (e) {
    if (e.message !== L('已取消。','Cancelled.')) toast(L('扫描出错：','Scan error: ') + e.message);
  } finally {
    S.scanning = false;
    if (S.view === 'home') renderHome();
  }
}
B.on('scan.progress', (d) => { const p = $('#scanProg'); if (p) p.textContent = d.text || ''; });
B.on('clean.progress', (d) => { const p = $('#cleanProg'); if (p) p.textContent = d.text || ''; });

// 明细对话框：成员说明 + 文件清单（前 200）+ 定位/复制 + 勾选本卡
async function showDetail(ruleId) {
  const v0 = S.view;
  let row;
  try { row = await B.call('card.detail', { ruleId }); } catch (e) { toast(e.message); return; }
  if (S.view !== v0) return;   // 等明细期间已切走：不把详情框弹到别的页面上
  const root = $('#modalRoot');
  const files = row.files || [];
  const lines = row.reportLines || [];
  const listHtml = files.length
    ? files.map((f, i) => `<div class="df" data-i="${i}"><span class="f-ic" data-fext="${esc(f.ext)}" data-fpath="${esc(f.path)}">${icon(f.icon)}</span><span class="p" title="${esc(f.path)}">${esc(f.path)}</span><span class="s">${esc(f.sizeText)}</span></div>`).join('')
    : lines.map((l, i) => `<div class="df" data-i="${i}"><span class="p" title="${esc(l)}">${esc(l)}</span></div>`).join('');
  root.innerHTML = `
    <div class="modal-mask"><div class="modal wide">
      <div class="modal-h">${esc(row.name)} ${badge(row.tier)}</div>
      <div class="modal-b plain">
        <div>${esc(row.desc)}</div>
        ${row.cost ? `<div style="margin-top:6px;color:var(--warn)">${L('代价：','Cost: ')}${esc(row.cost)}</div>` : ''}
        ${row.note ? `<div style="margin-top:6px;color:var(--muted)">${esc(row.note)}</div>` : ''}
        ${(row.warnings || []).map((w) => `<div style="margin-top:4px;color:var(--warn)">${L('注意：','Note: ')}${esc(w)}</div>`).join('')}
        <div style="margin-top:8px;color:var(--muted)">${files.length ? `${L('文件清单（前 ','File list (first ')}${files.length}${L(' 个，共 ',' of ')}${row.fileCount}${L(' 个）：',' total):')}` : lines.length ? `${L('报告清单（前 ','Report list (first ')}${lines.length}${L(' 条）：',' entries):')}` : L('没有文件清单。','No file list.')}</div>
        ${listHtml ? `<div class="detail-files">${listHtml}</div>` : ''}
        <div id="aiAnswer"></div>
      </div>
      <div class="modal-f">
        <button class="btn" data-act="ai">${icon('chat')}${L('问 AI 这是什么','Ask the AI what this is')}</button>
        <button class="btn" data-act="search">${icon('search')}${L('联网搜索','Search online')}</button>
        <button class="btn" data-act="export">${icon('export')}${L('导出给 AI 分析','Export for AI analysis')}</button>
        <button class="btn" data-act="openDir">${L('打开文件路径','Open file location')}</button>
        <button class="btn" data-act="locate" disabled>${L('定位选中文件','Reveal selected file')}</button>
        <button class="btn" data-act="copy" disabled>${L('复制路径','Copy path')}</button>
        ${row.canCheck ? '<button class="btn" data-act="check">' + L('勾选本项','Tick this item') + '</button>' : ''}
        <button class="btn primary" data-act="close">${L('关闭','Close')}</button>
      </div>
    </div></div>`;
  // 定位/复制与选中行联动（v0.2.0.4）：未选中行时按钮禁用——旧行为是可点但只弹
  // 「先点选一行。」toast，反复点叠满屏；现在状态在按钮上直接可见，点不动。
  // 「打开文件路径」不依赖选中行：打开这一项的目标目录（无清单/被跳过时也能用）。
  let selPath = null;
  const locateBtn = $('[data-act="locate"]', root);
  const copyBtn = $('[data-act="copy"]', root);
  $$('.df', root).forEach((d) => {
    d.onclick = () => {
      $$('.df', root).forEach((x) => x.classList.remove('sel'));
      d.classList.add('sel');
      selPath = files.length ? files[+d.dataset.i].path : lines[+d.dataset.i];
      locateBtn.disabled = false;
      copyBtn.disabled = false;
    };
    // 文件行右键（v0.2.3）：不认识的文件可以直接联网搜它是什么——只搜文件名，
    // 不带完整路径。只挂文件清单行；报告行（一行里混着路径与说明）不挂。
    if (files.length) d.addEventListener('contextmenu', (e) => {
      e.preventDefault();
      d.onclick();
      const p = files[+d.dataset.i].path;
      const name = p.slice(Math.max(p.lastIndexOf('\\'), p.lastIndexOf('/')) + 1);
      showMenu(e.clientX, e.clientY, [
        { label: L('定位选中文件','Reveal selected file'), icon: 'detail', action: () => locateBtn.onclick() },
        { label: L('复制路径','Copy path'), icon: 'copy', action: () => copyBtn.onclick() },
        { sep: true },
        { label: L('百度搜索这个文件（联网）','Search this file on Baidu (online)'), icon: 'search', action: async () => { try { await B.call('web.search', { engine: 'baidu', name }); } catch (err) { toast(err.message); } } },
        { label: L('必应搜索这个文件（联网）','Search this file on Bing (online)'), icon: 'search', action: async () => { try { await B.call('web.search', { engine: 'bing', name }); } catch (err) { toast(err.message); } } },
        { label: L('谷歌搜索这个文件（联网）','Search this file on Google (online)'), icon: 'search', action: async () => { try { await B.call('web.search', { engine: 'google', name }); } catch (err) { toast(err.message); } } }
      ]);
    });
  });
  hydrateFileIcons(root);
  // 问 AI（v0.3.0 落点 B）：回答就地展示在明细里，规则结论条在 AI 原文之前
  const aiBtn = $('[data-act="ai"]', root);
  if (aiBtn) aiBtn.onclick = async () => {
    const box = $('#aiAnswer', root);
    aiBtn.disabled = true;
    if (box) box.innerHTML = '<div class="ai-note">' + L('正在问 AI…','Asking the AI…') + '</div>';
    try {
      const ai = await B.call('ai.ask', { kind: 'rule', ruleId });
      if (box) box.innerHTML = aiAnswerHtml(ai);
    } catch (e) {
      if (box) box.innerHTML = `<div class="ai-err">${esc(e.message)}</div>`;
    } finally { aiBtn.disabled = false; }
  };
  // 联网搜索（v0.3.4.1，与分析树右键搜索拉齐）：选中了文件行就搜那个文件名，
  // 没选中就搜本项的规则名——只把名字发给宿主，完整路径与用户名绝不出去。
  const searchBtn = $('[data-act="search"]', root);
  if (searchBtn) searchBtn.onclick = (e) => {
    const name = (files.length && selPath)
      ? selPath.slice(Math.max(selPath.lastIndexOf('\\'), selPath.lastIndexOf('/')) + 1)
      : row.name;
    const go = async (engine) => {
      try { await B.call('web.search', { engine, name }); toast(L('已在浏览器打开搜索。','Search opened in your browser.')); }
      catch (err) { toast(err.message); }
    };
    showMenu(e.clientX, e.clientY, [
      { label: L('百度搜索（联网）','Search on Baidu (online)'), icon: 'search', action: () => go('baidu') },
      { label: L('必应搜索（联网）','Search on Bing (online)'), icon: 'search', action: () => go('bing') },
      { label: L('谷歌搜索（联网）','Search on Google (online)'), icon: 'search', action: () => go('google') }
    ]);
  };
  // 单项导出给 AI（v0.3.4.1，与分析页单项导出口径一致）：同一模板头、同一
  // 脱敏（跟设置里 AI 的脱敏开关走，默认开）、导出后同样弹三步用法说明。
  const exportBtn = $('[data-act="export"]', root);
  if (exportBtn) exportBtn.onclick = async () => {
    const redact = !(S.ai && S.ai.redact === false);
    const ok = await showModal({
      title: L('导出单项 AI 分析报告','Export item report for AI'), iconName: 'export', okText: L('选保存位置','Choose save location'),
      body: `${L('将为这一项生成一份小报告：\n','Will generate a small report for this item:\n')}${row.name}${L('\n\n报告是给 AI 看的：含这一项的说明、代价、文件构成和最大的文件。发给 AI 之前，请自己先检查一遍内容。\n\n用户名脱敏：','\n\nThe report is written for an AI: it includes this item’s description, cost, file makeup and largest files. Check the contents yourself before sending.\n\nUsername redaction: ')}${redact ? L('开着——路径里的用户名会换成 <用户>','On — your username in paths is replaced with <user>') : L('已关——路径里会带你的真实用户名','Off — paths will contain your real username')}。`
    });
    if (!ok) return;
    try {
      const exp = await B.call('card.exportItem', { ruleId, redact });
      if (exp.saved) await showModal({
        title: L('报告已导出，拿去问 AI','Report exported — ask an AI'), iconName: 'export', okText: L('知道了','Got it'), cancelText: L('关闭','Close'),
        body: `${L('报告已存到：\n','Report saved to:\n')}${exp.path}${L('\n\n怎么用（文件开头已经写好了问法，直接发就行）：\n1. 打开你常用的 AI，比如 ChatGPT、DeepSeek、豆包；\n2. 把这个文件发给它（发不了文件，就打开文件、全选复制、粘贴过去）；\n3. 它会告诉你：这一项是什么、占这么多是否正常、能不能安全清理、该怎么清。','\n\nHow to use it (the question is written at the top of the file — just send it):\n1. Open your usual AI, e.g. ChatGPT, DeepSeek or Doubao;\n2. Send it this file (if you cannot send files, open it, select all, copy and paste);\n3. It will tell you what this item is, whether its size is normal, whether it is safe to clean, and how.')}`
      });
    } catch (err) { toast(err.message); }
  };
  const close = () => { root.innerHTML = ''; };
  $('[data-act="close"]', root).onclick = close;
  $('.modal-mask', root).addEventListener('mousedown', (e) => { if (e.target.classList.contains('modal-mask')) close(); });
  $('[data-act="openDir"]', root).onclick = async () => {
    try { const od = await B.call('card.openTargetDir', { ruleId }); toast(L('已打开：','Opened: ') + od.path); }
    catch (e) { toast(e.message); }
  };
  copyBtn.onclick = async () => { if (selPath) { await B.call('clipboard.setText', { text: selPath }); toast(L('路径已复制。','Path copied.')); } };
  locateBtn.onclick = async () => { if (selPath) { await B.call('node.locateInExplorer', { path: selPath }); } };
  const chk = $('[data-act="check"]', root);
  if (chk) chk.onclick = () => { S.checked.add(ruleId); close(); refreshCardsAndBar(); };
}

// 清理确认流：与 WPF 版 HomeView.Clean_Click 逐项一致
async function doClean() {
  const sel = selectedRows();
  if (!sel.length) { await alertDlg(L('极清','JiQing'), L('还没有勾选任何可清理项。','Nothing ticked to clean yet.')); return; }
  const h = S.home;
  // ① SeparateConfirm 项永远单独确认，只问第一个（与 WPF 一致）：标题与正文
  // 按项生成——正文用该项自己的代价文案（旧系统目录的代价即「放弃回滚」），
  // 有 confirmNote 的（如异常膨胀日志的逐文件分流清单）一并列明。
  const m1 = sel.find((r) => r.separateConfirm);
  if (m1) {
    const ok = await showModal({
      title: L('单独确认：','Confirm separately: ') + m1.name, iconName: 'warn',
      body: `${L('即将清理「','About to clean “')}${m1.name}${L('」（约 ','” (about ')}${fmtBytes(shaderEff(m1).bytes)}）。\n\n${m1.cost}` + (m1.confirmNote ? `\n\n${m1.confirmNote}` : '') + `\n\n${L('确认要清理这一项吗？','Really clean this item?')}`,
      okText: L('确认清理','Confirm cleanup'), cancelText: L('取消','Cancel')
    });
    if (!ok) return;
  }
  // ② 二档再逐项确认一次（文案去掉「二档」说法，代价逐项列明）
  const tier2 = sel.filter((r) => r.tier === 2 && !r.separateConfirm);
  if (tier2.length) {
    const list = tier2.map((r) => `· ${r.name}（${fmtBytes(shaderEff(r).bytes)}）——${r.cost}`).join('\n');
    const ok = await showModal({
      title: L('请再确认一次','Please confirm once more'), iconName: 'warn',
      body: `${L('以下项目将被清理，请逐项看清代价：','The following items will be cleaned — check each cost carefully:')}\n\n${list}\n\n${L('文件先进隔离区保留 ','Files go to quarantine first, kept for ')}${h.retentionDays}${L(' 天（回收站与官方通道项除外），期间可还原。继续吗？',' days (except Recycle Bin and official-channel items) and can be restored meanwhile. Continue?')}`,
      okText: L('继续','Continue'), cancelText: L('取消','Cancel')
    });
    if (!ok) return;
  }
  // ③ 需管理员但未提权：按设置里的提权策略走（ask 每次先问 / auto 自动重启 / never 跳过）
  const needAdmin = sel.filter((r) => r.needsAdmin);
  if (needAdmin.length && !(S.init && S.init.isAdmin)) {
    const policy = (S.init && S.init.elevationPolicy) || 'ask';
    if (policy === 'auto') {
      try { await B.call('app.relaunchAdmin'); } catch (e) { toast(e.message); }
      return;
    }
    if (policy !== 'never') {
      const names = needAdmin.map((r) => r.name).join('、');
      const ok = await showModal({
        title: L('需要管理员权限','Administrator rights needed'), iconName: 'info',
        body: `${L('以下项目需要管理员权限：','These items need administrator rights: ')}${names}${L('。\n\n点「确定」以管理员身份重启程序后再清理；点「取消」则本次跳过这些项、其余照常。','.\n\nClick OK to restart the app as administrator and then clean; click Cancel to skip these items this time and clean the rest as usual.')}`,
        okText: L('确定','OK'), cancelText: L('取消','Cancel')
      });
      if (ok) {
        try { await B.call('app.relaunchAdmin'); } catch (e) { toast(e.message); }
        return;
      }
    }
    // never 或问过选了取消：这些项本次跳过、其余照常（引擎侧会计入「权限不足已跳过」）
  }
  // ④ 总确认
  const total = sel.reduce((a, r) => a + shaderEff(r).bytes, 0);
  const ok = await showModal({
    title: h.dryRun ? L('确认演习清理','Confirm dry run') : L('确认清理','Confirm cleanup'), iconName: 'info',
    body: `${L('将清理 ','Will clean ')}${sel.length}${L(' 项，约 ',' item(s), about ')}${fmtBytes(total)}${L('。\n删除先进隔离区（',' .\nFiles go to quarantine first (')}${h.quarantineRoot}${L('），保留 ','), kept for ')}${h.retentionDays}${L(' 天可还原。\n\n确认开始清理吗？',' days and restorable.\n\nStart cleaning?')}`,
    okText: L('开始','Start'), cancelText: L('取消','Cancel')
  });
  if (!ok) return;
  S.cleaning = true;
  refreshCardsAndBar(); // 重渲染选择栏：清理钮禁用＋「取消清理」钮出现（F13）
  try {
    const shaderModes = {};
    sel.filter((r) => r.shader).forEach((r) => { const st = shaderSelFor(r); shaderModes[r.ruleId] = { mode: st.mode, months: st.months || [] }; });
    const report = await B.call('clean.execute', { ruleIds: sel.map((r) => r.ruleId), shaderModes });
    S.report = report;
    S.checked.clear();
    S.home = await B.call('app.getHome');
    toast(h.dryRun ? L('演习清理完成。','Dry run complete.') : L('清理完成。','Cleanup complete.'));
  } catch (e) {
    if (e.message && e.message.startsWith(L('清理已取消','Cleanup cancelled'))) toast(e.message);
    else if (S.view === 'home') await alertDlg(L('极清','JiQing'), L('清理出错：','Cleanup error: ') + e.message);
  } finally {
    S.cleaning = false;
    if (S.view === 'home') renderHome();
  }
}

// ---------------- 隔离区 ----------------
async function renderQuarantine() {
  const ep = viewEpoch();
  const view = $('#view');
  view.innerHTML = `<div class="view-head"><h1>${L('隔离区','Quarantine')}</h1><span class="sub">${L('删错了随时还原；到期自动清掉','Restore anything deleted by mistake; expired items are removed automatically')}</span></div><div id="qWrap"><div class="empty">${L('正在读取…','Loading…')}</div></div>`;
  try {
    const data = await withTimeout(B.call('quarantine.list'), 15000, L('读取隔离区','loading the quarantine'));
    if (!epochAlive(ep)) return;   // 已切走/已重进：过期数据不许画进新页的 #qWrap
    renderQuarantineData(data);
  } catch (e) {
    if (!epochAlive(ep)) return;
    if (B.logError) B.logError('quarantine', e);
    const w = $('#qWrap');
    if (w) {
      w.innerHTML = `<div class="empty"><div class="big">${L('读取失败','Failed to load')}</div>${esc(e.message)}<div style="margin-top:14px"><button class="btn primary" id="qRetry">${L('重试','Retry')}</button></div></div>`;
      const rb = $('#qRetry', w); if (rb) rb.onclick = () => renderQuarantine();
    }
  }
}
function renderQuarantineData(data) {
  const wrap = $('#qWrap');
  if (!wrap) return;
  let html = `<div style="color:var(--muted);margin-bottom:12px">${esc(data.summary)}
    <button class="link-btn" id="qOpenDir" style="margin-left:10px">${icon('open')}${L('打开隔离区目录','Open quarantine folder')}</button></div>`;
  // 改址遗留提示（v0.3.8.6）：换过位置又没搬走的旧内容在这里常驻点名，
  // 路径写明——用户找不到文件时第一眼就知道去哪儿找、东西没丢。
  (data.leftovers || []).forEach((l) => {
    html += `<div style="color:var(--warn);margin-bottom:10px">${L('旧位置 ','Old location ')}${esc(l.path)}${L(' 里还有 ',' still holds ')}${l.count}${L(' 个隔离文件（',' quarantined file(s) (')}${esc(l.bytesText)}${L('）——之前改位置时没搬走的，都还在那里，没有丢。想还原它们，去「设置」里把隔离区位置改回那个路径。',') — left behind when the location changed; nothing is lost. To restore them, set the quarantine location back to that path in Settings.')}</div>`;
  });
  if (!data.batches.length)
    html += `<div class="empty"><div class="big">${L('隔离区是空的','The quarantine is empty')}</div>${L('清理的文件会先进这里，保留期内随时能还原。','Cleaned files come here first and can be restored any time during the retention period.')}</div>`;
  html += data.batches.map((b) => `
    <div class="batch" data-batch="${esc(b.id)}">
      <div class="batch-top">
        <span class="batch-time">${esc(b.humanTime)}</span>
        <span class="batch-src">${esc(b.source)} · ${b.count}${L(' 个文件',' file(s)')}</span>
        <span class="badge neutral">${esc(b.daysLeftText)}</span>
        <span class="batch-size">${esc(b.sizeText)}</span>
      </div>
      <div class="batch-sub"><span>${L('批次 ','Batch ')}${esc(b.id)}</span><span>${L('到期 ','Expires ')}${esc(b.expiresText)}</span></div>
      <div class="batch-actions">
        <button class="btn small" data-act="entries">${icon('detail')}${L('文件清单','File list')}</button>
        <button class="btn small" data-act="restoreAll">${icon('restore')}${L('还原整批','Restore all')}</button>
        <button class="btn small danger" data-act="purge">${icon('trash')}${L('彻底删除','Delete permanently')}</button>
      </div>
      <div class="entry-list">
        ${b.entries.map((e) => `<div class="entry"><span class="e-path" title="${esc(e.path)}">${esc(e.path)}</span><span class="chip">${esc(e.ruleName)}</span><span class="e-size">${esc(e.sizeText)}</span><button class="btn small" data-restore="${esc(e.id)}">${L('还原','Restore')}</button></div>`).join('') || '<div class="entry">' + L('没有可还原的文件。','No restorable files.') + '</div>'}
      </div>
    </div>`).join('');
  wrap.innerHTML = html;
  const od = $('#qOpenDir'); if (od) od.onclick = () => B.call('quarantine.openDir');
  $$('.batch', wrap).forEach((bel) => {
    const id = bel.dataset.batch;
    $('[data-act="entries"]', bel).onclick = () => $('.entry-list', bel).classList.toggle('open');
    // 还原整批 / 彻底删除 / 单文件还原：全部二次确认（v0.2.3 追加，与分析页
    // 危险操作同一防误删口径）——点错按钮不许直接生效。
    $('[data-act="restoreAll"]', bel).onclick = async () => {
      const b = data.batches.find((x) => x.id === id);
      const ok = await showModal({
        title: L('还原整批','Restore all'), iconName: 'warn', okText: L('还原整批','Restore all'),
        body: `${L('将把批次 ','Will restore batch ')}${id}${L(' 的 ',' ')}${b ? b.count : ''}${L(' 个文件（',' file(s) (')}${b ? b.sizeText : ''}${L('）还原到它们原来的路径。\n\n如果原位置已经有同名文件，那个文件不会被覆盖——冲突的文件会跳过并在结果里告诉你。确认还原吗？',') to their original paths.\n\nIf a file with the same name already exists there, it will not be overwritten — conflicting files are skipped and reported. Restore?')}`
      });
      if (!ok) return;
      try { const r = await B.call('quarantine.restoreAll', { batchId: id }); toast(r.message.split('\n')[0]); renderQuarantineData(r.list); }
      catch (e) { toast(e.message); }
    };
    $('[data-act="purge"]', bel).onclick = async () => {
      const b = data.batches.find((x) => x.id === id);
      const ok = await showModal({
        title: L('彻底删除','Delete permanently'), iconName: 'warn', danger: true, okText: L('彻底删除','Delete permanently'),
        body: `${L('将彻底删除批次 ','Will permanently delete batch ')}${id}${L('：共 ',' — total ')}${b ? b.count : ''}${L(' 个文件、',' file(s), ')}${b ? b.sizeText : ''}${L('。\n\n删了就真没了、不可恢复，也不再有任何办法找回。确认要彻底删除吗？','.\n\nOnce deleted they are gone for good — unrecoverable, with no way back. Really delete permanently?')}`
      });
      if (!ok) return;
      try { const r = await B.call('quarantine.purge', { batchId: id }); toast(r.message); renderQuarantineData(r.list); }
      catch (e) { toast(e.message); }
    };
    $$('[data-restore]', bel).forEach((btn) => btn.onclick = async () => {
      const b = data.batches.find((x) => x.id === id);
      const entry = b ? b.entries.find((x) => x.id === btn.dataset.restore) : null;
      const ok = await showModal({
        title: L('还原文件','Restore file'), iconName: 'warn', okText: L('还原','Restore'),
        body: `${L('将把这个文件还原到它原来的路径：\n','Will restore this file to its original path:\n')}${entry ? entry.path : ''}${L('\n\n如果原位置已经有同名文件，那个文件不会被覆盖、这个文件会留在隔离区里。确认还原吗？','\n\nIf a file with the same name already exists there, it will not be overwritten and this file stays in quarantine. Restore?')}`
      });
      if (!ok) return;
      try { const r = await B.call('quarantine.restoreEntry', { batchId: id, entryId: btn.dataset.restore }); toast(r.message); renderQuarantineData(r.list); }
      catch (e) { toast(e.message); }
    });
  });
}

// ---------------- 历史 ----------------
async function renderHistory() {
  const ep = viewEpoch();
  const view = $('#view');
  let data;
  try { data = await withTimeout(B.call('history.list'), 15000, L('读取历史','loading history')); }
  catch (e) { if (epochAlive(ep)) viewErrorState(L('历史读取失败','Failed to load history'), e, () => renderHistory()); return; }
  if (!epochAlive(ep)) return;
  const kindBadge = { 'scan': L('扫描','Scan'), 'clean': L('清理','Clean'), 'clean-dryrun': L('演习清理','Dry run'), 'restore': L('还原','Restore'), 'purge': L('彻底删除','Delete permanently'), 'rename': L('重命名','Rename'), 'migrate': L('隔离区搬迁','Quarantine move'), 'analyze': L('空间分析','Space analysis'), 'pagefile': L('虚拟内存','Virtual memory'), 'hibernate': L('休眠开关','Hibernation toggle'), 'dism': L('组件清理','Component cleanup') };
  view.innerHTML = `<div class="view-head"><h1>${L('历史','History')}</h1><span class="sub">${L('每一次扫描、清理、还原都有账','Every scan, cleanup and restore is on record')}</span>
      <span style="flex:1"></span><button class="btn small" id="hOpenDir">${icon('open')}${L('打开数据目录','Open data folder')}</button></div>
    ${data.rows.length ? data.rows.map((r, i) => `
      <div class="hist-row">
        <span class="h-time">${esc(r.humanTime)}</span>
        <span class="badge ${r.kind.startsWith('clean') ? 't1' : r.kind === 'purge' ? 't2' : 'neutral'}">${esc(kindBadge[r.kind] || r.kindText || r.kind)}</span>
        <div class="h-main">
          <div class="h-sum">${esc(r.summary)} ${r.batchId ? `<span class="chip">${esc(r.batchId)}</span>` : ''}</div>
          ${(r.details && r.details.length) ? `<button class="link-btn" data-det="${i}">${L('详情（','Details (')}${r.details.length}）</button><div class="h-det" id="hdet${i}">${esc(r.details.join('\n'))}</div>` : ''}
        </div>
      </div>`).join('') : '<div class="empty"><div class="big">' + L('还没有记录','No records yet') + '</div>' + L('扫描或清理之后，这里会留下完整的账。','After a scan or cleanup, the full record appears here.') + '</div>'}`;
  $('#hOpenDir').onclick = () => B.call('history.openDataDir');
  $$('[data-det]', view).forEach((b) => b.onclick = () => { const d = $('#hdet' + b.dataset.det); if (d) d.classList.toggle('open'); });
}

// ---------------- 设置 ----------------
async function renderSettings() {
  const ep = viewEpoch();
  const view = $('#view');
  let s;
  try { s = await withTimeout(B.call('settings.get'), 15000, L('读取设置','loading settings')); }
  catch (e) { if (epochAlive(ep)) viewErrorState(L('设置读取失败','Failed to load settings'), e, () => renderSettings()); return; }
  if (!epochAlive(ep)) return;
  view.innerHTML = `
  <div class="view-head"><h1>${L('设置','Settings')}</h1><span class="sub">${L('与老版本共用同一份设置，改哪边都认','Shares one settings file with the old version — changes on either side count')}</span></div>
  <div class="set-grid">
  <div class="set-group"><h2>${L('隔离区','Quarantine')}</h2>
    <div class="set-row"><label>${L('隔离区位置','Quarantine location')}</label><div class="grow"><input type="text" id="sRoot" value="${esc(s.quarantineRoot)}"><button class="btn small" id="sPick">${L('选择目录','Choose folder')}</button><button class="btn small" id="sRootDefault">${L('恢复默认','Restore default')}</button></div></div>
    ${s.quarantineOnSystemDrive ? '<div class="set-row"><label></label><span class="hint" style="color:var(--warn)">' + L('隔离区在系统盘：移入不会立即释放空间，要等保留期满删除后才真正腾出。','The quarantine is on the system drive: moving files in does not free space right away — space is only released when they are deleted after the retention period.') + '</span></div>' : ''}
    ${(s.leftoverQuarantines || []).map((l) => `<div class="set-row"><label></label><span class="hint" style="color:var(--warn)">${L('旧位置 ','Old location ')}${esc(l.path)}${L(' 里还有 ',' still holds ')}${l.count}${L(' 个隔离文件（',' quarantined file(s) (')}${esc(l.bytesText)}${L('），没有丢，还在那里——想还原它们，把位置改回那个路径就行。',') — not lost, still there. To restore them, just set the location back to that path.')}</span></div>`).join('')}
    <div class="set-row"><label>${L('保留天数（1–30）','Retention days (1–30)')}</label><input type="number" id="sDays" min="1" max="30" value="${s.retentionDays}"><span class="hint">${L('到期批次在下次启动时自动删除','Expired batches are deleted automatically on next start')}</span></div>
    <div class="set-row"><label>${L('隔离区上限（GB）','Quarantine cap (GB)')}</label><input type="number" id="sCap" min="1" step="1" value="${s.capGB}"></div>
  </div>
  <div class="set-group"><h2>${L('扫描门槛','Scan thresholds')}</h2>
    <div class="set-row"><label>${L('临时文件年龄（小时）','Temp file age (hours)')}</label><input type="number" id="sTempAge" min="0" value="${s.tempAgeHours}"><span class="hint">${L('比这新的临时文件不动','Temp files newer than this are left alone')}</span></div>
    <div class="set-row"><label>${L('日志年龄（天）','Log age (days)')}</label><input type="number" id="sLogAge" min="0" value="${s.logAgeDays}"></div>
    <div class="set-row"><label>${L('大文件阈值（MB）','Large-file threshold (MB)')}</label><input type="number" id="sBigFile" min="1" value="${s.bigFileThresholdMB}"><span class="hint">${L('空间分析「只看大文件」的门槛','Threshold for Space analysis “large files only”')}</span></div>
  </div>
  <div class="set-group"><h2>${L('外观','Appearance')}</h2>
    <div class="set-row" style="align-items:flex-start"><label>${L('配色','Colour scheme')}</label><div class="theme-fams" id="sFams">${THEME_FAMILIES.map((f) => `<button class="theme-fam${s.themeFamily === f.id ? ' sel' : ''}" data-fam="${f.id}"><span class="tf-prev"><i style="background:${f.darkSf}"></i><i style="background:${f.lightBg}"></i></span><span class="tf-name">${L(f.name, f.nameEn)}</span></button>`).join('')}</div></div>
    <div class="set-row"><label>${L('明暗','Light / dark')}</label><div class="theme-seg" id="sMode"><button data-mode="dark" class="${s.themeMode === 'dark' ? 'sel' : ''}">${L('深色','Dark')}</button><button data-mode="light" class="${s.themeMode === 'light' ? 'sel' : ''}">${L('浅色','Light')}</button><button data-mode="system" class="${s.themeMode === 'system' ? 'sel' : ''}">${L('跟随系统','Follow system')}</button></div></div>
    <div class="set-row"><label></label><span class="hint" id="sThemeHint"></span></div>
    <div class="set-row"><label>${L('界面语言','Language')}</label><select id="sLang"><option value="zh" ${s.language === 'en' ? '' : 'selected'}>中文</option><option value="en" ${s.language === 'en' ? 'selected' : ''}>English</option></select></div>
    <div class="set-row"><label></label><span class="hint">${L('切换语言后页面会自动刷新一次，不用重启程序。','The page reloads once after switching — no restart needed.')}</span></div>
  </div>
  <div class="set-group"><h2>${L('行为','Behaviour')}</h2>
    <div class="set-row"><label>${L('演习模式','Dry-run mode')}</label><label class="switch"><input type="checkbox" id="sDry" ${s.dryRun ? 'checked' : ''}><span class="tr"></span></label><span class="hint sw-state">${s.dryRun ? L('开','On') : L('关','Off')}</span><span class="hint">${L('开着时只扫描和报告，不会真删任何文件','When on, it only scans and reports — nothing is actually deleted')}</span></div>
    <div class="set-row"><label>${L('遇到需要管理员权限的清理时','When a cleanup needs administrator rights')}</label><select id="sPolicy">
      <option value="ask" ${s.elevationPolicy === 'ask' ? 'selected' : ''}>${L('每次先问我','Ask me every time')}</option>
      <option value="auto" ${s.elevationPolicy === 'auto' ? 'selected' : ''}>${L('自动用管理员身份重启','Restart as administrator automatically')}</option>
      <option value="never" ${s.elevationPolicy === 'never' ? 'selected' : ''}>${L('不用管理员权限，能清多少算多少','Never use administrator rights — clean what is possible')}</option>
    </select></div>
  </div>
  <div class="set-group"><h2>${L('AI 分析','AI analysis')}</h2>
    <div class="set-row"><label>${L('接口地址','Endpoint URL')}</label><div class="grow"><input type="text" id="sAiUrl" value="${esc(s.aiBaseUrl)}" placeholder="https://api.deepseek.com"></div></div>
    <div class="set-row"><label>${L('模型名','Model name')}</label><input type="text" id="sAiModel" value="${esc(s.aiModel)}" placeholder="deepseek-chat"><span class="hint">${L('DeepSeek 兼容 / OpenAI 格式的接口都行','Any DeepSeek-compatible / OpenAI-format endpoint works')}</span></div>
    <div class="set-row"><label>API Key</label><div class="grow"><input type="password" id="sAiKey" placeholder="${s.aiHasKey ? L('已保存（留空表示不改）','Saved (leave blank to keep)') : L('粘贴你的 API Key','Paste your API Key')}"><button class="btn small" id="sAiClear">${L('清除 Key','Clear Key')}</button></div></div>
    <div class="set-row"><label>${L('发送前隐藏用户名','Hide username before sending')}</label><label class="switch"><input type="checkbox" id="sAiRedact" ${s.aiRedact ? 'checked' : ''}><span class="tr"></span></label><span class="hint sw-state">${s.aiRedact ? L('开','On') : L('关','Off')}</span><span class="hint">${L('开着时，发给 AI 的路径里你的 Windows 用户名会先换成「&lt;用户&gt;」。AI 只收到名称、大小这些元数据，永远收不到文件内容','When on, your Windows username in paths sent to the AI is first replaced with &lt;user&gt;. The AI only ever receives metadata such as names and sizes, never file contents')}</span></div>
    <div class="set-row"><label></label><span class="hint">${L('Key 由你自己填、只保存在这台电脑上（加密存储），程序不预置、也不会把它发到你填的接口以外的地方。没填 Key 时 AI 入口会提示来这里配置，本体功能不受影响。AI 永远只给建议，不替你删东西。','You fill in the Key yourself; it is stored only on this PC (encrypted). The app ships with no Key and never sends it anywhere except the endpoint you entered. With no Key, AI entries point you here to configure; core features are unaffected. The AI only ever advises — it never deletes for you.')}</span></div>
  </div>
  <div class="set-group"><h2>${L('关于','About')}</h2>
    <div class="set-row"><label>${L('版本','Version')}</label><span>${L('极清 ','JiQing ')}${esc(S.init ? S.init.version : '')}</span></div>
    <div class="set-row"><label>${L('规则来源','Rules source')}</label><span class="mono">${esc(s.rulesSource)}</span></div>
    <div class="set-row"><label>${L('数据目录','Data folder')}</label><span class="mono">${esc(s.dataDir)}</span><button class="btn small" id="sOpenData">${L('打开','Open')}</button></div>
    <div class="set-row"><label>${L('界面字体','UI font')}</label><span class="hint">${L('苹方（系统自带）→ 鸿蒙黑体 HarmonyOS Sans SC（华为终端有限公司授权使用）→ 微软雅黑 UI','PingFang (system) → HarmonyOS Sans SC (licensed by Huawei Device Co., Ltd.) → Microsoft YaHei UI')}</span></div>
    <div class="set-row"><label>${L('制作','Made by')}</label><span>${L('戏言玩家 与 Muse 好大儿 共同制作','Made by Xiyan Wanjia & Muse Haodaer')}</span></div>
    <div class="set-row"><label>${L('鸣谢','Credits')}</label><span class="hint">${L('已移到左侧导航的「关于」页。','Moved to the About page in the left navigation.')}</span></div>
  </div>
  <div class="set-savebar"><button class="btn primary" id="sSave">${L('保存设置','Save settings')}</button><button class="btn small" id="sMigCancel" style="display:none">${L('取消搬迁','Cancel move')}</button><span class="hint" id="sMsg"></span></div>
  </div>`;
  // 进设置页先以宿主回读刷新主题状态（老版本/WPF 版可能刚改过同一份设置）
  S.theme = { family: s.themeFamily || 'forestdew', mode: s.themeMode || 'light', systemDark: !!s.systemDark };
  // 开关旁的开/关状态字随拨动即时同步（v0.2.2）：状态一眼可见，不靠猜滑块位置。
  $$('.switch input', view).forEach((inp) => {
    const st = inp.closest('.set-row') ? inp.closest('.set-row').querySelector('.sw-state') : null;
    if (st) inp.addEventListener('change', () => { st.textContent = inp.checked ? L('开','On') : L('关','Off'); });
  });
  $('#sPick').onclick = async () => {
    const r = await B.call('settings.pickQuarantineDir');
    if (r.path) $('#sRoot').value = r.path;
  };
  // 恢复默认（v0.3.8.6）：把输入框填回宿主按启动同口径算出的默认位置，
  // 只填框、不直接生效——仍走保存钮（改址该问的搬迁确认照样会问）。
  $('#sRootDefault').onclick = () => {
    if (!s.defaultQuarantineRoot) { toast(L('没算出默认位置。','Could not work out the default location.')); return; }
    $('#sRoot').value = s.defaultQuarantineRoot;
    toast(L('已填回默认位置，点「保存设置」生效。','Default location filled in — click Save settings to apply.'));
  };
  // 搬迁进度（v0.3.8.6）：宿主逐批推送，写进保存钮旁边的提示位——跨盘搬
  // 大隔离区要一会儿，绝不许静默转圈没反馈。本页在场才写（元素不在就跳过）。
  B.on('quarantine.migrateProgress', (d) => {
    const el = $('#sMsg');
    if (el && d && d.text) el.textContent = d.text;
  });
  $('#sMigCancel').onclick = () => B.call('quarantine.migrateCancel');
  $('#sOpenData').onclick = () => B.call('history.openDataDir');
  // 设置整表保存（保存按钮与主题即时保存共用同一入口一份口径）：主题两维从
  // S.theme 读（控件点选时先落 S.theme 再走这里），darkTheme 冗余带上「实际
  // 生效明暗」，供宿主把老字段同步成用户正看到的样子。
  // AI 字段（v0.3.0）同表带上：Key 输入框留空＝不改，只有「清除 Key」按钮
  // 置起 aiClearPending 时才真清除；主题即时保存也会走这里，AI 字段从 DOM
  // 现读、原样带回，不会把已存的 Key 冲掉。
  let aiClearPending = false;
  let migrating = false;
  const saveSettingsNow = async () => {
    if (migrating) { toast(L('隔离区正在搬迁中，等它搬完再保存。','The quarantine is being moved — wait until it finishes, then save.')); return null; }
    const payload = {
      quarantineRoot: $('#sRoot').value,
      retentionDays: parseInt($('#sDays').value, 10) || s.retentionDays,
      capGB: parseFloat($('#sCap').value) || s.capGB,
      tempAgeHours: parseFloat($('#sTempAge').value),
      logAgeDays: parseFloat($('#sLogAge').value),
      bigFileThresholdMB: parseInt($('#sBigFile').value, 10) || s.bigFileThresholdMB,
      dryRun: $('#sDry').checked,
      darkTheme: themeDark(),
      themeFamily: S.theme.family,
      themeMode: S.theme.mode,
      elevationPolicy: $('#sPolicy').value,
      language: ($('#sLang') ? $('#sLang').value : (s.language || window.LANG)),
      aiBaseUrl: $('#sAiUrl').value,
      aiModel: $('#sAiModel').value,
      aiApiKey: $('#sAiKey').value,
      aiClearKey: aiClearPending,
      aiRedact: $('#sAiRedact').checked
    };
    // 隔离区改址闸（v0.3.8.6）：位置跟当前不一样、且旧位置还有隔离内容时，
    // 先问清是「一起搬过去」还是「只改位置不搬」——绝不许静默改根、让旧
    // 文件看起来像凭空消失。用户取消＝整表都不保存（返回 null，调用方收手）。
    const newRoot = (payload.quarantineRoot || '').trim();
    const curRoot = (s.quarantineRoot || '').trim();
    if (newRoot && newRoot.toLowerCase() !== curRoot.toLowerCase()) {
      let imp = null;
      try { imp = await B.call('settings.quarantineImpact', { root: newRoot }); } catch (_) { }
      if (imp && imp.changed && imp.hasContent) {
        const choice = await pickDlg({
          title: L('隔离区位置变了','Quarantine location changed'), iconName: 'warn',
          body: `${L('旧位置 ','Old location ')}${curRoot}${L(' 里还有 ',' still holds ')}${imp.fileCount}${L(' 个隔离文件（共 ',' quarantined file(s) (')} ${imp.totalText}${L('），是清理时删下来、留着能还原的。',' in total) — files cleaned earlier and kept so they can be restored.')}\n\n${L('一起搬过去','Move everything over')}${L('：文件搬到新位置，逐个按清单校验，全对上了才切换；有一个对不上就整批停下、什么都不动。',': files are moved to the new location and verified one by one against the manifest; only when every one checks out does the switch happen — one mismatch stops the whole move and changes nothing.')}\n${L('只改位置不搬：以后的清理进新位置；旧文件留在旧位置，设置页和隔离区页会一直提示你它们在哪。','Change location only: future cleanups go to the new location; old files stay in the old location, and the Settings and Quarantine pages keep telling you where they are.')}`,
          buttons: [
            { id: 'cancel', text: L('取消','Cancel') },
            { id: 'repoint', text: L('只改位置，不搬','Change location only') },
            { id: 'move', text: L('一起搬过去','Move everything over'), primary: true },
          ]
        });
        if (!choice || choice === 'cancel') return null;
        if (choice === 'move') {
          migrating = true;
          const msgEl = $('#sMsg'); if (msgEl) msgEl.textContent = L('正在搬迁隔离区…','Moving the quarantine…');
          const mc = $('#sMigCancel'); if (mc) mc.style.display = '';
          try { return await B.call('quarantine.migrate', payload); }
          finally { migrating = false; const mc2 = $('#sMigCancel'); if (mc2) mc2.style.display = 'none'; }
        }
      }
    }
    return B.call('settings.save', payload);
  };
  $('#sAiClear').onclick = async () => {
    const keyEl = $('#sAiKey');
    if (!s.aiHasKey && !(keyEl && keyEl.value)) { toast(L('还没有保存过 Key。','No Key saved yet.')); return; }
    const ok = await showModal({
      title: L('清除 API Key','Clear API Key'), iconName: 'warn', okText: L('清除','Clear'),
      body: L('清除后 AI 功能回到未配置状态（首页的「用户文件」区也会消失），重新填 Key 才能再用。确认清除吗？','Clearing returns AI features to unconfigured (the User files section on Home disappears too). You will need to enter a Key again. Clear it?')
    });
    if (!ok) return;
    aiClearPending = true;
    try {
      const rr = await saveSettingsNow();
      if (!rr) { toast(L('已取消，Key 没动。','Cancelled — Key unchanged.')); return; }
      s.aiHasKey = false;
      S.ai = null;
      // 元素在进门时已捕获：await 期间页面换掉就只剩游离节点，写它无害
      // 但没意义；还连着才回填（同族口径：续体只碰捕获且存活的元素）。
      if (keyEl && keyEl.isConnected) { keyEl.value = ''; keyEl.placeholder = L('粘贴你的 API Key','Paste your API Key'); }
      toast(L('Key 已清除。','Key cleared.'));
    } catch (e) { toast(L('清除失败：','Clear failed: ') + e.message); }
    finally { aiClearPending = false; }
  };
  const syncFromSaved = (r) => {
    // 隔离区位置以宿主回读为准同步进本页闭包（v0.3.8.6）：不然改完址后
    // 本页再保存还会拿旧位置当「当前」再触发一次改址闸。
    if (r.settings && r.settings.quarantineRoot) s.quarantineRoot = r.settings.quarantineRoot;
    S.theme = { family: r.settings.themeFamily, mode: r.settings.themeMode, systemDark: !!r.settings.systemDark };
    if (S.init) {
      S.init.themeFamily = r.settings.themeFamily; S.init.themeMode = r.settings.themeMode;
      S.init.darkTheme = r.settings.darkTheme; S.init.elevationPolicy = r.settings.elevationPolicy;
    }
  };
  // 主题选择（v0.2.4）：点选即时生效（先 applyTheme 给眼睛看）＋即时持久化
  // （整表保存，与保存按钮同一口径，不等用户再点保存）；保存失败才出声。
  const themeHint = () => S.theme.mode === 'system'
    ? `${L('正在跟随 Windows 外观：当前系统是','Following the Windows appearance: the system is currently ')}${S.theme.systemDark ? L('深色','Dark') : L('浅色','Light')}${L('，在系统设置里切换这边会跟着变。配色只换底色，品牌青绿与提醒色不变。',', and switching it in system settings changes this too. Colour schemes change only backgrounds; the brand teal and meaning colours stay.')}`
    : L('配色只换底色和中性色，品牌青绿与放心清绿、需确认橙、危险红这些提醒色不变。','Colour schemes change only backgrounds and neutrals; the brand teal and meaning colours (safe green, check-first orange, danger red) stay.');
  $('#sThemeHint').textContent = themeHint();
  const saveThemeNow = async () => {
    try { const r = await saveSettingsNow(); if (r) syncFromSaved(r); }
    catch (e) { toast(L('主题保存失败：','Theme save failed: ') + e.message); }
  };
  $$('#sFams .theme-fam', view).forEach((b) => b.onclick = () => {
    if (S.theme.family === b.dataset.fam) return;
    S.theme.family = b.dataset.fam;
    $$('#sFams .theme-fam', view).forEach((x) => x.classList.toggle('sel', x === b));
    applyTheme();
    saveThemeNow();
  });
  $$('#sMode button', view).forEach((b) => b.onclick = () => {
    if (S.theme.mode === b.dataset.mode) return;
    S.theme.mode = b.dataset.mode;
    $$('#sMode button', view).forEach((x) => x.classList.toggle('sel', x === b));
    applyTheme();
    $('#sThemeHint').textContent = themeHint();
    saveThemeNow();
  });
  $('#sSave').onclick = async () => {
    try {
      const r = await saveSettingsNow();
      if (!r) return;   // 改址闸里用户取消了：什么都没保存，收手不报成功
      // 保存后同步前端缓存（v0.2.0.4 口径，多主题版沿用）：主题以宿主回读为准
      // 重新应用（边带底色随 applyTheme 同步）、提权策略刷进 S.init（清理流程
      // 直接读它）、首页数据作废下次进首页重读（保留天数等已变）
      syncFromSaved(r);
      applyTheme();
      S.home = null;
      // AI 状态顺手刷新：刚填的 Key 立刻生效（回首页 AI 区与用户文件区就出现）；
      // Key 输入框清空并换上「已保存」占位，不把明文留在页面上
      try { S.ai = await B.call('ai.status'); } catch (_) { }
      if (!epochAlive(ep)) return;   // 保存期间已切走：下面的回填不许碰新文档（旧版在这里对 null 写 textContent 会把「保存成功」误报成保存失败）
      const keyInput = $('#sAiKey');
      if (keyInput && keyInput.value) { keyInput.value = ''; keyInput.placeholder = L('已保存（留空表示不改）','Saved (leave blank to keep)'); s.aiHasKey = true; }
      const msgEl = $('#sMsg'); if (msgEl) msgEl.textContent = r.message;
      toast(r.message);
      const chosenLang = ($('#sLang') || {}).value;
      if (chosenLang && chosenLang !== window.LANG) location.reload();
    } catch (e) { toast(L('保存失败：','Save failed: ') + e.message); }
  };
}

// ---------------- 系统空间（v0.2.3） ----------------
// 虚拟内存 / 休眠 / 组件存储：全走系统官方接口（宿主 SystemSpace），改动要管理员、
// 进操作历史、页面文件要重启生效。彻底关闭页面文件只给说明、不给按钮（用户定版口径）。
// 探活增量刷新（v0.3.7.8）：宿主后台探活结算后推 drives.updated——本页在场
// 且用户还没动过页面文件表单时，自动重读一次把盘表刷成最新结算；用户已
// 经开始改设置就绝不重渲染打扰（他下次进页自然是新数据）。
document.addEventListener('change', (e) => {
  if (S.view === 'sysspace' && e.target && e.target.closest && e.target.closest('#view')) S._ssTouched = true;
}, true);
let _ssUpdAt = 0;
B.on('drives.updated', () => {
  if (S.view !== 'sysspace' || S._ssTouched) return;
  const now = Date.now();
  if (now - _ssUpdAt < 3000) return;   // 多盘接连结算时合并成一次重读，免页面连闪
  _ssUpdAt = now;
  renderSysSpace();
});
async function renderSysSpace() {
  S._ssTouched = false;
  const ep = viewEpoch();
  const view = $('#view');
  view.innerHTML = `<div class="view-head"><h1>${L('系统空间','System space')}</h1><span class="sub">${L('页面文件、休眠文件、组件存储、还原点——系统自己占的大头，在这里管','Page file, hibernation file, component store and restore points — the big chunks Windows itself takes, managed here')}</span></div><div class="empty">${L('正在读取…','Loading…')}</div>`;
  let st;
  try { st = await withTimeout(B.call('sys.getState'), 15000, L('读取系统空间','loading system space')); }
  catch (e) { if (epochAlive(ep)) viewErrorState(L('系统空间读取失败','Failed to load system space'), e, () => renderSysSpace()); return; }
  if (!epochAlive(ep)) return;
  const noAdmin = !st.isAdmin;
  const pfRows = st.entries.map((e) => {
    const cur = e.mode === 'managed' ? L('系统托管','System managed') : e.mode === 'custom' ? `${L('自定义 · 初始 ','Custom · initial ')}${e.initialMB}${L(' MB / 最大 ',' MB / max ')}${e.maxMB} MB` : L('没有页面文件','No page file');
    return `<div class="pf-row"><span class="pf-drive">${esc(e.drive)}</span><span class="pf-cur">${cur}</span><span class="pf-size">${e.fileSizeText ? L('当前文件 ','Current file ') + esc(e.fileSizeText) : ''}</span></div>`;
  }).join('');
  view.innerHTML = `
  <div class="view-head"><h1>${L('系统空间','System space')}</h1><span class="sub">${L('页面文件、休眠文件、组件存储、还原点——系统自己占的大头，在这里管','Page file, hibernation file, component store and restore points — the big chunks Windows itself takes, managed here')}</span></div>
  ${noAdmin ? `<div class="warn-list"><div class="warn-item">${icon('warn')}${L('这一页的修改需要管理员权限。','Changes on this page need administrator rights.')}<button class="link-btn" id="ssElevate">${L('以管理员身份重启','Restart as administrator')}</button></div></div>` : ''}
  <div class="ss-grid">
  <div class="set-group ss-wide"><h2>${L('虚拟内存（页面文件）','Virtual memory (page file)')}</h2>
    <div class="hint" style="margin-bottom:8px">${L('物理内存共 ','Total physical memory ')}${esc(st.totalRamText)}${L('。现在的设置：','. Current settings:')}</div>
    ${pfRows}
    <div class="set-row"><label>${L('改哪个盘','Drive to change')}</label><select id="pfDrive">${st.drives.map((d) => `<option value="${esc(d)}">${esc(d)}</option>`).join('')}</select>
      <select id="pfMode">
        <option value="managed">${L('系统托管','System managed')}</option>
        <option value="custom">${L('自定义大小','Custom size')}</option>
        <option value="none">${L('不在这个盘放','None on this drive')}</option>
      </select></div>
    <div class="set-row" id="pfSizeRow" style="display:none"><label>${L('大小（MB）','Size (MB)')}</label>
      <span class="hint">${L('初始','Initial')}</span><input type="number" id="pfInit" min="1" value="1024" style="width:110px">
      <span class="hint">${L('最大','Max')}</span><input type="number" id="pfMax" min="1" value="4096" style="width:110px"></div>
    <div class="set-row"><label></label><button class="btn primary" id="pfApply" ${noAdmin ? 'disabled' : ''}>${L('应用设置','Apply settings')}</button>
      <span class="hint">${L('改完要重启 Windows 才生效；原设置会记入「历史」，照着能改回来。想腾空间：把页面文件移到别的盘（先在新盘设好，再把旧盘改成「不在这个盘放」）。','Changes take effect after a Windows restart; the old settings are logged in History so you can change back. To free space: move the page file to another drive (set it up on the new drive first, then set the old drive to None).')}</span></div>
    <div class="pf-warn">${icon('warn')}<span>${L('关于彻底关掉页面文件：极清不提供这个按钮。内存再大，全关也会让部分程序出错、蓝屏时生成不了转储文件，省下的几个 GB 不值得冒这个险。','About turning the page file off completely: JiQing does not offer that button. However much RAM you have, turning it fully off breaks some programs and prevents crash dumps — the few GB saved are not worth the risk.')}</span></div>
  </div>
  <div class="set-group"><h2>${L('休眠文件（hiberfil.sys）','Hibernation file (hiberfil.sys)')}</h2>
    <div class="set-row"><label>${L('当前状态','Current state')}</label><span>${st.hibernateEnabled ? L('休眠开着','Hibernation is on') : L('休眠已关闭','Hibernation is off')}${st.hiberfilText ? `${L(' · 休眠文件占 ',' · hibernation file takes ')}${esc(st.hiberfilText)}` : ''}${L(' · 快速启动',' · Fast startup ')}${st.fastStartup ? L('开着','on') : L('已关','off')}</span></div>
    <div class="set-row"><label></label><button class="btn ${st.hibernateEnabled ? 'danger' : 'primary'}" id="hibBtn" ${noAdmin ? 'disabled' : ''}>${st.hibernateEnabled ? L('关闭休眠','Turn off hibernation') : L('开启休眠','Turn on hibernation')}</button>
      <span class="hint">${L('关掉休眠会立刻删掉休眠文件腾出空间，但「快速启动」也会跟着关（它靠休眠文件加速开机）；平时用睡眠/关机不受影响。','Turning hibernation off deletes the hibernation file and frees space at once, but Fast startup turns off too (it uses that file to boot faster); sleep and normal shutdown are unaffected.')}</span></div>
  </div>
  <div class="set-group"><h2>${L('组件存储（WinSxS）','Component store (WinSxS)')}</h2>
    <div class="hint" style="margin-bottom:8px">${L('Windows 更新留下的组件备份。先分析看看能回收多少——分析只读不删。','Component backups left by Windows Update. Analyze first to see how much can be reclaimed — analysis is read-only.')}</div>
    <div class="set-row"><label></label><button class="btn" id="dismBtn" ${noAdmin ? 'disabled' : ''}>${L('分析组件存储','Analyze component store')}</button><span class="progress-line" id="dismProg"></span></div>
    <div id="dismResult"></div>
    <div class="set-row"><label>${L('深度清理','Deep cleanup')}</label><label class="check-line"><input type="checkbox" id="dismResetBase">${L(' 使用 ResetBase（默认不勾）',' Use ResetBase (off by default)')}</label></div>
    <div class="pf-warn">${icon('warn')}<span>${L('ResetBase 的代价写在明处：它会把所有已安装更新固化——之后','ResetBase’s cost, stated plainly: it locks in all installed updates — afterwards ')}<b>${L('无法卸载任何已安装的 Windows 更新','no installed Windows update can be uninstalled')}</b>${L('；并且与「系统重置」有冲突（用了 ResetBase 后某些重置方式会失效）。普通清理不勾它就够了，回收量差别通常不大。','; and it conflicts with Windows Reset (some reset methods stop working after ResetBase). A normal cleanup without it is enough — the reclaimed difference is usually small.')}</span></div>
    <div class="set-row"><label></label><button class="btn primary" id="dismCleanBtn" ${noAdmin ? 'disabled' : ''}>${L('清理组件存储','Clean component store')}</button><span class="progress-line" id="dismCleanProg"></span></div>
  </div>
  <div class="set-group"><h2>${L('还原点（系统还原）','Restore points (System Restore)')}</h2>
    <div class="hint" style="margin-bottom:8px">${L('系统还原点存在卷影存储里，攒多了能占十几 GB。这里只列清单和用量，删除走系统官方接口（WMI），不手工碰卷影目录。','Restore points live in shadow storage and can add up to tens of GB. This lists them and their usage only; deletion uses the official system interface (WMI), never manual edits to shadow folders.')}</div>
    <div id="shadowBox"><div class="hint">${L('正在读取还原点…','Loading restore points…')}</div></div>
  </div>
  <div class="set-group"><h2>${L('权限记录日志膨胀（专项体检）','Permission-log bloat (targeted check)')}</h2>
    <div class="hint" style="margin-bottom:8px">${L('Windows 有个已知毛病：记录「哪个应用用过摄像头、麦克风」的服务（camsvc）有个日志文件 CapabilityAccessManager.db-wal 会只涨不缩，一天能涨约 2 GB，有实测涨到几百 GB 的。微软已经在系统更新里修了它。这里专门检查这一个文件。','A known Windows flaw: the service that records which apps used your camera/microphone (camsvc) has a log file, CapabilityAccessManager.db-wal, that only grows — about 2 GB a day, measured in the hundreds of GB in some cases. Microsoft fixed it in a system update. This section checks that one file.')}</div>
    <div id="camBox"><div class="hint">${L('正在检查…','Checking…')}</div></div>
  </div>
  </div>`;
  const elev = $('#ssElevate');
  if (elev) elev.onclick = async () => { try { await B.call('app.relaunchAdmin'); } catch (e) { toast(e.message); } };
  const modeSel = $('#pfMode'), sizeRow = $('#pfSizeRow');
  modeSel.onchange = () => { sizeRow.style.display = modeSel.value === 'custom' ? '' : 'none'; };
  $('#pfApply').onclick = async () => {
    const pfPayload = {
      drive: $('#pfDrive').value, mode: modeSel.value,
      initialMB: parseInt($('#pfInit').value, 10) || 0, maxMB: parseInt($('#pfMax').value, 10) || 0
    };
    if (pfPayload.mode === 'none') {
      const ok = await showModal({
        title: L('确认移走页面文件','Confirm removing the page file'), iconName: 'warn', okText: L('确认','Confirm'),
        body: `${L('将把 ','Will set drive ')}${pfPayload.drive}${L(' 盘的页面文件去掉。\n\n如果这是唯一一个页面文件，操作会被拒绝（Windows 至少要留一个）。重启后生效。确认吗？','.\n\nIf this is the only page file, the operation will be refused (Windows needs at least one). Takes effect after restart. Confirm?')}`
      });
      if (!ok) return;
    }
    try { const r = await B.call('sys.setPageFile', pfPayload); toast(r.message); if (epochAlive(ep)) renderSysSpace(); }
    catch (e) { if (epochAlive(ep)) await alertDlg(L('虚拟内存','Virtual memory'), e.message); }
  };
  $('#hibBtn').onclick = async () => {
    const turningOff = st.hibernateEnabled;
    if (turningOff) {
      const ok = await showModal({
        title: L('关闭休眠','Turn off hibernation'), iconName: 'warn', okText: L('关闭休眠','Turn off hibernation'),
        body: `${L('休眠文件现在占 ','The hibernation file currently takes ')}${st.hiberfilText || L('若干空间','some space')}${L('，关掉后立刻删除、空间马上腾出来。\n\n代价：「休眠」功能没了，「快速启动」也会跟着关（开机可能略慢一点）；睡眠和正常关机不受影响。确认关闭吗？',', and turning it off deletes it and frees the space at once.\n\nCost: hibernation is gone and Fast startup turns off too (booting may be slightly slower); sleep and normal shutdown are unaffected. Turn it off?')}`
      });
      if (!ok) return;
    }
    try { const r = await B.call('sys.setHibernate', { on: !turningOff }); toast(r.message); if (epochAlive(ep)) renderSysSpace(); }
    catch (e) { if (epochAlive(ep)) await alertDlg(L('休眠','Hibernate'), e.message); }
  };
  $('#dismBtn').onclick = async () => {
    const prog = $('#dismProg'); prog.textContent = L('正在分析（DISM 要跑一会儿）…','Analyzing (DISM takes a while)…');
    $('#dismBtn').disabled = true;
    try {
      const r = await B.call('sys.dismAnalyze');
      const box = $('#dismResult');
      // ★ v0.3.7.3 并案定案点（与 analysis.js loadResidue 同族）：DISM 分析
      // 要跑一会儿，期间用户切走页面，#dismResult 已不存在——旧版直接对
      // null 写 innerHTML 抛 TypeError、再被自己的 catch 当成「分析出错」
      // 把英文原文弹给用户。规矩：异步回调落点先验存活，元素不在就丢弃
      // 结果（回本页会重新渲染成正常空态），绝不抛错、绝不弹原文。
      if (!box) return;
      if (r.hasResult) {
        box.innerHTML = `<div class="pf-rows">
          <div class="pf-row"><span class="pf-drive">${L('实际大小','Actual size')}</span><span class="pf-cur">${esc(r.actualSizeText || '—')}</span></div>
          <div class="pf-row"><span class="pf-drive">${L('可回收','Reclaimable')}</span><span class="pf-cur">${r.reclaimablePackages == null ? L('没读到','not read') : r.reclaimablePackages + L(' 个旧程序包',' old package(s)')}${r.cleanupRecommended ? L(' · 系统建议清理',' · cleanup recommended by Windows') : ''}</span></div>
          ${r.backupText ? `<div class="pf-row"><span class="pf-drive">${L('其中备份','Of which backups')}</span><span class="pf-cur">${esc(r.backupText)}${L('（更新备份与禁用的功能）','(update backups and disabled features)')}</span></div>` : ''}
        </div>
        <button class="link-btn" data-raw="1">${L('看 DISM 原始输出','Show raw DISM output')}</button><div class="raw-out" style="display:none">${esc(r.rawTail)}</div>`;
        const rb = $('[data-raw]', box);
        if (rb) rb.onclick = () => { const o = $('.raw-out', box); o.style.display = o.style.display === 'none' ? '' : 'none'; };
      } else {
        box.innerHTML = `<div class="hint">${L('没能从系统输出里读到数字，原始输出如下：','Could not read numbers from the system output. Raw output follows:')}</div><div class="raw-out">${esc(r.rawTail)}</div>`;
      }
    } catch (e) { if (epochAlive(ep)) await alertDlg(L('组件存储分析','Component store analysis'), e.message); }
    finally { prog.textContent = ''; const b = $('#dismBtn'); if (b) b.disabled = noAdmin; }
  };
  $('#dismCleanBtn').onclick = async () => {
    const rb = $('#dismResetBase').checked;
    const ok = await showModal({
      title: rb ? L('确认深度清理（ResetBase）','Confirm deep cleanup (ResetBase)') : L('确认清理组件存储','Confirm component-store cleanup'), iconName: 'warn', danger: rb, okText: L('开始清理','Start cleanup'),
      body: rb
        ? L('你勾了 ResetBase：清理后所有已安装更新都会被固化，之后无法卸载任何已安装的 Windows 更新；并且与「系统重置」有冲突。这个操作不可逆。真的要这样清吗？','You ticked ResetBase: after this cleanup all installed updates are locked in and none can be uninstalled, and it conflicts with Windows Reset. This cannot be undone. Really clean this way?')
        : L('将用系统官方命令清理组件存储里已被取代的旧组件。过程可能要几分钟，期间别关程序。继续吗？','Windows’ own command will clean superseded components. It may take a few minutes — don’t close the app. Continue?')
    });
    if (!ok) return;
    const prog = $('#dismCleanProg'); prog.textContent = L('正在清理（可能要几分钟）…','Cleaning (may take a few minutes)…');
    $('#dismCleanBtn').disabled = true;
    try { const r = await B.call('sys.dismCleanup', { resetBase: rb }); toast(r.message); }
    catch (e) { if (epochAlive(ep)) await alertDlg(L('组件存储清理','Component store cleanup'), e.message); }
    finally { prog.textContent = ''; const b = $('#dismCleanBtn'); if (b) b.disabled = noAdmin; }
  };
  loadShadowBox(noAdmin, ep);
  loadCamBox(noAdmin, ep);
}

// 还原点一节单独异步加载：WMI 读取与本页其他状态互不拖累，读失败只坏这一节。
async function loadShadowBox(noAdmin, ep) {
  const box = $('#shadowBox');
  if (!box) return;
  let sh;
  try { sh = await withTimeout(B.call('sys.getShadowState'), 30000, L('读取还原点','loading restore points')); }
  catch (e) { box.innerHTML = `<div class="hint">${L('读取失败：','Failed to load: ')}${esc(e.message)}</div>`; return; }
  if (!box.isConnected) return;   // 等待期间已切走：不许把内容画进游离节点后又去新文档绑按钮
  if (!sh.available) {
    box.innerHTML = `<div class="hint">${L('读取失败','Failed to load')}${sh.errorText ? '：' + esc(sh.errorText) : ''}${L('。还原点信息要通过系统的 WMI 服务读取，服务不可用或权限不足时读不到——读不到就如实显示失败，极清不猜数字。','. Restore point info is read through the system WMI service; if the service is unavailable or rights are insufficient it cannot be read — and then JiQing shows the failure honestly instead of guessing numbers.')}</div>`;
    return;
  }
  if (!sh.protectionOn && sh.copies.length === 0) {
    box.innerHTML = `<div class="hint">${L('未开启系统保护：这台电脑没有还原点，卷影存储也不存在，这里没有可清的空间。想开启的话，去系统设置里为系统盘打开「系统保护」（设置 → 系统 → 系统信息 → 系统保护）。','System protection is off: this PC has no restore points and no shadow storage — nothing to free here. To enable it, turn on System Protection for the system drive in Windows settings (Settings → System → About → System protection).')}</div>`;
    return;
  }
  const rows = sh.copies.map((c, i) => `<div class="pf-row"><span class="pf-drive">${i === 0 ? L('最新','Newest') : L('还原点','Restore point')}</span><span class="pf-cur">${esc(c.timeText)}</span></div>`).join('');
  // SVI 总账（v0.3.8）：卷影存储按卷拆开摆——「还原点删完了怎么还剩这么多」
  // 的答案在这里：卷影里不只有还原点，还有以前版本与备份软件的卷影副本。
  const volRows = (sh.volumes || []).map((v) => `<div class="pf-row"><span class="pf-drive">${esc(v.drive)}${L(' 盘卷影',' shadow')}</span><span class="pf-cur">${L('已用 ','Used ')}${esc(v.usedText)}${L(' · 上限 ',' · limit ')}${esc(v.maxText)}</span></div>`).join('');
  const sysVol = (sh.volumes || []).find((v) => /^[A-Za-z]:$/.test(v.drive));
  box.innerHTML = `
    ${sh.usedText ? `<div class="pf-rows"><div class="pf-row"><span class="pf-drive">${L('卷影存储','Shadow storage')}</span><span class="pf-cur">${L('已用 ','Used ')}${esc(sh.usedText)}${sh.maxText ? L(' · 上限 ',' · limit ') + esc(sh.maxText) : ''}</span></div></div>` : ''}
    ${volRows ? `<div class="pf-rows">${volRows}</div>
    <div class="hint">${L('这是「卷影总账」：卷影存储里不只有还原点，还有文件「以前版本」和备份软件留下的卷影副本。所以删完还原点卷影还剩不少是正常现象，不是没删干净。想从源头压住总量，就把上限调到合理值：系统超了会自己从最旧的卷影开始删。','This is the shadow ledger: shadow storage holds more than restore points — also file previous versions and shadow copies left by backup software. So shadow storage staying sizeable after deleting restore points is normal, not a failed cleanup. To cap the total at the source, set a sensible limit: Windows then deletes the oldest shadows itself when over.')}</div>
    ${sysVol ? `<div class="set-row"><label>${L('卷影上限','Shadow limit')}</label>
      <span>${esc(sysVol.drive)}${L(' 盘改为 ',' drive to ')}<input type="number" id="shadowMaxGB" min="1" max="1024" step="1" value="10" style="width:72px"> GB</span>
      <button class="btn" id="shadowResizeBtn" ${noAdmin ? 'disabled' : ''}>${L('调整上限','Set limit')}</button>
      <span class="progress-line" id="shadowResizeProg"></span></div>` : ''}` : ''}
    ${sh.copies.length ? `<div class="pf-rows">${rows}</div>` : '<div class="hint">' + L('系统保护开着，但现在还没有还原点。','System protection is on, but there are no restore points yet.') + '</div>'}
    <div class="set-row"><label></label>
      <button class="btn" id="shadowTrimBtn" ${noAdmin || sh.copies.length < 2 ? 'disabled' : ''}>${L('删旧留新','Keep only the newest')}</button>
      <button class="btn danger" id="shadowAllBtn" ${noAdmin || sh.copies.length === 0 ? 'disabled' : ''}>${L('全部删除','Delete all')}</button>
      <span class="progress-line" id="shadowProg"></span></div>
    <div class="hint">${L('删旧留新：只留最新一个还原点，其余删掉腾空间。全部删除：一个不留，删完就无法再用还原点把系统回滚到过去的时间点。','Keep only the newest: keep the latest restore point and delete the rest. Delete all: keep none — afterwards restore points can no longer roll the system back.')}</div>`;
  const trimBtn = $('#shadowTrimBtn'), allBtn = $('#shadowAllBtn');
  if (trimBtn) trimBtn.onclick = async () => {
    const n = sh.copies.length - 1;
    const ok = await showModal({
      title: L('删旧留新','Keep only the newest'), iconName: 'warn', okText: L('删旧留新','Keep only the newest'),
      body: `${L('将删除 ','Will delete ')}${n}${L(' 个旧还原点，只保留最新的一个（',' old restore point(s), keeping only the newest (')}${sh.copies[0].timeText}${L('）。\n\n删掉的还原点不能再用来回滚系统；保留的最新一个还能用。删除会记入「历史」。继续吗？',').\n\nDeleted restore points can no longer roll the system back; the newest one kept still works. The deletion is logged in History. Continue?')}`
    });
    if (!ok) return;
    const prog = $('#shadowProg'); prog.textContent = L('正在删除…','Deleting…');
    trimBtn.disabled = true; if (allBtn) allBtn.disabled = true;
    try { const r = await B.call('sys.deleteShadows', { mode: 'keepNewest' }); toast(r.message); if (epochAlive(ep)) renderSysSpace(); }
    catch (e) { if (epochAlive(ep)) await alertDlg(L('删除还原点','Delete restore points'), e.message); prog.textContent = ''; trimBtn.disabled = noAdmin; if (allBtn) allBtn.disabled = noAdmin; }
  };
  if (allBtn) allBtn.onclick = async () => {
    const ok1 = await showModal({
      title: L('全部删除还原点','Delete all restore points'), iconName: 'warn', danger: true, okText: L('继续','Continue'),
      body: `${L('将删除全部 ','Will delete all ')}${sh.copies.length}${L(' 个还原点（卷影存储已用 ',' restore point(s) (shadow storage used ')}${sh.usedText || '—'}${L('）。\n\n删完之后，系统出问题时就无法再用还原点回滚到过去的时间点，只能靠重装或重置。这个操作不可逆。',').\n\nAfterwards, if the system breaks you cannot roll back with restore points — only reinstall or reset. This cannot be undone.')}`
    });
    if (!ok1) return;
    const ok2 = await showModal({
      title: L('再确认一次','Confirm once more'), iconName: 'warn', danger: true, okText: L('全部删除','Delete all'),
      body: L('最后确认：真的要把所有还原点都删掉吗？删除会记入「历史」，但还原点本身删了就找不回来。','Final check: really delete every restore point? The deletion is logged in History, but the restore points themselves cannot be brought back.')
    });
    if (!ok2) return;
    const prog = $('#shadowProg'); prog.textContent = L('正在删除…','Deleting…');
    allBtn.disabled = true; if (trimBtn) trimBtn.disabled = true;
    try { const r = await B.call('sys.deleteShadows', { mode: 'all' }); toast(r.message); if (epochAlive(ep)) renderSysSpace(); }
    catch (e) { if (epochAlive(ep)) await alertDlg(L('删除还原点','Delete restore points'), e.message); prog.textContent = ''; allBtn.disabled = noAdmin; if (trimBtn) trimBtn.disabled = noAdmin || sh.copies.length < 2; }
  };
  const resizeBtn = $('#shadowResizeBtn');
  if (resizeBtn && sysVol) resizeBtn.onclick = async () => {
    const gb = parseInt(($('#shadowMaxGB') || {}).value, 10);
    if (!gb || gb < 1) { toast(L('先填一个合理的上限（至少 1 GB）。','Enter a sensible limit first (at least 1 GB).')); return; }
    const ok = await showModal({
      title: L('调整卷影存储上限','Adjust shadow storage limit'), iconName: 'warn', danger: true, okText: L('调整上限','Set limit'),
      body: `${L('将把 ','Will set drive ')}${sysVol.drive}${L(' 盘的卷影存储上限改为 ','’s shadow storage limit to ')}${gb}${L(' GB（当前已用 ',' GB (currently used ')}${sysVol.usedText}${L('、上限 ',' , limit ')}${sysVol.maxText}${L('）。\n\n如果新上限比当前已用还小，系统会立刻从最旧的卷影副本开始删（含旧还原点），删掉的找不回来。调整会记入「历史」。继续吗？',').\n\nIf the new limit is below current usage, Windows immediately deletes the oldest shadow copies (including old restore points), and those are gone for good. The change is logged in History. Continue?')}`
    });
    if (!ok) return;
    const prog = $('#shadowResizeProg'); if (prog) prog.textContent = L('正在调整…','Adjusting…');
    resizeBtn.disabled = true;
    try { const r = await B.call('sys.resizeShadow', { drive: sysVol.drive, maxGB: gb }); toast(r.message); if (epochAlive(ep)) renderSysSpace(); }
    catch (e) { if (epochAlive(ep)) await alertDlg(L('调整卷影上限','Adjust shadow limit'), e.message); if (prog) prog.textContent = ''; resizeBtn.disabled = noAdmin; }
  };
}

// CapabilityAccessManager 膨胀专项体检一节单独异步加载（与还原点同口径）：
// 处置分流在宿主/引擎（未达修复构建只指路更新、不给按钮；已修仍大才给
// 强确认专项清理），前端只照分流结论摆文案和按钮，不自己判断构建号。
async function loadCamBox(noAdmin, ep) {
  const box = $('#camBox');
  if (!box) return;
  let cam;
  try { cam = await withTimeout(B.call('sys.getCamState'), 15000, L('检查权限记录日志','checking the permission log')); }
  catch (e) { box.innerHTML = `<div class="hint">${L('读取失败：','Failed to load: ')}${esc(e.message)}</div>`; return; }
  if (!box.isConnected) return;   // 同 loadShadowBox：过期续体收手
  if (!cam.available) {
    box.innerHTML = `<div class="hint">${L('读取失败','Failed to load')}${cam.errorText ? '：' + esc(cam.errorText) : ''}</div>`;
    return;
  }
  const buildRow = cam.buildText ? `<div class="pf-row"><span class="pf-drive">${L('系统构建','System build')}</span><span class="pf-cur">${esc(cam.buildText)}${cam.fixed === true ? L('（已含官方修复）',' (includes the official fix)') : cam.fixed === false ? L('（还没包含官方修复）',' (does not yet include the official fix)') : L('（是否含修复不在已知名单里）',' (not on the known list — can’t tell)')}</span></div>` : '';
  const sizeRow = `<div class="pf-row"><span class="pf-drive">${L('日志文件','Log file')}</span><span class="pf-cur">${cam.disposition === 'below' ? esc(cam.walText) + L('，量级正常',', a normal size') : L('已膨胀到 ','has grown to ') + esc(cam.walText)}</span></div>`;
  if (cam.disposition === 'below') {
    box.innerHTML = `<div class="pf-rows">${sizeRow}${buildRow}</div>
    <div class="hint">${L('这个日志文件现在没到 1 GB，是正常量级，不用管它。','This log file is under 1 GB right now — a normal size. Leave it alone.')}</div>`;
    return;
  }
  if (cam.disposition === 'needsUpdate') {
    box.innerHTML = `<div class="pf-rows">${sizeRow}${buildRow}</div>
    <div class="hint">${L('你这台的 Windows 构建还没包含官方修复：先去「设置 → Windows 更新」装上最新补丁并重启，系统会自己把这个文件清掉。现在手工删它也会再涨回来，所以这里不给清理按钮——先打补丁。','This PC’s Windows build does not yet include the official fix: install the latest updates in Settings → Windows Update and restart — Windows will clear the file itself. Deleting it by hand now would just let it grow back, so there is no cleanup button here — patch first.')}</div>`;
    return;
  }
  const readyHint = cam.fixed === true
    ? L('官方修复你这台已经有了，但这个文件还留着没清。可以走下面的专项清理：停掉 camsvc 服务，只删这一个日志文件（.db-wal），再把服务启回来。数据库本体（.db，权限记录都在里面）绝不碰。','Your PC already has the official fix, but this file was never cleared. Use the targeted cleanup below: stop the camsvc service, delete only this log file (.db-wal), then start the service again. The database itself (.db, where the permission records live) is never touched.')
    : L('你这台的构建不在已知名单里，说不清含没含修复；文件已经膨胀成这样，可以先走下面的专项清理腾出空间。要是删完又涨回来，说明修复补丁还没到你这台，先去「设置 → Windows 更新」打上最新补丁。专项清理只删日志文件（.db-wal），数据库本体（.db，权限记录都在里面）绝不碰。','This PC’s build is not on the known list, so it is unclear whether the fix is in; the file has grown this large, so run the targeted cleanup below to free space first. If it grows back after deletion, the fix has not reached this PC yet — install the latest updates in Settings → Windows Update. The targeted cleanup deletes only the log file (.db-wal); the database itself (.db, where permission records live) is never touched.');
  box.innerHTML = `<div class="pf-rows">${sizeRow}${buildRow}</div>
    <div class="hint">${readyHint}</div>
    <div class="set-row"><label></label>
      <button class="btn danger" id="camCleanBtn" ${noAdmin ? 'disabled' : ''}>${L('专项清理这个日志文件','Run targeted cleanup on this log file')}</button>
      <span class="progress-line" id="camProg"></span></div>
    ${noAdmin ? '<div class="hint">' + L('需要管理员权限：先用本页顶部的「以管理员身份重启」。','Needs administrator rights: use Restart as administrator at the top of this page first.') + '</div>' : ''}`;
  const btn = $('#camCleanBtn');
  if (btn) btn.onclick = async () => {
    const ok1 = await showModal({
      title: L('清理权限记录日志','Clean the permission log'), iconName: 'warn', danger: true, okText: L('继续','Continue'),
      body: `${L('将清理 CapabilityAccessManager.db-wal（现在 ','Will clean CapabilityAccessManager.db-wal (currently ')}${cam.walText}${L('）。\n\n做法：停掉 camsvc 服务 → 只删这一个 .db-wal 日志文件 → 重新启动服务。数据库本体（.db）和 .db-shm 绝不碰，应用的权限记录都在本体里，不会丢。\n\n动手前建议先给重要数据留个备份。另外有极少数个案反馈，做完这类处理后出现过「设置」页闪退或 Wi-Fi 列表异常——先重启电脑，一般能恢复；还不行就检查一下系统更新是否装全。',').\n\nMethod: stop the camsvc service → delete only this one .db-wal log file → restart the service. The database itself (.db) and .db-shm are never touched; app permission records live in the database and are not lost.\n\nBack up important data first. A few rare reports mention the Settings page crashing or Wi-Fi list glitches after this kind of cleanup — restart the PC first, which usually fixes it; if not, check that system updates are fully installed.')}`
    });
    if (!ok1) return;
    const ok2 = await showModal({
      title: L('再确认一次','Confirm once more'), iconName: 'warn', danger: true, okText: L('开始清理','Start cleanup'),
      body: `${L('最后确认：只删 CapabilityAccessManager.db-wal 这一个文件（','Final check: delete only the one file CapabilityAccessManager.db-wal (')}${cam.walText}${L('），不碰 .db 本体。操作会记入「历史」。继续吗？',') and never touch the .db database. The operation is logged in History. Continue?')}`
    });
    if (!ok2) return;
    const prog = $('#camProg'); prog.textContent = L('正在清理…','Cleaning…');
    btn.disabled = true;
    try { const r = await B.call('sys.camCleanup'); toast(r.message); if (epochAlive(ep)) renderSysSpace(); }
    catch (e) { if (epochAlive(ep)) await alertDlg(L('专项清理','Targeted cleanup'), e.message); prog.textContent = ''; btn.disabled = noAdmin; }
  };
}

// ---------------- 关于（v0.3.7.3） ----------------
// 版本、署名、更新记录、鸣谢集中放这一页（设置页的鸣谢全文随之退役到这里）。
// 外链（项目地址/检查更新）一律走宿主 app.openUrl → 系统默认浏览器打开。
// v0.3.8.2 起另有启动一次性轻量检查：有新版时本页按钮旁标「有新版」、
// 首页挂一行可关的提示；下载永远是点按钮去发布页手动完成，不自动下载。
const RELEASE_NOTES = [
  ['v0.3.11.0', '新增「一键反馈」：在「关于」页点开，不用注册 GitHub、不用开浏览器，就能把问题直接发到项目的问题区。发送前会把全部内容先给你看一遍——只有极清版本、Windows 版本、最近一次扫描/清理的汇总数字、诊断日志尾部（已去掉你的 Windows 用户名），外加你自愿填的一句话；你不亲手点「确认发送」，它一个字都不往外发，没有任何自动上传。发送经项目自己的中继转发，失败会明说原因、可以重试。规则仍是 199 条。', 'New: in-app feedback. From the About page you can now send a problem straight to the project’s issue tracker — no GitHub account, no browser. Before anything is sent you see the full content first: only the JiQing version, your Windows version, summary figures from the latest scan/cleanup, the tail of the diagnostic log (with your Windows user name removed), plus a line you may add yourself. Nothing leaves your PC until you press Send yourself; there is no automatic upload of any kind. Sending goes through the project’s own relay; if it fails, it says why in plain words and you can retry. Still 199 rules.'],
  ['v0.3.10.3', '这一版没动功能，就是给分发包减肥：随包字体从三件减到两件（去掉用得最少的那个字重），包从 18.3 MB 瘦到约 12.6 MB，下载快不少。界面上只有分析表头字的粗细跟其他标题看齐了；另外「已跳过」下面的注意提示行改回了橙色（徽标还是蓝灰）；新装第一次打开默认是「林露」浅色，老用户已存的配色不变。其他一切照旧。规则仍是 199 条。', 'No feature changes — this one puts the package on a diet: the bundled font drops from three weights to two (the least-used weight goes), shrinking the package from 18.3 MB to about 12.6 MB, so downloads are noticeably quicker. The only visible touches are the analysis table header now matching the weight of the other headings, and the note line under skipped items going back to orange (the badge stays slate blue). Fresh installs now open in the light Forest Dew scheme by default; saved colour choices are untouched. Everything else is unchanged. Still 199 rules.'],
  ['v0.3.10.2', '就一处小改：「已跳过 · 程序正在运行」的徽标换成蓝灰了——原先的实心橙太扎眼，现在是淡蓝灰底、深蓝灰粗字，下面的提示行也跟着换成蓝灰，跟整体配色顺多了。跟「需确认」（暖黄底）还是分得清，不会看混。其他一切不动。规则仍是 199 条。', 'One small change: the "Skipped · program is running" badge is now blue-grey — the solid orange was too loud, so it gets a pale blue-grey background with deep blue-grey bold text, and the note line under it follows suit, sitting much better with the overall palette. It still reads apart from "Needs confirmation" (warm yellow), so the two cannot be mixed up. Nothing else changes. Still 199 rules.'],
  ['v0.3.10.1', '小修一版，专治看串行：QQ 专项的四行现在各有各的颜色——缓存是蓝灰、聊天图片/视频是玫红、群图片/视频/文档是青绿、接收文件是紫色，标题和行首小竖条同色，扫一眼就分得清是哪一行，免得把个人聊天图片看成群文件误勾。聊天图片/视频给的是最醒目的玫红，因为它最不能误点。微信专项的缓存、聊天图片/视频、接收文件也同法同色。上一版的「已跳过」橙色徽标保留不动。规则仍是 199 条。', 'A small corrective release against look-alike rows: the four QQ rows now each carry their own colour — cache in slate blue-grey, chat images/videos in rose red, group images/videos/files in teal green, received files in violet — on both the title and a small bar at the left of the row, so each row is identifiable at a glance and personal chat images cannot be mistaken for group files and ticked by accident. Chat images/videos get the loudest colour, rose red, because they are the one row that must never be ticked by mistake. For WeChat, the cache, chat images/videos and received files use the same colours for the same meanings. The orange "Skipped" badge from the previous release stays as it was. Still 199 rules.'],
  ['v0.3.10.0', 'QQ群图片/视频/文档也能按日期清了：全部删除、仅删 30 天前（默认）、按月勾选，和着色器缓存同一套——只想清老群文件时不用再整包删。个人聊天图片和接收文件这次不动。「已跳过 · 程序正在运行」的徽标和提示行改成醒目的橙色，跟「需确认」一眼分得开，免得把同名的几行看串。配色新增四套（参考 Suwayomi 的预设主题）：雾蓝、薰衣草、林露、玫瑰金，原来的藏青保留。新装默认改为浅色；已经装过的，你存过的深浅选择一点不动。免责声明改口语版。规则仍是 199 条。', 'QQ group images/videos/files can now be cleaned by date — delete all, only files older than 30 days (default), or pick months — the same system as shader caches, so old group files no longer need an all-or-nothing wipe. Personal chat images and received files are not included this time. The "Skipped · program is running" badge and note are now a bold orange, clearly apart from "Needs confirmation", so look-alike rows are harder to mix up. Four new colour schemes adapted from Suwayomi presets: Suwayomi blue, Lavender, Forest Dew and Rosegold; Navy stays. Fresh installs now start in the light theme; if you already use JiQing, your saved light/dark choice is untouched. The disclaimer is reworded in plain language. Still 199 rules.'],
  ['v0.3.9.1', '修复「被遗忘的压缩包」误扫其他盘：这一项原先会把所有盘都扫一遍，多盘机器上既慢，又会把别的盘上的大压缩包也报出来（真机见过报到 800 多 GB）。现在只扫系统盘，其他盘一律不碰。规则仍是 199 条。', 'Fix: "Forgotten archives" used to sweep every drive — slow on multi-drive machines, and it reported big archives sitting on other drives (over 800 GB seen on a real machine). It now scans the system drive only and leaves the other drives alone. Still 199 rules.'],
  ['v0.3.9.0', '新增中英双语（设置里切换，切换后自动刷新）；着色器缓存可按三种方式清：全部删除、仅删 30 天前（默认）、按月勾选；新增「被遗忘的压缩包」只报告项（单个 ≥200 MB、半年没动过的压缩包/镜像，只报不删）；设置页保存按钮改底部常驻；清理报告改绿字；分析树文件夹图标修复（取不到原生图标时用黄色文件夹，不再双图叠加）。', 'Bilingual UI (switch in Settings, reloads automatically); shader cache can be cleaned three ways — delete all, only files older than 30 days (default), or pick months; new report-only item "Forgotten archives" (archives/images ≥ 200 MB untouched for six months — listed, never deleted); the settings save button now stays pinned at the bottom; the cleanup report is shown in green; folder icons in the analysis tree are fixed (yellow folder fallback, no more double images).'],
  ['v0.3.8.6', '隔离区能搬家了：在设置里改隔离区位置时，旧位置还有隔离文件会先问你——一起搬过去，还是只改位置不搬。搬的口径：同一个盘直接改名（瞬时）；跨盘逐个文件复制，再按隔离清单里记的哈希逐个校验，全对上了才删旧的、才切换；有一个对不上就整批停下、什么都不动、设置也不改。只改位置不搬的，旧文件留在旧位置，设置页和隔离区页会一直写明它们在哪，不会让你以为文件丢了。设置里另加了「恢复默认」按钮，一键把位置填回系统自动选的那个。搬迁全程有进度，搬的时候不能同时清理。规则仍是 198 条。', 'The quarantine can move house: when you change its location in Settings and the old location still holds quarantined files, you are asked first — move everything over, or just change the location. Moving: same drive = instant rename; across drives = copy file by file, verify each against the hashes in the quarantine manifest, and only then delete the old copies and switch; one mismatch stops the whole move and changes nothing. If you only change the location, old files stay put and both Settings and the Quarantine page keep saying where they are. Settings also gains a Restore default button for the location. Progress is shown throughout, and cleaning is blocked during a move. Still 198 rules.'],
  ['v0.3.8.5', '规则涨到 198 条：新增一批小众浏览器（2345/UC/搜狗/Arc/Helium/Zen 与 Floorp 等 Gecko 系）与 Electron 应用（Codex/Figma/Obsidian/Notion/Postman/Signal 等）的缓存，还有 Playwright/Puppeteer 等开发工具的下载缓存；微信直播版 OBS 的日志并入 OBS 那条。再加 4 条「只报告」：其他 AI 工具的模型目录、腾讯/优酷/爱奇艺的离线下载视频（读客户端自己的下载记录定位你自选的目录，只报大小）、下载目录里躺了 7 天以上的未完成残件、源码项目的构建产物（带 git 闸门：被 git 跟踪的一律不报）。更新检查换了通道：原先问的接口在部分网络下会被限流挡回（403），改走发布页的订阅源，提醒口径不变。顺手两件界面事：空间分析的「目录占用＋占用图」挪到最顶上，对账单紧随其后；目录与文件行换成资源管理器同款系统图标（文件夹就是黄色那个），取不到时回退原来的线条图标。', 'Rules grow to 198: caches for more niche browsers (2345/UC/Sogou/Arc/Helium/Zen, Floorp and other Gecko builds) and Electron apps (Codex/Figma/Obsidian/Notion/Postman/Signal), plus Playwright/Puppeteer download caches; WeChat Live OBS logs merge into the OBS rule. Four new report-only items: other AI tools’ model folders, Tencent/Youku/iQIYI offline downloads (located via each client’s own download records — size only), unfinished downloads sitting 7+ days, and build outputs in source projects (git gate: anything git-tracked is never reported). Update checks switch channels — the old API was rate-limited (403) on some networks, now the release feed is used; the notify-only policy is unchanged. Two UI touches: Space analysis puts folder usage + chart on top with the reconciliation right after; folders and files use Explorer-style system icons (yellow folder), falling back to the line icons.'],
  ['v0.3.8.4', '新增 7 条「只报告」规则（共 166 条），专盯录屏/录像在 C 盘的堆积：Steam 游戏录制、Xbox Game Bar 录像、AMD ReLive 录像、Bandicam 录像、英雄联盟回放与精彩集锦，再加一条全盘兜底——单个 ≥ 1 GB 的大视频文件单独报出来（专项规则已报过的目录不重复计）。录屏都是你的成果，所以这批只报大小、永不给删除入口，报告里写了各自的正道清法。起因是评论区有人发现光 Steam 录屏就占了 30 GB，自己还不知道。', 'Seven new report-only rules (166 total) targeting recordings piling up on C: Steam game recordings, Xbox Game Bar captures, AMD ReLive, Bandicam, League of Legends replays/highlights, plus a drive-wide catch-all reporting any single video file ≥ 1 GB (folders already covered are not double-counted). Recordings are your own work, so these only report size — never a delete entry — and each report names the proper way to clear it. Prompted by a commenter who found 30 GB of Steam recordings they didn’t know about.'],
];
function renderAbout() {
  const view = $('#view');
  const ver = (S.init && S.init.version) || '';
  view.innerHTML = `
  <div class="view-head"><h1>${L('关于','About')}</h1></div>
  <div class="about-grid">
  <div class="set-group about-group">
    <div class="about-name">${L('极清','JiQing')}</div>
    <div class="about-slogan">${L('简单型磁盘文件清理分析器','A simple disk cleanup & analysis tool')}</div>
    <div class="set-row"><label>${L('版本','Version')}</label><span>${L('极清 ','JiQing ')}${esc(ver)}</span></div>
    <div class="set-row"><label>${L('制作','Made by')}</label><span>${L('戏言玩家 与 Muse 好大儿 共同制作','Made by Xiyan Wanjia & Muse Haodaer')}</span></div>
    <div class="set-row"><label>${L('项目地址','Project')}</label><button class="link-btn" id="abRepo">github.com/xiyanwanjiaa/jiqing</button></div>
    <div class="set-row"><label>${L('检查更新','Check for updates')}</label><button class="btn small" id="abUpdate">${L('打开最新版发布页','Open the latest release page')}</button><span class="upd-mark" id="abUpdateMark" style="display:${S.update && S.update.hasUpdate ? '' : 'none'}">${L('有新版 ','New version ')}${esc((S.update && S.update.latestTag) || '')}</span><span class="hint" id="abUrlMsg">${L('点一下用浏览器打开最新版发布页；启动时程序会顺手查一次有没有新版，只提醒，不自动下载。','Click to open the latest release page in your browser; at startup the app checks once for a newer version — it only notifies, never downloads automatically.')}</span></div>
    <div class="set-row"><label>${L('问题反馈','Report a problem')}</label><button class="btn small" id="abFeedback">${L('一键反馈','Send feedback')}</button><span class="hint">${L('不用注册 GitHub、不用开浏览器：点开先看清会发送哪些内容，确认后在软件里直接发到项目的问题区。只在你亲手点发送时才联网。','No GitHub account, no browser needed: see exactly what will be sent first, then send it right from the app to the project’s issue tracker. It only goes online when you press Send yourself.')}</span></div>
    <div class="set-row"><label>${L('开源协议','License')}</label><span>${L('GPLv3（GNU 通用公共许可证第 3 版）','GPLv3 (GNU General Public License v3)')}</span></div>
    <div class="set-row"><label>${L('运行前置','Requirements')}</label><span class="hint">${L('需要 .NET 8 桌面运行时（框架依赖发布）；缺失时双击会有系统提示，照提示去微软官网装一次即可。','Requires the .NET 8 desktop runtime (framework-dependent build); if it is missing, Windows will prompt on launch — follow the prompt to install it once from Microsoft.')}</span></div>
  </div>
  <div class="set-group about-group"><h2>${L('使用前注意','Before you use it')}</h2>
    <div class="hint" style="line-height:1.75">${L('动手清理之前，先看清预览里列出的东西和你的勾选，确认都是你想清的，再点确认。','Before cleaning, read the preview list and your ticks carefully, make sure everything is what you intend to clean, then confirm.')}</div>
    <div class="hint" style="line-height:1.75">${L('重要数据请自己先备份好。','Back up important data yourself first.')}</div>
    <div class="hint" style="line-height:1.75">${L('在极清里删掉的文件会先进隔离区，默认保留 7 天，这期间可以原样恢复；隔离区到期自动清掉的、还有少数不经过隔离区直接删除的项目，删了就找不回来了。','Files deleted in JiQing go to quarantine first, kept 7 days by default and restorable as-is during that time; items auto-cleared when quarantine expires, and the few items deleted directly without quarantine, cannot be recovered.')}</div>
    <div class="hint" style="line-height:1.75">${L('改系统设置（比如页面文件、休眠、组件存储的 ResetBase）之前，把每一项的说明和代价看完再决定，有些改完是撤不回来的。','Before changing system settings (page file, hibernation, component-store ResetBase, etc.), read each item’s explanation and cost — some changes cannot be undone.')}</div>
    <div class="hint" style="line-height:1.75">${L('极清是免费分享的个人作品，没法保证每台电脑上都万无一失；用之前先看清说明，发现问题可以在 GitHub 反馈，我都会看。','Jiqing is a free personal project and can\'t be guaranteed to work perfectly on every PC. Please read the notes first — if you run into a problem, report it on GitHub and I\'ll take a look.')}</div>
  </div>
  <div class="set-group about-group about-notes"><h2>${L('更新记录','Release notes')}</h2>
    ${RELEASE_NOTES.map((r) => `<div class="rel-row"><span class="rel-ver">${esc(r[0])}</span><span class="rel-text">${esc(L(r[1], r[2]))}</span></div>`).join('')}
  </div>
  <div class="set-group about-group"><h2>${L('鸣谢','Credits')}</h2>
    <div class="hint" style="line-height:1.75">${L('部分清理规则的路径参考了肥鱼清理、winapp2、BleachBit 等公开资料，均经交叉核对后收录；规则的取舍、分档与安全边界由极清自定，代码与规则组织为原创。另感谢外部 AI 交叉验证对 v0.3.4.6 规则修订的贡献。','Some cleanup-rule paths reference public sources such as Feiyu Cleanup, winapp2 and BleachBit, cross-checked before inclusion; rule selection, tiering and safety boundaries are JiQing’s own, and the code and rule organisation are original. Thanks also to external AI cross-checking that contributed to the v0.3.4.6 rule revisions.')}</div>
  </div>
  </div>`;
  const open = async (url) => {
    const msg = $('#abUrlMsg');
    try {
      const r = await B.call('app.openUrl', { url });
      if (r && r.ok === false && msg) msg.textContent = r.message;
    } catch (e) { if (msg) msg.textContent = L('没能打开浏览器：','Could not open the browser: ') + ((e && e.message) || e); }
  };
  const repo = $('#abRepo'); if (repo) repo.onclick = () => open('https://github.com/xiyanwanjiaa/jiqing');
  const upd = $('#abUpdate'); if (upd) upd.onclick = () => open('https://github.com/xiyanwanjiaa/jiqing/releases/latest');
  const fb = $('#abFeedback'); if (fb) fb.onclick = () => openFeedback();
}

// 一键反馈弹窗（v0.3.11.0）：点开先看全「将要发送的全部内容」→ 可选填
// 一句话（填了预览实时跟着变）→ 亲手点发送。失败在弹窗内明示并可重试，
// 绝不静默关窗假装成功。发送走 feedback.send → 宿主 FeedbackService →
// 中继 Worker → GitHub Issue；成功给出 Issue 地址（走 app.openUrl）。
function openFeedback() {
  const root = $('#modalRoot');
  root.innerHTML = `
  <div class="modal-mask">
  <div class="modal wide">
  <div class="modal-h">${esc(L('一键反馈', 'Send feedback'))}</div>
  <div class="modal-b plain">
  <div style="color:var(--muted);margin-bottom:7px">${esc(L('下面就是将要发送的全部内容，先看清再发。发送后会出现在项目的 GitHub 问题区，作者会看。', 'Everything that will be sent is shown below — read it first. It will appear in the project’s GitHub issues, where the author will see it.'))}</div>
  <textarea id="fbNote" class="fb-note" maxlength="500" placeholder="${esc(L('想补充一句：哪里不对、你当时在做什么（可不填）', 'Add a line if you like: what went wrong, what you were doing (optional)'))}"></textarea>
  <div class="fb-sec">${esc(L('将要发送的内容', 'What will be sent'))}</div>
  <pre class="fb-preview" id="fbPreview">${esc(L('正在组装…', 'Preparing…'))}</pre>
  <div class="fb-err" id="fbErr" style="display:none"></div>
  </div>
  <div class="modal-f">
  <button class="btn" data-act="cancel">${esc(L('取消', 'Cancel'))}</button>
  <button class="btn primary" data-act="send">${esc(L('确认发送', 'Send'))}</button>
  </div>
  </div>
  </div>`;
  const noteEl = $('#fbNote', root);
  const prevEl = $('#fbPreview', root);
  const errEl = $('#fbErr', root);
  const sendBtn = $('[data-act="send"]', root);
  const close = () => { root.innerHTML = ''; };
  $('[data-act="cancel"]', root).onclick = close;
  $('.modal-mask', root).addEventListener('mousedown', (e) => { if (e.target.classList.contains('modal-mask')) close(); });

  // 预览：进弹窗先组装一次；改了补充句就重新组装，保证所见即所发。
  let previewSeq = 0;
  const refreshPreview = async () => {
    const seq = ++previewSeq;
    try {
      const r = await B.call('feedback.preview', { note: noteEl.value });
      if (seq !== previewSeq || !document.body.contains(prevEl)) return;
      prevEl.textContent = (r && r.body) || '';
    } catch (e) {
      if (seq !== previewSeq) return;
      prevEl.textContent = L('组装失败：', 'Could not prepare the preview: ') + ((e && e.message) || e);
    }
  };
  let debounce = null;
  noteEl.addEventListener('input', () => { clearTimeout(debounce); debounce = setTimeout(refreshPreview, 400); });
  refreshPreview();

  sendBtn.onclick = async () => {
    errEl.style.display = 'none';
    sendBtn.disabled = true;
    sendBtn.textContent = L('发送中…', 'Sending…');
    try {
      const r = await B.call('feedback.send', { note: noteEl.value });
      if (r && r.ok) {
        // 成功态留在弹窗里明示，给出 Issue 地址（点开走 app.openUrl 白名单）
        root.innerHTML = `
  <div class="modal-mask">
  <div class="modal">
  <div class="modal-h">${esc(L('反馈已发送', 'Feedback sent'))}</div>
  <div class="modal-b">${esc(L('谢谢，已经发到项目的问题区了，作者会看。', 'Thanks — it has been posted to the project’s issue tracker, and the author will see it.'))}</div>
  <div class="modal-f">
  ${r.issueUrl ? `<button class="btn" data-act="open">${esc(L('打开这条反馈', 'Open this feedback'))}</button>` : ''}
  <button class="btn primary" data-act="ok">${esc(L('知道了', 'Got it'))}</button>
  </div>
  </div>
  </div>`;
        $('[data-act="ok"]', root).onclick = close;
        const openBtn = $('[data-act="open"]', root);
        if (openBtn) openBtn.onclick = async () => { try { await B.call('app.openUrl', { url: r.issueUrl }); } catch (_) {} };
        return;
      }
      // 后端回的失败（ok=false）：把人话错误亮在弹窗里，可直接重试
      errEl.textContent = (r && r.error) || L('发送失败，可以重试。', 'Sending failed — you can retry.');
      errEl.style.display = '';
    } catch (e) {
      errEl.textContent = ((e && e.message) || L('发送失败，可以重试。', 'Sending failed — you can retry.'));
      errEl.style.display = '';
    }
    sendBtn.disabled = false;
    sendBtn.textContent = L('重试发送', 'Retry sending');
  };
}

// ---------------- 启动 ----------------
// 初始化失败（包括桥接请求超时挂死）一律落到主区错误态＋重试，永不许再出现
// 「外壳正常、主区空白、日志干净」的哑火——v0.2.0 的 app.init 永不落定就是这么
// 把整个首页吞掉的（宿主侧根因已在 v0.2.0.3 修复，这里是前端侧的第二道防线）。
function applyStaticLang() {
  if (window.LANG !== 'en') return;
  const nav = { home: 'Home', analysis: 'Space analysis', sysspace: 'System space', residue: 'Leftover finder', clinic: 'Can’t-delete clinic', quarantine: 'Quarantine', history: 'History', settings: 'Settings', about: 'About' };
  $$('#nav .nav-item').forEach((b) => {
    const t = nav[b.dataset.view];
    if (!t) return;
    Array.from(b.childNodes).forEach((nd) => { if (nd.nodeType === 3 && nd.textContent.trim()) nd.textContent = t; });
  });
  const sl = $('.sb-slogan'); if (sl) sl.textContent = 'A simple disk cleanup & analysis tool';
  const sg = $('.sb-sign'); if (sg) sg.textContent = 'Made by Xiyan Wanjia & Muse Haodaer';
  const sn = $('.sb-name'); if (sn) sn.textContent = 'JiQing';
  const tn = $('.tb-name'); if (tn) tn.textContent = 'JiQing';
  const bm = $('#btnMin'); if (bm) bm.title = 'Minimize';
  const bc = $('#btnClose'); if (bc) bc.title = 'Close';
}
let shellInited = false;
async function boot() {
  if (!shellInited) { shellInited = true; initShell(); }
  try {
    S.init = await withTimeout(B.call('app.init'), 15000, L('连接程序后端','connecting to the app backend'));
    window.LANG = (S.init && S.init.language) || 'zh';
    applyStaticLang();
    // 更新提醒状态（v0.3.8.2）：init 先给一份快照（多半还没查到），查到后靠
    // 更新推送事件刷新——同一份宿主缓存，不额外发请求。
    S.update = S.init.update || null;
    // 盘符同步清单（v0.3.7.6）：宿主随 init 给的逻辑盘符＋默认项，挂到
    // window 上供空间分析页进页同步直填——不依赖任何异步桥接往返。
    window.SysInitDrives = { drives: S.init.drives || [], defaultDrive: S.init.defaultDrive || null };
    S.theme = {
      family: S.init.themeFamily || 'forestdew',
      mode: S.init.themeMode || (S.init.darkTheme ? 'dark' : 'light'),
      systemDark: !!S.init.systemDark
    };
    applyTheme();
    $('#tbVer').textContent = 'v' + S.init.version;
    $('#sbVer').textContent = L('极清 ','JiQing ') + 'v' + S.init.version;
    setMaxIcon(S.init.isMaximized);
    renderAdmin();
    if (S.init.launchedElevated) toast(L('已以管理员身份启动。','Started as administrator.'));
  } catch (e) {
    viewErrorState(L('界面没能连上程序后端','The UI could not reach the app backend'), e, boot);
    return;
  }
  renderHome();
}
window.addEventListener('DOMContentLoaded', boot);
