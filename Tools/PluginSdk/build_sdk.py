#!/usr/bin/env python3
"""Build the complete API v3/v4 (A2UI v2) Wasm Plugin SDK ZIP with a macOS Universal NativeAOT mexplug-pack binary."""
import argparse
import json
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parents[2]


def run(*args, cwd=ROOT, env=None):
    subprocess.run([str(a) for a in args], cwd=cwd, env=env, check=True)


def copy_source(source, destination):
    shutil.copytree(source, destination, ignore=shutil.ignore_patterns('bin', 'obj', 'target', 'dist', '.DS_Store', '*.mexplug'))


def version():
    value = ET.parse(ROOT / 'Plugins/SDK/Sdk.Version.props').findtext('.//PluginSdkVersion')
    if not re.fullmatch(r'(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)', value or ''):
        raise ValueError('SDK version must be a three-part stable version')
    return value


def minimum_host_version():
    return ET.parse(ROOT / 'Plugins/SDK/Sdk.Version.props').findtext('.//MinimumHostVersion')


def minimum_host_version_api_v4():
    return ET.parse(ROOT / 'Plugins/SDK/Sdk.Version.props').findtext('.//MinimumHostVersionApiV4') or '2.0.45'


def build(output):
    ver = version()
    minimum_host = minimum_host_version()
    minimum_host_v4 = minimum_host_version_api_v4()
    output = Path(output).resolve()
    output.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='macexplorer-sdk-build-') as staging:
        root = Path(staging) / f'MacExplorer-PluginSDK-{ver}'
        root.mkdir()
        packages = root / 'packages'
        run('dotnet', 'pack', ROOT / 'Plugins/SDK/MacExplorer.PluginSdk.csproj', '-c', 'Release', '-o', packages)
        for folder in ['SDK', 'PackTool']:
            copy_source(ROOT / 'Plugins' / folder, root / 'src' / folder)
        copy_source(ROOT / 'Plugins/SdkRust', root / 'sdk/rust')
        tools_dir = root / 'tools'
        tools_dir.mkdir(parents=True, exist_ok=True)
        pack_proj = ROOT / 'Plugins/PackTool/MacExplorer.PluginPack.csproj'
        if sys.platform == 'darwin':
            arm64_dir = Path(staging) / 'pack-arm64'
            x64_dir = Path(staging) / 'pack-x64'
            run('dotnet', 'publish', pack_proj, '-c', 'Release', '-r', 'osx-arm64', '-o', arm64_dir)
            run('dotnet', 'publish', pack_proj, '-c', 'Release', '-r', 'osx-x64', '-o', x64_dir)
            universal = tools_dir / 'mexplug-pack'
            run('lipo', '-create', arm64_dir / 'mexplug-pack', x64_dir / 'mexplug-pack', '-output', universal)
            os.chmod(universal, stat.S_IRWXU | stat.S_IRGRP | stat.S_IXGRP | stat.S_IROTH | stat.S_IXOTH)
            run('codesign', '--force', '--sign', '-', universal)
        else:
            run('dotnet', 'publish', pack_proj, '-c', 'Release', '-o', tools_dir)
            for ds in list(tools_dir.glob('*.dbg')) + list(tools_dir.glob('*.pdb')):
                ds.unlink()
        (root / 'NuGet.Config').write_text('''<?xml version="1.0" encoding="utf-8"?>
<configuration><packageSources><clear/><add key="sdk-local" value="packages"/><add key="nuget.org" value="https://api.nuget.org/v3/index.json"/></packageSources><packageSourceMapping><packageSource key="sdk-local"><package pattern="MacExplorer.Plugin*"/></packageSource><packageSource key="nuget.org"><package pattern="*"/></packageSource></packageSourceMapping></configuration>
''')
        for name in ['README.md', 'CHANGELOG.md', 'THIRD-PARTY-NOTICES.md']:
            text = (ROOT / 'Tools/PluginSdk' / name).read_text()
            (root / name).write_text(text.replace('{{SDK_VERSION}}', ver).replace('{{MINIMUM_HOST_VERSION}}', minimum_host))
        shutil.copy2(ROOT / 'Plugins/SDK/LICENSE', root / 'LICENSE')
        api_doc = (ROOT / 'docs/plugins.md').read_text()
        for rel, target_url in [
            ('developers/sdk.html', 'https://macexplorer.top/developers/sdk'),
            ('developers/console.html', 'https://macexplorer.top/developers/console'),
            ('developers/docs.html', 'https://macexplorer.top/developers/docs'),
            ('developers/index.html', 'https://macexplorer.top/developers/'),
            ('developers/sdk', 'https://macexplorer.top/developers/sdk'),
            ('developers/console', 'https://macexplorer.top/developers/console'),
            ('developers/docs', 'https://macexplorer.top/developers/docs'),
            ('developers/', 'https://macexplorer.top/developers/'),
        ]:
            api_doc = api_doc.replace(f'({rel})', f'({target_url})')
        (root / 'API.md').write_text(api_doc)
        (root / 'sdk.json').write_text(json.dumps({
            'version': ver,
            'apiVersion': 4,
            'minWasmApiVersion': 3,
            'a2UiVersion': 2,
            'runtime': 'wasm-wasip1',
            'architecture': 'wasm32',
            'minimumHostVersion': minimum_host,
            'minimumHostVersionApiV4': minimum_host_v4,
            'rustTarget': 'wasm32-wasip1',
            'packTool': 'tools/mexplug-pack',
            'packToolRuntime': 'native-aot-macos-universal' if sys.platform == 'darwin' else 'native-aot',
            'examplesRepository': 'https://github.com/3egirlsdream/Mac-Explorer-Plugins'
        }, indent=2) + '\n')
        target = output / f'MacExplorer-PluginSDK-{ver}.zip'
        with zipfile.ZipFile(target, 'w', zipfile.ZIP_DEFLATED) as archive:
            for path in sorted(root.rglob('*')):
                if path.is_file():
                    archive.write(path, path.relative_to(root.parent))
        return target


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--output', default='artifacts/sdk')
    print(build(parser.parse_args().output))
