#!/usr/bin/env bash
# Builds dist/detectarr_<version>.zip in the layout that Jellyfin's plugin installer expects.
set -euo pipefail
cd "$(dirname "$0")"

version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)
out="dist/Detectarr_$version"
rm -rf "$out" "dist/detectarr_$version.zip"
mkdir -p "$out"

dotnet build src/Jellyfin.Plugin.Detectarr -c Release --nologo -v quiet
bin=src/Jellyfin.Plugin.Detectarr/bin/Release/net10.0
cp "$bin"/{Jellyfin.Plugin.Detectarr,Microsoft.ML.OnnxRuntime,System.Numerics.Tensors}.dll "$out"
for native in linux-x64/native/libonnxruntime{,_providers_webgpu}.so linux-arm64/native/libonnxruntime.so \
              win-{x64,arm64}/native/{onnxruntime,onnxruntime_providers_webgpu,dxcompiler,dxil}.dll \
              osx-arm64/native/libonnxruntime{,_providers_webgpu}.dylib; do
    install -D -m 644 "$bin/runtimes/$native" "$out/runtimes/$native"
done

cp images/plugin.png "$out"

if grep -rqa 'events\.data\.microsoft' "$out"; then
    echo "This ONNX Runtime version sends telemetry; use another one." >&2
    exit 1
fi

# "assemblies" is required: without it Jellyfin tries to load the native Windows DLLs as plugins.
cat > "$out/meta.json" <<JSON
{
  "category": "Subtitles",
  "imagePath": "plugin.png",
  "description": "Finds triggers in videos and adds a forced countdown subtitle track.",
  "guid": "6f1c1a52-0f0e-4a52-9d0b-6c7f0f4a7d31",
  "name": "Detectarr",
  "overview": "Countdown warnings for on-screen triggers",
  "owner": "andersonsamalex",
  "targetAbi": "12.0.0.0",
  "timestamp": "$(date -u +%Y-%m-%dT%H:%M:%SZ)",
  "version": "$version",
  "status": "Active",
  "autoUpdate": true,
  "assemblies": ["Jellyfin.Plugin.Detectarr.dll", "Microsoft.ML.OnnxRuntime.dll", "System.Numerics.Tensors.dll"]
}
JSON

# Jellyfin creates the folder itself, so the files sit at the top of the archive.
(cd "$out" && python3 -m zipfile -c "../detectarr_$version.zip" *)
echo "dist/detectarr_$version.zip"
