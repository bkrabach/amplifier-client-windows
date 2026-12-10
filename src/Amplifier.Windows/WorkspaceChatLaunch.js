// A URL-only adapter to the shared client's ordinary Launch Handler consumer.
// It adds no native commands and does not replace an engine's own launch queue.
(origin) => {
  if (window !== window.top || location.origin !== origin || location.pathname !== '/') return;
  const nativeQueue = window.launchQueue;
  const nativeSetConsumer = typeof nativeQueue?.setConsumer === 'function' ? nativeQueue.setConsumer : null;
  let document = crypto.randomUUID();
  const initialURL = location.href;
  let consumer = null, pending = null, revision = 0, initialLaunch = false, firstNativeLaunch = true;
  function drain() {
    if (!consumer || pending === null) return;
    const targetURL = pending;
    pending = null; // An accepted handoff is never replayed, even if its callback throws.
    consumer(Object.freeze({targetURL}));
  }
  function setConsumer(callback) {
    if (typeof callback !== 'function') throw new TypeError('A launch consumer is required.');
    let nativeDelivered = false;
    const result = nativeSetConsumer?.call(nativeQueue, params => {
      const duplicate = firstNativeLaunch && initialLaunch && params?.targetURL === initialURL && !params?.files?.length;
      firstNativeLaunch = false;
      nativeDelivered = true;
      if (!duplicate) callback(params);
    });
    consumer = callback;
    if (!initialLaunch) {
      initialLaunch = true;
      // The shared receiver deduplicates the cold URL on its first callback.
      // Account for that launch even when the engine has no queued OS launch.
      if (!nativeDelivered) callback(Object.freeze({targetURL:initialURL}));
    }
    drain();
    return result;
  }
  if (nativeSetConsumer) {
    Object.defineProperty(nativeQueue, 'setConsumer', {value:setConsumer, writable:true, configurable:true});
  } else {
    Object.defineProperty(window, 'launchQueue', {value:Object.freeze({setConsumer}), configurable:true});
  }
  function current(expected, next) {
    return expected === document && Number.isSafeInteger(next) && next >= revision;
  }
  addEventListener('pagehide', () => {
    pending = null;
    document = crypto.randomUUID(); // A retained document cannot accept a queued old delivery on return.
  });
  Object.defineProperty(window, '__amplifierChatLaunch', {value:Object.freeze({
    get document() { return document; },
    offer(expected, next, target) {
      if (!current(expected, next) || next === revision) return false;
      let url;
      try { url = new URL(target); } catch { return false; }
      const ids = url.searchParams.getAll('chat'), id = ids[0];
      const settings = url.searchParams.getAll('settings');
      const chat = ids.length === 1 && id && id.length <= 200 && !/[\x00-\x1f\x7f]/.test(id);
      const setting = settings.length === 1 && ['', 'chat-input', 'ai-connections', 'computers', 'appearance', 'updates', 'privacy'].includes(settings[0]);
      if (url.origin !== origin || url.pathname !== '/' || url.username || url.password || url.hash
          || [...url.searchParams].length !== 1 || !(chat || setting)) return false;
      revision = next;
      pending = url.href;
      drain();
      return true;
    },
    cancel(expected, next) {
      if (!current(expected, next)) return false;
      revision = next;
      pending = null;
      return true;
    }
  })});
}
