// Live view of the game's output. The host does the reading; this page polls it
// and keeps the last few thousand lines, so a noisy session cannot grow forever.
(() => {
  'use strict';
  const POLL_MS = 700, MAX_LINES = 6000;
  const $ = id => document.getElementById(id);
  const output = $('logs-output'), empty = $('logs-empty');
  const pending = new Map();
  let nextId = 0, table = {}, file = null, offset = 0, polling = false;

  function send(command, payload = {}) {
    return new Promise((resolve, reject) => {
      const id = String(++nextId);
      pending.set(id, { resolve, reject });
      window.external.sendMessage(JSON.stringify({ id, command, payload }));
    });
  }
  window.external.receiveMessage(raw => {
    let message; try { message = JSON.parse(raw); } catch { return; }
    if (message.kind !== 'response') return;
    const entry = pending.get(message.id);
    if (!entry) return;
    pending.delete(message.id);
    message.ok ? entry.resolve(message.result) : entry.reject(Error(message.error?.message || 'failed'));
  });

  const levelClass = line => /\/(ERROR|FATAL)\]|^\s*Caused by:|^\[stderr\]/.test(line) ? 'log-error' : /\/WARN\]/.test(line) ? 'log-warn' : '';

  function append(text) {
    // Only follow the end when the player has not scrolled up to read something.
    const following = output.scrollHeight - output.scrollTop - output.clientHeight < 40;
    const fragment = document.createDocumentFragment();
    for (const line of text.replace(/\r/g, '').split('\n')) {
      if (!line.trim()) continue;
      const row = document.createElement('div');
      row.textContent = line;
      const kind = levelClass(line);
      if (kind) row.className = kind;
      fragment.append(row);
    }
    output.append(fragment);
    while (output.childElementCount > MAX_LINES) output.firstElementChild.remove();
    if (following) output.scrollTop = output.scrollHeight;
  }

  async function poll() {
    if (polling) return;
    polling = true;
    try {
      const chunk = await send('getGameLog', { file, offset });
      if (chunk.reset) output.replaceChildren();
      file = chunk.file; offset = chunk.offset;
      if (chunk.text) append(chunk.text);
      const nothing = !file && !output.childElementCount;
      empty.hidden = !nothing;
      output.hidden = nothing;
    } catch { /* the next tick tries again */ }
    finally { polling = false; }
  }

  (async () => {
    try {
      const boot = await send('ready');
      table = boot.language?.table || {};
      document.documentElement.lang = boot.language?.tag || 'en-US';
    } catch { /* the log still works without the strings */ }
    document.title = table['logs.title'] ?? 'Game logs';
    empty.textContent = table['logs.empty'] ?? '';
    await poll();
    setInterval(poll, POLL_MS);
  })();
})();
