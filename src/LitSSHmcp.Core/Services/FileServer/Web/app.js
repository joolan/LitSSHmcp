(() => {
  'use strict';

  const state = {
    path: '',
    session: null,
    entries: [],
    selected: new Set(),
    sort: { key: 'name', dir: 1 },
    search: '',
    uploads: [],
    runningUploads: 0,
    maxUploads: 3,
    afterLogin: null
  };

  const el = {};
  let dragDepth = 0;

  function cacheElements() {
    for (const id of [
      'root-name', 'server-url', 'auth-state', 'btn-enable-upload', 'btn-logout',
      'breadcrumb', 'search', 'btn-refresh', 'btn-upload-file', 'btn-upload-folder',
      'btn-download-selected', 'btn-download-files', 'file-table', 'file-body',
      'select-all', 'empty', 'loading', 'upload-panel', 'upload-list',
      'btn-upload-clear', 'drop-overlay', 'login-modal', 'login-form', 'password',
      'login-error', 'btn-login-cancel', 'file-input', 'folder-input'
    ]) {
      el[id.replace(/-/g, '_')] = document.getElementById(id);
    }
  }

  // ---------- 基础工具 ----------

  function h(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined) node.textContent = text;
    return node;
  }

  function joinPath(base, relative) {
    const left = (base || '').replace(/^\/+|\/+$/g, '');
    const right = (relative || '').replace(/^\/+/, '');
    if (!left) return right;
    if (!right) return left;
    return left + '/' + right;
  }

  function encodePath(path) {
    if (!path) return '';
    return path.split('/').filter(Boolean).map(encodeURIComponent).join('/');
  }

  function formatSize(bytes) {
    if (bytes === null || bytes === undefined || bytes < 0) return '—';
    if (bytes < 1024) return bytes + ' B';
    const units = ['KB', 'MB', 'GB', 'TB', 'PB'];
    let value = bytes / 1024;
    let index = 0;
    while (value >= 1024 && index < units.length - 1) {
      value /= 1024;
      index++;
    }
    return (value >= 100 ? value.toFixed(0) : value.toFixed(1)) + ' ' + units[index];
  }

  function formatDate(value) {
    if (!value) return '';
    const date = new Date(value);
    if (Number.isNaN(date.getTime())) return '';
    return date.toLocaleString('zh-CN', { hour12: false });
  }

  function downloadUrl(url) {
    const link = document.createElement('a');
    link.href = url;
    link.download = '';
    document.body.appendChild(link);
    link.click();
    link.remove();
  }

  async function fetchSession() {
    try {
      const response = await fetch('/api/session', {
        credentials: 'same-origin',
        cache: 'no-store'
      });
      if (!response.ok) return null;
      return await response.json();
    } catch {
      return null;
    }
  }

  async function getJson(url, options) {
    try {
      const response = await fetch(url, Object.assign({
        credentials: 'same-origin',
        cache: 'no-store'
      }, options || {}));
      let data = null;
      const text = await response.text();
      if (text) {
        try { data = JSON.parse(text); } catch { data = null; }
      }
      return { ok: response.ok, status: response.status, data, headers: response.headers };
    } catch (error) {
      return { ok: false, status: 0, data: { error: String(error) }, headers: null };
    }
  }

  async function postJson(url, body) {
    return getJson(url, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body || {})
    });
  }

  // ---------- 会话与权限 ----------

  function updateAuthUi() {
    const session = state.session;
    if (!session) return;

    state.maxUploads = Math.max(1, Number(session.maxConcurrentUploads) || 3);
    el.root_name.textContent = session.rootName || '文件服务器';
    el.server_url.textContent = location.origin;

    if (session.canUpload) {
      el.auth_state.textContent = session.authenticated ? '已登录 · 可上传' : '可上传';
      el.auth_state.className = 'pill ok';
    } else if (session.allowUpload && session.passwordRequired) {
      el.auth_state.textContent = '只读 · 点击「开启上传」';
      el.auth_state.className = 'pill';
    } else {
      el.auth_state.textContent = '只读';
      el.auth_state.className = 'pill';
    }

    toggle(el.btn_enable_upload, Boolean(session.allowUpload && !session.canUpload));
    toggle(el.btn_logout, Boolean(session.authenticated));
    toggle(el.btn_upload_file, Boolean(session.canUpload));
    toggle(el.btn_upload_folder, Boolean(session.canUpload));
    updateSelectionUi();
  }

  function toggle(node, visible) {
    node.classList.toggle('hidden', !visible);
  }

  // ---------- 目录与列表 ----------

  async function loadList(path) {
    state.path = path || '';
    state.search = '';
    el.search.value = '';
    state.selected.clear();
    showLoading(true);
    const result = await getJson('/api/list?path=' + encodePath(state.path));
    showLoading(false);

    if (!result.ok || !result.data) {
      state.entries = [];
      el.file_body.innerHTML = '';
      el.empty.textContent = result.data && result.data.error
        ? result.data.error
        : '目录加载失败。';
      el.empty.classList.remove('hidden');
      return;
    }

    state.entries = Array.isArray(result.data.entries) ? result.data.entries : [];
    if (result.data.rootName) {
      el.root_name.textContent = result.data.rootName;
    }
    renderBreadcrumb(result.data);
    renderEntries();
  }

  function renderBreadcrumb(info) {
    el.breadcrumb.innerHTML = '';
    const rootLabel = (state.session && state.session.rootName) || info.rootName || '根目录';
    const rootButton = h('button', '', rootLabel);
    rootButton.type = 'button';
    rootButton.addEventListener('click', () => loadList(''));
    el.breadcrumb.appendChild(rootButton);

    const segments = state.path ? state.path.split('/').filter(Boolean) : [];
    let accumulated = '';
    segments.forEach((segment, index) => {
      el.breadcrumb.appendChild(h('span', 'sep', '/'));
      accumulated = joinPath(accumulated, segment);
      if (index === segments.length - 1) {
        el.breadcrumb.appendChild(h('span', 'current', segment));
      } else {
        const target = accumulated;
        const button = h('button', '', segment);
        button.type = 'button';
        button.addEventListener('click', () => loadList(target));
        el.breadcrumb.appendChild(button);
      }
    });
  }

  function visibleEntries() {
    const keyword = state.search.trim().toLowerCase();
    let list = state.entries;
    if (keyword) {
      list = list.filter(entry => entry.name.toLowerCase().includes(keyword));
    }

    const sortKey = state.sort.key;
    const direction = state.sort.dir;
    return list.slice().sort((left, right) => {
      if (left.directory !== right.directory) {
        return left.directory ? -1 : 1;
      }
      let result;
      if (sortKey === 'size') {
        result = (left.size || 0) - (right.size || 0);
      } else if (sortKey === 'modified') {
        result = new Date(left.modified) - new Date(right.modified);
      } else {
        result = left.name.localeCompare(right.name, 'zh-CN', { numeric: true });
      }
      return result * direction;
    });
  }

  function renderEntries() {
    const list = visibleEntries();
    el.file_body.innerHTML = '';

    if (list.length === 0) {
      el.empty.textContent = state.search ? '没有匹配的文件或文件夹。' : '此目录为空。';
      el.empty.classList.remove('hidden');
    } else {
      el.empty.classList.add('hidden');
    }

    const session = state.session || {};
    for (const entry of list) {
      const row = h('tr');
      if (state.selected.has(entry.path)) row.classList.add('selected');

      // 选择
      const checkCell = h('td', 'col-check');
      const checkbox = document.createElement('input');
      checkbox.type = 'checkbox';
      checkbox.checked = state.selected.has(entry.path);
      checkbox.setAttribute('aria-label', '选择 ' + entry.name);
      checkbox.addEventListener('change', () => {
        if (checkbox.checked) state.selected.add(entry.path);
        else state.selected.delete(entry.path);
        row.classList.toggle('selected', checkbox.checked);
        updateSelectionUi();
      });
      checkCell.appendChild(checkbox);
      row.appendChild(checkCell);

      // 名称
      const nameCell = h('td', 'col-name');
      const nameWrap = h('div', 'name-cell');
      nameWrap.appendChild(h('span', 'icon', entry.directory ? '📁' : '📄'));
      const nameButton = h('button', 'name' + (entry.directory ? ' dir' : ''), entry.name);
      nameButton.type = 'button';
      nameButton.title = entry.path;
      nameButton.addEventListener('click', () => {
        if (entry.directory) loadList(entry.path);
        else downloadFile(entry.path);
      });
      nameWrap.appendChild(nameButton);
      nameCell.appendChild(nameWrap);
      row.appendChild(nameCell);

      row.appendChild(h('td', 'col-size', entry.directory ? '—' : formatSize(entry.size)));
      row.appendChild(h('td', 'col-time', formatDate(entry.modified)));

      // 操作
      const actionCell = h('td', 'col-action');
      const actions = h('div', 'row-actions');
      if (entry.directory) {
        if (session.allowDownload) {
          const loopFirst = session.folderDownloadMode !== 'zip';
          actions.appendChild(smallButton('逐个', () => downloadFolderFiles(entry.path),
            loopFirst ? 'primary' : 'ghost'));
        }
        if (session.allowFolderZip) {
          const zipFirst = session.folderDownloadMode === 'zip';
          actions.appendChild(smallButton('ZIP', () => downloadZip(entry.path),
            zipFirst ? 'primary' : 'ghost'));
        }
      } else if (session.allowDownload) {
        actions.appendChild(smallButton('下载', () => downloadFile(entry.path), 'primary'));
      }
      actionCell.appendChild(actions);
      row.appendChild(actionCell);

      el.file_body.appendChild(row);
    }

    updateSelectAll(list);
    updateSelectionUi();
  }

  function smallButton(label, handler, variant) {
    const button = h('button', 'btn small ' + (variant || ''), label);
    button.type = 'button';
    button.addEventListener('click', event => {
      event.stopPropagation();
      handler();
    });
    return button;
  }

  function updateSelectAll(list) {
    if (!el.select_all) return;
    if (!list || list.length === 0) {
      el.select_all.checked = false;
      el.select_all.indeterminate = false;
      return;
    }
    const selectedCount = list.filter(entry => state.selected.has(entry.path)).length;
    el.select_all.checked = selectedCount === list.length;
    el.select_all.indeterminate = selectedCount > 0 && selectedCount < list.length;
  }

  function updateSelectionUi() {
    const session = state.session || {};
    const selected = state.entries.filter(entry => state.selected.has(entry.path));
    const hasSelection = selected.length > 0;
    const hasDirectory = selected.some(entry => entry.directory);

    toggle(el.btn_download_selected,
      hasSelection && Boolean(session.allowDownload && session.allowFolderZip));
    toggle(el.btn_download_files,
      hasSelection && !hasDirectory && Boolean(session.allowDownload));
  }

  function showLoading(value) {
    el.loading.classList.toggle('hidden', !value);
    if (value) el.empty.classList.add('hidden');
  }

  // ---------- 下载 ----------

  function downloadFile(path) {
    downloadUrl('/api/download?path=' + encodePath(path));
  }

  async function downloadZip(path) {
    const url = '/api/zip?path=' + encodePath(path);
    const head = await fetch(url, { method: 'HEAD', credentials: 'same-origin' });
    if (!head.ok) {
      alert('ZIP 下载失败：HTTP ' + head.status);
      return;
    }
    if (head.headers.get('X-LitSSH-Zip-Warning') === '1') {
      const entries = Number(head.headers.get('X-LitSSH-Zip-Entries') || 0);
      const bytes = Number(head.headers.get('X-LitSSH-Zip-Bytes') || 0);
      const message = '该文件夹包含 ' + entries + ' 个文件（原始大小约 ' + formatSize(bytes) +
        '）。\nZIP 生成可能需要较长时间，是否继续？';
      if (!confirm(message)) return;
    }
    downloadUrl(url);
  }

  async function downloadSelectedZip() {
    const selected = state.entries.filter(entry => state.selected.has(entry.path));
    if (selected.length === 0) return;

    const result = await postJson('/api/zip-ticket', {
      base: state.path,
      paths: selected.map(entry => entry.path)
    });
    if (!result.ok || !result.data || !result.data.ticket) {
      alert((result.data && result.data.error) || 'ZIP 票据生成失败。');
      return;
    }

    if (result.data.warning) {
      const message = '所选内容包含 ' + result.data.entries + ' 个文件（原始大小约 ' +
        formatSize(result.data.bytes) + '）。\nZIP 生成可能需要较长时间，是否继续？';
      if (!confirm(message)) return;
    }

    downloadUrl('/api/zip?ticket=' + encodeURIComponent(result.data.ticket));
  }

  function downloadSelectedFiles() {
    const selected = state.entries.filter(entry => state.selected.has(entry.path));
    const files = selected.filter(entry => !entry.directory);
    if (files.length === 0) {
      alert('没有可逐个下载的文件。');
      return;
    }
    if (files.length !== selected.length) {
      alert('逐个下载只支持文件，已忽略 ' + (selected.length - files.length) + ' 个文件夹。');
    }
    triggerSequentialDownloads(files.map(entry => entry.path));
  }

  async function downloadFolderFiles(path) {
    const result = await getJson('/api/list?path=' + encodePath(path));
    if (!result.ok || !result.data) {
      alert((result.data && result.data.error) || '无法读取文件夹。');
      return;
    }
    const files = (result.data.entries || []).filter(entry => !entry.directory);
    const folders = (result.data.entries || []).filter(entry => entry.directory);
    if (files.length === 0) {
      alert('该文件夹当前层没有文件（子文件夹不会被逐个下载）。');
      return;
    }
    const extra = folders.length > 0 ? '\n将忽略 ' + folders.length + ' 个子文件夹。' : '';
    if (!confirm('将逐个下载 ' + files.length + ' 个文件，浏览器可能拦截多文件下载。' + extra +
        '\n是否继续？')) {
      return;
    }
    triggerSequentialDownloads(files.map(entry => entry.path));
  }

  function triggerSequentialDownloads(paths) {
    paths.forEach((path, index) => {
      setTimeout(() => downloadFile(path), index * 300);
    });
  }

  // ---------- 上传 ----------

  function enqueueUploads(items) {
    if (!items || items.length === 0) return;
    const session = state.session;
    if (!session || !session.canUpload) {
      if (session && session.allowUpload && session.passwordRequired) {
        openLogin(() => enqueueUploads(items));
      } else {
        alert('服务器未开启上传。');
      }
      return;
    }

    for (const item of items) {
      state.uploads.push({
        id: (window.crypto && crypto.randomUUID ? crypto.randomUUID()
          : String(Date.now()) + Math.random()),
        file: item.file,
        relative: item.relative || item.file.name,
        status: '等待中',
        progress: 0,
        failed: false
      });
    }
    renderUploads();
    pumpUploads();
  }

  function pumpUploads() {
    if (!state.session || !state.session.canUpload) return;
    while (state.runningUploads < state.maxUploads) {
      const next = state.uploads.find(item => item.status === '等待中');
      if (!next) break;
      state.runningUploads++;
      next.status = '上传中';
      renderUploads();
      uploadOne(next).finally(() => {
        state.runningUploads--;
        renderUploads();
        pumpUploads();
      });
    }
  }

  function uploadOne(item) {
    return new Promise(resolve => {
      const relative = joinPath(state.path, item.relative);
      const url = '/api/upload?path=' + encodePath(relative) + '&overwrite=0';
      const xhr = new XMLHttpRequest();
      xhr.open('PUT', url, true);
      xhr.setRequestHeader('Content-Type', 'application/octet-stream');
      if (state.session && state.session.csrfToken) {
        xhr.setRequestHeader('X-CSRF-Token', state.session.csrfToken);
      }

      xhr.upload.onprogress = event => {
        if (event.lengthComputable && event.total > 0) {
          item.progress = Math.round(event.loaded / event.total * 100);
          renderUploads();
        }
      };

      xhr.onload = () => {
        if (xhr.status >= 200 && xhr.status < 300) {
          item.progress = 100;
          item.status = '完成';
          try {
            const data = JSON.parse(xhr.responseText || '{}');
            if (data.renamed) item.status = '完成（已重命名）';
          } catch { /* ignore */ }
          loadList(state.path);
        } else {
          item.failed = true;
          let message = '失败（HTTP ' + xhr.status + '）';
          try {
            const data = JSON.parse(xhr.responseText || '{}');
            if (data.error) message = data.error;
          } catch { /* ignore */ }
          item.status = message;
          if (xhr.status === 401) {
            openLogin(() => enqueueUploads([{ file: item.file, relative: item.relative }]));
          }
        }
        resolve();
      };

      xhr.onerror = () => {
        item.failed = true;
        item.status = '网络错误';
        resolve();
      };

      xhr.ontimeout = () => {
        item.failed = true;
        item.status = '超时';
        resolve();
      };

      xhr.send(item.file);
    });
  }

  function renderUploads() {
    if (state.uploads.length === 0) {
      el.upload_panel.classList.add('hidden');
      return;
    }
    el.upload_panel.classList.remove('hidden');
    el.upload_list.innerHTML = '';

    for (const item of state.uploads) {
      const container = h('div', 'upload-item');
      const line = h('div', 'upload-line');
      line.appendChild(h('span', 'upload-name', item.relative));
      const statusClass = 'upload-status' + (item.failed ? ' err'
        : item.status === '完成' || item.status.indexOf('完成') === 0 ? ' ok' : '');
      line.appendChild(h('span', statusClass, item.status));
      container.appendChild(line);

      const progress = h('div', 'progress');
      const bar = h('span');
      bar.style.width = Math.max(0, Math.min(100, item.progress || 0)) + '%';
      progress.appendChild(bar);
      container.appendChild(progress);
      el.upload_list.appendChild(container);
    }
  }

  // ---------- 登录 ----------

  function openLogin(afterLogin) {
    state.afterLogin = typeof afterLogin === 'function' ? afterLogin : null;
    el.login_error.classList.add('hidden');
    el.password.value = '';
    el.login_modal.classList.remove('hidden');
    setTimeout(() => el.password.focus(), 30);
  }

  function closeLogin() {
    el.login_modal.classList.add('hidden');
    el.password.value = '';
    state.afterLogin = null;
  }

  async function submitLogin(event) {
    event.preventDefault();
    const password = el.password.value;
    if (!password) return;

    el.login_error.classList.add('hidden');
    const result = await postJson('/api/login', { password });
    if (!result.ok) {
      el.login_error.textContent = (result.data && result.data.error) ||
        ('登录失败（HTTP ' + result.status + '）');
      el.login_error.classList.remove('hidden');
      return;
    }

    el.login_modal.classList.add('hidden');
    el.password.value = '';
    const after = state.afterLogin;
    state.afterLogin = null;
    state.session = await fetchSession();
    updateAuthUi();
    if (after) after();
  }

  async function logout() {
    await postJson('/api/logout', {});
    state.session = await fetchSession();
    updateAuthUi();
    await loadList(state.path);
  }

  // ---------- 拖拽上传 ----------

  function hasFiles(event) {
    if (!event.dataTransfer) return false;
    return Array.from(event.dataTransfer.types || []).indexOf('Files') >= 0;
  }

  async function readEntry(entry, prefix, output) {
    if (!entry) return;
    if (entry.isFile) {
      const file = await new Promise((resolve, reject) => entry.file(resolve, reject));
      output.push({ file, relative: joinPath(prefix, file.name) });
      return;
    }
    if (entry.isDirectory) {
      const reader = entry.createReader();
      const children = [];
      while (true) {
        const batch = await new Promise((resolve, reject) => reader.readEntries(resolve, reject));
        if (!batch || batch.length === 0) break;
        children.push(...batch);
      }
      for (const child of children) {
        await readEntry(child, joinPath(prefix, entry.name), output);
      }
    }
  }

  async function collectDroppedFiles(dataTransfer) {
    const items = Array.from(dataTransfer.items || []);
    const entries = items
      .map(item => item.webkitGetAsEntry ? item.webkitGetAsEntry() : null)
      .filter(Boolean);

    if (entries.length > 0) {
      const output = [];
      for (const entry of entries) {
        await readEntry(entry, '', output);
      }
      return output;
    }

    return Array.from(dataTransfer.files || []).map(file => ({
      file,
      relative: file.name
    }));
  }

  // ---------- 事件绑定 ----------

  function bindEvents() {
    el.btn_refresh.addEventListener('click', () => loadList(state.path));

    el.search.addEventListener('input', () => {
      state.search = el.search.value;
      renderEntries();
    });

    el.select_all.addEventListener('change', () => {
      const list = visibleEntries();
      if (el.select_all.checked) {
        for (const entry of list) state.selected.add(entry.path);
      } else {
        for (const entry of list) state.selected.delete(entry.path);
      }
      renderEntries();
    });

    for (const header of document.querySelectorAll('th.sortable')) {
      header.addEventListener('click', () => {
        const key = header.getAttribute('data-sort');
        if (!key) return;
        if (state.sort.key === key) state.sort.dir = -state.sort.dir;
        else {
          state.sort.key = key;
          state.sort.dir = 1;
        }
        renderEntries();
      });
    }

    el.btn_download_selected.addEventListener('click', downloadSelectedZip);
    el.btn_download_files.addEventListener('click', downloadSelectedFiles);

    el.btn_upload_file.addEventListener('click', () => el.file_input.click());
    el.btn_upload_folder.addEventListener('click', () => el.folder_input.click());

    el.file_input.addEventListener('change', () => {
      const files = Array.from(el.file_input.files || []);
      el.file_input.value = '';
      enqueueUploads(files.map(file => ({ file, relative: file.name })));
    });

    el.folder_input.addEventListener('change', () => {
      const files = Array.from(el.folder_input.files || []);
      el.folder_input.value = '';
      enqueueUploads(files.map(file => ({
        file,
        relative: file.webkitRelativePath || file.name
      })));
    });

    el.btn_upload_clear.addEventListener('click', () => {
      state.uploads = state.uploads.filter(item => item.status.indexOf('完成') !== 0);
      renderUploads();
    });

    el.btn_enable_upload.addEventListener('click', () => openLogin(null));
    el.btn_logout.addEventListener('click', logout);
    el.btn_login_cancel.addEventListener('click', closeLogin);
    el.login_form.addEventListener('submit', submitLogin);
    el.password.addEventListener('keydown', event => {
      if (event.key === 'Escape') closeLogin();
    });

    document.addEventListener('keydown', event => {
      if (event.key === 'Escape' && !el.login_modal.classList.contains('hidden')) {
        closeLogin();
      }
    });

    // 拖拽
    document.addEventListener('dragenter', event => {
      if (!hasFiles(event)) return;
      event.preventDefault();
      dragDepth++;
      el.drop_overlay.classList.remove('hidden');
    });
    document.addEventListener('dragover', event => {
      if (!hasFiles(event)) return;
      event.preventDefault();
      event.dataTransfer.dropEffect = 'copy';
    });
    document.addEventListener('dragleave', event => {
      if (!hasFiles(event)) return;
      dragDepth = Math.max(0, dragDepth - 1);
      if (dragDepth === 0) el.drop_overlay.classList.add('hidden');
    });
    document.addEventListener('drop', async event => {
      if (!hasFiles(event)) return;
      event.preventDefault();
      dragDepth = 0;
      el.drop_overlay.classList.add('hidden');
      const items = await collectDroppedFiles(event.dataTransfer);
      if (items.length > 0) enqueueUploads(items);
    });
  }

  // ---------- 启动 ----------

  async function init() {
    cacheElements();
    bindEvents();
    if (el.server_url) el.server_url.textContent = location.origin;

    const session = await fetchSession();
    if (!session) {
      el.empty.textContent = '无法连接文件服务器，请确认服务仍在运行。';
      el.empty.classList.remove('hidden');
      return;
    }

    state.session = session;
    updateAuthUi();
    await loadList('');
  }

  document.addEventListener('DOMContentLoaded', init);
})();
