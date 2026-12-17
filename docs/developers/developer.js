import { API_BASE } from './config.js';
import { readManifest } from './package.js?v=2';
const $ = id => document.getElementById(id);
const CATEGORY_NAMES = {
  files: '文件处理', media: '图片与音视频', document: '文档与 PDF',
  dev: '开发与工具', ai: 'AI 与自动化', network: '网络与同步', other: '其他'
};
const REVIEW_NAMES = { official: '官方认证', approved: '已审核', pending: '未审核' };
let mode = 'login', session = null, selected = null, busy = false, countdown = 0, mineRequest = 0;
function validSession(value) {
  return value && typeof value.token === 'string' && value.token.length > 0 && typeof value.expiresAt === 'string' &&
    Number.isFinite(Date.parse(value.expiresAt)) && Date.parse(value.expiresAt) > Date.now();
}
function persistSession(value) {
  // Storage can be disabled; persistence is optional, an in-page session is not.
  try {
    if (value) sessionStorage.setItem('plugin-publisher', JSON.stringify(value));
    else sessionStorage.removeItem('plugin-publisher');
  } catch { /* Continue without restoring the session on reload. */ }
}
try {
  const cached = JSON.parse(sessionStorage.getItem('plugin-publisher') || 'null');
  if (validSession(cached)) session = cached;
  else persistSession(null);
} catch { persistSession(null); }
function message(id, text, error = false) { $(id).textContent = text; $(id).classList.toggle('error', error); }
async function api(action, body, owner = session) {
  const response = await fetch(new URL(action, new URL(API_BASE, location.origin)), { method: body === undefined ? 'GET' : 'POST', headers: { 'Content-Type': 'application/json', ...(owner ? { 'X-Plugin-Session': owner.token } : {}) }, ...(body === undefined ? {} : { body: JSON.stringify(body) }) });
  const data = await response.json();
  if (!response.ok || data.success === false) throw new Error(typeof data.message === 'string' ? data.message : '请求失败，请稍后重试。');
  return data;
}
function saveSession(value) {
  if (value && !validSession(value)) throw new Error('登录会话无效，请重新登录。');
  session = value;
  mineRequest++;
  persistSession(value);
  $('my-plugins').textContent = value ? '正在加载…' : '登录后查看';
  renderAccount();
}
function setMode(value) {
  mode = value;
  $('account-label').textContent = value === 'login' ? '用户名或邮箱' : '邮箱';
  $('email').type = value === 'login' ? 'text' : 'email';
  $('password').minLength = value === 'login' ? 1 : 6;
  for (const button of document.querySelectorAll('[data-mode]')) button.setAttribute('aria-selected', button.dataset.mode === value);
  $('name-field').hidden = value !== 'register'; $('code-field').hidden = value === 'login'; $('confirm-field').hidden = value === 'login';
  $('submit-account').textContent = value === 'register' ? '注册并登录' : value === 'recover' ? '重置密码' : '登录';
  $('recover').textContent = value === 'recover' ? '返回登录' : '忘记密码？';
  $('password').autocomplete = value === 'login' ? 'current-password' : 'new-password'; message('account-message', '');
}
function renderAccount() {
  $('signed-out').hidden = !!session; $('signed-in').hidden = !session;
  $('identity').textContent = session?.publisherName || session?.displayName || '';
  const officialBadge = $('official-badge');
  if (officialBadge) officialBadge.hidden = !(session?.isOfficial === true);
  $('publish').disabled = busy || !selected || !session;
  $('logout').disabled = busy;
  $('submit-account').disabled = busy;
}
for (const button of document.querySelectorAll('[data-mode]')) button.onclick = () => setMode(button.dataset.mode);
$('recover').onclick = () => setMode(mode === 'recover' ? 'login' : 'recover');
$('account-form').onsubmit = async event => {
  event.preventDefault(); if (busy) return;
  const email = $('email').value.trim(), password = $('password').value, submittedMode = mode;
  if (mode !== 'login' && password !== $('confirm-password').value) return message('account-message', '两次输入的密码不一致。', true);
  if (mode !== 'login' && !$('code').value.trim()) return message('account-message', '请输入验证码。', true);
  busy = true; $('submit-account').disabled = true; renderAccount();
  try {
    const data = await api(submittedMode === 'register' ? 'Register' : submittedMode === 'recover' ? 'Recover' : 'Login', { ...(submittedMode === 'login' ? { username: email } : { email }), password, displayName: $('display-name').value, code: $('code').value.trim() });
    if (submittedMode === 'recover') { setMode('login'); message('account-message', '密码已重置，请重新登录。'); }
    else { message('account-message',''); saveSession({ ...data, email: email.includes('@') ? email : '' }); $('password').value = ''; $('confirm-password').value = ''; await loadMine(); }
  } catch (error) { message('account-message', error.message, true); }
  finally { busy = false; $('submit-account').disabled = false; renderAccount(); }
};
async function sendCode() {
  if (countdown) return;
  const email = $('email').value.trim();
  $('send-code').disabled = true;
  try {
    await api('SendCode', { email }); message('account-message', '验证码已发送，请检查邮箱。');
    countdown = 60; const timer = setInterval(() => {
      countdown--; for (const id of ['send-code']) { $(id).textContent = countdown ? `${countdown} 秒后重发` : '发送验证码'; $(id).disabled = countdown > 0; }
      if (!countdown) clearInterval(timer);
    }, 1000);
  } catch (error) { message('account-message', error.message, true); $('send-code').disabled = false; }
}
$('send-code').onclick = sendCode;
$('logout').onclick = async () => {
  if (busy || !session) return;
  const owner = session;
  saveSession(null);
  try { await api('Logout', {}, owner); }
  catch (error) {
    if (!session) message('account-message', '本页面已退出；服务器注销失败：' + error.message, true);
  }
};
async function selectPackage(file) {
  if (busy) return;
  const selection = ++selectionId;
  $('file-drop').classList.remove('has-file');
  $('file-title').textContent = file?.name || '拖入 .mexplug 插件包';
  $('file-hint').textContent = file ? `${(file.size / 1024 / 1024).toFixed(2)} MB` : '支持 API v3 Wasm 插件包 · 最大 128 MB';
  $('file-picker').textContent = file ? '重新选择' : '选择文件';
  selected = null; $('preview').hidden = true; renderAccount(); message('upload-message', '正在读取插件清单…');
  if (!file) { message('upload-message', ''); return; }
  try {
    const manifest = await readManifest(file); if (selection !== selectionId) return;
    $('plugin-name').textContent = manifest.name; $('plugin-description').textContent = manifest.summary || manifest.description || ''; $('plugin-meta').replaceChildren();
    const permLabels = {
      'files:read': '读取所选文件', 'files:write-output': '生成新文件', 'files:modify-in-place': '原地修改文件',
      'storage': '插件配置存储', 'secrets': '加密凭证存储', 'clipboard': '读写剪贴板', 'network': '访问网络',
      'tools:hash': '哈希计算', 'tools:zip': '压缩与解压', 'tools:image': '图像处理与 EXIF',
      'tools:pdf': 'PDF 工具', 'tools:document': '文档转换', 'tools:media': '音视频转换', 'tools:canvas': '2D 画布渲染',
      'process:exec': '受控本机命令行', 'workspace:pick': '用户授权目录访问', 'host:navigation': '打开文件夹/终端/页签'
    };
    const isWasm = manifest.apiVersion === 3 || manifest.runtime === 'wasm-wasip1';
    const featureTitles = [
      ...(Array.isArray(manifest.commands) ? manifest.commands.map(c => c.title) : []),
      ...(Array.isArray(manifest.contributions?.sidebarItems) ? manifest.contributions.sidebarItems.map(s => `侧栏：${s.title}`) : []),
      ...(Array.isArray(manifest.contributions?.contextMenus) ? manifest.contributions.contextMenus.map(m => `菜单：${m.title}`) : []),
      ...(manifest.contributions?.fileDecorations ? ['文件列表状态角标'] : [])
    ];
    const fields = [
      ['插件 ID', manifest.id],
      ['版本', manifest.version],
      ...(manifest.iconFile ? [['自定义图标', manifest.iconFile]] : []),
      ['分类', CATEGORY_NAMES[(manifest.category || '').toLowerCase()] || '自动识别'],
      ...(Array.isArray(manifest.tags) && manifest.tags.length > 0 ? [['标签', manifest.tags.join('、')]] : []),
      ['运行时', isWasm ? 'WAMR Wasm (wasm-wasip1 · 全架构通用)' : `${manifest.platform || 'osx'} / ${manifest.architecture || 'arm64'}`],
      ...(Array.isArray(manifest.permissions) && manifest.permissions.length > 0
        ? [['所需权限', manifest.permissions.map(p => permLabels[p] || p).join('、')]] : []),
      ...(Array.isArray(manifest.allowedCommands) && manifest.allowedCommands.length > 0
        ? [['命令行白名单', manifest.allowedCommands.join('、')]] : []),
      ['使用方式', manifest.paid ? `付费${manifest.trialDays ? ` · 试用 ${manifest.trialDays} 天` : ''}` : '免费'],
      ['功能', featureTitles.length > 0 ? featureTitles.join('、') : '-'],
      ...(manifest.changelog ? [['更新日志', manifest.changelog]] : []),
      ...(manifest.homepage ? [['项目主页', manifest.homepage]] : []),
      ...(manifest.repository ? [['源码仓库', manifest.repository]] : [])
    ];
    for (const [label,value] of fields) { const dt = document.createElement('dt'), dd = document.createElement('dd'); dt.textContent = label; dd.textContent = value; $('plugin-meta').append(dt,dd); }
    selected = { file, manifest };
    $('file-drop').classList.add('has-file');
    $('preview').hidden = false;
    message('upload-message','');
  } catch (error) {
    if (selection !== selectionId) return;
    selected = null;
    $('preview').hidden = true;
    $('file-drop').classList.remove('has-file');
    message('upload-message', error.message, true);
  }
  renderAccount();
}
let selectionId = 0;
$('package').onchange = () => selectPackage($('package').files[0]);
$('file-drop').ondragover = event => { event.preventDefault(); if (!busy) $('file-drop').classList.add('dragging'); };
$('file-drop').ondragleave = event => { if (!$('file-drop').contains(event.relatedTarget)) $('file-drop').classList.remove('dragging'); };
$('file-drop').ondrop = event => {
  event.preventDefault(); $('file-drop').classList.remove('dragging');
  if (busy) return;
  if (event.dataTransfer.files.length !== 1) return message('upload-message', '请选择一个插件包。', true);
  $('package').value = ''; selectPackage(event.dataTransfer.files[0]);
};
function upload(ticket,file) {
  return new Promise((resolve,reject) => {
    const xhr = new XMLHttpRequest(); xhr.open('POST',ticket.uploadUrl); xhr.timeout = 10 * 60 * 1000;
    xhr.upload.onprogress = event => { if (event.lengthComputable) { $('upload-progress').value = event.loaded * 100 / event.total; message('upload-message', `正在上传 ${Math.round(event.loaded * 100 / event.total)}%`); } };
    xhr.onload = () => xhr.status >= 200 && xhr.status < 300 ? resolve() : reject(new Error('上传失败，请重新选择发布。'));
    xhr.onerror = xhr.ontimeout = () => reject(new Error('上传中断，请重试。'));
    const data = new FormData(); data.append('token',ticket.token); data.append('key',ticket.key); data.append('file',file); xhr.send(data);
  });
}
$('publish').onclick = async () => {
  if (!selected || busy || !session) return;
  const { file, manifest } = selected; busy = true; renderAccount(); $('package').disabled = true; $('file-drop').classList.add('is-busy'); $('upload-progress').hidden = false;
  try {
    const ticket = await api('UploadToken', { pluginId: manifest.id, version: manifest.version, size: file.size });
    await upload(ticket,file); message('upload-message','上传完成，正在校验并上架…');
    await api('Complete', { uploadId: ticket.uploadId }); message('upload-message', `${manifest.name} ${manifest.version} 已上架。`); await loadMine();
  } catch (error) { message('upload-message',error.message,true); }
  finally { busy = false; $('package').disabled = false; $('file-drop').classList.remove('is-busy'); $('upload-progress').hidden = true; renderAccount(); }
};
async function loadMine() {
  const owner = session;
  if (!owner) return;
  const request = ++mineRequest;
  try {
    const items = await api('Mine', undefined, owner);
    if (session !== owner || request !== mineRequest) return;
    $('my-plugins').replaceChildren();
    if (!items.length) $('my-plugins').textContent = '暂无插件';
    for (const item of items) {
      const row = document.createElement('div'); row.className = 'plugin-row'; const info = document.createElement('div'), title = document.createElement('strong'), meta = document.createElement('p');
      title.textContent = item.latestVersion ? `${item.name}  v${item.latestVersion}` : item.name;
      const parts = [
        item.id,
        item.blocked ? '已停用' : item.listed ? '已上架' : '未上架'
      ];
      if (item.category && CATEGORY_NAMES[item.category]) parts.push(CATEGORY_NAMES[item.category]);
      if (item.reviewStatus && REVIEW_NAMES[item.reviewStatus]) parts.push(REVIEW_NAMES[item.reviewStatus]);
      if (typeof item.installCount === 'number') parts.push(`${item.installCount} 在用`);
      if (typeof item.likeCount === 'number') parts.push(`${item.likeCount} 好评`);
      meta.textContent = parts.join(' · ');
      info.append(title, meta); row.append(info);
      const actions = document.createElement('div'); actions.className = 'plugin-row-actions';
      if (item.listed && !item.blocked) {
        const viewLink = document.createElement('a');
        viewLink.className = 'btn btn-sm btn-ghost';
        viewLink.href = `./?plugin=${encodeURIComponent(item.id)}`;
        viewLink.textContent = '市场页';
        const button = document.createElement('button');
        button.className = 'btn btn-sm';
        button.textContent = '下架';
        button.onclick = async () => {
          if (session !== owner || !confirm(`下架 ${item.name}？已安装的用户仍可使用。`)) return;
          button.disabled = true;
          try {
            await api('Unlist', { pluginId: item.id }, owner);
            if (session === owner) await loadMine();
          } catch (error) {
            if (session === owner) message('upload-message', error.message, true);
            button.disabled = false;
          }
        };
        actions.append(viewLink, button);
      }
      if (actions.children.length > 0) row.append(actions);
      $('my-plugins').append(row);
    }
  } catch (error) {
    if (session === owner && request === mineRequest) message('account-message', error.message, true);
  }
}
$('refresh-mine').onclick = loadMine;
renderAccount(); loadMine();
