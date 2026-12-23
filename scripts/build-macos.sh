#!/usr/bin/env bash
set -euo pipefail

repo=$(cd "$(dirname "$0")/.." && pwd)
if [[ $(uname -s) != Darwin || $(uname -m) != arm64 ]]; then
  printf '%s\n' 'Use a native Apple Silicon Mac to build VoiceBridge.' >&2
  exit 1
fi

output=${1:-"$repo/out"}
app="$output/VoiceBridge.app"
resources="$app/Contents/Resources"
engine="$resources/engine"
mkdir -p "$app/Contents/MacOS" "$engine/sentence-tools"
swift build --package-path "$repo/macos" --configuration release --arch arm64
bin=$(swift build --package-path "$repo/macos" --configuration release --arch arm64 --show-bin-path)
install -m 755 "$bin/VoiceBridge" "$app/Contents/MacOS/VoiceBridge"
cp "$repo/macos/Info.plist" "$app/Contents/Info.plist"
install -m 755 "$(node -p 'process.execPath')" "$resources/node"
cp "$repo/engine/"*.mjs "$repo/engine/"*.html "$repo/engine/"*.js "$engine/"
cp "$repo/engine/sentence-tools/review.mjs" "$engine/sentence-tools/"
cp "$repo/LICENSE" "$repo/THIRD-PARTY-NOTICES.md" "$resources/"
cp "$repo/macos/engine-package.json" "$engine/package.json"
cp "$repo/macos/engine-package-lock.json" "$engine/package-lock.json"
npm ci --prefix "$engine" --omit=dev --ignore-scripts --no-audit --no-fund
python3 "$repo/scripts/prepare-macos-models.py" "$repo/manifest/windows-x64.json" "$resources"
codesign --force --sign - "$app"
codesign --verify --strict "$app"
printf '%s\n' "$app"
