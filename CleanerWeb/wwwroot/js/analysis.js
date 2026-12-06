// 空间分析页：树表（懒加载展开 + 排序 + 下钻）/ 矩形树图（Canvas）/ 文件榜 / 扩展名统计，三视图联动。
// 节点右键菜单与 WPF 版 NodeMenu 等价：打开/资源管理器/定位/复制路径/复制文件名/改名/删进隔离/送去清理/属性。
'use strict';

window.AnalysisView = (function () {
  const A = {
    state: null,        // analysis.getCurrent 的返回
    _epoch: 0,          // 本页渲染代际（v0.3.7.3）：renderInner 进页时捕获 app.js 的 viewEpoch，异步续体碰 DOM 前先验
    analyzing: false,
    rows: [],           // 树表平铺行：{dto, depth, expanded, kind: dir|file|more, showAll}
    childCache: new Map(),   // 目录 path → {dirRows, fileRows}（原始 DTO，排序在构建行时现算）
    rootEntry: null,    // 当前目录的子项原料 {dirRows, fileRows}，与 childCache 同形
    rootShowAll: false, // 根级文件截断是否已放开（v0.2.8 防护）
    selected: null,     // {path, isDir}
    compareOpen: true,  // 对比区展开态（v0.2.5）
    residueOpen: true,  // 残留全景区展开态（v0.3.6）
    ledgerOpen: true,   // 对账单展开态（v0.3.8）
    regrowthOpen: true, // 回涨榜展开态（v0.3.8）
    bigOnly: false,
    extFilter: null,
    treemapItems: [],
    files: [],
    exts: []
  };
  // 直属文件直展的渲染防护（v0.2.8）：一个目录直属文件超过这个数（如 System32
  // 数千个），默认只展排序后的前 FILE_LIMIT 个文件行，余下一行「还有 M 个
  // 文件…」点开全量。F34（v0.3.8.1）：宿主默认也只回前 FILE_LIMIT 个＋总数，
  // 点开全量时才拉全量（limit=0），不再每次展开都搬整表。
  const FILE_LIMIT = 200;

  function sel() { return A.selected; }
  function setSel(path, isDir) {
    A.selected = path ? { path, isDir } : null;
    $$('#view tr[data-path]').forEach((tr) => tr.classList.toggle('sel', !!path && tr.dataset.path === path));
    drawTreemapSelection();
  }

  // 顶层守卫（v0.2.0.3 防线）：渲染期任何未预期的抛错都落到统一错误态＋重试并
  // 上报宿主日志，不许这一页静默空白（与 app.js switchView 的兜底互为双保险）。
  async function render() {
    try { await renderInner(); }
    catch (e) {
      if (window.B && B.logError) B.logError('analysis', e);
      if (typeof viewErrorState === 'function') { viewErrorState('空间分析没能打开', e, render); return; }
      throw e;
    }
  }
  async function renderInner() {
    const ep = viewEpoch();
    A._epoch = ep;
    const view = $('#view');
    view.classList.add('fill');   // 整高填充模式（v0.2.2）：面板随窗口拉伸，离页时 app.js switchView 撤掉
    A.zoomed = null;
    view.classList.remove('zoom-dirs'); view.classList.remove('zoom-map');
    // 骨架先行（v0.3.7.4）：进页第一件事是把页面本体写出来并绑好所有交互，
    // 然后立刻返回——switchView 的「[切页] 完成」只等骨架。盘符与分析状态
    // 改由 activate() 在后台慢慢取、取到再填（每段打细分面包屑）。旧版
    // （≤v0.3.7.3）先 await drives.list＋getCurrent 才写 innerHTML，宿主侧
    // 任一调用卡住，页面永远停在旧页、完成行永不出现（v0.3.7.3 笔记本
    // 真机实证：日志止于「[切页] 开始 analysis」、窗口未响应）。
    view.innerHTML = `
    <div class="view-head"><h1>空间分析</h1><span class="sub">看清每个盘里到底是什么在占地方</span></div>
    <div class="an-toolbar">
      <select id="anDrive"></select>
      <button class="btn primary" id="anStart">${icon('chart')}开始分析</button>
      <button class="btn" id="anCancel" style="display:none">取消</button>
      <button class="btn" id="anExport">${icon('export')}导出报告 · 给 AI 分析</button>
      <label class="check-line" title="导出给 AI 看的报告时，把路径里的 Windows 用户名换成占位符"><input type="checkbox" id="anRedact" checked> 导出时隐藏用户名</label>
      <span class="an-route" id="anRoute">正在读取分析状态…</span>
    </div>
    <div class="an-customrow" id="anCustomRow">
      <span class="an-custom-label">自定义文件夹</span>
      <span class="an-custom-path none" id="anCustomPath">未选择（点右侧按钮选一个文件夹作分析根目录）</span>
      <button class="btn small" id="anPickFolder">选择文件夹…</button>
    </div>
    <!-- 板块顺序（v0.3.8.5 用户拍板）：目录占用＋占用图置顶（打开第一眼就是
         主菜），对账单紧随其后，其余（回涨榜/空间对比/已删除残留/大文件榜/
         按扩展名）保持原相对顺序排在后面。只调顺序、不动各板块内部。 -->
    <div class="an-grid">
      <div class="an-panel dirs-panel">
        <div class="p-head">目录占用
          <span class="right"><button class="btn small" id="anZoomDirs">放大</button><button class="btn small" id="anUp">${icon('up')}返回上级</button></span>
        </div>
        <div class="crumbs" id="anCrumbs"></div>
        <div class="grid-scroll"><table class="grid" id="anTree">
          <thead><tr>
            <th data-k="name" class="nm-cell">文件夹</th><th data-k="percent" class="num">父级%</th><th data-k="size" class="num">大小</th>
            <th data-k="alloc" class="num col-opt">分配</th><th data-k="count" class="num">项目（文件/夹）</th><th data-k="time">修改时间</th><th class="col-opt">属性</th>
          </tr></thead>
          <tbody></tbody>
        </table></div>
      </div>
      <div class="an-panel tm-panel">
        <div class="p-head">占用图（当前目录）<span class="right" style="color:var(--faint);font-weight:400;font-size:12px">点目录块下钻 · 空白处右键返回上级</span><span class="right"><button class="btn small" id="anZoomMap">放大</button></span></div>
        <canvas id="treemapCanvas"></canvas>
      </div>
    </div>
    <div class="an-compare" id="anLedger" style="display:none"></div>
    <div class="an-compare" id="anRegrowth" style="display:none"></div>
    <div class="an-compare" id="anCompare" style="display:none"></div>
    <div class="an-compare" id="anResidue" style="display:none"></div>
    <div class="an-bottom">
      <div class="an-panel">
        <div class="p-head">大文件榜
          <span class="right"><label class="check-line"><input type="checkbox" id="anBigOnly"> 只看大文件</label></span>
        </div>
        <div style="padding:6px 13px;color:var(--faint);font-size:12px" id="anFilesNote"></div>
        <div class="grid-scroll"><table class="grid" id="anFiles">
          <thead><tr><th class="nm-cell">文件名</th><th class="num">大小</th><th class="num col-opt">分配</th><th>修改时间</th><th>所在目录</th></tr></thead>
          <tbody></tbody>
        </table></div>
      </div>
      <div class="an-panel ext-panel">
        <div class="p-head">按扩展名</div>
        <div class="grid-scroll"><table class="grid" id="anExts">
          <thead><tr><th>扩展名</th><th class="num">大小</th><th class="num">%</th><th class="num col-cnt">文件数</th></tr></thead>
          <tbody></tbody>
        </table></div>
      </div>
    </div>`;
    $('#anStart').onclick = startAnalysis;
    // 自定义文件夹（v0.3.2 起，v0.3.7.5 改形）：独立一行——路径文本＋
    // 「选择文件夹…」按钮，不再借道盘符下拉的哨兵选项。旧实现把
    // 「自定义文件夹…」做成 select 的一个 option：点它之后，原生 select
    // 的脸面在模态文件夹框弹出期间停在该哨兵文案上，框关回来时 WebView2
    // 把这张脸在下拉下方又重绘了一份（真机截图：灰色重复框压住提示行），
    // 且选中路径只能挤在 select 脸面里、长路径看不全。现 select 只装真实
    // 根目录（盘符＋已选过的自定义路径），选文件夹走普通 HTML 按钮：
    // 原生控件脸上永远不会出现哨兵文案，路径在专属行里完整可见。
    $('#anDrive').addEventListener('change', () => { A._lastDriveSel = $('#anDrive').value; });
    $('#anPickFolder').onclick = pickCustomFolder;
    $('#anCancel').onclick = () => B.call('analysis.cancel');
    $('#anExport').onclick = exportReport;
    $('#anUp').onclick = async () => { applyState(await B.call('analysis.up')); };
    $('#anBigOnly').onchange = (e) => { A.bigOnly = e.target.checked; loadFiles(); };
    $$('#anTree th[data-k]').forEach((th) => th.onclick = async () => {
      if (!A.state || !A.state.hasResult) return;   // 无结果时点表头无意义（旧写法会拿 null 解引用、把 TypeError 原文弹给用户）
      try { const r = await B.call('analysis.setSort', { key: th.dataset.k }); A.state.sortKey = r.sortKey; A.state.sortDesc = r.sortDesc; if (A.rootEntry) A.rootEntry.dirRows = r.children || []; A.rootShowAll = false; paintRoot(); markSort(); } catch (e) { toast(e.message); }
    });
    bindTreemap();
    bindZoom();
    // 占用图尺寸自愈（v0.3.7.3）：画布位图按测量当刻的 clientWidth 一次性算定，
    // 之后面板宽度再变（窗口缩放、布局重排）位图就与显示盒对不上、右半被裁。
    // 挂 ResizeObserver 盯住画布，尺寸一变就重排——不管当初是什么原因变的，
    // 位图永远跟显示盒一致。观察目标随进页重建，旧观察先断开防叠加。
    if (A._tmObs) { A._tmObs.disconnect(); A._tmObs = null; }
    {
      const tmCv = $('#treemapCanvas');
      if (tmCv && window.ResizeObserver) {
        let tmT = 0;
        A._tmObs = new ResizeObserver(() => {
          clearTimeout(tmT);
          tmT = setTimeout(() => { if (tmCv.isConnected) refreshTreemap(); }, 150);
        });
        A._tmObs.observe(tmCv);
      }
    }
    A.rootEntry = { dirRows: [], fileRows: [] }; A.rootShowAll = false; paintRoot();
    // 同步直填（v0.3.7.6）：宿主随 app.init 同步给的逻辑盘符清单先进下拉，
    // 默认系统盘当场可选——不依赖 activate 的异步精查（它迟到、失败或被
    // 代际校验丢弃，都只影响增量刷新）。差异定案：.7.1 及以前填充是同步
    // 渲染路径的一部分、必达；.7.3 异步激活把它挪进可丢弃的续体，慢机上
    // drives.list 一超时下拉就永久空置——本版把「必达」搬回同步层。
    if (window.SysInitDrives) fillDriveOptions(window.SysInitDrives, null);
    // resize 监听只注册一次（v0.2.0.4）：旧写法每次进本页都叠加一个，切换页面
    // 次数越多，一次 resize 触发的树图刷新（桥接往返）就越多。
    if (!A._resizeBound) {
      A._resizeBound = true;
      window.addEventListener('resize', debounce(() => { if (window.AnalysisView && $('#treemapCanvas')) refreshTreemap(); }, 200));
    }
    // 探活增量刷新（v0.3.7.8）：宿主后台探活有新结算时推 drives.updated——
    // 本页在场就再取一次 drives.list（读的是缓存快照、瞬时返回）把下拉
    // 按最新就绪状态重填；fillDriveOptions 会保住用户当前选择，刷新不抢。
    if (!A._drivesUpdBound) {
      A._drivesUpdBound = true;
      B.on('drives.updated', async () => {
        if (!$('#anDrive')) return;
        try { const d = await B.call('drives.list'); if (d && $('#anDrive')) fillDriveOptions(d, null); } catch (_) {}
      });
    }
    activate(ep);   // 数据段：即发即忘，骨架不等它（见 activate 注释）
  }

  // 激活第二段（v0.3.7.4）：盘符与会话状态在后台取，取到一段填一段，
  // 每段之间打细分面包屑——下次再卡，日志停在哪一段就点名哪一段。
  // 两个调用都有前端超时（8s/10s）兜底：最坏情况降级为「无结果」空态，
  // 页面本体已经立住，用户随时能切走，不再有「完成行永不出现」。
  async function activate(ep) {
    // 增量刷新（v0.3.7.6 改口径）：同步直填已在 renderInner 做过，下拉此时
    // 必有默认项；这里只把精查清单（IsReady 过滤）与会话状态分段补上——
    // 迟到、失败、被代际校验丢弃，统统无妨，不再是下拉有没有内容的命门。
    let drives = null;
    try { drives = await withTimeout(B.call('drives.list'), 8000, '读取盘符'); } catch (_) {}
    if (drives && (!drives.drives || !drives.drives.length)) {
      // 精查回空（慢机首回枚举抖动）：留痕并重试一次；再空就沿用同步清单。
      if (window.B && B.logError) B.logError('drives-empty', new Error('drives.list 返回空清单，已自动重试一次'));
      try { drives = await withTimeout(B.call('drives.list'), 8000, '读取盘符'); } catch (_) { drives = null; }
      if (drives && !drives.drives) drives = null;
      if (drives && !drives.drives.length) drives = null;
    }
    if (drives && epochAlive(ep)) fillDriveOptions(drives, null);
    let cur = { hasResult: false };
    try { cur = await withTimeout(B.call('analysis.getCurrent'), 10000, '读取分析状态'); } catch (_) {}
    if (window.B && B.stage) B.stage('[切页] 数据就绪 analysis');
    if (!epochAlive(ep)) return;
    if (drives) fillDriveOptions(drives, cur);
    if (!cur.hasResult) {
      const rt = $('#anRoute');
      if (rt) rt.textContent = '选一个盘，点「开始分析」。管理员身份下 NTFS 盘走 MFT 直读，快得多。';
      return;
    }
    applyState(cur);
    if (window.B && B.stage) B.stage('[切页] 首帧完成 analysis');
    loadLedger(); loadRegrowth(); loadCompare(); loadResidue();
  }

  // 自定义文件夹行（v0.3.7.5）：路径全文写专属行（可断行、带 title 悬停），
  // 选完立刻可见全貌；取消选择框则整行纹丝不动，不存在「回落」一说。
  function setCustomPath(path) {
    const el = $('#anCustomPath');
    if (!el) return;
    el.textContent = path;
    el.title = path;
    el.classList.remove('none');
  }
  async function pickCustomFolder() {
    try {
      const r = await B.call('analysis.pickFolder');
      if (!r || !r.path) return;   // 取消：选择与路径行都不变
      const selEl = $('#anDrive');
      let opt = [...selEl.options].find((o) => o.value === r.path);
      if (!opt) {
        opt = new Option(r.path + '（自定义文件夹）', r.path);
        selEl.add(opt);   // 追加为正式选项（下拉里从此能直接再选它）
      }
      selEl.value = r.path;
      A._lastDriveSel = r.path;
      setCustomPath(r.path);
      startAnalysis();
    } catch (e) { toast(e.message); }
  }

  // 盘符下拉的选项填充：同步直填（renderInner，数据来自 app.init）与异步
  // 精查刷新（activate）共用。选中优先级：已有结果的盘 > 用户当前选择
  // （刷新不抢） > 宿主默认项 > 系统盘 > 第一项；定选后显式写 value 并
  // 打一条 [盘符] 面包屑——填充结果从此在日志里可查，不再静默。
  // 自定义根目录（已有结果且不在盘清单里）补一项并同步到专属行
  // （v0.3.7.5：下拉不再有「自定义文件夹…」哨兵项，选文件夹走专属行按钮）。
  function fillDriveOptions(drives, cur) {
    const selEl = $('#anDrive');
    if (!selEl) return;
    drives = drives || {};
    const list = drives.drives || [];
    const curDrive = cur && cur.hasResult ? cur.drive : null;
    const custom = curDrive && !list.some((d) => d.name === curDrive) ? curDrive : null;
    const prevSel = selEl.value || A._lastDriveSel || '';
    selEl.innerHTML =
      list.map((d) => `<option value="${esc(d.name)}">${esc(d.name)}${d.isSystem ? '（系统盘）' : ''}</option>`).join('') +
      (custom ? `<option value="${esc(custom)}">${esc(custom)}（自定义文件夹）</option>` : '');
    const names = list.map((d) => d.name); if (custom) names.push(custom);
    const sysName = (list.find((d) => d.isSystem) || {}).name;
    let chosen = '';
    for (const cand of [curDrive, prevSel, drives.defaultDrive, sysName, names[0]]) {
      if (!cand) continue;
      const hit = names.find((n) => n.toLowerCase() === String(cand).toLowerCase());
      if (hit) { chosen = hit; break; }
    }
    if (chosen) selEl.value = chosen;
    A._lastDriveSel = selEl.value;
    if (custom) setCustomPath(curDrive);
    if (window.B && B.stage) B.stage(`[盘符] 下拉已填充 ${names.length} 项，选中 ${selEl.value || '（空）'}`);
  }

  // ---------------- 面板放大（v0.3.7.4） ----------------
  // 目录占用/占用图在分析页里各占一角，细看时双击面板头（或点「放大」钮）
  // 把该面板撑满整个内容区。同一个 DOM 元素靠 CSS 原地放大——树表的展开/
  // 选中状态就在原元素上，不重建、不重取数据、不重新分析；再双击面板头、
  // 点「还原」或按 Esc 回原位。进入/还原各打一条 [放大] 面包屑。
  function setZoom(kind) {
    const prev = A.zoomed;
    if (prev === kind) return;
    A.zoomed = kind;
    const view = $('#view');
    if (!view) return;
    view.classList.toggle('zoom-dirs', kind === 'dirs');
    view.classList.toggle('zoom-map', kind === 'map');
    const zd = $('#anZoomDirs'); if (zd) zd.textContent = kind === 'dirs' ? '还原' : '放大';
    const zm = $('#anZoomMap'); if (zm) zm.textContent = kind === 'map' ? '还原' : '放大';
    if (window.B && B.stage) {
      if (kind) B.stage(`[放大] ${kind === 'dirs' ? '目录占用' : '占用图'} 进入`);
      else if (prev) B.stage(`[放大] ${prev === 'dirs' ? '目录占用' : '占用图'} 还原`);
    }
    // 画布尺寸随布局变：进占用图放大、出任何放大都要重排一次（其自带的
    // ResizeObserver 也会兜一遍）；进目录占用放大时画布被藏起来，不量它。
    if (kind !== 'dirs') refreshTreemap();
  }
  function bindZoom() {
    const zd = $('#anZoomDirs'); if (zd) zd.onclick = () => setZoom(A.zoomed === 'dirs' ? null : 'dirs');
    const zm = $('#anZoomMap'); if (zm) zm.onclick = () => setZoom(A.zoomed === 'map' ? null : 'map');
    const dh = document.querySelector('#view .dirs-panel .p-head');
    if (dh) dh.addEventListener('dblclick', (e) => { if (e.target.closest('button')) return; setZoom(A.zoomed === 'dirs' ? null : 'dirs'); });
    const mh = document.querySelector('#view .tm-panel .p-head');
    if (mh) mh.addEventListener('dblclick', (e) => { if (e.target.closest('button')) return; setZoom(A.zoomed === 'map' ? null : 'map'); });
    if (!A._escBound) {
      A._escBound = true;
      document.addEventListener('keydown', (e) => {
        if (e.key === 'Escape' && A.zoomed && document.querySelector('#view.zoom-dirs, #view.zoom-map')) setZoom(null);
      });
    }
  }

  function debounce(fn, ms) { let t; return () => { clearTimeout(t); t = setTimeout(fn, ms); }; }

  async function startAnalysis() {
    if (A.analyzing) return;
    const drive = $('#anDrive').value;
    if (!drive) {
      // 未选守卫（v0.3.7.6）：没有有效目标时只给人话提示、直接返回，绝不
      // 调用引擎——旧版把空串一路喂到 DriveInfo，英文 ArgumentException
      // 原文（Parameter 'driveName'）直接弹到用户脸上。
      toast('先选一个文件夹再开始分析。');
      const rt0 = $('#anRoute'); if (rt0) rt0.textContent = '还没有选要分析的位置。';
      return;
    }
    A.analyzing = true;
    $('#anStart').disabled = true;
    $('#anCancel').style.display = '';
    $('#anRoute').textContent = '正在分析 ' + drive + ' …（大盘可能要一会儿）';
    try {
      const st = await B.call('analysis.start', { drive });
      // 分析期间用户可以切走（导航没锁）：结果已在宿主会话里，下次进页
      // renderInner 会现取——本续体不许再碰已卸下的页面元素。
      if (!epochAlive(A._epoch)) return;
      A.childCache.clear(); A.extFilter = null; setSel(null);
      applyState(st);
      await loadFilesAndExts();
      loadLedger();
      loadRegrowth();
      loadCompare();
      loadResidue();
      toast('分析完成。');
    } catch (e) {
      if (epochAlive(A._epoch)) {
        if (e.message !== '已取消。') toast('分析出错：' + e.message);
        const rt = $('#anRoute'); if (rt) rt.textContent = '分析未完成。';
      }
    } finally {
      A.analyzing = false;
      const b = $('#anStart'); if (b) b.disabled = false;
      const c = $('#anCancel'); if (c) c.style.display = 'none';
    }
  }

  async function exportReport() {
    if (!A.state || !A.state.hasResult) { toast('先完成一次分析。'); return; }
    // AI 可读报告（v0.2.3）：落盘前先把丑话说清——保存到自选位置、内容含路径
    // 与大小、外发前自行检查；脱敏状态按工具栏开关如实告知。
    const redact = $('#anRedact') ? $('#anRedact').checked : true;
    const ok = await showModal({
      title: '导出 AI 分析报告', iconName: 'export', okText: '选保存位置',
      body: `报告将保存到你接下来选的位置（文件名带日期）。\n\n这份报告是给 AI 看的：里面有各文件夹和大文件的路径、大小。发给 AI 之前，请自己先检查一遍内容。\n\n用户名脱敏：${redact ? '开着——路径里的用户名会换成 <用户>' : '已关——路径里会带你的真实用户名'}。`
    });
    if (!ok) return;
    try {
      const r = await B.call('analysis.export', { redact });
      // 导出完成要把「拿去怎么用」说清（v0.2.6 用户点名）：光告诉存哪儿不够，
      // 三步用法＋「文件开头写好了问法」一并交代，用户照着做就能拿到分析。
      if (r.saved) await showModal({
        title: '报告已导出，拿去问 AI', iconName: 'export', okText: '知道了', cancelText: '关闭',
        body: `报告已存到：\n${r.path}\n\n怎么用（文件开头已经写好了问法，直接发就行）：\n1. 打开你常用的 AI，比如 ChatGPT、DeepSeek、豆包；\n2. 把这个文件发给它（发不了文件，就打开文件、全选复制、粘贴过去）；\n3. 它会告诉你：什么在占地方、哪些能安全清理、哪些绝对不要手删。`
      });
    }
    catch (e) { toast(e.message); }
  }

  // 单项导出给 AI（v0.3.2）：右键任意文件/文件夹行，把这一项的小报告存成文件，
  // 用户拿去喂自己的 AI——不用 Key，与内置「问 AI」（要 Key、软件内直问）分工。
  // 弹窗两段与全盘导出同构：导出前说清内容与脱敏状态，导出后给三步用法。
  async function exportItemReport(path, isDir) {
    const redact = $('#anRedact') ? $('#anRedact').checked : true;
    const ok = await showModal({
      title: '导出单项 AI 分析报告', iconName: 'export', okText: '选保存位置',
      body: `将为这一项生成一份小报告：\n${path}\n\n报告是给 AI 看的：${isDir ? '含这一项的总大小、内部构成和最大的文件' : '含这一项的大小、类型和它所在目录的情况'}。发给 AI 之前，请自己先检查一遍内容。\n\n用户名脱敏：${redact ? '开着——路径里的用户名会换成 <用户>' : '已关——路径里会带你的真实用户名'}。`
    });
    if (!ok) return;
    try {
      const r = await B.call('analysis.exportItem', { path, isDir, redact });
      if (r.saved) await showModal({
        title: '报告已导出，拿去问 AI', iconName: 'export', okText: '知道了', cancelText: '关闭',
        body: `报告已存到：\n${r.path}\n\n怎么用（文件开头已经写好了问法，直接发就行）：\n1. 打开你常用的 AI，比如 ChatGPT、DeepSeek、豆包；\n2. 把这个文件发给它（发不了文件，就打开文件、全选复制、粘贴过去）；\n3. 它会告诉你：这一项是什么、占这么多是否正常、能不能安全清理、该怎么清。`
      });
    }
    catch (e) { toast(e.message); }
  }

  // ---------------- 空间对账单（v0.3.8） ----------------
  // 整盘分析才有账可对：盘的已用 = 各顶层目录 + 看不见的系统账（卷影/休眠/
  // 页面文件/元数据），逐项拆开摆平，最后给差额与结论。组装在宿主引擎，
  // 这里只渲染；读不到容量时只出拆解、不下差额结论（宿主 diffVerdict 已处理）。
  async function loadLedger() {
    const ep = A._epoch;
    const box = $('#anLedger');
    if (!box) return;
    if (!A.state || !A.state.hasResult) { box.style.display = 'none'; box.innerHTML = ''; return; }
    let led;
    try { led = await B.call('analysis.ledger'); }
    catch (e) {
      if (!epochAlive(ep) || !box.isConnected) return;
      box.style.display = '';
      box.innerHTML = `<div class="cmp-hint">空间对账单这次没读出来：${esc(e.message)}（不影响其它功能，下次分析后会再试）</div>`;
      if (window.B && B.logError) B.logError('analysis.ledger', e);
      return;
    }
    if (!epochAlive(ep) || !box.isConnected) return;
    if (!led || !led.hasData) { box.style.display = 'none'; box.innerHTML = ''; return; }
    box.style.display = '';
    const rows = (led.lines || []).map((l) => `<tr>
        <td class="nm-cell"><span class="nm"><span>${esc(l.label)}</span></span>
          <div class="led-sub">${esc(l.what)} ${esc(l.verdict)}</div></td>
        <td class="num">${l.isReference ? '参考' : esc(l.sizeText)}</td></tr>`).join('');
    box.innerHTML = `
    <div class="an-panel cmp-panel">
      <div class="p-head">空间对账单<span class="cmp-dates">${esc(led.driveText)} · 把「对不上的那一半」逐项摆出来</span>
        <span class="right"><button class="btn small" id="ledToggle">${A.ledgerOpen ? '收起' : '展开'}</button></span></div>
      <div class="cmp-body" ${A.ledgerOpen ? '' : 'style="display:none"'}>
        ${led.hasCapacity
          ? `<div class="cmp-note">总容量 ${esc(led.capacityText)}，已用 ${esc(led.usedText)}，可用 ${esc(led.freeText)}。下面逐项拆完能对上 ${esc(led.explainedText)}，差额 ${esc(led.diffText)}。</div>`
          : `<div class="cmp-note">这次没读到这个盘的容量与可用空间（设备可能未就绪），只把扫描到的部分逐项拆开，不下差额结论。</div>`}
        ${rows ? `<div class="cmp-scroll"><table class="grid cmp-grid"><tbody>${rows}</tbody></table></div>` : ''}
        <div class="cmp-note" style="color:var(--muted)">${esc(led.diffNote)}</div>
      </div>
    </div>`;
    const ledTgl = box.querySelector('#ledToggle');
    if (ledTgl) ledTgl.onclick = () => { A.ledgerOpen = !A.ledgerOpen; loadLedger(); };
  }

  // ---------------- 回涨榜（v0.3.8） ----------------
  // 与空间对比同源（两份快照），但只看「涨」并逐项给原因标签与处置——
  // 回答的是「清完怎么又满了」，不是「谁变大了」。基线口径由宿主按清理
  // 标记决定（上次清理之后 / 与上次分析对比）。
  async function loadRegrowth() {
    const ep = A._epoch;
    const box = $('#anRegrowth');
    if (!box) return;
    if (!A.state || !A.state.hasResult) { box.style.display = 'none'; box.innerHTML = ''; return; }
    let rg;
    try { rg = await B.call('analysis.regrowth'); }
    catch (e) {
      if (!epochAlive(ep) || !box.isConnected) return;
      box.style.display = '';
      box.innerHTML = `<div class="cmp-hint">回涨榜这次没读出来：${esc(e.message)}（不影响其它功能，下次分析后会再试）</div>`;
      if (window.B && B.logError) B.logError('analysis.regrowth', e);
      return;
    }
    if (!epochAlive(ep) || !box.isConnected) return;
    if (!rg || !rg.hasData) { box.style.display = 'none'; box.innerHTML = ''; return; }
    box.style.display = '';
    const rows = (rg.items || []).map((e) => `<div class="cmp-row">
        <span class="cmp-nm" title="${esc(e.path)}">${esc(e.name)}</span>
        <span class="cmp-trans"><span class="cmp-tag add">${esc(e.causeLabel)}</span> ${esc(e.advice)}</span>
        <span class="cmp-delta-cell"><span class="cmp-delta up">${esc(e.deltaText)}</span></span></div>`).join('');
    box.innerHTML = `
    <div class="an-panel cmp-panel">
      <div class="p-head">回涨榜<span class="cmp-dates">${esc(rg.baselineText)} · ${esc(rg.oldTimeText)} → ${esc(rg.newTimeText)}</span>
        <span class="right"><button class="btn small" id="rgToggle">${A.regrowthOpen ? '收起' : '展开'}</button></span></div>
      <div class="cmp-body" ${A.regrowthOpen ? '' : 'style="display:none"'}>
        <div class="cmp-note">这段时间净涨 ${esc(rg.totalGrewText)}${rg.freedText ? `（上次清理放掉约 ${esc(rg.freedText)}，涨回来的主要是下面这些）` : ''}。回涨不等于没清干净——多数是缓存重建、聊天回写这类「活着就会再长」的东西，逐项标了原因和处置。</div>
        ${rg.hibernateRestored ? '<div class="cmp-note" style="color:var(--warn,#d97706)">注意：休眠文件又出现了——多半是快速启动或厂商电源管理把休眠重新打开了，处置见榜里「休眠被重新打开」那项。</div>' : ''}
        ${rg.note ? `<div class="cmp-note">${esc(rg.note)}</div>` : ''}
        ${rows ? `<div class="cmp-rows">${rows}</div>` : '<div class="cmp-empty">这段时间没有净涨的项，难得。</div>'}
      </div>
    </div>`;
    const rgTgl = box.querySelector('#rgToggle');
    if (rgTgl) rgTgl.onclick = () => { A.regrowthOpen = !A.regrowthOpen; loadRegrowth(); };
  }

  // ---------------- 空间对比（v0.2.5） ----------------
  // 每次分析完成宿主会存一份快照；这里拿本次与上一份比，列「谁长大了」。
  // 没有上一份（第一次分析这个盘）时明说下次起可对比；快照没存成功时整块不出现。
  async function loadCompare() {
    const ep = A._epoch;
    const box = $('#anCompare');
    if (!box) return;
    if (!A.state || !A.state.hasResult) { box.style.display = 'none'; box.innerHTML = ''; return; }
    let cmp;
    try { cmp = await B.call('analysis.compare'); }
    catch (e) {
      // 失败隔离（v0.3.7.3）：对比读不出来只坏这一节——节内错误态＋留痕，
      // 不许整节静默消失、更不许拖累整页与导航（旧版 catch 里整节藏掉、
      // 日志无痕，出了问题无从查起）。
      if (!epochAlive(ep) || !box.isConnected) return;
      box.style.display = '';
      box.innerHTML = `<div class="cmp-hint">空间对比这次没读出来：${esc(e.message)}（不影响其它功能，下次分析后会再试）</div>`;
      if (window.B && B.logError) B.logError('analysis.compare', e);
      return;
    }
    // await 期间页面可能已被换掉：box 是游离节点、往它写 innerHTML 不报错
    // 却毫无意义，紧接着的现查文档更会拿到 null——先验代际与连接再动手。
    if (!epochAlive(ep) || !box.isConnected) return;
    if (!cmp || !cmp.hasCurrent) { box.style.display = 'none'; box.innerHTML = ''; return; }
    box.style.display = '';
    if (!cmp.hasPrev) {
      box.innerHTML = `<div class="cmp-hint">空间对比：这次分析的快照已经存下了。从<strong>下次分析</strong>起，这里会列出这段时间「谁长大了」。</div>`;
      return;
    }
    // 有数据布局（v0.3.7.4 重排）：两榜改上下堆叠、各占全宽独立成块。
    // 旧版两列并排，名称/「旧 → 新」/增量三样挤在半宽的表格行里，行距
    // 局促、数值贴边。现每行是三列网格：名称列可缩可省略（悬停看全
    // 路径）、「旧 → 新」整串不截、增量固定列宽右对齐＋等宽数字，
    // 任何宽度下数值完整；两榜之间留足间距。无数据/首次状态不变。
    const rowHtml = (e, addLabel) => {
      const tag = e.kind === 'added' ? `<span class="cmp-tag add">${addLabel}</span>`
        : e.kind === 'removed' ? '<span class="cmp-tag del">已消失</span>' : '';
      const cls = e.kind === 'removed' ? 'gone' : (e.delta > 0 ? 'up' : 'down');
      return `<div class="cmp-row">
        <span class="cmp-nm" title="${esc(e.path)}">${esc(e.name)}</span>
        <span class="cmp-trans">${esc(e.oldText)} → ${esc(e.newText)}</span>
        <span class="cmp-delta-cell"><span class="cmp-delta ${cls}">${esc(e.deltaText)}</span>${tag}</span></div>`;
    };
    const listHtml = (title, list, total, addLabel) => `
      <section class="cmp-list">
        <div class="cmp-list-h">${title}${total ? `<span class="cmp-count">共 ${total} 项有变化</span>` : ''}</div>
        ${list.length
          ? `<div class="cmp-rows">${list.map((e) => rowHtml(e, addLabel)).join('')}</div>`
          : '<div class="cmp-empty">没有变化。</div>'}
        ${total > list.length ? `<div class="cmp-more">按涨幅只列前 ${list.length} 项。</div>` : ''}
      </section>`;
    const noChange = cmp.dirTotal === 0 && cmp.fileTotal === 0;
    box.innerHTML = `
    <div class="an-panel cmp-panel">
      <div class="p-head">与上次对比<span class="cmp-dates">${esc(cmp.oldTimeText)} → ${esc(cmp.newTimeText)}</span>
        <span class="right"><button class="btn small" id="cmpToggle">${A.compareOpen ? '收起' : '展开'}</button></span></div>
      <div class="cmp-body" ${A.compareOpen ? '' : 'style="display:none"'}>
        ${cmp.routeNote ? `<div class="cmp-note">${esc(cmp.routeNote)}</div>` : ''}
        ${noChange
          ? '<div class="cmp-empty" style="padding:4px 0">这段时间，文件夹和大文件都没有大小变化。</div>'
          : `<div class="cmp-lists">${listHtml('文件夹 · 谁长大了', cmp.dirs, cmp.dirTotal, '新增')}${listHtml('大文件 · 谁长大了', cmp.files, cmp.fileTotal, '新上榜')}</div>`}
      </div>
    </div>`;
    // 展开钮在 box 子树里 scoped 查（不再现查全文档）：元素与写入目标同属
    // 一棵子树，杜绝「写的是旧节点、绑的是新文档」这类错位（v0.3.7.1 定案）。
    const cmpTgl = box.querySelector('#cmpToggle');
    if (cmpTgl) cmpTgl.onclick = () => { A.compareOpen = !A.compareOpen; loadCompare(); };
  }

  // ---------------- 残留全景（v0.3.6） ----------------
  // 整盘直读 MFT 时顺带盘点到的已删文件残留：纯只读报告——这里只有数字
  // 和分布，没有、也不提供任何针对残留的动作。非整盘 MFT 路线没有这份
  // 数据（hasData=false），整节不出现。
  async function loadResidue() {
    const ep = A._epoch;
    const box = $('#anResidue');
    if (!box) return;
    if (!A.state || !A.state.hasResult) { box.style.display = 'none'; box.innerHTML = ''; return; }
    let r;
    try { r = await B.call('analysis.residue'); }
    catch (e) {
      // 失败隔离（v0.3.7.3）：同 loadCompare——节内错误态＋留痕，不静默、不拖整页。
      if (!epochAlive(ep) || !box.isConnected) return;
      box.style.display = '';
      box.innerHTML = `<div class="cmp-hint">已删文件残留这次没读出来：${esc(e.message)}（不影响其它功能，下次分析后会再试）</div>`;
      if (window.B && B.logError) B.logError('analysis.residue', e);
      return;
    }
    // ★ v0.3.7.1 真机定案点：旧版在这里不验页面是否已换掉——box 游离后写
    // innerHTML 静默成功、下一行 $('#resToggle') 现查新文档得到 null、挂
    // onclick 当场抛错（日志三连）。代际＋连接双验后，过期续体到此收手。
    if (!epochAlive(ep) || !box.isConnected) return;
    if (!r || !r.hasData) { box.style.display = 'none'; box.innerHTML = ''; return; }
    box.style.display = '';
    const rows = (r.dirs || []).map((d) => `<tr>
        <td class="nm-cell"><span class="nm"><span title="${esc(d.path)}">${esc(d.path)}</span></span></td>
        <td class="cmp-trans">${d.fileCount} 个文件</td>
        <td class="num">${esc(d.sizeText)}</td></tr>`).join('');
    box.innerHTML = `
    <div class="an-panel cmp-panel">
      <div class="p-head">已删文件残留<span class="cmp-dates">只读盘点 · 来自主文件表（MFT）记录</span>
        <span class="right"><button class="btn small" id="resToggle">${A.residueOpen ? '收起' : '展开'}</button></span></div>
      <div class="cmp-body" ${A.residueOpen ? '' : 'style="display:none"'}>
        <div class="cmp-note" style="color:var(--muted)">文件被删掉后，它在主文件表里的记录不会立刻消失——名字、所在文件夹、大小都还留着，直到这条记录被新文件复用。下面是这次分析顺带盘点到的残留：共 ${r.totalEntries} 条（文件 ${r.fileCount} 个、文件夹 ${r.dirCount} 个），其中留有大小的合计 ${esc(r.knownSizeText)}${r.unknownSizeCount ? `；另有 ${r.unknownSizeCount} 个文件大小未知，没算进这个合计` : ''}。这些记录占的空间会由系统自己逐渐复用，不用处理，这里只是让你心里有数。</div>
        ${rows ? `<div class="cmp-scroll"><table class="grid cmp-grid"><tbody>${rows}</tbody></table></div>` : '<div class="cmp-empty">没有可按文件夹分布的残留。</div>'}
      </div>
    </div>`;
    const resTgl = box.querySelector('#resToggle');
    if (resTgl) resTgl.onclick = () => { A.residueOpen = !A.residueOpen; loadResidue(); };
  }

  // ---------------- 树表 ----------------
  function applyState(st) {
    // 代际哨兵（v0.3.7.3）：applyState 的调用方大半是桥接续体（点面包屑、
    // 双击下钻、分析完成……）。页面已切走时整段收手——本函数第一行碰的
    // $('#anRoute') 在新文档里就是 null，旧版在这里抛 TypeError 的同族
    // 故障日志里有案底。本页 DOM 是同一批 innerHTML 建的，哨兵过后其余
    // 元素必然齐备，不必逐个判空。
    if (!epochAlive(A._epoch)) return;
    A.state = st;
    if (!st.hasResult) return;
    $('#anRoute').textContent = st.routeNote;
    const crumbs = $('#anCrumbs');
    crumbs.innerHTML = st.crumbs.map((c, i) =>
      `${i ? '<span class="sep">›</span>' : ''}<button data-p="${esc(c.path)}">${esc(c.name)}</button>`).join('');
    $$('button', crumbs).forEach((b) => b.onclick = async () => { applyState(await B.call('analysis.setCurrent', { path: b.dataset.p })); afterNav(); });
    $('#anUp').disabled = !st.canUp;
    // 根级同样直展（v0.2.8）：子目录行随状态现成，当前目录的直属文件另走
    // localFiles 异步补进来再混排一次（盘根就有 pagefile.sys 这类直属文件）。
    A.rootEntry = { dirRows: st.children || [], fileRows: [], fileTotal: 0 };
    A.rootShowAll = false;
    paintRoot();
    markSort();
    refreshTreemap();
    if (st.currentPath) {
      B.call('analysis.localFiles', { path: st.currentPath, limit: FILE_LIMIT }).then((lr) => {
        if (A.state === st && A.rootEntry) { A.rootEntry.fileRows = lr.rows || []; A.rootEntry.fileTotal = lr.total || 0; paintRoot(); }
      }).catch(() => { /* 取不到直属文件就只显示目录行，不拖累整页 */ });
    }
  }
  function afterNav() { setSel(null); refreshTreemap(); }
  function markSort() {
    if (!A.state) return;
    $$('#anTree th[data-k]').forEach((th) => {
      const base = { name: '文件夹', percent: '父级%', size: '大小', alloc: '分配', count: '项目（文件/夹）', time: '修改时间' }[th.dataset.k];
      th.textContent = base + (A.state.sortKey === th.dataset.k ? (A.state.sortDesc ? ' ↓' : ' ↑') : '');
      if (th.dataset.k !== 'name' && th.dataset.k !== 'time') th.classList.add('num');
    });
  }
  function rowOf(dto, depth) {
    return { dto, depth, expanded: false, kind: 'dir', showAll: false };
  }
  // 一层子项的混排构建（v0.2.8 直展）：子目录行与直属文件行同列，按当前排序键
  // （A.state 的 sortKey/sortDesc，与点表头排序同一状态）混排。文件行 Pct 由宿主
  // 按父目录总量算好、与目录行同一分母，混排后百分比之和仍是 100，账面对平。
  // 排序键取值：目录用 DirDto 字段、文件用 FileDto 字段（count 键文件记 1＝它自己）。
  function itemKey(w, key) {
    const dto = w.dto;
    switch (key) {
      case 'name': return dto.name;
      case 'percent': return dto.pct;
      case 'size': return w.isDir ? dto.totalSize : dto.size;
      case 'alloc': return w.isDir ? dto.totalAllocated : dto.allocated;
      case 'count': return w.isDir ? dto.fileCount + dto.dirCount : 1;
      case 'time': return dto.timeVal;
      default: return w.isDir ? dto.totalSize : dto.size;
    }
  }
  function cmpItems(a, b) {
    const key = A.state ? A.state.sortKey : 'size';
    const desc = A.state ? A.state.sortDesc : true;
    const ka = itemKey(a, key), kb = itemKey(b, key);
    let c = typeof ka === 'string'
      ? ka.localeCompare(kb, undefined, { sensitivity: 'base' })
      : (ka < kb ? -1 : ka > kb ? 1 : 0);
    return desc ? -c : c;
  }
  function buildLevelRows(dirRows, fileRows, depth, showAll, parentPath, fileTotal) {
    const items = [];
    (dirRows || []).forEach((dto) => items.push({ isDir: true, dto }));
    (fileRows || []).forEach((dto) => items.push({ isDir: false, dto }));
    items.sort(cmpItems);
    let hidden = 0;
    let list = items;
    // 总数以宿主报的 total 为准（F34）：fileRows 可能只是宿主按大小截的前 FILE_LIMIT 个
    const totalFiles = (typeof fileTotal === 'number' && fileTotal > 0) ? fileTotal : (fileRows || []).length;
    if (!showAll && totalFiles > FILE_LIMIT) {
      // 防护：目录行全留，文件行只留混排序里的前 FILE_LIMIT 个，其余收进尾行
      let kept = 0;
      list = items.filter((w) => w.isDir || ++kept <= FILE_LIMIT);
      hidden = totalFiles - FILE_LIMIT;
    }
    const rows = list.map((w) => w.isDir
      ? rowOf(w.dto, depth)
      : { dto: w.dto, depth, expanded: false, kind: 'file' });
    if (hidden > 0) rows.push({ dto: { path: parentPath + '#more', hidden }, depth, expanded: false, kind: 'more' });
    return rows;
  }
  function paintRoot() {
    const e = A.rootEntry || { dirRows: [], fileRows: [] };
    const parentPath = A.state && A.state.currentPath ? A.state.currentPath : '';
    A.rows = buildLevelRows(e.dirRows, e.fileRows, 0, A.rootShowAll, parentPath, e.fileTotal);
    paintTree();
  }
  // 父级% 比例条（v0.2.6，对标 WizTree）：数字左边一根按占比填充的细条，
  // 一眼看出谁大谁小，不再逐行读数。树表与扩展名榜同一口径。
  function pctCell(pct) {
    const p = Math.max(0, Math.min(100, pct || 0));
    return `<td class="num pct-cell"><span class="pct-bar"><i style="width:${p.toFixed(1)}%"></i></span>${p.toFixed(1)}%</td>`;
  }
  function paintTree() {
    const tb = $('#anTree tbody');
    if (!tb) return;
    if (!A.rows.length) {
      tb.innerHTML = `<tr><td colspan="7" style="text-align:center;color:var(--muted);padding:22px">${A.state && A.state.hasResult ? '这个目录下面没有子目录，也没有文件。' : '还没有分析结果。'}</td></tr>`;
      return;
    }
    tb.innerHTML = A.rows.map((r, i) => {
      const d = r.dto;
      if (r.kind === 'file') {
        // 直属文件行（v0.2.8 直展）：与子目录行同列混排，真图标槽＋类型名，
        // 百分比与同级目录同一分母，子目录% ＋ 各文件% 恰好 100
        const f = r.dto;
        return `<tr data-path="${esc(f.path)}" data-i="${i}" class="${sel() && sel().path === f.path ? 'sel' : ''}">
          <td class="nm-cell"><span class="nm" style="padding-left:${r.depth * 17}px">
            <span style="width:13px"></span>
            <span class="f-ic" data-fext="${esc(f.ext)}" data-fpath="${esc(f.path)}">${icon(f.icon)}</span><span title="${esc(f.name)}">${esc(f.name)}</span><span class="f-type">${esc(f.typeName)}</span></span></td>
          ${pctCell(f.pct)}<td class="num">${esc(f.sizeText)}</td><td class="num col-opt">${esc(f.allocText)}</td>
          <td class="num">—</td><td>${esc(f.timeText)}</td><td class="col-opt"></td></tr>`;
      }
      if (r.kind === 'more') {
        // 文件截断尾行（v0.2.8 防护）：直属文件太多时收起的余量，点它全量展开
        const more = r.dto;
        return `<tr data-path="${esc(more.path)}" data-i="${i}" class="more-row">
          <td colspan="7"><span class="nm" style="padding-left:${r.depth * 17 + 13}px">还有 ${more.hidden} 个文件，点这里全部显示</span></td></tr>`;
      }
      return `<tr data-path="${esc(d.path)}" data-i="${i}" class="${sel() && sel().path === d.path ? 'sel' : ''}">
        <td class="nm-cell"><span class="nm" style="padding-left:${r.depth * 17}px">
          ${d.hasChildren ? `<svg class="tw${r.expanded ? ' open' : ''}" data-tw="${i}"><use href="#i-chev"/></svg>` : '<span style="width:13px"></span>'}
          <span class="d-ic" data-dpath="${esc(d.path)}">${icon(d.icon)}${d.repExePath ? `<span class="badge-ic" data-fexe="${esc(d.repExePath)}"></span>` : ''}</span><span class="lname" title="${esc(d.name)}">${esc(d.name)}</span></span></td>
        ${pctCell(d.pct)}<td class="num">${esc(d.sizeText)}</td><td class="num col-opt">${esc(d.allocText)}</td>
        <td class="num">${esc(d.countText)}</td><td>${esc(d.timeText)}</td><td class="col-opt">${esc(d.attrs)}</td></tr>`;
    }).join('');
    $$('tr[data-path]', tb).forEach((tr) => {
      const i = +tr.dataset.i;
      const r = A.rows[i];
      tr.addEventListener('click', (e) => {
        if (e.target.closest('[data-tw]')) { toggleExpand(i); return; }
        if (r.kind === 'more') { showAllFiles(i); return; }
        setSel(r.dto.path, r.kind === 'dir');
      });
      tr.addEventListener('dblclick', async () => {
        if (r.kind === 'dir') {
          applyState(await B.call('analysis.setCurrent', { path: r.dto.path }));
          afterNav();
        } else if (r.kind === 'file') {
          doOpen(r.dto.path, false);
        }
      });
      tr.addEventListener('contextmenu', (e) => {
        e.preventDefault();
        if (r.kind === 'more') return;   // 截断尾行没有节点操作
        // 文件行右键与普通文件一致；目录行对目录操作
        setSel(r.dto.path, r.kind === 'dir');
        nodeMenu(e.clientX, e.clientY, r.dto.path, r.kind === 'dir');
      });
    });
    hydrateFileIcons(tb);
    hydrateFolderIcons(tb);
    hydrateDirIcons(tb);
  }
  async function toggleExpand(i) {
    const row = A.rows[i];
    if (row.expanded) {
      // 收起：移除其全部后代行
      let j = i + 1;
      while (j < A.rows.length && A.rows[j].depth > row.depth) j++;
      A.rows.splice(i + 1, j - i - 1);
      row.expanded = false;
    } else {
      let entry = A.childCache.get(row.dto.path);
      if (!entry) {
        try {
          // 直展（v0.2.8）：子目录与直属文件两路并取，渲染层混排成一层行。
          // 直属文件取不到（权限等）时静默只展目录行，不让整次展开失败。
          const [cr, lr] = await Promise.all([
            B.call('analysis.children', { path: row.dto.path }),
            B.call('analysis.localFiles', { path: row.dto.path, limit: FILE_LIMIT }).catch(() => ({ rows: [], total: 0 }))
          ]);
          entry = { dirRows: cr.rows || [], fileRows: lr.rows || [], fileTotal: lr.total || 0 };
          A.childCache.set(row.dto.path, entry);
        }
        catch (e) { toast(e.message); return; }
      }
      const kids = buildLevelRows(entry.dirRows, entry.fileRows, row.depth + 1, !!row.showAll, row.dto.path, entry.fileTotal);
      A.rows.splice(i + 1, 0, ...kids);
      row.expanded = true;
    }
    paintTree();
  }
  // 点「还有 M 个文件」尾行：把那一层的文件截断放开、整层重排重绘（v0.2.8）。
  // F34 起缓存里可能只是宿主截断版，先拉全量再重建；该层里已展开的子目录
  // 会随整层重建收起——这是「显示全部」的明确动作，可接受。
  async function showAllFiles(idx) {
    const row = A.rows[idx];
    if (row.depth === 0) {
      // 根级尾行：父层就是当前目录；缓存里若只是宿主截断版，先拉全量再重建整表（F34）
      if (A.rootEntry && A.rootEntry.fileRows.length < (A.rootEntry.fileTotal || 0) && A.state && A.state.currentPath) {
        try {
          const lr = await B.call('analysis.localFiles', { path: A.state.currentPath, limit: 0 });
          A.rootEntry.fileRows = lr.rows || []; A.rootEntry.fileTotal = lr.total || A.rootEntry.fileRows.length;
        } catch (_) { /* 拉不到全量就用现有截断版展开 */ }
      }
      A.rootShowAll = true;
      paintRoot();
      return;
    }
    let p = idx - 1;
    while (p >= 0 && A.rows[p].depth >= row.depth) p--;
    if (p < 0) return;
    const parent = A.rows[p];
    const entry = A.childCache.get(parent.dto.path);
    if (!entry) return;
    if (entry.fileRows.length < (entry.fileTotal || 0)) {
      try {
        const lr = await B.call('analysis.localFiles', { path: parent.dto.path, limit: 0 });
        entry.fileRows = lr.rows || []; entry.fileTotal = lr.total || entry.fileRows.length;
      } catch (_) { /* 拉不到全量就用现有截断版展开 */ }
    }
    parent.showAll = true;
    const kids = buildLevelRows(entry.dirRows, entry.fileRows, row.depth, true, parent.dto.path, entry.fileTotal);
    let end = p + 1;
    while (end < A.rows.length && A.rows[end].depth > parent.depth) end++;
    A.rows.splice(p + 1, end - p - 1, ...kids);
    parent.expanded = true;
    paintTree();
  }

  // ---------------- 文件榜 / 扩展名 ----------------
  async function loadFilesAndExts() { await Promise.all([loadFiles(), loadExts()]); }
  async function loadFiles() {
    if (!A.state || !A.state.hasResult) return;
    let r;
    // ext 契约（v0.2.0.4）：null ＝ 不过滤；字符串（含空串）＝ 按此扩展名过滤，
    // 空串专指无扩展名——与宿主 AnalysisFiles 的读法严格对应，不再用 '' 冒充 null。
    try { r = await B.call('analysis.files', { bigOnly: A.bigOnly, ext: A.extFilter }); }
    catch (e) { if (window.B && B.logError) B.logError('analysis.files', e); toast('读取文件榜失败：' + e.message); return; }
    if (!epochAlive(A._epoch)) return;   // 已切走：下面是现查文档的写入，过期不许碰
    A.files = r.rows;
    $('#anFilesNote').textContent = r.note;
    const tb = $('#anFiles tbody');
    tb.innerHTML = A.files.map((f) => {
      const dir = f.path.slice(0, f.path.length - f.name.length);
      return `<tr data-path="${esc(f.path)}" class="${sel() && sel().path === f.path ? 'sel' : ''}">
        <td class="nm-cell"><span class="nm"><span class="f-ic" data-fext="${esc(f.ext)}" data-fpath="${esc(f.path)}">${icon(f.icon)}</span><span title="${esc(f.name)}">${esc(f.name)}</span><span class="f-type">${esc(f.typeName)}</span></span></td>
        <td class="num">${esc(f.sizeText)}</td><td class="num col-opt">${esc(f.allocText)}</td><td>${esc(f.timeText)}</td>
        <td title="${esc(dir)}">${esc(dir)}</td></tr>`;
    }).join('') || '<tr><td colspan="5" style="text-align:center;color:var(--muted);padding:18px">没有符合条件的文件。</td></tr>';
    $$('tr[data-path]', tb).forEach((tr) => {
      tr.addEventListener('click', () => setSel(tr.dataset.path, false));
      tr.addEventListener('dblclick', () => B.call('node.locateInExplorer', { path: tr.dataset.path }));
      tr.addEventListener('contextmenu', (e) => { e.preventDefault(); setSel(tr.dataset.path, false); nodeMenu(e.clientX, e.clientY, tr.dataset.path, false); });
    });
    hydrateFileIcons(tb);
  }
  async function loadExts() {
    if (!A.state || !A.state.hasResult) return;
    let r;
    try { r = await B.call('analysis.extStats'); }
    catch (e) { if (window.B && B.logError) B.logError('analysis.extStats', e); toast('读取扩展名统计失败：' + e.message); return; }
    if (!epochAlive(A._epoch)) return;   // 同 loadFiles：过期续体收手
    A.exts = r.rows;
    const tb = $('#anExts tbody');
    // 行身份用 extKey（原始扩展名，无扩展名为空串）而非显示名 ext（无扩展名显示「(无)」）：
    // 旧写法拿显示名当过滤值，「(无)」行永远筛不出东西（v0.2.0.4 修正）。
    tb.innerHTML = A.exts.map((x) => `<tr data-extkey="${esc(x.extKey)}" class="${A.extFilter === x.extKey ? 'sel' : ''}">
      <td><span class="ext-dot" style="background:${esc(x.color)}"></span>${esc(x.ext)}<span style="color:var(--faint)"> ${esc(x.typeName)}</span></td>
      <td class="num">${esc(x.sizeText)}</td><td class="num pct-cell"><span class="pct-bar"><i style="width:${Math.min(100, Math.max(0, x.percent)).toFixed(1)}%"></i></span>${esc(x.percentText)}%</td><td class="num col-cnt">${x.count}</td></tr>`).join('')
      || '<tr><td colspan="4" style="text-align:center;color:var(--muted);padding:18px">暂无数据。</td></tr>';
    $$('tr[data-extkey]', tb).forEach((tr) => {
      tr.addEventListener('click', () => {
        const ext = tr.dataset.extkey;
        A.extFilter = (A.extFilter === ext) ? null : ext;
        loadExts(); loadFiles();
      });
      // 扩展名行右键（v0.2.3）：不认识的扩展名直接搜「.log 是什么文件」；
      // 无扩展名那一行没有可搜的名字，不挂菜单。
      tr.addEventListener('contextmenu', (e) => {
        const ext = tr.dataset.extkey;
        if (!ext) return;
        e.preventDefault();
        showMenu(e.clientX, e.clientY, searchItems(ext));
      });
    });
  }

  // ---------------- 树图 ----------------
  function bindTreemap() {
    const cv = $('#treemapCanvas');
    cv.addEventListener('click', async (e) => {
      const it = hitTreemap(e);
      if (!it) return;
      if (it.isAggregate) return;
      if (it.isDir) { applyState(await B.call('analysis.setCurrent', { path: it.key })); afterNav(); }
      else setSel(it.key, false);
    });
    cv.addEventListener('contextmenu', async (e) => {
      e.preventDefault();
      const it = hitTreemap(e);
      if (!it || it.isAggregate) { applyState(await B.call('analysis.up')); afterNav(); return; }
      setSel(it.key, it.isDir);
      nodeMenu(e.clientX, e.clientY, it.key, it.isDir);
    });
  }
  function hitTreemap(e) {
    const cv = $('#treemapCanvas');
    const rect = cv.getBoundingClientRect();
    const sx = cv.width / rect.width, sy = cv.height / rect.height;
    const x = (e.clientX - rect.left) * sx, y = (e.clientY - rect.top) * sy;
    return A.treemapItems.find((it) => x >= it.x && x < it.x + it.w && y >= it.y && y < it.y + it.h) || null;
  }
  async function refreshTreemap() {
    const cv = $('#treemapCanvas');
    if (!cv || !A.state || !A.state.hasResult) { A.treemapItems = []; drawTreemap(); return; }
    const dpr = window.devicePixelRatio || 1;
    const wCss = cv.clientWidth || 600;
    const hCss = cv.clientHeight || 300;   // 填充模式下画布随面板拉伸（v0.2.2），不再写死 300
    cv.width = Math.round(wCss * dpr); cv.height = Math.round(hCss * dpr);
    try {
      const r = await B.call('analysis.treemap', { w: cv.width, h: cv.height, selectedPath: sel() ? sel().path : '' });
      A.treemapItems = r.items;
    } catch (_) { A.treemapItems = []; }
    if (!epochAlive(A._epoch) || !cv.isConnected) return;   // 画布已随旧页卸下：不再画
    drawTreemap();
  }
  function drawTreemapSelection() { drawTreemap(); }
  function drawTreemap() {
    const cv = $('#treemapCanvas');
    if (!cv) return;
    const ctx = cv.getContext('2d');
    // 画布底色/空态文字（v0.2.4）：读 CSS 变量（--surface2/--muted），任何配色
    // 家族下都与界面底色一致；变量读不到时回落藏青值。块面色仍走宿主分类调色
    // 板（类别色不随主题变），块上白字在深浅两模下都成立。
    const cs = getComputedStyle(document.documentElement);
    ctx.clearRect(0, 0, cv.width, cv.height);
    ctx.fillStyle = cs.getPropertyValue('--surface2').trim() || '#0D1B31';
    ctx.fillRect(0, 0, cv.width, cv.height);
    if (!A.treemapItems.length) {
      ctx.fillStyle = cs.getPropertyValue('--muted').trim() || '#8CA3C3';
      ctx.font = `${13 * (window.devicePixelRatio || 1)}px "PingFang SC","HarmonyOS Sans SC","Microsoft YaHei UI",sans-serif`;
      ctx.textAlign = 'center';
      ctx.fillText('分析完成后，这里会画出当前目录的占用图', cv.width / 2, cv.height / 2);
      return;
    }
    const dpr = window.devicePixelRatio || 1;
    for (const it of A.treemapItems) {
      ctx.fillStyle = it.color;
      ctx.globalAlpha = it.isAggregate ? 0.55 : 0.88;
      ctx.fillRect(it.x + 1, it.y + 1, Math.max(0, it.w - 2), Math.max(0, it.h - 2));
      ctx.globalAlpha = 1;
      if (sel() && sel().path === it.key) {
        ctx.strokeStyle = '#FFFFFF'; ctx.lineWidth = 2 * dpr;
        ctx.strokeRect(it.x + 1, it.y + 1, Math.max(0, it.w - 2), Math.max(0, it.h - 2));
      }
      // 标签只在放得下时显示（与 WPF 版一致的口径）
      if (it.w > 56 * dpr && it.h > 27 * dpr) {
        ctx.fillStyle = 'rgba(255,255,255,.96)';
        ctx.textAlign = 'left';
        ctx.font = `600 ${11.5 * dpr}px "PingFang SC","HarmonyOS Sans SC","Microsoft YaHei UI",sans-serif`;
        const label = truncateTo(ctx, it.label, it.w - 10 * dpr);
        ctx.fillText(label, it.x + 6 * dpr, it.y + 16 * dpr);
        if (it.h > 42 * dpr) {
          ctx.font = `${11 * dpr}px "PingFang SC","HarmonyOS Sans SC","Microsoft YaHei UI",sans-serif`;
          ctx.fillStyle = 'rgba(255,255,255,.82)';
          ctx.fillText(`${it.sizeText} · ${it.pct.toFixed(1)}%`, it.x + 6 * dpr, it.y + 31 * dpr);
        }
      }
    }
  }
  function truncateTo(ctx, text, maxW) {
    if (ctx.measureText(text).width <= maxW) return text;
    let s = text;
    while (s.length > 1 && ctx.measureText(s + '…').width > maxW) s = s.slice(0, -1);
    return s + '…';
  }

  // ---------------- 节点菜单与操作 ----------------
  function baseName(p) { const i = Math.max(p.lastIndexOf('\\'), p.lastIndexOf('/')); return i >= 0 ? p.slice(i + 1) : p; }
  // 联网搜索（v0.2.3，用户提议）：不认识的文件/文件夹，右键直接搜它是什么。
  // 只把名字发给宿主（宿主再剥一遍目录），完整路径与用户名绝不出去。
  async function webSearch(engine, path) {
    try { await B.call('web.search', { engine, name: baseName(path) }); toast('已在浏览器打开搜索。'); }
    catch (e) { toast(e.message); }
  }
  function searchItems(path) {
    return [
      { label: '百度搜索（联网）', icon: 'search', action: () => webSearch('baidu', path) },
      { label: '必应搜索（联网）', icon: 'search', action: () => webSearch('bing', path) },
      { label: '谷歌搜索（联网）', icon: 'search', action: () => webSearch('google', path) }
    ];
  }
  function nodeMenu(x, y, path, isDir) {
    const items = [
      { label: isDir ? '打开（下钻）' : '打开', icon: 'open', action: () => doOpen(path, isDir) },
      { label: '在资源管理器中打开', icon: 'folder', action: () => B.call('node.openInExplorer', { path, isDir }) },
      { label: '定位到资源管理器', icon: 'detail', action: () => B.call('node.locateInExplorer', { path }) },
      { sep: true },
      { label: '复制完整路径', icon: 'copy', action: async () => { await B.call('clipboard.setText', { text: path }); toast('路径已复制。'); } },
      { label: '复制文件名', icon: 'copy', action: async () => { await B.call('clipboard.setText', { text: baseName(path) }); toast('文件名已复制。'); } },
      { sep: true },
      ...searchItems(path),
      { label: '问 AI：这是什么、能不能删', icon: 'chat', action: () => askAiNode(path, isDir) },
      { label: '导出给 AI 分析', icon: 'export', action: () => exportItemReport(path, isDir) },
      // 缩略图/图标缓存文件专属（v0.3.6）：这类 .db 里塞着一堆小图，可预览内容
      ...(!isDir && /^(thumbcache|iconcache)(_.+)?\.db$/i.test(baseName(path))
        ? [{ label: '预览里面的图片', icon: 'image', action: () => previewCacheImages(path) }]
        : []),
      { sep: true },
      { label: '改名', icon: 'edit', action: () => doRename(path, isDir) },
      { label: '送去清理', icon: 'send', action: () => doSendToClean(path, isDir) },
      { label: '删除（移入隔离区）', icon: 'trash', danger: true, action: () => doDelete(path, isDir) },
      { sep: true },
      { label: '属性', icon: 'info', action: () => doProperties(path, isDir) }
    ];
    showMenu(x, y, items);
  }
  // 问 AI（v0.3.0 落点 B）：把这一行的元数据（路径/大小/类型/时间）发给 AI，
  // 回答在弹窗里就地展示；规则结论条由宿主按引擎规则算好、排在 AI 原文之前，
  // 冲突时红字标注以规则为准（aiAnswerHtml 与首页明细共用同一渲染口径）。
  async function askAiNode(path, isDir) {
    const root = $('#modalRoot');
    root.innerHTML = `<div class="modal-mask"><div class="modal wide">
      <div class="modal-h">${icon('chat')}问 AI：${esc(baseName(path))}</div>
      <div class="modal-b plain"><div id="aiAskBody"><div class="ai-note">正在问 AI…</div></div></div>
      <div class="modal-f"><button class="btn primary" data-act="close">关闭</button></div>
    </div></div>`;
    const close = () => { root.innerHTML = ''; };
    $('[data-act="close"]', root).onclick = close;
    $('.modal-mask', root).addEventListener('mousedown', (e) => { if (e.target.classList.contains('modal-mask')) close(); });
    const box = $('#aiAskBody', root);
    try {
      const ai = await B.call('ai.ask', { kind: 'path', path, isDir });
      if (box) box.innerHTML = aiAnswerHtml(ai);
    } catch (e) {
      if (box) box.innerHTML = `<div class="ai-err">${esc(e.message)}</div>`;
    }
  }
  // 缓存内容预览（v0.3.6）：宿主核验文件身份后抠出内嵌图片，这里只展示。
  async function previewCacheImages(path) {
    const root = $('#modalRoot');
    root.innerHTML = `<div class="modal-mask"><div class="modal wide">
      <div class="modal-h">${icon('image')}缓存内容预览：${esc(baseName(path))}</div>
      <div class="modal-b plain"><div id="cpvBody"><div class="ai-note">正在读取这个缓存文件…</div></div></div>
      <div class="modal-f"><button class="btn primary" data-act="close">关闭</button></div>
    </div></div>`;
    const close = () => { root.innerHTML = ''; };
    $('[data-act="close"]', root).onclick = close;
    $('.modal-mask', root).addEventListener('mousedown', (e) => { if (e.target.classList.contains('modal-mask')) close(); });
    const box = $('#cpvBody', root);
    try {
      const r = await B.call('analysis.cachePreview', { path });
      if (!box) return;
      const imgs = (r.images || []).map((src) => `<img src="${src}" alt="" style="width:96px;height:96px;object-fit:contain;background:rgba(127,127,127,.12);border:1px solid var(--border);border-radius:8px">`).join('');
      box.innerHTML = `<div class="ai-note">${esc(r.note)}</div>` + (imgs ? `<div style="display:flex;flex-wrap:wrap;gap:8px;margin-top:10px">${imgs}</div>` : '');
    } catch (e) {
      if (box) box.innerHTML = `<div class="ai-err">${esc(e.message)}</div>`;
    }
  }
  async function doOpen(path, isDir) {
    try {
      const r = await B.call('node.open', { path, isDir });
      if (r.navigated && r.state) { applyState(r.state); afterNav(); }
    } catch (e) { toast(e.message); }
  }
  async function doRename(path, isDir) {
    const name = baseName(path);
    const nv = await promptDlg('改名', `给「${name}」起个新名字：`, name);
    if (nv == null || nv === name) return;
    // 防误删/误改（v0.2.3 第 5 项）：改名前再确认一次，完整路径与后果写清。
    const okRename = await showModal({
      title: '确认改名', iconName: 'warn', okText: '确认改名',
      body: `原路径：${path}\n新名字：${nv}\n\n改名之后，指向旧路径的快捷方式、程序配置可能会失效。确认改名吗？`
    });
    if (!okRename) return;
    try {
      const r = await B.call('node.rename', { path, isDir, newName: nv });
      toast('已改名。');
      A.childCache.clear();
      if (r.state) applyState(r.state);
      await loadFilesAndExts(); refreshTreemap();
    } catch (e) { await alertDlg('改名', e.message); if (A.state) { applyState(await B.call('analysis.getCurrent')); await loadFilesAndExts(); } }
  }
  async function doDelete(path, isDir) {
    let prev;
    try { prev = await B.call('node.deletePreview', { path, isDir }); }
    catch (e) { await alertDlg('删除', e.message); return; }
    if (prev.removedFromModel) {
      toast(prev.message);
      A.childCache.clear();
      if (prev.state) applyState(prev.state);
      await loadFilesAndExts();
      return;
    }
    // 防误删确认（v0.2.3 第 5 项）：完整路径＋文件数与大小＋后果（移入隔离区、
    // 保留期内可恢复）三件套写全，再附预览里的跳过说明（如有）。
    const ni = (prev.message || '').indexOf('注：');
    const extra = ni >= 0 ? '\n\n' + prev.message.slice(ni) : '';
    const body = `路径：${prev.path || path}\n共 ${prev.count} 个文件 · ${prev.totalText}\n\n删除＝把这些文件移入隔离区，保留 ${prev.retentionDays} 天，期间可以在「隔离区」页随时还原。${extra}`;
    const ok = await showModal({ title: '删除（移入隔离区）', iconName: 'warn', body, okText: '移入隔离区', cancelText: '取消' });
    if (!ok) return;
    try {
      const r = await B.call('node.deleteCommit', { token: prev.token });
      toast(`已移入隔离区：${r.moved} 个文件${r.failed ? `，${r.failed} 个失败` : ''}。`);
      A.childCache.clear();
      if (r.state) applyState(r.state);
      await loadFilesAndExts(); refreshTreemap();
    } catch (e) { await alertDlg('删除', e.message); }
  }
  async function doSendToClean(path, isDir) {
    // 防误删（v0.2.3 第 5 项）：送去清理也要确认，路径与后续流程写清。
    const ok = await showModal({
      title: '送去清理', iconName: 'warn', okText: '送去清理',
      body: `将把这一项送到首页的清理列表：\n${path}\n\n送去之后，还需要在首页勾选并走一遍清理确认，届时文件会移入隔离区（保留期内可还原）。确认送去吗？`
    });
    if (!ok) return;
    try {
      await B.call('node.sendToClean', { path, isDir });
      toast('已送到首页清理列表，回到首页勾选确认后即可清理。');
    } catch (e) { await alertDlg('送去清理', e.message); }
  }
  async function doProperties(path, isDir) {
    try {
      const r = await B.call('node.properties', { path, isDir });
      if (!r.shown) await showModal({ title: '属性', body: r.infoText, okText: '关闭', cancelText: '关闭' });
    } catch (e) { toast(e.message); }
  }

  // 主题切换时 app.js 调这里：画布在场才重绘（布局数据 treemapItems 现成，只重画底色）
  function onThemeChanged() { if ($('#treemapCanvas')) drawTreemap(); }

  return { render, onThemeChanged };
})();
