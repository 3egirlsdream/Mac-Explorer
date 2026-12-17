import { loadLatestSdk } from './sdk-download.mjs?v=3';

const status = document.getElementById('sdk-status');
const retry = document.getElementById('retry');
const download = document.getElementById('sdk-download');
const badge = document.getElementById('sdk-version-badge');

async function start() {
  retry.disabled = true;
  download.hidden = true;
  status.textContent = '正在查询最新 SDK 发布版本…';
  status.classList.remove('error');
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), 15000);
  try {
    const sdk = await loadLatestSdk(fetch, controller.signal);
    status.textContent = `当前最新版本：SDK v${sdk.version}（MacExplorer-PluginSDK-${sdk.version}.zip）`;
    if (badge) badge.textContent = `SDK v${sdk.version} · API v3`;
    download.href = sdk.url;
    download.textContent = `下载 SDK v${sdk.version} (.zip)`;
    download.hidden = false;
  } catch (error) {
    status.textContent = error.name === 'AbortError' ? '连接超时，请点击“重新获取”重试。' : error.message;
    status.classList.add('error');
  } finally {
    clearTimeout(timeout);
    retry.disabled = false;
  }
}

retry?.addEventListener('click', start);

// Example code tabs
for (const tab of document.querySelectorAll('[data-example]')) {
  tab.addEventListener('click', () => {
    const target = tab.dataset.example;
    for (const btn of document.querySelectorAll('[data-example]')) {
      const active = btn.dataset.example === target;
      btn.classList.toggle('active', active);
      btn.setAttribute('aria-selected', String(active));
    }
    for (const panel of document.querySelectorAll('[data-panel]')) {
      panel.hidden = panel.dataset.panel !== target;
    }
  });
}

// Copy buttons
for (const btn of document.querySelectorAll('[data-copy]')) {
  btn.addEventListener('click', async () => {
    const code = btn.parentElement?.querySelector('code')?.textContent || '';
    try {
      await navigator.clipboard.writeText(code);
      const prev = btn.textContent;
      btn.textContent = '已复制';
      setTimeout(() => { btn.textContent = prev; }, 1500);
    } catch {}
  });
}

start();
