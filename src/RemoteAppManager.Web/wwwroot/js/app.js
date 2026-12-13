(function () {
  'use strict';

  const STORAGE_SIDEBAR_WIDTH = 'ram.sidebarWidth';
  const STORAGE_METRICS_HIDDEN = 'ram.metricsHidden';
  const STORAGE_AUTO_REFRESH = 'ram.autoRefresh';
  const DEFAULT_REFRESH_SECONDS = 0;
  const SEARCH_DEBOUNCE_MS = 150;
  const AUDIT_RECORDS = 100;
  const RDP_LABEL = 'RDP-сессия';

  // Antivirus, security agents and OS session wrappers are not user programs
  const SYSTEM_PROGRAM_RE = /^(avp|avpui|explorer|rdpinit|mstsc|cmd|powershell|logon|userinit|conhost|dwm|sihost|ctfmon|fontdrvhost|taskhostw|services)(\.exe)?$/i;
  const V8I_RE = /([a-zA-Z0-9_\-\.\u0400-\u04FF\s]+\.v8i)/i;
  const ONE_C_RE = /\.v8i|1cv8|1cestart|(^|[^a-z0-9а-яё])1[cс]([^a-zа-яё]|$)/i;

  const collator = new Intl.Collator('ru', { numeric: true, sensitivity: 'base' });

  const state = {
    env: null,
    summary: null,
    collections: [],
    sessions: [],
    allApps: [],
    allHosts: [],
    users: [],
    usersByKey: new Map(),
    sessionInfo: new Map(),
    collectionNames: new Map(),
    auditLogs: [],
    profiles: { host: '', items: [] },
    currentUser: null,
    activeTab: 'tabUsers',
    selectedCollectionAlias: null,
    selectedColSubTab: 'sessions',
    expandedUsers: new Set(),
    expandedApps: new Set(),
    sort: {
      users: { key: 'username', dir: 'asc' },
      colSessions: { key: 'user', dir: 'asc' },
      colApps: { key: 'name', dir: 'asc' },
      colHosts: { key: 'name', dir: 'asc' },
      apps: { key: 'name', dir: 'asc' },
      hosts: { key: 'fqdn', dir: 'asc' },
      audit: { key: 'time', dir: 'desc' }
    },
    pendingAction: null,
    loadingPromise: null,
    hasData: false,
    lastLoadFailed: false,
    lastLoadAt: 0,
    refreshSeconds: DEFAULT_REFRESH_SECONDS,
    refreshTimer: null
  };

  const el = {};
  const renderedHtml = new WeakMap();

  document.addEventListener('DOMContentLoaded', init);

  function init() {
    document.querySelectorAll('[id]').forEach(node => { el[node.id] = node; });

    restoreLayoutPrefs();
    initNavigation();
    initSidebarResizer();
    document.querySelectorAll('table.data-table').forEach(makeTableResizable);
    initSorting();
    initFilters();
    initModals();
    initActions();
    initFieldMatchingHover();
    initLoginAnimation();
    Object.keys(state.sort).forEach(updateSortHeaders);

    setInterval(updateRefreshAge, 5000);

    document.addEventListener('visibilitychange', () => {
      if (!document.hidden && state.currentUser && state.refreshSeconds > 0 && Date.now() - state.lastLoadAt > state.refreshSeconds * 1000) {
        refreshAll({ silent: true });
      }
    });

    checkAuthAndInitialize();
  }

  // ---------- Helpers ----------

  function escapeHtml(value) {
    if (value === null || value === undefined) return '';
    return String(value)
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;')
      .replace(/'/g, '&#39;');
  }

  function lower(value) {
    return value ? String(value).toLowerCase() : '';
  }

  function equalsIgnoreCase(a, b) {
    return !!a && !!b && lower(a) === lower(b);
  }

  // Splits the raw text on matches and escapes each part, so markup never ends up inside an entity
  function highlightText(text, query) {
    const source = text === null || text === undefined ? '' : String(text);
    if (!query) return escapeHtml(source);

    const haystack = source.toLowerCase();
    const needle = query.toLowerCase();
    if (haystack.length !== source.length) return escapeHtml(source);

    let out = '';
    let pos = 0;
    for (;;) {
      const found = haystack.indexOf(needle, pos);
      if (found < 0) break;
      out += escapeHtml(source.slice(pos, found)) +
        '<mark class="search-match">' + escapeHtml(source.slice(found, found + needle.length)) + '</mark>';
      pos = found + needle.length;
    }
    return out + escapeHtml(source.slice(pos));
  }

  function setHtml(node, html) {
    if (!node || renderedHtml.get(node) === html) return;
    node.innerHTML = html;
    renderedHtml.set(node, html);
  }

  function setText(node, text) {
    if (node && node.textContent !== String(text)) node.textContent = text;
  }

  function messageRow(colspan, text, isError) {
    return `<tr class="${isError ? 'error-row' : 'empty-row'}"><td colspan="${colspan}">${escapeHtml(text)}</td></tr>`;
  }

  function debounce(fn, ms) {
    let timer = null;
    return function () {
      clearTimeout(timer);
      timer = setTimeout(fn, ms);
    };
  }

  function parseDate(value, assumeUtc) {
    if (!value) return null;
    let text = String(value);
    if (assumeUtc && !/(Z|[+-]\d{2}:?\d{2})$/i.test(text)) text += 'Z';
    const date = new Date(text);
    if (isNaN(date.getTime()) || date.getFullYear() < 1990) return null;
    return date;
  }

  function pad2(n) {
    return String(n).padStart(2, '0');
  }

  function formatDate(value, assumeUtc) {
    const d = parseDate(value, assumeUtc);
    if (!d) return '—';
    return `${pad2(d.getDate())}.${pad2(d.getMonth() + 1)} ${pad2(d.getHours())}:${pad2(d.getMinutes())}`;
  }

  function formatDateTime(value, assumeUtc) {
    const d = parseDate(value, assumeUtc);
    if (!d) return '—';
    return `${pad2(d.getDate())}.${pad2(d.getMonth() + 1)}.${d.getFullYear()} ${pad2(d.getHours())}:${pad2(d.getMinutes())}:${pad2(d.getSeconds())}`;
  }

  function timeValue(value, assumeUtc) {
    const d = parseDate(value, assumeUtc);
    return d ? d.getTime() : 0;
  }

  function sortRows(rows, tableKey, getters) {
    const { key, dir } = state.sort[tableKey];
    const getter = getters[key];
    if (!getter) return rows;
    const sign = dir === 'desc' ? -1 : 1;
    return rows.slice().sort((a, b) => {
      const x = getter(a);
      const y = getter(b);
      if (typeof x === 'number' && typeof y === 'number') return (x - y) * sign;
      return collator.compare(String(x ?? ''), String(y ?? '')) * sign;
    });
  }

  function readStorage(key) {
    try { return window.localStorage.getItem(key); } catch { return null; }
  }

  function writeStorage(key, value) {
    try { window.localStorage.setItem(key, value); } catch { /* private mode or storage disabled */ }
  }

  // ---------- API ----------

  class ApiError extends Error {
    constructor(message, status) {
      super(message);
      this.status = status;
    }
  }

  async function api(url, options = {}) {
    const init = { method: options.method || 'GET', credentials: 'same-origin', headers: { Accept: 'application/json' } };
    if (options.body !== undefined) {
      init.headers['Content-Type'] = 'application/json';
      init.body = JSON.stringify(options.body);
    }

    const timeoutMs = options.timeout || 45000;
    const controller = new AbortController();
    const timeoutId = setTimeout(() => controller.abort(), timeoutMs);
    init.signal = options.signal || controller.signal;

    let res;
    try {
      res = await fetch(url, init);
    } catch (err) {
      clearTimeout(timeoutId);
      if (err && err.name === 'AbortError') {
        throw new ApiError('Тайм-аут ожидания ответа сервера', 408);
      }
      throw new ApiError('Сервис недоступен (ошибка сети)', 0);
    }

    let data = null;
    const isJson = (res.headers.get('content-type') || '').includes('json');
    if (isJson) {
      try { data = await res.json(); } catch { data = null; }
    }
    clearTimeout(timeoutId);

    if (res.status === 401 && !options.allowUnauthorized && !options.isConfirmation) {
      handleSessionExpired();
      throw new ApiError((data && data.message) || 'Требуется вход', 401);
    }
    if (!res.ok) {
      throw new ApiError((data && data.message) || `Ошибка сервера (HTTP ${res.status})`, res.status);
    }
    if (!isJson || data === null) {
      throw new ApiError('Неожиданный ответ сервера', res.status);
    }
    return data;
  }

  // ---------- Auth ----------

  async function checkAuthAndInitialize() {
    try {
      const user = await api('/api/auth/me', { allowUnauthorized: true });
      if (user && user.username) {
        state.currentUser = user;
        await startSession();
        return;
      }
    } catch (e) {
      if (e.status !== 401) showToast(e.message, 'error');
    }
    showLoginModal();
  }

  async function startSession() {
    hideLoginModal();
    renderUserProfile();
    showLoadingRows();
    showRefreshProgress();
    await Promise.all([loadEnvironmentInfo(), refreshAll({ silent: false })]);
    if (state.summary) renderSummary();
    scheduleRefresh();
  }

  function handleSessionExpired() {
    if (!state.currentUser) return;
    state.currentUser = null;
    clearTimeout(state.refreshTimer);
    el.refreshTrack.hidden = true;
    renderUserProfile();
    closeModal(el.actionModal, { completed: true });
    closeModal(el.profilesModal);
    closeModal(el.errorsModal);
    el.btnErrorJournal.hidden = true;
    showLoginModal('Войдите снова');
  }

  function showLoginModal(message) {
    document.body.classList.add('has-login-modal');
    el.loginModal.classList.add('open');
    setLoginError(message || '');
    setStatus('idle', 'Ожидание входа');
    (el.loginUsername.value ? el.loginPassword : el.loginUsername).focus();
    if (window._startLoginAnim) window._startLoginAnim();
  }

  function hideLoginModal() {
    document.body.classList.remove('has-login-modal');
    el.loginModal.classList.remove('open');
    el.loginPassword.value = '';
    setLoginError('');
    if (window._stopLoginAnim) window._stopLoginAnim();
  }

  function setLoginError(message) {
    el.loginError.textContent = message;
    el.loginError.hidden = !message;
  }

  async function submitLogin() {
    if (el.btnSubmitLogin.disabled) return;

    const username = el.loginUsername.value.trim();
    const password = el.loginPassword.value;
    if (!username || !password) {
      setLoginError('Укажите логин и пароль');
      return;
    }

    el.btnSubmitLogin.disabled = true;
    el.btnSubmitLogin.textContent = 'Проверка…';
    setLoginError('');

    try {
      const user = await api('/api/auth/login', { method: 'POST', body: { username, password }, allowUnauthorized: true });
      state.currentUser = user;
      await startSession();
    } catch (e) {
      setLoginError(e.message);
      el.loginPassword.select();
    } finally {
      el.btnSubmitLogin.disabled = false;
      el.btnSubmitLogin.textContent = 'Войти';
    }
  }

  async function logout() {
    try {
      await api('/api/auth/logout', { method: 'POST', allowUnauthorized: true });
    } catch { /* the page is reloaded either way */ }
    window.location.reload();
  }

  function renderUserProfile() {
    const user = state.currentUser;
    if (!user) {
      setHtml(el.userProfileArea, '');
      return;
    }
    const name = user.displayName || user.username;
    setHtml(el.userProfileArea, `
      <div class="user-profile-widget">
        <span class="user-name" title="${escapeHtml(user.username)}">${escapeHtml(name)}</span>
        <button type="button" class="btn btn-ghost btn-sm" data-action="logout" title="Завершить сеанс в панели">Выйти</button>
      </div>`);
  }

  // ---------- Login Web (Паутинка) Animation ----------

  let loginAnimId = null;

  function initLoginAnimation() {
    const canvas = document.getElementById('loginAnimCanvas');
    if (!canvas) return;

    const ctx = canvas.getContext('2d');
    if (!ctx) return;

    let width = 0;
    let height = 0;
    let dpr = 1;
    let loginNodes = [];

    const mouse = { x: -1000, y: -1000, active: false };

    function resize() {
      dpr = window.devicePixelRatio || 1;
      width = window.innerWidth;
      height = window.innerHeight;
      canvas.width = Math.floor(width * dpr);
      canvas.height = Math.floor(height * dpr);
      canvas.style.width = width + 'px';
      canvas.style.height = height + 'px';
      ctx.setTransform(dpr, 0, 0, dpr, 0, 0);

      const count = Math.min(65, Math.max(28, Math.floor((width * height) / 22000)));
      loginNodes = [];
      for (let i = 0; i < count; i++) {
        loginNodes.push({
          x: Math.random() * width,
          y: Math.random() * height,
          vx: (Math.random() - 0.5) * 0.38,
          vy: (Math.random() - 0.5) * 0.38,
          r: Math.random() * 1.6 + 1.1,
          pulse: Math.random() * Math.PI * 2,
          pulseSpeed: 0.02 + Math.random() * 0.02
        });
      }
    }

    window.addEventListener('resize', resize);
    resize();

    window.addEventListener('mousemove', e => {
      if (document.body.classList.contains('has-login-modal')) {
        mouse.x = e.clientX;
        mouse.y = e.clientY;
        mouse.active = true;
      }
    });

    window.addEventListener('mouseleave', () => {
      mouse.active = false;
      mouse.x = -1000;
      mouse.y = -1000;
    });

    const maxDist = 145;
    const mouseDist = 180;

    function render() {
      if (!document.body.classList.contains('has-login-modal') || !el.loginModal?.classList.contains('open')) {
        loginAnimId = null;
        return;
      }

      ctx.clearRect(0, 0, width, height);

      // Move nodes & handle boundaries
      for (let i = 0; i < loginNodes.length; i++) {
        const n = loginNodes[i];
        n.x += n.vx;
        n.y += n.vy;
        n.pulse += n.pulseSpeed;

        if (n.x < 0) { n.x = 0; n.vx *= -1; }
        else if (n.x > width) { n.x = width; n.vx *= -1; }
        if (n.y < 0) { n.y = 0; n.vy *= -1; }
        else if (n.y > height) { n.y = height; n.vy *= -1; }

        // Subtle elastic attraction to mouse cursor (web tension)
        if (mouse.active) {
          const dx = mouse.x - n.x;
          const dy = mouse.y - n.y;
          const dist = Math.hypot(dx, dy);
          if (dist < mouseDist && dist > 1) {
            const pull = (1 - dist / mouseDist) * 0.018;
            n.x += dx * pull;
            n.y += dy * pull;
          }
        }
      }

      // Draw web threads between close nodes
      for (let i = 0; i < loginNodes.length; i++) {
        const a = loginNodes[i];
        for (let j = i + 1; j < loginNodes.length; j++) {
          const b = loginNodes[j];
          const dx = a.x - b.x;
          const dy = a.y - b.y;
          const dist = Math.hypot(dx, dy);

          if (dist < maxDist) {
            const alpha = (1 - dist / maxDist) * 0.24;
            ctx.beginPath();
            ctx.moveTo(a.x, a.y);
            ctx.lineTo(b.x, b.y);
            ctx.strokeStyle = `rgba(148, 197, 245, ${alpha})`;
            ctx.lineWidth = 0.85;
            ctx.stroke();
          }
        }

        // Draw interactive silk strand to cursor
        if (mouse.active) {
          const mdx = mouse.x - a.x;
          const mdy = mouse.y - a.y;
          const mdist = Math.hypot(mdx, mdy);
          if (mdist < mouseDist) {
            const mAlpha = (1 - mdist / mouseDist) * 0.38;
            ctx.beginPath();
            ctx.moveTo(mouse.x, mouse.y);
            ctx.lineTo(a.x, a.y);
            ctx.strokeStyle = `rgba(76, 180, 245, ${mAlpha})`;
            ctx.lineWidth = 1.0;
            ctx.stroke();
          }
        }
      }

      // Draw web dewdrop nodes
      for (let i = 0; i < loginNodes.length; i++) {
        const n = loginNodes[i];
        const pulseFactor = 0.7 + 0.3 * Math.sin(n.pulse);
        const alpha = 0.45 * pulseFactor;

        // Dewdrop halo
        ctx.beginPath();
        ctx.arc(n.x, n.y, n.r * 2.2, 0, Math.PI * 2);
        ctx.fillStyle = `rgba(76, 180, 245, ${alpha * 0.3})`;
        ctx.fill();

        // Dewdrop core
        ctx.beginPath();
        ctx.arc(n.x, n.y, n.r, 0, Math.PI * 2);
        ctx.fillStyle = `rgba(225, 238, 255, ${alpha + 0.25})`;
        ctx.fill();
      }

      loginAnimId = requestAnimationFrame(render);
    }

    window._startLoginAnim = function () {
      if (!loginAnimId) {
        resize();
        loginAnimId = requestAnimationFrame(render);
      }
    };

    window._stopLoginAnim = function () {
      if (loginAnimId) {
        cancelAnimationFrame(loginAnimId);
        loginAnimId = null;
      }
    };
  }

  // ---------- Data loading ----------

  async function loadEnvironmentInfo() {
    try {
      const env = await api('/api/collections/environment');
      state.env = env;

      const target = env.displayTarget || [env.brokerFqdn || env.brokerHost, env.domain].filter(Boolean).join(' · ');
      setText(el.brandSubText, target || 'Ферма удалённых рабочих столов');

      const ui = env.ui || {};

      if (ui.version || ui.buildDate) {
        setText(el.footerVersion, ui.version || '');
        setText(el.buildDateLabel, ui.buildDate || '');
        el.footerVersionPill.hidden = false;
      }
      if (ui.developerTg && /^https:\/\//i.test(ui.developerTgUrl || '')) {
        el.footerAuthorLink.href = ui.developerTgUrl;
        setText(el.footerAuthorHandle, '@' + String(ui.developerTg).replace(/^@/, ''));
        el.footerAuthorLink.hidden = false;
      }
    } catch (e) {
      if (e.status !== 401) showToast('Не удалось получить параметры окружения: ' + e.message, 'warning');
    }
  }

  function refreshAll(options = {}) {
    if (state.loadingPromise) {
      // A background poll may already be in flight with data requested before this call:
      // an explicit refresh runs again right after it instead of being dropped
      if (options.silent === false || options.force) {
        const queued = state.loadingPromise.then(() => refreshAll(options));
        return queued;
      }
      return state.loadingPromise;
    }
    state.loadingPromise = doRefresh(options).finally(() => { state.loadingPromise = null; });
    return state.loadingPromise;
  }

  function showRefreshProgress() {
    el.refreshTrack.hidden = false;
    setText(el.usersRefreshStatus, 'Обновляем данные…');
    setText(el.metricCacheState, 'Обновление');
    el.metricCacheState.className = 'metric-value is-text is-stale is-refreshing';
  }

  async function doRefresh({ silent = true, force = false }) {
    if (!state.currentUser) return;
    if (!silent) el.refreshIcon.classList.add('spinning-icon');
    if (force) {
      el.btnRefresh.disabled = true;
      showRefreshProgress();
    }

    let forceError = null;
    let forceMessage = null;
    try {
      if (force) {
        try {
          const res = await api('/api/collections/refresh?waitForSessions=false', { method: 'POST' });
          forceMessage = res && res.message;
        } catch (e) {
          if (e.status === 401) return;
          forceError = e.message;
        }
      }

      const { sessions, collections, summary } = await api('/api/sessions/dashboard');

      state.sessions = Array.isArray(sessions) ? sessions : [];
      state.collections = Array.isArray(collections) ? collections : [];
      state.summary = summary;
      state.hasData = true;
      state.lastLoadFailed = false;
      state.lastLoadAt = Date.now();

      rebuildDerivedData();
      renderAll();
      scheduleStructurePoll(summary);
      if (el.profilesModal.classList.contains('open') && state.profiles.items.length) renderProfilesList();

      if (state.activeTab === 'tabAudit') loadAuditLogs(true);

      if (forceError) {
        showToast(forceError + '. Показаны последние сохранённые данные', 'warning');
      } else if (force) {
        showToast(forceMessage || 'Запрос на обновление принят', 'success');
      }
    } catch (e) {
      if (e.status === 401) return;
      if (!state.hasData) showErrorRows(e.message);
      if (!silent || !state.lastLoadFailed) showToast('Не удалось загрузить данные: ' + e.message, 'error');
      state.lastLoadFailed = true;
      setStatus('error', 'Нет связи с сервисом: ' + e.message);
      el.refreshTrack.hidden = true;
      setText(el.usersRefreshStatus, '');
      setText(el.metricCacheState, 'Нет связи');
      el.metricCacheState.className = 'metric-value is-text is-error';
    } finally {
      el.refreshIcon.classList.remove('spinning-icon');
      el.btnRefresh.disabled = false;
      updateRefreshAge();
    }
  }

  function scheduleRefresh() {
    clearTimeout(state.refreshTimer);
    if (!state.currentUser || state.refreshSeconds <= 0) return;
    state.refreshTimer = setTimeout(async () => {
      if (!state.currentUser || state.refreshSeconds <= 0) return;
      if (!document.hidden) await refreshAll({ silent: true });
      if (state.currentUser && state.refreshSeconds > 0) scheduleRefresh();
    }, state.refreshSeconds * 1000);
  }

  function updateRefreshAge() {
    if (!el.refreshAge) return;
    const snapshot = parseDate(state.summary?.status?.sessionsUtc || state.summary?.lastRefreshUtc, true);
    if (!snapshot) { el.refreshAge.textContent = ''; return; }
    const seconds = Math.max(0, Math.round((Date.now() - snapshot.getTime()) / 1000));
    el.refreshAge.textContent = seconds < 5 ? 'только что'
      : seconds < 60 ? Math.floor(seconds) + ' с назад'
      : seconds < 3600 ? Math.floor(seconds / 60) + ' мин назад'
      : seconds < 86400 ? Math.floor(seconds / 3600) + ' ч назад'
      : formatDate(snapshot);
  }

  async function loadAuditLogs(silent) {
    try {
      const logs = await api(`/api/actions/audit?count=${AUDIT_RECORDS}`);
      state.auditLogs = Array.isArray(logs) ? logs : [];
      renderAuditLogs();
    } catch (e) {
      if (e.status === 401) return;
      if (!state.auditLogs.length) setHtml(el.auditTbody, messageRow(6, 'Не удалось загрузить журнал: ' + e.message, true));
      if (!silent) showToast('Не удалось загрузить журнал: ' + e.message, 'error');
    }
  }

  const TABLE_BODIES = [
    ['usersTbody', 8], ['appsTbody', 5], ['hostsTbody', 9], ['auditTbody', 6],
    ['colNativeSessionsTbody', 6], ['colNativeAppsTbody', 4], ['colNativeHostsTbody', 7]
  ];

  function showLoadingRows() {
    if (state.hasData) return;
    TABLE_BODIES.forEach(([id, cols]) => setHtml(el[id], messageRow(cols, 'Загрузка данных с брокера…')));
  }

  function showErrorRows(message) {
    TABLE_BODIES.forEach(([id, cols]) => {
      if (id !== 'auditTbody') setHtml(el[id], messageRow(cols, 'Не удалось загрузить данные: ' + message, true));
    });
  }

  function setStatus(kind, text) {
    const cls = kind === 'ok' ? 'is-ok' : kind === 'stale' ? 'is-stale' : kind === 'error' ? 'is-error' : '';
    [el.liveStatusPulse, el.footerPulse].forEach(node => {
      node.className = 'status-pulse' + (cls ? ' ' + cls : '');
    });
    setText(el.footerStatusText, text);
  }

  // ---------- 1C command line parsing ----------

  function extractV8iName(str) {
    if (!str) return '';
    const m = str.match(V8I_RE);
    if (!m) return '';
    // The character class allows spaces, so an unquoted "1cestart.exe base.v8i" is captured whole
    const cleaned = m[1].replace(/^.*\.exe\s+/i, '').replace(/^[\\\/]+/, '').trim();
    const parts = cleaned.split(/[\\\/]/);
    return parts[parts.length - 1].trim();
  }

  function extract1CDatabaseName(cmdLine) {
    if (!cmdLine) return '';

    const v8i = extractV8iName(cmdLine);
    if (v8i) return v8i;

    // /S "server\basename"
    const sMatch = cmdLine.match(/\/S\s+["']?[^"'\/\\]+[\\\/]([^"'\s]+)["']?/i);
    if (sMatch && sMatch[1]) return sMatch[1].replace(/["']/g, '').trim();

    // Ref="basename"
    const refMatch = cmdLine.match(/Ref\s*=\s*["']([^"']+)["']/i);
    if (refMatch && refMatch[1]) return refMatch[1].trim();

    // /IBName "basename"
    const ibMatch = cmdLine.match(/\/IBName\s+(?:"([^"]+)"|'([^']+)'|(\S+))/i);
    if (ibMatch) return (ibMatch[1] || ibMatch[2] || ibMatch[3] || '').trim();

    // /F "path\basename"
    const fMatch = cmdLine.match(/\/F\s+(?:"([^"]+)"|'([^']+)'|(\S+))/i);
    if (fMatch) {
      const fullPath = (fMatch[1] || fMatch[2] || fMatch[3] || '').trim();
      const parts = fullPath.replace(/[\\\/]+$/, '').split(/[\\\/]/);
      return parts[parts.length - 1].trim();
    }

    // /IBConnectionString File="path\basename"
    const fileMatch = cmdLine.match(/File\s*=\s*["']?([^"';]+)["']?/i);
    if (fileMatch && fileMatch[1]) {
      const parts = fileMatch[1].replace(/[\\\/]+$/, '').split(/[\\\/]/);
      return parts[parts.length - 1].trim();
    }

    return '';
  }

  function is1CRelated(str) {
    return !!str && ONE_C_RE.test(str);
  }

  function appV8i(app) {
    return extractV8iName(app.reqdCmdLine) || extractV8iName(app.displayName) || extractV8iName(app.alias);
  }

  function buildAppIndex(apps) {
    const byPool = new Map();
    const byPoolAndName = new Map();
    const byName = new Map();

    for (const app of apps) {
      const pool = lower(app.poolAlias);
      if (pool) {
        if (!byPool.has(pool)) byPool.set(pool, { apps: [], has1C: false });
        const entry = byPool.get(pool);
        entry.apps.push(app);
        if (is1CRelated(app.displayName) || is1CRelated(app.applicationPath)) entry.has1C = true;
      }
      for (const name of [app.alias, app.displayName]) {
        const key = lower(name);
        if (!key) continue;
        if (pool && !byPoolAndName.has(pool + '\n' + key)) byPoolAndName.set(pool + '\n' + key, app);
        if (!byName.has(key)) byName.set(key, app);
      }
    }
    return { byPool, byPoolAndName, byName };
  }

  function resolveSessionInfo(s, index) {
    let prog = (s.initialProgram || '').trim().replace(/^\|+/, '').trim();
    if (SYSTEM_PROGRAM_RE.test(prog)) prog = '';

    if (s.databaseName) {
      const dbName = s.databaseName;
      const observed = s.databaseObservedUtc ? ' · прочитано ' + formatDateTime(s.databaseObservedUtc, true) : '';
      return { dbName, appName: prog || dbName, cmd: dbName + observed, kind: /\.v8i$/i.test(dbName) ? 'v8i' : '1c' };
    }

    const v8iFromProg = extractV8iName(prog);
    if (v8iFromProg) return { dbName: v8iFromProg, appName: v8iFromProg, cmd: prog, kind: 'v8i' };

    const dbFromProg = extract1CDatabaseName(prog);
    if (dbFromProg) return { dbName: dbFromProg, appName: dbFromProg, cmd: prog, kind: '1c' };

    const pool = lower(s.poolAlias);
    if (s.oneCProcessDetected === false && index.byPool.get(pool)?.has1C) {
      return { dbName: '1С не запущена', appName: '', cmd: 'При последнем опросе в этом сеансе не было процесса 1С', kind: 'rdp' };
    }
    if (/^1c(?:v8[cst]?|estart)(?:\.exe)?$/i.test(prog)) {
      const apps = (index.byPool.get(pool)?.apps || []).filter(app =>
        is1CRelated(app.applicationPath) || is1CRelated(app.displayName) || appV8i(app));
      const bases = apps.map(app => appV8i(app) || extract1CDatabaseName(app.reqdCmdLine));
      if (bases.length && bases[0] && bases.every(name => lower(name) === lower(bases[0]))) {
        return { dbName: bases[0], appName: prog, cmd: 'По настройкам публикаций коллекции', kind: 'inferred' };
      }
      return { dbName: 'Не определена', appName: prog, cmd: 'Процесс ' + prog + ' не предоставил имя базы', kind: 'unknown' };
    }

    if (prog) {
      const key = prog.toLowerCase();
      const app = (pool && (index.byPoolAndName.get(pool + '\n' + key) ||
                            index.byPoolAndName.get(pool + '\n' + key.replace(/\.rdp$/, '')))) ||
                  index.byName.get(key);
      if (app) {
        const appName = app.displayName || app.alias || prog;
        const v8i = appV8i(app);
        if (v8i) return { dbName: v8i, appName, cmd: app.reqdCmdLine || '', kind: 'v8i' };
        const db = extract1CDatabaseName(app.reqdCmdLine);
        if (db) return { dbName: db, appName, cmd: app.reqdCmdLine || '', kind: '1c' };
        if (is1CRelated(app.displayName) || is1CRelated(app.applicationPath)) {
          return { dbName: 'Не определена', appName, cmd: 'В публикации нет имени базы', kind: 'unknown' };
        }
      }
    }

    const poolEntry = pool ? index.byPool.get(pool) : null;
    if (poolEntry) {
      if (poolEntry.apps.length === 1) {
        const single = poolEntry.apps[0];
        const database = appV8i(single) || extract1CDatabaseName(single.reqdCmdLine);
        if (database) return { dbName: database, appName: single.displayName || single.alias, cmd: 'По настройкам публикации коллекции', kind: 'inferred' };
      }
      if (poolEntry.has1C && s.state === 0) {
        return { dbName: 'Не определена', appName: '1С', cmd: `Клиент 1С · коллекция ${s.poolDisplayName || s.poolAlias || ''}`, kind: 'unknown' };
      }
    }

    const colName = s.poolDisplayName || s.poolAlias || '';
    return { dbName: RDP_LABEL, appName: RDP_LABEL, cmd: colName ? `Рабочий стол · коллекция ${colName}` : 'Удалённый рабочий стол', kind: 'rdp' };
  }

  // ---------- Derived data ----------

  function rebuildDerivedData() {
    const apps = [];
    const hostsByFqdn = new Map();
    state.collectionNames = new Map();

    for (const col of state.collections) {
      state.collectionNames.set(lower(col.alias), col.displayName || col.alias || '');
      // An application runs on every session host of its collection
      const appHosts = (col.hosts || []).slice().sort((a, b) => collator.compare(a.fqdn || a.name || '', b.fqdn || b.name || ''));
      for (const app of col.apps || []) {
        apps.push({ ...app, poolAlias: col.alias, poolDisplayName: col.displayName || col.alias, hosts: appHosts });
      }
      for (const host of col.hosts || []) {
        const key = lower(host.fqdn || host.name);
        if (key && !hostsByFqdn.has(key)) {
          hostsByFqdn.set(key, { ...host, poolAlias: host.poolAlias || col.alias });
        }
      }
    }

    state.allApps = apps;
    state.allHosts = Array.from(hostsByFqdn.values()).sort((a, b) => collator.compare(a.fqdn || a.name || '', b.fqdn || b.name || ''));

    const index = buildAppIndex(apps);
    state.sessionInfo = new Map();
    const usersByKey = new Map();

    for (const s of state.sessions) {
      const info = resolveSessionInfo(s, index);
      state.sessionInfo.set(s, info);

      const key = s.fullUserName || s.userName || '';
      let user = usersByKey.get(key);
      if (!user) {
        user = {
          key,
          username: s.userName || key,
          fullUserName: key,
          domain: s.userDomain || '',
          sessions: [],
          hosts: new Set(),
          collections: new Map(),
          dbs: new Map(),
          activeCount: 0,
          disconnectedCount: 0,
          earliestTime: 0,
          earliestCreateTime: null,
          haystack: ''
        };
        usersByKey.set(key, user);
      }

      user.sessions.push(s);
      if (s.hostFqdn) user.hosts.add(s.hostFqdn);
      if (s.poolAlias || s.poolDisplayName) {
        user.collections.set(s.poolAlias || s.poolDisplayName, s.poolDisplayName || s.poolAlias);
      }
      if (!user.dbs.has(info.dbName)) user.dbs.set(info.dbName, info.kind);
      if (s.state === 0) user.activeCount++; else user.disconnectedCount++;

      const created = timeValue(s.createTime);
      if (created && (!user.earliestTime || created < user.earliestTime)) {
        user.earliestTime = created;
        user.earliestCreateTime = s.createTime;
      }
    }

    for (const user of usersByKey.values()) {
      user.haystack = [
        user.fullUserName, user.username,
        ...user.hosts, ...user.collections.values(), ...user.dbs.keys(),
        ...user.sessions.map(s => s.clientName || '')
      ].join('\n').toLowerCase();
    }

    state.usersByKey = usersByKey;
    state.users = Array.from(usersByKey.values());

    for (const key of state.expandedUsers) {
      if (!usersByKey.has(key)) state.expandedUsers.delete(key);
    }
    const validAppKeys = new Set(apps.map(a => `${a.poolAlias || ''}|${a.alias || a.name || ''}`));
    for (const key of state.expandedApps) {
      if (!validAppKeys.has(key)) state.expandedApps.delete(key);
    }
  }

  // ---------- Rendering: common fragments ----------

  function liveSession(s) {
    return s.sessionSource !== 'broker' && s.sessionSource !== 'cached';
  }

  function sessionStateBadge(s) {
    if (!liveSession(s)) {
      const source = s.sessionSource === 'broker' ? 'По брокеру' : 'Из кэша';
      const status = s.state === 0 ? 'Активен' : s.state === 4 || s.state === 1 ? 'Отключён' : 'Неизвестно';
      return '<span class="badge badge-observed" title="' + source + ' · ' + status + '">' + source + ' · ' + status + '</span>';
    }
    if (s.state === 0) return '<span class="badge badge-active"><span class="badge-dot"></span>Активен</span>';
    const label = (s.state === 4 || s.state === 1) ? 'Отключён' : 'Неизвестно';
    return `<span class="badge badge-disconnected"><span class="badge-dot"></span>${escapeHtml(label)}</span>`;
  }

  function dbBadge(name, kind, query, title) {
    const cls = { v8i: 'badge-v8i', '1c': 'badge-db', inferred: 'badge-inferred', unknown: 'badge-unknown' }[kind] || 'badge-rdp';
    return `<span class="badge ${cls}" data-match-val="${escapeHtml(name)}" title="${escapeHtml(title || name)}">${highlightText(name, query)}</span>`;
  }

  function hostBadge(host, query) {
    if (!host) return '<span class="muted">—</span>';
    return `<button type="button" class="badge badge-host" data-action="open-host" data-host="${escapeHtml(host)}" data-match-val="${escapeHtml(host)}" title="Перейти к серверу ${escapeHtml(host)} в раздел серверов">${highlightText(host, query)}</button>`;
  }

  function poolBadge(alias, displayName, query) {
    const name = displayName || alias || '';
    if (!name) return '<span class="muted">—</span>';
    const known = alias && state.collectionNames.has(lower(alias));
    if (!known) return `<span class="badge badge-pool" data-match-val="${escapeHtml(name)}">${highlightText(name, query)}</span>`;
    return `<button type="button" class="badge badge-pool" data-action="open-collection" data-alias="${escapeHtml(alias)}" data-match-val="${escapeHtml(name)}" title="Открыть коллекцию ${escapeHtml(name)}">${highlightText(name, query)}</button>`;
  }

  function groupBadges(groups, query) {
    if (!groups || !groups.length) return '<span class="muted">—</span>';
    return '<div class="cell-wrap">' + groups.map(g =>
      `<span class="badge badge-group" data-match-val="${escapeHtml(g)}" title="${escapeHtml(g)}">${highlightText(g, query)}</span>`).join('') + '</div>';
  }

  function sessionActionButtons(s) {
    if (!liveSession(s)) return '<span class="muted">Только просмотр</span>';
    const host = escapeHtml(s.hostFqdn);
    const user = escapeHtml(s.fullUserName || s.userName);
    return `<div class="action-group">
      <button type="button" class="btn btn-xs btn-row is-danger" data-action="logoff-session" data-host="${host}" data-sid="${escapeHtml(s.sessionId)}" data-user="${user}" title="Завершить сеанс #${escapeHtml(s.sessionId)} на ${host}">Завершить</button>
      <button type="button" class="btn btn-xs btn-row is-warn" data-action="clear-cache" data-host="${host}" data-user="${user}" title="Очистить кэш 1С пользователя на ${host}">Кэш 1С</button>
      <button type="button" class="btn btn-xs btn-row is-profile" data-action="delete-profile" data-host="${host}" data-user="${user}" title="Удалить профиль пользователя на ${host}">Профиль</button>
    </div>`;
  }

  function splitWinPath(path) {
    const cut = Math.max(path.lastIndexOf('\\'), path.lastIndexOf('/'));
    return cut >= 0 ? { name: path.slice(cut + 1), dir: path.slice(0, cut) } : { name: path, dir: '' };
  }

  // The launch string is shown as labelled parts: program, mode, base list, base, script, other switches
  function formatAppCommandLine(app, query) {
    const cmd = app.reqdCmdLine || '';
    const path = app.applicationPath || '';
    if (!cmd && !path) return '<span class="muted">—</span>';

    let rest = cmd;
    const take = re => {
      const m = rest.match(re);
      if (m) rest = rest.replace(m[0], ' ');
      return m ? (m[1] || m[2] || m[3] || '').trim() : '';
    };
    const ibName = take(/\/ibname\s+(?:"([^"]+)"|(\S+))/i);
    const script = take(/-file\s+(?:"([^"]+)"|(\S+))/i);
    const v8iPath = take(/"([^"]+\.v8i)"|((?:\\\\|[A-Za-z]:\\)[^"\/]*?\.v8i)|(\S+\.v8i)/i);
    const mode = take(/(?:^|\s)(ENTERPRISE|DESIGNER|CREATEINFOBASE)(?=\s|$)/i);
    const other = rest.replace(/\s+/g, ' ').trim();

    const dim = text => text ? `<span class="cmd-dir">${highlightText(text, query)}</span>` : '';
    const row = (label, html) => `<dt>${label}</dt><dd>${html}</dd>`;
    const rows = [];
    const head = [];

    if (path) {
      const p = splitWinPath(path);
      const exe = `<span class="cmd-exe">${highlightText(p.name, query)}</span>`;
      head.push(exe);
      rows.push(row('Программа', exe + dim(p.dir)));
    }
    if (mode) {
      const modeNames = { ENTERPRISE: 'Предприятие', DESIGNER: 'Конфигуратор', CREATEINFOBASE: 'Создание базы' };
      const modeName = modeNames[mode.toUpperCase()];
      head.push(`<span class="cmd-mode">${modeName}</span>`);
      rows.push(row('Режим', modeName));
    }
    if (v8iPath) {
      const p = splitWinPath(v8iPath);
      const badge = dbBadge(p.name, 'v8i', query, 'Файл списка баз 1С');
      head.push(badge);
      rows.push(row('Список баз', badge + dim(p.dir)));
    }
    if (ibName) {
      const badge = `<span class="badge badge-ibname" title="Имя информационной базы" data-match-val="${escapeHtml(ibName)}">${highlightText(ibName, query)}</span>`;
      head.push(badge);
      rows.push(row('База', badge));
    }
    if (script) {
      const p = splitWinPath(script);
      head.push(`<span class="cmd-script" title="Скрипт">${highlightText(p.name, query)}</span>`);
      rows.push(row('Скрипт', `<span class="cmd-exe">${highlightText(p.name, query)}</span>${dim(p.dir)}`));
    }
    if (other) rows.push(row('Ключи', `<span class="cmd-switch">${highlightText(other, query)}</span>`));

    const full = [path, cmd].filter(Boolean).join(' ');
    rows.push(row('Целиком', `<span class="cmd-switch">${highlightText(full, query)}</span>`));

    // Collapsed: one line with the main parts and one clipped line of switches; the full breakdown opens on click
    const key = `${app.poolAlias || ''}|${app.alias || ''}`;
    const keys = other ? `<span class="cmd-keys" title="${escapeHtml(other)}">${highlightText(other, query)}</span>` : '';
    return `<details class="cmd" data-app-key="${escapeHtml(key)}"${state.expandedApps.has(key) ? ' open' : ''}>
      <summary title="Показать или скрыть разбор строки запуска"><span class="cmd-head">${head.join('')}</span>${keys}</summary>
      <dl class="cmd-grid">${rows.join('')}</dl>
    </details>`;
  }

  function hostStatusBadge(host) {
    const labels = { broker: 'Сеансы от брокера', cached: 'Сеансы из кэша', unread: 'WTS не прочитан' };
    const label = labels[host.sessionSource];
    if (label) return '<span class="badge badge-observed">' + label + '</span>';
    return host.isOnline
      ? '<span class="badge badge-ok"><span class="badge-dot"></span>В сети</span>'
      : '<span class="badge badge-fail"><span class="badge-dot"></span>Недоступен</span>';
  }

  function fillSelect(select, options, fallbackValue) {
    const previous = select.value;
    const html = options.map(o => `<option value="${escapeHtml(o.value)}">${escapeHtml(o.label)}</option>`).join('');
    if (renderedHtml.get(select) === html) return;
    select.innerHTML = html;
    renderedHtml.set(select, html);
    const wanted = options.some(o => o.value === previous) ? previous : fallbackValue;
    if (wanted !== undefined) select.value = wanted;
  }

  // ---------- Rendering ----------

  function renderAll() {
    renderSummary();
    renderSidebarCollections();
    updateCollectionSelects();
    renderActiveDataTab();
  }

  function renderActiveDataTab() {
    switch (state.activeTab) {
      case 'tabUsers': renderUsersTable(); break;
      case 'tabApps': renderApps(); break;
      case 'tabHosts': renderHosts(); break;
      case 'tabCollectionNative': renderCollectionNativeView(); break;
    }
  }

  function renderSummary() {
    const sum = state.summary || {};
    const multi = state.users.filter(u => u.sessions.length > 1).length;

    setText(el.metricTotalSessions, sum.totalSessions ?? state.sessions.length);
    setText(el.metricSessionsSub, `Активные: ${sum.activeSessions ?? 0} · Отключённые: ${sum.disconnectedSessions ?? 0}`);
    setText(el.metricUniqueUsers, state.users.length);
    setText(el.metricMultiSessionsSub, `С несколькими сеансами: ${multi}`);
    setText(el.metricTotalCollections, sum.totalCollections ?? state.collections.length);
    setText(el.metricTotalApps, sum.totalApps ?? state.allApps.length);
    const hostCount = sum.totalHosts ?? state.allHosts.length;
    setText(el.metricTotalHosts, hostCount);
    const status = sum.status || {};
    el.metricHostsSub.classList.toggle('is-partial', status.structureVerified !== false && sum.onlineHosts < hostCount);
    const hostReadLabel = status.structureVerified === false
      ? (hostCount ? 'Список из кэша' : 'Ожидаем список')
      : hostCount && sum.onlineHosts != null
        ? 'Сеансы прочитаны: ' + sum.onlineHosts + ' из ' + hostCount
        : (hostCount ? 'Нет данных об опросе' : 'Серверы не найдены');
    setText(el.metricHostsSub, hostReadLabel);
    el.metricHostsSub.title = hostReadLabel;

    setNavBadge(el.badgeNavUsers, state.users.length);
    setNavBadge(el.badgeNavApps, state.allApps.length);
    setNavBadge(el.badgeNavHosts, state.allHosts.length);

    // Sessions come straight from the session hosts; the farm structure is read from the broker
    // only at sign-in and on «Обновить», so its age alone does not make the data stale
    const phase = status.sessionsRefreshing ? 'Читаем сеансы'
      : status.databasesRefreshing ? 'Читаем базы 1С'
      : status.structureLoading ? 'Читаем структуру' : '';
    el.refreshTrack.hidden = !phase;
    setText(el.usersRefreshStatus, phase ? phase + '…' : '');
    const sessionsUtc = status.sessionsUtc || sum.lastRefreshUtc;
    const snapshot = parseDate(sessionsUtc, true);
    const isManualOnly = Boolean((state.env && state.env.manualRefreshOnly) || status.manualRefreshOnly);
    const staleAfterMs = isManualOnly ? 900 * 1000 : Math.max((state.refreshSeconds || 30) * 4, 120) * 1000;
    const isStale = !snapshot || Date.now() - snapshot.getTime() > staleAfterMs;
    const hostsFailed = status.hostsFailed || 0;
    const structureError = status.structureError || '';

    const isCached = status.sessionsFromDisk;
    setText(el.metricCacheState, phase || (!snapshot ? 'Нет данных'
      : isCached ? 'Из кэша'
      : isStale ? 'Устарели'
      : (structureError || hostsFailed) ? 'С ошибками' : 'Актуальны'));
    el.metricCacheState.className = 'metric-value is-text ' + (phase || isCached || isStale || structureError || hostsFailed ? 'is-stale' : 'is-ok');
    el.metricCacheState.classList.toggle('is-refreshing', Boolean(phase));
    el.metricCacheState.title = isManualOnly
      ? 'Ферма опрашивается при входе и по кнопке «Обновить»'
      : '';

    const sessionLabel = snapshot
      ? (isCached ? 'Сеансы из кэша: ' : 'Сеансы: ') + shortTime(snapshot, sessionsUtc)
      : 'Сеансы ещё не загружены';
    setText(el.metricLastRefresh, sessionLabel);
    el.metricLastRefresh.title = [
      sessionLabel,
      hostsFailed ? 'Серверов без прямого чтения сеансов: ' + hostsFailed + ' из ' + (status.hostsTotal || 0) : ''
    ].filter(Boolean).join('\n');

    const structure = parseDate(status.structureUtc, true);
    const structureText = status.structureLoading ? 'Обновляем список серверов…'
      : status.structureVerified && structure ? 'Список серверов: ' + shortTime(structure, status.structureUtc)
      : structure ? 'Список серверов из кэша' : 'Список серверов не получен';
    setText(el.metricStructure, structureText);
    el.metricStructure.title = [
      structure ? 'Структура фермы прочитана с брокера ' + formatDateTime(status.structureUtc, true) : '',
      status.structureSource ? 'Источник: ' + status.structureSource : '',
      structureError ? 'Ошибка: ' + structureError : '',
      'Структура фермы перечитывается при входе в сервис и по кнопке «Обновить»'
    ].filter(Boolean).join('\n');

    const target = state.env ? (state.env.displayTarget || state.env.brokerFqdn || '') : '';
    const prefix = target ? `Брокер ${target} · ` : '';
    const autoRefreshText = isManualOnly
      ? 'ручной режим опроса (по кнопке «Обновить»)'
      : (state.refreshSeconds > 0
          ? `автообновление каждые ${state.refreshSeconds} с`
          : 'автообновление выключено');
    const activeErrors = status.activeErrors || 0;
    el.btnErrorJournal.hidden = false;
    el.btnErrorJournal.classList.toggle('has-errors', activeErrors > 0);
    el.errorJournalCount.hidden = activeErrors === 0;
    setText(el.errorJournalCount, String(activeErrors));
    if (el.errorsModal.classList.contains('open')) loadErrorJournal();

    // The error text itself lives in the journal: the status bar only says what is wrong
    if (phase) {
      setStatus('ok', prefix + phase.toLowerCase() + '…');
    } else if (structureError) {
      setStatus('stale', prefix + 'не удалось прочитать структуру фермы. Подробности в журнале ошибок');
    } else if (!snapshot) {
      setStatus('stale', prefix + 'нет данных о сеансах');
    } else if (isCached || isStale) {
      setStatus('stale', prefix + 'показан последний сохранённый список сеансов');
    } else if (hostsFailed) {
      setStatus('stale', `${prefix}серверов без прямого чтения WTS: ${hostsFailed} из ${status.hostsTotal || 0}`);
    } else {
      setStatus('ok', `${prefix}${autoRefreshText}`);
    }
  }

  async function loadErrorJournal() {
    let items;
    try {
      items = await api('/api/sessions/errors');
    } catch (e) {
      setHtml(el.errorJournalList, `<div class="error-journal-empty is-error">Не удалось получить журнал ошибок: ${escapeHtml(e.message)}</div>`);
      return;
    }

    if (!items || !items.length) {
      setHtml(el.errorJournalList, '<div class="error-journal-empty">В журнале нет записей.</div>');
      return;
    }

    setHtml(el.errorJournalList, items.map(e => {
      const resolved = !!e.resolvedUtc;
      const when = e.count > 1
        ? `с ${formatDateTime(e.firstUtc, true)} по ${formatDateTime(e.lastUtc, true)}, повторов: ${e.count}`
        : formatDateTime(e.lastUtc, true);
      return `<article class="error-entry${resolved ? ' is-resolved' : ''}">
        <header class="error-entry-head">
          <span class="error-entry-state">${resolved ? 'Исправлено ' + escapeHtml(formatDateTime(e.resolvedUtc, true)) : 'Активна'}</span>
          <strong>${escapeHtml(e.area)}</strong>
          <code>${escapeHtml(e.target)}</code>
          <time class="error-entry-time" datetime="${escapeHtml(e.lastUtc)}">${escapeHtml(when)}</time>
        </header>
        <div class="error-entry-message">${escapeHtml(e.message)}</div>
        ${resolved ? '' : `<details class="error-entry-hint"><summary>Диагностика</summary><p>${escapeHtml(e.hint)}</p></details>`}
      </article>`;
    }).join(''));
  }

  // After sign-in or «Обновить» the broker is read in the background (up to a couple of minutes);
  // the page picks up the new structure by itself instead of polling the service all the time
  function scheduleStructurePoll(summary) {
    clearTimeout(state.structurePollTimer);
    const status = summary && summary.status;
    if (!status || !(status.structureRefreshing || status.databasesRefreshing)) {
      state.structurePollStarted = 0;
      return;
    }
    if (!state.structurePollStarted) state.structurePollStarted = Date.now();
    if (Date.now() - state.structurePollStarted > 10 * 60 * 1000) return;
    state.structurePollTimer = setTimeout(() => refreshAll({ silent: true }), status.sessionsRefreshing || status.databasesRefreshing ? 2000 : 5000);
  }

  function shortTime(date, raw) {
    if (!date) return '—';
    return date.toDateString() === new Date().toDateString()
      ? `${pad2(date.getHours())}:${pad2(date.getMinutes())}:${pad2(date.getSeconds())}`
      : formatDate(raw, true);
  }

  function setNavBadge(node, count) {
    setText(node, count);
    node.classList.toggle('is-zero', !count);
  }

  function renderSidebarCollections() {
    if (!state.collections.length) {
      setHtml(el.sidebarCollectionsList, '<div class="sidebar-empty">Коллекции не найдены</div>');
      return;
    }

    const activeByPool = new Map();
    for (const s of state.sessions) {
      const key = lower(s.poolAlias);
      activeByPool.set(key, (activeByPool.get(key) || 0) + 1);
    }

    const items = state.collections.slice().sort((a, b) => collator.compare(a.displayName || a.alias || '', b.displayName || b.alias || ''));
    setHtml(el.sidebarCollectionsList, items.map(col => {
      const count = activeByPool.get(lower(col.alias)) || 0;
      const isActive = state.activeTab === 'tabCollectionNative' && equalsIgnoreCase(state.selectedCollectionAlias, col.alias);
      const name = col.displayName || col.alias || '';
      return `<button type="button" class="nav-item${isActive ? ' active' : ''}" data-action="open-collection" data-alias="${escapeHtml(col.alias)}" title="${escapeHtml(name)}">
        <span class="nav-item-left"><span>${escapeHtml(name)}</span></span>
        <span class="nav-badge${count ? '' : ' is-zero'}" title="Сеансов в коллекции">${count}</span>
      </button>`;
    }).join(''));
  }

  function updateCollectionSelects() {
    const options = state.collections
      .map(c => ({ value: String(c.alias || ''), label: c.displayName || c.alias || '' }))
      .sort((a, b) => collator.compare(a.label, b.label));
    const withAll = [{ value: 'ALL', label: 'Все коллекции' }, ...options];

    fillSelect(el.userCollectionFilter, withAll, 'ALL');
    fillSelect(el.appCollectionFilter, withAll, 'ALL');
    fillSelect(el.colNativeQuickSelect, options, state.selectedCollectionAlias || undefined);
    if (state.selectedCollectionAlias) el.colNativeQuickSelect.value = state.selectedCollectionAlias;
  }

  const USER_SORT = {
    username: u => u.username,
    sessionCount: u => u.sessions.length,
    db: u => Array.from(u.dbs.keys()).join(' '),
    hosts: u => Array.from(u.hosts).join(' '),
    collections: u => Array.from(u.collections.values()).join(' '),
    state: u => u.activeCount * 1000 - u.disconnectedCount,
    time: u => u.earliestTime
  };

  function renderUsersTable() {
    if (!state.hasData) return;

    const query = el.userSearchInput.value.trim();
    const needle = query.toLowerCase();
    const colFilter = el.userCollectionFilter.value || 'ALL';
    const stateFilter = el.userStateFilter.value || 'ALL';

    let users = state.users.filter(u => {
      if (needle && !u.haystack.includes(needle)) return false;
      if (colFilter !== 'ALL' && !u.sessions.some(s => equalsIgnoreCase(s.poolAlias, colFilter))) return false;
      if (stateFilter === 'ACTIVE' && u.activeCount === 0) return false;
      if (stateFilter === 'DISCONNECTED' && u.disconnectedCount === 0) return false;
      if (stateFilter === 'MULTI' && u.sessions.length < 2) return false;
      return true;
    });
    users = sortRows(users, 'users', USER_SORT);

    setText(el.usersShownCount, users.length);
    setText(el.userSessionsShownCount, users.reduce((n, u) => n + u.sessions.length, 0));

    if (!users.length) {
      const status = state.summary?.status;
      const emptyLabel = status?.sessionsUtc ? 'Сеансов нет'
        : status?.structureRefreshing ? 'Ждём данные фермы…' : 'Данные о сеансах недоступны';
      setHtml(el.usersTbody, messageRow(8, state.users.length ? 'Нет пользователей по заданному фильтру' : emptyLabel));
      return;
    }

    setHtml(el.usersTbody, users.map(u => userRowHtml(u, query)).join(''));
  }

  function userRowHtml(u, query) {
    const expanded = state.expandedUsers.has(u.key);
    const key = escapeHtml(u.key);
    const hosts = Array.from(u.hosts);

    // Align each session’s database, server, collection and state across columns.
    const lines = cell => `<div class="cell-lines">${u.sessions.map(s => `<div>${cell(s)}</div>`).join('')}</div>`;
    const sessionDb = s => {
      const info = state.sessionInfo.get(s) || { dbName: RDP_LABEL, kind: 'rdp', cmd: '' };
      return dbBadge(info.dbName, info.kind, query, info.cmd);
    };

    const allLive = u.sessions.every(liveSession);
    const profileButton = hosts.length
      ? `<button type="button" class="btn btn-xs btn-row is-profile" data-action="delete-profile-user" data-user="${key}" title="${hosts.length === 1 ? `Удалить профиль пользователя на ${escapeHtml(hosts[0])}` : `Удалить профили пользователя на всех его серверах (${hosts.length})`}">Профиль</button>`
      : '';

    let html = `<tr class="user-row${expanded ? ' expanded' : ''}" data-action="toggle-user" data-user="${key}">
      <td>
        <div class="user-cell">
          <button type="button" class="expand-icon" data-action="toggle-user" data-user="${key}" aria-expanded="${expanded}" aria-label="Показать сеансы">▶</button>
          <div>
            <div class="cell-main" data-match-val="${escapeHtml(u.username)}" title="${escapeHtml(u.username)}">${highlightText(u.username, query)}</div>
            ${u.domain ? `<div class="cell-sub">${escapeHtml(u.domain)}</div>` : ''}
          </div>
        </div>
      </td>
      <td class="num">${u.sessions.length}</td>
      <td>${lines(sessionDb)}</td>
      <td>${lines(s => hostBadge(s.hostFqdn || s.hostName || '', query))}</td>
      <td>${lines(s => poolBadge(s.poolAlias, s.poolDisplayName, query))}</td>
      <td>${lines(sessionStateBadge)}</td>
      <td class="num">${formatDate(u.earliestCreateTime)}</td>
      <td class="col-actions">
        ${allLive ? `<div class="action-group">
          <button type="button" class="btn btn-xs btn-row is-danger" data-action="logoff-user" data-user="${key}" title="Завершить все сеансы пользователя">Завершить</button>
          <button type="button" class="btn btn-xs btn-row is-warn" data-action="clear-cache-user" data-user="${key}" title="Очистить кэш 1С на всех серверах пользователя">Кэш 1С</button>
          ${profileButton}
</div>` : '<span class="muted">Действия в деталях</span>'}
      </td>
    </tr>`;

    if (expanded) {
      const rows = u.sessions.map(s => {
        const info = state.sessionInfo.get(s) || { dbName: RDP_LABEL, kind: 'rdp', cmd: '' };
        const client = [s.clientName, s.clientIp].filter(Boolean).map(value =>
          '<span title="' + escapeHtml(value) + '">' + escapeHtml(value) + '</span>').join('');
        return `<tr>
          <td>${hostBadge(s.hostFqdn || s.hostName || '', query)}</td>
          <td class="num">#${escapeHtml(s.sessionId)}</td>
          <td>${poolBadge(s.poolAlias, s.poolDisplayName, query)}</td>
          <td>${dbBadge(info.dbName, info.kind, query, info.cmd)}</td>
          <td>${sessionStateBadge(s)}</td>
          <td class="num">${formatDate(s.createTime)}</td>
          <td class="mono session-client">${client || '<span class="muted">—</span>'}</td>
          <td class="col-actions">${sessionActionButtons(s)}</td>
        </tr>`;
      }).join('');

      html += `<tr class="user-detail-row"><td colspan="8">
        <div class="user-detail-wrapper">
          <div class="sub-table-header">Сеансы пользователя ${escapeHtml(u.fullUserName)}: ${u.sessions.length}</div>
          <table class="sub-data-table">
            <thead><tr><th>Сервер</th><th>ID сеанса</th><th>Коллекция</th><th>База 1С / программа</th><th>Состояние</th><th>Вход</th><th class="session-client">Клиент</th><th class="col-actions">Действия</th></tr></thead>
            <tbody>${rows}</tbody>
          </table>
        </div>
      </td></tr>`;
    }
    return html;
  }

  const APP_SORT = {
    name: a => a.displayName || a.alias,
    alias: a => a.alias,
    collection: a => a.poolDisplayName || a.poolAlias,
    hosts: a => (a.hosts || []).map(h => h.fqdn || h.name || '').join(' '),
    cmd: a => a.reqdCmdLine || '',
    groups: a => (a.allowedGroups || []).join(' ')
  };

  function appHaystack(a) {
    return [a.displayName, a.alias, a.reqdCmdLine, a.applicationPath, a.poolDisplayName, a.poolAlias, ...(a.allowedGroups || []),
      ...(a.hosts || []).map(h => h.fqdn || h.name)]
      .filter(Boolean).join('\n').toLowerCase();
  }

  // Collapsed row: at most two lines of two names; the rest appears when the row is opened
  const APP_HOSTS_COLLAPSED = 4;

  function appHostsCell(a, query) {
    const hosts = a.hosts || [];
    if (!hosts.length) return '<span class="muted">—</span>';

    const shown = hosts.length > APP_HOSTS_COLLAPSED ? APP_HOSTS_COLLAPSED - 1 : hosts.length;
    const names = hosts.map((h, i) => {
      const full = h.fqdn || h.name || '';
      // The domain suffix is the same for the whole farm; an IP address is kept whole
      const short = /^[\d.]+$/.test(full) ? full : full.split('.')[0];
      const cls = `app-host mono${i >= shown ? ' is-extra' : ''}${h.isOnline ? '' : ' is-offline'}`;
      const hint = h.isOnline ? full : `${full}: недоступен`;
      return `<span class="${cls}" title="${escapeHtml(hint)}">${highlightText(short, query)}</span>`;
    }).join('');
    const more = hosts.length > shown
      ? `<span class="app-host-more" title="Всего серверов: ${hosts.length}. Нажмите на строку, чтобы показать все">ещё ${hosts.length - shown}</span>`
      : '';
    return `<div class="app-hosts">${names}${more}</div>`;
  }

  function appNameCell(a, query) {
    const name = a.displayName || a.alias || '';
    return `<div class="cell-main" data-match-val="${escapeHtml(name)}">${highlightText(name, query)}</div>`;
  }

  function renderApps() {
    if (!state.hasData) return;

    const query = el.appSearch.value.trim();
    const needle = query.toLowerCase();
    const colFilter = el.appCollectionFilter.value || 'ALL';
    const cmdFilter = el.appCmdFilter.value || 'ALL';

    let apps = state.allApps.filter(a => {
      if (colFilter !== 'ALL' && !equalsIgnoreCase(a.poolAlias, colFilter)) return false;
      if (cmdFilter === 'WITH_CMD' && !(a.reqdCmdLine || '').trim()) return false;
      if (cmdFilter === 'ONES_ONLY' && !/enterprise|\.v8i|1cestart|1cv8|\/ibname/i.test(`${a.reqdCmdLine || ''} ${a.applicationPath || ''}`)) return false;
      return !needle || appHaystack(a).includes(needle);
    });
    apps = sortRows(apps, 'apps', APP_SORT);

    setText(el.appsShownCount, apps.length);
    setText(el.appsTotalCount, state.allApps.length);

    if (!apps.length) {
      setHtml(el.appsTbody, messageRow(5, state.allApps.length ? 'Нет приложений по заданному фильтру' : 'Опубликованных приложений нет'));
      return;
    }

    setHtml(el.appsTbody, apps.map(a => `<tr${a.reqdCmdLine || a.applicationPath ? ' class="app-row" data-action="toggle-app"' : ''}>
      <td>${appNameCell(a, query)}<div class="cell-sub mono">${highlightText(a.alias || '', query)}</div></td>
      <td>${poolBadge(a.poolAlias, a.poolDisplayName, query)}</td>
      <td>${appHostsCell(a, query)}</td>
      <td>${formatAppCommandLine(a, query)}</td>
      <td>${groupBadges(a.allowedGroups, query)}</td>
    </tr>`).join(''));
  }

  const HOST_SORT = {
    fqdn: h => h.fqdn || h.name,
    name: h => h.fqdn || h.name,
    collection: h => state.collectionNames.get(lower(h.poolAlias)) || h.poolAlias,
    active: h => h.activeSessionsCount || 0,
    sessions: h => h.activeSessionsCount || 0,
    disconnected: h => h.disconnectedSessionsCount || 0,
    total: h => h.totalSessionsCount || 0,
    status: h => (h.isOnline ? 1 : 0),
    uptime: h => {
      const boot = timeValue(h.lastBootUtc, true);
      return boot ? Date.now() - boot : -1;
    },
    disks: h => (h.disks || []).reduce((max, d) => Math.max(max, Number(d.usedPercent) || 0), -1)
  };

  const NO_METRICS = '<span class="muted" title="Нет данных: сервер не ответил на запрос WMI">—</span>';
  const DISK_WARN_PERCENT = 80;
  const DISK_CRIT_PERCENT = 90;
  const GIB = 1024 ** 3;

  function uptimeCell(host) {
    const boot = parseDate(host.lastBootUtc, true);
    if (!boot) return NO_METRICS;

    const minutes = Math.max(0, Math.floor((Date.now() - boot.getTime()) / 60000));
    const days = Math.floor(minutes / 1440);
    const hours = Math.floor((minutes % 1440) / 60);
    const text = days ? `${days} д ${hours} ч` : hours ? `${hours} ч ${minutes % 60} мин` : `${minutes} мин`;
    return `<span class="num" title="Загружен ${formatDateTime(host.lastBootUtc, true)}">${text}</span>`;
  }

  // Both numbers of a pair share the unit of the larger one: "155 / 200 ГБ"
  function sizeUnit(bytes) {
    return bytes >= 1024 * GIB ? { div: 1024 * GIB, label: 'ТБ' } : { div: GIB, label: 'ГБ' };
  }

  function sizeNumber(bytes, unit) {
    const value = bytes / unit.div;
    return (value >= 100 ? Math.round(value) : Math.round(value * 10) / 10).toLocaleString('ru-RU');
  }

  function disksCell(host) {
    const disks = host.disks || [];
    if (!disks.length) return NO_METRICS;

    return `<div class="disk-list">${disks.map(d => {
      const size = Number(d.sizeBytes) || 0;
      const free = Number(d.freeBytes) || 0;
      const used = Math.max(0, size - free);
      const percent = Math.min(100, Math.max(0, Number(d.usedPercent) || 0));
      const shown = Math.round(percent);
      const unit = sizeUnit(size);
      const freeUnit = sizeUnit(free);
      const name = escapeHtml(d.name || '');
      const level = percent >= DISK_CRIT_PERCENT ? ' is-crit' : percent >= DISK_WARN_PERCENT ? ' is-warn' : '';
      const hint = `Диск ${name} занято ${sizeNumber(used, unit)} из ${sizeNumber(size, unit)} ${unit.label}, свободно ${sizeNumber(free, freeUnit)} ${freeUnit.label}`;
      return `<div class="disk${level}" title="${hint}">
        <span class="disk-name mono">${name}</span>
        <progress class="disk-bar" value="${percent}" max="100" aria-label="Диск ${name} занято ${shown}%"></progress>
        <span class="disk-pct num">${shown}%</span>
        <span class="disk-size num">${sizeNumber(used, unit)} / ${sizeNumber(size, unit)} ${unit.label}</span>
      </div>`;
    }).join('')}</div>`;
  }

  function hostActionButtons(host) {
    const name = escapeHtml(host.fqdn || host.name);
    const total = host.totalSessionsCount || 0;
    const active = host.activeSessionsCount || 0;
    return `<div class="action-btn-group">` +
      `<button type="button" class="btn btn-xs btn-row is-neutral" data-action="view-profiles" data-host="${name}" title="Профили пользователей на ${name}">Профили</button>` +
      `<button type="button" class="btn btn-xs btn-row is-danger" data-action="restart-host" data-host="${name}" data-sessions="${total}" data-active="${active}" title="Перезагрузить сервер ${name} (требуется подтверждение паролем)">Рестарт</button>` +
      `</div>`;
  }

  function profilesButton(host) {
    return hostActionButtons(host);
  }

  function renderHosts() {
    if (!state.hasData) return;

    const query = el.hostSearch.value.trim();
    const needle = query.toLowerCase();

    let hosts = state.allHosts.filter(h => {
      if (!needle) return true;
      const colName = state.collectionNames.get(lower(h.poolAlias)) || '';
      return [h.fqdn, h.name, h.netbios, h.poolAlias, colName].filter(Boolean).join('\n').toLowerCase().includes(needle);
    });
    hosts = sortRows(hosts, 'hosts', HOST_SORT);

    setText(el.hostsShownCount, hosts.length);

    if (!hosts.length) {
      setHtml(el.hostsTbody, messageRow(9, state.allHosts.length ? 'Нет серверов по заданному фильтру' : 'Серверы не найдены'));
      return;
    }

    setHtml(el.hostsTbody, hosts.map(h => {
      const name = h.fqdn || h.name || '';
      return `<tr>
        <td><span class="cell-main mono" data-match-val="${escapeHtml(name)}">${highlightText(name, query)}</span></td>
        <td>${poolBadge(h.poolAlias, state.collectionNames.get(lower(h.poolAlias)), query)}</td>
        <td class="num">${h.activeSessionsCount || 0}</td>
        <td class="num">${h.disconnectedSessionsCount || 0}</td>
        <td class="num">${h.totalSessionsCount || 0}</td>
        <td>${uptimeCell(h)}</td>
        <td>${disksCell(h)}</td>
        <td>${hostStatusBadge(h)}</td>
        <td class="col-actions">${profilesButton(h)}</td>
      </tr>`;
    }).join(''));
  }

  // ---------- Collection view ----------

  function findCollection(alias) {
    return state.collections.find(c => equalsIgnoreCase(c.alias, alias)) || null;
  }

  function renderCollectionNativeView() {
    const col = findCollection(state.selectedCollectionAlias);
    if (!col) {
      setText(el.colNativeTitle, state.selectedCollectionAlias || '—');
      setHtml(el.colNativeSessionsTbody, messageRow(6, 'Коллекция не найдена в текущем снимке брокера'));
      setHtml(el.colNativeAppsTbody, messageRow(4, 'Коллекция не найдена в текущем снимке брокера'));
      setHtml(el.colNativeHostsTbody, messageRow(7, 'Коллекция не найдена в текущем снимке брокера'));
      return;
    }

    const apps = state.allApps.filter(a => equalsIgnoreCase(a.poolAlias, col.alias));
    const hosts = col.hosts || [];
    const sessions = state.sessions.filter(s => equalsIgnoreCase(s.poolAlias, col.alias));

    setText(el.colNativeTitle, col.displayName || col.alias);
    el.colNativeQuickSelect.value = col.alias;
    setText(el.colTabBadgeSessions, sessions.length);
    setText(el.colTabBadgeApps, apps.length);
    setText(el.colTabBadgeHosts, hosts.length);

    setText(el.colPropAlias, col.alias || '—');
    setText(el.colPropBroker, state.env ? (state.env.brokerFqdn || state.env.displayTarget || '—') : '—');
    el.colPropHosts.classList.add('is-cloud');
    setHtml(el.colPropHosts, hosts.length
      ? hosts.map(h => hostBadge(h.fqdn || h.name || '', '')).join('')
      : '<span class="muted">Нет серверов</span>');

    const groups = new Set(col.userGroups || []);
    apps.forEach(a => (a.allowedGroups || []).forEach(g => groups.add(g)));
    const groupList = Array.from(groups).filter(Boolean).sort(collator.compare);
    setHtml(el.colPropGroups, groupList.length
      ? groupList.map(g => `<span class="badge badge-group" data-match-val="${escapeHtml(g)}">${escapeHtml(g)}</span>`).join('')
      : '<span class="muted">Группы не определены</span>');

    renderCollectionNativeSessions(sessions);
    renderCollectionNativeApps(apps);
    renderCollectionNativeHosts(hosts);
  }

  const COL_SESSION_SORT = {
    host: s => s.hostFqdn,
    user: s => s.userName,
    db: s => (state.sessionInfo.get(s) || {}).dbName,
    state: s => s.state,
    time: s => timeValue(s.createTime)
  };

  function renderCollectionNativeSessions(sessions) {
    const query = el.colNativeSessionSearch.value.trim();
    const needle = query.toLowerCase();
    const stateFilter = el.colNativeSessionStateFilter.value || 'ALL';

    let rows = sessions.filter(s => {
      if (stateFilter === 'ACTIVE' && s.state !== 0) return false;
      if (stateFilter === 'DISCONNECTED' && s.state === 0) return false;
      if (!needle) return true;
      const info = state.sessionInfo.get(s) || {};
      return [s.hostFqdn, s.userName, s.fullUserName, info.dbName].filter(Boolean).join('\n').toLowerCase().includes(needle);
    });
    rows = sortRows(rows, 'colSessions', COL_SESSION_SORT);

    setText(el.colNativeSessionsCount, rows.length);

    if (!rows.length) {
      setHtml(el.colNativeSessionsTbody, messageRow(6, sessions.length ? 'Нет сеансов по заданному фильтру' : 'В коллекции нет сеансов'));
      return;
    }

    setHtml(el.colNativeSessionsTbody, rows.map(s => {
      const info = state.sessionInfo.get(s) || { dbName: RDP_LABEL, kind: 'rdp', cmd: '' };
      return `<tr>
        <td>${hostBadge(s.hostFqdn || s.hostName || '', query)}</td>
        <td><span class="cell-main" data-match-val="${escapeHtml(s.userName)}">${highlightText(s.userName, query)}</span> <span class="muted num">#${escapeHtml(s.sessionId)}</span></td>
        <td>${dbBadge(info.dbName, info.kind, query, info.cmd)}</td>
        <td>${sessionStateBadge(s)}</td>
        <td class="num">${formatDate(s.createTime)}</td>
        <td class="col-actions">${sessionActionButtons(s)}</td>
      </tr>`;
    }).join(''));
  }

  function renderCollectionNativeApps(apps) {
    const query = el.colNativeAppSearch.value.trim();
    const needle = query.toLowerCase();

    let rows = needle ? apps.filter(a => appHaystack(a).includes(needle)) : apps;
    rows = sortRows(rows, 'colApps', APP_SORT);

    setText(el.colNativeAppsCount, rows.length);

    if (!rows.length) {
      setHtml(el.colNativeAppsTbody, messageRow(4, apps.length ? 'Нет приложений по заданному фильтру' : 'В коллекции нет опубликованных приложений'));
      return;
    }

    setHtml(el.colNativeAppsTbody, rows.map(a => `<tr>
      <td>${appNameCell(a, query)}</td>
      <td class="mono">${highlightText(a.alias || '', query)}</td>
      <td>${formatAppCommandLine(a, query)}</td>
      <td>${groupBadges(a.allowedGroups, query)}</td>
    </tr>`).join(''));
  }

  function renderCollectionNativeHosts(hosts) {
    if (!hosts.length) {
      setHtml(el.colNativeHostsTbody, messageRow(7, 'В коллекции нет серверов'));
      return;
    }

    const rows = sortRows(hosts, 'colHosts', HOST_SORT);
    setHtml(el.colNativeHostsTbody, rows.map(h => {
      const name = h.fqdn || h.name || '';
      return `<tr>
        <td><span class="cell-main mono" data-match-val="${escapeHtml(name)}">${escapeHtml(name)}</span></td>
        <td class="num">${h.activeSessionsCount || 0}</td>
        <td class="num">${h.disconnectedSessionsCount || 0}</td>
        <td>${uptimeCell(h)}</td>
        <td>${disksCell(h)}</td>
        <td>${hostStatusBadge(h)}</td>
        <td class="col-actions">${profilesButton(h)}</td>
      </tr>`;
    }).join(''));
  }

  // ---------- Audit ----------

  const AUDIT_SORT = {
    time: l => timeValue(l.timestamp, true),
    action: l => l.action,
    actor: l => l.actor,
    target: l => l.target,
    status: l => (l.success ? 1 : 0),
    message: l => l.message
  };

  function renderAuditLogs() {
    if (!state.auditLogs.length) {
      setHtml(el.auditTbody, messageRow(6, 'Журнал пуст'));
      return;
    }

    const rows = sortRows(state.auditLogs, 'audit', AUDIT_SORT);
    setHtml(el.auditTbody, rows.map(l => `<tr>
      <td class="num">${formatDateTime(l.timestamp, true)}</td>
      <td><span class="badge" data-match-val="${escapeHtml(l.action)}">${escapeHtml(l.action)}</span></td>
      <td><span data-match-val="${escapeHtml(l.actor)}">${escapeHtml(l.actor)}</span></td>
      <td class="mono"><span data-match-val="${escapeHtml(l.target)}">${escapeHtml(l.target)}</span></td>
      <td>${l.success ? '<span class="badge badge-ok">Успех</span>' : '<span class="badge badge-fail">Ошибка</span>'}</td>
      <td>${escapeHtml(l.message)}</td>
    </tr>`).join(''));
  }

  // ---------- Navigation ----------

  function restoreLayoutPrefs() {
    const width = parseInt(readStorage(STORAGE_SIDEBAR_WIDTH), 10);
    if (width >= 160 && width <= 500) el.sidebarPane.style.width = width + 'px';
    setMetricsVisible(readStorage(STORAGE_METRICS_HIDDEN) !== '1');

    const savedRefresh = parseInt(readStorage(STORAGE_AUTO_REFRESH) || '0', 10);
    state.refreshSeconds = Number.isFinite(savedRefresh) && savedRefresh >= 0 ? savedRefresh : 0;
    if (el.autoRefresh) el.autoRefresh.value = String(state.refreshSeconds);
  }

  function setMetricsVisible(visible) {
    el.metricsStrip.classList.toggle('expanded', visible);
    el.btnToggleMetrics.classList.toggle('btn-accent', visible);
    el.btnToggleMetrics.setAttribute('aria-expanded', String(visible));
  }

  let pendingAutoRefreshSeconds = 0;

  function promptEnableAutoRefresh(targetSeconds) {
    const username = state.currentUser ? (state.currentUser.displayName || state.currentUser.username) : 'администратора';
    setText(el.autoRefreshPromptText, `Для включения автообновления каждые ${targetSeconds} с требуется подтверждение паролем учетной записи (${username}).`);
    if (el.autoRefreshPassword) el.autoRefreshPassword.value = '';
    if (el.autoRefreshError) {
      el.autoRefreshError.style.display = 'none';
      el.autoRefreshError.textContent = '';
    }
    if (el.btnConfirmAutoRefresh) el.btnConfirmAutoRefresh.disabled = false;
    openModal(el.autoRefreshModal, el.autoRefreshPassword);
  }

  let isAutoRefreshSubmitting = false;

  async function submitAutoRefreshPassword() {
    if (isAutoRefreshSubmitting) return;
    const password = el.autoRefreshPassword ? el.autoRefreshPassword.value : '';
    if (!password) {
      if (el.autoRefreshError) {
        el.autoRefreshError.textContent = 'Введите пароль вашей учетной записи для подтверждения';
        el.autoRefreshError.style.display = 'block';
      }
      if (el.autoRefreshPassword) el.autoRefreshPassword.focus();
      return;
    }

    isAutoRefreshSubmitting = true;
    if (el.btnConfirmAutoRefresh) el.btnConfirmAutoRefresh.disabled = true;
    if (el.autoRefreshError) el.autoRefreshError.style.display = 'none';

    try {
      const check = await api('/api/auth/verify-password', {
        method: 'POST',
        body: { password },
        isConfirmation: true
      });

      if (check && check.ok) {
        state.refreshSeconds = pendingAutoRefreshSeconds;
        if (el.autoRefresh) el.autoRefresh.value = String(state.refreshSeconds);
        writeStorage(STORAGE_AUTO_REFRESH, String(state.refreshSeconds));
        if (el.autoRefreshPassword) el.autoRefreshPassword.value = '';
        closeModal(el.autoRefreshModal, { completed: true });
        scheduleRefresh();
        renderSummary();
        showToast(`Автообновление включено (каждые ${state.refreshSeconds} с)`, 'success');
      } else {
        if (el.autoRefreshError) {
          el.autoRefreshError.textContent = (check && check.message) || 'Неверный пароль. Включение автообновления отменено.';
          el.autoRefreshError.style.display = 'block';
        }
        if (el.autoRefreshPassword) el.autoRefreshPassword.focus();
      }
    } catch (err) {
      if (el.autoRefreshError) {
        el.autoRefreshError.textContent = err.message || 'Ошибка проверки пароля. Включение автообновления отменено.';
        el.autoRefreshError.style.display = 'block';
      }
      if (el.autoRefreshPassword) el.autoRefreshPassword.focus();
    } finally {
      isAutoRefreshSubmitting = false;
      if (el.btnConfirmAutoRefresh) el.btnConfirmAutoRefresh.disabled = false;
    }
  }

  function cancelAutoRefreshModal() {
    if (el.autoRefreshPassword) el.autoRefreshPassword.value = '';
    closeModal(el.autoRefreshModal);
    if (el.autoRefresh) el.autoRefresh.value = String(state.refreshSeconds);
  }

  let pendingRestartHost = null;
  let isRestartSubmitting = false;

  function promptRestartHost(host, totalSessions, activeSessions) {
    if (!host) return;
    pendingRestartHost = host;
    setText(el.restartHostModalTitle, `Перезагрузка сервера ${host}`);

    let sessionsText = 'Активных и отключённых сеансов на сервере сейчас нет.';
    if (totalSessions > 0) {
      sessionsText = `На сервере сейчас сеансов: <strong>${totalSessions}</strong> (из них активных: <strong>${activeSessions}</strong>, отключённых: <strong>${totalSessions - activeSessions}</strong>). Все эти сеансы будут принудительно завершены!`;
    }
    if (el.restartHostSessionsWarning) el.restartHostSessionsWarning.innerHTML = sessionsText;

    if (el.restartHostPassword) el.restartHostPassword.value = '';
    if (el.restartHostReason) el.restartHostReason.value = '';
    if (el.restartHostError) {
      el.restartHostError.textContent = '';
      el.restartHostError.style.display = 'none';
    }
    if (el.btnConfirmRestartHost) {
      el.btnConfirmRestartHost.disabled = false;
      el.btnConfirmRestartHost.textContent = 'Перезагрузить сервер';
    }
    if (el.btnCancelRestartHost) el.btnCancelRestartHost.disabled = false;
    openModal(el.restartHostModal, el.restartHostPassword);
  }

  function cancelRestartHostModal() {
    if (isRestartSubmitting) return;
    if (el.restartHostPassword) el.restartHostPassword.value = '';
    closeModal(el.restartHostModal);
    pendingRestartHost = null;
  }

  async function submitRestartHost() {
    if (isRestartSubmitting) return;
    const host = pendingRestartHost;
    if (!host) return;

    const password = el.restartHostPassword ? el.restartHostPassword.value : '';
    if (!password) {
      if (el.restartHostError) {
        el.restartHostError.textContent = 'Введите пароль вашей учетной записи для подтверждения';
        el.restartHostError.style.display = 'block';
      }
      if (el.restartHostPassword) el.restartHostPassword.focus();
      return;
    }

    const reason = el.restartHostReason ? el.restartHostReason.value.trim() : '';

    isRestartSubmitting = true;
    if (el.btnConfirmRestartHost) {
      el.btnConfirmRestartHost.disabled = true;
      el.btnConfirmRestartHost.textContent = 'Отправка команды…';
    }
    if (el.btnCancelRestartHost) el.btnCancelRestartHost.disabled = true;
    if (el.restartHostError) el.restartHostError.style.display = 'none';

    try {
      const result = await api('/api/actions/restart-host', {
        method: 'POST',
        body: { targetHost: host, password, reason },
        timeout: 180000,
        isConfirmation: true
      });

      if (result && result.success) {
        if (el.restartHostPassword) el.restartHostPassword.value = '';
        closeModal(el.restartHostModal, { completed: true });
        pendingRestartHost = null;
        showToast(result.message || `Команда перезагрузки отправлена на ${host}`, 'success');
        void refreshAll({ silent: false });
      } else {
        if (el.restartHostError) {
          el.restartHostError.textContent = (result && result.message) || 'Ошибка выполнения перезагрузки сервера';
          el.restartHostError.style.display = 'block';
        }
        if (el.restartHostPassword) el.restartHostPassword.focus();
      }
    } catch (err) {
      if (el.restartHostError) {
        el.restartHostError.textContent = err.message || 'Ошибка отправки запроса на сервер';
        el.restartHostError.style.display = 'block';
      }
      if (el.restartHostPassword) el.restartHostPassword.focus();
    } finally {
      isRestartSubmitting = false;
      if (el.btnConfirmRestartHost) {
        el.btnConfirmRestartHost.disabled = false;
        el.btnConfirmRestartHost.textContent = 'Перезагрузить сервер';
      }
      if (el.btnCancelRestartHost) el.btnCancelRestartHost.disabled = false;
    }
  }

  function initNavigation() {
    el.btnToggleMetrics.addEventListener('click', () => {
      const visible = !el.metricsStrip.classList.contains('expanded');
      setMetricsVisible(visible);
      writeStorage(STORAGE_METRICS_HIDDEN, visible ? '0' : '1');
    });

    el.btnRefresh.addEventListener('click', () => {
      if (state.currentUser && !el.btnRefresh.disabled) refreshAll({ silent: false, force: true });
    });
    el.btnRefreshAudit.addEventListener('click', () => loadAuditLogs(false));
    el.btnBackToCollections.addEventListener('click', () => switchTab('tabUsers'));

    if (el.autoRefresh) {
      el.autoRefresh.addEventListener('change', () => {
        const targetSeconds = parseInt(el.autoRefresh.value, 10) || 0;
        if (targetSeconds === 0) {
          state.refreshSeconds = 0;
          clearTimeout(state.refreshTimer);
          writeStorage(STORAGE_AUTO_REFRESH, '0');
          renderSummary();
          showToast('Автообновление выключено', 'info');
          return;
        }

        // Revert select back to current value until confirmed
        el.autoRefresh.value = String(state.refreshSeconds);
        pendingAutoRefreshSeconds = targetSeconds;
        promptEnableAutoRefresh(targetSeconds);
      });
    }

    if (el.btnCloseAutoRefreshModal) el.btnCloseAutoRefreshModal.addEventListener('click', cancelAutoRefreshModal);
    if (el.btnCancelAutoRefresh) el.btnCancelAutoRefresh.addEventListener('click', cancelAutoRefreshModal);
    if (el.btnConfirmAutoRefresh) el.btnConfirmAutoRefresh.addEventListener('click', submitAutoRefreshPassword);
    if (el.autoRefreshPassword) {
      el.autoRefreshPassword.addEventListener('keydown', e => {
        if (e.key === 'Enter') {
          e.preventDefault();
          if (!isAutoRefreshSubmitting && !el.btnConfirmAutoRefresh.disabled) {
            submitAutoRefreshPassword();
          }
        }
      });
    }

    document.querySelectorAll('.nav-item[data-tab]').forEach(item => {
      item.addEventListener('click', () => switchTab(item.dataset.tab));
    });
    document.querySelectorAll('.col-tab-btn[data-col-tab]').forEach(btn => {
      btn.addEventListener('click', () => switchColSubTab(btn.dataset.colTab));
    });
    el.colNativeQuickSelect.addEventListener('change', () => {
      if (el.colNativeQuickSelect.value) openCollectionNativeView(el.colNativeQuickSelect.value);
    });
  }

  function switchTab(tabId) {
    state.activeTab = tabId;
    document.querySelectorAll('.tab-pane').forEach(pane => pane.classList.toggle('active', pane.id === tabId));
    document.querySelectorAll('.nav-item[data-tab]').forEach(item => item.classList.toggle('active', item.dataset.tab === tabId));
    if (tabId !== 'tabCollectionNative') state.selectedCollectionAlias = null;
    renderSidebarCollections();
    if (state.hasData) renderActiveDataTab();
    if (tabId === 'tabAudit' && state.currentUser) loadAuditLogs(false);
  }

  function openCollectionNativeView(alias) {
    if (!alias) return;
    state.selectedCollectionAlias = alias;
    switchTab('tabCollectionNative');
  }

  function switchColSubTab(tabName) {
    state.selectedColSubTab = tabName;
    const paneId = 'colSubtab' + tabName.charAt(0).toUpperCase() + tabName.slice(1);
    document.querySelectorAll('.col-subtab-pane').forEach(pane => pane.classList.toggle('active', pane.id === paneId));
    document.querySelectorAll('.col-tab-btn[data-col-tab]').forEach(btn => {
      const active = btn.dataset.colTab === tabName;
      btn.classList.toggle('active', active);
      btn.setAttribute('aria-selected', String(active));
    });
  }

  function startColumnDrag(handle, onMove, onDone) {
    handle.classList.add('dragging');
    document.body.classList.add('is-resizing');

    function move(ev) { onMove(ev); }
    function up() {
      handle.classList.remove('dragging');
      document.body.classList.remove('is-resizing');
      document.removeEventListener('mousemove', move);
      document.removeEventListener('mouseup', up);
      if (onDone) onDone();
    }
    document.addEventListener('mousemove', move);
    document.addEventListener('mouseup', up);
  }

  function initSidebarResizer() {
    el.sidebarResizer.addEventListener('mousedown', e => {
      e.preventDefault();
      const startX = e.clientX;
      const startWidth = el.sidebarPane.getBoundingClientRect().width;
      startColumnDrag(el.sidebarResizer,
        ev => {
          const width = Math.min(500, Math.max(160, startWidth + ev.clientX - startX));
          el.sidebarPane.style.width = width + 'px';
        },
        () => writeStorage(STORAGE_SIDEBAR_WIDTH, String(Math.round(el.sidebarPane.getBoundingClientRect().width))));
    });
  }

  function makeTableResizable(table) {
    table.querySelectorAll('thead th').forEach(th => {
      if (th.classList.contains('col-actions') || th.querySelector('.col-resizer')) return;
      const handle = document.createElement('span');
      handle.className = 'col-resizer';
      handle.addEventListener('click', e => e.stopPropagation());
      handle.addEventListener('mousedown', e => {
        e.preventDefault();
        e.stopPropagation();
        const startX = e.clientX;
        const startWidth = th.getBoundingClientRect().width;
        startColumnDrag(handle, ev => {
          const width = Math.max(60, startWidth + ev.clientX - startX) + 'px';
          th.style.width = width;
          th.style.minWidth = width;
          th.style.maxWidth = width;
        });
      });
      th.appendChild(handle);
    });
  }

  // ---------- Sorting & filters ----------

  const TABLE_RENDERERS = {
    users: renderUsersTable,
    apps: renderApps,
    hosts: renderHosts,
    audit: renderAuditLogs,
    colSessions: rerenderCollectionIfOpen,
    colApps: rerenderCollectionIfOpen,
    colHosts: rerenderCollectionIfOpen
  };

  function rerenderCollectionIfOpen() {
    if (state.activeTab === 'tabCollectionNative' && state.hasData) renderCollectionNativeView();
  }

  function initSorting() {
    document.querySelectorAll('th[data-sort-table]').forEach(th => {
      th.addEventListener('click', () => {
        const tableKey = th.dataset.sortTable;
        const sort = state.sort[tableKey];
        if (!sort) return;
        if (sort.key === th.dataset.sortKey) {
          sort.dir = sort.dir === 'asc' ? 'desc' : 'asc';
        } else {
          sort.key = th.dataset.sortKey;
          sort.dir = 'asc';
        }
        updateSortHeaders(tableKey);
        TABLE_RENDERERS[tableKey]();
      });
    });
  }

  function updateSortHeaders(tableKey) {
    const sort = state.sort[tableKey];
    document.querySelectorAll(`th[data-sort-table="${tableKey}"]`).forEach(th => {
      const active = th.dataset.sortKey === sort.key;
      th.classList.toggle('sorted-asc', active && sort.dir === 'asc');
      th.classList.toggle('sorted-desc', active && sort.dir === 'desc');
      th.setAttribute('aria-sort', active ? (sort.dir === 'asc' ? 'ascending' : 'descending') : 'none');
    });
  }

  function initFilters() {
    const bind = (input, render, eventName) => {
      const handler = eventName === 'input' ? debounce(render, SEARCH_DEBOUNCE_MS) : render;
      input.addEventListener(eventName, handler);
    };

    bind(el.userSearchInput, renderUsersTable, 'input');
    bind(el.userCollectionFilter, renderUsersTable, 'change');
    bind(el.userStateFilter, renderUsersTable, 'change');

    bind(el.appSearch, renderApps, 'input');
    bind(el.appCollectionFilter, renderApps, 'change');
    bind(el.appCmdFilter, renderApps, 'change');

    bind(el.hostSearch, renderHosts, 'input');

    bind(el.colNativeSessionSearch, rerenderCollectionIfOpen, 'input');
    bind(el.colNativeSessionStateFilter, rerenderCollectionIfOpen, 'change');
    bind(el.colNativeAppSearch, rerenderCollectionIfOpen, 'input');

    bind(el.profileSearchInput, renderProfilesList, 'input');
  }

  // Hovering a value highlights the same value elsewhere in the same table
  function initFieldMatchingHover() {
    let current = null;
    let highlighted = [];

    function clear() {
      highlighted.forEach(node => node.classList.remove('cell-match-highlight', 'row-match-highlight'));
      highlighted = [];
      current = null;
    }

    document.addEventListener('mouseover', e => {
      const cell = e.target.closest ? e.target.closest('[data-match-val]') : null;
      if (cell === current) return;
      clear();
      if (!cell) return;

      const scope = cell.closest('.table-panel, .col-tab-table-box, .modal-dialog');
      const value = cell.dataset.matchVal;
      if (!scope || !value) return;

      current = cell;
      const matches = scope.querySelectorAll(`[data-match-val="${CSS.escape(value)}"]`);
      if (matches.length < 2) return;
      matches.forEach(node => {
        node.classList.add('cell-match-highlight');
        highlighted.push(node);
        const row = node.closest('tr');
        if (row) {
          row.classList.add('row-match-highlight');
          highlighted.push(row);
        }
      });
    });
  }

  // ---------- Modals ----------

  const modalOpeners = new WeakMap();

  function openModal(modal, focusTarget) {
    if (!modal.classList.contains('open')) modalOpeners.set(modal, document.activeElement);
    modal.classList.add('open');
    if (focusTarget) focusTarget.focus();
  }

  function closeModal(modal, { completed = false } = {}) {
    if (!modal || !modal.classList.contains('open')) return;
    if (!completed && modal === el.actionModal && el.btnConfirmAction && el.btnConfirmAction.disabled) return;
    if (!completed && modal === el.restartHostModal && (isRestartSubmitting || (el.btnConfirmRestartHost && el.btnConfirmRestartHost.disabled))) return;
    if (!completed && modal === el.autoRefreshModal && (isAutoRefreshSubmitting || (el.btnConfirmAutoRefresh && el.btnConfirmAutoRefresh.disabled))) return;
    modal.classList.remove('open');
    if (modal === el.actionModal) state.pendingAction = null;
    const opener = modalOpeners.get(modal);
    modalOpeners.delete(modal);
    if (opener?.isConnected) opener.focus();
  }

  function initModals() {
    el.loginForm.addEventListener('submit', e => {
      e.preventDefault();
      submitLogin();
    });

    el.btnCloseActionModal.addEventListener('click', () => closeModal(el.actionModal));
    el.btnCancelAction.addEventListener('click', () => closeModal(el.actionModal));
    el.btnConfirmAction.addEventListener('click', executePendingAction);

    el.btnCloseProfilesModal.addEventListener('click', () => closeModal(el.profilesModal));
    el.btnDoneProfiles.addEventListener('click', () => closeModal(el.profilesModal));

    el.btnErrorJournal.addEventListener('click', () => {
      setHtml(el.errorJournalList, '<div class="error-journal-empty">Загрузка…</div>');
      openModal(el.errorsModal, el.btnDoneErrors);
      loadErrorJournal();
    });
    el.btnCloseErrorsModal.addEventListener('click', () => closeModal(el.errorsModal));
    el.btnDoneErrors.addEventListener('click', () => closeModal(el.errorsModal));
    el.btnReloadErrors.addEventListener('click', loadErrorJournal);

    if (el.btnCloseRestartHostModal) el.btnCloseRestartHostModal.addEventListener('click', cancelRestartHostModal);
    if (el.btnCancelRestartHost) el.btnCancelRestartHost.addEventListener('click', cancelRestartHostModal);
    if (el.btnConfirmRestartHost) el.btnConfirmRestartHost.addEventListener('click', submitRestartHost);
    if (el.restartHostPassword) {
      el.restartHostPassword.addEventListener('keydown', e => {
        if (e.key === 'Enter') {
          e.preventDefault();
          if (!isRestartSubmitting && (!el.btnConfirmRestartHost || !el.btnConfirmRestartHost.disabled)) {
            submitRestartHost();
          }
        }
      });
    }

    [el.actionModal, el.profilesModal, el.autoRefreshModal, el.errorsModal, el.restartHostModal].filter(Boolean).forEach(modal => {
      modal.addEventListener('mousedown', e => {
        if (e.target === modal && !el.btnConfirmAction.disabled && (!el.btnConfirmAutoRefresh || !el.btnConfirmAutoRefresh.disabled) && (!el.btnConfirmRestartHost || !el.btnConfirmRestartHost.disabled)) {
          if (modal === el.autoRefreshModal) {
            cancelAutoRefreshModal();
          } else if (modal === el.restartHostModal) {
            cancelRestartHostModal();
          } else {
            closeModal(modal);
          }
        }
      });
    });

    document.addEventListener('keydown', e => {
      if (e.key === 'Escape') {
        if (el.actionModal.classList.contains('open')) {
          if (!el.btnConfirmAction.disabled) closeModal(el.actionModal);
        } else if (el.profilesModal.classList.contains('open')) {
          closeModal(el.profilesModal);
        } else if (el.errorsModal.classList.contains('open')) {
          closeModal(el.errorsModal);
        } else if (el.autoRefreshModal && el.autoRefreshModal.classList.contains('open')) {
          if (!isAutoRefreshSubmitting && (!el.btnConfirmAutoRefresh || !el.btnConfirmAutoRefresh.disabled)) cancelAutoRefreshModal();
        } else if (el.restartHostModal && el.restartHostModal.classList.contains('open')) {
          if (!isRestartSubmitting && (!el.btnConfirmRestartHost || !el.btnConfirmRestartHost.disabled)) cancelRestartHostModal();
        }
        return;
      }

      if (e.code === 'KeyR' && !e.ctrlKey && !e.altKey && !e.metaKey &&
          !['INPUT', 'TEXTAREA', 'SELECT'].includes(document.activeElement?.tagName) &&
          !document.querySelector('.modal-overlay.open')) {
        e.preventDefault();
        if (state.currentUser && !el.btnRefresh.disabled) refreshAll({ silent: false, force: true });
      }
    });
  }

  const CACHE_WARNING = `<div class="confirm-warn"><strong>Внимание:</strong> все процессы 1С пользователя (<code>1cv8.exe</code>, <code>1cv8c.exe</code>, <code>1cv8s.exe</code>, <code>1cestart.exe</code>) будут принудительно завершены, затем удалены каталоги кэша в AppData.</div>`;

  function confirmAction(action) {
    state.pendingAction = action;
    setText(el.actionModalTitle, action.title);
    el.actionModalBody.innerHTML = action.bodyHtml;
    renderedHtml.delete(el.actionModalBody);
    el.btnConfirmAction.className = 'btn ' + (action.confirmClass || 'btn-danger');
    el.btnConfirmAction.textContent = action.confirmLabel;
    el.btnConfirmAction.disabled = false;
    openModal(el.actionModal, el.btnCancelAction);
  }

  function promptLogoffSession(targetHost, sessionId, userName) {
    confirmAction({
      title: 'Завершение сеанса',
      confirmLabel: 'Завершить сеанс',
      requests: [{ type: 'logoff', payload: { targetHost, sessionId: Number(sessionId), userName } }],
      bodyHtml: `
        <div>Завершить сеанс <strong>#${escapeHtml(sessionId)}</strong> пользователя <strong class="mono">${escapeHtml(userName)}</strong> на сервере <code>${escapeHtml(targetHost)}</code>?</div>
        <div class="confirm-warn">Несохранённые данные в открытых базах 1С будут потеряны.</div>`
    });
  }

  function promptLogoffUser(userKey) {
    const user = state.usersByKey.get(userKey);
    if (!user || !user.sessions.every(liveSession)) return;

    if (user.sessions.length === 1) {
      const s = user.sessions[0];
      promptLogoffSession(s.hostFqdn, s.sessionId, s.fullUserName || s.userName);
      return;
    }

    confirmAction({
      title: `Завершение всех сеансов (${user.sessions.length})`,
      confirmLabel: 'Завершить все',
      subject: `сеансов пользователя ${user.username}`,
      requests: user.sessions.map(s => ({ type: 'logoff', payload: { targetHost: s.hostFqdn, sessionId: s.sessionId, userName: s.fullUserName || s.userName } })),
      bodyHtml: `
        <div>У пользователя <strong class="mono">${escapeHtml(user.username)}</strong> сеансов: <strong>${user.sessions.length}</strong></div>
        <ul class="confirm-list">${user.sessions.map(s => `<li>${escapeHtml(s.hostFqdn)} · #${escapeHtml(s.sessionId)} · ${s.state === 0 ? 'активен' : 'отключён'}</li>`).join('')}</ul>
        <div class="confirm-warn">Несохранённые данные в открытых базах 1С будут потеряны.</div>`
    });
  }

  function promptClear1CCache(targetHost, userName) {
    confirmAction({
      title: 'Очистка кэша 1С',
      confirmLabel: 'Очистить кэш',
      confirmClass: 'btn-warning-solid',
      requests: [{ type: 'clear-cache', payload: { targetHost, userName } }],
      bodyHtml: `
        <div>Очистить кэш 1С пользователя <strong class="mono">${escapeHtml(userName)}</strong> на сервере <code>${escapeHtml(targetHost)}</code>?</div>
        ${CACHE_WARNING}`
    });
  }

  function promptClear1CCacheForUser(userKey) {
    const user = state.usersByKey.get(userKey);
    if (!user || !user.sessions.every(liveSession)) return;

    const hosts = Array.from(user.hosts);
    if (!hosts.length) {
      showToast('Серверы пользователя не определены', 'error');
      return;
    }
    if (hosts.length === 1) {
      promptClear1CCache(hosts[0], user.username);
      return;
    }

    confirmAction({
      title: `Очистка кэша 1С (серверов: ${hosts.length})`,
      confirmLabel: 'Очистить кэш',
      confirmClass: 'btn-warning-solid',
      subject: `серверов пользователя ${user.username}`,
      requests: hosts.map(h => ({ type: 'clear-cache', payload: { targetHost: h, userName: user.username } })),
      bodyHtml: `
        <div>Пользователь <strong class="mono">${escapeHtml(user.username)}</strong> подключён к серверам:</div>
        <ul class="confirm-list">${hosts.map(h => `<li>${escapeHtml(h)}</li>`).join('')}</ul>
        ${CACHE_WARNING}`
    });
  }

  function promptDeleteProfile(host, userName) {
    if (!host) {
      showToast('Не определён сервер для удаления профиля', 'error');
      return;
    }
    const folder = String(userName || '').split('\\').pop();
    confirmAction({
      title: 'Удаление профиля пользователя',
      confirmLabel: 'Удалить профиль',
      reloadProfilesHost: host,
      requests: [{ type: 'delete-profile', payload: { targetHost: host, userName, forceLogoffFirst: true } }],
      bodyHtml: `
        <div>Завершить сеанс и <strong>полностью удалить профиль</strong> пользователя <strong class="mono">${escapeHtml(userName)}</strong> на сервере <code>${escapeHtml(host)}</code>?</div>
        <div class="confirm-warn"><strong>Действие необратимо.</strong> Каталог <code>C:\\Users\\${escapeHtml(folder)}</code> с рабочим столом и документами будет удалён с сервера.</div>`
    });
  }

  function promptDeleteProfileForUser(userKey) {
    const user = state.usersByKey.get(userKey);
    if (!user || !user.sessions.every(liveSession)) return;

    const hosts = Array.from(user.hosts);
    if (hosts.length <= 1) {
      promptDeleteProfile(hosts[0], user.fullUserName);
      return;
    }

    const folder = String(user.username || '').split('\\').pop();
    confirmAction({
      title: `Удаление профилей пользователя (серверов: ${hosts.length})`,
      confirmLabel: 'Удалить профили',
      subject: `профилей пользователя ${user.username}`,
      requests: hosts.map(h => ({ type: 'delete-profile', payload: { targetHost: h, userName: user.fullUserName, forceLogoffFirst: true } })),
      bodyHtml: `
        <div>Завершить сеансы и <strong>полностью удалить профили</strong> пользователя <strong class="mono">${escapeHtml(user.username)}</strong> на серверах:</div>
        <ul class="confirm-list">${hosts.map(h => `<li>${escapeHtml(h)}</li>`).join('')}</ul>
        <div class="confirm-warn"><strong>Действие необратимо.</strong> Каталог <code>C:\\Users\\${escapeHtml(folder)}</code> с рабочим столом и документами будет удалён с каждого из этих серверов.</div>`
    });
  }

  async function runActionRequest(request) {
    try {
      const data = await api(`/api/actions/${request.type}`, { method: 'POST', body: request.payload, timeout: 180000 });
      return { ok: !!data.success, message: data.message || '' };
    } catch (e) {
      return { ok: false, message: e.message, status: e.status };
    }
  }

  async function executePendingAction() {
    const action = state.pendingAction;
    if (!action || el.btnConfirmAction.disabled) return;

    const confirmText = el.btnConfirmAction.textContent;
    el.btnConfirmAction.disabled = true;
    el.btnCancelAction.disabled = true;
    el.btnConfirmAction.textContent = 'Выполнение…';

    try {
      const results = [];
      for (const request of action.requests) {
        el.btnConfirmAction.textContent = action.requests.length > 1
          ? 'Выполнение ' + (results.length + 1) + ' из ' + action.requests.length + '…'
          : 'Выполнение…';
        const result = await runActionRequest(request);
        results.push(result);
        if (result.status === 401) break;
      }
      closeModal(el.actionModal, { completed: true });
      if (results.some(r => r.status === 401)) return;

      const okCount = results.filter(r => r.ok).length;
      const firstError = results.find(r => !r.ok);

      if (results.length === 1) {
        const r = results[0];
        showToast(r.message || (r.ok ? 'Операция выполнена' : 'Операция не выполнена'), r.ok ? 'success' : 'error');
      } else {
        const text = `Выполнено ${okCount} из ${results.length} (${action.subject})`;
        if (okCount === results.length) showToast(text, 'success');
        else showToast(`${text}. ${firstError.message || ''}`.trim(), okCount ? 'warning' : 'error');
      }

      if (results.some(r => r.status !== 429)) void refreshAll({ silent: false });
      if (okCount > 0) {
        if (action.reloadProfilesHost && el.profilesModal.classList.contains('open') && state.profiles.host === action.reloadProfilesHost) {
          loadProfiles(action.reloadProfilesHost);
        }
      }
    } finally {
      el.btnConfirmAction.disabled = false;
      el.btnCancelAction.disabled = false;
      el.btnConfirmAction.textContent = confirmText;
    }
  }

  // ---------- Profiles ----------

  async function loadProfiles(host) {
    try {
      const profiles = await api(`/api/actions/profiles?host=${encodeURIComponent(host)}`);
      if (state.profiles.host !== host) return;
      state.profiles.items = Array.isArray(profiles) ? profiles : [];
      renderProfilesList();
    } catch (e) {
      if (e.status === 401 || state.profiles.host !== host) return;
      setHtml(el.profilesModalTbody, messageRow(5, 'Не удалось получить список профилей: ' + e.message, true));
    }
  }

  function promptViewProfiles(host) {
    if (!host) return;
    state.profiles = { host, items: [] };
    setText(el.profilesModalHostName, host);
    el.profileSearchInput.value = '';
    setHtml(el.profilesModalTbody, messageRow(5, `Загрузка профилей с ${host}…`));
    openModal(el.profilesModal, el.profileSearchInput);
    loadProfiles(host);
  }

  // Sessions of the profile owner on this host; the folder may be "user" or "user.DOMAIN"
  function profileSessions(host, profile) {
    const hostShort = lower(host).split('.')[0];
    const folder = lower(profile.userName);
    return state.sessions.filter(s => {
      const user = lower(s.userName);
      return user && lower(s.hostFqdn).split('.')[0] === hostShort && (folder === user || folder.startsWith(user + '.'));
    });
  }

  // The state answers "is the person on the server now": it comes from the sessions, the loaded flag only refines it
  function profileStateCell(host, profile) {
    const sessions = profileSessions(host, profile);
    const session = sessions.find(s => s.state === 0) || sessions[0];

    if (session) {
      const since = session.createTime ? `вход ${formatDateTime(session.createTime)}` : '';
      if (session.state === 0) {
        return `<span class="badge badge-active" title="Активный сеанс #${escapeHtml(session.sessionId)}"><span class="badge-dot"></span>Работает</span><div class="cell-sub">${since}</div>`;
      }
      const left = session.disconnectTime ? `отключился ${formatDateTime(session.disconnectTime)}` : since;
      return `<span class="badge badge-disconnected" title="Сеанс #${escapeHtml(session.sessionId)} не завершён, пользователь отключился"><span class="badge-dot"></span>Отключён</span><div class="cell-sub">${left}</div>`;
    }

    return profile.loaded
      ? '<span class="badge badge-disconnected" title="Сеанса нет, но профиль открыт: служба, задание или зависший процесс"><span class="badge-dot"></span>Профиль занят</span><div class="cell-sub">сеанса нет</div>'
      : '<span class="muted" title="Пользователя на сервере нет, остался только каталог профиля">Нет сеанса</span>';
  }

  function profileLastUseCell(profile) {
    return profile.lastUseTime
      ? `<span title="Время последнего использования профиля по данным Windows">${formatDateTime(profile.lastUseTime)}</span>`
      : '<span class="muted">—</span>';
  }

  function renderProfilesList() {
    const { host, items } = state.profiles;
    if (!host) return;

    const query = el.profileSearchInput.value.trim();
    const needle = query.toLowerCase();
    const rows = items
      .filter(p => !needle || lower(p.userName).includes(needle) || lower(p.localPath).includes(needle))
      .sort((a, b) => collator.compare(a.userName || '', b.userName || ''));

    if (!rows.length) {
      setHtml(el.profilesModalTbody, messageRow(5, items.length ? 'Нет профилей по заданному фильтру' : 'Профили пользователей не найдены'));
      return;
    }

    setHtml(el.profilesModalTbody, rows.map(p => `<tr>
      <td><span class="cell-main mono">${highlightText(p.userName, query)}</span></td>
      <td class="mono">${highlightText(p.localPath, query)}</td>
      <td>${profileStateCell(host, p)}</td>
      <td>${profileLastUseCell(p)}</td>
      <td class="col-actions"><button type="button" class="btn btn-xs btn-row is-danger" data-action="delete-profile" data-host="${escapeHtml(host)}" data-user="${escapeHtml(p.userName)}" title="Удалить профиль с ${escapeHtml(host)}">Удалить</button></td>
    </tr>`).join(''));
  }

  // ---------- Delegated actions ----------

  function initActions() {
    // "toggle" does not bubble: caught on the way down, so an opened launch string survives re-rendering
    document.addEventListener('toggle', e => {
      const node = e.target;
      if (!node.matches || !node.matches('details.cmd')) return;
      if (node.open) state.expandedApps.add(node.dataset.appKey); else state.expandedApps.delete(node.dataset.appKey);
    }, true);

    document.addEventListener('click', e => {
      const node = e.target.closest ? e.target.closest('[data-action]') : null;
      if (!node) return;
      const d = node.dataset;

      switch (d.action) {
        case 'toggle-user':
          // Only expand/collapse when clicking the expand icon or username cell, avoiding accidental toggle on data cells
          if (node.tagName === 'TR' && !e.target.closest('.expand-icon, .user-cell')) return;
          if (node.tagName === 'TR' && String(window.getSelection() || '')) return;
          if (state.expandedUsers.has(d.user)) state.expandedUsers.delete(d.user); else state.expandedUsers.add(d.user);
          renderUsersTable();
          break;
        case 'toggle-app': {
          // The summary toggles natively; the opened breakdown and selected text must not collapse the row
          if (e.target.closest('summary, .cmd-grid') || String(window.getSelection() || '')) return;
          const details = node.querySelector('details.cmd');
          if (details) details.open = !details.open;
          break;
        }
        case 'open-collection': openCollectionNativeView(d.alias); break;
        case 'open-host': {
          switchTab('tabHosts');
          if (el.hostSearch && d.host) {
            el.hostSearch.value = d.host;
            renderHosts();
          }
          break;
        }
        case 'logoff-session': promptLogoffSession(d.host, d.sid, d.user); break;
        case 'logoff-user': promptLogoffUser(d.user); break;
        case 'clear-cache': promptClear1CCache(d.host, d.user); break;
        case 'clear-cache-user': promptClear1CCacheForUser(d.user); break;
        case 'delete-profile': promptDeleteProfile(d.host, d.user); break;
        case 'delete-profile-user': promptDeleteProfileForUser(d.user); break;
        case 'view-profiles': promptViewProfiles(d.host); break;
        case 'restart-host': promptRestartHost(d.host, Number(d.sessions || 0), Number(d.active || 0)); break;
        case 'logout': logout(); break;
      }
    });
  }

  // ---------- Toasts ----------

  function showToast(message, type = 'info') {
    const container = el.toastContainer;
    if ([...container.children].some(item => item.dataset.message === message && item.dataset.type === type)) return;

    const toast = document.createElement('div');
    toast.className = 'toast toast-' + type;
    toast.dataset.message = message;
    toast.dataset.type = type;

    const content = document.createElement('span');
    content.setAttribute('role', type === 'error' ? 'alert' : 'status');
    const close = document.createElement('button');
    close.type = 'button';
    close.className = 'toast-close';
    close.setAttribute('aria-label', 'Закрыть уведомление');
    close.textContent = '×';
    toast.append(content, close);

    const remove = () => {
      clearTimeout(timer);
      toast.remove();
    };
    close.addEventListener('click', remove);
    container.appendChild(toast);
    content.textContent = message;
    const duration = type === 'error' || type === 'warning' ? 10000 : 6000;
    let timer = setTimeout(remove, duration);
    const pause = () => clearTimeout(timer);
    const resume = () => {
      if (toast.matches(':hover, :focus-within')) return;
      clearTimeout(timer);
      timer = setTimeout(remove, duration);
    };
    toast.addEventListener('mouseenter', pause);
    toast.addEventListener('focusin', pause);
    toast.addEventListener('mouseleave', resume);
    toast.addEventListener('focusout', () => queueMicrotask(resume));
    if (container.children.length > 4) {
      const oldest = [...container.children].find(item => !item.matches(':focus-within'));
      if (oldest) oldest.querySelector('button').click();
    }
  }
})();
