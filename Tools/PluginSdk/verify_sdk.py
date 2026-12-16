#!/usr/bin/env python3
"""Build and package WasmSimplePlugin from an extracted SDK ZIP and verify NativeAOT mexplug-pack."""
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
    if sdk_meta.get('apiVersion') != 3 or sdk_meta.get('runtime') != 'wasm-wasip1':
        raise ValueError('Unexpected sdk.json metadata')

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

    # 1. Build and pack the Rust Wasm example using the NativeAOT mexplug-pack (without dotnet!)
    run('cargo', 'build', '--manifest-path', 'examples/WasmSimplePlugin/Cargo.toml', '--target', 'wasm32-wasip1', '--release')
    stage = root / 'out/WasmSimplePlugin'
    stage.mkdir(parents=True, exist_ok=True)
    shutil.copy2(root / 'examples/WasmSimplePlugin/target/wasm32-wasip1/release/wasm_simple_plugin.wasm', stage / 'wasm_simple_plugin.wasm')
    shutil.copy2(root / 'examples/WasmSimplePlugin/plugin.json', stage / 'plugin.json')
    run(pack_tool, stage, 'WasmSimplePlugin.mexplug', custom_env=no_dotnet_env)
    # Reject overwriting an existing package
    run(pack_tool, stage, 'WasmSimplePlugin.mexplug', succeeds=False, custom_env=no_dotnet_env)

    # 2. Verify bundled PackTool source still compiles cleanly
    run('dotnet', 'build', 'src/PackTool/MacExplorer.PluginPack.csproj', '-c', 'Release', '--configfile', 'NuGet.Config')

    # 3. Verify security rejections (path traversal, symlink, corrupt wasm, Mach-O binary) without dotnet
    fixture = root / 'invalid-plugin'
    shutil.copytree(stage, fixture)
    manifest = fixture / 'plugin.json'
    original = manifest.read_text()

    data = json.loads(original)
    data['entry'] = '../wasm_simple_plugin.wasm'
    manifest.write_text(json.dumps(data))
    run(pack_tool, fixture, 'invalid.mexplug', succeeds=False, custom_env=no_dotnet_env)
    manifest.write_text(original)

    if os.name != 'nt':
        (fixture / 'link').symlink_to(fixture / 'wasm_simple_plugin.wasm')
        run(pack_tool, fixture, 'invalid.mexplug', succeeds=False, custom_env=no_dotnet_env)
        (fixture / 'link').unlink()

    (fixture / 'evil-native').write_bytes(b'\xcf\xfa\xed\xfe\x00\x00\x00\x00')
    run(pack_tool, fixture, 'invalid.mexplug', succeeds=False, custom_env=no_dotnet_env)
    (fixture / 'evil-native').unlink()

    (fixture / 'wasm_simple_plugin.wasm').write_text('not a wasm module')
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
    print(f'Independent Wasm SDK v2 verification passed (NativeAOT universal mexplug-pack): {root}')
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
