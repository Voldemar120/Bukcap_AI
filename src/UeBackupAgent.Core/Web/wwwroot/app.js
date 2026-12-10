(() => {
  'use strict';

  const token = window.__UEBA_TOKEN__ || '';
  const AUTH_RETRY_KEY = 'ueba-auth-retried';
  let authReloadScheduled = false;
  const state = {
    projects: [],
    versions: [],
    selected: null,
    lastStatus: null,
    settingsLoaded: false
  };

  const $ = (id) => document.getElementById(id);

  function esc(value) {
    return String(value ?? '').replace(/[&<>"']/g, (ch) => ({
      '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'
    }[ch]));
  }

  // The token lives in the page and belongs to one agent process. If the agent was restarted
  // (or the tab was restored from cache), the token is stale: reload once to get a fresh page.
  function recoverFromStaleToken() {
    if (authReloadScheduled) {
      return false;
    }

    if (window.sessionStorage && sessionStorage.getItem(AUTH_RETRY_KEY) === '1') {
      return false;
    }

    authReloadScheduled = true;
    try {
      sessionStorage.setItem(AUTH_RETRY_KEY, '1');
    } catch (ignored) { /* storage may be blocked */ }

    const url = new URL(window.location.href);
    url.searchParams.set('r', Date.now().toString());
    window.location.replace(url.toString());
    return true;
  }

  function markTokenFresh() {
    try {
      sessionStorage.removeItem(AUTH_RETRY_KEY);
    } catch (ignored) { /* storage may be blocked */ }
  }

  function buildInit(options) {
    const headers = Object.assign({ 'X-Agent-Token': token }, options.headers || {});
    const init = { method: options.method || 'GET', headers };

    if (options.body !== undefined && options.body !== null) {
      if (typeof options.body === 'string') {
        init.body = options.body;
      } else {
        headers['Content-Type'] = 'application/json';
        init.body = JSON.stringify(options.body);
      }
    }

    return init;
  }

  async function api(path, options = {}) {
    let response = await fetch(path, buildInit(options));

    if (response.status === 401) {
      // The server refreshed the session cookie in that 401 response, so one retry is enough to
      // recover a tab left over from a previous agent process.
      response = await fetch(path, buildInit(options));
    }

    if (response.status === 401) {
      if (recoverFromStaleToken()) {
        throw new Error('Сессия агента обновилась, страница перезагружается…');
      }
      throw new Error('Недействительный токен сессии. Перезапустите приложение и откройте интерфейс из трея.');
    }
    if (!response.ok) {
      let message = 'Ошибка HTTP ' + response.status;
      try {
        const data = await response.json();
        if (data && data.message) message = data.message;
      } catch (ignored) { /* not json */ }
      throw new Error(message);
    }

    markTokenFresh();

    const type = response.headers.get('content-type') || '';
    if (type.includes('application/json')) return response.json();
    return response.text();
  }

  function fmtDate(value) {
    if (!value) return '—';
    const date = new Date(value);
    if (Number.isNaN(date.getTime())) return '—';
    return date.toLocaleString('ru-RU');
  }

  function fmtBytes(bytes) {
    const value = Number(bytes) || 0;
    const units = ['Б', 'КБ', 'МБ', 'ГБ', 'ТБ'];
    let scaled = value;
    let unit = 0;
    while (scaled >= 1024 && unit < units.length - 1) { scaled /= 1024; unit += 1; }
    return scaled.toFixed(unit === 0 ? 0 : 1) + ' ' + units[unit];
  }

  function fmtDuration(seconds) {
    const total = Math.max(0, Math.round(Number(seconds) || 0));
    const hours = Math.floor(total / 3600);
    const minutes = Math.floor((total % 3600) / 60);
    const secs = total % 60;
    if (hours > 0) return hours + ' ч ' + minutes + ' мин';
    if (minutes > 0) return minutes + ' мин ' + secs + ' с';
    return secs + ' с';
  }

  function parseTimespan(value) {
    if (!value) return 0;
    const match = /^(-)?(?:(\d+)\.)?(\d+):(\d+):(\d+(?:\.\d+)?)/.exec(String(value));
    if (!match) return 0;
    const negative = match[1] === '-';
    const days = Number(match[2] || 0);
    const hours = Number(match[3] || 0);
    const minutes = Number(match[4] || 0);
    const seconds = Number(match[5] || 0);
    const total = days * 86400 + hours * 3600 + minutes * 60 + seconds;
    return negative ? -total : total;
  }

  function statusClass(project) {
    if (project.editorRunning) return 'status-warn';
    if (project.status === 'Ошибка') return 'status-error';
    if (project.needsBackup) return 'status-warn';
    return 'status-ok';
  }

  function renderProjects() {
    const body = $('projects-body');
    body.innerHTML = '';

    state.projects.forEach((project) => {
      const row = document.createElement('tr');
      row.className = 'clickable' + (state.selected === project.name ? ' selected' : '');
      row.dataset.name = project.name;

      const collision = project.hasNameCollision
        ? ' <span class="tag warn" title="Два проекта с одинаковым именем; добавлен суффикс хэша пути">дубль имени</span>'
        : '';

      row.innerHTML =
        '<td><strong>' + esc(project.name) + '</strong>' + collision + '</td>' +
        '<td class="mono">' + esc(project.path) + '</td>' +
        '<td>' + fmtDate(project.lastModifiedUtc) + '</td>' +
        '<td>' + (project.lastBackupVersion ? esc(project.lastBackupVersion) + '<br><span class="subtle">' + fmtDate(project.lastBackupUtc) + '</span>' : '—') + '</td>' +
        '<td>' + (project.versionCount || 0) + '</td>' +
        '<td class="' + statusClass(project) + '">' + esc(project.status) + '</td>' +
        '<td><button class="secondary" data-action="backup">Бэкап</button></td>';

      row.addEventListener('click', (event) => {
        const action = event.target.closest('button');
        if (action) {
          event.stopPropagation();
          if (action.dataset.action === 'backup') {
            runBackup(project.name);
          }
          return;
        }
        selectProject(project.name);
      });

      body.appendChild(row);
    });

    $('projects-empty').classList.toggle('hidden', state.projects.length > 0);
  }

  function renderVersions() {
    const body = $('versions-body');
    body.innerHTML = '';

    state.versions.forEach((version) => {
      const row = document.createElement('tr');
      const consistency = version.isUnrealEditorRunning
        ? '<span class="tag warn">неконсистентная</span>'
        : (version.isComplete ? 'полная' : '<span class="status-error">' + esc(version.problem || 'неполная') + '</span>');

      row.innerHTML =
        '<td class="mono">' + esc(version.directoryName) + '</td>' +
        '<td>' + fmtDate(version.createdUtc) + '</td>' +
        '<td>' + (version.fileCount || 0) + '</td>' +
        '<td>' + fmtBytes(version.totalBytes) + '</td>' +
        '<td>' + consistency + '</td>' +
        '<td>' + (version.isComplete
          ? '<button class="secondary" data-action="overwrite">Перезаписать</button>'
          : '') + '</td>';

      row.querySelector('[data-action="overwrite"]')?.addEventListener('click', () => {
        runOverwrite(version.directoryName);
      });

      body.appendChild(row);
    });

    $('versions-empty').classList.toggle('hidden', state.versions.length > 0 || !state.selected);
    if (!state.selected) {
      $('versions-empty').textContent = 'Выберите проект на вкладке «Проекты».';
    } else if (state.versions.length === 0) {
      $('versions-empty').textContent = 'У проекта ' + state.selected + ' ещё нет версий.';
    }
  }

  async function loadProjects() {
    try {
      state.projects = await api('/api/projects');
      renderProjects();
    } catch (error) {
      showConfigError(error.message);
    }
  }

  async function loadVersions() {
    if (!state.selected) return;
    try {
      state.versions = await api('/api/projects/' + encodeURIComponent(state.selected) + '/versions');
      $('versions-project').textContent = state.selected;
      renderVersions();
    } catch (error) {
      showConfigError(error.message);
    }
  }

  function selectProject(name) {
    state.selected = name;
    state.versions = [];
    renderProjects();
    switchTab('versions');
    loadVersions();
  }

  function showConfigError(message) {
    const banner = $('config-error');
    banner.textContent = message;
    banner.classList.remove('hidden');
  }

  function clearConfigError() {
    $('config-error').classList.add('hidden');
  }

  function renderStatus(status) {
    state.lastStatus = status;

    const pill = $('state-pill');
    const detail = $('state-detail');
    let label = 'простой';
    let cls = 'idle';

    if (status.paused) { label = 'пауза'; cls = 'paused'; }
    else if (status.state === 'Copying' || status.state === 2 || status.state === 'copying') { label = 'копирование'; cls = 'copying'; }
    else if (status.state === 'Error' || status.state === 3) { label = 'ошибка'; cls = 'error'; }
    else if (status.state === 'Scanning' || status.state === 1) { label = 'сканирование'; cls = 'copying'; }

    if (typeof status.state === 'number') {
      label = ['простой', 'сканирование', 'копирование', 'ошибка'][status.state] || label;
      cls = ['idle', 'copying', 'copying', 'error'][status.state] || cls;
      if (status.paused) { label = 'пауза'; cls = 'paused'; }
    }

    pill.textContent = label;
    pill.className = 'badge ' + cls;
    detail.textContent = status.nextCycleUtc ? 'следующая проверка: ' + fmtDate(status.nextCycleUtc) : '';

    if (status.configError) {
      showConfigError(status.configError);
    } else {
      clearConfigError();
    }

    const progress = status.progress;
    const panel = $('progress-panel');
    const active = progress && (status.state === 'Copying' || status.state === 2 || status.state === 'copying' || status.paused);

    if (!active || !progress) {
      panel.classList.add('hidden');
      return;
    }

    panel.classList.remove('hidden');
    $('progress-project').textContent = progress.project + ' · ' + (progress.filesCompleted || 0) + '/' + (progress.filesTotal || 0) + ' файлов';
    $('progress-phase').textContent = ({ 0: 'ожидание', 1: 'проверки', 2: 'копирование', 3: 'проверка сумм', 4: 'финализация', 5: 'готово', 6: 'ошибка', 7: 'отменено' })[progress.phase] || 'копирование';
    $('progress-fill').style.width = Math.max(0, Math.min(100, Number(progress.percent) || 0)) + '%';
    $('progress-file').textContent = progress.currentFile || '—';
    $('progress-bytes').textContent = fmtBytes(progress.bytesCopied) + ' / ' + fmtBytes(progress.totalBytes);
    $('progress-eta').textContent = progress.estimatedRemaining
      ? 'осталось ~' + fmtDuration(parseTimespan(progress.estimatedRemaining))
      : 'оценка…';

    $('btn-pause').disabled = status.paused;
    $('btn-resume').disabled = !status.paused;
  }

  async function pollStatus() {
    try {
      const status = await api('/api/status');
      renderStatus(status);
    } catch (error) {
      const pill = $('state-pill');
      pill.textContent = 'нет связи';
      pill.className = 'badge error';
    }
  }

  async function runBackup(name) {
    const force = $('force-editor').checked;
    if (force && !window.confirm('Unreal Editor может быть запущен. Бэкап будет помечен как неконсистентный. Продолжить?')) {
      return;
    }

    try {
      setBusy(true);
      const result = await api('/api/projects/' + encodeURIComponent(name) + '/backup', { method: 'POST', body: { force } });
      notifyResult(result.message, result.outcome === 'Succeeded' || result.outcome === 'Unchanged');
      await loadProjects();
      await loadVersions();
    } catch (error) {
      showConfigError(error.message);
    } finally {
      setBusy(false);
    }
  }

  async function runOverwrite(versionName) {
    if (!state.selected) return;
    if (!window.confirm('Перезаписать версию ' + versionName + '? Старая копия будет заменена новой атомарно; при сбое старая версия сохраняется.')) {
      return;
    }

    try {
      setBusy(true);
      const result = await api(
        '/api/projects/' + encodeURIComponent(state.selected) + '/versions/' + encodeURIComponent(versionName) + '/overwrite',
        { method: 'POST', body: { force: $('force-editor').checked } });
      notifyResult(result.message, result.outcome === 'Succeeded');
      await loadVersions();
      await loadProjects();
    } catch (error) {
      showConfigError(error.message);
    } finally {
      setBusy(false);
    }
  }

  function setBusy(busy) {
    document.querySelectorAll('button').forEach((button) => {
      if (button.id === 'btn-cancel') return;
      button.disabled = busy;
    });
  }

  function notifyResult(message, ok) {
    const banner = $('settings-message');
    banner.textContent = message;
    banner.className = 'banner ' + (ok ? 'info' : 'error');
  }

  function switchTab(tab) {
    document.querySelectorAll('.tab').forEach((button) => {
      button.classList.toggle('active', button.dataset.tab === tab);
    });
    ['projects', 'versions', 'log', 'settings'].forEach((name) => {
      $('tab-' + name).classList.toggle('hidden', name !== tab);
    });

    if (tab === 'log') loadLog();
    if (tab === 'settings' && !state.settingsLoaded) loadSettings();
  }

  async function loadLog() {
    try {
      const text = await api('/api/log?lines=400');
      const logTail = $('log-tail');
      logTail.textContent = text || '(лог пуст)';
      logTail.scrollTop = logTail.scrollHeight;
    } catch (error) {
      $('log-tail').textContent = 'Не удалось прочитать лог: ' + error.message;
    }
  }

  function splitLines(value) {
    return String(value || '')
      .split(/\r?\n/)
      .map((line) => line.trim())
      .filter((line) => line.length > 0);
  }

  async function loadSettings() {
    try {
      const data = await api('/api/config');
      const config = data.config || {};
      $('cfg-roots').value = (config.projectRoots || []).join('\n');
      $('cfg-share').value = config.shareRoot || '';
      $('cfg-interval').value = config.intervalHours ?? 6;
      $('cfg-stale').value = config.staleDays ?? 7;
      $('cfg-retention').value = config.retentionDays ?? 90;
      $('cfg-depth').value = config.maxScanDepth ?? 3;
      $('cfg-port').value = config.port ?? 5089;
      $('cfg-excluded-folders').value = (config.excludedFolders || []).join('\n');
      $('cfg-excluded-plugins').value = (config.excludedPlugins || []).join('\n');
      $('cfg-share-user').value = config.shareUser || '';
      $('cfg-autostart').checked = Boolean(config.autoStart);
      $('cfg-share-password').value = '';
      $('cfg-share-password').placeholder = data.hasSharePassword ? 'пароль сохранён (введите новый, чтобы заменить)' : 'не задан';
      state.settingsLoaded = true;
    } catch (error) {
      showSettingsMessage('Не удалось загрузить настройки: ' + error.message, false);
    }
  }

  function showSettingsMessage(message, ok) {
    const banner = $('settings-message');
    banner.textContent = message;
    banner.className = 'banner ' + (ok ? 'info' : 'error');
  }

  function readNumber(id, fallback) {
    const value = Number($(id).value);
    return Number.isFinite(value) ? value : fallback;
  }

  async function saveSettings() {
    const config = {
      schemaVersion: 1,
      projectRoots: splitLines($('cfg-roots').value),
      shareRoot: $('cfg-share').value.trim(),
      intervalHours: readNumber('cfg-interval', 6),
      staleDays: readNumber('cfg-stale', 7),
      retentionDays: readNumber('cfg-retention', 90),
      maxScanDepth: readNumber('cfg-depth', 3),
      port: readNumber('cfg-port', 5089),
      excludedFolders: splitLines($('cfg-excluded-folders').value),
      excludedPlugins: splitLines($('cfg-excluded-plugins').value),
      autoStart: $('cfg-autostart').checked,
      shareUser: $('cfg-share-user').value.trim()
    };

    try {
      await api('/api/config', { method: 'PUT', body: config });

      const password = $('cfg-share-password').value;
      if (password) {
        await api('/api/config/secrets', { method: 'PUT', body: { password } });
        $('cfg-share-password').value = '';
      }

      showSettingsMessage('Настройки сохранены.', true);
      await loadProjects();
      await loadSettings();
    } catch (error) {
      showSettingsMessage(error.message, false);
    }
  }

  async function exportSettings() {
    try {
      const response = await fetch('/api/config/export', { headers: { 'X-Agent-Token': token } });
      if (!response.ok) throw new Error('HTTP ' + response.status);
      const blob = await response.blob();
      const url = URL.createObjectURL(blob);
      const link = document.createElement('a');
      link.href = url;
      link.download = 'ue-backup-agent-config.json';
      document.body.appendChild(link);
      link.click();
      link.remove();
      URL.revokeObjectURL(url);
    } catch (error) {
      showSettingsMessage('Экспорт не удался: ' + error.message, false);
    }
  }

  async function importSettings(file) {
    if (!file) return;
    try {
      const text = await file.text();
      await api('/api/config/import', { method: 'POST', body: text, headers: { 'Content-Type': 'application/json' } });
      showSettingsMessage('Настройки импортированы.', true);
      state.settingsLoaded = false;
      await loadSettings();
      await loadProjects();
    } catch (error) {
      showSettingsMessage('Импорт отклонён: ' + error.message, false);
    }
  }

  document.querySelectorAll('.tab').forEach((button) => {
    button.addEventListener('click', () => switchTab(button.dataset.tab));
  });

  $('btn-refresh').addEventListener('click', loadProjects);
  $('btn-backup-selected').addEventListener('click', () => {
    if (!state.selected) {
      showConfigError('Сначала выберите проект в таблице.');
      return;
    }
    runBackup(state.selected);
  });

  $('btn-versions-refresh').addEventListener('click', loadVersions);
  $('btn-log-refresh').addEventListener('click', loadLog);
  $('btn-config-save').addEventListener('click', saveSettings);
  $('btn-config-export').addEventListener('click', exportSettings);
  $('config-import').addEventListener('change', (event) => importSettings(event.target.files[0]));

  $('btn-pause').addEventListener('click', async () => {
    try { await api('/api/control/pause', { method: 'POST' }); await pollStatus(); }
    catch (error) { showConfigError(error.message); }
  });

  $('btn-resume').addEventListener('click', async () => {
    try { await api('/api/control/resume', { method: 'POST' }); await pollStatus(); }
    catch (error) { showConfigError(error.message); }
  });

  $('btn-cancel').addEventListener('click', async () => {
    if (!window.confirm('Отменить копирование? Временный каталог будет удалён, недокопированные файлы потеряны.')) {
      return;
    }
    try {
      await api('/api/control/cancel', { method: 'POST', body: { confirm: true } });
      await pollStatus();
    } catch (error) {
      showConfigError(error.message);
    }
  });

  async function loadVersionFooter() {
    try {
      const data = await api('/api/version');
      $('footer-version').textContent = 'v' + (data.version || '');
    } catch (ignored) { /* optional */ }
  }

  loadProjects();
  pollStatus();
  loadVersionFooter();

  setInterval(pollStatus, 1000);
  setInterval(loadProjects, 10000);
})();
