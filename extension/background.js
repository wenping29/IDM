'use strict';

// 纯浏览器下载：不依赖 Fidm.Api，所有动作走 chrome.downloads / fetch。
const MAX_PAGES = 120;
const MAX_MATCHES = 500;
const FETCH_TIMEOUT_MS = 12000;
const GRAB_TIMEOUT_MS = 90000;
const BATCH_CONCURRENCY = 4;
const HTML_EXT = new Set(['', 'html', 'htm', 'shtml', 'php', 'asp', 'aspx', 'jsp', 'do', 'cgi']);
const DEFAULT_GLOBS = ['*.zip', '*.7z', '*.rar', '*.tif', '*.tiff', '*.geojson', '*.gpkg', '*.csv', '*.json', '*.pdf'];

const speedTracker = new Map();

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: 'fidm-link',
      title: '下载此链接',
      contexts: ['link']
    });
    chrome.contextMenus.create({
      id: 'fidm-media',
      title: '下载此媒体',
      contexts: ['image', 'video', 'audio']
    });
    chrome.contextMenus.create({
      id: 'fidm-page',
      title: '下载本页地址',
      contexts: ['page']
    });
  });
});

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  const url = info.menuItemId === 'fidm-link'
    ? info.linkUrl
    : info.menuItemId === 'fidm-media'
      ? info.srcUrl
      : tab?.url;

  if (!url) return;
  await safeSubmit(url);
});

chrome.commands.onCommand.addListener(async (command) => {
  if (command !== 'send-current-page') return;
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  if (tab?.url) await safeSubmit(tab.url);
});

chrome.runtime.onMessage.addListener((message, _sender, sendResponse) => {
  switch (message?.type) {
    case 'submit':
      return respond(sendResponse, startDownload(message.url, message.fileName));
    case 'downloadBatch':
      return respond(sendResponse, startBatch(message.urls));
    case 'list':
      return respond(sendResponse, listJobs());
    case 'grab':
      return respond(sendResponse, grabSite(message));
    case 'resume':
      return respond(sendResponse, resumeJob(message.id));
    case 'show':
      return respond(sendResponse, chrome.downloads.show(Number(message.id)));
    default:
      return false;
  }
});

function respond(sendResponse, promise) {
  promise
    .then((data) => sendResponse({ ok: true, data }))
    .catch((err) => sendResponse({ ok: false, error: String(err?.message || err) }));
  return true;
}

async function startDownload(url, fileName) {
  const normalized = normalizeUrl(url);
  const options = { url: normalized, conflictAction: 'uniquify' };
  const name = safeFileName(fileName || nameFromUrl(normalized));
  if (name) options.filename = name;

  let id;
  try {
    id = await chrome.downloads.download(options);
  } catch (err) {
    throw new Error(`浏览器下载失败：${String(err?.message || err)}`);
  }

  return { id, url: normalized, file: name || normalized };
}

async function startBatch(urls) {
  const list = Array.isArray(urls) ? urls.filter((u) => typeof u === 'string') : [];
  let accepted = 0;
  let failed = 0;
  const errors = [];

  for (let i = 0; i < list.length; i += BATCH_CONCURRENCY) {
    const chunk = list.slice(i, i + BATCH_CONCURRENCY);
    const results = await Promise.allSettled(chunk.map((url) => startDownload(url)));
    for (const result of results) {
      if (result.status === 'fulfilled') {
        accepted++;
      } else {
        failed++;
        if (errors.length < 5) errors.push(String(result.reason?.message || result.reason));
      }
    }
  }

  return { accepted, failed, errors };
}

async function listJobs() {
  const items = await chrome.downloads.search({ orderBy: ['-startTime'], limit: 12 });
  const mine = items.filter((item) => !item.byExtensionId || item.byExtensionId === chrome.runtime.id);

  return mine.map((item) => {
    const total = Number(item.totalBytes) > 0 ? Number(item.totalBytes) : 0;
    const downloaded = Number(item.bytesReceived) || 0;
    const state = mapState(item);

    return {
      id: item.id,
      url: item.url,
      file: nameFromUrl(item.filename || item.url),
      status: state,
      downloaded,
      total,
      percent: total > 0 ? Math.min(100, (downloaded / total) * 100) : 0,
      speed: state === 'Running' ? trackSpeed(item.id, downloaded) : 0,
      resumable: Boolean(
        (item.state === 'interrupted' && item.canResume) ||
        (item.state === 'in_progress' && item.paused)
      ),
      error: item.error || ''
    };
  });
}

async function resumeJob(id) {
  const numericId = Number(id);
  const [item] = await chrome.downloads.search({ id: numericId });
  if (!item) throw new Error('任务不存在');
  await chrome.downloads.resume(numericId);
  return { id: numericId };
}

function mapState(item) {
  if (item.state === 'complete') return 'Completed';
  if (item.state === 'interrupted') return 'Failed';
  return item.paused ? 'Paused' : 'Running';
}

function trackSpeed(id, bytes) {
  const now = Date.now();
  const previous = speedTracker.get(id);
  speedTracker.set(id, { bytes, time: now });
  if (!previous || now <= previous.time || bytes < previous.bytes) return 0;
  const rate = ((bytes - previous.bytes) * 1000) / (now - previous.time);
  return rate > 0 ? Math.round(rate) : 0;
}

async function safeSubmit(url) {
  try {
    await startDownload(url, null);
    chrome.action.setTitle({ title: 'FIDM Bridge' });
    await flashBadge('✓', '#16a34a');
  } catch (err) {
    await flashBadge('!', '#dc2626');
    chrome.action.setTitle({ title: `下载失败：${String(err?.message || err)}` });
  }
}

let badgeTimer = null;

async function flashBadge(text, color) {
  await chrome.action.setBadgeText({ text });
  await chrome.action.setBadgeBackgroundColor({ color });
  if (badgeTimer) clearTimeout(badgeTimer);
  badgeTimer = setTimeout(() => chrome.action.setBadgeText({ text: '' }), 3000);
}

// 站内抓取：在扩展后台解析 HTML，命中的文件交给浏览器下载，不经过本地服务。
async function grabSite(options = {}) {
  const start = normalizeUrl(options.startUrl);
  const host = new URL(start).hostname;
  const patterns = Array.isArray(options.patterns) && options.patterns.length > 0
    ? options.patterns
    : DEFAULT_GLOBS;
  const regexes = patterns.map(globToRegExp).filter(Boolean);
  if (regexes.length === 0) throw new Error('抓取规则无效');

  const maxDepth = Math.max(0, Math.min(6, Number(options.maxDepth) || 0));
  const queue = [{ url: start, depth: 0 }];
  const visited = new Set();
  const matches = new Map();
  const stats = { pages: 0, errors: 0, truncated: false };
  const deadline = Date.now() + GRAB_TIMEOUT_MS;

  while (queue.length > 0) {
    if (Date.now() > deadline || stats.pages >= MAX_PAGES || matches.size >= MAX_MATCHES) {
      stats.truncated = true;
      break;
    }

    const current = queue.shift();
    if (visited.has(current.url)) continue;
    visited.add(current.url);
    if (!isHtmlPage(current.url)) continue;

    let html;
    try {
      html = await fetchPage(current.url);
    } catch {
      stats.errors++;
      continue;
    }
    stats.pages++;
    if (!html) continue;

    for (const raw of extractUrls(html)) {
      let target;
      try {
        target = new URL(raw, current.url);
      } catch {
        continue;
      }
      if (!/^https?:$/i.test(target.protocol)) continue;

      const path = decodeSafe(target.pathname);
      if (regexes.some((re) => re.test(path))) {
        if (!matches.has(target.href)) {
          matches.set(target.href, { url: target.href, name: nameFromUrl(target.href) });
        }
        continue;
      }

      if (current.depth < maxDepth && target.hostname === host &&
          isHtmlPage(target.href) && !visited.has(target.href)) {
        queue.push({ url: target.href, depth: current.depth + 1 });
      }
    }
  }

  return { matches: Array.from(matches.values()).slice(0, MAX_MATCHES), stats };
}

async function fetchPage(url) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), FETCH_TIMEOUT_MS);
  try {
    const response = await fetch(url, {
      signal: controller.signal,
      redirect: 'follow',
      credentials: 'include',
      cache: 'no-store',
      headers: { Accept: 'text/html,text/plain;q=0.9,*/*;q=0.8' }
    });
    if (!response.ok) throw new Error(`HTTP ${response.status}`);
    const type = response.headers.get('content-type') || '';
    if (!/text\/html|text\/plain|application\/xhtml/i.test(type)) return '';
    return await response.text();
  } finally {
    clearTimeout(timer);
  }
}

function extractUrls(html) {
  const found = new Set();
  const patterns = [
    /\b(?:href|src|data-src|data-url|action)\s*=\s*["']([^"']+)["']/gi,
    /\b(?:href|src|data-src|data-url|action)\s*=\s*([^\s>]+)/gi
  ];

  for (const pattern of patterns) {
    let match;
    while ((match = pattern.exec(html)) !== null) {
      const raw = match[1].replace(/^["']|["']$/g, '').trim();
      if (raw && !/^(javascript|data|mailto|tel|#):/i.test(raw)) found.add(raw);
    }
  }
  return Array.from(found);
}

function isHtmlPage(url) {
  try {
    const last = new URL(url).pathname.split('/').pop() || '';
    const ext = last.includes('.') ? last.split('.').pop().toLowerCase() : '';
    return HTML_EXT.has(ext);
  } catch {
    return false;
  }
}

function globToRegExp(glob) {
  const value = String(glob || '').trim();
  if (!value) return null;

  let body = '';
  for (const char of value) {
    if (char === '*') body += '.*';
    else if (char === '?') body += '.';
    else body += char.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  }
  if (value.startsWith('.')) body = '.*' + body;
  return new RegExp(body + '$', 'i');
}

function normalizeUrl(url) {
  if (typeof url !== 'string' || !url.trim()) throw new Error('地址为空');
  let target;
  try {
    target = new URL(url.trim());
  } catch {
    throw new Error('地址格式不正确');
  }
  if (!/^https?:$/i.test(target.protocol)) throw new Error('只支持 http/https 地址');
  return target.href;
}

function decodeSafe(value) {
  try {
    return decodeURIComponent(value);
  } catch {
    return value;
  }
}

function nameFromUrl(value) {
  if (!value) return '';
  try {
    const cleaned = String(value).split(/[?#]/)[0];
    return safeFileName(cleaned.split(/[\\/]/).filter(Boolean).pop() || '');
  } catch {
    return '';
  }
}

function safeFileName(value) {
  let name = decodeSafe(String(value || '')).trim();
  name = name.replace(/[\u0000-\u001f<>:"|?*]/g, '_').replace(/^\.+/, '').slice(0, 180);
  if (!name) return '';
  const stem = name.split('.')[0];
  if (/^(con|prn|aux|nul|com[1-9]|lpt[1-9])$/i.test(stem)) name = '_' + name;
  return name;
}
