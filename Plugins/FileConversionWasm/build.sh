#!/bin/bash
set -euo pipefail
export PATH="$HOME/.cargo/bin:$HOME/.dotnet:$PATH"
dir=$(cd "$(dirname "$0")" && pwd)
out_dir=${1:-"$dir/dist"}
mkdir -p "$out_dir"
cargo build --manifest-path "$dir/Cargo.toml" --target wasm32-wasip1 --release
cp "$dir/target/wasm32-wasip1/release/file_conversion.wasm" "$out_dir/file_conversion.wasm"
cp "$dir/plugin.json" "$out_dir/plugin.json"
ls -lh "$out_dir/file_conversion.wasm"
