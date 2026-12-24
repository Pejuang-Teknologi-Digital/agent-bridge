#!/bin/bash
# Build Agent Bridge for macOS on a team Mac (same steps as CI).
#
#   cd desktop
#   AB_RELAY_URL=https://relay.example.com AB_TEAM_CODE=xxxx ./build-mac.sh
#
# Without the two variables the script asks for them (leave empty to build
# without team defaults; the relay can then be set in Settings).
# Needs: Go (go.mod version) and Xcode Command Line Tools (xcode-select --install).
# Output: dist/AgentBridge.app, dist/agent-bridge-macos-universal.zip and .dmg
# The binary carries the team code: do not share it outside the team.
set -euo pipefail
cd "$(dirname "$0")"

command -v go >/dev/null || { echo "Go belum terpasang: https://go.dev/dl/"; exit 1; }
xcode-select -p >/dev/null 2>&1 || { echo "Pasang dulu: xcode-select --install"; exit 1; }

if [ -z "${AB_RELAY_URL+x}" ]; then read -r -p "Alamat relay (https://..., kosongkan kalau tidak ada): " AB_RELAY_URL; fi
if [ -z "${AB_TEAM_CODE+x}" ]; then read -r -s -p "Kode tim (tidak tampil saat diketik): " AB_TEAM_CODE; echo; fi

VERSION="${VERSION:-$(git describe --tags --abbrev=0 2>/dev/null | sed 's/^v//' || true)}"
# A tag sets the version; otherwise keep the one in the source
VFLAG=""
case "${VERSION:-}" in
  [0-9]*) VFLAG=" -X 'agentbridge/internal/app.Version=${VERSION}'" ;;
  *) VERSION="$(sed -n 's/^var Version = "\(.*\)"/\1/p' internal/app/ui.go)" ;;
esac

echo "Tes..."
go test ./... >/dev/null

TEAM="-X 'agentbridge/internal/config.BakedRelayURL=${AB_RELAY_URL}' -X 'agentbridge/internal/config.BakedTeamCode=${AB_TEAM_CODE}'${VFLAG}"
rm -rf build dist
echo "Build arm64 + amd64..."
CGO_ENABLED=1 GOARCH=arm64 CGO_CFLAGS="-arch arm64" CGO_LDFLAGS="-arch arm64" go build -trimpath -ldflags "-s -w $TEAM" -o build/arm64/agent-bridge ./cmd/agent-bridge
CGO_ENABLED=1 GOARCH=amd64 CGO_CFLAGS="-arch x86_64" CGO_LDFLAGS="-arch x86_64" go build -trimpath -ldflags "-s -w $TEAM" -o build/amd64/agent-bridge ./cmd/agent-bridge
lipo -create -output build/agent-bridge build/arm64/agent-bridge build/amd64/agent-bridge

APP=build/AgentBridge.app
mkdir -p "$APP/Contents/MacOS" dist
sed "s/__VERSION__/$VERSION/g" packaging/macos/Info.plist > "$APP/Contents/Info.plist"
cp build/agent-bridge "$APP/Contents/MacOS/agent-bridge"
cp ../LICENSE ../NOTICE "$APP/Contents/"
codesign --force --deep -s - "$APP"
ditto -c -k --keepParent "$APP" dist/agent-bridge-macos-universal.zip

STAGE=build/dmg
mkdir -p "$STAGE"
cp -R "$APP" "$STAGE/"
ln -s /Applications "$STAGE/Applications"
cp packaging/macos/CARA-BUKA.txt "$STAGE/CARA BUKA.txt"
hdiutil create -volname "AgentBridge" -srcfolder "$STAGE" -fs HFS+ -format UDZO -ov dist/agent-bridge-macos-universal.dmg >/dev/null
cp -R "$APP" dist/

echo
echo "Selesai (versi $VERSION):"
echo "  dist/AgentBridge.app                      langsung pakai: seret ke Applications"
echo "  dist/agent-bridge-macos-universal.dmg     untuk dibagikan ke tim"
echo "Pertama kali buka: klik kanan AgentBridge > Open (app belum dinotarisasi)."
