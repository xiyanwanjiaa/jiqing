// WebView2 消息桥（前端侧）：call(method, params) → Promise；on(event, fn) 订阅宿主推送。
// 协议：发 {id, method, params}，收 {id, ok, result|error} 或 {event, data}。白名单在宿主侧。
// 注意：这里 postMessage 发的是「字符串」——宿主必须用 TryGetWebMessageAsString 取原文
// （v0.2.0 宿主误用 WebMessageAsJson 拿到双层编码、每条请求都解不出、前端整体哑火，
// v0.2.0.3 已在宿主侧修复＋解包兜底，见 MainForm.ReadWebMessage / Bridge.HandleAsync）。
(function () {
  const _bl = (zh, en) => (window.LANG === 'en' ? en : zh);
  let seq = 1;
  const pending = new Map();
  const listeners = new Map();
  const wv = window.chrome && window.chrome.webview;
  if (wv) {
    wv.addEventListener('message', (e) => {
      const msg = e.data;
      if (!msg) return;
      if (msg.event) {
        (listeners.get(msg.event) || []).forEach((f) => { try { f(msg.data); } catch (_) {} });
        return;
      }
      const p = pending.get(msg.id);
      if (!p) return;
      pending.delete(msg.id);
      if (msg.ok) p.resolve(msg.result);
      else p.reject(new Error(humanizeError(msg.error)));
    });
  }

  // 错误文案人话守卫（v0.3.7.6）：与宿主 HumanError 同口径的前端镜像。
  // 宿主已在回复源头守卫，这里是第二道网：万一哪条路径漏过来的错误还带
  // 框架原文特征（英文异常句式/参数名/类型名/十六进制码），换成人话再抛
  // 给调用方，原文经 app.logError 落宿主日志，不许直达 toast/错误态。
  const RAW_FEATURES = [/Parameter '/, /must be/i, /\bException\b/, /System\./, /Microsoft\./, /HRESULT/, /0x[0-9A-Fa-f]{4,}/, /Object reference/, /driveName/, /stack trace/i, /could not/i, /failed to/i, /cannot be/i];
  function humanizeError(err) {
    const s = String(err == null ? '' : err);
    if (!s) return _bl('操作失败', 'Operation failed');
    const hasCjk = /[\u4e00-\u9fff]/.test(s);
    const latin = (s.match(/[A-Za-z]/g) || []).length;
    const raw = RAW_FEATURES.some((re) => re.test(s)) || (!hasCjk && latin >= 12);
    if (!raw) return s;
    reportError('bridge-raw-error', s, '');
    return _bl('操作失败，请重试（详情已记入日志）。', 'Operation failed — please retry (details are in the log).');
  }

  // 全局错误上报（v0.2.0.3 防线）：未捕获异常与未处理的 Promise 异常统一经桥接
  // app.logError 写进宿主启动日志（[前端异常] 行），下次前端故障从日志直接定位，
  // 不再出现「整页空白、日志干净、只能靠猜」。上报走 id=0 的即发即忘消息：
  // 宿主的回复在 pending 里没有 0 号、会被静默丢弃，不占请求序号。
  function reportError(kind, message, stack, source) {
    try {
      if (!wv) return;
      wv.postMessage(JSON.stringify({
        id: 0, method: 'app.logError',
        params: {
          kind: String(kind || 'error'),
          message: String(message == null ? '' : message),
          stack: String(stack || ''),
          source: String(source || '')
        }
      }));
    } catch (_) { /* 上报本身绝不能再抛错 */ }
  }
  window.addEventListener('error', (e) => {
    reportError('error', e.message, e.error && e.error.stack,
      (e.filename || '') + (e.lineno ? ':' + e.lineno : ''));
  });
  window.addEventListener('unhandledrejection', (e) => {
    const r = e.reason;
    reportError('unhandledrejection', (r && r.message) || r, r && r.stack);
  });

  // 调用超时（F32，v0.3.8.1）：旧口径 pending 的 Promise 没有超时，宿主任何
  // 一条调用挂死（对话框未关、IO 阻塞），对应 UI 就永久转圈、无错误态。
  // 现在普通调用 30 秒超时即 reject 并上报，UI 能落到错误态；长任务类方法
  // （整轮扫描/分析/清理，走进度事件、时长不可预估）不在此列，不设超时。
  // 超时后宿主迟到的回复会因 pending 已清被静默丢弃，不会串话。
  // quarantine.migrate（v0.3.8.6）：跨盘搬迁要复制＋逐个校验，时长同样不可
  // 预估，走 quarantine.migrateProgress 推送报进度，同列不设超时。
  // chat.scan / scan.rule / residue.scan（v0.3.19.1 真机定案）：同为扫描类
  // 长任务、都走进度推送。专清扫 259GB/80 万文件的 QQ 数据根是分钟级，
  // 旧版 chat.scan 不在此列，30 秒就被判「宿主没有回应」，可扫描其实还
  // 在跑；用户重试又撞宿主「正在进行中」异常——假错误叠假错误。单项
  // 重扫（scan.rule）扫的同样是整族大树、残留扫描时长同样不可预估，
  // 一并归入不设超时；宿主侧三扫描＋残留扫描已改排队口径（不再抛
  // 「进行中」），两边对齐后「还在扫」与「真超时」才是两回事。
  // A1（v0.3.23.0）：第二批补入——逐个对账过宿主真实上限，不拍脑袋：
  // · sys.dismAnalyze/sys.dismCleanup：宿主 RunTool 上限就是 10/30 分钟
  //   （DISM 自己的节奏），前端 30 秒判死纯属误杀；宿主已加工具闸防双开。
  // · ai.ask/ai.askAnalysis/ai.askAnalysisDir/ai.interpretScan：宿主 AI
  //   HTTP 超时 60 秒＞前端 30 秒，慢一点的模型必被误杀成「宿主没回应」。
  // · ai.censusAsk/ai.censusExport：全盘盘点（遍历＋注册表＋AI 往返）
  //   分钟级，宿主已加盘点闸排队。
  // · quarantine.restoreAll/restoreEntry/purge：整批搬移/删除分钟级，
  //   宿主已改异步＋极.后悔箱互斥（A9）；旧版同步臂＋30 秒判死，用户重试
  //   还会叠第二发同批操作。
  // · userfiles.get：用户文件夹三处全树遍历，老盘/大盘分钟级；
  //   userfiles.explain/residue.explain：AI 解读，同 60 秒口径；
  //   userfiles.sendToClean/residue.sendToClean：往清理账收集整批文件，
  //   量大时超 30 秒（residue 侧宿主本有 sendCancel 取消臂）。
  // · sys.deleteShadows/sys.resizeShadow：vssadmin/WMI 逐个删卷影，
  //   宿主 RunTool 2 分钟级；sys.camCleanup：停服务＋授权＋删文件＋
  //   启服务校验，多步各 60 秒级。
  // · node.deleteCommit：分析页删整棵目录树，大树分钟级。
  const NO_TIMEOUT = new Set(['scan.start', 'analysis.start', 'clean.execute', 'quarantine.migrate',
    'chat.scan', 'scan.rule', 'residue.scan',
    'sys.dismAnalyze', 'sys.dismCleanup', 'sys.deleteShadows', 'sys.resizeShadow', 'sys.camCleanup',
    'ai.ask', 'ai.askAnalysis', 'ai.askAnalysisDir', 'ai.interpretScan', 'ai.censusAsk', 'ai.censusExport',
    'quarantine.restoreAll', 'quarantine.restoreEntry', 'quarantine.purge',
    'userfiles.get', 'userfiles.explain', 'userfiles.sendToClean',
    'residue.explain', 'residue.sendToClean', 'node.deleteCommit']);
  const CALL_TIMEOUT_MS = 30000;

  window.B = {
    call(method, params) {
      return new Promise((resolve, reject) => {
        if (!wv) { reject(new Error(_bl('桥接不可用', 'Bridge unavailable'))); return; }
        const id = seq++;
        let timer = null;
        if (!NO_TIMEOUT.has(method)) {
          timer = setTimeout(() => {
            if (!pending.has(id)) return;
            pending.delete(id);
            reportError('bridge-timeout', method, '');
            reject(new Error(_bl('操作超时，宿主没有回应——可以重试；反复超时请看日志。', 'Timed out — the host did not respond. You can retry; if it keeps timing out, check the log.')));
          }, CALL_TIMEOUT_MS);
        }
        pending.set(id, {
          resolve: (v) => { if (timer) clearTimeout(timer); resolve(v); },
          reject: (e) => { if (timer) clearTimeout(timer); reject(e); }
        });
        wv.postMessage(JSON.stringify({ id, method, params: params || {} }));
      });
    },
    on(event, fn) {
      if (!listeners.has(event)) listeners.set(event, []);
      listeners.get(event).push(fn);
    },
    // 主动上报一条前端异常（页面级错误态、渲染失败等都走这里留痕）
    logError(kind, err) {
      reportError(kind, (err && err.message) || err, err && err.stack);
    },
    // 切页面包屑（v0.3.7.3）：切页时把「[切页] 开始/完成 页名 耗时」发给宿主
    // 落诊断日志，冻死时停在哪一行就点名哪一页。走 id=0 即发即忘（同错误
    // 上报通道），失败一律静默——日志通道自己不许成为新的故障源。
    stage(text) {
      try {
        if (!wv) return;
        wv.postMessage(JSON.stringify({ id: 0, method: 'app.stage', params: { text: String(text || '') } }));
      } catch (_) { /* 静默 */ }
    }
  };
})();
