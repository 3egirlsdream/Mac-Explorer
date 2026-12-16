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
  const entryNames = new Set();
  for (let at = 0; at < bytes.length;) {
    if (at + 46 > bytes.length || view.getUint32(at, true) !== 0x02014b50) throw new Error('插件目录损坏。');
    const nameLength = view.getUint16(at + 28, true), extraLength = view.getUint16(at + 30, true), commentLength = view.getUint16(at + 32, true);
    const next = at + 46 + nameLength + extraLength + commentLength;
    if (next > bytes.length) throw new Error('插件目录损坏。');
    seen++;
    const name = new TextDecoder().decode(bytes.slice(at + 46, at + 46 + nameLength));
    entryNames.add(name);
    if (name === 'plugin.json') {
      if (manifest) throw new Error('插件清单重复。');
      if (view.getUint16(at + 8, true) & 1) throw new Error('不支持加密清单。');
      manifest = { method: view.getUint16(at + 10, true), size: view.getUint32(at + 20, true), unpacked: view.getUint32(at + 24, true), local: view.getUint32(at + 42, true) };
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
      !result.name.trim() || !/^[a-zA-Z0-9][a-zA-Z0-9._-]{0,127}$/.test(result.id) || !/^\d+\.\d+(\.\d+){0,2}$/.test(result.version) || !result.name || !Array.isArray(result.commands)) throw new Error('清单格式不正确。');
  // Validate the shape consumed by the preview before it can enable publication.
  // Execution compatibility and package trust remain the server/host's responsibility.
  const ids = new Set();
  if (result.commands.length === 0 || result.commands.length > 100) throw new Error('插件命令为空或过多。');
  for (const command of result.commands) {
    if (!command || typeof command.id !== 'string' || !/^[a-zA-Z0-9][a-zA-Z0-9._-]{0,127}$/.test(command.id) ||
        typeof command.title !== 'string' || !command.title.trim() || ids.has(command.id))
      throw new Error('插件命令声明无效或存在重复标识。');
    ids.add(command.id);
  }
  if (result.apiVersion === 3) {
    if (result.runtime !== 'wasm-wasip1' || result.architecture !== 'wasm32')
      throw new Error('API v3 插件必须声明 runtime=wasm-wasip1 与 architecture=wasm32。');
    if (typeof result.entry !== 'string' || !result.entry.toLowerCase().endsWith('.wasm') || !entryNames.has(result.entry))
      throw new Error('API v3 插件缺少声明的 .wasm 入口文件。');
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
