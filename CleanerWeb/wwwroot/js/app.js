// 极清前端外壳 + 首页/极.后悔箱/历史/设置。分析页在 analysis.js。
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
// 密码输入框（v0.3.16.0，极.后悔箱密码锁专用）：promptDlg 的密码版——
// type=password 不回显，errText 非空时在框下红字显示（输错重试时把宿主
// 的明确报错带回来，不做惩罚性锁定，取消＝resolve(null)）。
function passwordDlg(title, label, errText) {
  return new Promise((resolve) => {
    const root = $('#modalRoot');
    root.innerHTML = `
      <div class="modal-mask">
        <div class="modal">
          <div class="modal-h">${icon('warn')}${esc(title)}</div>
          <div class="modal-b plain"><div style="color:var(--muted);margin-bottom:7px">${esc(label)}</div>
            <input type="password" id="pwdInput" autocomplete="off">
            ${errText ? `<div style="color:var(--danger);margin-top:7px">${esc(errText)}</div>` : ''}</div>
          <div class="modal-f">
            <button class="btn" data-act="cancel">${L('取消','Cancel')}</button>
            <button class="btn primary" data-act="ok">${L('确定','OK')}</button>
          </div>
        </div>
      </div>`;
    const input = $('#pwdInput', root);
    input.focus();
    const close = (v) => { root.innerHTML = ''; resolve(v); };
    $('[data-act="cancel"]', root).onclick = () => close(null);
    $('[data-act="ok"]', root).onclick = () => close(input.value);
    input.addEventListener('keydown', (e) => { if (e.key === 'Enter') close(input.value); if (e.key === 'Escape') close(null); });
    $('.modal-mask', root).addEventListener('mousedown', (e) => { if (e.target.classList.contains('modal-mask')) close(null); });
  });
}
// 受锁动作的统一过闸（v0.3.16.0）：锁没开（Q_LOCK=false）直通；开了先
// 问密码、随动作一起发给宿主校验。输错不锁死：把宿主报错带回输入框
// 再问一次；用户取消＝返回 null，调用方收手不执行。解锁只活在本次
// 调用里，不留任何免输状态。
let Q_LOCK = false;
async function qLockedCall(method, params) {
  if (!Q_LOCK) return B.call(method, params);
  let err = '';
  for (;;) {
    const pwd = await passwordDlg(L('极.后悔箱密码锁', 'Ji Regret Box password lock'), L('极.后悔箱密码锁已开启：彻底删除、恢复和改极.后悔箱设置要先输密码。输错了不会锁死，再试就行。', 'The Ji Regret Box password lock is on: permanent deletion, restore and changing Ji Regret Box settings need the password first. A wrong try never locks you out — just try again.'), err);
    if (pwd == null) return null;
    try { return await B.call(method, { ...params, password: pwd }); }
    catch (e) {
      if (e.message && (e.message.indexOf('密码不对') >= 0 || e.message.indexOf('Wrong password') >= 0)) { err = e.message; continue; }
      throw e;
    }
  }
}
// 多选对话框（v0.3.8.6）：buttons = [{id, text, primary?, danger?}]，点哪个
// resolve 哪个 id；点遮罩/关不掉（没有右上角叉）一律 resolve(null) 当取消。
// showModal 只有确定/取消两键，极.后悔箱改址这种「搬 / 不搬 / 取消」三选走这里。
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
  // 账号可勾选（v0.3.29.0）：acctSel {ruleId:[names]} 只存子集选择
  // （没存＝全部账号），会话内有效、不持久化；首页与专清共用一份
  // （规则 Id 两页不重叠）。重扫后 pruneAcctSel 把对不上的名字清掉。
  acctSel: {},
  scanning: false, cleaning: false, view: 'home', report: null,
  theme: { family: 'forestdew', mode: 'light', systemDark: false },
  // 内置 AI（v0.3.0）：ai＝配置状态；uf＝用户文件区数据，ufChecked＝本次勾选，
  // ufText＝AI 讲解原文（解锁后保留展示，看着讲解挑文件）
  ai: null, uf: null, ufChecked: new Set(), ufText: '',
  // 残留识别（v0.3.4）：res＝最近一次扫描结果，resChecked＝本次勾选，
  // resText＝AI 讲解原文；解锁口径与用户文件区一致（讲解成功才解锁、关软件失效）
  res: null, resChecked: new Set(), resText: '', resScanning: false, resSending: false, ufSending: false,
  clinicBusy: false, migrating: false,
  // QQ/微信专清页（v0.3.19.0）：与首页完全分开的一套状态——chatSections 是
  // 宿主下发的三区卡片（QQ/仅报告/微信），chatCards 是三区拍平（绑定与
  // 查找用），chatChecked 是本页勾选，chatReport 是本页最近一次清理报告。
  chatSections: null, chatCards: [], chatChecked: new Set(), chatScanning: false, chatReport: null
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
// 小极（v0.3.13.0）：五态都是真动画 WebP（透明底、无缝循环），动作由素材
// 本体承担，CSS 位移动画已撤（无 mascotFloat/mascotSway）。纯展示、锁死
// 不可交互、图下无名签（CSS 已 pointer-events:none，这里只管换图）。
// 五态（v0.3.15.3 起，优先级从高到低）：清理刚完成=剪刀手停 4 秒；
// 空间分析运行中=戴耳机听歌（xiaoji-music.webp）；扫描/清理中=抱大枕头
// （素材文件名仍叫 xiaoji-broom.webp，内容是抱大枕头）；在「历史」页=
// 揉眼打哈欠（xiaoji-rubeye.webp）；空闲=抱鱼摸鱼。页面态最弱：干活时
// 不被它抢，离开历史页由 switchView 调 mascotSync 自动回落。
// 状态源：完成态看 mascotDoneUntil；分析态只认 AnalysisView.isAnalyzing
// （空间分析页自己的运行信号，绝不拿全盘扫描冒充）；页面态看 S.view；
// 扫描完成不触发剪刀手。干活态是全应用同一个信号源（v0.3.15.3 盘齐）：
// S.scanning（首页扫描）/ S.cleaning（清理，首页与专清共用同一执行段）/
// S.chatScanning（专清扫描，v0.3.19.0 接入）/ S.resScanning（残留
// 扫描）/ S.resSending（残留送清理的收集）/ S.ufSending（用户文件送清理
// 的收集）/ S.clinicBusy（会诊与移入极.后悔箱）/ S.migrating（极.后悔箱搬迁），
// 每个成员都在自己的置真/置假点顺手调 mascotSync，不另立状态机。
let mascotDoneUntil = 0;
['img/xiaoji-broom.webp', 'img/xiaoji-peace.webp', 'img/xiaoji-music.webp', 'img/xiaoji-rubeye.webp'].forEach((u) => { const i = new Image(); i.src = u; });
function mascotSync() {
  const box = $('.sb-mascot'); if (!box) return;
  const img = $('img', box); if (!img) return;
  const busy = !!(S.scanning || S.cleaning || S.chatScanning || S.resScanning || S.resSending || S.ufSending || S.clinicBusy || S.migrating);
  box.classList.toggle('busy', busy);
  const analyzing = !!(window.AnalysisView && AnalysisView.isAnalyzing && AnalysisView.isAnalyzing());
  const want = Date.now() < mascotDoneUntil ? 'img/xiaoji-peace.webp'
    : analyzing ? 'img/xiaoji-music.webp'
    : busy ? 'img/xiaoji-broom.webp'
    : S.view === 'history' ? 'img/xiaoji-rubeye.webp'
    : 'img/xiaoji.webp';
  if (!img.src.endsWith(want)) img.src = want;
}
function mascotCleanDone() {
  mascotDoneUntil = Date.now() + 4000;
  mascotSync();
  setTimeout(mascotSync, 4200);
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
  const enteringChat = v === 'chatclean' && S.view !== 'chatclean';
  S.view = v;
  _viewEpoch++;
  mascotSync();   // 页面态（历史页揉眼）随切页进出（v0.3.15.3）
  const viewEl = $('#view');
  if (viewEl) viewEl.classList.remove('fill');   // 分析页的整高填充模式由它自己进页时加，离页必撤
  $$('#nav .nav-item').forEach((b) => b.classList.toggle('active', b.dataset.view === v));
  // 切页面包屑（v0.3.7.3）：开始/完成两行落宿主诊断日志。再冻死时：有开始
  // 没完成＝冻在那一页的渲染或桥接里；两行齐全＝冻因在切页之外。
  if (window.B && B.stage) B.stage(`[切页] 开始 ${v}`);
  const t0 = performance.now();
  const run = () => {
    if (v === 'home') return renderHome();
    if (v === 'chatclean') return renderChatClean();
    if (v === 'analysis') return window.AnalysisView.render();
    if (v === 'sysspace') return renderSysSpace();
    if (v === 'residue') return renderResidue();
    if (v === 'clinic') return renderClinic();
    if (v === 'Ji Regret Box') return renderQuarantine();
    if (v === 'history') return renderHistory();
    if (v === 'settings') return renderSettings();
    if (v === 'about') return renderAbout();
    if (v === 'guide') return renderGuide();
  };
  // 各页内部已有自己的数据错误态；这里兜住渲染期未预期的抛错，统一落错误态＋上报，
  // 不许任何一页因为数据形态意外而静默空白。
  Promise.resolve().then(run).then(() => {
    if (S.view === v && window.B && B.stage) B.stage(`[切页] 完成 ${v} ${Math.round(performance.now() - t0)}ms`);
    // 专清页进页说明（v0.3.22.0）：只在「从别的页切进来」时查一次，
    // 页内重渲（扫描/清理后）不重复弹；弹不弹由宿主存的已读标记决定。
    if (enteringChat && S.view === 'chatclean') maybeShowChatIntro();
  }).catch((e) => { if (S.view === v) viewErrorState(L('这一页没能打开','This page could not open'), e, () => switchView(v)); });
}

// 使用说明跳转（v0.3.23.0 改判）：说明独立成页（照极播使用教程的
// 形制），入口只留关于页一处（用户 14:42 亲定：设置页一点不留）。
function gotoGuide() { switchView('guide'); }

// 纯文本地址的复制钮（v0.3.22.0）：鸣谢来源地址用。地址特意不做热链
// （防误触跳浏览器），点复制走宿主剪贴板、自己粘贴。
function bindCopyBtns(root) {
  $$('.copy-btn', root).forEach((b) => {
    b.onclick = async () => {
      try { await B.call('clipboard.setText', { text: b.dataset.copy || '' }); toast(L('已复制。','Copied.')); }
      catch (e) { toast((e && e.message) || e); }
    };
  });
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
  pruneAcctSel(S.cards);
}
function allRows() { return S.cards.flatMap((c) => c.rows.map((r) => ({ card: c, row: r }))); }
// 「不删除」模式（v0.3.24.0 第四种模式）：选了它的一项整项跳过——
// 不计入已选合计、确认弹窗不出现、清理执行不带它。过滤点就放在选择集
// 这一个源头，首页/专清的选择栏计数、合计、四步确认、直删预判、执行
// 载荷全部从这里取数，口径天然一致。
function rowModeNone(row) { return !!(row && row.shader && shaderSelFor(row) && shaderSelFor(row).mode === 'none'); }
function selectedRows() { return allRows().filter((x) => x.row.canCheck && S.checked.has(x.row.ruleId) && !rowModeNone(x.row) && !rowAcctEmpty(x.row)).map((x) => x.row); }
function chatAllRows() { return S.chatCards.flatMap((c) => c.rows.map((r) => ({ card: c, row: r }))); }
function chatSelectedRows() { return chatAllRows().filter((x) => x.row.canCheck && S.chatChecked.has(x.row.ruleId) && !rowModeNone(x.row) && !rowAcctEmpty(x.row)).map((x) => x.row); }
// 跨页找一行（v0.3.19.0）：日期三模式的控件在首页与专清页共用同一套绑定，
// 查行时两边的卡片都要找——专清页上改模式若只查首页行，会拿默认值把
// 用户刚选的月份冲掉。
function findRowAnywhere(ruleId) {
  return allRows().concat(chatAllRows()).map((x) => x.row).find((r) => r.ruleId === ruleId) || null;
}
// 三模式改动后刷新当前页（首页刷首页、专清页刷专清页）。
function refreshCurrentCards() {
  if (S.view === 'chatclean') refreshChatCardsAndBar(); else refreshCardsAndBar();
}
function shaderSelFor(row) {
  if (!row || !row.shader) return null;
  const st = S.shaderSel[row.ruleId];
  if (st) return st;
  // 上次选定的模式（宿主持久化，v0.3.18.0）：有存档先按存档播种
  if (row.shader.savedMode) return { mode: row.shader.savedMode, months: row.shader.savedMonths || [] };
  const b = row.shader.buckets || [];
  return { mode: 'age30', months: b.slice(1).map((x) => x.key) };
}
function persistShaderSel(id) {
  const st = S.shaderSel[id];
  if (!st) return;
  B.call('rules.setShaderMode', { ruleId: id, mode: st.mode, months: st.months || [] }).catch(() => {});
}
// 模式/月份操作 → 专清选择登记（v0.3.27.0 修复，真机定案）：以前在专清页
// 切模式、勾月份只写 shaderSel（显示口径）与持久化，从不写 chatChecked
// （选择口径）——头部数字跟着勾选变，已选栏与清理执行却不认，勾了等于
// 白勾（用户实证：群视频勾中月份头部 4.25 GB 不在已选里，已选栏的
// 5.83 GB 其实是另一项一档默认勾选的微信缓存）。自本版起把两条轴接通：
// 专清页的行在按月模式下有至少一个月勾中 → 自动登记进已选集合；按月
// 模式下月份全部取消（0 个）→ 自动移出。切到全部删除/仅删 30 天前不
// 动成员（沿既有整项选择语义，不新增分叉）；「不删除」仍由 rowModeNone
// 在取数源头过滤（v0.3.24.0 口径不动）。成员判定只认 chatCards 里的行，
// 首页行不在其中，这条通道天然不碰首页。执行口径一律不动：已选栏、
// 确认弹窗、直删预判、执行载荷仍旧只认 chatSelectedRows()。
function syncChatCheckedFromShader(id) {
  const x = chatAllRows().find((e) => e.row.ruleId === id);
  if (!x || !x.row.canCheck || !x.row.shader) return;
  const st = S.shaderSel[id];
  if (!st || st.mode !== 'months') return;
  if ((st.months || []).length > 0) S.chatChecked.add(id); else S.chatChecked.delete(id);
}
// ---------------- 账号可勾选（v0.3.29.0） ----------------
// 每张卡可按账号勾选、只清勾中的号（用户亲定）：入口是卡面行上的
// 青绿填充圆角按钮「选择账号」，点开弹窗逐个勾；每个账号一个固定
// 颜色（按账号名 hash 取色板，同一账号在所有行/卡/弹窗里同色），
// 展示 chips 与勾选状态都跟着颜色走；卡面常驻「已选择」行写明选了
// 哪几个号、合计多大。状态 S.acctSel 只存子集（没存＝全部），会话
// 内有效不持久化。合计口径：shaderEff 纳入账号过滤——子集时按选中
// 账号在当前四模式下的子集量求和（宿主按账号下发 Age30/月份桶，
// 精确交集不估算），空选＝0 且该行不进已选（rowAcctEmpty 在选择集
// 源头过滤，与「不删除」同级）；已选栏/确认弹窗/直删预判/执行载荷
// 全部从 shaderEff 与 selectedRows 取数，天然跟随。
function acctSelFor(row) {
  // null＝全部账号（没选过/全选/单账号行不开放选择）；否则选中名数组（可为空选）
  if (!row || !row.accounts || row.accounts.length <= 1) return null;
  const sel = S.acctSel ? S.acctSel[row.ruleId] : undefined;
  if (!sel) return null;
  const names = row.accounts.map((a) => a.name);
  const cur = sel.filter((n) => names.includes(n));
  return cur.length === names.length ? null : cur;
}
function rowAcctEmpty(row) { const s = acctSelFor(row); return s !== null && s.length === 0; }
// 账号固定色：名字 hash → 8 色色板（--acct-0..7，深浅两套值在
// app.css 明暗基础块里）。同一账号跨行/跨卡/弹窗同色，认色认号。
function acctColor(name) {
  let h = 5381;
  const s = String(name == null ? '' : name);
  for (let i = 0; i < s.length; i++) h = ((h << 5) + h + s.charCodeAt(i)) >>> 0;
  return `var(--acct-${h % 8})`;
}
// 单个账号在当前四模式下的量：非四模式行就是账号总量；四模式行按
// 宿主下发的该账号 Age30/月份桶算，与整行 shader 口径逐项对齐。
function acctEff(row, a) {
  if (!row.shader) return { bytes: a.bytes || 0, count: a.count || 0 };
  const st = shaderSelFor(row);
  if (st.mode === 'none') return { bytes: 0, count: 0 };
  if (st.mode === 'all') return { bytes: a.bytes || 0, count: a.count || 0 };
  if (st.mode === 'months') {
    let bytes = 0, count = 0;
    (a.buckets || []).forEach((b) => { if (st.months.includes(b.key)) { bytes += b.bytes; count += b.count; } });
    return { bytes, count };
  }
  return { bytes: a.age30Bytes || 0, count: a.age30Count || 0 };
}
// 重扫后修剪账号选择：只动本次这套卡片里的行（首页/专清各修各的，
// 不许串账）；账号没了/只剩一个/选择已对不上（全失效或变成全选）
// 一律撤回「全部」——选择是会话态，宁可回到整行口径也不留幽灵子集。
function pruneAcctSel(cards) {
  if (!S.acctSel) return;
  (cards || []).forEach((c) => (c.rows || []).forEach((r) => {
    if (!(r.ruleId in S.acctSel)) return;
    if (!r.accounts || r.accounts.length <= 1) { delete S.acctSel[r.ruleId]; return; }
    const names = r.accounts.map((a) => a.name);
    const cur = (S.acctSel[r.ruleId] || []).filter((n) => names.includes(n));
    if (!cur.length || cur.length === names.length) delete S.acctSel[r.ruleId];
    else S.acctSel[r.ruleId] = cur;
  }));
}
// 整行量（不做账号过滤）：四模式按模式算、其余整行总量。账号全选
// 时的合计走这里——含无账号归属的文件，与宿主全选原样清理一致。
function rowEffAll(row) {
  if (!row || !row.shader) return { bytes: row ? row.totalSize : 0, count: row ? row.fileCount : 0 };
  const st = shaderSelFor(row);
  const sh = row.shader;
  if (st.mode === 'none') return { bytes: 0, count: 0 };
  if (st.mode === 'all') return { bytes: sh.totalBytes, count: sh.totalCount };
  if (st.mode === 'months') {
    let bytes = 0, count = 0;
    (sh.buckets || []).forEach((x) => { if (st.months.includes(x.key)) { bytes += x.bytes; count += x.count; } });
    return { bytes, count };
  }
  return { bytes: sh.age30Bytes, count: sh.age30Count };
}
function shaderEff(row) {
  const sel = acctSelFor(row);
  if (sel === null) return rowEffAll(row);
  // 子集（含空选）：只算选中账号在当前模式下的量；无归属文件不计，
  // 与宿主 FilterByAccounts 子集口径一致（宁可少删）。
  let bytes = 0, count = 0;
  (row.accounts || []).forEach((a) => {
    if (!sel.includes(a.name)) return;
    const e = acctEff(row, a);
    bytes += e.bytes; count += e.count;
  });
  return { bytes, count };
}
// 四模式控件拆两半（v0.3.22.0 拆分，v0.3.24.0 补第四种「不删除」）：
// 模式下拉原本挂在行尾左下角（账号行下面），离它影响的大小/文件数
// 老远——拆开后下拉进第一行（行名之后、徽标与大小之前，与它影响的
// 数字贴在一起），按月 chips 仍留在行尾整行展开。cardHtml 是首页与
// 专清页共用的同一渲染，下拉位置两页同口径变更（首页着色器缓存卡
// 同步）。按月展开区 v0.3.24.0 起带「全选/取消全选」两个按钮，只作用
// 于当前展开的这一项的月份集合（用户 15:51 亲点）。
function shaderSelHtml(r) {
  const st = shaderSelFor(r);
  return `<select class="sh-mode" data-shader-mode="${esc(r.ruleId)}"><option value="age30" ${st.mode === 'age30' ? 'selected' : ''}>${L('仅删 30 天前','Only files older than 30 days')}</option><option value="all" ${st.mode === 'all' ? 'selected' : ''}>${L('全部删除','Delete all')}</option><option value="months" ${st.mode === 'months' ? 'selected' : ''}>${L('按月清理','Clean by month')}</option><option value="none" ${st.mode === 'none' ? 'selected' : ''}>${L('不删除','Do not delete')}</option></select>`;
}
function shaderMonthsHtml(r) {
  const st = shaderSelFor(r);
  if (st.mode !== 'months') return '';
  const sh = r.shader;
  return `<div class="shader-ctl"><div class="shader-months">${(sh.buckets || []).map((b) => { const on = st.months.includes(b.key); return `<label class="${on ? 'on' : ''}"><input type="checkbox" data-shader-month="${esc(r.ruleId)}" value="${esc(b.key)}" ${on ? 'checked' : ''}> ${esc(b.label)} · ${esc(b.sizeText)}</label>`; }).join('')}</div><div class="shader-months-ops"><button class="btn small" data-shader-months-all="${esc(r.ruleId)}">${L('全选','Select all')}</button><button class="btn small" data-shader-months-none="${esc(r.ruleId)}">${L('取消全选','Select none')}</button></div></div>`;
}
function bindShaderCtls(root) {
  $$('.shader-ctl', root || document).forEach((el) => el.addEventListener('click', (e) => e.stopPropagation()));
  $$('select[data-shader-mode]', root || document).forEach((sel) => {
    sel.addEventListener('click', (e) => e.stopPropagation());
    sel.onchange = () => {
      const row = findRowAnywhere(sel.dataset.shaderMode);
      const cur = row ? shaderSelFor(row) : { mode: 'age30', months: [] };
      S.shaderSel[sel.dataset.shaderMode] = { mode: sel.value, months: cur.months || [] };
      persistShaderSel(sel.dataset.shaderMode);
      syncChatCheckedFromShader(sel.dataset.shaderMode);
      refreshCurrentCards();
    };
  });
  $$('input[data-shader-month]', root || document).forEach((cb) => {
    cb.onchange = () => {
      const id = cb.dataset.shaderMonth;
      const row = findRowAnywhere(id);
      const cur = row ? shaderSelFor(row) : { mode: 'months', months: [] };
      const months = new Set(cur.months || []);
      if (cb.checked) months.add(cb.value); else months.delete(cb.value);
      S.shaderSel[id] = { mode: 'months', months: [...months] };
      persistShaderSel(id);
      syncChatCheckedFromShader(id);
      refreshCurrentCards();
    };
  });
  // 月份全选/取消全选（v0.3.24.0）：只动当前这一项的月份集合——全选＝
  // 该项全部月份桶，取消全选＝空集（按月模式没选月份＝不清，引擎口径）。
  const bindMonthsBulk = (selAttr, pick) => {
    $$('button[' + selAttr + ']', root || document).forEach((btn) => {
      btn.addEventListener('click', (e) => e.stopPropagation());
      btn.onclick = () => {
        const id = btn.getAttribute(selAttr);
        const row = findRowAnywhere(id);
        if (!row || !row.shader) return;
        const keys = (row.shader.buckets || []).map((b) => b.key);
        S.shaderSel[id] = { mode: 'months', months: pick ? keys : [] };
        persistShaderSel(id);
        syncChatCheckedFromShader(id);
        refreshCurrentCards();
      };
    });
  };
  bindMonthsBulk('data-shader-months-all', true);
  bindMonthsBulk('data-shader-months-none', false);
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
      <div class="hero-promise">${icon('shield')}<span>${L('只清缓存、临时文件和卸载残留；照片、文档、下载和聊天记录不在清理范围。','Only caches, temp files and uninstall leftovers are cleaned; photos, documents, downloads and chat records are out of scope.')}</span></div>
      <div class="meta-line">${esc(h.lastCleanText)} · ${esc(h.quarantineText)}</div>
    </div>
    <div class="hero-actions">
      <button class="btn primary" id="btnScan">${icon('scan')}${S.scanning ? L('扫描中…','Scanning…') : L('开始扫描','Start scan')}</button>
      <button class="btn" id="btnScanCancel" style="${S.scanning ? '' : 'display:none'}">${L('取消扫描','Cancel scan')}</button>
      <div class="progress-line" id="scanProg"></div>
    </div>
  </div>`;
  html += censusPanelHtml();
  if (h.warnings && h.warnings.length)
    html += `<div class="warn-list">${h.warnings.map((w) => `<div class="warn-item${isSkipSummaryWarn(w) ? ' skipwarn' : (isProcWarn(w) ? ' proc' : '')}">${icon('warn')}${esc(w)}</div>`).join('')}</div>`;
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
    ${(r.lines || []).map((l) => `<div class="r-line${isProcWarn(l) ? ' proc' : ''}">${esc(l)}</div>`).join('')}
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
    h += '<div class="ai-note">' + L('AI 只给建议，不替你删任何东西；清理仍走上面的勾选与确认流程。','The AI only advises — it never deletes; cleanup still follows the tick-and-confirm flow above.') + '</div>';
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
        ? L('一键只读盘点：大文件夹、大文件、临时/缓存/下载/回收站逐项量；结果连同问法一起发给 AI 解读','One-click read-only inventory: big folders, big files, temp/cache/downloads/recycle bin measured item by item; the results go to the AI with the analysis brief')
        : L('一键只读盘点（只统计路径和大小，不读文件内容）；没配 AI 时导出成询问包文件，丢给任何 AI 问','One-click read-only inventory (paths and sizes only, never file contents); with no AI configured, export the results as a question pack for any AI')}</div></div>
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
      body.innerHTML = `<div class="ai-text">${esc(r.text)}</div><div class="ai-note">${L('AI 只给建议，不替你删任何东西；要清理回上面的卡片勾选、按确认流程走。','The AI only advises — it never deletes; to clean, go back to the cards above and follow the confirm flow.')}</div>`;
    } else {
      const redact = !(S.ai && S.ai.redact === false);
      const r = await B.call('ai.censusExport', { redact });
      if (r.saved) body.innerHTML = `<div class="ai-note">${L('询问包已导出到：','Question pack exported to: ')}${esc(r.path)}${L('<br>把文件发给任何 AI（或粘贴内容过去），它会先给汇总、再给明细。文件里只有路径和大小，没有文件内容。','<br>Send this file to any AI (or paste its contents) — it answers with a summary first, then details. Only paths and sizes inside, no file contents.')}</div>`;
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
    ${ai.verdictText ? `<div class="ai-verdict ${verdictCls(ai.verdictLevel)}">${esc(ai.verdictText)}</div>` : ''}
    <div class="ai-text">${esc(ai.text)}</div>
    <div class="ai-note">${L('AI 只提供建议，不会替你删任何东西。','The AI only advises — it never deletes anything.')}</div>`;
}

// ---------------- 用户文件区（v0.3.0） ----------------
// 用户定版逻辑：无 AI 不出现；有 AI 时先讲解、看完才解锁本次勾选（关软件
// 失效）；勾选后也只是送进普通清理列表，照常确认＋极.后悔箱。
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
      <div class="ai-note">${L('已解锁（关掉软件就失效）：勾选后送去清理，再在上面列表里勾「手动选择（来自用户文件）」按普通流程清——先进极.后悔箱，可还原。','Unlocked (closing the app locks it again): tick items, send them to cleanup, then tick “Manual selection (from user files)” in the list above and clean as usual — Ji Regret Box first, restorable.')}</div>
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
// 解锁后才可勾选，送去清理照常走确认＋极.后悔箱。解锁两条路并存（v0.3.4.4
// 用户裁决）：AI 照经验规则库讲清后解锁，或手动解锁（平话确认认下风险）；
// 都是按次的，重新扫描/关软件后回到锁定。看不懂清单时还有「导出给 AI
// 分析」：把残留清单存成文件丢给任意 AI 讲（在装清单不进报告）。
// v0.3.4.4 起整块从首页搬到左侧导航的独立页「残留识别」，首页只管扫描清理。
// ---------------- 删不掉会诊（v0.3.8） ----------------
// 输入一个删不掉的路径：宿主查占用（Restart Manager）与所有者，引擎判
// 类别给分级处置。处置动作只有「移入极.后悔箱」一个，走既有安全模型；
// 强杀进程、夺权改 ACL 这类事只给指引、极清不代劳。
function renderClinic() {
  const ep = viewEpoch();
  const view = $('#view');
  view.innerHTML = `<div class="ai-panel">
    <div class="ai-head">${icon('shield')}<div class="ai-titles"><div class="ai-title">${L('删不掉会诊','Can’t-delete clinic')}</div>
      <div class="ai-sub">${L('文件删不掉，先别找强删工具。填进路径，极清查清是程序占着、资源管理器抓着、服务锁着还是旧账户权限问题，再按类型给办法。','Can’t delete a file? Don’t reach for a force-delete tool. Enter a path and JiQing checks whether a program, Explorer, a service or old-account permissions are holding it, then gives the remedy for that type.')}</div></div></div>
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
    S.clinicBusy = true;
    mascotSync();
    try {
      const d = await B.call('clinic.diagnose', { path });
      if (!epochAlive(ep)) return;
      box.innerHTML = `
        <div class="uf-folder"><div class="uf-fhead"><span class="uf-label">${esc(d.title)}</span><span class="uf-root">${esc(d.path)}</span></div>
          <div class="ai-note" style="margin-top:6px">${esc(d.explanation)}</div>
          ${d.lockers && d.lockers.length ? `<div class="ai-note" style="margin-top:4px">${L('查到的占用进程：','Locking processes found: ')}${d.lockers.map(esc).join('、')}</div>` : ''}
          <div style="margin-top:8px">${(d.steps || []).map((s, i) => `<div class="ai-note">${i + 1}. ${esc(s)}</div>`).join('')}</div>
          ${d.canTryQuarantine ? `<div class="ai-actions"><button class="btn primary" id="clinicQuarantine">${L('移入极.后悔箱试试','Try moving to Ji Regret Box')}</button><span class="ai-note" id="clinicQState"></span></div>` : ''}
        </div>`;
      const qb = $('#clinicQuarantine');
      if (qb) qb.onclick = async () => {
        const days = (S.home && S.home.retentionDays) || 7;
        const ok = await showModal({
          title: L('移入极.后悔箱','Move to Ji Regret Box'), iconName: 'warn', okText: L('移入极.后悔箱','Move to Ji Regret Box'),
          body: `${L('将试着把这一项移入极.后悔箱（保留 ','Will try to move this item into Ji Regret Box (kept for ')}${days}${L(' 天，期间能在「极.后悔箱」页还原）。\n\n还被程序占着可能移不动——Windows 不让动打开中的文件，先按会诊步骤放开占用再来。继续吗？',' days, restorable from the Ji Regret Box page).\n\nIf a program still holds it, the move may fail — Windows refuses to move open files. Release the lock per the steps above and retry. Continue?')}`
        });
        if (!ok) return;
        const st = $('#clinicQState'); if (st) st.textContent = L('正在移动…','Moving…');
        qb.disabled = true;
        S.clinicBusy = true;
        mascotSync();
        try {
          const r = await B.call('clinic.quarantine', { path: d.path });
          if (st) st.textContent = '';
          await alertDlg(L('移入极.后悔箱','Move to Ji Regret Box'), r.message);
        } catch (e) { if (st) st.textContent = ''; await alertDlg(L('移入极.后悔箱','Move to Ji Regret Box'), e.message); }
        finally { qb.disabled = false; S.clinicBusy = false; mascotSync(); }
      };
    } catch (e) {
      if (epochAlive(ep)) { box.innerHTML = `<div class="ai-err">${esc(e.message)}</div>`; }
    } finally {
      S.clinicBusy = false;
      mascotSync();
    }
  };
}

function renderResidue() {
  const ep = viewEpoch();
  const view = $('#view');
  view.innerHTML = residueHtml();
  const brs = $('#btnResScan'); if (brs) brs.onclick = doResidueScan;
  const brc = $('#btnResScanCancel'); if (brc) brc.onclick = () => { B.call('residue.cancel').catch(() => {}); };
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
      <div class="ai-sub">${L('把数据文件夹逐个跟在装软件对一遍：认得出归属的只报大的；系统本体、组件不碰；认不出的就是疑似残留——先报告不动手，AI 讲清了你再决定。','Each data folder is matched against your installed apps: owned ones are listed only when large; Windows itself and system components are never touched; unrecognised ones are suspected leftovers — reported first, never touched, and the AI explains them before you decide.')}</div></div>
      <button class="btn small" id="btnResScan">${S.resScanning ? L('扫描中…','Scanning…') : L('扫描残留','Scan for leftovers')}</button>
      <button class="btn small" id="btnResScanCancel" style="${S.resScanning ? '' : 'display:none'}">${L('取消','Cancel')}</button>
    </div>
    <div class="ai-body" id="resBody" style="display:none"></div>
  </div>`;
}
async function doResidueScan() {
  const ep = viewEpoch();
  const body = $('#resBody');
  if (!body || S.resScanning) return;
  S.resScanning = true;
  mascotSync();
  const btn = $('#btnResScan'); if (btn) { btn.disabled = true; btn.textContent = L('扫描中…','Scanning…'); }
  // 取消钮发起当场显示（v0.3.25.0 补齐）：残留扫描的宿主令牌一直都在，
  // 缺的是桥上的 residue.cancel 臂与这个按钮——本版两头补上。按钮
  // 常驻 DOM、非扫描时隐藏，与首页/专清同一修法。
  const rcx = $('#btnResScanCancel'); if (rcx) rcx.style.display = '';
  body.style.display = '';
  body.innerHTML = '<div class="ai-note" id="resProg">' + L('正在逐个认亲…','Matching owners one by one…') + '</div>';
  try {
    const res = await B.call('residue.scan');
    S.res = res;
    S.resChecked = new Set();
    S.resText = '';
    if (epochAlive(ep)) paintResidue();
  } catch (e) {
    if (epochAlive(ep)) {
      // 用户主动取消不是出错：给中性说明，不摆红色错误框（与扫描页
      // 「已取消不弹错」同口径）。
      if (e.message === L('已取消。', 'Cancelled.')) body.innerHTML = '<div class="ai-note">' + L('已取消扫描。想看时再点「重新扫描残留」。', 'Scan cancelled. Use “Rescan for leftovers” whenever you want another look.') + '</div>';
      else body.innerHTML = `<div class="ai-err">${esc(e.message)}</div>`;
    }
  } finally {
    S.resScanning = false;
    mascotSync();
    if (btn) { btn.disabled = false; btn.textContent = L('重新扫描残留','Rescan for leftovers'); }
    const rcx2 = $('#btnResScanCancel'); if (rcx2) rcx2.style.display = 'none';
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
  h += `<div class="ai-actions"><button class="btn" id="btnResExport">${icon('export')}${L('导出给 AI 分析','Export for AI analysis')}</button><span class="ai-note">${L('看不懂这些文件夹名？把清单存成文件，丢给任意 AI 逐个讲清——报告里只有残留文件夹，不含你装了哪些软件、更不含个人文件。','Don’t recognise these folder names? Save the list to a file and let any AI explain each one — the report holds only leftover folders, never your installed list or personal files.')}</span></div>`;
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
        ? `<div class="ai-note">${L('先让 AI 把疑似残留讲一遍，听完这次运行期间才能勾选；不想用 AI，也可手动解锁、自己确认风险。','Let the AI explain the suspected leftovers first — then you can tick items for this run; or unlock manually and accept the risk yourself.')}</div>
          <div class="ai-actions"><button class="btn primary" id="btnResExplain">${L('让 AI 先讲一遍','Let the AI explain first')}</button><button class="btn" id="btnResManualUnlock">${L('手动解锁（不用 AI）','Unlock manually (no AI)')}</button><span class="ai-note" id="resExplainState"></span></div>
          ${S.resText ? `<div class="ai-text">${esc(S.resText)}</div>` : ''}`
        : `<div class="ai-note">${L('没配 AI 也能动：点「手动解锁」确认一次风险就能勾选。想先听讲解，去「设置 → AI 分析」配好 AI 再回来。','No AI needed: click Unlock manually and confirm the risk once to tick items. Want an explanation first? Set up AI in Settings → AI analysis and come back.')}</div>
          <div class="ai-actions"><button class="btn primary" id="btnResManualUnlock">${L('手动解锁（不用 AI）','Unlock manually (no AI)')}</button></div>`;
    } else {
      const viaNote = r.unlockVia === 'manual'
        ? L('已手动解锁（关掉软件或重新扫描就失效，下次要重新解锁）','Unlocked manually (closing the app or rescanning locks it again)')
        : L('已解锁（关掉软件就失效，下次要重新听讲解）','Unlocked (closing the app locks it again — explanation needed next time)');
      h += `${S.resText ? `<div class="ai-text">${esc(S.resText)}</div>` : ''}
        <div class="ai-note">${viaNote}${L('：勾选后送去清理，再回首页勾「手动选择（来自残留识别）」按普通流程清——先进极.后悔箱，可还原。',': tick items and send them to cleanup, then on Home tick “Manual selection (from leftover finder)” and clean as usual — Ji Regret Box first, restorable.')}</div>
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
// （认错可能、丢设置/存档、先进极.后悔箱可还原），确认了才调宿主解锁；解锁后
// 的勾选与送清流程与 AI 讲解解锁完全一致。
async function doResidueManualUnlock() {
  const days = (S.home && S.home.retentionDays) || 7;
  const ok = await showModal({
    title: L('手动解锁','Unlock manually'), iconName: 'warn', okText: L('确认解锁','Unlock'), cancelText: L('再想想','Not now'),
    body: `${L('这些文件夹极清认不出主人：可能是卸载残留，也可能是在装软件的数据，认错也有可能。\n\n解锁后就能勾选送去清理。删错了，可能让某个软件丢设置、丢存档。\n\n清理时文件先进极.后悔箱，保留 ','JiQing cannot find an owner for these folders: uninstall leftovers, or data of an installed app — it can be wrong.\n\nAfter unlocking you can tick them and send them to cleanup. Deleting the wrong one may cost an app its settings or saves.\n\nCleaned files go to Ji Regret Box first, kept for ')}${days}${L(' 天，期间随时能还原。确认要手动解锁吗？',' days and restorable at any time. Unlock manually?')}`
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
    body: `${L('将生成一份残留报告：疑似残留逐个列出（名称、数据区、大小、文件数），有主和系统组件只写总数。\n\n你装了哪些软件不会写进报告——在装清单只在本机认亲用。发给 AI 前先自己检查一遍。','Will generate a leftover report: suspected leftovers listed one by one (name, data area, size, file count); owned and system components appear as totals only.\n\nWhat you have installed is NOT in the report — the installed list is only used for local matching. Check the contents yourself before sending.')}`
  });
  if (!ok) return;
  try {
    const exp = await B.call('residue.export', { redact });
    if (exp.saved) await showModal({
      title: L('报告已导出，拿去问 AI','Report exported — ask an AI'), iconName: 'export', okText: L('知道了','Got it'), cancelText: L('关闭','Close'),
      body: `${L('报告已存到：\n','Report saved to:\n')}${exp.path}${L('\n\n怎么用（文件开头已经写好了问法，直接发就行）：\n1. 打开常用的 AI（ChatGPT、DeepSeek、豆包等）；\n2. 把文件发给它（发不了文件就打开、全选复制、粘贴过去）；\n3. 它会逐个告诉你：这些文件夹是什么、原来是哪个软件的、删了有什么代价。','\n\nHow to use it (the question is written at the top of the file — just send it):\n1. Open your usual AI (ChatGPT, DeepSeek, Doubao, …);\n2. Send it the file (or open it, select all, copy and paste);\n3. It will explain each folder: what it is, which app it belonged to, and what deleting it costs.')}`
    });
  } catch (e) { toast(e.message); }
}
async function doResidueSend() {
  if (S.resSending) return; // 收集进行中不许重入：两趟全树收集叠加是假死放大器
  const paths = [...S.resChecked];
  if (!paths.length) { toast(L('先勾选要清理的残留。','Tick the leftovers to clean first.')); return; }
  const ok = await showModal({
    title: L('送去清理','Send to cleanup'), iconName: 'warn', okText: L('送去清理','Send to cleanup'),
    body: `${L('将把勾选的 ','Will send the ticked ')}${paths.length}${L(' 个疑似残留送到首页清理列表（这一步不删任何东西）。\n\n送完自动跳到首页，之后勾「手动选择（来自残留识别）」点清理，照常确认、先进极.后悔箱。继续吗？',' suspected leftover(s) to the Home cleanup list (nothing is deleted at this step).\n\nYou are taken to Home afterwards; tick “Manual selection (from leftover finder)” and clean as usual — confirm, Ji Regret Box first. Continue?')}`
  });
  if (!ok) return;
  // 收集走后台线程（v0.3.7.1 假死修复）：大文件夹要逐个量文件，可能等一会儿，
  // 期间界面照常能动，进度显示在按钮旁，可随时取消。
  S.resSending = true;
  mascotSync();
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
    mascotSync();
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
    body: `${L('将把勾选的 ','Will send the ticked ')}${paths.length}${L(' 项送到上面的清理列表（这一步不删任何东西）。\n\n之后勾「手动选择（来自用户文件）」点清理，照常确认、先进极.后悔箱。继续吗？',' item(s) to the cleanup list above (nothing is deleted at this step).\n\nThen tick “Manual selection (from user files)” and clean as usual — confirm, Ji Regret Box first. Continue?')}`
  });
  if (!ok) return;
  S.ufSending = true;
  mascotSync();
  try {
    const sd = await B.call('userfiles.sendToClean', { paths });
    toast(`${L('已送去清理（共 ','Sent to cleanup (')}${sd.count}${L(' 个文件），在上面的列表里勾选后清理。',' file(s) in total) — tick it in the list above to clean.')}`);
    const last = await B.call('scan.getLast');
    if (last.hasScan) setCards(last.cards);
    S.ufChecked.clear();
    refreshCardsAndBar();
    window.scrollTo({ top: 0, behavior: 'smooth' });
  } catch (e) { toast(e.message); }
  finally { S.ufSending = false; mascotSync(); }
}

function cardsHtml() {
  if (!S.cards.length)
    return `<div class="empty"><div class="big">${L('还没有扫描结果','No scan results yet')}</div>${L('点「开始扫描」后，这里会按类别列出能清的东西，每项都写清大小和代价。','After you click Start scan, cleanable items are listed here by category, each with its size and cost.')}</div>`;
  const visible = S.cards.filter((c) => c.visible);
  const normal = visible.filter((c) => !c.foldClean);
  const clean = visible.filter((c) => c.foldClean);
  let html = '<div class="cards">' + normal.map((c) => cardHtml(c)).join('') + '</div>';
  if (clean.length) {
    html += `<div class="fold-head" id="foldHead">${icon('chev')}<span>${L('已干净 · ','All clean · ')}${clean.length}${L(' 项（点开看看）',' item(s) — click to look')}</span></div>
      <div class="cards" id="foldCards" style="display:none">${clean.map((c) => cardHtml(c)).join('')}</div>`;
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
  'qq.cache': 'slate', 'qq.chat.images': 'alert', 'qq.chat.videos': 'alert', 'qq.thumbnails': 'slate', 'qq.group.images': 'teal', 'qq.group.videos': 'teal', 'qq.group.files': 'violet', 'qq.files': 'violet', 'qq.msgbackup': 'violet', 'qq.databases': 'slate',
  'wechat.cache': 'slate', 'wechat.chat.images': 'alert', 'wechat.chat.videos': 'alert', 'wechat.files': 'violet'
};
// 专清媒体行类型（v0.3.23.0，用户 14:44 真机亲点）：图片行与视频行
// 同卡成对出现，旧 RULE_ACCENT 同对同色（私聊图片/视频都 alert、群
// 图片/视频都 teal），只剩行名能分、容易看混误勾。媒体行改按类型强
// 区分：行首类型标（图片/视频，不同底色）＋左侧竖条改类型色；媒体行
// 不再走 RULE_ACCENT 身份色（取舍：类型优先于逐行身份，见 CSS 处）。
const MEDIA_KIND = {
  'qq.chat.images': 'img', 'qq.group.images': 'img', 'qq.nt.images': 'img', 'wechat.chat.images': 'img',
  'qq.chat.videos': 'vid', 'qq.group.videos': 'vid', 'qq.nt.videos': 'vid', 'wechat.chat.videos': 'vid'
};
// 进程运行提示识别（v0.3.28.1）：凡「进程在跑、这一项要跳过」的人话行
// 一律标红——.28 只红了专清的跳过徽标与卡面大字，卡面那行「注意：…」
// 本身还是灰字（用户真机截图实证），首页同类行也没红。本版按宿主固定
// 句式识别（扫描提示／旧版本目录跳过／清理报告注记／首页汇总，中英
// 各一份），各渲染处统一加 proc 类走红字；不认规则 ID，改名不失效。
function isProcWarn(w) {
  if (!w) return false;
  return /^进程 .+ 正在运行/.test(w)
    || /正在运行，其旧版本目录已跳过/.test(w)
    || / is running; its old-version folders were skipped/.test(w)
    || /正在运行，本项已跳过/.test(w)
    || / is running; this item was skipped/.test(w)
    || /因为对应程序正在运行被跳过了/.test(w)
    || /were skipped because their programs are running/.test(w);
}
// 首页汇总跳过条（v0.3.28.4，用户亲点改黄）：「有 N 项因为对应程序正在
// 运行被跳过了（关掉程序后重新扫描就能清）」是汇总提醒、不是单项警告，
// 在首页汇总区走黄色警示系（.skipwarn），不再跟单条提示一起标红；卡面、
// 明细与清理报告里的单条进程提示仍按 .28.1 口径走红字，两处别混。
function isSkipSummaryWarn(w) {
  if (!w) return false;
  return /因为对应程序正在运行被跳过了/.test(w)
    || /were skipped because their programs are running/.test(w);
}
// 账号色标 chip（v0.3.29.0，选中态 v0.3.29.1 加强）：选中＝账号色
// 实心填充＋✓（CSS .acct-chip），没被选中的变灰（off，灰描边灰字、
// 无 ✓），选没选一眼分清。卡级汇总与行级共用同一形制，颜色都走
// acctColor（同一账号全卡同色）。
function acctChipHtml(a, sizeText, on) {
  return `<span class="acct-chip${on ? '' : ' off'}" style="--acct-c:${acctColor(a.name)}">${on ? '<span class="acct-check">✓</span>' : ''}<span class="acct-dot"></span><span class="acct-chip-name">${esc(a.name)}</span><span class="acct-chip-size">${esc(sizeText)}</span></span>`;
}
// 行级账号区（v0.3.29.0，替掉旧的一行灰字「按账号：…」）：多账号
// 行摆彩色 chips（大小按当前四模式算，与已选择合计同源）；可勾选
// 行另有青绿填充圆角按钮「选择账号」（对标使用说明入口的 btn
// primary，看得见点得着，点开再选）＋常驻「已选择」行——选了哪
// 几个号（名字带各自颜色）、合计多大，一眼可见。仅报告行只摆
// chips 出数，不给按钮、不给已选择行（没有删除入口就不装能选）。
function acctRowHtml(r) {
  if (!r.accounts || r.accounts.length <= 1) return '';
  const sel = acctSelFor(r);
  const chips = r.accounts.map((a) => acctChipHtml(a, fmtBytes(acctEff(r, a).bytes), sel === null || sel.includes(a.name))).join('');
  if (!r.canCheck) return `<span class="acct-row"><span class="acct-chips">${chips}</span></span>`;
  const eff = shaderEff(r);
  const selLine = sel === null
    ? `${L('已选择全部 ', 'Selected: all ')}${r.accounts.length}${L(' 个账号 · 合计 ', ' accounts · total ')}<b>${fmtBytes(eff.bytes)}</b>`
    : sel.length === 0
      ? `${L('已选择：无 · 合计 ', 'Selected: none · total ')}<b>${fmtBytes(0)}</b>${L('（这一项不会清理）', ' (this item will not be cleaned)')}`
      : `${L('已选择：', 'Selected: ')}${sel.map((n) => `<b style="color:${acctColor(n)}">${esc(n)}</b>`).join(L('、', ', '))}${L(' · 合计 ', ' · total ')}<b>${fmtBytes(eff.bytes)}</b>`;
  return `<span class="acct-row"><button class="btn primary acct-btn" data-acct="${esc(r.ruleId)}">${L('选择账号', 'Choose accounts')}</button><span class="acct-chips">${chips}</span></span><span class="acct-sel-line">${selLine}</span>`;
}
function cardHtml(c, set) {
  // 入口加固（v0.3.22.0 P0 热修）：chk 只认带 .has 的集合对象，其余
  // 一律回落 S.checked。病根实录：cardsHtml 曾用 map(cardHtml) 直传，
  // Array.map 把下标当第二参灌进来——下标 0 falsy 蒙混过关，下标 ≥1
  // 时 chk 是数字、chk.has 必炸，首页扫描后整页打不开（v0.3.21.0
  // 真机实锤）。两处 map 已改箭头包裹，这里再堵死同类再犯。
  const chk = (set && typeof set.has === 'function') ? set : S.checked;
  // C1（v0.3.23.0）：回落防崩成立，但「传了参却不是集合」正是误传下标
  // 的签名——静默回落会把症状从崩页变成勾选串账、更难察觉。只对这一
  // 种回落记一条前端日志（不传参是首页的正常路径，不记，免噪音）。
  if (set !== undefined && !(set && typeof set.has === 'function')) {
    try { if (window.B && B.logError) B.logError('cardHtml', new Error('chk 第二参不是集合，已回落 S.checked（疑似误传下标）')); } catch (_) {}
  }
  const checkable = c.rows.some((r) => r.canCheck);
  const allChecked = checkable && c.rows.filter((r) => r.canCheck).every((r) => chk.has(r.ruleId));
  const rowsHtml = c.rows.filter((r) => r.hasContent).map((r) => { const mk = MEDIA_KIND[r.ruleId]; return `
    <div class="crow wrap${r.skipped ? ' skipped' : ''}${r.shader ? ' has-mode' : ''}"${mk ? ` data-mtype="${mk}"` : (RULE_ACCENT[r.ruleId] ? ` data-acc="${RULE_ACCENT[r.ruleId]}"` : '')}>
      ${mk ? `<span class="mtag ${mk}">${mk === 'img' ? L('图片', 'Images') : L('视频', 'Videos')}</span>` : ''}<span class="r-name">${esc(r.name)}</span>${r.shader ? shaderSelHtml(r) : ''}${r.skipped ? `<span class="badge skip">${esc(r.skipText || L('已跳过', 'Skipped'))}</span>` : badge(r.tier)}
      <span class="r-size">${r.skipped ? '' : ((r.shader || acctSelFor(r) !== null) ? esc(fmtBytes(shaderEff(r).bytes)) + ' · ' + shaderEff(r).count + ' ' + L('个文件','file(s)') : esc(r.sizeText))}</span>
      <button class="link-btn" data-detail="${esc(r.ruleId)}">${icon('detail')}${L('明细','Details')}</button>
      ${r.note ? `<span class="r-note">${esc(r.note)}</span>` : ''}
      ${(r.warnings || []).map((w) => `<span class="r-note${isProcWarn(w) ? ' proc' : ''}">${L('注意：','Note: ')}${esc(w)}</span>`).join('')}
      ${acctRowHtml(r)}
      ${r.shader ? shaderMonthsHtml(r) : ''}
    </div>`; }).join('');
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
    ${(c.accounts && c.accounts.length > 1) ? `<div class="card-accts">${c.accounts.map((a) => acctChipHtml(a, a.sizeText, true)).join('')}</div>` : ''}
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
// 卡片绑定（首页与专清页共用同一实现，v0.3.19.0 泛化）：操作哪套卡片、
// 哪套勾选、刷新哪一页由参数决定——两页的卡片长相与点击语义必须一致，
// 不许各写一份漂移。bindCards 是首页的既有入口，签名不变。
function bindCards(view) { bindCardsIn(view, S.cards, S.checked, refreshCardsAndBar); }
function bindCardsIn(view, cards, checked, refresh) {
  $$('.card', view).forEach((cardEl) => {
    cardEl.addEventListener('click', (e) => {
      if (e.target.closest('[data-detail]')) return;
      if (e.target.closest('[data-acct]')) return;
      const c = cards.find((x) => x.id === +cardEl.dataset.card);
      if (!c) return;
      const checkable = c.rows.filter((r) => r.canCheck);
      if (!checkable.length) return;
      const all = checkable.every((r) => checked.has(r.ruleId));
      checkable.forEach((r) => all ? checked.delete(r.ruleId) : checked.add(r.ruleId));
      refresh();
    });
  });
  $$('[data-detail]', view).forEach((b) => b.onclick = (e) => { e.stopPropagation(); showDetail(b.dataset.detail); });
  // 「选择账号」按钮（v0.3.29.0）：首页与专清共用同一绑定——操作
  // 哪套卡片/勾选/刷新由 bindCardsIn 的参数决定，弹窗确认后把该行
  // 登记进本页已选（空选则移出），与按月勾选登记同一口径。
  $$('[data-acct]', view).forEach((b) => b.onclick = (e) => {
    e.stopPropagation();
    const row = cards.flatMap((c) => c.rows).find((r) => r.ruleId === b.dataset.acct);
    if (row) openAcctDlg(row, checked, refresh);
  });
  const fh = $('#foldHead', view);
  if (fh) fh.onclick = () => {
    const fc = $('#foldCards', view);
    const open = fc.style.display !== 'none';
    fc.style.display = open ? 'none' : '';
    fh.classList.toggle('open', !open);
  };
}
// 账号选择弹窗（v0.3.29.0）：每账号一行——固定色标（左色条＋色点
// ＋彩色名＋勾选框跟着账号色走）、大小按当前四模式算；全选/取消
// 全选；底部实时合计（全选时按整行量、含无归属文件，与卡面已选择
// 行同口径）。确认才落账：子集存 S.acctSel、全选撤存（＝全部）；
// 选了至少一个号就把该行登记进本页已选，空选自动取消该行勾选。
// 取消/点遮罩不改任何状态。
function openAcctDlg(row, checked, refresh) {
  const root = $('#modalRoot');
  if (!root || !row || !row.accounts || row.accounts.length <= 1) return;
  const names = row.accounts.map((a) => a.name);
  const cur0 = acctSelFor(row);
  const cur = new Set(cur0 === null ? names : cur0);
  const sumHtml = () => {
    let eff;
    if (cur.size === names.length) eff = rowEffAll(row);
    else {
      eff = { bytes: 0, count: 0 };
      row.accounts.forEach((a) => {
        if (!cur.has(a.name)) return;
        const e = acctEff(row, a);
        eff.bytes += e.bytes; eff.count += e.count;
      });
    }
    return `${L('已选 ', 'Selected ')}<b>${cur.size}</b>${L(' 个账号 · 合计 ', ' account(s) · total ')}<b>${fmtBytes(eff.bytes)}</b>${cur.size === 0 ? L('（这一项不会清理）', ' (this item will not be cleaned)') : ''}`;
  };
  root.innerHTML = `
    <div class="modal-mask">
      <div class="modal">
        <div class="modal-h">${esc(L('选择账号', 'Choose accounts'))} · ${esc(row.name)}</div>
        <div class="modal-b plain">
          <div style="color:var(--muted);margin-bottom:10px">${L('勾哪几个号就只清哪几个号，没勾的账号不动。', 'Only the ticked accounts are cleaned; unticked accounts are left alone.')}${row.shader ? L('大小按当前清理模式算。', ' Sizes follow the current clean mode.') : ''}</div>
          <div class="acct-list">${row.accounts.map((a) => { const e = acctEff(row, a); return `
            <label class="acct-opt${cur.has(a.name) ? ' on' : ''}" style="--acct-c:${acctColor(a.name)}">
              <input type="checkbox" data-acct-opt="${esc(a.name)}" ${cur.has(a.name) ? 'checked' : ''}>
              <span class="acct-dot"></span>
              <span class="acct-opt-name">${esc(a.name)}</span>
              <span class="acct-opt-size">${fmtBytes(e.bytes)} · ${e.count} ${L('个文件', 'file(s)')}</span>
            </label>`; }).join('')}
          </div>
          <div class="acct-ops">
            <button class="btn small" data-acct-all>${L('全选', 'Select all')}</button>
            <button class="btn small" data-acct-none>${L('取消全选', 'Select none')}</button>
            <span class="acct-sum" id="acctSum">${sumHtml()}</span>
          </div>
        </div>
        <div class="modal-f">
          <button class="btn" data-act="cancel">${L('取消', 'Cancel')}</button>
          <button class="btn primary" data-act="ok">${L('确定', 'OK')}</button>
        </div>
      </div>
    </div>`;
  const close = () => { root.innerHTML = ''; };
  const sync = () => {
    $$('[data-acct-opt]', root).forEach((cb) => {
      cb.checked = cur.has(cb.dataset.acctOpt);
      const lab = cb.closest('.acct-opt');
      if (lab) lab.classList.toggle('on', cb.checked);
    });
    const s = $('#acctSum', root);
    if (s) s.innerHTML = sumHtml();
  };
  $$('[data-acct-opt]', root).forEach((cb) => {
    cb.onchange = () => {
      if (cb.checked) cur.add(cb.dataset.acctOpt); else cur.delete(cb.dataset.acctOpt);
      sync();
    };
  });
  $('[data-acct-all]', root).onclick = () => { names.forEach((n) => cur.add(n)); sync(); };
  $('[data-acct-none]', root).onclick = () => { cur.clear(); sync(); };
  $('[data-act="cancel"]', root).onclick = close;
  $('.modal-mask', root).addEventListener('mousedown', (e) => { if (e.target.classList.contains('modal-mask')) close(); });
  $('[data-act="ok"]', root).onclick = () => {
    if (cur.size === names.length) delete S.acctSel[row.ruleId];
    else S.acctSel[row.ruleId] = names.filter((n) => cur.has(n));
    if (cur.size > 0) checked.add(row.ruleId); else checked.delete(row.ruleId);
    close();
    refresh();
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
  mascotSync();
  const btn = $('#btnScan'); if (btn) { btn.disabled = true; btn.innerHTML = icon('scan') + L('扫描中…','Scanning…'); }
  // 取消钮必须在发起当场亮出来（v0.3.25.0 真机定案）：旧版按钮只活在
  // 渲染模板的「渲染时正扫描」分支里，而 doScan 只就地改字不重渲染，
  // 按钮永远进不了 DOM——指南承诺了、用户却没看到取消。现在按钮常驻
  // DOM（非扫描时 display:none），发起即显示；进度推送只改 #scanProg
  // 文案，不会把它冲掉；收尾 renderHome 按 S.scanning=false 恢复隐藏。
  const bcx = $('#btnScanCancel'); if (bcx) bcx.style.display = '';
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
    mascotSync();
    if (S.view === 'home') renderHome();
  }
}
B.on('scan.progress', (d) => { const p = $('#scanProg'); if (p) p.textContent = d.text || ''; });
B.on('clean.progress', (d) => {
  const p = $('#cleanProg'); if (p) p.textContent = d.text || '';
  const cp = $('#chatCleanProg'); if (cp) cp.textContent = d.text || '';
});

// ---------------- QQ/微信专清页（v0.3.19.0） ----------------
// 定型（用户逐条拍板）：侧边栏独立一页；首页彻底不含 QQ/微信（宿主在
// 扫描层排除，本页是它们唯一的家）；进页不自动扫——用户先在页首选/
// 确认数据根，再自己点扫描；结果只落本页、按账号出数；仅报告四项
// （聊天数据库/消息备份/接收文件/群文件）单独一区，与可清卡分开摆；
// 清理照走四步确认，宿主给批次与历史打「QQ/微信专清」来源。
// v0.3.22.0 两条追加：①进页先弹说明窗（量大、超上限直删找不回；
// 勾「不再提示」才不再弹，设置页可重置）；②清理分流跟极.后悔箱上限走
// ——整批装得下仍进极.后悔箱，超上限整批直删（判定在引擎
// DecideBatchDisposal），直删前另有一道大字确认当最后一道闸。
function setChatCards(payload) {
  S.chatSections = payload || null;
  S.chatCards = payload
    ? [...(payload.qqCards || []), ...(payload.reportCards || []), ...(payload.wechatCards || [])]
    : [];
  S.chatChecked = new Set();
  S.chatCards.forEach((c) => c.rows.forEach((r) => { if (r.checked && r.canCheck) S.chatChecked.add(r.ruleId); }));
  pruneAcctSel(S.chatCards);
}

// 添加路径的示例（v0.3.20.0 口径修正，用户点名「不专业」）：示例要
// 长得像真实数据根的样子、用真实目录名——QQ 侧 Tencent Files、微信
// 侧 WeChat Files，用户一看就知道该选哪一层文件夹；不用 D:\QQ数据
// 这类自造名，微信侧更不许串 QQ 的词。其余规则给真实存在的系统
// 目录，只示意「完整路径」的样子。
function xpExampleFor(ruleId) {
  if (ruleId && ruleId.startsWith('wechat.')) return L('如 D:\\WeChat Files', 'e.g. D:\\WeChat Files');
  if (ruleId && ruleId.startsWith('qq.')) return L('如 D:\\Tencent Files', 'e.g. D:\\Tencent Files');
  return L('如 C:\\Users\\Public', 'e.g. C:\\Users\\Public');
}

function chatRootGroupHtml(label, data) {
  const rep = data.repRuleId;
  const rows = (data.roots || []).map((x) => `<div class="xp-row"><span class="p" title="${esc(x.path)}">${esc(x.path)}</span>${x.exists ? '' : `<span class="r-note">${L('（现在不存在）', '(does not exist right now)')}</span>`}<button class="btn small" data-chat-root-del="${esc(rep)}" data-path="${esc(x.path)}">${L('删除', 'Remove')}</button></div>`).join('');
  return `<div class="chat-root-group"><div class="chat-root-label">${esc(label)}</div>${rows}
    <div class="xp-row"><input type="text" data-chat-root-input="${esc(rep)}" placeholder="${esc(xpExampleFor(rep))}"><button class="btn small" data-chat-root-pick="${esc(rep)}">${L('选择文件夹…', 'Browse…')}</button><button class="btn small" data-chat-root-add="${esc(rep)}">${L('添加路径', 'Add path')}</button></div></div>`;
}

function chatRootsHtml(roots) {
  return `<div class="set-group chat-roots extra-paths" id="chatRoots"><h2>${L('数据在哪', 'Where the data lives')}</h2>
    <div class="hint" style="margin-bottom:8px">${L('数据在默认位置就什么都不用加；挪到别的盘了，把新位置的根目录加进来，这一族每一项都会去那边找。', 'If the data sits in the default place, add nothing — this is only for when you moved your QQ/WeChat data to another drive: add the new root folder and every item in the family will look there.')}</div>
    ${chatRootGroupHtml(L('QQ 数据根', 'QQ data root'), roots.qq)}
    ${chatRootGroupHtml(L('微信数据根', 'WeChat data root'), roots.wechat)}
  </div>`;
}

async function renderChatClean() {
  const ep = viewEpoch();
  const view = $('#view');
  // 确认流要读 S.home（极.后悔箱位置/保留天数/演习开关），进页先补齐。
  if (!S.home) { try { S.home = await B.call('app.getHome'); } catch (_) { } }
  let roots = null, last = null;
  try {
    roots = await B.call('chat.roots');
    last = await B.call('chat.getLast');
  } catch (e) {
    if (epochAlive(ep)) viewErrorState(L('专清页加载失败', 'Failed to load the QQ/WeChat cleanup page'), e, () => renderChatClean());
    return;
  }
  if (!epochAlive(ep)) return;
  if (last && !S.chatSections) setChatCards(last);
  let html = `<div class="view-head"><h1>${L('QQ/微信专清', 'QQ/WeChat cleanup')}</h1><span class="sub">${L('聊天数据单独一页、单独扫：首页不含它们，这边不碰系统清理', 'Chat data gets its own page and scan: Home excludes it, and this page never touches system cleanup')}</span></div>`;
  html += chatRootsHtml(roots);
  html += `<div class="chat-scanbar">
      <button class="btn primary" id="btnChatScan" ${S.chatScanning ? 'disabled' : ''}>${icon('scan')}${S.chatScanning ? L('扫描中…', 'Scanning…') : (S.chatSections && S.chatSections.hasScan ? L('重新扫描', 'Scan again') : L('开始扫描', 'Start scan'))}</button>
      <button class="btn" id="btnChatScanCancel" style="${S.chatScanning ? '' : 'display:none'}">${L('取消扫描', 'Cancel scan')}</button>
      <span class="progress-line" id="chatProg"></span>
      <span class="hint">${L('进这一页不会自动扫描——确认数据根对了，再自己点扫描。', 'Opening this page never scans on its own — check the data root is right, then scan when you are ready.')}</span>
    </div>`;
  if (S.chatReport) html += reportHtml(S.chatReport);
  html += `<div id="chatResults">${chatResultsHtml()}</div>`;
  html += chatSelbarHtml();
  view.innerHTML = html;
  bindChatRoots(view);
  const sb = $('#btnChatScan', view);
  if (sb) sb.onclick = () => doChatScan();
  const sc = $('#btnChatScanCancel', view);
  if (sc) sc.onclick = async () => { try { await B.call('scan.cancel'); } catch (_) { } };
  const res = $('#chatResults', view);
  if (res) { bindCardsIn(res, S.chatCards, S.chatChecked, refreshChatCardsAndBar); bindShaderCtls(res); hydrateAppIcons(res); }
  bindChatSelbar(view);
  mascotSync();
}

function chatResultsHtml() {
  const s = S.chatSections;
  if (!s || !s.hasScan)
    return `<div class="empty"><div class="big">${L('还没有扫描过', 'Not scanned yet')}</div>${L('点上面的「开始扫描」，这里会按账号列出 QQ 和微信的聊天图片、视频与缓存，还有只报告不动手的聊天数据库。', 'Click Start scan above and this page lists QQ and WeChat chat images, videos and caches by account — plus the report-only chat databases.')}</div>`;
  let h = '';
  const qq = (s.qqCards || []).filter((c) => c.visible);
  if (qq.length) h += `<div class="chat-sec">${L('QQ', 'QQ')}</div><div class="cards">${qq.map((c) => cardHtml(c, S.chatChecked)).join('')}</div>`;
  const rep = (s.reportCards || []).filter((c) => c.visible);
  if (rep.length) h += `<div class="chat-sec">${L('只报告 · 不动手', 'Report only · never touched')}<span class="sub">${L('聊天记录本体和可能是唯一副本的东西——只报大小，永远没有删除入口。想给数据库瘦身，用 QQ 自带的存储空间管理。', 'The chat history itself and possible only copies — sizes only, never a delete entry. To slim a chat database down, use QQ’s own storage management.')}</span></div><div class="cards chat-report-zone">${rep.map((c) => cardHtml(c, S.chatChecked)).join('')}</div>`;
  const wx = (s.wechatCards || []).filter((c) => c.visible);
  if (wx.length) h += `<div class="chat-sec">${L('微信', 'WeChat')}</div><div class="cards">${wx.map((c) => cardHtml(c, S.chatChecked)).join('')}</div>`;
  return h || `<div class="empty"><div class="big">${L('干干净净', 'All clean')}</div></div>`;
}

function chatSelbarHtml() {
  const sel = chatSelectedRows();
  const total = sel.reduce((a, r) => a + shaderEff(r).bytes, 0);
  return `<div class="selbar" id="chatSelbar">
    <span class="s-info">${L('已选 ', 'Selected ')}<b>${sel.length}</b>${L(' 项 · 合计 ', ' item(s) · total ')}<b>${fmtBytes(total)}</b></span>
    <button class="btn small" id="btnChatSelAll">${L('全选可清', 'Select all cleanable')}</button>
    <button class="btn small" id="btnChatSelNone">${L('清空选择', 'Clear selection')}</button>
    <button class="btn primary" id="btnChatClean" ${S.cleaning ? 'disabled' : ''}>${icon('trash')}${S.home && S.home.dryRun ? L('演习清理选中项', 'Dry-run the selected') : L('清理选中项', 'Clean the selected')}</button>
    ${S.cleaning ? '<button class="btn small" id="btnChatCleanCancel">' + L('取消清理', 'Cancel cleanup') + '</button>' : ''}
    <span class="progress-line" id="chatCleanProg"></span>
  </div>`;
}

function bindChatSelbar(scope) {
  const all = $('#btnChatSelAll', scope); if (all) all.onclick = () => { chatAllRows().forEach((x) => { if (x.row.canCheck) S.chatChecked.add(x.row.ruleId); }); refreshChatCardsAndBar(); };
  const none = $('#btnChatSelNone', scope); if (none) none.onclick = () => { S.chatChecked.clear(); refreshChatCardsAndBar(); };
  const cl = $('#btnChatClean', scope); if (cl) cl.onclick = () => doChatClean();
  const cc = $('#btnChatCleanCancel', scope); if (cc) cc.onclick = async () => { try { await B.call('clean.cancel'); toast(L('已请求取消清理…', 'Cleanup cancellation requested…')); } catch (_) { } };
}

function refreshChatCardsAndBar() {
  const wrap = $('#chatResults');
  if (wrap) { wrap.innerHTML = chatResultsHtml(); bindCardsIn(wrap, S.chatCards, S.chatChecked, refreshChatCardsAndBar); bindShaderCtls(wrap); hydrateAppIcons(wrap); }
  const bar = $('#chatSelbar');
  if (bar) { bar.outerHTML = chatSelbarHtml(); bindChatSelbar($('#view')); }
}

// 页首数据根的增/删：走 rules.addPath / pickPath / removePath 既有端点
// （代表规则取各族的缓存条，根族共享会把改动传播到全族），与明细里给
// 单条规则加路径是同一条路、同一校验，不许分叉。
function bindChatRoots(scope) {
  $$('[data-chat-root-add]', scope).forEach((b) => b.onclick = () => {
    const rep = b.dataset.chatRootAdd;
    const input = $(`[data-chat-root-input="${rep}"]`, scope);
    const val = (input && input.value || '').trim();
    if (!val) { toast(L('先填一个路径。', 'Enter a path first.')); return; }
    chatAddRoot(rep, val);
  });
  $$('[data-chat-root-pick]', scope).forEach((b) => b.onclick = async () => {
    const rep = b.dataset.chatRootPick;
    try {
      const r = await B.call('rules.pickPath', { ruleId: rep });
      if (r && r.path) await chatAddRoot(rep, r.path);
    } catch (e) { toast(e.message); }
  });
  $$('[data-chat-root-del]', scope).forEach((b) => b.onclick = async () => {
    try {
      await B.call('rules.removePath', { ruleId: b.dataset.chatRootDel, path: b.dataset.path });
      toast(L('已删除。', 'Removed.'));
      await chatRootChanged();
    } catch (e) { toast(e.message); }
  });
}

async function chatAddRoot(rep, val) {
  try {
    const r = await B.call('rules.addPath', { ruleId: rep, path: val });
    toast(r.exists === false
      ? L('已添加。提醒一句：这个路径现在还不存在，扫描时找不到就会跳过——确认没填错。', 'Added. One note: this path does not exist right now, so scans will skip it — double-check it is right.')
      : L('已添加。', 'Added.'));
    await chatRootChanged();
  } catch (e) { toast(e.message); }
}

// 根变了：根清单立刻刷新；已扫过就自动把专清重扫一遍对齐数字（与明细
// 里加路径后单项重扫同口径）——没扫过绝不擅自开扫，进页不自动扫的
// 定型对「只改了根」同样成立。
async function chatRootChanged() {
  try {
    const roots = await B.call('chat.roots');
    const box = $('#chatRoots');
    if (box) { box.outerHTML = chatRootsHtml(roots); bindChatRoots($('#view')); }
  } catch (_) { }
  if (S.chatSections && S.chatSections.hasScan) await doChatScan();
}

async function doChatScan() {
  if (S.chatScanning) return;
  S.chatScanning = true;
  mascotSync();
  const btn = $('#btnChatScan'); if (btn) { btn.disabled = true; btn.innerHTML = icon('scan') + L('扫描中…', 'Scanning…'); }
  // 取消钮发起当场显示（v0.3.25.0，与首页 doScan 同病同修）：按钮常驻
  // DOM、非扫描时隐藏，不再指望模板在「渲染时正扫描」才生成它。
  const ccx = $('#btnChatScanCancel'); if (ccx) ccx.style.display = '';
  try {
    const r = await B.call('chat.scan');
    setChatCards(r);
    toast(L('扫描完成。', 'Scan complete.'));
  } catch (e) {
    if (e.message !== L('已取消。', 'Cancelled.')) toast(L('扫描出错：', 'Scan error: ') + e.message);
  } finally {
    S.chatScanning = false;
    mascotSync();
    if (S.view === 'chatclean') renderChatClean();
  }
}
B.on('chat.progress', (d) => { const p = $('#chatProg'); if (p) p.textContent = d.text || ''; });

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
        ${(row.warnings || []).map((w) => `<div style="margin-top:4px;color:var(${isProcWarn(w) ? '--bad' : '--warn'})">${L('注意：','Note: ')}${esc(w)}</div>`).join('')}
        ${(row.accounts && row.accounts.length) ? `<div style="margin-top:8px"><div style="color:var(--muted)">${L('按账号：','By account:')}</div>${row.accounts.map((a) => `<div class="df"><span class="p"><span class="acct-dot" style="--acct-c:${acctColor(a.name)}"></span> <b style="color:${acctColor(a.name)}">${esc(a.name)}</b></span><span class="s">${esc(a.sizeText)} · ${a.count} ${L('个文件','file(s)')}</span></div>`).join('')}</div>` : ''}
        <div style="margin-top:8px;color:var(--muted)">${files.length ? `${L('文件清单（前 ','File list (first ')}${files.length}${L(' 个，共 ',' of ')}${row.fileCount}${L(' 个）：',' total):')}` : lines.length ? `${L('报告清单（前 ','Report list (first ')}${lines.length}${L(' 条）：',' entries):')}` : row.pathsMissing ? L('默认路径不存在，可能已更改存储位置。','The default path does not exist — the storage location may have been changed.') : L('没有文件清单。','No file list.')}</div>
        ${listHtml ? `<div class="detail-files">${listHtml}</div>` : ''}
        ${row.canAddPath ? `<div class="extra-paths">
          <div style="margin-top:10px;color:var(--muted)">${L('数据不在默认位置？把实际存放的根目录加进来，扫描会连那边一起找（规则的清理范围在新路径上一样管着）：','Data not in the default place? Add the root folder where it actually lives and scans will look there too (the rule\'s scope applies there just the same):')}</div>
          ${(row.extraRoots || []).map((x) => `<div class="xp-row"><span class="p" title="${esc(x)}">${esc(x)}</span><button class="btn small" data-xp-del="${esc(x)}">${L('删除','Remove')}</button></div>`).join('')}
          <div class="xp-row"><input id="xpInput" type="text" placeholder="${esc(xpExampleFor(ruleId))}"><button class="btn small" data-xp-pick="1">${L('选择文件夹…','Browse…')}</button><button class="btn small" data-xp-add="1">${L('添加路径','Add path')}</button></div>
          <div style="margin-top:4px;color:var(--muted)">${L('加完会自动重新扫描这一项（同数据根的兄弟项一起），不用整盘重扫。','Adding rescans this item (and its same-root siblings) automatically — no full rescan needed.')}</div>
        </div>` : ''}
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
  // 手动添加路径（v0.3.17.0）：加/删后重开明细刷新清单与已加列表。
  // v0.3.18.0：加/删后自动单项重扫本规则的根族并刷新卡面，不用整盘重扫。
  async function rescanRuleFamily() {
    try {
      const rr = await B.call('scan.rule', { ruleId });
      // 专清族回的是专清页载荷（chat=true）：落专清页的账，不许塞进
      // 首页卡片（v0.3.19.0）。
      if (rr && rr.chat) { setChatCards(rr); refreshChatCardsAndBar(); }
      else if (rr && rr.cards) { setCards(rr.cards); refreshCardsAndBar(); }
    } catch (_) { /* 重扫失败不挡明细刷新，下次全量扫描自然对齐 */ }
  }
  const xpAdd = $('[data-xp-add]', root);
  // 添加流程抽成共用函数（v0.3.18.1）：手输点「添加路径」与选文件夹回填后
  // 走的是同一条路——同一校验、同一重扫、同一提示，不许分叉。
  async function addXpPath() {
    const input = $('#xpInput', root);
    const val = (input && input.value || '').trim();
    if (!val) { toast(L('先填一个路径。', 'Enter a path first.')); return; }
    try {
      const xpR = await B.call('rules.addPath', { ruleId, path: val });
      await rescanRuleFamily();
      toast(xpR.exists === false
        ? L('已添加。提醒一句：这个路径现在还不存在，扫描时找不到就会跳过——确认没填错。', 'Added. One note: this path does not exist right now, so scans will skip it — double-check it is right.')
        : L('已添加，已重新扫描本项。', 'Added — this item has been rescanned.'));
      showDetail(ruleId);
    } catch (e) { toast(e.message); }
  }
  if (xpAdd) xpAdd.onclick = addXpPath;
  // 选择文件夹…（v0.3.18.1）：原生对话框选根目录，回填输入框后直接走
  // addXpPath 同一添加流程；取消选择（path 为空）什么都不发生。
  const xpPick = $('[data-xp-pick]', root);
  if (xpPick) xpPick.onclick = async () => {
    try {
      const pr = await B.call('rules.pickPath', { ruleId });
      if (!pr || !pr.path) return;
      const input = $('#xpInput', root);
      if (input) input.value = pr.path;
      await addXpPath();
    } catch (e) { toast(e.message); }
  };
  $$('[data-xp-del]', root).forEach((b) => b.onclick = async () => {
    try { await B.call('rules.removePath', { ruleId, path: b.dataset.xpDel }); await rescanRuleFamily(); toast(L('已删除，已重新扫描本项。', 'Removed — this item has been rescanned.')); showDetail(ruleId); }
    catch (e) { toast(e.message); }
  });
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
      body: `${L('将为这一项生成一份小报告：\n','Will generate a small report for this item:\n')}${row.name}${L('\n\n报告是给 AI 看的：含说明、代价、文件构成和最大的文件。发给 AI 前先自己检查一遍。','\n\nThe report is written for an AI: description, cost, file makeup and largest files. Check the contents yourself before sending.')}`
    });
    if (!ok) return;
    try {
      const exp = await B.call('card.exportItem', { ruleId, redact });
      if (exp.saved) await showModal({
        title: L('报告已导出，拿去问 AI','Report exported — ask an AI'), iconName: 'export', okText: L('知道了','Got it'), cancelText: L('关闭','Close'),
        body: `${L('报告已存到：\n','Report saved to:\n')}${exp.path}${L('\n\n怎么用（文件开头已经写好了问法，直接发就行）：\n1. 打开常用的 AI（ChatGPT、DeepSeek、豆包等）；\n2. 把文件发给它（发不了文件就打开、全选复制、粘贴过去）；\n3. 它会告诉你：这一项是什么、占这么多是否正常、能不能安全清理、该怎么清。','\n\nHow to use it (the question is written at the top of the file — just send it):\n1. Open your usual AI (ChatGPT, DeepSeek, Doubao, …);\n2. Send it the file (or open it, select all, copy and paste);\n3. It will tell you what this item is, whether its size is normal, whether it is safe to clean, and how.')}`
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
  if (chk) chk.onclick = () => {
    // 专清项的勾选落专清页自己的账（v0.3.19.0）：勾错地方，首页会凭空
    // 多一个勾、专清页却没反应——按规则在哪套卡片里决定落哪套。
    if (S.chatCards.some((c) => c.rows.some((r) => r.ruleId === ruleId))) { S.chatChecked.add(ruleId); close(); refreshChatCardsAndBar(); }
    else { S.checked.add(ruleId); close(); refreshCardsAndBar(); }
  };
}

// 清理确认流：与 WPF 版 HomeView.Clean_Click 逐项一致。四步确认（单独
// 确认／二档逐项／提权策略／总确认）首页与专清页共用 confirmClean——
// 两页的代价提示与确认强度必须一模一样，不许专清页少一道确认。
async function confirmClean(sel) {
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
    if (!ok) return false;
  }
  // ② 二档再逐项确认一次（文案去掉「二档」说法，代价逐项列明）
  const tier2 = sel.filter((r) => r.tier === 2 && !r.separateConfirm);
  if (tier2.length) {
    const list = tier2.map((r) => `· ${r.name}（${fmtBytes(shaderEff(r).bytes)}）——${r.cost}`).join('\n');
    const ok = await showModal({
      title: L('请再确认一次','Please confirm once more'), iconName: 'warn',
      body: `${L('以下项目将被清理，请逐项看清代价：','The following items will be cleaned — check each cost carefully:')}\n\n${list}\n\n${L('文件先进极.后悔箱保留 ','Files go to Ji Regret Box first, kept for ')}${h.retentionDays}${L(' 天（回收站与官方通道项除外），期间可还原。继续吗？',' days (except Recycle Bin and official-channel items) and can be restored meanwhile. Continue?')}`,
      okText: L('继续','Continue'), cancelText: L('取消','Cancel')
    });
    if (!ok) return false;
  }
  // ③ 需管理员但未提权：按设置里的提权策略走（ask 每次先问 / auto 自动重启 / never 跳过）
  const needAdmin = sel.filter((r) => r.needsAdmin);
  if (needAdmin.length && !(S.init && S.init.isAdmin)) {
    const policy = (S.init && S.init.elevationPolicy) || 'ask';
    if (policy === 'auto') {
      try { await B.call('app.relaunchAdmin'); } catch (e) { toast(e.message); }
      return false;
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
        return false;
      }
    }
    // never 或问过选了取消：这些项本次跳过、其余照常（引擎侧会计入「权限不足已跳过」）
  }
  // ④ 总确认
  const total = sel.reduce((a, r) => a + shaderEff(r).bytes, 0);
  const ok = await showModal({
    title: h.dryRun ? L('确认演习清理','Confirm dry run') : L('确认清理','Confirm cleanup'), iconName: 'info',
    body: `${L('将清理 ','Will clean ')}${sel.length}${L(' 项，约 ',' item(s), about ')}${fmtBytes(total)}${L('。\n删除先进极.后悔箱（',' .\nFiles go to Ji Regret Box first (')}${h.quarantineRoot}${L('），保留 ','), kept for ')}${h.retentionDays}${L(' 天可还原。\n\n确认开始清理吗？',' days and restorable.\n\nStart cleaning?')}`,
    okText: L('开始','Start'), cancelText: L('取消','Cancel')
  });
  if (!ok) return false;
  return true;
}

async function doClean() {
  const sel = selectedRows();
  if (!sel.length) { await alertDlg(L('极清','JiQing'), L('还没有勾选任何可清理项。','Nothing ticked to clean yet.')); return; }
  if (!(await confirmClean(sel))) return;
  await runClean(sel, 'home');
}

// 专清页进页说明（v0.3.22.0，用户亲定）：第一次打开专清页先弹——这页
// 量大、整批超极.后悔箱上限时直删找不回，话先说在前面。带「不再提示」
// 勾选，勾了才不再弹（状态存宿主设置 chatIntroDismissed）；设置页
// 行为组里留了重置入口，随时能把提示找回来。
async function maybeShowChatIntro() {
  const ep = viewEpoch();
  try {
    const st = await B.call('settings.get');
    if (!st || st.chatIntroDismissed) return;
    // B11（v0.3.23.0）：异步回来先验人还在专清页、同代际——旧版不验，
    // 请求往返间切走的话，这一页的说明会盖到别的页面上。
    if (S.view !== 'chatclean' || !epochAlive(ep)) return;
    const root = $('#modalRoot'); if (!root) return;
    root.innerHTML = `
      <div class="modal-mask"><div class="modal">
        <div class="modal-h">${icon('warn')}${L('先看一眼：这一页跟首页不一样', 'A quick heads-up: this page is different')}</div>
        <div class="modal-b plain">
          <p>${L('这一页清的是 QQ、微信攒下来的图片、视频、语音这些大块头，量很大——群图片一项就可能上百 GB。', 'This page cleans the heavy stuff QQ and WeChat pile up — pictures, videos, voice messages. The amounts are big: group pictures alone can run past a hundred GB.')}</p>
          <p>${L('装得进极.后悔箱的，照样先进极.后悔箱、能还原；<b>整批超过极.后悔箱可用额、装不下时，会直接删除——不进极.后悔箱，删了找不回来</b>。真到那一步，清理前会再弹一道大字确认：删多少、多少个文件、每项什么模式都摆明，看清了再点。', 'Whatever fits in Ji Regret Box still goes there first and can be restored. <b>But when a whole batch is over the room left in Ji Regret Box and cannot be held, it is deleted directly — no Ji Regret Box, and no way back.</b> If that happens, one more big-print confirmation appears first, spelling out how much, how many files, and which mode each item is on.')}</p>
          <p>${L('所以动手前，把每项的大小和清理模式看清楚：<b>全部删除</b>／<b>仅删 30 天前</b>／<b>按月清理</b>／<b>不删除</b>——模式就摆在卡片上，加粗、亮色边框，一眼能看到。只想清一样（比如只清图片），把另一项设成「不删除」就行。', 'So before you clean, check each item’s size and clean mode: <b>delete all</b> / <b>only older than 30 days</b> / <b>clean by month</b> / <b>do not delete</b> — the mode sits on each card, bold with a bright border. To clean just one kind (pictures only, say), set the other to “do not delete”.')}</p>
          <label style="display:flex;gap:8px;align-items:center;margin-top:14px;cursor:pointer"><input type="checkbox" id="chatIntroNoShow"> ${L('不再提示', 'Don’t show this again')}</label>
        </div>
        <div class="modal-f"><button class="btn primary" id="chatIntroOk">${L('知道了', 'Got it')}</button></div>
      </div></div>`;
    $('#chatIntroOk', root).onclick = async () => {
      const noShow = !!($('#chatIntroNoShow', root) && $('#chatIntroNoShow', root).checked);
      root.innerHTML = '';
      if (noShow) { try { await B.call('chat.setIntroDismissed', { dismissed: true }); } catch (_) { } }
    };
  } catch (_) { }
}

// 专清直删预判（v0.3.22.0；A8 v0.3.23.0 改可用额口径）：与宿主同一
// 个口径——整批按当前模式算出的实际删除量超过极.后悔箱可用额（上限 −
// 当前存量），就整批直删。上限与存量取首页数据里的 quarantineCapGB/
// quarantineUsedBytes；这里只做展示侧同口径预判、给确认弹窗用，最终
// 判定在引擎 DecideBatchDisposal，报告与历史按宿主实际执行如实标注。
function chatDirectInfo(sel) {
  const capGB = S.home && S.home.quarantineCapGB;
  if (!capGB) return null;
  const capBytes = capGB * 1024 * 1024 * 1024;
  const usedBytes = (S.home && S.home.quarantineUsedBytes) || 0;
  const bytes = sel.reduce((a, r) => a + shaderEff(r).bytes, 0);
  const files = sel.reduce((a, r) => a + shaderEff(r).count, 0);
  return bytes > capBytes - usedBytes ? { bytes, files, capGB, usedBytes } : null;
}

function chatModeLabel(r) {
  if (!r.shader) return '';
  const st = shaderSelFor(r);
  if (st.mode === 'none') return L('不删除', 'Do not delete');
  if (st.mode === 'all') return L('全部删除', 'Delete all');
  if (st.mode === 'months') {
    const names = (st.months || []).map((k) => { const b = (r.shader.buckets || []).find((x) => x.key === k); return b ? b.label : k; });
    return L('按月清理', 'Clean by month') + (names.length ? `（${names.join('、')}）` : '');
  }
  return L('仅删 30 天前', 'Only older than 30 days');
}

// 专清直删的最后一道闸（v0.3.22.0）：总量、文件数做大做亮，逐项再把
// 大小和当前模式摆一遍——用户原话「用户不看，删了岂不是后悔」，这一
// 窗就是防后悔的。点「我看清了，直接删除」才放行。
async function confirmChatDirect(sel, dd) {
  const lines = sel.map((r) => {
    const e = shaderEff(r);
    const m = chatModeLabel(r);
    return `<div class="dd-row"><span class="dd-name">${esc(r.name)}</span><span class="dd-size">${fmtBytes(e.bytes)} · ${e.count} ${L('个文件', 'files')}</span>${m ? `<span class="dd-mode">${esc(m)}</span>` : ''}</div>`;
  }).join('');
  return showModal({
    title: L('最后一道确认：这一批直接删除', 'Final check: this batch is deleted directly'),
    iconName: 'warn', danger: true, plain: true,
    body: `<div class="dd-big">${L('将直接删除 ', 'Deleting directly: ')}${fmtBytes(dd.bytes)}${L(' · 共 ', ' · ')}${dd.files}${L(' 个文件', ' files in total')}</div>
      <div class="dd-warn">${L(`这一批总量超过了极.后悔箱的可用额（上限 ${dd.capGB} GB，里面已经存了 ${fmtBytes(dd.usedBytes || 0)}），装不下——所以<b>不进极.后悔箱、删了找不回来</b>。逐项再对一眼大小和模式，没问题再点删除：`, `This batch is over the room left in Ji Regret Box (cap ${dd.capGB} GB, ${fmtBytes(dd.usedBytes || 0)} already held) and cannot be held — so it <b>skips Ji Regret Box and cannot be recovered</b>. Check each item’s size and mode once more before you confirm:`)}</div>
      <div class="dd-list">${lines}</div>`,
    okText: L('我看清了，直接删除', 'I’ve checked — delete directly'),
    cancelText: L('再想想', 'Not yet')
  });
}

async function doChatClean() {
  const sel = chatSelectedRows();
  if (!sel.length) { await alertDlg(L('极清','JiQing'), L('还没有勾选任何可清理项。','Nothing ticked to clean yet.')); return; }
  if (!S.home) { try { S.home = await B.call('app.getHome'); } catch (_) { } }
  if (!S.home) { toast(L('还没读到首页数据，先回首页看一眼再回来。','Home data is not loaded yet — visit Home first, then come back.')); return; }
  if (!(await confirmClean(sel))) return;
  // 专清直删最后一道闸（v0.3.22.0）：整批超上限时宿主整批直删、不进
  // 极.后悔箱——普通四步确认之后再加这一道大字确认才放行。演习模式不动
  // 真文件，跳过这道闸（普通确认里已经写明是演习）。
  if (!S.home.dryRun) {
    const dd = chatDirectInfo(sel);
    if (dd && !(await confirmChatDirect(sel, dd))) return;
    // A3（v0.3.23.0）：直删过密码锁——锁开着时，这一删和极.后悔箱的彻底
    // 删除同级，先输密码、随 clean.execute 一起发给宿主校验（宿主侧
    // 同口径预判后过 GateQuarantineAction）。输错由 runClean 把「密码
    // 不对」带回来，在这里带错重试（不锁死）；取消＝不执行。锁没开
    // （默认）时整段跳过，行为与旧版一字不变。
    if (dd) {
      let lockSet = false;
      try { const st = await B.call('settings.get'); lockSet = !!(st && st.quarantineLockSet); } catch (_) { }
      if (lockSet) {
        let err = '';
        for (;;) {
          const pwd = await passwordDlg(L('极.后悔箱密码锁', 'Ji Regret Box password lock'), L('极.后悔箱密码锁已开启：这一批要直接删除、不进极.后悔箱，和彻底删除一样要先输密码。输错了不会锁死，再试就行。', 'The Ji Regret Box password lock is on: this batch is deleted directly, skipping Ji Regret Box — like permanent deletion, it needs the password first. A wrong try never locks you out — just try again.'), err);
          if (pwd == null) return;
          const rc = await runClean(sel, 'chat', pwd);
          if (rc !== 'wrong-password') return;
          err = L('密码不对，这个操作没有执行。再试一次；真忘了，极.后悔箱文件可在资源管理器里打开极.后悔箱目录自己处理，也可清掉设置里的锁记录重设（办法见使用说明「常见问题」）。', 'Wrong password — this action was not performed. Try again; if you truly forgot it, handle the files in the Ji Regret Box by opening the Ji Regret Box folder in Explorer, or clear the lock record in the settings file and set a new password (see the guide’s FAQ).');
        }
      }
    }
  }
  await runClean(sel, 'chat');
}

// 执行段（四步确认已过）：scope 决定宿主从哪份扫描结果取项、报告与
// 勾选落哪一页的账；宿主据 scope=chat 给隔离批次与历史打「QQ/微信
// 专清」来源，历史页一眼能认出这批出自专清页。
async function runClean(sel, scope, password) {
  const chat = scope === 'chat';
  const dryRun = !!(S.home && S.home.dryRun);
  // 旧报告换新（v0.3.28.0）：清理一开始就把本页上一轮报告撤下（宿主侧
  // clean.execute 同步清 LastReport，报告回读不会再把旧的喂回来），
  // 别让用户对着上一轮的数字看这一轮的清理。
  if (chat) S.chatReport = null; else S.report = null;
  S.cleaning = true;
  mascotSync();
  if (chat) refreshChatCardsAndBar(); else refreshCardsAndBar(); // 重渲染选择栏：清理钮禁用＋「取消清理」钮出现（F13）
  try {
    const shaderModes = {};
    sel.filter((r) => r.shader).forEach((r) => { const st = shaderSelFor(r); shaderModes[r.ruleId] = { mode: st.mode, months: st.months || [] }; });
    // 账号子集随行回传（v0.3.29.0）：只传子集、全选不传，宿主先按
    // 账号裁再按四模式裁，与卡面已选择合计同一口径。
    const accountSel = {};
    sel.forEach((r) => { const a = acctSelFor(r); if (a !== null) accountSel[r.ruleId] = a; });
    const report = await B.call('clean.execute', { ruleIds: sel.map((r) => r.ruleId), shaderModes, scope, accountSel, password: password ?? null });
    if (chat) { S.chatReport = report; S.chatChecked.clear(); } else { S.report = report; S.checked.clear(); }
    S.home = await B.call('app.getHome');
    if (!dryRun) mascotCleanDone();
    toast(dryRun ? L('演习清理完成。','Dry run complete.') : L('清理完成。','Cleanup complete.'));
    // 清完自动重扫（v0.3.28.0）：真实清理干完，等收尾重渲染落定就把
    // 本页重扫一遍——卡片数字是扫描快照，不重扫就停在清之前的数，
    // 用户 2026-12-08 晚两次被「清完数字不动」绊住。演习没动文件，
    // 不重扫。重扫走本页自己的扫描入口（带守卫，扫完自会重渲染）。
    if (!dryRun) S.pendingRescan = chat ? 'chat' : 'home';
  } catch (e) {
    // A3：带密码的调用被宿主判「密码不对」时不弹错——把信号带回
    // doChatClean 的密码循环里带错重试（宿主在过锁阶段就拦下，
    // 此时一个文件都还没动）。
    if (password !== undefined && e.message && (e.message.indexOf('密码不对') >= 0 || e.message.indexOf('Wrong password') >= 0)) return 'wrong-password';
    if (e.message && e.message.startsWith(L('清理已取消', 'Cleanup cancelled'))) toast(e.message);
    else if (S.view === (chat ? 'chatclean' : 'home')) await alertDlg(L('极清', 'JiQing'), L('清理出错：', 'Cleanup error: ') + e.message);
  } finally {
    S.cleaning = false;
    mascotSync();
    if (chat) { if (S.view === 'chatclean') renderChatClean(); }
    else if (S.view === 'home') renderHome();
  }
  // 自动重扫在本页收尾渲染之后再发起（S.cleaning 已落、页面已重画，
  // 扫描入口的守卫不会误拦）；用户已经切走页面就不扫——重扫只对
  // 还停在这一页的人有意义。
  if (S.pendingRescan) {
    const want = S.pendingRescan; S.pendingRescan = null;
    if (want === 'chat' && S.view === 'chatclean') doChatScan();
    else if (want === 'home' && S.view === 'home') doScan();
  }
}

// ---------------- 极.后悔箱 ----------------
async function renderQuarantine() {
  const ep = viewEpoch();
  const view = $('#view');
  view.innerHTML = `<div class="view-head"><h1>${L('极.后悔箱','Ji Regret Box')}</h1><span class="sub">${L('删错了随时还原；到期自动清掉','Restore anything deleted by mistake; expired items are removed automatically')}</span></div><div id="qWrap"><div class="empty">${L('正在读取…','Loading…')}</div></div>`;
  try {
    const data = await withTimeout(B.call('quarantine.list'), 15000, L('读取极.后悔箱','loading the Ji Regret Box'));
    if (!epochAlive(ep)) return;   // 已切走/已重进：过期数据不许画进新页的 #qWrap
    renderQuarantineData(data);
  } catch (e) {
    if (!epochAlive(ep)) return;
    if (B.logError) B.logError('Ji Regret Box', e);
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
  Q_LOCK = !!data.lockSet;   // 密码锁状态随列表回读刷新（v0.3.16.0）
  let html = `<div style="color:var(--muted);margin-bottom:12px">${esc(data.summary)}
    <button class="link-btn" id="qOpenDir" style="margin-left:10px">${icon('open')}${L('打开极.后悔箱目录','Open Ji Regret Box folder')}</button></div>`;
  // 改址遗留提示（v0.3.8.6）：换过位置又没搬走的旧内容在这里常驻点名，
  // 路径写明——用户找不到文件时第一眼就知道去哪儿找、东西没丢。
  (data.leftovers || []).forEach((l) => {
    html += `<div style="color:var(--warn);margin-bottom:10px">${L('旧位置 ','Old location ')}${esc(l.path)}${L(' 里还有 ',' still holds ')}${l.count}${L(' 个极.后悔箱文件（',' Ji Regret Box file(s) (')}${esc(l.bytesText)}${L('）——之前改位置时没搬走的，都还在那里，没有丢。想还原它们，去「设置」里把极.后悔箱位置改回那个路径。',') — left behind when the location changed; nothing is lost. To restore them, set the Ji Regret Box location back to that path in Settings.')}</div>`;
  });
  if (!data.batches.length)
    html += `<div class="empty"><div class="big">${L('极.后悔箱是空的','The Ji Regret Box is empty')}</div>${L('清理的文件会先进这里，保留期内随时能还原。','Cleaned files come here first and can be restored any time during the retention period.')}</div>`;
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
      try { const r = await qLockedCall('quarantine.restoreAll', { batchId: id }); if (!r) return; toast(r.message.split('\n')[0]); renderQuarantineData(r.list); }
      catch (e) { toast(e.message); }
    };
    $('[data-act="purge"]', bel).onclick = async () => {
      const b = data.batches.find((x) => x.id === id);
      const ok = await showModal({
        title: L('彻底删除','Delete permanently'), iconName: 'warn', danger: true, okText: L('彻底删除','Delete permanently'),
        body: `${L('将彻底删除批次 ','Will permanently delete batch ')}${id}${L('：共 ',' — total ')}${b ? b.count : ''}${L(' 个文件、',' file(s), ')}${b ? b.sizeText : ''}${L('。\n\n删了就真没了、不可恢复，也不再有任何办法找回。确认要彻底删除吗？','.\n\nOnce deleted they are gone for good — unrecoverable, with no way back. Really delete permanently?')}`
      });
      if (!ok) return;
      try { const r = await qLockedCall('quarantine.purge', { batchId: id }); if (!r) return; toast(r.message); renderQuarantineData(r.list); }
      catch (e) { toast(e.message); }
    };
    $$('[data-restore]', bel).forEach((btn) => btn.onclick = async () => {
      const b = data.batches.find((x) => x.id === id);
      const entry = b ? b.entries.find((x) => x.id === btn.dataset.restore) : null;
      const ok = await showModal({
        title: L('还原文件','Restore file'), iconName: 'warn', okText: L('还原','Restore'),
        body: `${L('将把这个文件还原到它原来的路径：\n','Will restore this file to its original path:\n')}${entry ? entry.path : ''}${L('\n\n如果原位置已经有同名文件，那个文件不会被覆盖、这个文件会留在极.后悔箱里。确认还原吗？','\n\nIf a file with the same name already exists there, it will not be overwritten and this file stays in Ji Regret Box. Restore?')}`
      });
      if (!ok) return;
      try { const r = await qLockedCall('quarantine.restoreEntry', { batchId: id, entryId: btn.dataset.restore }); if (!r) return; toast(r.message); renderQuarantineData(r.list); }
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
  const kindBadge = { 'scan': L('扫描','Scan'), 'clean': L('清理','Clean'), 'clean-dryrun': L('演习清理','Dry run'), 'restore': L('还原','Restore'), 'purge': L('彻底删除','Delete permanently'), 'rename': L('重命名','Rename'), 'migrate': L('极.后悔箱搬迁','Ji Regret Box move'), 'analyze': L('空间分析','Space analysis'), 'pagefile': L('虚拟内存','Virtual memory'), 'hibernate': L('休眠开关','Hibernation toggle'), 'dism': L('组件清理','Component cleanup') };
  view.innerHTML = `<div class="view-head"><h1>${L('扫描历史','Scan history')}</h1>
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
  <div class="view-head"><h1>${L('设置','Settings')}</h1><span class="sub">${L('改完点最下面的「保存设置」才生效；设置存在数据目录的 settings.json 里','All settings live in settings.json in the data folder — click Save settings at the bottom to apply')}</span></div>
  <div class="set-grid">
  <div class="set-group"><h2>${L('极.后悔箱','Ji Regret Box')}</h2>
    <div class="set-row"><label>${L('极.后悔箱位置','Ji Regret Box location')}</label><div class="grow"><input type="text" id="sRoot" value="${esc(s.quarantineRoot)}"><button class="btn small" id="sPick">${L('选择目录','Choose folder')}</button><button class="btn small" id="sRootDefault">${L('恢复默认','Restore default')}</button></div></div>
    ${s.quarantineOnSystemDrive ? '<div class="set-row"><label></label><span class="hint" style="color:var(--warn)">' + L('极.后悔箱在系统盘：移入不会立即释放空间，要等保留期满删除后才真正腾出。','The Ji Regret Box is on the system drive: moving files in does not free space right away — space is only released when they are deleted after the retention period.') + '</span></div>' : ''}
    ${(s.leftoverQuarantines || []).map((l) => `<div class="set-row"><label></label><span class="hint" style="color:var(--warn)">${L('旧位置 ','Old location ')}${esc(l.path)}${L(' 里还有 ',' still holds ')}${l.count}${L(' 个极.后悔箱文件（',' Ji Regret Box file(s) (')}${esc(l.bytesText)}${L('），没有丢，还在那里——想还原它们，把位置改回那个路径就行。',') — not lost, still there. To restore them, just set the location back to that path.')}</span></div>`).join('')}
    <div class="set-row"><label>${L('保留天数（1–30）','Retention days (1–30)')}</label><input type="number" id="sDays" min="1" max="30" value="${s.retentionDays}"><span class="hint">${L('到期批次在下次启动时自动删除','Expired batches are deleted automatically on next start')}</span></div>
    <div class="set-row"><label>${L('极.后悔箱上限（GB）','Ji Regret Box cap (GB)')}</label><input type="number" id="sCap" min="1" step="1" value="${s.capGB}"></div>
    <div class="set-row"><label>${L('极.后悔箱密码锁','Ji Regret Box password lock')}</label>${s.quarantineLockSet
      ? `<span class="hint">${L('已开启：极.后悔箱彻底删除、恢复，改极.后悔箱设置（位置/保留天数/上限），专清整批直删——这些要输密码；扫描、清理、查看不拦。', 'On: permanent deletion and restore in Ji Regret Box, changing Ji Regret Box settings (location / retention days / cap), and direct-deleted QQ/WeChat batches ask for the password. Scanning, cleaning and viewing stay open.')}</span><button class="btn small" id="sLockChange">${L('修改密码', 'Change password')}</button><button class="btn small" id="sLockOff">${L('关闭密码锁', 'Turn off')}</button>`
      : `<span class="hint">${L('未开启（可选）。开启后，极.后悔箱彻底删除、恢复，改极.后悔箱设置（位置/保留天数/上限），专清整批直删——这些要输密码；扫描、清理、查看不拦。','Off (optional). When on, permanent deletion and restore in Ji Regret Box, changing Ji Regret Box settings (location / retention days / cap), and direct-deleted QQ/WeChat batches ask for the password. Scanning, cleaning and viewing stay open.')}</span><button class="btn small" id="sLockOn">${L('设置密码','Set a password')}</button>`}</div>
    <div class="set-row"><label></label><span class="hint">${L('两条丑话说在前：①这把锁防的是家人手贱点错，不是加密——文件本体还在硬盘上，绕过极清照样能动；②密码只存哈希、找不回来，但锁只是软件关卡——真忘了，在资源管理器里打开极.后悔箱目录自己处理文件，或清掉设置里的锁记录重设新密码（办法见使用说明「常见问题」）。到期自动清理照常，不受影响。','Two ugly truths first: (1) this lock guards against a family member misclicking — it is not encryption: the files still sit on the disk and can be reached without JiQing. (2) Only a hash is stored, so the password cannot be recovered — but the lock is only a software gate: if you forget it, open the Ji Regret Box folder in Explorer and handle the files yourself, or clear the lock record in the settings file and set a new password (see the guide’s FAQ). Automatic expiry keeps working, unaffected.')}</span></div>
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
    <div class="set-row"><label>${L('专清页进页说明','Chat-cleanup intro')}</label><span class="hint" id="sChatIntroState">${s.chatIntroDismissed ? L('已设为不再提示','Set to stay hidden') : L('打开专清页时先弹出','Shown when the page opens')}</span><button class="btn small" id="sChatIntroBtn">${s.chatIntroDismissed ? L('重新显示','Show it again') : L('不再提示','Don’t show again')}</button><span class="hint">${L('第一次打开专清页时弹出的那页说明（量大、超额整批直删找不回）；勾过「不再提示」，可在这里找回来','The note shown the first time you open the QQ/WeChat cleanup page (big amounts; over-quota batches are deleted directly, no way back). If you ticked “don’t show again”, bring it back here.')}</span></div>
  </div>
  <div class="set-group"><h2>${L('AI 分析','AI analysis')}</h2>
    <div class="set-row"><label>${L('接口地址','Endpoint URL')}</label><div class="grow"><input type="text" id="sAiUrl" value="${esc(s.aiBaseUrl)}" placeholder="https://api.deepseek.com"></div></div>
    <div class="set-row"><label>${L('模型名','Model name')}</label><input type="text" id="sAiModel" value="${esc(s.aiModel)}" placeholder="deepseek-chat"><span class="hint">${L('DeepSeek 兼容 / OpenAI 格式的接口都行','Any DeepSeek-compatible / OpenAI-format endpoint works')}</span></div>
    <div class="set-row"><label>API Key</label><div class="grow"><input type="password" id="sAiKey" placeholder="${s.aiHasKey ? L('已保存（留空表示不改）','Saved (leave blank to keep)') : L('粘贴你的 API Key','Paste your API Key')}"><button class="btn small" id="sAiClear">${L('清除 Key','Clear Key')}</button></div></div>
    <div class="set-row"><label>${L('发送前隐藏用户名','Hide username before sending')}</label><label class="switch"><input type="checkbox" id="sAiRedact" ${s.aiRedact ? 'checked' : ''}><span class="tr"></span></label><span class="hint sw-state">${s.aiRedact ? L('开','On') : L('关','Off')}</span><span class="hint">${L('开着时，发给 AI 的路径里你的用户名先换成「&lt;用户&gt;」。AI 只收到名称、大小等元数据，收不到文件内容','When on, your username in paths sent to the AI is replaced with &lt;user&gt; first. The AI receives metadata only — names, sizes — never file contents')}</span></div>
    <div class="set-row"><label></label><span class="hint">${L('Key 自己填、只存这台电脑（加密存储），不发到你填的接口以外。没填 Key 时 AI 入口会提示来这里配置，本体功能不受影响。AI 只给建议，不替你删。','You fill in the Key yourself; it is stored only on this PC (encrypted) and never sent anywhere except the endpoint you entered. With no Key, AI entries point you here to configure; core features are unaffected. The AI only advises — it never deletes.')}</span></div>
  </div>
  <div class="set-group"><h2>${L('关于','About')}</h2>
    <div class="set-row"><label>${L('版本','Version')}</label><span>${L('极清 ','JiQing ')}${esc(S.init ? S.init.version : '')}</span></div>
    <div class="set-row"><label>${L('规则来源','Rules source')}</label><span class="mono">${esc(s.rulesSource)}</span></div>
    <div class="set-row"><label>${L('数据目录','Data folder')}</label><span class="mono">${esc(s.dataDir)}</span><button class="btn small" id="sOpenData">${L('打开','Open')}</button></div>
    <div class="set-row"><label>${L('界面字体','UI font')}</label><span class="hint">${L('苹方（系统自带）→ 鸿蒙黑体 HarmonyOS Sans SC（华为终端有限公司授权使用）→ 微软雅黑 UI','PingFang (system) → HarmonyOS Sans SC (licensed by Huawei Device Co., Ltd.) → Microsoft YaHei UI')}</span></div>
    <div class="set-row"><label>${L('制作','Made by')}</label><span>${L('戏言玩家 与 Muse 好大儿 共同制作','Made by Xiyan Wanjia & Muse Haodaer')}</span></div>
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
  // 大极.后悔箱要一会儿，绝不许静默转圈没反馈。本页在场才写（元素不在就跳过）。
  B.on('quarantine.migrateProgress', (d) => {
    const el = $('#sMsg');
    if (el && d && d.text) el.textContent = d.text;
  });
  $('#sMigCancel').onclick = () => B.call('quarantine.migrateCancel');
  $('#sOpenData').onclick = () => B.call('history.openDataDir');
  // 专清页进页说明重置（v0.3.22.0）：行为组里的开关——点了立刻经桥落盘
  // 并原地翻面（状态字＋按钮字一起换），不走整表保存、不必等「保存设置」。
  const ciBtn = $('#sChatIntroBtn');
  if (ciBtn) ciBtn.onclick = async () => {
    const next = !s.chatIntroDismissed;
    try {
      const r = await B.call('chat.setIntroDismissed', { dismissed: next });
      s.chatIntroDismissed = !!(r && r.chatIntroDismissed);
      const stEl = $('#sChatIntroState');
      if (stEl) stEl.textContent = s.chatIntroDismissed ? L('已设为不再提示', 'Set to stay hidden') : L('打开专清页时先弹出', 'Shown when the page opens');
      ciBtn.textContent = s.chatIntroDismissed ? L('重新显示', 'Show it again') : L('不再提示', 'Don’t show again');
      toast(s.chatIntroDismissed ? L('已设为不再提示。', 'The intro will stay hidden.') : L('下次打开专清页时会先弹说明。', 'The intro will pop up next time you open the chat-cleanup page.'));
    } catch (e) { toast(e.message); }
  };
  // 极.后悔箱密码锁（v0.3.16.0）：设置/改密/关闭三态共用一个弹窗——改密与
  // 关闭都要先验现在的密码（宿主校验，前端只收集）；设置时把两条丑话
  // 在弹窗里再写一遍（防的是手贱点错、不是加密；忘了没找回办法）。
  const lockDlg = (mode) => new Promise((resolve) => {
    const root = $('#modalRoot');
    const titles = { set: L('设置极.后悔箱密码', 'Set Ji Regret Box password'), change: L('修改极.后悔箱密码', 'Change Ji Regret Box password'), disable: L('关闭密码锁', 'Turn off the password lock') };
    root.innerHTML = `<div class="modal-mask"><div class="modal">
      <div class="modal-h">${icon('warn')}${esc(titles[mode])}</div>
      <div class="modal-b plain">
        ${mode !== 'set' ? `<div style="color:var(--muted);margin-bottom:5px">${L('现在的密码', 'Current password')}</div><input type="password" id="lkCur" autocomplete="off" style="margin-bottom:10px">` : ''}
        ${mode !== 'disable' ? `<div style="color:var(--muted);margin-bottom:5px">${mode === 'set' ? L('设置一个密码（至少 4 位）', 'Choose a password (at least 4 characters)') : L('新密码（至少 4 位）', 'New password (at least 4 characters)')}</div><input type="password" id="lkNew" autocomplete="off" style="margin-bottom:10px">
        <div style="color:var(--muted);margin-bottom:5px">${L('再输一次新密码', 'Type the new password again')}</div><input type="password" id="lkNew2" autocomplete="off">` : ''}
        ${mode === 'set' ? `<div style="margin-top:10px;color:var(--warn)">${L('再提醒一遍：这把锁防的是手贱点错，不是加密——文件本体还在硬盘上，绕过极清照样能动；密码只存哈希、找不回来，但真忘了有办法：打开极.后悔箱目录自己处理文件，或清掉设置里的锁记录重设新密码（办法见使用说明「常见问题」）。', 'One more time: this lock guards against misclicks, not encryption — the files stay on the disk and can be reached without JiQing. Only a hash is stored, so the password cannot be recovered — but a forgotten password is not a dead end: open the Ji Regret Box folder and handle the files yourself, or clear the lock record in the settings file and set a new password (see the guide’s FAQ).')}</div>` : ''}
        <div id="lkErr" style="color:var(--danger);margin-top:8px"></div>
      </div>
      <div class="modal-f"><button class="btn" data-act="cancel">${L('取消', 'Cancel')}</button><button class="btn primary" data-act="ok">${mode === 'disable' ? L('关闭密码锁', 'Turn off') : L('确定', 'OK')}</button></div>
    </div></div>`;
    const close = (v) => { root.innerHTML = ''; resolve(v); };
    $('[data-act="cancel"]', root).onclick = () => close(false);
    $('.modal-mask', root).addEventListener('mousedown', (e) => { if (e.target.classList.contains('modal-mask')) close(false); });
    $('[data-act="ok"]', root).onclick = async () => {
      const err = $('#lkErr', root);
      const cur = mode !== 'set' ? $('#lkCur', root).value : '';
      const nw = mode !== 'disable' ? $('#lkNew', root).value : '';
      const nw2 = mode !== 'disable' ? $('#lkNew2', root).value : '';
      if (mode !== 'disable' && nw !== nw2) { err.textContent = L('两次输入的新密码不一样。', 'The two new passwords do not match.'); return; }
      try {
        const r = mode === 'set' ? await B.call('quarantine.lockSet', { password: nw })
          : mode === 'change' ? await B.call('quarantine.lockChange', { currentPassword: cur, password: nw })
            : await B.call('quarantine.lockDisable', { currentPassword: cur });
        if (r.settings) s.quarantineLockSet = !!r.settings.quarantineLockSet;
        toast(r.message);
        close(true);
      } catch (e) { err.textContent = e.message; }
    };
    const first = root.querySelector('input'); if (first) first.focus();
  });
  const bindLock = (sel, mode) => { const b = $(sel); if (b) b.onclick = async () => { if (await lockDlg(mode)) renderSettings(); }; };
  bindLock('#sLockOn', 'set'); bindLock('#sLockChange', 'change'); bindLock('#sLockOff', 'disable');
  // 设置整表保存（保存按钮与主题即时保存共用同一入口一份口径）：主题两维从
  // S.theme 读（控件点选时先落 S.theme 再走这里），darkTheme 冗余带上「实际
  // 生效明暗」，供宿主把老字段同步成用户正看到的样子。
  // AI 字段（v0.3.0）同表带上：Key 输入框留空＝不改，只有「清除 Key」按钮
  // 置起 aiClearPending 时才真清除；主题即时保存也会走这里，AI 字段从 DOM
  // 现读、原样带回，不会把已存的 Key 冲掉。
  let aiClearPending = false;
  let migrating = false;
  const saveSettingsNow = async () => {
    if (migrating) { toast(L('极.后悔箱正在搬迁中，等它搬完再保存。','The Ji Regret Box is being moved — wait until it finishes, then save.')); return null; }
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
      aiRedact: $('#sAiRedact').checked,
      quarantinePassword: ''   // 极.后悔箱密码锁（v0.3.16.0）：默认空＝无密码；锁开着且极.后悔箱三项变了时，下面过闸后才把刚输的密码填进来随表发送
    };
    // 极.后悔箱改址闸（v0.3.8.6）：位置跟当前不一样、且旧位置还有隔离内容时，
    // 先问清是「一起搬过去」还是「只改位置不搬」——绝不许静默改根、让旧
    // 文件看起来像凭空消失。用户取消＝整表都不保存（返回 null，调用方收手）。
    const newRoot = (payload.quarantineRoot || '').trim();
    const curRoot = (s.quarantineRoot || '').trim();
    // 密码锁闸（v0.3.16.0）：锁开着且极.后悔箱三项（位置/保留天数/上限）真
    // 的变了，才先问密码、随整表一起发给宿主校验；只改主题/语言等其它
    // 设置不许被这把锁误伤（宿主同口径再验一次）。取消输密码＝整表不存。
    if (s.quarantineLockSet) {
      const qChanged = (newRoot && newRoot.toLowerCase() !== curRoot.toLowerCase())
        || payload.retentionDays !== s.retentionDays || payload.capGB !== s.capGB;
      if (qChanged) {
        const pwd = await passwordDlg(L('极.后悔箱密码锁', 'Ji Regret Box password lock'), L('极.后悔箱密码锁已开启：修改极.后悔箱的位置、保留天数或上限要先输密码。', 'The Ji Regret Box password lock is on: changing the Ji Regret Box location, retention days or cap needs the password first.'), '');
        if (pwd == null) return null;
        payload.quarantinePassword = pwd;
      }
    }
    if (newRoot && newRoot.toLowerCase() !== curRoot.toLowerCase()) {
      let imp = null;
      try { imp = await B.call('settings.quarantineImpact', { root: newRoot }); } catch (_) { }
      if (imp && imp.changed && imp.hasContent) {
        const choice = await pickDlg({
          title: L('极.后悔箱位置变了','Ji Regret Box location changed'), iconName: 'warn',
          body: `${L('旧位置 ','Old location ')}${curRoot}${L(' 里还有 ',' still holds ')}${imp.fileCount}${L(' 个极.后悔箱文件（共 ',' Ji Regret Box file(s) (')} ${imp.totalText}${L('），是清理时删下来、留着能还原的。',' in total) — files cleaned earlier and kept so they can be restored.')}\n\n${L('一起搬过去','Move everything over')}${L('：文件搬到新位置，逐个按清单校验，全对上了才切换；有一个对不上就整批停下、什么都不动。',': files are moved to the new location and verified one by one against the manifest; only when every one checks out does the switch happen — one mismatch stops the whole move and changes nothing.')}\n${L('只改位置不搬：以后的清理进新位置；旧文件留在旧位置，设置页和极.后悔箱页会一直提示你它们在哪。','Change location only: future cleanups go to the new location; old files stay in the old location, and the Settings and Ji Regret Box pages keep telling you where they are.')}`,
          buttons: [
            { id: 'cancel', text: L('取消','Cancel') },
            { id: 'repoint', text: L('只改位置，不搬','Change location only') },
            { id: 'move', text: L('一起搬过去','Move everything over'), primary: true },
          ]
        });
        if (!choice || choice === 'cancel') return null;
        if (choice === 'move') {
          migrating = true;
          S.migrating = true;
          mascotSync();
          const msgEl = $('#sMsg'); if (msgEl) msgEl.textContent = L('正在搬迁极.后悔箱…','Moving the Ji Regret Box…');
          const mc = $('#sMigCancel'); if (mc) mc.style.display = '';
          try { return await B.call('quarantine.migrate', payload); }
          finally { migrating = false; S.migrating = false; mascotSync(); const mc2 = $('#sMigCancel'); if (mc2) mc2.style.display = 'none'; }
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
    // 极.后悔箱位置以宿主回读为准同步进本页闭包（v0.3.8.6）：不然改完址后
    // 本页再保存还会拿旧位置当「当前」再触发一次改址闸。
    if (r.settings && r.settings.quarantineRoot) s.quarantineRoot = r.settings.quarantineRoot;
    // 保留天数/上限/密码锁状态同口径同步（v0.3.16.0）：不然存完一次后
    // 本页再保存会拿旧值当「当前」，密码锁闸误判成「又改了」白问密码。
    if (r.settings) {
      s.retentionDays = r.settings.retentionDays;
      s.capGB = r.settings.capGB;
      s.quarantineLockSet = !!r.settings.quarantineLockSet;
    }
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
  view.innerHTML = `<div class="view-head"><h1>${L('系统空间','System space')}</h1><span class="sub">${L('这一页管系统占用的大项：页面文件、休眠文件、组件存储、还原点、权限记录日志','The big chunks Windows itself takes, managed here: page file, hibernation file, component store, restore points, permission log')}</span></div><div class="empty">${L('正在读取…','Loading…')}</div>`;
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
  <div class="view-head"><h1>${L('系统空间','System space')}</h1><span class="sub">${L('这一页管系统占用的大项：页面文件、休眠文件、组件存储、还原点、权限记录日志','The big chunks Windows itself takes, managed here: page file, hibernation file, component store, restore points, permission log')}</span></div>
  ${noAdmin ? `<div class="warn-list"><div class="warn-item">${icon('warn')}${L('这一页的修改需要管理员权限。','Changes on this page need administrator rights.')}<button class="link-btn" id="ssElevate">${L('以管理员身份重启','Restart as administrator')}</button></div></div>` : ''}
  <div class="ss-grid">
  <div class="set-group ss-wide"><h2>${L('虚拟内存（页面文件）','Virtual memory (page file)')}</h2>
    <div class="hint" style="margin-bottom:8px">${L('物理内存共 ','Total physical memory ')}${esc(st.totalRamText)}${L('。现在的设置：','. Current settings:')}</div>
    ${pfRows}
    <div class="hint" style="margin:4px 0 8px">${L('建议只在一处设置虚拟内存：多个盘各放一份页面文件纯属浪费，留一处（优先放在快的盘上）就够了。','Set the page file in one place only: keeping one on several drives is a pure waste — a single one (preferably on a fast drive) is enough.')}</div>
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
      <span class="hint">${L('改完重启 Windows 才生效；原设置记入「历史」，照着能改回来。想腾空间：把页面文件移到别的盘（先在新盘设好，再把旧盘改成「不在这个盘放」）。','Takes effect after a Windows restart; the old settings are logged in History so you can change back. To free space: move the page file to another drive (set it up on the new drive first, then set the old drive to None).')}</span></div>
    <div class="pf-warn">${icon('warn')}<span>${L('关于彻底关掉页面文件：极清不提供这个按钮。内存再大，全关也会让部分程序出错、蓝屏时生成不了转储文件，省下的几个 GB 不值得冒这个险。','About turning the page file off completely: JiQing does not offer that button. However much RAM you have, turning it fully off breaks some programs and prevents crash dumps — the few GB saved are not worth the risk.')}</span></div>
  </div>
  <div class="set-group"><h2>${L('休眠文件（hiberfil.sys）','Hibernation file (hiberfil.sys)')}</h2>
    <div class="set-row"><label>${L('当前状态','Current state')}</label><span>${st.hibernateEnabled ? L('休眠开着','Hibernation is on') : L('休眠已关闭','Hibernation is off')}${st.hiberfilText ? `${L(' · 休眠文件占 ',' · hibernation file takes ')}${esc(st.hiberfilText)}` : ''}${L(' · 快速启动',' · Fast startup ')}${st.fastStartup ? L('开着','on') : L('已关','off')}</span></div>
    <div class="set-row"><label></label><button class="btn ${st.hibernateEnabled ? 'danger' : 'primary'}" id="hibBtn" ${noAdmin ? 'disabled' : ''}>${st.hibernateEnabled ? L('关闭休眠','Turn off hibernation') : L('开启休眠','Turn on hibernation')}</button>
      <span class="hint">${L('关掉休眠立刻删掉休眠文件腾出空间，但「快速启动」也跟着关（它靠休眠文件加速开机）；睡眠/关机不受影响。','Turning hibernation off deletes the hibernation file at once, but Fast startup turns off too (it uses that file to boot faster); sleep and shutdown are unaffected.')}</span></div>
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
    <div class="hint" style="margin-bottom:8px">${L('还原点存在卷影存储里，攒多了能占十几 GB。这里只列清单和用量，删除走系统官方接口（WMI），不手工碰卷影目录。','Restore points live in shadow storage and can add up to tens of GB. Only the list and usage are shown; deletion uses the official system interface (WMI), never manual edits to shadow folders.')}</div>
    <div id="shadowBox"><div class="hint">${L('正在读取还原点…','Loading restore points…')}</div></div>
  </div>
  <div class="set-group"><h2>${L('权限记录日志膨胀（专项体检）','Permission-log bloat (targeted check)')}</h2>
    <div class="hint" style="margin-bottom:8px">${L('Windows 有个已知毛病：记录「哪个应用用过摄像头、麦克风」的服务（camsvc）有个日志文件 CapabilityAccessManager.db-wal 只涨不缩，一天约 2 GB，有实测涨到几百 GB。微软已在系统更新里修了。这里专门检查这一个文件。','A known Windows flaw: the service recording which apps used your camera/microphone (camsvc) has a log file, CapabilityAccessManager.db-wal, that only grows — about 2 GB a day, hundreds of GB in some measured cases. Microsoft fixed it in a system update. This section checks that one file.')}</div>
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
    box.innerHTML = `<div class="hint">${L('未开启系统保护：没有还原点、没有卷影存储，这里没有可清的空间。想开启，去系统设置里给系统盘打开「系统保护」（设置 → 系统 → 系统信息 → 系统保护）。','System protection is off: no restore points, no shadow storage — nothing to free here. To enable it, turn on System Protection for the system drive in Windows settings (Settings → System → About → System protection).')}</div>`;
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
    <div class="hint">${L('这是「卷影总账」：里面不只有还原点，还有文件「以前版本」和备份软件的卷影副本。所以删完还原点还剩不少是正常的，不是没删干净。想压住总量，把上限调到合理值：超了系统会自己从最旧的开始删。','This is the shadow ledger: it holds more than restore points — also file previous versions and backup software’s shadow copies. So storage staying sizeable after deleting restore points is normal, not a failed cleanup. To cap the total, set a sensible limit: Windows deletes the oldest shadows itself when over.')}</div>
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
    <div class="hint">${L('你这台的构建还没包含官方修复：先去「设置 → Windows 更新」装最新补丁并重启，系统会自己清掉这个文件。现在手工删也会再涨回来，所以这里不给清理按钮——先打补丁。','This PC’s build does not yet include the official fix: install the latest updates in Settings → Windows Update and restart — Windows clears the file itself. Deleting it by hand now would just let it grow back, so there is no cleanup button here — patch first.')}</div>`;
    return;
  }
  const readyHint = cam.fixed === true
    ? L('官方修复你这台已经有了，只是这个文件还没清。走下面的专项清理：停掉 camsvc 服务，只删这一个日志文件（.db-wal），再把服务启回来。数据库本体（.db，权限记录都在里面）绝不碰。','Your PC already has the official fix; this file was just never cleared. Use the targeted cleanup below: stop the camsvc service, delete only this log file (.db-wal), then start the service again. The database itself (.db, where the permission records live) is never touched.')
    : L('你这台的构建不在已知名单里，说不清含没含修复；文件已经这么大，先走下面的专项清理腾空间。删完又涨回来，就是补丁还没到——去「设置 → Windows 更新」打上最新补丁。专项清理只删日志文件（.db-wal），数据库本体（.db）绝不碰。','This PC’s build is not on the known list, so it is unclear whether the fix is in; the file is this large, so run the targeted cleanup below first. If it grows back, the fix has not reached this PC — install the latest updates in Settings → Windows Update. The targeted cleanup deletes only the log file (.db-wal); the database itself (.db) is never touched.');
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
      body: `${L('将清理 CapabilityAccessManager.db-wal（现在 ','Will clean CapabilityAccessManager.db-wal (currently ')}${cam.walText}${L('）。\n\n做法：停掉 camsvc 服务 → 只删这一个 .db-wal 日志文件 → 重启服务。数据库本体（.db）和 .db-shm 绝不碰，权限记录都在本体里，不会丢。\n\n动手前建议先备份重要数据。另有极少数个案反馈，做完后出现过「设置」页闪退或 Wi-Fi 列表异常——先重启电脑，一般能恢复；还不行就检查系统更新是否装全。',').\n\nMethod: stop the camsvc service → delete only this one .db-wal log file → restart the service. The database itself (.db) and .db-shm are never touched; permission records live in the database and are not lost.\n\nBack up important data first. A few rare reports mention Settings crashing or Wi-Fi list glitches afterwards — restart the PC first, which usually fixes it; if not, check system updates are fully installed.')}`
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


// 指南配图（v0.3.28.0 图文版）：每节一张按真界面画的示意图——不是截图，
// 是照着界面版式画的简化图，数据全是中性示例（示例数字、2024 年日期、
// D:\Tencent Files 这类公开示例路径），不带任何真机信息。颜色全走主题
// 变量（.gf-* 类在 app.css），明暗两套底都看得清；字号按 640 宽画布取
// 20/16，缩到手机宽也认得出大意。
function guideFig(n) {
  const F = (inner, h) => `<div class="guide-fig"><svg viewBox="0 0 640 ${h || 190}" role="img" aria-hidden="true"><rect class="gf-box" x="4" y="4" width="632" height="${(h || 190) - 8}" rx="14"/>${inner}</svg></div>`;
  const tx = (x, y, s, c) => `<text class="gf-tx ${c || ''}" x="${x}" y="${y}">${s}</text>`;
  const sm = (x, y, s, c) => `<text class="gf-sm ${c || ''}" x="${x}" y="${y}">${s}</text>`;
  const bar = (x, y, w, c) => `<rect class="gf-bar ${c || ''}" x="${x}" y="${y}" width="${w}" height="16" rx="8"/>`;
  const chip = (x, y, w, s, c) => `<rect class="gf-chip" x="${x}" y="${y}" width="${w}" height="34" rx="17"/>${sm(x + w / 2, y + 22, s, (c || '') + ' gf-mid')}`;
  const arrow = (x1, x2, y) => `<line class="gf-arrow" x1="${x1}" y1="${y}" x2="${x2}" y2="${y}"/><polygon class="gf-arrowhead" points="${x2},${y} ${x2 - 10},${y - 5} ${x2 - 10},${y + 5}"/>`;
  switch (n) {
    case 1: return F([0, 1, 2].map((i) => {
      const y = 34 + i * 52, cols = ['gf-ok', 'gf-warn', 'gf-info'];
      const names = [L('一档 · 默认勾选', 'Tier 1 · ticked by default'), L('二档 · 先看说明再勾', 'Tier 2 · read first, then tick'), L('三档 · 只报告，不动手', 'Tier 3 · report only')];
      const sizes = ['12.40 GB', '3.26 GB', '8.05 GB'];
      return `<circle class="${cols[i]}" cx="40" cy="${y}" r="10"/>${tx(64, y + 7, names[i])}${sm(560, y + 6, sizes[i])}`;
    }).join(''));
    case 2: {
      const steps = [L('扫描', 'Scan'), L('预览确认', 'Preview'), L('进极.后悔箱', 'Ji Regret Box'), L('出报告', 'Report')];
      return F(steps.map((s, i) => {
        const x = 28 + i * 152;
        return `<rect class="gf-chip" x="${x}" y="72" width="128" height="46" rx="12"/>${tx(x + 64, 102, s, 'gf-mid')}` + (i < 3 ? arrow(x + 132, x + 148, 95) : '');
      }).join(''));
    }
    case 3: return F(`<rect class="gf-chip" x="196" y="26" width="248" height="42" rx="12"/>${tx(320, 54, L('一批极.后悔箱里的文件', 'One batch in the Ji Regret Box'), 'gf-mid')}`
      + chip(36, 116, 168, L('还原回原地', 'Restore'), 'gf-ok') + chip(236, 116, 168, L('彻底删除', 'Delete for good'), 'gf-bad') + chip(436, 116, 168, L('到期自动清', 'Auto-clear'), 'gf-warn')
      + [120, 320, 520].map((x) => `<line class="gf-line" x1="320" y1="68" x2="320" y2="88"/><line class="gf-line" x1="120" y1="88" x2="520" y2="88"/><line class="gf-line" x1="${x}" y1="88" x2="${x}" y2="112"/><polygon class="gf-arrowhead" points="${x},116 ${x - 5},106 ${x + 5},106"/>`).join(''));
    case 4: return F(`<circle class="gf-ring" cx="92" cy="95" r="34"/><rect class="gf-lockbody" x="66" y="88" width="52" height="40" rx="8"/>${tx(150, 84, L('只锁四件危险动作', 'Guards four risky actions only'))}${sm(150, 116, L('只防误触，不加密文件', 'Misclick guard — files are not encrypted'), 'gf-mut')}`
      + chip(150, 140, 108, L('还原', 'Restore')) + chip(270, 140, 108, L('彻底删除', 'Purge')) + chip(390, 140, 108, L('清空极.后悔箱', 'Empty')) + chip(510, 140, 108, L('专清直删', 'Direct del.')));
    case 5: return F(`<rect class="gf-chip" x="28" y="24" width="280" height="66" rx="12"/>${tx(48, 52, 'QQ')}${sm(48, 78, '86.20 GB · ' + L('示例', 'example'), 'gf-mut')}<rect class="gf-chip" x="332" y="24" width="280" height="66" rx="12"/>${tx(352, 52, L('微信', 'WeChat'))}${sm(352, 78, '12.35 GB · ' + L('示例', 'example'), 'gf-mut')}`
      + sm(28, 128, L('清理模式：按月清理', 'Mode: clean by month'), 'gf-mut')
      + chip(28, 140, 118, '2024-01') + chip(158, 140, 118, '2024-02') + chip(288, 140, 118, '2024-03') + sm(430, 162, L('勾哪几个月清哪几个月', 'Ticked months only'), 'gf-mut'));
    case 6: return F(`<circle class="gf-ring2" cx="104" cy="95" r="52"/><circle class="gf-ring1" cx="104" cy="95" r="52"/>${tx(104, 104, '68%', 'gf-mid')}`
      + sm(196, 52, L('应用缓存', 'App caches'), 'gf-mut') + bar(196, 60, 300)
      + sm(196, 96, L('日志与临时文件', 'Logs & temp files'), 'gf-mut') + bar(196, 104, 190)
      + sm(196, 140, L('回收站', 'Recycle bin'), 'gf-mut') + bar(196, 148, 110));
    case 7: return F(sm(28, 40, 'D:\\', 'gf-mut') + bar(120, 26, 330) + sm(470, 42, '40.00 GB')
      + sm(28, 76, 'D:\\Tencent Files', 'gf-mut') + bar(190, 62, 240) + sm(470, 78, '25.60 GB')
      + sm(28, 112, 'D:\\WeChat Files', 'gf-mut') + bar(190, 98, 130) + sm(470, 114, '9.80 GB')
      + `<line class="gf-line" x1="28" y1="140" x2="612" y2="140"/>` + tx(28, 172, L('对账单：账面合计 ≈ 整盘已用', 'Statement: ledger total ≈ drive used'), 'gf-ok'));
    case 8: return F(chip(28, 30, 150, L('名字', 'Names')) + chip(190, 30, 150, L('大小', 'Sizes')) + chip(352, 30, 150, L('文件数', 'File counts'))
      + sm(28, 96, L('只发这些元数据', 'Only this metadata is sent'), 'gf-mut') + arrow(300, 380, 92)
      + `<rect class="gf-chip" x="392" y="70" width="220" height="46" rx="12"/>${tx(502, 100, L('AI 给建议', 'AI advises'), 'gf-mid')}`
      + chip(28, 140, 240, L('文件内容不发', 'File contents never sent'), 'gf-bad') + sm(300, 162, L('它没有删除权', 'It cannot delete anything'), 'gf-mut'));
    case 9: return F([0, 1, 2].map((i) => {
      const x = 28 + i * 204, cols = ['gf-ok', 'gf-info', 'gf-warn'];
      const names = [L('还在装的', 'Still installed'), L('系统组件', 'System parts'), L('疑似残留', 'Suspected leftovers')];
      const subs = [L('自动分开', 'Sorted out'), L('自动分开', 'Sorted out'), L('列出来给你看', 'Listed for you')];
      return `<rect class="gf-chip" x="${x}" y="40" width="188" height="80" rx="12"/><circle class="${cols[i]}" cx="${x + 26}" cy="66" r="8"/>${tx(x + 44, 74, names[i])}${sm(x + 16, 104, subs[i], 'gf-mut')}`;
    }).join('') + sm(28, 160, L('这里只看和报告，不删任何东西', 'Look and report only — nothing is deleted here'), 'gf-mut'));
    case 10: return F(sm(28, 48, 'D:\\' + L('示例', 'Example') + '\\cache\\a.dat', 'gf-mut')
      + chip(28, 76, 150, L('程序占用中', 'In use')) + chip(190, 76, 150, L('权限不够', 'No permission')) + chip(352, 76, 150, L('路径太长', 'Path too long'))
      + sm(28, 148, L('逐个文件说清为什么删不掉、该怎么办', 'Says why each file resists, and what to do'), 'gf-mut'));
    case 11: {
      const names = [L('还原点', 'Restore points'), L('更新组件', 'Update parts'), L('事件日志', 'Event logs'), L('内存转储', 'Memory dumps'), L('休眠文件', 'Hibernation')];
      return F(names.map((s, i) => {
        const x = 24 + (i % 3) * 204, y = 26 + Math.floor(i / 3) * 74;
        return `<rect class="gf-chip" x="${x}" y="${y}" width="188" height="56" rx="12"/>${tx(x + 94, y + 36, s, 'gf-mid')}`;
      }).join(''));
    }
    case 12: return F([0, 1].map((i) => {
      const y = 30 + i * 66;
      return sm(28, y + 24, '2024-05-0' + (i + 1) + ' · ' + (i ? '2.40 GB' : '5.18 GB'), 'gf-mut')
        + chip(380, y, 104, L('还原', 'Restore'), 'gf-ok') + chip(496, y, 116, L('彻底删除', 'Purge'), 'gf-bad');
    }).join('') + sm(28, 176, L('到期没人管的批次会自动清掉', 'Expired batches clear themselves'), 'gf-mut'));
    case 13: return F([0, 1, 2].map((i) => {
      const y = 36 + i * 50;
      return `<circle class="gf-info" cx="44" cy="${y}" r="7"/>${sm(68, y + 6, '2024-0' + (5 - i) + '-1' + i + ' · ' + L('清了', 'Freed') + ' ' + ['12.40 GB', '3.26 GB', '860 MB'][i])}`;
    }).join('') + sm(68, 186 - 30, L('点一行展开看详情和报告原文', 'Click a row for details and the full report'), 'gf-mut'));
    case 14: return F([0, 1, 2].map((i) => {
      const y = 34 + i * 52;
      const names = [L('极.后悔箱保留', 'Keep Ji Regret Box'), L('极.后悔箱上限', 'Ji Regret Box cap'), L('界面字体大小', 'UI font size')];
      const vals = ['7 ' + L('天', 'days'), '20 GB', L('标准', 'Standard')];
      return `${tx(28, y + 7, names[i])}${sm(520, y + 6, vals[i])}<rect class="gf-track" x="330" y="${y - 8}" width="150" height="10" rx="5"/><circle class="gf-knob" cx="${360 + i * 30}" cy="${y - 3}" r="11"/>`;
    }).join(''));
    case 15: {
      const names = [L('干活', 'Working'), L('分析', 'Analysing'), L('完成', 'Done'), L('待机', 'Idle'), L('看历史', 'History')];
      return F(names.map((s, i) => {
        const x = 76 + i * 122;
        return `<circle class="gf-ring" cx="${x}" cy="76" r="30"/>${tx(x, 84, 'Q', 'gf-mid gf-ac')}${sm(x, 140, s, 'gf-mid')}`;
      }).join('') + sm(320, 172, L('侧边栏的小极会跟着软件状态换样子', 'The sidebar XiaoJi changes with the app state'), 'gf-mid gf-mut'));
    }
    case 16: return F([0, 1, 2].map((i) => {
      const y = 36 + i * 50;
      const names = [L('项目地址：亮字，点一下打开', 'Project link: bright, click to open'), L('检查更新：只提醒，不自动下载', 'Updates: notify only, never auto-download'), L('一键反馈：不用注册、不用开浏览器', 'Feedback: no account, no browser')];
      return `<circle class="gf-ac" cx="44" cy="${y}" r="7"/>${tx(68, y + 7, names[i])}`;
    }).join(''));
    case 17: return F([L('为什么不清理注册表？', 'Why no registry cleaning?'), L('密码忘了怎么办？', 'Forgot the password?'), L('问 AI 会发文件吗？', 'Does Ask AI send files?'), L('为什么没有重复文件查找？', 'Why no duplicate finder?'), L('实测差对不上怎么办？', 'Measured gap looks off?'), L('删错了还能救吗？', 'Cleaned the wrong thing?')].map((s, i) => {
      const x = 24 + (i % 2) * 304, y = 22 + Math.floor(i / 2) * 54;
      return `<rect class="gf-chip" x="${x}" y="${y}" width="292" height="42" rx="12"/>${sm(x + 16, y + 27, s)}`;
    }).join(''), 182);
    default: return '';
  }
}

// ---------------- 使用说明（v0.3.23.0 独立成页） ----------------
// 照极播使用教程的形制（用户 14:40 亲令）：一句总起＋带中文序号的
// 分节＋逐项详解＋末尾常见问题。原 .22 指南 12 节的定版措辞照搬
// 重排，只按新形制补序号、补逐项（三档逐档/专清四模式/极.后悔箱逐项/
// 逐页一节/设置逐项）；入口只留关于页一处（14:42 亲定）。
// v0.3.24.0 补全（用户 15:58 亲点「没把功能介绍全」）：逐页逐控件逐
// 设置项盘点后补齐——首页的圆环/进度/明细动作/两个 AI 入口/用户文件
// 区、空间分析的对账单与节点动作、系统空间五件逐项、设置的六组逐项
// 全部落节；新增「十六、关于页与反馈」，常见问题顺延为十七。密码锁
// 的说法按实话口径改（16:04 亲点）：密码找不回、但锁不是加密——FAQ
// 里写清打开极.后悔箱目录自理与清 settings.json 锁记录重设两条路。
function renderGuide() {
  const view = $('#view');
  view.innerHTML = `
  <div class="view-head"><h1>${L('使用说明','User guide')}</h1><span class="sub">${L('极清的完整说明书','The full JiQing manual')}</span></div>
  <p style="margin-bottom:12px"><button class="link-btn" id="gdBack">${L('← 回到关于','← Back to About')}</button></p>
  <div class="set-group about-group">
    <div class="guide-sec"><p>${L('功能攒得不少了，这一页逐项讲清：每样东西干什么、怎么用、哪条线不能碰。第一次用极清，先把这一页看完再动手。','There are quite a few features by now, so this page goes through them item by item: what each does, how to use it, and where the lines are. New to JiQing? Read this page before your first cleanup.')}</p></div>
    <div class="guide-sec"><h3>${L('一、先认三档','1. First, the three tiers')}</h3>
      ${guideFig(1)}
    <p>${L('首页和专清页的每一项都分了档，动手前先认档。一档默认勾着，基本是缓存这类删了能自己长回来的东西，放心清。二档默认不勾，要你看清了自己勾——东西可能还有点用。三档只报告：只报占了多大，永远不给删除入口，像聊天记录、备份这种可能是唯一副本的东西，极清不替你做这个主。','Every item on Home and on the QQ/WeChat page carries a tier — check the tier before you touch anything. Tier 1 is ticked by default: mostly caches and the like that grow back on their own, safe to clean. Tier 2 is unticked by default and waits for you to tick it after a good look — the stuff may still be useful. Tier 3 is report-only: it tells you the size and never offers a delete entry — for things like chat history and backups that may be the only copy in existence, JiQing will not make that call for you.')}</p>
    <p><b>${L('一档：','Tier 1: ')}</b>${L('默认勾着。都是缓存这一类：浏览器缓存、软件缓存、着色器缓存、缩略图缓存——删掉之后软件自己会重新生成，顶多下次打开慢一点。放心清。','Ticked by default. All caches: browser caches, app caches, shader caches, thumbnail caches — the app rebuilds them on its own after deletion; at worst the next launch is a little slower. Clean away.')}</p>
    <p><b>${L('二档：','Tier 2: ')}</b>${L('默认不勾。东西可能还有点用，删了就真没了——像聊天里收的视频、软件存下来的离线内容。要清，先看清这一项到底是什么，确认不要了再自己勾上。','Unticked by default. The stuff may still be useful, and once deleted it is gone — videos received in chats, offline content an app saved. Look at what the item actually is first, and tick it yourself only when you are sure.')}</p>
    <p><b>${L('三档：','Tier 3: ')}</b>${L('只报告。永远不给删除入口，只报占了多大：聊天记录的数据库、消息备份、别人传给你的文件——可能是唯一副本的东西都在这一档。想给它们瘦身，用原软件自带的管理功能。','Report only. Never a delete entry, only the size: chat-history databases, message backups, files other people sent you — anything that may be the only copy lives here. To slim those down, use the management tools built into the original app.')}</p></div>
    <div class="guide-sec"><h3>${L('二、清理是怎么走的','2. How a cleanup runs')}</h3>
      ${guideFig(2)}
    <p>${L('先扫描出清单，你在预览里看清楚、勾好，点确认之后才真正动手。清理时某个软件还开着，它那一项会被跳过（比如 QQ 还开着，它的缓存就清不动），关掉再清就行。清完有报告：实际释放了多少、哪些被跳过、为什么，都写在里面。','A scan lists everything first; you read the preview, tick what you want, and only the confirm click starts deleting. If some app is still running during cleanup, its item is skipped (QQ still open means its cache cannot be touched) — close it and clean again. Afterwards there is a report: how much was actually freed, what was skipped, and why.')}</p>
    <p>${L('确认不是点一下就完事：带「单独确认」标记的项（比如旧系统残留）会自己先弹一道；二档项会逐项把代价摆出来让你点头；最后一道总确认把这次要清的每一项和总量再列一遍。哪一道点「取消」都不动手。清理开始之后也能中途取消：已经处理完的照常落账、进极.后悔箱，没轮到的不动，账和磁盘对得上。','Confirmation is not a single click: items marked “separate confirmation” (leftovers of an old Windows install, for one) pop their own dialog first; tier-2 items present their cost one by one for your nod; and a final overall confirmation lists every item and the total once more. Cancelling at any step means nothing is touched. You can also cancel mid-cleanup: what is already processed is booked as usual and sits in Ji Regret Box, what was not reached stays untouched — the ledger always matches the disk.')}</p>
    <p>${L('设置里有个「演习模式」（行为一组，默认关）：开着点清理，只走一遍流程出演习报告，一个文件都不真动。第一次用、或者拿不准某项清了会怎样，先开演习跑一遍看看。','Settings has a dry-run mode (Behaviour group, off by default): with it on, a cleanup walks the whole flow and produces a dry-run report without touching a single file. First time using JiQing, or unsure what cleaning an item would do? Turn dry-run on and take it for a spin first.')}</p></div>
    <div class="guide-sec"><h3>${L('三、极.后悔箱是后悔药','3. Ji Regret Box is the undo button')}</h3>
      ${guideFig(3)}
    <p>${L('删下来的文件先进极.后悔箱躺着，不直接消失。默认保留 7 天（在设置页「极.后悔箱」一组里能改，1 到 30 天），这段时间去左侧「极.后悔箱」页，选中就能原样还原。只有你亲手点了「彻底删除」、或者到期被自动清掉，才是真的没了。极.后悔箱装满时，会从最旧的批次开始淘汰。例外只有一处：QQ/微信专清的整批要是超过极.后悔箱剩下的可用额装不下（可用额＝上限减掉里面已经存着的量；比如群图片上百 GB），会整批直接删除、不进极.后悔箱——真到那一步，清理前会有大字确认，历史里也会标注清楚。','Deleted files go to Ji Regret Box first instead of vanishing. They are kept 7 days by default (changeable in the Ji Regret Box group on the Settings page, 1 to 30 days); during that time, open the Ji Regret Box page in the sidebar and restore anything as it was. Only your own click on permanent deletion, or automatic clearing after expiry, makes them truly gone. When Ji Regret Box fills up, the oldest batches are dropped first. There is exactly one exception: a QQ/WeChat cleanup batch that exceeds the room left in Ji Regret Box (the cap minus what is already held; group pictures can run past a hundred GB) is deleted directly instead of being held — and when that happens, a big-print confirmation appears first, and the history entry says so plainly.')}</p>
    <p><b>${L('保留天数：','Retention days: ')}</b>${L('文件在极.后悔箱躺多久，默认 7 天，在设置页「极.后悔箱」一组里改，1 到 30 天。','How long files stay in Ji Regret Box: 7 days by default, changeable from 1 to 30 days in the Ji Regret Box group on the Settings page.')}</p>
    <p><b>${L('上限：','Cap: ')}</b>${L('极.后悔箱最多占多少地方，同样在设置里改（默认 20 GB，最小 1 GB；填 0 不生效、会保留原值——上限是道保险丝，没有「不限」这个选项）。新批次装不下时，先从最旧的批次开始淘汰腾地方。','How much room Ji Regret Box may take at most, also set on the Settings page (20 GB by default, minimum 1 GB; entering 0 does not take effect and keeps the old value — the cap is a fuse, and there is no “unlimited” option). When a new batch does not fit, the oldest batches are dropped first to make room.')}</p>
    <p><b>${L('到期淘汰：','Expiry: ')}</b>${L('躺满保留天数的批次会被自动清掉——这一次是真的删了，不再留。','A batch that has stayed its full retention is cleared automatically — that time it is really deleted, nothing kept.')}</p>
    <p><b>${L('还原：','Restore: ')}</b>${L('在左侧「极.后悔箱」页里选中批次（或者展开挑批次里的单个文件）点还原，原样放回它原来的位置。','On the Ji Regret Box page in the sidebar, select a batch (or expand it and pick single files) and restore — everything goes back to exactly where it was.')}</p>
    <p><b>${L('彻底删除：','Permanent deletion: ')}</b>${L('在极.后悔箱页里亲手点，立刻真删，不等到期，删完找不回来。','Your own click on the Ji Regret Box page: deleted for real, right away, no waiting for expiry, and no way back.')}</p>
    <p><b>${L('位置：','Location: ')}</b>${L('极.后悔箱默认放在一块本地盘根目录下的 CDiskCleanerQuarantine 文件夹里（哪块盘由程序按本机情况选，当前实际位置写在设置页和极.后悔箱页顶上）。在设置页「极.后悔箱」一组里能改位置、也能一键恢复默认。改位置时老批次会跟着搬过去；万一没搬干净，设置页和极.后悔箱页都会留一行提示告诉你旧位置还剩什么，按提示把位置改回去就能还原那批。','Ji Regret Box defaults to a CDiskCleanerQuarantine folder at the root of one of your local drives (the app picks the drive from what this PC has; the current location is shown at the top of the Settings page and the Ji Regret Box page). The Ji Regret Box group on the Settings page can move it or restore the default. Moving takes the existing batches along; if anything is left behind, both pages keep a note saying what remains at the old location — set the location back to that path and that batch can be restored.')}</p>
    <p><b>${L('删一半失败了：','If a permanent deletion fails halfway: ')}</b>${L('彻底删除是逐个文件删的：哪个文件删不掉（被占用、被拒绝），报错会指名是哪个文件、什么原因；已经删掉的就删掉了，没删掉的还留在批次里，批次不会从账上消失——把占用的程序关掉，再点一次彻底删除就能删完，或者改走还原把剩下的拿回来。','Permanent deletion works file by file: if a file cannot be deleted (in use, access denied), the error names the file and the reason; what is already deleted is gone, what remains stays in the batch, and the batch never vanishes from the books — close whatever holds the file and click permanent deletion again to finish, or restore what is left instead.')}</p></div>
    <div class="guide-sec"><h3>${L('四、极.后悔箱密码锁','4. The Ji Regret Box password lock')}</h3>
      ${guideFig(4)}
    <p>${L('可开可不开。开了只拦几件危险事：极.后悔箱的彻底删除、还原，和改极.后悔箱设置（位置、保留天数、上限），外加专清整批直删（见五）；平时的扫描、清理、看清单都不拦。丑话说在前：这把锁防的是家里人手贱点错，不是加密——文件本体还躺在硬盘上，懂的人绕开极清照样能动。密码只存哈希、原密码找不回来；但锁只是极清自己的一道软件关卡，真忘了不是死路：极.后悔箱文件就是普通文件，打开极.后悔箱目录自己就能处理；想恢复正常用锁，清掉设置文件里的锁记录就能重设新密码——具体步骤写在最后一节常见问题的「密码锁的密码忘了怎么办」里。输错密码不锁定、不惩罚，报错了再试就行；到期自动清理是程序自己的事，不经这把锁，锁开着照样按时清。','Optional. When on, it guards only a few dangerous actions: permanent deletion in Ji Regret Box, restoring from Ji Regret Box, changing Ji Regret Box settings (location, retention days, cap), and a direct-deleted QQ/WeChat batch (see section 5). Everyday scanning, cleaning and viewing stay open. The ugly truth up front: this lock guards against a family member misclicking — it is not encryption; the files themselves still sit on the disk and can be reached without JiQing. Only a hash of the password is stored, so the password itself cannot be recovered — but the lock is only a software gate inside JiQing, and forgetting it is not a dead end: the files in the Ji Regret Box are ordinary files you can handle yourself by opening the Ji Regret Box folder, and to use the lock normally again you can clear the lock record in the settings file and set a new password — the steps are in the FAQ at the end (“I forgot the lock password — now what?”). A wrong password never locks you out or punishes you; just try again. Automatic expiry is the app’s own housekeeping and does not pass through this lock — it runs on schedule with the lock on.')}</p></div>
    <div class="guide-sec"><h3>${L('五、QQ/微信专清','5. QQ/WeChat cleanup')}</h3>
      ${guideFig(5)}
    <p>${L('QQ 和微信的东西不在首页扫，全在左侧「QQ/微信专清」页，进页也不会自动扫。先看页首的数据根对不对：数据在默认位置的什么都不用加；挪过盘的，把新位置加进来（手输或者点「选择文件夹…」都行）。然后自己点「开始扫描」，结果按账号分开出数。能清的项目带四种清理模式：全部删除、仅删 30 天前、按月勾选、不删除，选过的模式会记住。页面下方的报告区有四样只报不删：聊天数据库、消息备份、接收文件、群文件——数据库就是聊天记录本体，想给它瘦身，请用 QQ、微信自带的存储空间管理。再补一句量级的事：这一页动不动上百 GB，整批超过极.后悔箱剩下的可用额（上限减掉已存量）装不下时，会整批直接删除、不进极.后悔箱、找不回来；清理之前会再弹一道大字确认，把总量、文件数和每一项的模式摆明。第一次打开这一页时，也会先弹一页说明讲这件事（勾了「不再提示」就不再弹，设置页行为组里能重新打开）。','QQ and WeChat data is not scanned on Home at all — it lives on the QQ/WeChat cleanup page in the sidebar, and that page never scans on its own either. First check the data root at the top of the page: if your data sits in the default location there is nothing to add; if you moved it to another drive, add the new location (type it, or use the Browse… button). Then click Start scan yourself; results are broken down by account. Cleanable items carry four clean modes — delete all, only older than 30 days, pick months, or do not delete — and the mode you pick is remembered. The report zone at the bottom holds four report-only items: chat databases, message backups, received files and group files. The database is your chat history itself — to slim it down, use the storage management built into QQ or WeChat. One more thing about scale: this page routinely runs past a hundred GB, so when a whole batch exceeds the room left in Ji Regret Box (the cap minus what is already held) it is deleted directly — no Ji Regret Box, no way back — with one more big-print confirmation first, spelling out the total, the file count and each item’s mode. The first time you open this page, an intro note explains exactly this (tick “don’t show again” to silence it; the Behaviour group on the Settings page can bring it back).')}</p>
    <p><b>${L('全部删除：','Delete all: ')}</b>${L('这一项这次扫到的文件全清。适合缩略图缓存这种纯缓存——反正打开聊天软件它自己还会重新生成。','Every file this item found this time is cleaned. Right for pure caches like thumbnails — the chat app rebuilds them on its own anyway.')}</p>
    <p><b>${L('仅删 30 天前：','Only older than 30 days: ')}</b>${L('只清最后修改时间在 30 天之前的文件，最近一个月的留着。聊天图片、视频平时还会往回翻看，新的先留着；真正占地方的大头是攒了很久的旧文件。拿不准选哪个，先选这个。','Only files last modified more than 30 days ago are cleaned; the last month stays. Chat pictures and videos get looked back at while they are recent, so keep those; the real space hog is the old pile. When in doubt, pick this one.')}</p>
    <p><b>${L('按月清理：','Clean by month: ')}</b>${L('把这一项的文件按月份分组列出来，你勾哪几个月就清哪几个月，其余月份不动。想只清掉某几个老月份、又怕误伤整段的时候用这个。月份签下面有「全选」和「取消全选」两个按钮，只管当前这一项的月份：月份多的时候批量勾、批量取消，不用一个个点。','The item’s files are listed grouped by month; tick the months you want cleaned and only those go. For clearing a few old months without touching the rest. Under the month chips sit Select all and Select none buttons that act only on this item’s months — bulk-tick or bulk-clear when there are many months, instead of clicking one by one.')}</p>
    <p><b>${L('不删除：','Do not delete: ')}</b>${L('这一项这次不碰：勾了它也不会被清，不计入已选合计，清理的确认弹窗里也不会出现它。用法是单挑：想只删图，就把视频那一项设成不删除；想只删视频，就把图片设成不删除。模式会记住，下次扫描还是这个选择——真要清它的时候，记得先把模式改回来。','This item is left completely alone this time: even ticked, it is not cleaned, does not count into the selected total, and does not appear in the cleanup confirmation. It is for picking one kind only: to delete just the pictures, set the videos to Do not delete; to delete just the videos, set the pictures to Do not delete. The choice is remembered and still there at the next scan — when you do want the item cleaned, remember to switch its mode back first.')}</p>
    <p><b>${L('按账号选：','Pick by account: ')}</b>${L('一台电脑登过几个号，卡片上每个账号一个颜色。点绿色的「选择账号」按钮，勾哪几个号就只清哪几个号，没勾的账号一点不动；选好后卡片上会写明已选择哪几个、合计多大。','If several accounts have signed in on this PC, each account gets its own colour on the card. Click the green “Choose accounts” button and tick the accounts to clean — only those are touched, the rest stay as they are. The card then spells out which accounts are selected and the total size.')}</p>
    <p>${L('数据根再多说两句：加错了、或者某个根现在不存在了，页面上会标出来，删掉那一行就行，不影响别的根。加完或删完数据根，相关的项会自动重新扫描，不用整页重扫。QQ 和微信是两组根，各加各的；同一个根加给任意一项，这一族的兄弟项都会一起去那边找。','Two more words on data roots: a root added by mistake, or one that no longer exists, is marked as such on the page — just remove that line; the other roots are unaffected. After adding or removing a root, the affected items rescan themselves automatically — no full-page rescan. QQ and WeChat keep separate root lists; a root added to any one item is shared by its siblings in the same family.')}</p>
    <p>${L('再补一句锁的事：开了极.后悔箱密码锁时，上面说的整批直删动手之前也要先输一次密码，和极.后悔箱里的彻底删除是同一把锁；锁没开（默认）时不问，照旧走大字确认那一道。','One more word about the lock: with the Ji Regret Box password lock on, a direct deletion like the above asks for the password first — the same lock as permanent deletion in Ji Regret Box. With the lock off (the default), nothing is asked and the big-print confirmation is the only gate, as before.')}</p></div>
    <div class="guide-sec"><h3>${L('六、首页','6. Home')}</h3>
      ${guideFig(6)}
    <p>${L('首页管的是系统和常用软件那一摊：浏览器、显卡和各种软件的缓存，还有系统更新留下的残留。点「扫描」，清单按项列出来——每项标了档、大小、文件数，点开明细能看到具体是哪些文件。勾好之后点清理，先弹确认，确认了才动手；某个软件正开着，它那一项会被跳过，关掉再清就行。QQ、微信的东西不在这一页（见五）。这一页的线就两条：三档项只报不删，没有例外；看不清的项先展开明细看明白，别糊涂勾。','Home covers the system and everyday apps: browser, graphics and assorted app caches, plus leftovers from system updates. Click Scan and the list comes out item by item — each marked with its tier, size and file count, and Details shows the actual files. Tick what you want, click Clean, and a confirmation comes first; only the confirm starts deleting. If an app is still running, its item is skipped — close it and clean again. QQ and WeChat data is not here (see section 5). Two lines on this page: tier-3 items are report-only, no exceptions; and if an item is not clear to you, expand its details first — never tick blind.')}</p>
    <p>${L('页首的圆环是系统盘的占用总览：用了多少、这次扫描能清多少、上次清理是什么时候、极.后悔箱里现在存了多少，一眼看完。扫描时进度行带真实百分比（按扫描目标的完成度算，不是假动画）和已经发现的文件数；扫到一半想停，点「取消扫描」，已经扫出的结果不保留，下次重新扫。扫描和专清现在走混合提速路线：先逐个文件夹遍历，哪个目标大到一定程度（文件多或耗时长），就自动改走 MFT 直读文件表出数，MFT 读不了的盘全程遍历，数字口径一样。','The ring at the top is the system drive at a glance: how much is used, how much this scan can clean, when you last cleaned, and how much Ji Regret Box currently holds. While scanning, the progress line shows a real percentage (derived from scan-target completion, not a fake animation) and how many files have been found so far; to stop halfway, click Cancel scan — partial results are discarded and the next scan starts fresh. Home and QQ/WeChat scans now take a hybrid fast route: folders are walked first, and any target big enough (by file count or elapsed time) switches automatically to reading the MFT file table directly; drives whose MFT cannot be read are walked throughout — same numbers either way.')}</p>
    <p>${L('明细里能做的事：看文件清单（太长时只列前一部分，总数标在标题里）；有代价的项会把代价写在明细顶部；按账号分的项会先按账号列一遍大小；默认路径不存在的项会明说「可能已更改存储位置」，并在明细里留了添加路径的入口——手输或点「选择文件夹…」把数据实际所在的根目录加进来，加完这一项和同根的兄弟项自动重扫。明细底部还有几个动作：问 AI 这是什么、联网搜索、导出给 AI 分析、打开文件路径；选中清单里的某个文件，还能定位它（在资源管理器里跳到它）或复制它的路径。','What Details offers: the file list (long lists show the first part, with the total in the heading); items with a cost print that cost at the top; per-account items list sizes by account first; an item whose default path is missing says so (“the storage location may have been changed”) and offers the add-a-path entry right there — type the root, or use Browse… — and adding it rescans that item and its same-root siblings automatically. At the bottom of Details sit a few actions: ask the AI what this is, search online, export for AI analysis, open the file location; and with a file selected in the list, you can reveal it in Explorer or copy its path.')}</p>
    <p>${L('扫描结果上方有两个问 AI 的入口，分工不同：「一键询问 AI」不依赖这次扫描——它先把整台电脑只读盘点一遍（大文件夹、大文件、临时/缓存/下载/回收站逐项量，只看路径和大小、不读内容），连同一套问法发给 AI；没配 AI 时导出成「询问包」文件，拿去问任何 AI 都行。「AI 解读」是就这次扫描结果发问：能清什么、哪些别动、预计腾多少。两个入口的细账在八里。','Above the results sit two different Ask-AI entries. “Ask the AI in one click” does not depend on this scan: it first takes a read-only inventory of the whole PC (big folders, big files, temp/cache/downloads/recycle bin measured item by item — paths and sizes only, never contents) and sends it to the AI with a fixed set of questions; with no AI configured, it exports a “question pack” file you can give to any AI. “AI review” asks about this scan’s results: what can go, what to leave, how much you would free. Section 8 has the details.')}</p>
    <p>${L('配过 AI 之后，首页下方还会出现「用户文件 · 照片 / 文档 / 下载」区：这是你的个人文件，极清永远不给一键清理——先让 AI 把里面都是什么讲一遍，听完讲解，这次打开软件期间才能勾选；勾完送去清理，也还要在上面的列表里再勾一次、走普通确认和极.后悔箱。关掉软件，解锁就失效，下次重新听讲解。','Once an AI is configured, a “User files · Photos / Documents / Downloads” zone appears below the Home results. These are your personal files, and JiQing never offers one-click cleaning for them: the AI first explains what is inside; only after the explanation can you tick items, and only for this run of the app. Ticked items sent to cleanup still have to be ticked once more in the list above and go through the normal confirmation and Ji Regret Box. Close the app and the unlock expires — next time, the explanation comes first again.')}</p>
    <p>${L('列表上方的选择栏：「全选可清」只勾能清的项（三档和被禁用的不勾），「清空选择」全撤；合计数字按每项当前模式算（着色器缓存那几项带日期模式，合计跟着模式变，见五的模式讲法——专清页同理）。','The selection bar above the list: Select all cleanable ticks only what can be cleaned (tier-3 and disabled items are never ticked), Clear selection unticks everything. The total follows each item’s current mode — the shader-cache items carry the date modes, so their contribution changes with the mode (see section 5; the QQ/WeChat page works the same way).')}</p></div>
    <div class="guide-sec"><h3>${L('七、空间分析','7. Space analysis')}</h3>
      ${guideFig(7)}
    <p>${L('看整个盘的占用：哪个文件夹最大、大文件都躺在哪、按扩展名怎么分布，还有已经删掉的文件在磁盘上留下的残留记录。碰到没名没姓的大文件夹、认不出归属，先别删，接着用「残留识别」查。','See how a whole drive is used: which folders are biggest, where the large files sit, the breakdown by extension, and the leftover records of already-deleted files still on disk. If a big folder has no clear owner, do not delete it yet — check it with Leftover scan next.')}</p>
    <p>${L('用法：先选要看的盘（或者「自选文件夹」只看某棵目录树），点「开始分析」。NTFS 盘优先直接读 MFT 文件表出数（快），读不了就退回遍历，页面上会标明这次走的是哪条路；分析中途能取消。结果有几块：目录占用树和占用图（点图块或树节点往下钻，看每层谁占得多）、大文件榜（最大的文件排前面）、按扩展名分布、「只看大文件」开关（门槛就是设置里的大文件阈值）。','How: pick a drive (or Choose a folder to look at one tree only) and click Start analysis. NTFS drives are read straight from the MFT file table when possible (fast), falling back to a folder walk otherwise — the page says which route this run took; an analysis can be cancelled halfway. The results come in several parts: the folder tree and the space map (click a block or a tree node to drill down, level by level), the largest-files list, the breakdown by extension, and a “large files only” toggle (its threshold is the large-file threshold in Settings).')}</p>
    <p>${L('分析过第二次起，多两样东西：「谁长大了」回涨榜——和上一次分析比，哪些文件夹、哪些大文件涨得最凶；还有一份「空间对账单」：上次到这次之间新增的、消失的、改名的，逐项列清。磁盘莫名其妙越来越满，先看这两样。','From the second analysis on, two more views appear: a “what grew” list — against the previous analysis, which folders and large files grew the most — and a space statement: what was added, what vanished, and what was renamed between the two runs, item by item. When a drive keeps filling up for no clear reason, look at these two first.')}</p>
    <p>${L('「已删文件残留全景」是只读统计：已经删掉的文件在 MFT 里还留着记录，这里按它们生前的位置汇总——只是让你看清「删过的东西曾经占多少」，记录本身不是文件、删不掉也不用删，永远没有删除入口。','The deleted-file panorama is a read-only tally: deleted files leave records in the MFT, and this view sums them by where they used to live — it only shows how much the already-deleted stuff once took. The records are not files; they cannot and need not be deleted, and there is never a delete entry here.')}</p>
    <p>${L('树上的节点能做的事：打开、在资源管理器里定位、复制完整路径、复制文件名、看属性、改名、下钻细看；还能把某个文件夹移入极.后悔箱、送去首页清理（回首页走正常扫描清理流程），或者对单个节点导出报告、单独问 AI。认不出的文件，节点上带归属识别：按文件头认它是什么、来自哪个软件，还能联网去搜。改名和移入极.后悔箱都是真动手的操作，点之前会再确认。','Things you can do on a tree node: open it, reveal it in Explorer, copy its full path, copy its name, view properties, rename it, or drill into it. You can also move a folder into Ji Regret Box, send it to Home for cleanup (back on Home it goes through the normal scan-and-clean flow), export a report for a single node, or ask the AI about just that node. Unknown files get an ownership check on the node: what it is by its file header, which app it belongs to, plus an online search. Renaming and moving to Ji Regret Box are real actions and ask for confirmation first.')}</p></div>
    <div class="guide-sec"><h3>${L('八、问 AI','8. Ask AI')}</h3>
      ${guideFig(8)}
    <p>${L('空间分析页和残留识别页都能问 AI，两条路：把报告导出来，拿去问你顺手的 AI；或者用内置的问 AI，先在设置页「AI 分析」一组里填你自己的接口地址和 Key。发出去的只有名称、大小、路径这类元数据，没有文件内容。AI 只给判断和建议，删不删要你确认，极清才动手——它碰不到删除键。','The Space analysis and Leftover pages can both ask an AI, two ways: export the report and ask whichever AI you like, or use the built-in Ask AI after filling in your own endpoint and Key in the AI analysis group on the Settings page. What gets sent is only metadata — names, sizes, paths — never file contents. The AI only advises; nothing is deleted until you confirm, and it never touches the delete key.')}</p>
    <p>${L('能问的地方一共五处，问法各有分工：首页「一键询问 AI」是整机盘点（见六）；首页「AI 解读」是解读这一次扫描；空间分析能问整盘、也能就树上单个节点续问；残留识别是先让 AI 把导出的残留清单讲一遍；用户文件区是让 AI 先讲清你的照片/文档/下载都是什么（讲完才解锁勾选，见六）。不管在哪问，出去的都是元数据：名称、大小、路径、时间，没有文件内容、没有文件本体。','There are five places to ask, each with its own job: Home’s “Ask the AI in one click” inventories the whole PC (see section 6); Home’s “AI review” interprets this one scan; Space analysis can ask about a whole drive or follow up on a single tree node; Leftover scan has the AI explain the exported leftover list; and the User files zone has the AI explain your photos/documents/downloads first (which unlocks ticking, see section 6). Wherever you ask from, what leaves the machine is metadata only — names, sizes, paths, times — never file contents, never the files themselves.')}</p>
    <p>${L('两条口径要记牢。一，冲突以规则为准：AI 要是说某个「仅报告」项可以删，界面会把这句单独标出来提醒你——规则说不能动就是不能动，AI 说错了不算数。二，脱敏：路径里的用户名默认在发送前隐藏（设置「AI 分析」一组里能关，导出报告时也有同样的开关）；导出的报告文件里只有你亲手导出的那一份，极清不会自己往外发任何东西——所有问 AI 都是你点了按钮才发生。','Two rules to remember. First, the rules win conflicts: if the AI says a report-only item can be deleted, the interface flags that sentence specially — if the rules say hands off, hands off, and an AI mistake does not count. Second, redaction: your user name in paths is hidden before sending by default (the toggle is in the AI analysis group in Settings, and exports have the same switch); an exported report is just a file you chose to export — JiQing never sends anything on its own, and every Ask AI happens only because you clicked the button.')}</p></div>
    <div class="guide-sec"><h3>${L('九、残留识别','9. Leftover scan')}</h3>
      ${guideFig(9)}
    <p>${L('找的是软件卸载之后留在 AppData 里的文件夹。极清先认亲：文件夹对得上还在装的软件，就不是残留；对不上的先报告、不动手，AI 讲清这是什么、删了有什么代价，你看明白了按次解锁才处理，处理也照样走极.后悔箱。扫描中途能点「取消」停下，下次重新扫。','This hunts for folders left in AppData after their apps were uninstalled. JiQing first checks ownership: a folder matching a still-installed app is not a leftover. Unmatched ones are reported first, never touched, and the AI explains what they are and what deleting them would cost; only after you unlock an item does anything happen — and even then it goes through Ji Regret Box. A scan can be stopped halfway with Cancel and rerun later.')}</p>
    <p>${L('扫完分三堆摆出来。「疑似残留」：认不出主人的，才是这一页要处理的对象。「有主的大户」：占地很大、但对得上还在装的软件——只报给你看看，永远不动。「重装失败会诊」：有些文件夹是软件重装失败留下的死结，这里给出它是哪种情况、官方的出路是什么，照着走比硬删稳妥。页面上有一行认亲计数：多少个文件夹在本地对上了在装软件——认亲全程只在本机比对，不外发；要发给 AI 的只有你亲手导出的残留清单，那份清单里只有残留文件夹，不含在装清单、更不含你的个人文件。','Results come out in three piles. “Suspected leftovers”: folders with no identifiable owner — the ones this page exists for. “Big but owned”: very large folders that do match a still-installed app — reported for your information, never touched. “Failed-reinstall clinic”: some folders are knots left by a failed reinstall; this pile says which case it is and what the official way out is — following that is safer than forcing a delete. A line on the page counts the ownership matching: how many folders matched installed apps locally — matching happens entirely on this machine and sends nothing out. The only thing that can go to an AI is the leftover list you export yourself, and that list holds only leftover folders — no installed-app list, and none of your personal files.')}</p>
    <p>${L('解锁有两种：让 AI 先讲一遍（讲清每个残留是什么、删了有什么代价），或者手动解锁。解锁都是按次的：关掉软件、或者重新扫描，就失效，下次要重新解锁。解锁之后勾选送去清理，也不是直接删——是送到首页的清理流程里，照样先确认、先进极.后悔箱。','There are two ways to unlock: let the AI explain first (what each leftover is and what deleting it would cost), or unlock manually. Unlocking is per-occasion: close the app or rescan, and it expires — next time you unlock again. Even unlocked and ticked, “send to cleanup” does not delete directly: items go into Home’s cleanup flow, with the usual confirmation and Ji Regret Box first.')}</p></div>
    <div class="guide-sec"><h3>${L('十、删不掉会诊','10. Can’t-delete clinic')}</h3>
      ${guideFig(10)}
    <p>${L('某个文件怎么都删不掉，把路径填进来（或者用按钮选进来），极清先查清楚：是被哪个程序占着、被资源管理器抓着、被系统服务锁着，还是重装系统留下的旧账户权限问题，再按类型一步步给你处置办法。有些情况还能试着把它移进极.后悔箱。','When a file refuses to be deleted, enter its path (or pick it with the buttons) and JiQing works out why: held by a program, grabbed by Explorer, locked by a system service, or an old-account permission problem left by a reinstall — then gives step-by-step remedies for that type. In some cases it can also try moving the item into Ji Regret Box.')}</p>
    <p>${L('路径可以手输，也可以用「选文件」「选文件夹」两个按钮挑。诊断结论里，占着它的进程会逐个列名（哪个程序、进程号），处置办法按类型分步写：关掉哪个程序再删、重启资源管理器、进安全模式、改权限归属，照着顺序走。「移入极.后悔箱试试」是带确认的一步：移得动就进极.后悔箱躺着（之后照常能还原、能彻底删除）；移不动会把失败原因说清——占用没解除时移也移不动，先按前面的步骤解开占用再试。','The path can be typed, or picked with the Choose file / Choose folder buttons. The diagnosis names every holding process (which program, which process id), and the remedies are step-by-step for that type: which program to close before deleting, restarting Explorer, safe mode, taking ownership — in order. “Try moving it into Ji Regret Box” is a confirmed step: if it moves, it sits in Ji Regret Box like anything else (restorable, permanently deletable); if it cannot move, the reason is spelled out — a held file cannot be moved either, so clear the hold with the earlier steps first, then retry.')}</p></div>
    <div class="guide-sec"><h3>${L('十一、系统空间','11. System space')}</h3>
      ${guideFig(11)}
    <p>${L('页面文件、休眠文件、组件存储这些系统层面的大块头都在这一页。每一项都写了它是干什么的、动了有什么代价，看完再决定——有的操作撤不回来（比如组件存储的 ResetBase）。页面文件只在一处设置就够了，好几处都设只是白占地方。这一页的动作大多要管理员权限：页面顶部会标明当前是不是管理员，不是就先点「以管理员身份重启」。','The system-level heavyweights live here: the page file, hibernation file, component store and the like. Every item explains what it is and what changing it costs — read before you decide, because some operations cannot be undone (the component store’s ResetBase, for one). Set the page file in one place only; setting it in several just wastes space. Most actions on this page need administrator rights: the top of the page says whether you currently have them — if not, use Restart as administrator first.')}</p>
    <p><b>${L('虚拟内存（页面文件）：','Virtual memory (the page file): ')}</b>${L('逐块盘列出现状：哪个盘放了、多大。改法是先选盘，再选怎么放——系统托管（大小系统自己定）、自定义大小（自己填初始和最大 MB）、或者不在这个盘放。点「应用设置」只是写好配置，重启之后才生效；每次改动都记进历史，想改回去照着历史那条改回来就行。这里故意不提供「彻底关掉页面文件」的按钮：没有页面文件时，内存吃紧的程序会直接崩、有些软件起不来——真嫌它占地方，把它挪到别的盘、或者给个小一点的自定义大小，别关死。','Each drive’s current state is listed: which drives hold a page file and how big. To change it, pick a drive, then pick how: system-managed (Windows sizes it), custom size (your own initial and maximum MB), or no page file on this drive. Apply only writes the configuration — it takes effect after a restart. Every change is recorded in History, so reverting is just following that entry back. There is deliberately no “turn the page file off completely” button here: with no page file at all, memory-hungry apps crash outright and some software will not start — if it takes too much room, move it to another drive or give it a smaller custom size instead of killing it.')}</p>
    <p><b>${L('休眠：','Hibernation: ')}</b>${L('先看现状：休眠开没开、休眠文件多大、快速启动是什么状态。关掉休眠能立刻腾出休眠文件那么大的地方，代价写在按钮旁边：休眠功能没了，快速启动也跟着关（它借用休眠文件）。平时只用睡眠、不用休眠的人，关了没损失；要用回来，这一页再打开就是。','First the current state: whether hibernation is on, how big the hibernation file is, and what Fast Startup is doing. Turning hibernation off frees the file’s size immediately; the cost is printed next to the button: no hibernation, and Fast Startup goes with it (it borrows the hibernation file). If you only ever sleep and never hibernate, turning it off costs you nothing; turn it back on here whenever you want it back.')}</p>
    <p><b>${L('组件存储：','Component store: ')}</b>${L('「分析」是只读的：走系统自己的 DISM，看组件存储实际多大、能回收的旧包有几个、其中多少是备份。分析慢是正常的（几分钟起步），页面会把 DISM 的原始输出留给你看，不用怕它假死——分析期间按钮会锁住，重复点只会排队。「清理」删的是被新版取代的旧组件包；再往深走一档是 ResetBase：清完之后，所有已装更新都卸不回去了——这一档要单独勾选才启用，勾之前把代价看清。','Analyse is read-only: it runs the system’s own DISM to see how big the component store really is, how many superseded packages can be reclaimed, and how much of it is backups. Slow is normal (minutes, not seconds), the raw DISM output is kept on the page for you, and it is not hung — while an analysis runs, the button locks and extra clicks just queue. Cleanup removes component packages superseded by newer ones. One step deeper is ResetBase: after it, every installed update becomes impossible to uninstall — that step needs its own tick to enable, so read the cost before ticking.')}</p>
    <p><b>${L('还原点（卷影）：','Restore points (shadow copies): ')}</b>${L('先看总账：每个盘的卷影占了多少、还原点有几个。能做的三件：调某个盘的卷影上限（给多了占地方、给少了还原点留不住）、删旧留新（只留最近一个还原点）、全部删除。走的都是 WMI 官方接口，不是野路子。要是这台机器的系统保护压根没开，这一页会指你去系统设置里开——极清不替你改这个开关。删掉的还原点找不回来，动手前想清楚最近有没有要回滚的打算。','First the ledger: how much shadow storage each drive uses and how many restore points exist. Three actions: adjust a drive’s shadow-storage limit (too much wastes space, too little keeps no restore points), delete all but the newest, or delete all. Everything goes through the official WMI interfaces, no tricks. If system protection is not even on for this PC, the page points you to the system settings to enable it — JiQing does not flip that switch for you. Deleted restore points are gone for good; think about whether you might want a rollback soon before deleting.')}</p>
    <p><b>${L('权限记录日志专项（CAM）：','The permission-log special check (CAM): ')}</b>${L('查的是 CapabilityAccessManager.db-wal——管应用权限记录的那个日志文件，某些 Windows 构建上有个毛病会让它膨胀到几个 GB。这一页先报量级：没到 1 GB 就是正常，不用管；到了膨胀量级，再看你这台的构建含没含官方修复：没含修复的，先去打补丁（手工删了还会涨回来，所以这种情况不给清理按钮）；已含修复、或构建不在已知名单的，可以走专项清理——停掉 camsvc 服务、只删这一个 .db-wal 日志文件、再把服务启回来。数据库本体（.db，权限记录都在里面）绝不碰。清理前会把极少数个案反馈的副作用（「设置」页闪退、Wi-Fi 列表异常，一般重启能恢复）写在确认里，知情了再点。首页扫描里也有一项同源的仅报告项（「权限记录日志异常膨胀」）：同一个文件涨过 1 GB，首页也会把它报出来，指路同理——先装 KB5095093 更新、不要直接删这个文件，真要处置回到这一页的专项来。','This checks CapabilityAccessManager.db-wal — the log file for app permission records, which a bug in some Windows builds lets balloon to several GB. The page first reports the size: under 1 GB is normal, leave it alone. At balloon size, it checks whether your build carries the official fix: without the fix, patch first (deleting by hand just grows back, so there is no cleanup button in that case). With the fix — or a build not on the known list — the targeted cleanup is available: stop the camsvc service, delete only that one .db-wal log file, and start the service again. The database itself (.db, where the permission records live) is never touched. The confirmation spells out the rare reported side effects (Settings page crashes, Wi-Fi list glitches — usually fixed by a restart) before you proceed. The Home scan carries a report-only item from the same source (“Permission-record log ballooning”): once the same file passes 1 GB it is reported there too, pointing the same way — install the KB5095093 update first, never delete the file directly — with any actual handling done by the special check on this page.')}</p></div>
    <div class="guide-sec"><h3>${L('十二、极.后悔箱页','12. The Ji Regret Box page')}</h3>
      ${guideFig(12)}
    <p>${L('极.后悔箱页列着所有还在保留期内的批次：哪天清的、从哪个页面清的、多大、还剩几天到期。选中一个批次能整批还原，也能展开挑里面的单个文件还原；不要了，就亲手彻底删除。开了密码锁时，还原和彻底删除都要先过锁（见四）。到期一直没动的批次，系统会自动清掉（见三）。','The Ji Regret Box page lists every batch still inside its retention: when it was cleaned, which page it came from, how big it is, and how many days are left. Select a batch to restore it whole, or expand it and restore single files; if you do not want it, delete it permanently yourself. With the password lock on, restoring and permanent deletion both ask for the password first (see section 4). Batches left untouched past expiry are cleared automatically (see section 3).')}</p>
    <p>${L('页顶一行是总账：极.后悔箱总量 / 上限、位置、保留天数；超上限了会明说「下次清理时会优先清掉最旧的批次」。旁边有「打开极.后悔箱目录」按钮：在资源管理器里直接看批次文件夹——极.后悔箱文件都是普通文件，极清不在时你也能自己处理（密码锁防的只是软件里的误触，见四）。改过位置的话，旧位置要是有遗留，页上会常驻一行点名提示。要是看到来源写着「无清单记录的残留批次」的条目，那是磁盘上还躺着、但清单记录丢了的残余（多半是老版本删除中途失败留下的）：它照样能展开看、能彻底删除；只是原路径没记录，还原不了——要留就打开目录人工搬走，要删就彻底删除。','The line at the top is the ledger: Ji Regret Box total versus cap, location, retention days — if it is over the cap it says so (“the oldest batches will be purged first at the next cleanup”). Beside it, an Open Ji Regret Box folder button: the batch folders in plain Explorer view — the files in the Ji Regret Box are ordinary files, and you can handle them yourself even without JiQing (the password lock only guards misclicks inside the app, see section 4). If you moved the location, leftovers at the old one get a standing note on this page. A batch whose source reads “leftover batch with no manifest record” is residue still sitting on disk whose records were lost (usually left by an interrupted deletion in an old version): it can still be expanded and permanently deleted — only its original paths are unrecorded, so it cannot be restored; open the folder and move files out by hand to keep them, or delete it permanently.')}</p></div>
    <div class="guide-sec"><h3>${L('十三、扫描历史','13. Scan history')}</h3>
      ${guideFig(13)}
    <p>${L('每次清理都留一条记录：什么时候、清了哪些、释放多少、是从哪个页面发起的，都能翻回去看。拿不准刚才清掉了什么，来这里对账；要还原，去极.后悔箱页。','Every cleanup leaves a record: when it ran, what it cleaned, how much it freed, and which page started it. Not sure what you just cleaned? Check here. To bring something back, go to the Ji Regret Box page.')}</p>
    <p>${L('记的不只是清理：扫描、清理、演习清理、还原、彻底删除、文件改名、极.后悔箱搬迁、空间分析、改虚拟内存、开关休眠、组件清理——动过什么都留一条，带类型徽标区分。每条能展开看详情对账：清理的是哪几项、各释放多少、实测释放（清理前后磁盘可用空间的差）和账面数字对不对得上。专清来的批次会标明来自「QQ/微信专清」，直删的会标明「未进极.后悔箱」，事后翻账不会混。页上有「打开数据目录」：历史、设置、日志都存在那儿，报问题时把日志发出来靠的就是它。','It records more than cleanups: scans, cleanups, dry-run cleanups, restores, permanent deletions, renames, Ji Regret Box moves, space analyses, page-file changes, hibernation toggles and component-store cleanups all leave an entry, badged by kind. Each entry expands for a detailed reckoning: which items, how much each freed, and whether the measured freeing (the before/after difference in free disk space) matches the booked numbers. Batches from QQ/WeChat cleanup are labelled as such, and direct deletions are labelled “not via Ji Regret Box”, so the books never blur. The page has an Open data folder button: history, settings and logs all live there — that log file is what you send when reporting a problem.')}</p></div>
    <div class="guide-sec"><h3>${L('十四、设置里的几样','14. A few words on Settings')}</h3>
      ${guideFig(14)}
    <p>${L('设置页从上到下五组加一组页内关于，改完点最下面的「保存设置」才生效（个别开关是即时生效的，下面标了）。逐组说：','The Settings page runs five groups plus an in-page About group, top to bottom. Changes take effect when you click Save settings at the bottom (a few switches apply immediately — those are marked below). Group by group:')}</p>
    <p><b>${L('极.后悔箱一组：','The Ji Regret Box group: ')}</b>${L('位置（能手输、能点「选择目录」挑、能一键恢复默认；新位置在系统盘时会有一行警告：移入系统盘的文件不立刻腾地方、要等删了才释放）；保留天数 1–30（逐项见三）；上限 GB（见三里的「上限」）；密码锁的设置/修改/关闭也在这组，锁的两条丑话就写在它下面（见四）。旧位置有遗留时，这组里会常驻一行点名提示。','Location (type it, pick it with Choose folder, or restore the default in one click; a new location on the system drive gets a warning line: files moved onto the system drive do not free space until they are deleted); retention days 1–30 (item by item in section 3); the cap in GB (see “Cap” in section 3); and the password lock’s set/change/turn-off lives here too, with its two ugly truths printed under it (see section 4). Leftovers at an old location get a standing note in this group.')}</p>
    <p><b>${L('扫描门槛一组：','The Scan thresholds group: ')}</b>${L('三样。临时文件年龄（小时）：比这新的临时文件不动——临时目录里刚生成的文件多半还有程序在用，留个安全垫。日志年龄（天）：日志类规则只清比这更老的。 大文件阈值（MB）：空间分析「只看大文件」按这个数算「大」。默认值按常见情况定的，一般不用动；动了只影响之后的扫描口径，不追溯已扫结果。','Three numbers. Temp file age (hours): temp files newer than this are left alone — a fresh file in the temp folder is probably still in use, this is the safety margin. Log age (days): log-type rules only clean logs older than this. Large-file threshold (MB): what counts as “large” for Space analysis’s large-files-only view. The defaults fit the common case and most people never touch them; changing them affects future scans only, never results already on screen.')}</p>
    <p><b>${L('外观一组：','The Appearance group: ')}</b>${L('配色主题（一族一族的整套配色）、明暗（深/浅/跟随系统）、界面语言（中文/English）。都只影响好不好看、看不看得惯，和清理没有关系，随便挑；切换后界面自动刷新一次。','Colour themes (whole palettes, family by family), light/dark (dark / light / follow the system), and the interface language (中文 / English). Looks and comfort only, nothing to do with cleaning — pick whatever you like; the interface refreshes itself once after a switch.')}</p>
    <p><b>${L('行为一组：','The Behaviour group: ')}</b>${L('三样。演习模式：开着清理只演习不真动（见二），是全局开关。提权策略：三选——需要时自动提权、总是先问我、从不自动提权（有些动作没管理员权限做不了，选「从不」时那些动作会直接告诉你缺权限）。专清页进页说明开关：当初在弹窗里勾了「不再提示」的，从这里打开回来；这个开关是即时落盘的，不用点保存。','Three things. Dry-run mode: cleanups only rehearse and never touch files (see section 2) — a global switch. Elevation policy, three choices: elevate automatically when needed, always ask me first, or never elevate automatically (some actions cannot run without administrator rights; on “never” they simply tell you the rights are missing). The QQ/WeChat intro-note switch: if you once ticked “don’t show again” in that popup, this brings it back — and this switch saves immediately, no Save click needed.')}</p>
    <p><b>${L('AI 分析一组：','The AI analysis group: ')}</b>${L('用内置问 AI 才需要填：接口地址、模型名、API Key（密码框显示，能清除）。Key 只存本机、加密存放，不上传到任何地方——发请求时按接口规矩带给你的 AI 服务商，那是问 AI 本身。还有一个「发送前隐藏用户名」开关（见八的脱敏）。不想填，就走导出报告那条路（见八）。','Only needed for the built-in Ask AI: endpoint, model name, and API Key (shown as a password field, clearable). The Key is stored only on this machine, encrypted at rest, and uploaded nowhere — when you ask, it is presented to your own AI provider as the API requires, which is the asking itself. There is also a “hide my user name before sending” switch (redaction, section 8). If you would rather not fill any of this in, use the exported-report route instead (see section 8).')}</p>
    <p><b>${L('页内关于：','The in-page About group: ')}</b>${L('设置页最下面还有一小块：当前版本、规则来源一句话、数据目录在哪（带「打开」按钮——设置文件、历史、日志都在里面，忘密码清锁记录改的就是这里的 settings.json，见常见问题）、界面字体链的出处、制作署名。正经的关于页在左侧栏「关于」，比这里全（见十六）。','At the very bottom of Settings sits a small block: the current version, a one-line note on where the rules come from, where the data folder is (with an Open button — settings, history and logs all live there; the settings.json you would edit to clear a forgotten lock record is this one, see the FAQ), where the interface font chain comes from, and the maker credit. The full About page is in the sidebar and has more (see section 16).')}</p>
    <p>${L('保存与搬迁：点「保存设置」时，要是极.后悔箱位置变了且旧位置还有内容，会先问你搬不搬——搬迁过程有进度、能取消；取消或失败时设置一个字都不改、旧位置原样，先把问题解决了再保存。','Saving and moving: if Save is clicked with a changed Ji Regret Box location and the old location still holds batches, you are asked whether to move them along — the move shows progress and can be cancelled; on cancel or failure, not one setting changes and the old location stays exactly as it was, so fix the problem first and save again.')}</p></div>
    <div class="guide-sec"><h3>${L('十五、小极','15. XiaoJi')}</h3>
      ${guideFig(15)}
    <p>${L('左侧栏下面坐着的是小极，极清的看板娘，整个极系列共用。她会跟着软件的状态换样子，五态逐个说：','The one sitting under the sidebar is XiaoJi, JiQing’s mascot, shared by the whole Ji series. She changes with what the app is doing — the five states, one by one:')}</p>
    <p><b>${L('干活（抱枕头）：','Working (hugging her pillow): ')}</b>${L('扫描、清理、专清扫描这些活正在跑的时候。','While scans, cleanups and chat-page scans are running.')}</p>
    <p><b>${L('分析（戴耳机）：','Analysing (headphones on): ')}</b>${L('空间分析正在跑的时候。','While a space analysis is running.')}</p>
    <p><b>${L('历史（揉眼睛）：','History (rubbing her eyes): ')}</b>${L('你在翻历史页的时候。','While you are on the History page.')}</p>
    <p><b>${L('完成（比剪刀手）：','Done (peace sign): ')}</b>${L('一次清理刚完成时出来亮一下，几秒后回去。','Right after a cleanup finishes — she pops out for a few seconds, then settles back.')}</p>
    <p><b>${L('待机（抱鱼）：','Idle (hugging her fish): ')}</b>${L('什么都没跑、你也没在历史页时，她就抱着鱼摸鱼。','When nothing is running and you are not on History, she hugs her fish and takes it easy.')}</p>
    <p>${L('她在软件里是清理时的联动形象；正经的人物设计不在软件里，挂在她的 GitHub 人设页上，点下面这一行就用浏览器打开去看。','In the app she is the cleanup-linked companion; her proper character design does not live in the app — it is on her GitHub profile page, and the link below opens it in your browser.')}</p>
    <p><button class="link-btn" id="gXiaoji">${L('去看看小极 →','Meet XiaoJi →')}</button></p></div>
    <div class="guide-sec"><h3>${L('十六、关于页与反馈','16. The About page and feedback')}</h3>
      ${guideFig(16)}
    <p>${L('左侧栏「关于」页从上到下：名片（版本、制作、项目地址）、使用说明入口（就是这一页）、更新记录、使用前注意、鸣谢。逐个说：','The About page in the sidebar runs, top to bottom: the name card (version, maker, project address), the entry to this guide, release notes, notes before use, and credits. One by one:')}</p>
    <p><b>${L('检查更新：','Check for updates: ')}</b>${L('启动时程序会顺手查一次有没有新版，有就在关于页的按钮旁标「有新版」、首页顶上挂一行可关的提示。只是提醒：下载永远是你点了按钮、去发布页手动拿，程序不自动下载、不自动安装。没网时什么都不发生。','At startup the app checks once for a newer version; if there is one, the About page marks it next to the button and Home shows a dismissible line at the top. It only ever notifies: downloading is always you clicking the button and fetching it from the release page yourself — the app never downloads or installs anything automatically. Offline, nothing happens at all.')}</p>
    <p><b>${L('一键反馈：','One-click feedback: ')}</b>${L('不用注册 GitHub、不用开浏览器：点开先把「将要发送的全部内容」摆给你看（可以补一句话说说当时在做什么），你亲手点「确认发送」才发到项目的问题区。只在点发送那一下联网，平时不发任何东西。发送失败会在弹窗里明说，不会假装成功。','No GitHub account and no browser needed: opening it shows you the entire content that would be sent (you can add a line about what you were doing), and only your own click on Send delivers it to the project’s issue tracker. It goes online only at that click, and sends nothing at any other time. If sending fails, the dialog says so plainly — it never pretends success.')}</p>
    <p><b>${L('更新记录：','Release notes: ')}</b>${L('只留最近 10 条，新版在最上面。条目旁边带「测试」标记的，是先私下发出来试用的测试版，还没正式发布；正式发布的版本不带这个标记。','Only the latest 10 are kept, newest first. Entries badged “Test” are private test builds sent out for trying before a formal release; formally released builds carry no badge.')}</p>
    <p><b>${L('使用前注意与鸣谢：','Notes before use, and credits: ')}</b>${L('「使用前注意」五条是动手前的安全须知（先看清预览、重要数据自己备份、极.后悔箱到期与直删找不回、改系统设置先看代价、本软件不保证每台电脑万无一失），清理前至少扫一遍。鸣谢在最底下：规则参考过的公开来源收在一个默认收起的展开区里，地址是纯文本带复制按钮——特意不做成链接，免得一点就跳走浏览器。','The five “before you use it” notes are the safety briefing (read the preview first, back up important data yourself, expired Ji Regret Box and direct deletions cannot be recovered, read the cost before changing system settings, and this software cannot promise perfection on every PC) — skim them at least once before cleaning. Credits sit at the very bottom: the public sources the rules drew on are tucked into a collapsed section, with addresses as plain text plus copy buttons — deliberately not links, so a click never throws you into a browser.')}</p></div>
    <div class="guide-sec"><h3>${L('十七、常见问题','17. FAQ')}</h3>
      ${guideFig(17)}
    <h4>${L('问：为什么不清理注册表？','Q: Why no registry cleaning?')}</h4>
    <p>${L('答：注册表牵着软件能不能正常装、正常开，删错一条，可能整个软件就坏了，还没有极.后悔箱这种后悔药兜底。所以极清把注册表划成红线：只读不写——残留识别会读注册表来认文件夹的归属，但从不往里写、更不删。这一条是定死的，不做。','A: The registry decides whether apps install and start properly; one wrong deletion can break an app outright, with no Ji Regret Box-style safety net underneath. So JiQing draws a hard line: the registry is read-only — Leftover scan reads it to identify who a folder belongs to, but never writes to it and never deletes from it. That is settled; it will not be done.')}</p>
    <h4>${L('问：删掉的文件为什么先进极.后悔箱？','Q: Why do deleted files go to Ji Regret Box first?')}</h4>
    <p>${L('答：给你留后悔药。清理时手滑勾错了、或者删完才发现还要用——只要还在保留期内，去极.后悔箱页一键就能原样还原。所以默认都先进极.后悔箱躺着；只有整批装不下的（专清那种上百 GB 的）才例外直删，而且动手前有大字确认拦一道。','A: To leave you an undo. Tick the wrong item, or realise after cleaning that you still needed something — as long as it is inside its retention, one click on the Ji Regret Box page restores it as it was. So everything goes to Ji Regret Box first by default; only a batch too big to fit (the hundred-GB kind from QQ/WeChat cleanup) is deleted directly, and even then a big-print confirmation stands in the way first.')}</p>
    <h4>${L('问：密码锁的密码忘了怎么办？','Q: I forgot the lock password — now what?')}</h4>
    <p>${L('答：先分清两件事。密码本身找不回来：只存了哈希，极清也不知道你的原密码是什么。但这把锁防的是误触、不是加密（见四）——极.后悔箱里的文件就是普通文件，锁只是极清软件里的一道关卡。所以忘了密码不是死路，有两条路：①急着处理某个文件：去极.后悔箱页点「打开极.后悔箱目录」，在资源管理器里就能直接看到那些文件，该还原、该删，自己动手。②想把锁解开、重设新密码：先把极清完全退出，再打开数据目录里的 settings.json（数据目录在哪：设置页最下面的「页内关于」里写着、能直接打开；默认就是软件所在目录，找不到就看 C:\\Users\\你的用户名\\AppData\\Local\\CDiskCleaner），用记事本打开它，把 QuarantineLockSalt 和 QuarantineLockHash 两个字段的值清空、保存，重新打开极清——锁就没了，可以重新设一个新密码。当然，能记住还是记住，最好记在你自己的密码本里，这两条路是给真忘了准备的。','A: Separate two things. The password itself cannot be recovered: only a hash is stored, and JiQing does not know your original password either. But this lock guards against misclicks — it is not encryption (see section 4): the files in the Ji Regret Box are ordinary files, and the lock is only a gate inside the JiQing app. So a forgotten password is not a dead end; there are two ways out. (1) Need a file urgently: on the Ji Regret Box page, click Open Ji Regret Box folder — the files are right there in Explorer, to restore or delete by hand. (2) To unlock and set a new password: quit JiQing completely, then open settings.json in the data folder (where that is: the in-page About block at the bottom of Settings shows it and can open it; by default it is the folder the app lives in — if you cannot find it, look in C:\\Users\\your-user-name\\AppData\\Local\\CDiskCleaner), open it in Notepad, clear the values of the two fields QuarantineLockSalt and QuarantineLockHash, save, and start JiQing again — the lock is gone and you can set a new password. Remembering it is still best, of course — keep it in your own password book; these two ways are for when you truly forgot.')}</p>
    <h4>${L('问：问 AI 会不会把我的文件发出去？会不会替我删文件？','Q: Does Ask AI send my files out? Can it delete things for me?')}</h4>
    <p>${L('答：都不会。发出去的只有名称、大小、路径这类元数据，没有文件内容；AI 只给判断和建议，删不删永远要你亲手确认，极清才动手——AI 碰不到删除键。','A: Neither. What goes out is only metadata — names, sizes, paths — never file contents. And the AI only advises: nothing is deleted until you confirm it yourself, and JiQing does the deleting — the AI never touches the delete key.')}</p>
    <h4>${L('问：为什么没有重复文件查找？','Q: Why is there no duplicate-file finder?')}</h4>
    <p>${L('答：看着内容一样的文件，不一定就是能删的那一份：同一张图可能被两个软件各引用着，删错一份，另一边就缺图了。这类功能最容易引起误删，和极清「不误删就是最大的成功」的定位不合，商量过后定了不做。','A: Files with identical content are not necessarily safe duplicates: the same picture may be referenced by two different apps, and deleting the wrong copy leaves the other side missing its image. This kind of feature causes exactly the wrong deletions JiQing exists to avoid — “not deleting the wrong thing is the biggest success” — so it was considered and settled: not doing it.')}</p>
    <h4>${L('问：QQ、微信为什么不在首页扫？','Q: Why are QQ and WeChat not scanned on Home?')}</h4>
    <p>${L('答：两个原因。一是量级不一样：聊天数据动不动上百 GB，混在首页里，普通缓存的清单会被淹没。二是结构不一样：要按账号分开出数、图片视频文件各算各的，还有一批只报不删的东西。所以单独开一页专清：进页不自动扫、数据根自己确认、结果按账号出（见五）。','A: Two reasons. Scale: chat data routinely runs past a hundred GB — mixed into Home, it would drown the ordinary cache list. Structure: it needs per-account numbers, pictures/videos/files counted separately, and a set of report-only items. So it gets its own page: no auto-scan on entry, you confirm the data root yourself, and results come out per account (see section 5).')}</p></div>
  </div>`;
  const back = $('#gdBack', view); if (back) back.onclick = () => switchView('about');
  // 小极入口（v0.3.23.0 改判，用户 14:39 亲点）：软件内不再嵌详情页，
  // 点开走宿主 app.openUrl 用系统浏览器打开 GitHub 人设页（白名单只
  // 放行这一个固定地址；鸣谢两条地址维持纯文本＋复制，不跟这个口径）。
  const gx = $('#gXiaoji', view); if (gx) gx.onclick = async () => {
    try {
      const r = await B.call('app.openUrl', { url: 'https://xiyanwanjiaa.github.io/jiqing/xiaoji.html' });
      if (r && r.ok === false) toast(r.message);
    } catch (e) { toast(L('没能打开浏览器：', 'Could not open the browser: ') + ((e && e.message) || e)); }
  };
}

// ---------------- 关于（v0.3.7.3） ----------------
// 版本、署名、更新记录、鸣谢集中放这一页（设置页的鸣谢全文随之退役到这里）。
// 顺序（v0.3.23.0 定）：名片 → 使用说明入口 → 更新记录 → 使用前注意
// → 鸣谢压底（来源地址收进默认收起的展开区，纯文本＋复制）。使用说明
// 自 .23 起独立成页（原 .22 在设置页顶部的指南组撤走，设置页不留入口）。
// 外链（项目地址/检查更新）一律走宿主 app.openUrl → 系统默认浏览器打开。
// v0.3.8.2 起另有启动一次性轻量检查：有新版时本页按钮旁标「有新版」、
// 首页挂一行可关的提示；下载永远是点按钮去发布页手动完成，不自动下载。
const RELEASE_NOTES = [
  ['v0.3.29.1', '专清可以按账号选了：点「选择账号」，只清勾中的号。\n每个账号一个颜色，选了哪几个、合计多大，卡面上一眼看清。\n选中的账号改成实心颜色加对勾，没选的变灰，一眼分得清。\nVS 安装包缓存改成可以清（二档，默认不勾）：删了 VS 照常用，修复或改装时要重新下载。\nCapCut 更新留下的旧版本目录纳入清理：只删旧版，最新版不动。\n新增二档三条：Kodi 缩略图缓存、Camera Raw 缓存、C 盘根的 Autodesk 安装解压目录。\n新增仅报告三条：Codex 运行时缓存、Lightroom 预览缓存、Windows 沙盒容器残留——只报大小，不给删除入口，并写明正解。\n规则增至 271 条。', 'Chat cleanup can now pick accounts: tap “Select accounts” and only the ticked accounts are cleaned.\nEach account has its own colour; the card shows exactly which accounts are selected and their total size.\nSelected accounts now show as solid colour with a tick, unselected ones grey out.\nThe Visual Studio package cache is now cleanable (tier 2, unticked by default): VS keeps working, repairs or changes re-download.\nOld CapCut version folders left by updates are now covered: old versions only, the newest stays.\nThree new tier-2 rules: Kodi thumbnail cache, Camera Raw cache, and the Autodesk installer folder at the drive root.\nThree new report-only rules: Codex runtime cache, Lightroom preview cache, and Windows Sandbox container residue — sizes only, no delete entry, with the proper fix spelled out.\nRules grow to 271.', false],
  ['v0.3.28.4', '「隔离区」改名「极.后悔箱」：只换叫法，磁盘上的文件夹、已有设置和里面的文件都没动，照常能还原。\n「历史」页改名「扫描历史」，页头不再加描述。\n空间分析新增「下载文件夹」一节：下载目录按类型和年龄分组报告，老安装包单独列一堆，只报告、不给删除入口。\n下载盘点的每个文件都带图标：安装包显示自己的图标，其他文件按类型显示系统图标，跟资源管理器里一样。\n清理完自动重新扫描，数字当场刷新；开清时上一轮报告先撤下，换上这一轮的。\n清理报告的「实际释放空间」改成按涉及的盘分别测，报告里按盘列明细。\n附带「极清启动器」：双击它启动极清，缺 .NET 运行时会用中文提示你去下载。\n系统空间新增 Win11「时点还原」仅报告：只报占用，不给删除入口。\n新增两条仅报告：Chrome、Edge 的端侧 AI 模型缓存——删了浏览器会重新下载，只报大小，并指路去浏览器设置里关掉。\n诊断日志改名「极清日志」：以前文件名带 crash，正常运行也吓人；现在按日期一天一份，名字一看就懂。\n「进程正在运行」的提示行统一红字，卡片、明细弹窗、清理报告里都是；首页汇总那条跳过提示改成黄色。\n关于页加上极播的项目地址，点一下直接跳过去。\n使用说明改成图文版：每一节配一张示意图。\n规则增至 265 条。', 'Renamed from “Quarantine” to “Ji Regret Box”: name only — the on-disk folder, existing settings and the files inside are untouched, and restores work as before.\nThe History page is renamed “Scan history”, with no description under the title.\nSpace analysis gains a Downloads section: the Downloads folder is reported grouped by type and age, old installers listed separately; report only, no delete entry.\nEvery file in the Downloads inventory shows an icon: installers show their own icon, other files get their system type icon, just like in Explorer.\nAfter a cleanup the app rescans automatically so the numbers refresh at once; starting a new cleanup replaces the previous report with the new one.\nThe “space actually freed” figure is now measured per drive involved and itemized by drive in the report.\nA launcher is included: double-click it to start JiQing; if the .NET runtime is missing it tells you, in Chinese, where to download it.\nSystem space gains a Windows 11 point-in-time restore report: size only, no delete entry.\nTwo new report-only rules: the on-device AI model caches of Chrome and Edge — deleting them only makes the browser download them again, so just the size is reported, with a pointer to the browser setting that turns the feature off.\nThe diagnostic log is renamed to a plain “JiQing log” name: the old file name contained “crash” even for normal runs; it is now one file per day, named by date.\n“Process running” notes are red everywhere — cards, the detail dialog and the cleanup report; the Home summary bar about skipped items turns yellow instead.\nThe About page now links to the JiBo player project page; one click takes you there.\nThe built-in guide is now illustrated: every section comes with a diagram.\nRules grow to 265.', false],
  ['v0.3.27.0', '只修专清一个毛病：按月清理勾了月份却不算数。\n勾中月份就自动算进已选，全部取消就自动退出。\n卡片、底部合计、确认弹窗三处数字同源。\n其他模式和首页没动。规则还是 262 条。', 'Fixes one chat-cleanup bug: months ticked under Clean by month did not count.\nA ticked month now counts the item as selected; unticking every month deselects it.\nCard, Selected total and confirmation all agree.\nOther modes and Home untouched. Still 262 rules.', false],
  ['v0.3.26.0', '修专清扫描变慢的回归：混合路线改按整棵目标树累计判断要不要走 MFT。\nQQ 群图片那种几千个小文件夹的树不再逐个遍历（真机曾约 141 秒）。\n新增仅报告「权限记录日志异常膨胀」（规则增至 262 条）：.db-wal 涨过 1 GB 就报出来。\n正解是装 KB5095093 更新，不要直接删这个文件。\n另删掉设置页一行过时的指路告示。', 'Fixes the chat-scan slowdown: the hybrid route now judges the MFT switch over the whole target tree, not per folder.\nTrees of thousands of small folders (QQ group images) are no longer walked file by file (about 141 seconds on a real machine before).\nNew report: permission-record log ballooning (rules reach 262) — past 1 GB, CapabilityAccessManager.db-wal is reported.\nReport only, no delete entry; the proper fix is the KB5095093 update — do not delete the file.\nSettings also drops one stale signpost line.', false],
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
    <div class="set-row"><label>${L('同系列','Also in the family')}</label><button class="link-btn" id="abJibo">极播 · github.com/xiyanwanjiaa/jibo-player</button><span class="hint">${L('同系列的安卓本地播放器，点开看它的项目页。','A sibling Android local player — click to open its project page.')}</span></div>
    <div class="set-row"><label>${L('检查更新','Check for updates')}</label><button class="btn small" id="abUpdate">${L('打开最新版发布页','Open the latest release page')}</button><span class="upd-mark" id="abUpdateMark" style="display:${S.update && S.update.hasUpdate ? '' : 'none'}">${L('有新版 ','New version ')}${esc((S.update && S.update.latestTag) || '')}</span><span class="hint" id="abUrlMsg">${L('点开看最新版发布页；启动时顺手查一次新版，只提醒、不自动下载。','Click to open the latest release page; at startup the app checks once for a newer version — notify only, never automatic downloads.')}</span></div>
    <div class="set-row"><label>${L('问题反馈','Report a problem')}</label><button class="btn small" id="abFeedback">${L('一键反馈','Send feedback')}</button><span class="hint">${L('不用注册 GitHub、不用开浏览器：点开先看清发送内容，确认后直接发到项目问题区。只在你点发送时才联网。','No GitHub account, no browser needed: see what will be sent first, then send it right from the app to the project’s issue tracker. It only goes online when you press Send.')}</span></div>
    <div class="set-row"><label>${L('开源协议','License')}</label><span>${L('GPLv3（GNU 通用公共许可证第 3 版）','GPLv3 (GNU General Public License v3)')}</span></div>
    <div class="set-row"><label>${L('运行前置','Requirements')}</label><span class="hint">${L('需要 .NET 8 桌面运行时；先双击包里的「极清启动器」——没装运行时，它带你去微软官网下载。','Requires the .NET 8 desktop runtime; start with the launcher in the package — if the runtime is missing it takes you to Microsoft’s download page.')}</span></div>
  </div>
  <div class="set-group about-group guide-entry"><h2>${icon('book')}${L('使用说明','User guide')}</h2>
    <div class="hint" style="line-height:1.75">${L('新手建议使用本指南','New users are advised to use this guide.')}</div>
    <div style="margin-top:10px"><button class="btn primary" id="abGuide">${L('打开使用说明','Open the user guide')}</button></div>
  </div>
  <div class="set-group about-group about-notes"><h2>${L('更新记录','Release notes')}</h2>
    ${RELEASE_NOTES.map((r) => `<div class="rel-row"><span class="rel-side"><span class="rel-ver">${esc(r[0])}</span>${r[3] ? `<span class="rel-test">${L('测试','Test')}</span>` : ''}</span><span class="rel-text">${esc(L(r[1], r[2]))}</span></div>`).join('')}
  </div>
  <div class="set-group about-group"><h2>${L('使用前注意','Before you use it')}</h2>
    <div class="hint" style="line-height:1.75">${L('动手清理之前，先看清预览里列出的东西和你的勾选，确认都是你想清的，再点确认。','Before cleaning, read the preview list and your ticks carefully, make sure everything is what you intend to clean, then confirm.')}</div>
    <div class="hint" style="line-height:1.75">${L('重要数据请自己先备份好。','Back up important data yourself first.')}</div>
    <div class="hint" style="line-height:1.75">${L('在极清里删掉的文件先进极.后悔箱，默认保留 7 天，期间可原样恢复；到期自动清掉的、和少数不经极.后悔箱直删的，删了就找不回来。','Files deleted in JiQing go to Ji Regret Box first, kept 7 days by default and restorable as-is; items auto-cleared on expiry, and the few deleted directly without Ji Regret Box, cannot be recovered.')}</div>
    <div class="hint" style="line-height:1.75">${L('改系统设置（比如页面文件、休眠、组件存储的 ResetBase）之前，把每一项的说明和代价看完再决定，有些改完是撤不回来的。','Before changing system settings (page file, hibernation, component-store ResetBase, etc.), read each item’s explanation and cost — some changes cannot be undone.')}</div>
    <div class="hint" style="line-height:1.75">${L('极清是免费分享的个人作品，不保证每台电脑都万无一失；用前先看清说明，有问题可以在 GitHub 反馈，我都会看。','Jiqing is a free personal project and can\'t be guaranteed to work perfectly on every PC. Read the notes first — problems can be reported on GitHub and I\'ll take a look.')}</div>
  </div>
  <div class="set-group about-group"><h2>${L('鸣谢','Credits')}</h2>
    <div class="hint" style="line-height:1.75">${L('部分规则的路径参考了肥鱼清理、winapp2、BleachBit 等公开资料，经交叉核对后收录；取舍、分档与安全边界由极清自定，代码与规则组织为原创。另感谢外部 AI 交叉验证对 v0.3.4.6 规则修订的贡献。','Some rule paths reference public sources such as Feiyu Cleanup, winapp2 and BleachBit, cross-checked before inclusion; selection, tiering and safety boundaries are JiQing’s own, and the code and rule organisation are original. Thanks also to external AI cross-checking that contributed to the v0.3.4.6 rule revisions.')}</div>
    <div style="margin-top:8px"><button class="link-btn" id="abCredToggle">${L('展开来源地址','Show source addresses')}</button></div>
    <div id="abCredAddrs" style="display:none;margin-top:6px">
      <div class="addr-row"><span class="addr-name">winapp2</span><span class="mono addr-text">https://github.com/MoscaDotTo/Winapp2</span><button class="btn small copy-btn" data-copy="https://github.com/MoscaDotTo/Winapp2">${L('复制','Copy')}</button></div>
      <div class="addr-row"><span class="addr-name">BleachBit</span><span class="mono addr-text">https://github.com/bleachbit/bleachbit</span><button class="btn small copy-btn" data-copy="https://github.com/bleachbit/bleachbit">${L('复制','Copy')}</button></div>
      <div class="hint" style="margin-top:6px;line-height:1.75">${L('肥鱼清理没有公开仓库，只在此留名致谢。地址特意做成纯文本，不会一点就跳走浏览器——想去看，复制后自己粘贴到浏览器打开。','Feiyu Cleanup has no public repository, so it is thanked by name only. The addresses are plain text on purpose — they never jump you into a browser; copy and paste one yourself if you want to look.')}</div>
    </div>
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
  const jibo = $('#abJibo'); if (jibo) jibo.onclick = () => open('https://github.com/xiyanwanjiaa/jibo-player');
  const upd = $('#abUpdate'); if (upd) upd.onclick = () => open('https://github.com/xiyanwanjiaa/jiqing/releases/latest');
  const fb = $('#abFeedback'); if (fb) fb.onclick = () => openFeedback();
  // 使用说明入口（v0.3.23.0）：独立说明页，入口只留关于页这一处
  const gd = $('#abGuide'); if (gd) gd.onclick = () => gotoGuide();
  // 鸣谢来源地址展开区（v0.3.22.0）：默认收起，点开才露出纯文本地址
  const ct = $('#abCredToggle');
  if (ct) ct.onclick = () => {
    const box = $('#abCredAddrs');
    if (!box) return;
    const show = box.style.display === 'none';
    box.style.display = show ? '' : 'none';
    ct.textContent = show ? L('收起来源地址','Hide source addresses') : L('展开来源地址','Show source addresses');
  };
  bindCopyBtns(view);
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
  const nav = { home: 'Home', chatclean: 'QQ/WeChat cleanup', analysis: 'Space analysis', sysspace: 'System space', residue: 'Leftover finder', clinic: 'Can’t-delete clinic', quarantine: 'Ji Regret Box', history: 'History', settings: 'Settings', about: 'About' };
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
