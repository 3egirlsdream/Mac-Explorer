#!/usr/bin/env python3
"""Version-gated SDK releases; only draft assets may be replaced."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time
from build_sdk import version, minimum_host_version, minimum_host_version_api_v4

TAG = re.compile(r'^sdk-v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$')

def parsed(tag):
    match = TAG.fullmatch(tag)
    return tuple(map(int, match.groups())) if match else None

def decide(current, releases):
    current_version = parsed('sdk-v' + current)
    if current_version is None: raise ValueError('Invalid SDK version')
    published = [parsed(r['tag_name']) for r in releases if not r['draft'] and not r['prerelease'] and parsed(r['tag_name'])]
    latest = max(published, default=None)
    if latest and current_version < latest: raise ValueError('SDK version is lower than the published version')
    return 'noop' if latest == current_version else 'publish'

def gh(*args):
    return subprocess.check_output(['gh', *map(str, args)], text=True).strip()

def list_releases(repo):
    pages = json.loads(gh('api', '--paginate', '--slurp', f'repos/{repo}/releases?per_page=100'))
    return [release for page in pages for release in page]

def compatible_host_release(repo, minimum_host, attempts=240, delay=10):
    endpoint = f'repos/{repo}/releases/tags/v{minimum_host}'
    if attempts < 1 or delay < 0:
        raise ValueError('Invalid host-release retry policy')
    expected = f'MacExplorer-{minimum_host}-macos.zip'
    last_error = None
    for attempt in range(attempts):
        try:
            host = json.loads(gh('api', endpoint))
            last_error = None
            if (not host['draft'] and not host['prerelease'] and
                    any(asset['name'] == expected for asset in host['assets'])):
                return host
        except subprocess.CalledProcessError as error:
            last_error = error
        if attempt + 1 < attempts:
            print(f'Compatible host release v{minimum_host} or its ZIP is not ready; '
                  f'retrying in {delay}s ({attempt + 1}/{attempts - 1})')
            time.sleep(delay)
    if last_error is not None:
        raise last_error
    raise ValueError(f'Compatible host release v{minimum_host} is not ready')

def site_manifest(releases):
    candidates = []
    for release in releases:
        version = parsed(release.get('tag_name', ''))
        if not release.get('draft') and not release.get('prerelease') and version:
            candidates.append((version, release))
    if not candidates:
        raise ValueError('No published SDK release')
    version = '.'.join(map(str, max(candidates, key=lambda item: item[0])[0]))
    name = f'MacExplorer-PluginSDK-{version}.zip'
    expected = f'https://github.com/3egirlsdream/Mac-Explorer/releases/download/sdk-v{version}/{name}'
    release = next(item for key, item in candidates if key == tuple(map(int, version.split('.'))))
    asset = next((asset for asset in release.get('assets', []) if asset.get('name') == name), None)
    if (asset is None or asset.get('state') != 'uploaded' or asset.get('size', 0) <= 0 or
            asset.get('browser_download_url') != expected):
        raise ValueError('Latest SDK release asset is unavailable')
    return {'version': version, 'name': name, 'url': expected}

def write_site_manifest(output, manifest):
    output = Path(output)
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + '\n')

def publish(repo, current, archive, commit, releases):
    tag = f'sdk-v{current}'
    if decide(current, releases) != 'publish': return
    minimum_host = minimum_host_version()
    minimum_host_v4 = minimum_host_version_api_v4()
    compatible_host_release(repo, minimum_host)
    archive = Path(archive)
    expected = f'MacExplorer-PluginSDK-{current}.zip'
    if archive.name != expected or not archive.is_file(): raise ValueError('SDK ZIP missing or incorrectly named')
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    existing = next((r for r in releases if r['tag_name'] == tag), None)
    if existing and not existing['draft']: raise ValueError('Published SDK releases cannot be overwritten')
    with tempfile.TemporaryDirectory(prefix='sdk-release-') as temporary:
        notes = Path(temporary) / 'notes.md'
        notes.write_text(f'# Plugin SDK {current}\n\n完整 API v3/v4 Wasm 插件 SDK ZIP，包含 Rust Guest SDK、宿主契约源码、免安装 .NET 的 macOS 全架构 NativeAOT 打包工具 `tools/mexplug-pack` 与完整开发文档；官方示例独立维护在 `Mac-Explorer-Plugins`。\n\n要求：API v3 需要 Mac Explorer {minimum_host}+；API v4 / A2UI v2 需要 Mac Explorer {minimum_host_v4}+；文件预览提供者协议 `preview-v1` 需要 Mac Explorer 2.0.48+；Rust (`wasm32-wasip1`)，协议 API v3/v4 (`wasm-wasip1` / `wasm32`)。\n\n源码提交：{commit}\n\nSHA-256：`{digest}`\n\n' + (Path(__file__).parent / 'CHANGELOG.md').read_text())
        if existing:
            if existing.get('target_commitish') != commit:
                gh('release', 'edit', tag, '--repo', repo, '--target', commit)
        else:
            gh('release', 'create', tag, '--repo', repo, '--target', commit, '--title', f'Mac Explorer Plugin SDK {current}', '--notes-file', notes, '--draft', '--latest=false')
        gh('release', 'upload', tag, archive, '--repo', repo, '--clobber')
        release = next((r for r in list_releases(repo) if r['tag_name'] == tag), None)
        if release is None: raise ValueError('Uploaded draft release was not found')
        if not release['draft']: raise ValueError('Release must remain a draft until verification succeeds')
        assets = release['assets']
        if len(assets) != 1 or assets[0]['name'] != expected or assets[0]['size'] != archive.stat().st_size:
            raise ValueError('Unexpected draft assets')
        downloaded = Path(temporary) / expected
        gh('release', 'download', tag, '--repo', repo, '--pattern', expected, '--dir', temporary)
        if hashlib.sha256(downloaded.read_bytes()).hexdigest() != digest: raise ValueError('Uploaded ZIP checksum mismatch')
        gh('release', 'edit', tag, '--repo', repo, '--notes-file', notes, '--draft=false', '--latest=false')

if __name__ == '__main__':
    parser = argparse.ArgumentParser(); parser.add_argument('action', choices=['check', 'publish', 'manifest']); parser.add_argument('--archive'); parser.add_argument('--output', default='docs/developers/sdk-latest.json')
    args = parser.parse_args(); repo = os.environ['GITHUB_REPOSITORY']; current = version(); releases = list_releases(repo)
    if args.action == 'manifest':
        write_site_manifest(args.output, site_manifest(releases))
        raise SystemExit(0)
    mode = decide(current, releases)
    print(f'SDK {current}: {mode}')
    if output := os.environ.get('GITHUB_OUTPUT'):
        with open(output, 'a') as stream: stream.write(f'mode={mode}\nversion={current}\n')
    if args.action == 'publish': publish(repo, current, args.archive, os.environ['GITHUB_SHA'], releases)
