// Separate from header layout. Only the current top-level workspace or the
// app's own offline page may read or change desktop preferences.
(origin, path) => {
  if (window !== window.top || location.origin !== origin || location.pathname !== path) return;
  const pending = new Map();
  const webview = window.chrome.webview;
  let id = crypto.randomUUID(), sequence = 0;
  const reset = () => {
    for (const {reject} of pending.values()) reject(new Error('Settings closed'));
    pending.clear();
    id = crypto.randomUUID();
  };
  addEventListener('pagehide', reset);
  Object.defineProperty(window, '__amplifierSettingsDocument', {get: () => id});
  webview.addEventListener('message', ({data}) => {
    if (data?.type !== 'amplifier-settings' || data.document !== id) return;
    if (data.changed) { dispatchEvent(new Event('amplifier-settings-changed')); return; }
    const call = pending.get(data.request);
    if (!call) return;
    pending.delete(data.request);
    if (data.snapshot) call.resolve(data.snapshot);
    else call.reject(new Error('Settings changed'));
  });
  const send = (action, args) => new Promise((resolve, reject) => {
    const request = ++sequence;
    pending.set(request, {resolve, reject});
    try { webview.postMessage({type:'amplifier-settings', document:id, request, action, args}); }
    catch (error) { pending.delete(request); reject(error); }
  });
  Object.defineProperty(window, 'amplifierSettings', {value:Object.freeze({
    version:1, read:() => send('read', {}), perform:(action,args) => send(action,args)
  })});
  // A retained workspace may return without remounting its Settings page.
  let suspended = false;
  addEventListener('amplifier-window-changed', () => {
    if (!window.amplifierWindow) {
      suspended = true;
      reset();
    } else if (suspended) {
      suspended = false;
      dispatchEvent(new Event('amplifier-settings-changed'));
    }
  });
  addEventListener('pageshow', event => {
    if (event.persisted) dispatchEvent(new Event('amplifier-settings-changed'));
  });
  if (path === '/native-settings.html') {
    addEventListener('DOMContentLoaded', () => {
      const report = () => {
        const group = document.querySelector('[data-settings-group]')?.dataset.settingsGroup;
        if (group !== undefined) webview.postMessage({type:'amplifier-settings', document:id, group});
      };
      new MutationObserver(report).observe(document.body, {
        subtree:true, attributes:true, attributeFilter:['data-settings-group']
      });
      addEventListener('amplifier-settings-presentation-changed', report);
      report();
    });
  }
}
