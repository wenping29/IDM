const API = 'http://127.0.0.1:5279';

const DATA_EXT = new Set([
  'zip', '7z', 'rar', 'tar', 'gz', 'bz2', 'xz', 'zst',
  'tif', 'tiff', 'img', 'shp', 'shx', 'dbf', 'prj', 'geojson', 'gpkg',
  'mbtiles', 'pbf', 'kml', 'kmz', 'gpx',
  'json', 'csv', 'tsv', 'xlsx', 'xls', 'parquet',
  'las', 'laz', 'dem', 'hgt', 'nc', 'hdf', 'h5', 'grd',
  'pdf', 'xml', 'sql', 'txt'
]);

const STATE_TEXT = {
  Pending: '排队中',
  Running: '下载中',
  Completed: '已完成',
  Failed: '失败',
  Canceled: '已取消',
  Paused: '已暂停'
};

const el = (id) => document.getElementById(id);

let activeTab = null;
let scanned = [];
let grabMatches = [];
let busy = false;

init();

async function init() {
  el('submitBtn').addEventListener('click', onSingleSubmit);
  el('grabBtn').addEventListener('click', onGrab);
  el('grabDownload').addEventListener('click', onGrabDownload);
  el('scanBtn').addEventListener('click', onScan);
  el('selectAll').addEventListener('click', toggleAll);
  el('sendSelected').addEventListener('click', onSendSelected);
  el('refreshBtn').addEventListener('click', refreshJobs);
  el('onlyData').addEventListener('change', renderLinks);
  el('urlInput').addEventListener('keydown', (event) => {
    if (event.key === 'Enter') onSingleSubmit();
  });

  await checkHealth();

  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  activeTab = tab;
  if (tab?.url) {
    el('urlInput').value = tab.url;
    el('pageHint').textContent = tab.title || '';
  }

  renderLinks();
  await refreshJobs();
  setInterval(refreshJobs, 1500);
}

async function fetchJson(path, options) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 4000);
  try {
    const response = await fetch(API + path, {
      cache: 'no-store',
      signal: controller.signal,
      ...options
    });
    if (!response.ok) {
      const detail = await response.text().catch(() => '');
      throw new Error(`HTTP ${response.status} ${detail.slice(0, 140)}`);
    }
    return await response.json();
  } finally {
    clearTimeout(timer);
  }
}

async function checkHealth() {
  try {
    await fetchJson('/api/health');
    setConnected(true);
  } catch {
    setConnected(false);
  }
}

async function onSingleSubmit() {
  const url = el('urlInput').value.trim();
  if (!url) {
    el('urlInput').focus();
    return;
  }

  await guard(async () => {
    const result = await chrome.runtime.sendMessage({ type: 'submit', url });
    if (!result?.ok) throw new Error(result?.error || '提交失败');
    el('pageHint').textContent = `已加入队列：${basename(url)}`;
    setConnected(true);
    await refreshJobs();
  });
}

async function guard(action) {
  if (busy) return;
  busy = true;
  el('submitBtn').disabled = true;
  try {
    await action();
  } catch (error) {
    el('pageHint').textContent = String(error?.message || error);
    setConnected(false);
  } finally {
    busy = false;
    el('submitBtn').disabled = false;
  }
}

async function onGrab() {
  const startUrl = el('urlInput').value.trim();
  if (!startUrl) {
    el('urlInput').focus();
    return;
  }

  // 规则默认给一组常见数据格式；空格也当分隔符，方便直接粘贴。
  const patterns = (el('grabPattern').value || '*.tif,*.zip')
    .split(/[,;\s]+/)
    .filter(Boolean);

  const depth = Math.max(0, Math.min(6, Number(el('grabDepth').value) || 0));
  const button = el('grabBtn');

  button.disabled = true;
  el('grabDownload').disabled = true;
  el('grabSummary').textContent = '扫描中…';

  try {
    const result = await grabFetch('/api/grab', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ startUrl, patterns, maxDepth: depth })
    });

    grabMatches = result.matches || [];
    const stats = result.stats || {};

    const parts = [`扫描 ${stats.pages || 0} 页`, `匹配 ${grabMatches.length} 个`];
    if (stats.truncated) parts.push('已达上限');
    if (stats.errors) parts.push(`失败 ${stats.errors}`);

    el('grabSummary').textContent = parts.join(' · ');
    el('grabDownload').disabled = grabMatches.length === 0;
    setConnected(true);
  } catch (error) {
    el('grabSummary').textContent = '抓取失败：' + String(error?.message || error);
  } finally {
    button.disabled = false;
  }
}

async function onGrabDownload() {
  if (grabMatches.length === 0) return;

  const button = el('grabDownload');
  button.disabled = true;
  el('grabSummary').textContent = `提交 ${grabMatches.length} 个任务…`;

  try {
    const result = await fetchJson('/api/downloads/batch', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ urls: grabMatches.map((item) => item.url) })
    });

    el('grabSummary').textContent = `已受理 ${result.accepted} 个任务`;
    await refreshJobs();
  } catch (error) {
    el('grabSummary').textContent = '提交失败：' + String(error?.message || error);
  } finally {
    button.disabled = false;
  }
}

// 抓取要跑几十秒（逐页解析），不能用普通请求的 4 秒超时。
async function grabFetch(path, options) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 90000);

  try {
    const response = await fetch(API + path, {
      cache: 'no-store',
      signal: controller.signal,
      ...options
    });

    if (!response.ok) {
      const detail = await response.text().catch(() => '');
      throw new Error(`HTTP ${response.status} ${detail.slice(0, 140)}`);
    }

    return await response.json();
  } finally {
    clearTimeout(timer);
  }
}

async function onScan() {
  if (!activeTab?.id) {
    el('scanSummary').textContent = '当前标签页不可访问';
    return;
  }

  try {
    const [injection] = await chrome.scripting.executeScript({
      target: { tabId: activeTab.id },
      func: collectPageLinks
    });
    scanned = Array.isArray(injection?.result) ? injection.result : [];
    renderLinks();
  } catch (error) {
    el('scanSummary').textContent = '扫描失败：' + String(error?.message || error);
  }
}

function collectPageLinks() {
  const found = [];
  const seen = new Set();

  const add = (raw, kind) => {
    if (!raw) return;
    if (/^(data|blob|javascript|mailto):/i.test(raw)) return;

    let absolute;
    try {
      absolute = new URL(raw, location.href).href;
    } catch {
      return;
    }

    if (!/^https?:/i.test(absolute)) return;
    if (seen.has(absolute)) return;

    seen.add(absolute);
    found.push({ url: absolute, kind });
  };

  document.querySelectorAll('a[href]').forEach((a) => add(a.href, 'link'));
  document.querySelectorAll('img[src], img[data-src]').forEach((img) =>
    add(img.currentSrc || img.src || img.dataset.src, 'image'));
  document.querySelectorAll('video[src], audio[src], source[src]').forEach((media) =>
    add(media.currentSrc || media.src, 'media'));
  document.querySelectorAll('[data-url]').forEach((node) => add(node.dataset.url, 'data'));

  return found;
}

function renderLinks() {
  const onlyData = el('onlyData').checked;
  const visible = onlyData ? scanned.filter((item) => isDataFile(item.url)) : scanned;

  el('scanSummary').textContent = scanned.length === 0
    ? '尚未扫描'
    : `共 ${scanned.length} 个，显示 ${visible.length} 个`;

  const list = el('linkList');
  list.textContent = '';

  if (visible.length === 0) {
    const empty = document.createElement('li');
    empty.className = 'empty';
    empty.textContent = scanned.length === 0
      ? '点击上方按钮扫描当前页面'
      : '没有扩展名匹配数据文件的链接';
    list.appendChild(empty);
    return;
  }

  for (const item of visible.slice(0, 300)) {
    const li = document.createElement('li');

    const box = document.createElement('input');
    box.type = 'checkbox';
    box.dataset.url = item.url;

    const name = document.createElement('span');
    name.className = 'name';
    name.textContent = basename(item.url);
    name.title = item.url;

    const tag = document.createElement('span');
    tag.className = 'tag';
    tag.textContent = extOf(item.url) || item.kind;

    li.append(box, name, tag);
    list.appendChild(li);
  }
}

function toggleAll() {
  const boxes = Array.from(el('linkList').querySelectorAll('input[type=checkbox]'));
  if (boxes.length === 0) return;

  const selectAll = boxes.some((box) => !box.checked);
  boxes.forEach((box) => { box.checked = selectAll; });
}

async function onSendSelected() {
  const urls = Array.from(el('linkList').querySelectorAll('input[type=checkbox]:checked'))
    .map((box) => box.dataset.url);

  if (urls.length === 0) {
    el('scanSummary').textContent = '先勾选要下载的链接';
    return;
  }

  const button = el('sendSelected');
  button.disabled = true;

  let current = 0;
  let failed = 0;

  for (const url of urls) {
    current++;
    el('scanSummary').textContent = `提交中 ${current}/${urls.length}`;
    try {
      const result = await chrome.runtime.sendMessage({ type: 'submit', url });
      if (!result?.ok) failed++;
    } catch {
      failed++;
    }
  }

  button.disabled = false;
  el('scanSummary').textContent = failed === 0
    ? `已提交 ${urls.length} 个任务`
    : `提交 ${urls.length} 个，失败 ${failed} 个`;

  setConnected(failed === 0);
  await refreshJobs();
}

async function refreshJobs() {
  try {
    const jobs = await fetchJson('/api/downloads');
    setConnected(true);
    renderJobs(jobs);
  } catch {
    setConnected(false);
  }
}

function renderJobs(jobs) {
  const list = el('jobList');
  list.textContent = '';

  if (!Array.isArray(jobs) || jobs.length === 0) {
    const empty = document.createElement('li');
    empty.className = 'empty';
    empty.textContent = '暂无任务';
    list.appendChild(empty);
    return;
  }

  for (const job of jobs.slice(0, 6)) {
    const li = document.createElement('li');

    const head = document.createElement('div');
    head.className = 'job-head';

    const name = document.createElement('span');
    name.className = 'name';
    name.textContent = basename(job.file);
    name.title = job.file || job.url;

    const state = document.createElement('span');
    state.className = 'job-state ' + stateClass(job.status);
    state.textContent = STATE_TEXT[job.status] || job.status || '';

    const actions = document.createElement('span');
    actions.className = 'job-actions';

    if (job.resumable) {
      const resume = document.createElement('button');
      resume.className = 'ghost tiny';
      resume.textContent = '继续';
      resume.title = '从上次进度接着下';
      resume.addEventListener('click', () => onResume(job.id, resume));
      actions.appendChild(resume);
    }

    actions.appendChild(state);
    head.append(name, actions);

    const track = document.createElement('div');
    track.className = 'track';

    const fill = document.createElement('div');
    fill.className = 'fill';
    fill.style.width = Math.max(0, Math.min(100, job.percent || 0)).toFixed(1) + '%';
    track.appendChild(fill);

    const meta = document.createElement('div');
    meta.className = 'job-meta';
    meta.textContent = metaText(job);

    const hashBadge = buildHashBadge(job);
    if (hashBadge) meta.appendChild(hashBadge);

    li.append(head, track, meta);
    list.appendChild(li);
  }
}

function metaText(job) {
  const parts = [];

  if (job.total > 0) {
    parts.push(`${formatBytes(job.downloaded)} / ${formatBytes(job.total)}`);
  } else {
    parts.push(formatBytes(job.downloaded));
  }

  parts.push(`${(job.percent || 0).toFixed(1)}%`);

  if (job.status === 'Running' && job.speed > 0) {
    parts.push(`${formatBytes(job.speed)}/s`);
  }

  if (job.segments > 0) parts.push(`${job.segments} 段`);
  if (job.error) parts.push(String(job.error).slice(0, 60));

  return parts.join('  ·  ');
}

function setConnected(ok) {
  const pill = el('status');
  pill.textContent = ok ? '本地服务已连接' : '本地服务未启动';
  pill.className = 'pill ' + (ok ? 'ok' : 'bad');
}

function basename(value) {
  if (!value) return '';
  const cleaned = String(value).split(/[?#]/)[0];
  const parts = cleaned.split(/[\\/]/).filter(Boolean);
  const last = parts.length > 0 ? parts[parts.length - 1] : cleaned;
  try {
    return decodeURIComponent(last);
  } catch {
    return last;
  }
}

function extOf(url) {
  const name = basename(url);
  const index = name.lastIndexOf('.');
  return index > 0 ? name.slice(index + 1).toLowerCase() : '';
}

function isDataFile(url) {
  return DATA_EXT.has(extOf(url));
}

function formatBytes(bytes) {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 B';
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let value = bytes;
  let unit = 0;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit++;
  }
  return (unit === 0 ? value.toFixed(0) : value.toFixed(1)) + ' ' + units[unit];
}

function stateClass(status) {
  if (status === 'Failed') return 'failed';
  if (status === 'Completed') return 'completed';
  if (status === 'Paused') return 'paused';
  return '';
}

async function onResume(id, button) {
  button.disabled = true;
  try {
    await fetchJson(`/api/downloads/${encodeURIComponent(id)}/resume`, { method: 'POST' });
    await refreshJobs();
  } catch (error) {
    el('pageHint').textContent = '续传失败：' + String(error?.message || error);
  } finally {
    button.disabled = false;
  }
}

function buildHashBadge(job) {
  if (job.hashVerified === true) {
    return makeBadge('ok', `${String(job.expectedHash?.algorithm || 'hash').toUpperCase()} 通过`);
  }

  if (job.hashVerified === false) {
    return makeBadge('bad', '校验不通过');
  }

  if (job.expectedHash) {
    return makeBadge('pending', '待校验');
  }

  return null;
}

function makeBadge(kind, text) {
  const badge = document.createElement('span');
  badge.className = 'hash-badge ' + kind;
  badge.textContent = text;
  return badge;
}
