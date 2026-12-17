const IDENTIFIER = /^[a-zA-Z0-9][a-zA-Z0-9._-]{0,127}$/;
const COMMAND_NAME = /^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$/;
const ALL_PERMISSIONS = new Set([
  'files:read', 'files:write-output', 'files:modify-in-place',
  'storage', 'secrets', 'clipboard', 'network',
  'tools:hash', 'tools:zip', 'tools:image', 'tools:pdf', 'tools:document', 'tools:media', 'tools:canvas',
  'process:exec', 'workspace:pick', 'host:navigation'
]);
const FORBIDDEN_EXECUTABLES = new Set([
  'sh', 'bash', 'zsh', 'dash', 'fish', 'csh', 'tcsh', 'ksh',
  'osascript', 'sudo', 'su', 'launchctl', 'open',
  'python', 'python3', 'perl', 'ruby', 'node',
  'env', 'xargs', 'awk', 'expect', 'powershell', 'pwsh', 'cmd', 'cmd.exe'
]);

function validateMarkerList(markers) {
  if (markers == null) return;
  if (!Array.isArray(markers) || markers.length > 16)
    throw new Error('目录标记声明过多（最多 16 项）。');
  for (const m of markers) {
    if (typeof m !== 'string' || !m.trim() || m.length > 64 || m.includes('/') || m.includes('\\') || m === '.' || m === '..')
      throw new Error(`目录标记名称无效：${m}`);
  }
}

function validateContributions(contributions) {
  if (contributions == null) return;
  if (typeof contributions !== 'object' || Array.isArray(contributions))
    throw new Error('contributions 字段格式无效。');
  const { sidebarItems, fileDecorations, contextMenus } = contributions;
  if (sidebarItems != null) {
    if (!Array.isArray(sidebarItems) || sidebarItems.length > 8)
      throw new Error('插件最多声明 8 个侧栏入口。');
    const sids = new Set();
    for (const item of sidebarItems) {
      if (!item || typeof item !== 'object' || typeof item.id !== 'string' || !IDENTIFIER.test(item.id) || sids.has(item.id) ||
          typeof item.title !== 'string' || !item.title.trim() || item.title.length > 40 ||
          typeof item.surfaceId !== 'string' || !IDENTIFIER.test(item.surfaceId))
        throw new Error('侧栏入口声明无效。');
      sids.add(item.id);
    }
  }
  if (fileDecorations != null) {
    if (typeof fileDecorations !== 'object' || Array.isArray(fileDecorations))
      throw new Error('文件装饰声明格式无效。');
    if (fileDecorations.ttlSeconds != null && (typeof fileDecorations.ttlSeconds !== 'number' || fileDecorations.ttlSeconds < 1 || fileDecorations.ttlSeconds > 60))
      throw new Error('文件装饰缓存时间必须在 1–60 秒之间。');
    validateMarkerList(fileDecorations.markerDirectories);
    validateMarkerList(fileDecorations.markerFiles);
    const count = (fileDecorations.markerDirectories?.length || 0) + (fileDecorations.markerFiles?.length || 0);
    if (count === 0)
      throw new Error('文件装饰声明必须至少指定一个 markerDirectories 或 markerFiles。');
  }
  if (contextMenus != null) {
    if (!Array.isArray(contextMenus) || contextMenus.length > 12)
      throw new Error('插件最多声明 12 个动态右键菜单。');
    const mids = new Set();
    for (const menu of contextMenus) {
      if (!menu || typeof menu !== 'object' || typeof menu.id !== 'string' || !IDENTIFIER.test(menu.id) || mids.has(menu.id) ||
          typeof menu.title !== 'string' || !menu.title.trim() || menu.title.length > 40 ||
          (menu.scope != null && !['selection', 'background', 'both'].includes(menu.scope)) ||
          typeof menu.dynamicAction !== 'string' || !IDENTIFIER.test(menu.dynamicAction))
        throw new Error('动态右键菜单声明无效。');
      validateMarkerList(menu.requiresMarkers);
      mids.add(menu.id);
    }
  }
}

// Read only plugin.json using the ZIP central directory, without extracting executables.
export async function readManifest(file) {
  if (file.size > 512 * 1024 * 1024 || file.size < 22) throw new Error('插件包大小无效。');
  const tailStart = Math.max(0, file.size - 65557);
  const tail = new DataView(await file.slice(tailStart).arrayBuffer());
  let end = tail.byteLength - 22;
  for (; end >= 0; end--) if (tail.getUint32(end, true) === 0x06054b50 && end + 22 + tail.getUint16(end + 20, true) === tail.byteLength) break;
  if (end < 0) throw new Error('不是有效的 ZIP 插件包。');
  const length = tail.getUint32(end + 12, true), offset = tail.getUint32(end + 16, true);
  const entries = tail.getUint16(end + 10, true);
  if (tail.getUint16(end + 4, true) !== 0 || tail.getUint16(end + 6, true) !== 0 ||
      tail.getUint16(end + 8, true) !== entries || entries > 10000) throw new Error('不支持分卷或超大 ZIP 插件包。');
  if (length > 16 * 1024 * 1024 || offset + length > tailStart + end) throw new Error('插件目录过大或无效。');
  const bytes = new Uint8Array(await file.slice(offset, offset + length).arrayBuffer());
  const view = new DataView(bytes.buffer); let manifest = null, seen = 0;
  const entryMap = new Map();
  for (let at = 0; at < bytes.length;) {
    if (at + 46 > bytes.length || view.getUint32(at, true) !== 0x02014b50) throw new Error('插件目录损坏。');
    const nameLength = view.getUint16(at + 28, true), extraLength = view.getUint16(at + 30, true), commentLength = view.getUint16(at + 32, true);
    const next = at + 46 + nameLength + extraLength + commentLength;
    if (next > bytes.length) throw new Error('插件目录损坏。');
    seen++;
    const name = new TextDecoder().decode(bytes.slice(at + 46, at + 46 + nameLength));
    const entryInfo = {
      encrypted: Boolean(view.getUint16(at + 8, true) & 1),
      method: view.getUint16(at + 10, true),
      size: view.getUint32(at + 20, true),
      unpacked: view.getUint32(at + 24, true),
      local: view.getUint32(at + 42, true)
    };
    entryMap.set(name, entryInfo);
    if (name === 'plugin.json') {
      if (manifest) throw new Error('插件清单重复。');
      if (entryInfo.encrypted) throw new Error('不支持加密清单。');
      manifest = entryInfo;
    }
    at = next;
  }
  if (seen !== entries) throw new Error('插件目录条目数不匹配。');
  if (!manifest || manifest.unpacked > 1024 * 1024 || manifest.size > 1024 * 1024) throw new Error('缺少清单或清单过大。');
  if (manifest.local + 30 > offset) throw new Error('清单数据越界。');
  const local = new DataView(await file.slice(manifest.local, manifest.local + 30).arrayBuffer());
  if (local.byteLength !== 30 || local.getUint32(0, true) !== 0x04034b50) throw new Error('清单数据损坏。');
  const start = manifest.local + 30 + local.getUint16(26, true) + local.getUint16(28, true);
  if (start + manifest.size > offset || local.getUint16(8, true) !== manifest.method ||
      (local.getUint16(6, true) & 1)) throw new Error('清单数据越界或格式不一致。');
  const localName = await file.slice(manifest.local + 30, manifest.local + 30 + local.getUint16(26, true)).text();
  if (localName !== 'plugin.json') throw new Error('清单名称不一致。');
  let stream = file.slice(start, start + manifest.size).stream();
  if (manifest.method === 8) stream = stream.pipeThrough(new DecompressionStream('deflate-raw'));
  else if (manifest.method !== 0) throw new Error('不支持此 ZIP 压缩方式。');
  const reader = stream.getReader(), chunks = []; let total = 0;
  try {
    while (true) { const { value, done } = await reader.read(); if (done) break; total += value.length; if (total > 1024 * 1024) throw new Error('清单过大。'); chunks.push(value); }
  } finally { await reader.cancel(); }
  if (total !== manifest.unpacked) throw new Error('清单解压长度不匹配。');
  const all = new Uint8Array(total); let cursor = 0; for (const chunk of chunks) { all.set(chunk, cursor); cursor += chunk.length; }
  const result = JSON.parse(new TextDecoder().decode(all));
  if (!result || typeof result.id !== 'string' || typeof result.version !== 'string' || typeof result.name !== 'string' ||
      !result.name.trim() || !IDENTIFIER.test(result.id) || !/^\d+\.\d+(\.\d+){0,2}$/.test(result.version) || !result.name || !Array.isArray(result.commands)) throw new Error('清单格式不正确。');
  // Validate the shape consumed by the preview before it can enable publication.
  // Execution compatibility and package trust remain the server/host's responsibility.
  if (result.apiVersion === 3) {
    if (result.runtime !== 'wasm-wasip1' || result.architecture !== 'wasm32')
      throw new Error('API v3 插件必须声明 runtime=wasm-wasip1 与 architecture=wasm32。');
    if (typeof result.entry !== 'string' || !result.entry.toLowerCase().endsWith('.wasm') || !entryMap.has(result.entry))
      throw new Error('API v3 插件缺少声明的 .wasm 入口文件。');
    const wasmEntry = entryMap.get(result.entry);
    if (wasmEntry.encrypted) throw new Error('不支持加密的 .wasm 入口文件。');
    if (wasmEntry.unpacked < 8) throw new Error('入口文件不是有效的 WebAssembly 模块。');
    const wasmHead = await extractZipEntryPrefix(file, wasmEntry, result.entry, offset, 8);
    if (wasmHead.length < 4 || wasmHead[0] !== 0x00 || wasmHead[1] !== 0x61 || wasmHead[2] !== 0x73 || wasmHead[3] !== 0x6D)
      throw new Error('入口文件不是有效的 WebAssembly 模块。');
    if (result.permissions != null) {
      if (!Array.isArray(result.permissions) || result.permissions.some(p => typeof p !== 'string' || !ALL_PERMISSIONS.has(p)))
        throw new Error('插件清单包含未识别的权限声明。');
    }
    const hasProcessExec = Array.isArray(result.permissions) && result.permissions.includes('process:exec');
    const allowedCommands = result.allowedCommands ?? [];
    if (!Array.isArray(allowedCommands) || allowedCommands.length > 32)
      throw new Error('allowedCommands 格式无效或超过 32 项。');
    if (hasProcessExec && allowedCommands.length === 0)
      throw new Error('声明 process:exec 权限时必须在 allowedCommands 中明确列出允许调用的命令行工具。');
    for (const cmd of allowedCommands) {
      if (typeof cmd !== 'string' || !COMMAND_NAME.test(cmd))
        throw new Error(`allowedCommands 包含非法命令名：${cmd}`);
      if (FORBIDDEN_EXECUTABLES.has(cmd.toLowerCase()))
        throw new Error(`安全拦截：禁止在 allowedCommands 中声明通用 Shell 或提权解释器（${cmd}）。`);
    }
    validateContributions(result.contributions);
    if (result.limits != null) {
      const { maxMemoryMb, maxDataMb } = result.limits;
      if ((maxMemoryMb != null && (typeof maxMemoryMb !== 'number' || maxMemoryMb < 16 || maxMemoryMb > 512)) ||
          (maxDataMb != null && (typeof maxDataMb !== 'number' || maxDataMb < 1 || maxDataMb > 2048)))
        throw new Error('插件资源配额超出允许范围。');
    }
  }
  const hasEntryContributions = Boolean(
    result.contributions &&
    ((Array.isArray(result.contributions.sidebarItems) && result.contributions.sidebarItems.length > 0) ||
     (Array.isArray(result.contributions.contextMenus) && result.contributions.contextMenus.length > 0))
  );
  const ids = new Set();
  if ((!hasEntryContributions && result.commands.length === 0) || result.commands.length > 100)
    throw new Error('插件命令为空或过多。');
  for (const command of result.commands) {
    if (!command || typeof command.id !== 'string' || !IDENTIFIER.test(command.id) ||
        typeof command.title !== 'string' || !command.title.trim() || ids.has(command.id))
      throw new Error('插件命令声明无效或存在重复标识。');
    ids.add(command.id);
  }
  if (result.iconFile != null && result.iconFile !== '') {
    if (typeof result.iconFile !== 'string') throw new Error('插件图标路径格式无效。');
    const iconPath = result.iconFile.trim();
    const parts = iconPath.split('/');
    if (iconPath.length > 128 || iconPath.startsWith('/') || iconPath.includes('\\') || iconPath.includes(':') || parts.some(p => !p || p === '.' || p === '..'))
      throw new Error('插件图标路径无效。');
    const dot = iconPath.lastIndexOf('.');
    const ext = dot >= 0 ? iconPath.slice(dot).toLowerCase() : '';
    if (!['.png', '.webp', '.jpg', '.jpeg'].includes(ext))
      throw new Error('插件自定义图标仅支持 PNG、WebP 或 JPEG 格式。');
    const iconEntry = entryMap.get(iconPath);
    if (!iconEntry) throw new Error('清单声明的插件图标文件不存在。');
    if (iconEntry.encrypted) throw new Error('不支持加密图标文件。');
    const MAX_ICON_BYTES = 50 * 1024;
    if (iconEntry.unpacked <= 0 || iconEntry.unpacked >= MAX_ICON_BYTES)
      throw new Error('插件图标文件必须小于 50 KB。');
    const iconBytes = await extractZipEntry(file, iconEntry, iconPath, offset, MAX_ICON_BYTES - 1);
    validateIconMagic(iconBytes, ext);
  }
  if (result.summary != null && (typeof result.summary !== 'string' || result.summary.length > 240))
    throw new Error('插件简介格式无效或超过 240 字。');
  if (result.tags != null) {
    if (!Array.isArray(result.tags) || result.tags.length > 6 || result.tags.some(t => typeof t !== 'string' || !t.trim() || t.length > 24))
      throw new Error('插件标签最多 6 项，每项不超过 24 字。');
  }
  if (result.changelog != null && (typeof result.changelog !== 'string' || result.changelog.length > 4000))
    throw new Error('更新日志格式无效或超过 4000 字。');
  for (const field of ['homepage', 'repository']) {
    const val = result[field];
    if (val != null && val !== '') {
      if (typeof val !== 'string' || val.length > 512 || !/^https:\/\//i.test(val.trim()))
        throw new Error(`${field} 必须为有效的 HTTPS 地址。`);
    }
  }
  return result;
}

async function extractZipEntryPrefix(file, entry, expectedName, cdOffset, maxPrefixBytes) {
  if (entry.local + 30 > cdOffset) throw new Error('插件入口数据越界。');
  const local = new DataView(await file.slice(entry.local, entry.local + 30).arrayBuffer());
  if (local.byteLength !== 30 || local.getUint32(0, true) !== 0x04034b50) throw new Error('插件入口数据损坏。');
  const start = entry.local + 30 + local.getUint16(26, true) + local.getUint16(28, true);
  if (start + entry.size > cdOffset || local.getUint16(8, true) !== entry.method || (local.getUint16(6, true) & 1))
    throw new Error('插件入口数据越界或格式不一致。');
  const localName = await file.slice(entry.local + 30, entry.local + 30 + local.getUint16(26, true)).text();
  if (localName !== expectedName) throw new Error('插件入口名称不一致。');
  if (entry.method === 0) {
    const end = Math.min(start + entry.size, start + maxPrefixBytes);
    return new Uint8Array(await file.slice(start, end).arrayBuffer());
  }
  if (entry.method !== 8) throw new Error('不支持此 ZIP 压缩方式。');
  const reader = file.slice(start, start + entry.size).stream().pipeThrough(new DecompressionStream('deflate-raw')).getReader();
  const out = new Uint8Array(maxPrefixBytes);
  let filled = 0;
  try {
    while (filled < maxPrefixBytes) {
      const { value, done } = await reader.read();
      if (done) break;
      const take = Math.min(value.length, maxPrefixBytes - filled);
      out.set(value.subarray(0, take), filled);
      filled += take;
    }
  } finally { await reader.cancel(); }
  return out.subarray(0, filled);
}

async function extractZipEntry(file, entry, expectedName, cdOffset, maxBytes) {
  if (entry.local + 30 > cdOffset) throw new Error('插件图标数据越界。');
  const local = new DataView(await file.slice(entry.local, entry.local + 30).arrayBuffer());
  if (local.byteLength !== 30 || local.getUint32(0, true) !== 0x04034b50) throw new Error('插件图标数据损坏。');
  const start = entry.local + 30 + local.getUint16(26, true) + local.getUint16(28, true);
  if (start + entry.size > cdOffset || local.getUint16(8, true) !== entry.method || (local.getUint16(6, true) & 1))
    throw new Error('插件图标数据越界或格式不一致。');
  const localName = await file.slice(entry.local + 30, entry.local + 30 + local.getUint16(26, true)).text();
  if (localName !== expectedName) throw new Error('插件图标名称不一致。');
  let stream = file.slice(start, start + entry.size).stream();
  if (entry.method === 8) stream = stream.pipeThrough(new DecompressionStream('deflate-raw'));
  else if (entry.method !== 0) throw new Error('不支持此 ZIP 压缩方式。');
  const reader = stream.getReader(), chunks = []; let total = 0;
  try {
    while (true) {
      const { value, done } = await reader.read();
      if (done) break;
      total += value.length;
      if (total > maxBytes) throw new Error('插件图标文件必须小于 50 KB。');
      chunks.push(value);
    }
  } finally { await reader.cancel(); }
  if (total !== entry.unpacked) throw new Error('插件图标解压长度不匹配。');
  const out = new Uint8Array(total);
  let cursor = 0;
  for (const chunk of chunks) { out.set(chunk, cursor); cursor += chunk.length; }
  return out;
}

function validateIconMagic(data, ext) {
  if (ext === '.png') {
    if (data.length < 8 || data[0] !== 0x89 || data[1] !== 0x50 || data[2] !== 0x4E || data[3] !== 0x47 ||
        data[4] !== 0x0D || data[5] !== 0x0A || data[6] !== 0x1A || data[7] !== 0x0A)
      throw new Error('插件图标不是有效的 PNG 图片。');
  } else if (ext === '.webp') {
    if (data.length < 12 || data[0] !== 0x52 || data[1] !== 0x49 || data[2] !== 0x46 || data[3] !== 0x46 ||
        data[8] !== 0x57 || data[9] !== 0x45 || data[10] !== 0x42 || data[11] !== 0x50)
      throw new Error('插件图标不是有效的 WebP 图片。');
  } else if (data.length < 3 || data[0] !== 0xFF || data[1] !== 0xD8 || data[2] !== 0xFF) {
    throw new Error('插件图标不是有效的 JPEG 图片。');
  }
}
