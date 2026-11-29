const API = 'http://127.0.0.1:5279';

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: 'fidm-link',
      title: '用 FIDM 下载此链接',
      contexts: ['link']
    });
    chrome.contextMenus.create({
      id: 'fidm-media',
      title: '用 FIDM 下载此媒体',
      contexts: ['image', 'video', 'audio']
    });
    chrome.contextMenus.create({
      id: 'fidm-page',
      title: '用 FIDM 下载本页地址',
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
  if (message?.type === 'submit') {
    submitDownload(message.url, message.fileName)
      .then((data) => sendResponse({ ok: true, data }))
      .catch((err) => sendResponse({ ok: false, error: String(err.message || err) }));
    return true;
  }

  if (message?.type === 'list') {
    listJobs()
      .then((data) => sendResponse({ ok: true, data }))
      .catch((err) => sendResponse({ ok: false, error: String(err.message || err) }));
    return true;
  }

  return false;
});

async function submitDownload(url, fileName) {
  const response = await fetch(`${API}/api/downloads`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ url, fileName: fileName || null })
  });

  if (!response.ok) {
    const detail = await response.text().catch(() => '');
    throw new Error(`本地服务返回 ${response.status} ${detail.slice(0, 160)}`);
  }

  return response.json();
}

async function listJobs() {
  const response = await fetch(`${API}/api/downloads`);
  if (!response.ok) throw new Error(`本地服务返回 ${response.status}`);
  return response.json();
}

async function safeSubmit(url) {
  try {
    const job = await submitDownload(url, null);
    await flashBadge('✓', '#16a34a');
    return job;
  } catch (err) {
    await flashBadge('!', '#dc2626');
    chrome.action.setTitle({
      title: `FIDM Bridge 提交失败：${err.message}\n请确认本地服务已启动（dotnet run --project src/Fidm.Api）`
    });
    return null;
  }
}

let badgeTimer = null;

async function flashBadge(text, color) {
  await chrome.action.setBadgeText({ text });
  await chrome.action.setBadgeBackgroundColor({ color });
  if (badgeTimer) clearTimeout(badgeTimer);
  badgeTimer = setTimeout(() => chrome.action.setBadgeText({ text: '' }), 3000);
}
