// Installed and optional mods window.
//
// A window of its own, like the skin one, so the player can leave it open beside
// the launcher. It speaks the same bridge protocol as the main page: Photino
// gives every window its own window.external, so no second backend is needed.
(() => {
  'use strict';

  // A script failure must never leave a blank window: show what happened, so a
  // report from a player says something.
  const showFatal = e => {
    const box = document.getElementById('toasts') || document.body;
    const d = document.createElement('div'); d.className = 'toast';
    d.textContent = 'Mods window error: ' + (e?.message || e?.reason?.message || e?.reason || e);
    box.append(d);
  };
  window.addEventListener('error', showFatal);
  window.addEventListener('unhandledrejection', showFatal);

  const $ = id => document.getElementById(id);
  const MOD_ICON_FALLBACK = 'app://launcher/assets/mod-generic.svg';
  let table = {}, state = {}, tab = 'installed';
  let installedMods = [], installedModSwitches = [], loading = false, mutating = false, loadError = '', request = 0;
  let optionalMods = [], optionalKey = '', lastReady = null;

  const pending = new Map();
  let nextId = 0;
  function send(command, payload = {}) {
    return new Promise((resolve, reject) => {
      const id = String(++nextId);
      pending.set(id, { resolve, reject });
      window.external.sendMessage(JSON.stringify({ id, command, payload }));
    });
  }
  window.external.receiveMessage(raw => {
    let message; try { message = JSON.parse(raw); } catch { return; }
    if (message.kind === 'response') {
      const entry = pending.get(message.id);
      if (!entry) return;
      pending.delete(message.id);
      message.ok ? entry.resolve(message.result)
                 : entry.reject(Object.assign(Error(message.error?.message || 'failed'), { key: message.error?.key }));
      return;
    }
    if (message.kind !== 'event') return;
    if (message.event === 'screen') onState(message.payload || state);
    if (message.event === 'language') { table = message.payload?.table || table; applyText(); renderAll(); }
    if (message.event === 'notice' && message.payload?.message) toast(message.payload.message);
    // The main window asked for a tab while this one was already open.
    if (message.event === 'modsTab') selectTab(message.payload?.tab);
  });

  const t = (key, args = {}) => Object.entries(args)
    .reduce((s, [k, v]) => s.replaceAll(`{${k}}`, v), table[key] ?? key);
  const text = (id, value) => { const el = $(id); if (el) el.textContent = value ?? ''; };
  const escapeHtml = x => String(x ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const localized = value => typeof value === 'string' ? value : value?.[state.language] || value?.en || value?.['en-US'] || '';
  const safeUrl = (x, fallback) =>
    /^(https:\/\/|(?:app:\/\/launcher|http:\/\/localhost)\/assets\/|data:image\/(?:png|svg\+xml);base64,)/.test(x || '') ? x : fallback;
  function bind(id, handler) { const el = $(id); if (el) el.onclick = handler; }

  function toast(message) {
    const e = document.createElement('div'); e.className = 'toast'; e.textContent = message;
    $('toasts').append(e); setTimeout(() => e.remove(), 6000);
  }
  function showError(e) {
    if (['error.auth.cancelled', 'error.cancelled'].includes(e?.key)) return;
    toast(e?.key && table[e.key] ? t(e.key) : e?.message || t('error.unknown'));
  }

  function applyText() {
    document.querySelectorAll('[data-i18n]').forEach(e => e.textContent = t(e.dataset.i18n));
    document.querySelectorAll('[data-i18n-aria-label]').forEach(e => e.setAttribute('aria-label', t(e.dataset.i18nAriaLabel)));
    document.querySelectorAll('[data-i18n-placeholder]').forEach(e => e.setAttribute('placeholder', t(e.dataset.i18nPlaceholder)));
    document.title = t('installedMods.title');
    text('mods-subtitle', t(tab === 'optional' ? 'onboarding.optionalMods.explanation' : 'installedMods.subtitle'));
  }

  function selectTab(name) {
    tab = name === 'optional' ? 'optional' : 'installed';
    for (const id of ['installed', 'optional']) {
      $(`tab-${id}`).setAttribute('aria-selected', String(id === tab));
      $(`pane-${id}`).hidden = id !== tab;
    }
    text('mods-subtitle', t(tab === 'optional' ? 'onboarding.optionalMods.explanation' : 'installedMods.subtitle'));
  }

  // ---------- installed mods ----------
  function editsAllowed() {
    return !['preparing', 'launching', 'running'].includes(state.gameState) && state.readyToPlay === true;
  }
  function updateInstalledControls() {
    const busy = !editsAllowed();
    const disabled = busy || loading || mutating;
    $('installed-mods-upload').disabled = disabled;
    for (const input of installedModSwitches) input.disabled = disabled;
    const message = loading ? t('installedMods.loading')
      : loadError || (mutating ? t('installedMods.saving') : busy ? t('error.mods.busy') : '');
    text('installed-mods-status', message);
    $('installed-mods-status').hidden = !message;
  }
  async function loadInstalled() {
    const mine = ++request;
    loading = true; loadError = ''; updateInstalledControls();
    try {
      const result = await send('getInstalledMods');
      if (mine !== request) return;
      installedMods = Array.isArray(result) ? result : [];
    } catch (e) {
      if (mine !== request) return;
      loadError = e?.key && table[e.key] ? t(e.key) : e?.message || t('error.mods.failed');
    } finally {
      if (mine === request) { loading = false; renderInstalled(); }
    }
  }
  function renderInstalled() {
    const list = $('installed-mods-list');
    list.replaceChildren(); installedModSwitches = [];
    const query = String($('installed-mods-search').value || '').toLocaleLowerCase().trim();
    const visible = installedMods.filter(mod => `${mod.name || ''} ${mod.fileName || ''} ${mod.version || ''}`.toLocaleLowerCase().includes(query));
    for (const mod of visible) {
      const row = document.createElement('tr');
      row.className = mod.enabled ? '' : 'installed-mod-disabled';
      const projectCell = document.createElement('td');
      const project = document.createElement('div'); project.className = 'installed-mod-project';
      const icon = document.createElement('img'); icon.className = 'installed-mod-icon'; icon.alt = ''; icon.loading = 'lazy';
      icon.src = safeUrl(mod.icon, MOD_ICON_FALLBACK);
      icon.onerror = () => { icon.onerror = null; icon.src = MOD_ICON_FALLBACK; };
      const details = document.createElement('div');
      const name = document.createElement('span'); name.className = 'installed-mod-name'; name.textContent = mod.name || mod.fileName || '';
      const status = document.createElement('span'); status.className = 'installed-mod-state'; status.textContent = t(mod.enabled ? 'installedMods.enabled' : 'installedMods.disabled');
      details.append(name, status); project.append(icon, details); projectCell.append(project);
      const versionCell = document.createElement('td');
      const version = document.createElement('span'); version.className = 'installed-mod-version'; version.textContent = mod.version || '—';
      const file = document.createElement('span'); file.className = 'installed-mod-filename'; file.textContent = mod.fileName || ''; file.dir = 'ltr';
      versionCell.append(version, file);
      const actions = document.createElement('td'); actions.className = 'installed-mods-actions';
      const toggle = document.createElement('label'); toggle.className = 'installed-mod-toggle';
      const input = document.createElement('input'); input.type = 'checkbox'; input.checked = !!mod.enabled;
      input.setAttribute('role', 'switch');
      input.setAttribute('aria-label', t(mod.enabled ? 'installedMods.disable' : 'installedMods.enable', { name: mod.name || mod.fileName || '' }));
      input.addEventListener('change', () => setInstalledEnabled(mod, input.checked));
      const track = document.createElement('span'); track.className = 'installed-mod-toggle-track'; track.setAttribute('aria-hidden', 'true');
      toggle.append(input, track); actions.append(toggle); installedModSwitches.push(input);
      row.append(projectCell, versionCell, actions); list.append(row);
    }
    text('installed-mods-count', t('installedMods.count', { count: installedMods.length }));
    text('installed-mods-empty', t(query && installedMods.length ? 'installedMods.noResults' : 'installedMods.empty'));
    $('installed-mods-empty').hidden = loading || visible.length > 0;
    updateInstalledControls();
  }
  async function setInstalledEnabled(mod, enabled) {
    if (mutating || !editsAllowed()) { renderInstalled(); return; }
    mutating = true; loadError = ''; updateInstalledControls();
    try {
      const result = await send('setInstalledModEnabled', { fileName: mod.fileName, enabled });
      installedMods = Array.isArray(result) ? result : installedMods;
    } catch (e) { showError(e); }
    finally { mutating = false; renderInstalled(); }
  }
  async function importInstalled() {
    if (mutating || !editsAllowed()) return;
    mutating = true; loadError = ''; updateInstalledControls();
    const existing = new Set(installedMods.map(mod => mod.fileName));
    try {
      const result = await send('importMods');
      if (Array.isArray(result)) {
        installedMods = result;
        if (result.some(mod => !existing.has(mod.fileName))) toast(t('installedMods.imported'));
      }
    } catch (e) { showError(e); }
    finally { mutating = false; renderInstalled(); }
  }

  // ---------- optional mods ----------
  function renderOptional() {
    const list = $('mods-list');
    const scroll = list.scrollTop;
    list.replaceChildren();
    for (const m of optionalMods) {
      const o = m.mod || m;
      const row = document.createElement('label'); row.className = 'mod-row ' + (m.enabled ? 'is-enabled' : 'is-disabled');
      const description = localized(o.description);
      row.innerHTML = `<img class="mod-icon" src="${escapeHtml(safeUrl(o.icon, MOD_ICON_FALLBACK))}" alt="" loading="lazy">`
        + `<span class="mod-body">`
        + `<span class="mod-name">${escapeHtml(o.name || o.id)}${m.isNew ? `<span class="mod-new">${escapeHtml(t('common.new'))}</span>` : ''}</span>`
        + (description ? `<span class="mod-desc">${escapeHtml(description)}</span>` : '')
        + (o.category ? `<span class="mod-tag">${escapeHtml(o.category)}</span>` : '')
        + `</span>`;
      row.querySelector('.mod-icon').onerror = e => { e.target.onerror = null; e.target.src = MOD_ICON_FALLBACK; };
      const sw = document.createElement('input'); sw.type = 'checkbox'; sw.className = 'switch'; sw.checked = !!m.enabled;
      sw.setAttribute('aria-label', t('common.enabled', { name: o.name || o.id }));
      const status = document.createElement('span'); status.className = 'mod-state';
      const paint = () => {
        row.classList.toggle('is-enabled', sw.checked); row.classList.toggle('is-disabled', !sw.checked);
        status.textContent = t(sw.checked ? 'installedMods.enabled' : 'installedMods.disabled');
      };
      paint();
      sw.onchange = async () => {
        sw.disabled = true; paint();
        try { await send('toggleOptionalMod', { id: o.id, enabled: sw.checked }); renderTotals(); }
        catch (e) { sw.checked = !sw.checked; paint(); showError(e); }
        finally { sw.disabled = false; }
      };
      row.querySelector('.mod-body').append(status);
      row.append(sw); list.append(row);
    }
    list.scrollTop = scroll;
    $('mods-empty').hidden = optionalMods.length > 0;
    renderTotals();
  }
  function renderTotals() {
    const boxes = [...$('mods-list').querySelectorAll('.switch')];
    text('mods-total', boxes.length ? `${boxes.filter(x => x.checked).length} / ${boxes.length} ${t('onboarding.optionalMods.selected')}` : '');
  }
  const keyOf = list => JSON.stringify((list || []).map(m => [(m.mod || m).id, !!m.enabled, !!m.isNew]));

  function renderAll() { renderInstalled(); renderOptional(); }

  // The launcher pushes its whole state on every change: the game starting or
  // stopping decides whether edits are allowed, and the optional list may have
  // been changed from the setup screen.
  function onState(next) {
    state = next;
    const key = keyOf(state.optionalMods);
    if (state.optionalMods && key !== optionalKey) { optionalMods = state.optionalMods; optionalKey = key; renderOptional(); }
    if (state.readyToPlay === true && lastReady !== true) loadInstalled();
    lastReady = state.readyToPlay;
    updateInstalledControls();
  }

  (async () => {
    try {
      const boot = await send('ready');
      table = boot.language?.table || {};
      state = boot.state || state;
      document.documentElement.lang = boot.language?.tag || 'en-US';
      document.documentElement.dir = boot.language?.rtl ? 'rtl' : 'ltr';
    } catch { /* the window still opens; the strings fall back to their keys */ }

    applyText();
    selectTab(tab); // the main window may already have asked for one (modsTab)
    $('tab-installed').onclick = () => selectTab('installed');
    $('tab-optional').onclick = () => selectTab('optional');
    bind('installed-mods-upload', importInstalled);
    $('installed-mods-search').oninput = renderInstalled;

    optionalMods = state.optionalMods || [];
    optionalKey = keyOf(optionalMods);
    lastReady = state.readyToPlay;
    renderOptional();
    await loadInstalled();
  })();
})();
