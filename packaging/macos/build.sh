#!/usr/bin/env bash
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
rid="${1:-osx-arm64}"
case "$rid" in osx-arm64|osx-x64) ;; *) echo 'RID must be osx-arm64 or osx-x64' >&2; exit 2;; esac
app="$repo_root/artifacts/macos/ShareCon.app"
mkdir -p "$app/Contents/MacOS"
dotnet publish "$repo_root/ShareCon.App/ShareCon.App.csproj" -c Release -r "$rid" --self-contained false \
  -o "$app/Contents/MacOS" --source "$repo_root"
cp "$repo_root/packaging/macos/Info.plist" "$app/Contents/Info.plist"
codesign --force --deep --sign - "$app"
echo "Built $app"
echo "Run: $app/Contents/MacOS/ShareCon.App"
