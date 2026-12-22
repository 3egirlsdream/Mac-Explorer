#!/usr/bin/env python3
"""Verify an extracted SDK ZIP by running Rust SDK unit tests, building a smoke plugin, and validating NativeAOT mexplug-pack."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import zipfile


def verify(archive, directory):
    directory = Path(directory).resolve()
    directory.mkdir(parents=True, exist_ok=False)
    with zipfile.ZipFile(archive) as bundle:
        for item in bundle.infolist():
            if not (directory / item.filename).resolve().is_relative_to(directory):
                raise ValueError('Unsafe SDK ZIP path')
    if shutil.which('unzip'):
        subprocess.run(['unzip', '-q', str(archive), '-d', str(directory)], check=True)
    else:
        with zipfile.ZipFile(archive) as bundle:
            bundle.extractall(directory)
    roots = list(directory.glob('MacExplorer-PluginSDK-*'))
    if len(roots) != 1:
        raise ValueError('Expected one SDK root')
    root = roots[0]
    sdk_meta = json.loads((root / 'sdk.json').read_text())
    if sdk_meta.get('apiVersion') != 4 or sdk_meta.get('a2UiVersion') != 2 or sdk_meta.get('runtime') != 'wasm-wasip1':
        raise ValueError(f'Unexpected sdk.json metadata: {sdk_meta}')

    pack_tool = root / 'tools/mexplug-pack'
    if not pack_tool.is_file() or not os.access(pack_tool, os.X_OK):
        raise ValueError('tools/mexplug-pack missing or not executable after unzip')
    if sys.platform == 'darwin':
        archs = subprocess.check_output(['lipo', '-archs', str(pack_tool)], text=True).split()
        if 'arm64' not in archs or 'x86_64' not in archs:
            raise ValueError(f'Expected universal macOS binary for mexplug-pack, got: {archs}')

    env = {**os.environ, 'NUGET_PACKAGES': str(directory / 'nuget-cache')}
    # Prove mexplug-pack runs with zero .NET dependency by stripping dotnet from PATH
    no_dotnet_path = os.pathsep.join(
        p for p in os.environ.get('PATH', '').split(os.pathsep)
        if not (Path(p) / 'dotnet').exists()
    )
    no_dotnet_env = {**env, 'PATH': no_dotnet_path}

    def run(*args, succeeds=True, custom_env=None):
        result = subprocess.run([str(a) for a in args], cwd=root, env=custom_env or env)
        if (result.returncode == 0) != succeeds:
            raise RuntimeError(f'Unexpected exit {result.returncode}: {args}')

    # 1. Verify SDK Rust crate + standalone NativeAOT mexplug-pack using an ephemeral smoke plugin
    #    (official example plugins are hosted separately at https://github.com/3egirlsdream/Mac-Explorer-Plugins).
    if (root / 'examples').exists():
        raise RuntimeError('SDK ZIP must not bundle examples/; examples live in Mac-Explorer-Plugins')
    if sdk_meta.get('examplesRepository') != 'https://github.com/3egirlsdream/Mac-Explorer-Plugins':
        raise ValueError('sdk.json missing examplesRepository pointer')

    run('cargo', 'test', '--manifest-path', 'sdk/rust/Cargo.toml')

    smoke = root / '_verify_smoke'
    (smoke / 'src').mkdir(parents=True, exist_ok=True)
    (smoke / 'Cargo.toml').write_text(
        '[package]\nname = "sdk_smoke_plugin"\nversion = "1.0.0"\nedition = "2021"\n\n'
        '[lib]\ncrate-type = ["cdylib"]\n\n'
        '[dependencies]\nmacexplorer_plugin_sdk = { path = "../sdk/rust" }\nserde_json = "1"\n'
    )
    (smoke / 'src/lib.rs').write_text(
        'use macexplorer_plugin_sdk::*;\n'
        'export_plugin!(handle);\n'
        'fn handle(action: &str, req: &[u8]) -> Result<Vec<u8>, String> {\n'
        '    let _inv: PluginInvocation = serde_json::from_slice(req).map_err(|e| e.to_string())?;\n'
        '    match action {\n'
        '        "prepare" => serde_json::to_vec(&PluginPreparation::default()).map_err(|e| e.to_string()),\n'
        '        "execute" => serde_json::to_vec(&PluginResult::default()).map_err(|e| e.to_string()),\n'
        '        _ => Err(format!("Unsupported action: {action}")),\n'
        '    }\n'
        '}\n'
    )
    (smoke / 'plugin.json').write_text(json.dumps({
        'id': 'com.example.sdk-smoke',
        'name': 'SDK Smoke',
        'version': '1.0.0',
        'apiVersion': 3,
        'runtime': 'wasm-wasip1',
        'entry': 'sdk_smoke_plugin.wasm',
        'architecture': 'wasm32',
        'icon': 'code',
        'permissions': ['files:read'],
        'commands': [{
            'id': 'run',
            'title': 'Run',
            'match': {'target': 'files', 'extensions': ['.txt'], 'minSelection': 1, 'maxSelection': 1}
        }]
    }, indent=2))
    run('cargo', 'build', '--manifest-path', '_verify_smoke/Cargo.toml', '--target', 'wasm32-wasip1', '--release')
    stage = root / 'out/sdk_smoke_plugin'
    stage.mkdir(parents=True, exist_ok=True)
    shutil.copy2(smoke / 'target/wasm32-wasip1/release/sdk_smoke_plugin.wasm', stage / 'sdk_smoke_plugin.wasm')
    shutil.copy2(smoke / 'plugin.json', stage / 'plugin.json')
    run(pack_tool, '--version', custom_env=no_dotnet_env)
    run(pack_tool, '--help', custom_env=no_dotnet_env)
    run(pack_tool, '--check', stage, custom_env=no_dotnet_env)
    run(pack_tool, stage, 'sdk_smoke_plugin.mexplug', custom_env=no_dotnet_env)
    # Reject overwriting an existing package
    run(pack_tool, stage, 'sdk_smoke_plugin.mexplug', succeeds=False, custom_env=no_dotnet_env)

    # 2. Verify bundled PackTool source still compiles cleanly
    run('dotnet', 'build', 'src/PackTool/MacExplorer.PluginPack.csproj', '-c', 'Release', '--configfile', 'NuGet.Config')

    # 3. Verify security rejections (path traversal, symlink, corrupt wasm, Mach-O binary) without dotnet
    fixture = root / 'invalid-plugin'
    shutil.copytree(stage, fixture)
    manifest = fixture / 'plugin.json'
    original = manifest.read_text()

    data = json.loads(original)
    data['entry'] = '../sdk_smoke_plugin.wasm'
    manifest.write_text(json.dumps(data))
    run(pack_tool, fixture, 'invalid.mexplug', succeeds=False, custom_env=no_dotnet_env)
    manifest.write_text(original)

    if os.name != 'nt':
        (fixture / 'link').symlink_to(fixture / 'sdk_smoke_plugin.wasm')
        run(pack_tool, fixture, 'invalid.mexplug', succeeds=False, custom_env=no_dotnet_env)
        (fixture / 'link').unlink()

    (fixture / 'evil-native').write_bytes(b'\xcf\xfa\xed\xfe\x00\x00\x00\x00')
    run(pack_tool, fixture, 'invalid.mexplug', succeeds=False, custom_env=no_dotnet_env)
    (fixture / 'evil-native').unlink()

    (fixture / 'sdk_smoke_plugin.wasm').write_text('not a wasm module')
    run(pack_tool, fixture, 'invalid.mexplug', succeeds=False, custom_env=no_dotnet_env)

    # 4. Verify custom iconFile (< 50 KB PNG accepted, >= 50 KB or invalid image rejected)
    shutil.rmtree(fixture)
    shutil.copytree(stage, fixture)
    manifest = fixture / 'plugin.json'
    png_header = b'\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR'
    data = json.loads(original)
    data['iconFile'] = 'icon.png'
    manifest.write_text(json.dumps(data))

    (fixture / 'icon.png').write_bytes(png_header + b'\x00' * 128)
    run(pack_tool, fixture, 'with-icon.mexplug', succeeds=True, custom_env=no_dotnet_env)
    (root / 'with-icon.mexplug').unlink()

    (fixture / 'icon.png').write_bytes(png_header + b'\x00' * (50 * 1024 - len(png_header)))
    run(pack_tool, fixture, 'invalid.mexplug', succeeds=False, custom_env=no_dotnet_env)

    (fixture / 'icon.png').write_bytes(b'<svg></svg>')
    run(pack_tool, fixture, 'invalid.mexplug', succeeds=False, custom_env=no_dotnet_env)

    if (root / 'invalid.mexplug').exists():
        raise RuntimeError('Invalid package was retained')
    shutil.rmtree(fixture)
    print(f'Independent Wasm SDK v{sdk_meta.get("version")} verification passed (NativeAOT universal mexplug-pack): {root}')
    return root


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('archive')
    parser.add_argument('--directory')
    args = parser.parse_args()
    if args.directory:
        verify(args.archive, args.directory)
    else:
        with tempfile.TemporaryDirectory(prefix='sdk-external-') as directory:
            verify(args.archive, Path(directory) / 'extracted')
