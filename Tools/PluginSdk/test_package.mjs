import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { test } from 'node:test';
import { deflateRawSync } from 'node:zlib';

// Load the exact browser module without relying on a repository-wide package.json type.
const code = await readFile(new URL('../../docs/developers/package.js', import.meta.url), 'utf8');
const { readManifest } = await import('data:text/javascript;base64,' + Buffer.from(code).toString('base64'));
const valid = { id: 'test.plugin', version: '1.0.0', name: '测试插件', commands: [{ id: 'run', title: '运行' }] };

function crc32(bytes) {
  let crc = 0xffffffff;
  for (const value of bytes) {
    crc ^= value;
    for (let bit = 0; bit < 8; bit++) crc = (crc >>> 1) ^ ((crc & 1) ? 0xedb88320 : 0);
  }
  return (crc ^ 0xffffffff) >>> 0;
}

function zip(value = valid, deflate = false) {
  const name = Buffer.from('plugin.json');
  const plain = Buffer.from(JSON.stringify(value));
  const payload = deflate ? deflateRawSync(plain) : plain;
  const local = Buffer.alloc(30);
  local.writeUInt32LE(0x04034b50, 0); local.writeUInt16LE(20, 4);
  local.writeUInt16LE(deflate ? 8 : 0, 8); local.writeUInt32LE(crc32(plain), 14);
  local.writeUInt32LE(payload.length, 18); local.writeUInt32LE(plain.length, 22); local.writeUInt16LE(name.length, 26);
  const central = Buffer.alloc(46);
  central.writeUInt32LE(0x02014b50, 0); central.writeUInt16LE(20, 4); central.writeUInt16LE(20, 6);
  central.writeUInt16LE(deflate ? 8 : 0, 10); central.writeUInt32LE(crc32(plain), 16);
  central.writeUInt32LE(payload.length, 20); central.writeUInt32LE(plain.length, 24); central.writeUInt16LE(name.length, 28);
  const offset = local.length + name.length + payload.length;
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0); end.writeUInt16LE(1, 8); end.writeUInt16LE(1, 10);
  end.writeUInt32LE(central.length + name.length, 12); end.writeUInt32LE(offset, 16);
  return { bytes: Buffer.concat([local, name, payload, central, name, end]), offset, length: plain.length };
}
const read = bytes => readManifest(new Blob([bytes]));

for (const compressed of [false, true]) test(`valid ${compressed ? 'deflated' : 'stored'} ZIP`, async () => {
  assert.deepEqual(await read(zip(valid, compressed).bytes), valid);
});

test('reject truncated central directory record', async () => {
  const { bytes, offset } = zip(); bytes.writeUInt16LE(100, offset + 30);
  await assert.rejects(read(bytes), /目录损坏/);
});
test('reject mismatched uncompressed length', async () => {
  const { bytes, offset, length } = zip(); bytes.writeUInt32LE(length + 1, offset + 24);
  await assert.rejects(read(bytes), /解压长度/);
});
test('reject mismatched local entry name', async () => {
  const { bytes } = zip(); bytes[30] = 'x'.charCodeAt(0);
  await assert.rejects(read(bytes), /名称不一致/);
});
test('reject encrypted manifest instead of treating it as plain JSON', async () => {
  const { bytes, offset } = zip(); bytes.writeUInt16LE(1, offset + 8);
  await assert.rejects(read(bytes), /加密/);
});
test('reject declared entry count mismatch', async () => {
  const { bytes } = zip(); bytes.writeUInt16LE(2, bytes.length - 14); bytes.writeUInt16LE(2, bytes.length - 12);
  await assert.rejects(read(bytes), /条目数/);
});
test('reject content fields that only pass through JS coercion', async () => {
  await assert.rejects(read(zip({ ...valid, id: ['test.plugin'], name: [] }).bytes), /清单格式/);
});
test('reject null manifest with a useful message', async () => {
  await assert.rejects(read(zip(null).bytes), /清单格式/);
});
test('reject compressed bytes that overlap the central directory', async () => {
  const { bytes, offset, length } = zip(); bytes.writeUInt32LE(length + 1, offset + 20);
  await assert.rejects(read(bytes), /越界/);
});

for (const [name, commands] of [
  ['empty commands', []],
  ['null command', [null]],
  ['missing title', [{ id: 'run' }]],
  ['non-string title', [{ id: 'run', title: [] }]],
  ['blank title', [{ id: 'run', title: '   ' }]],
  ['invalid id', [{ id: '../run', title: 'Run' }]],
  ['duplicate id', [{ id: 'run', title: 'One' }, { id: 'run', title: 'Two' }]],
  ['too many commands', Array.from({ length: 101 }, (_, id) => ({ id: `run${id}`, title: 'Run' }))]
]) test(`reject ${name} before preview enables publication`, async () => {
  await assert.rejects(read(zip({ ...valid, commands }).bytes), /插件命令/);
});

function zipEntries(entries) {
  const locals = [], centrals = [];
  let offset = 0;
  for (const [entryName, data] of Object.entries(entries)) {
    const name = Buffer.from(entryName);
    const plain = Buffer.isBuffer(data) ? data : Buffer.from(data);
    const local = Buffer.alloc(30);
    local.writeUInt32LE(0x04034b50, 0); local.writeUInt16LE(20, 4);
    local.writeUInt32LE(crc32(plain), 14);
    local.writeUInt32LE(plain.length, 18); local.writeUInt32LE(plain.length, 22); local.writeUInt16LE(name.length, 26);
    const central = Buffer.alloc(46);
    central.writeUInt32LE(0x02014b50, 0); central.writeUInt16LE(20, 4); central.writeUInt16LE(20, 6);
    central.writeUInt32LE(crc32(plain), 16);
    central.writeUInt32LE(plain.length, 20); central.writeUInt32LE(plain.length, 24); central.writeUInt16LE(name.length, 28);
    central.writeUInt32LE(offset, 42);
    locals.push(local, name, plain);
    centrals.push(central, name);
    offset += local.length + name.length + plain.length;
  }
  const cd = Buffer.concat(centrals);
  const count = Object.keys(entries).length;
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0); end.writeUInt16LE(count, 8); end.writeUInt16LE(count, 10);
  end.writeUInt32LE(cd.length, 12); end.writeUInt32LE(offset, 16);
  return Buffer.concat([...locals, cd, end]);
}

test('accept custom PNG iconFile smaller than 50 KB and reject >= 50 KB or invalid image', async () => {
  const validPng = Buffer.from([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D]);
  const ok = await read(zipEntries({
    'plugin.json': JSON.stringify({ ...valid, iconFile: 'icon.png' }),
    'icon.png': validPng
  }));
  assert.equal(ok.iconFile, 'icon.png');

  const exact50kb = Buffer.alloc(50 * 1024);
  validPng.copy(exact50kb);
  await assert.rejects(
    read(zipEntries({
      'plugin.json': JSON.stringify({ ...valid, iconFile: 'icon.png' }),
      'icon.png': exact50kb
    })),
    /50 KB/);

  await assert.rejects(
    read(zipEntries({
      'plugin.json': JSON.stringify({ ...valid, iconFile: 'icon.png' }),
      'icon.png': Buffer.from('<svg></svg>')
    })),
    /PNG/);

  await assert.rejects(
    read(zipEntries({
      'plugin.json': JSON.stringify({ ...valid, iconFile: 'icon.svg' }),
      'icon.svg': Buffer.from('<svg></svg>')
    })),
    /PNG/);
});

test('accept API v3 plugin with contributions + empty commands + allowedCommands, reject forbidden shells or bad wasm', async () => {
  const validWasm = Buffer.from([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00]);
  const svnManifest = {
    id: 'com.macexplorer.svn-workspace',
    name: 'SVN 版本控制',
    version: '1.0.0',
    apiVersion: 3,
    runtime: 'wasm-wasip1',
    architecture: 'wasm32',
    entry: 'svn.wasm',
    permissions: ['process:exec', 'workspace:pick', 'host:navigation', 'storage'],
    allowedCommands: ['svn'],
    contributions: {
      sidebarItems: [{ id: 'svn-ws', title: 'SVN 工作区', surfaceId: 'workspace' }],
      fileDecorations: { markerDirectories: ['.svn'], ttlSeconds: 5 },
      contextMenus: [{ id: 'svn-menu', title: 'SVN', scope: 'both', dynamicAction: 'load_menu', requiresMarkers: ['.svn'] }]
    },
    commands: []
  };

  const ok = await read(zipEntries({ 'plugin.json': JSON.stringify(svnManifest), 'svn.wasm': validWasm }));
  assert.equal(ok.id, 'com.macexplorer.svn-workspace');

  // Reject process:exec without allowedCommands
  await assert.rejects(
    read(zipEntries({ 'plugin.json': JSON.stringify({ ...svnManifest, allowedCommands: [] }), 'svn.wasm': validWasm })),
    /allowedCommands/);

  // Reject forbidden shells in allowedCommands
  await assert.rejects(
    read(zipEntries({ 'plugin.json': JSON.stringify({ ...svnManifest, allowedCommands: ['bash'] }), 'svn.wasm': validWasm })),
    /Shell/);

  // Reject unknown permission
  await assert.rejects(
    read(zipEntries({ 'plugin.json': JSON.stringify({ ...svnManifest, permissions: ['root:all'] }), 'svn.wasm': validWasm })),
    /权限/);

  // Reject invalid wasm magic
  await assert.rejects(
    read(zipEntries({ 'plugin.json': JSON.stringify(svnManifest), 'svn.wasm': Buffer.from('not-wasm-bytes') })),
    /WebAssembly/);
});
