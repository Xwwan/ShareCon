#!/usr/bin/env bash
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
rid="${1:-osx-arm64}"
case "$rid" in osx-arm64|osx-x64) ;; *) echo 'RID must be osx-arm64 or osx-x64' >&2; exit 2;; esac
app="$repo_root/artifacts/macos/$rid/ShareCon.app"
mkdir -p "$app/Contents/MacOS"
dotnet publish "$repo_root/ShareCon.App/ShareCon.App.csproj" -c Release -r "$rid" --self-contained false \
  -o "$app/Contents/MacOS" --source "$repo_root"
cp "$repo_root/packaging/macos/Info.plist" "$app/Contents/Info.plist"
cp "$repo_root/packaging/macos/ShareCon.entitlements" "$app/Contents/ShareCon.entitlements"
codesign --force --deep --sign - --entitlements "$repo_root/packaging/macos/ShareCon.entitlements" "$app"
codesign --verify --deep --strict "$app"
echo "Built $app"
echo "Run: $app/Contents/MacOS/ShareCon.App"
stage="$(mktemp -d "$repo_root/artifacts/macos/dmg-stage.XXXXXX")"
trap 'rm -rf "$stage"' EXIT
ditto "$app" "$stage/ShareCon.app"
ln -s /Applications "$stage/Applications"
dmg="$repo_root/artifacts/macos/ShareCon-$rid.dmg"
hdiutil create -volname ShareCon -srcfolder "$stage" -format UDZO -ov "$dmg"
hdiutil verify "$dmg"
echo "Built $dmg"
