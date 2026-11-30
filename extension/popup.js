'use strict';

const DATA_EXT = new Set([
  'zip', '7z', 'rar', 'tar', 'gz', 'bz2', 'xz', 'zst',
  'tif', 'tiff', 'img', 'shp', 'shx', 'dbf', 'prj', 'geojson', 'gpkg',
  'mbtiles', 'pbf', 'kml', 'kmz', 'gpx',
  'json', 'csv', 'tsv', 'xlsx', 'xls', 'parquet',
  'las', 'laz', 'dem', 'hgt', 'nc', 'hdf', 'h5', 'grd',
  'pdf', 'xml', 'sql', 'txt'
]);

const STATE_TEXT = {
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

  setStatus('浏览器直连', 'ok');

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

async function send(type, payload = {}) {
  const result = await chrome.runtime.sendMessage({ type, ...payload });
  if (!result?.ok) throw new Error(result?.error || '后台处理失败');
  return result.data;
}

async function onSingleSubmit() {
  const url = el('urlInput').value.trim();
  if (!url) {
    el('urlInput').focus();
    return;
  }

  await guard(async () => {
    const job = await send('submit', { url });
    el('pageHint').textContent = `已开始下载：${job.file || basename(url)}`;
    setStatus('浏览器直连', 'ok');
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
    setStatus('下载启动失败', 'bad');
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
    const result = await send('grab', { startUrl, patterns, maxDepth: depth });

    grabMatches = result.matches || [];
    const stats = result.stats || {};

    const parts = [`扫描 ${stats.pages || 0} 页`, `匹配 ${grabMatches.length} 个`];
    if (stats.truncated) parts.push('已达上限');
    if (stats.errors) parts.push(`失败 ${stats.errors}`);

    el('grabSummary').textContent = parts.join(' · ');
    el('grabDownload').disabled = grabMatches.length === 0;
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
  el('grabSummary').textContent = `启动 ${grabMatches.length} 个下载…`;

  try {
    const result = await send('downloadBatch', { urls: grabMatches.map((item) => item.url) });
    const suffix = result.failed ? `，失败 ${result.failed} 个` : '';
    el('grabSummary').textContent = `已启动 ${result.accepted} 个下载${suffix}`;
    await refreshJobs();
  } catch (error) {
    el('grabSummary').textContent = '提交失败：' + String(error?.message || error);
  } finally {
    button.disabled = false;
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
  el('scanSummary').textContent = `启动 ${urls.length} 个下载…`;

  try {
    const result = await send('downloadBatch', { urls });
    const suffix = result.failed ? `，失败 ${result.failed} 个` : '';
    el('scanSummary').textContent = `已启动 ${result.accepted} 个下载${suffix}`;
  } catch (error) {
    el('scanSummary').textContent = '提交失败：' + String(error?.message || error);
  } finally {
    button.disabled = false;
    await refreshJobs();
  }
}

async function refreshJobs() {
  try {
    renderJobs(await send('list'));
    setStatus('浏览器直连', 'ok');
  } catch {
    setStatus('任务读取失败', 'bad');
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
    name.title = job.url || job.file;

    const actions = document.createElement('span');
    actions.className = 'job-actions';

    if (job.resumable) {
      const resume = document.createElement('button');
      resume.className = 'ghost tiny';
      resume.textContent = '继续';
      resume.title = '恢复这个下载';
      resume.addEventListener('click', () => onResume(job.id, resume));
      actions.appendChild(resume);
    }

    if (job.status === 'Completed') {
      const show = document.createElement('button');
      show.className = 'ghost tiny';
      show.textContent = '显示';
      show.title = '在文件夹中显示';
      show.addEventListener('click', () => onShow(job.id));
      actions.appendChild(show);
    }

    const state = document.createElement('span');
    state.className = 'job-state ' + stateClass(job.status);
    state.textContent = STATE_TEXT[job.status] || job.status || '';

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

  if (job.error) parts.push(String(job.error).slice(0, 60));

  return parts.join('  ·  ');
}

function setStatus(text, kind) {
  const pill = el('status');
  pill.textContent = text;
  pill.className = 'pill ' + (kind === 'ok' ? 'ok' : 'bad');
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
    await send('resume', { id });
    await refreshJobs();
  } catch (error) {
    el('pageHint').textContent = '恢复失败：' + String(error?.message || error);
  } finally {
    button.disabled = false;
  }
}

async function onShow(id) {
  try {
    await send('show', { id });
  } catch (error) {
    el('pageHint').textContent = '显示失败：' + String(error?.message || error);
  }
}
