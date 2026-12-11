// Fixed restart coordination only. Browser content never enters the native receipt.
(origin, viewId) => {
  if (window !== window.top || location.origin !== origin || !['/', '/login'].includes(location.pathname)
      || !/^[0-9a-f]{32}$/.test(viewId)) return;
  Object.defineProperty(window, 'amplifierView', {value:Object.freeze({version:1,id:viewId,origin})});
  const reasons = new Set(['not-ready','unsaved-editor','local-effect','storage-unavailable','preparation-failed','cancelled']);
  let document = crypto.randomUUID().replaceAll('-', ''), active = null;
  function cancel() {
    const request = active;
    active = null;
    if (request !== null) {
      try { Promise.resolve(window.amplifierViewLifecycle?.cancelRestart(request)).catch(() => {}); } catch {}
    }
  }
  addEventListener('pagehide', () => { cancel(); document = crypto.randomUUID().replaceAll('-', ''); });
  Object.defineProperty(window, '__amplifierViewRestart', {value:Object.freeze({
    get document() { return document; },
    prepare(expected, requestId) {
      if (expected !== document || active !== null || !/^[0-9a-f]{32}$/.test(requestId)) return false;
      active = requestId;
      const report = value => {
        if (active !== requestId || document !== expected) return;
        const valid = value?.version === 1 && value.viewId === viewId && value.requestId === requestId;
        const ready = valid && value.ready === true;
        const reason = valid && value.ready === false && reasons.has(value.reason) ? value.reason : 'preparation-failed';
        window.chrome.webview.postMessage({type:'amplifier-view-restart',version:1,viewId,document:expected,requestId,ready,
          ...(!ready ? {reason} : {})});
      };
      Promise.resolve().then(() => active !== requestId || document !== expected ? null
        : typeof window.amplifierViewLifecycle?.prepareRestart === 'function'
        ? window.amplifierViewLifecycle.prepareRestart(requestId)
        : {version:1,viewId,requestId,ready:false,reason:'not-ready'}).then(report, () => report(null));
      return true;
    },
    cancel(expected, requestId) {
      if (expected !== document || active !== requestId) return false;
      cancel(); return true;
    }
  })});
}
