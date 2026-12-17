import { test } from 'node:test';
import assert from 'node:assert/strict';
import { loadLatestSdk, loadLatestSdkFromGithub, selectSdkManifest, selectSdkRelease, sdkManifestUrl } from '../../docs/developers/sdk-download.mjs';
function release(version, extra = {}) {
  const tag = `sdk-v${version}`, name = `MacExplorer-PluginSDK-${version}.zip`;
  return { tag_name: tag, draft: false, prerelease: false, assets: [{ name, size: 100, state: 'uploaded', browser_download_url: `https://github.com/3egirlsdream/Mac-Explorer/releases/download/${tag}/${name}` }], ...extra };
}
function manifest(version, extra = {}) {
  const name = `MacExplorer-PluginSDK-${version}.zip`;
  return { version, name, url: `https://github.com/3egirlsdream/Mac-Explorer/releases/download/sdk-v${version}/${name}`, ...extra };
}
test('select SDK semver, ignoring host, drafts and previews', () => {
  assert.equal(selectSdkRelease([{ tag_name: 'v99.0.0' }, release('1.2.0'), release('1.10.0'), release('2.0.0', {draft:true}), release('3.0.0', {prerelease:true})]).version, '1.10.0');
});
test('page past host-only releases', async () => {
  let calls = 0;
  const result = await loadLatestSdkFromGithub(async () => ({ok:true, json:async () => ++calls === 1 ? Array(100).fill({tag_name:'v1.0.44'}) : [release('1.0.0')]}));
  assert.equal(calls, 2); assert.equal(result.version, '1.0.0');
});
test('static manifest avoids the GitHub API', async () => {
  const calls = [];
  const result = await loadLatestSdk(async (url, options) => {
    calls.push([url, options]);
    return { ok: true, json: async () => manifest('2.0.3') };
  });
  assert.deepEqual(result, { version: '2.0.3', url: manifest('2.0.3').url });
  assert.equal(calls.length, 1);
  assert.equal(calls[0][0], sdkManifestUrl);
  assert.equal(calls[0][1].cache, 'no-store');
});
test('missing or invalid static manifest falls back to GitHub releases', async () => {
  for (const first of [{ ok: false }, { ok: true, json: async () => manifest('2.0.3', { url: 'https://example.com/sdk.zip' }) }]) {
    let calls = 0;
    const result = await loadLatestSdk(async () => ++calls === 1 ? first : { ok: true, json: async () => [release('2.0.3')] });
    assert.equal(calls, 2);
    assert.equal(result.version, '2.0.3');
  }
});
test('missing newest ZIP must not download an older SDK', () => {
  assert.throws(() => selectSdkRelease([release('1.0.0'), release('1.1.0', {assets:[]})]));
});
test('network errors and no SDK are explicit', async () => {
  await assert.rejects(loadLatestSdkFromGithub(async () => ({ok:false})));
  await assert.rejects(loadLatestSdk(async () => { throw new TypeError('Failed to fetch'); }), /暂时无法获取/);
  assert.throws(() => selectSdkRelease([]));
});
test('reject external asset URL', () => {
  const item = release('1.0.0'); item.assets[0].browser_download_url = 'https://example.com/untrusted.zip';
  assert.throws(() => selectSdkRelease([item]));
  assert.throws(() => selectSdkManifest(manifest('1.0.0', { url: 'https://example.com/untrusted.zip' })));
  assert.throws(() => selectSdkManifest(manifest('1.0.0', { name: 'other.zip' })));
});
