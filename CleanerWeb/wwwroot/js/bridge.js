// WebView2 消息桥（前端侧）：call(method, params) → Promise；on(event, fn) 订阅宿主推送。
// 协议：发 {id, method, params}，收 {id, ok, result|error} 或 {event, data}。白名单在宿主侧。
// 注意：这里 postMessage 发的是「字符串」——宿主必须用 TryGetWebMessageAsString 取原文
// （v0.2.0 宿主误用 WebMessageAsJson 拿到双层编码、每条请求都解不出、前端整体哑火，
// v0.2.0.3 已在宿主侧修复＋解包兜底，见 MainForm.ReadWebMessage / Bridge.HandleAsync）。
(function () {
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
      else p.reject(new Error(msg.error || '操作失败'));
    });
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

  window.B = {
    call(method, params) {
      return new Promise((resolve, reject) => {
        if (!wv) { reject(new Error('桥接不可用')); return; }
        const id = seq++;
        pending.set(id, { resolve, reject });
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
