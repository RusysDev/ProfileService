#!/usr/bin/env bash
set -euo pipefail

PUBLISH_DIR="./publish-output"
ARCHIVE_PATH="./profileserver-linux-arm64.tar.gz"
NO_RESTORE=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    --output-dir)
      PUBLISH_DIR="$2"
      shift 2
      ;;
    --archive)
      ARCHIVE_PATH="$2"
      shift 2
      ;;
    --no-restore)
      NO_RESTORE=1
      shift
      ;;
    *)
      echo "Unknown option: $1" >&2
      exit 1
      ;;
  esac
done

get_version_info() {
  local count sha
  count="$(git rev-list --count HEAD -- "$@")"
  sha="$(git log -n 1 --format=%h --abbrev=7 -- "$@")"
  if [[ -z "$sha" ]]; then
    count=0
    sha="0000000"
  fi
  printf '%s|%s|1.0.%s|1.0.%s+%s|%s-%s\n' "$count" "$sha" "$count" "$count" "$sha" "$count" "$sha"
}

IFS='|' read -r _ _ SERVER_VER SERVER_INFO_VER SERVER_CODE <<< "$(get_version_info ProfileServer Shared)"
IFS='|' read -r _ _ SERVICE_VER SERVICE_INFO_VER SERVICE_CODE <<< "$(get_version_info ProfileService Shared)"
IFS='|' read -r _ _ TOAST_VER TOAST_INFO_VER TOAST_CODE <<< "$(get_version_info Toast Shared)"
IFS='|' read -r _ _ CLIENT_VER CLIENT_INFO_VER CLIENT_CODE <<< "$(get_version_info ProfileService Toast Shared)"

echo "=== Deterministic Build Versions ==="
echo "  ProfileServer : ${SERVER_INFO_VER} (code: ${SERVER_CODE})"
echo "  ProfileService: ${SERVICE_INFO_VER} (code: ${SERVICE_CODE})"
echo "  Toast         : ${TOAST_INFO_VER} (code: ${TOAST_CODE})"
echo "  Client Bundle : ${CLIENT_INFO_VER} (code: ${CLIENT_CODE})"

RESTORE_ARGS=()
if [[ "$NO_RESTORE" -eq 1 ]]; then
  RESTORE_ARGS+=(--no-restore)
fi

STAGE_DIR="$(mktemp -d)"
trap 'rm -rf "$STAGE_DIR"' EXIT

rm -rf "$PUBLISH_DIR"
mkdir -p "$PUBLISH_DIR" "$STAGE_DIR/service" "$STAGE_DIR/toast"

echo "=== Publishing ProfileServer (linux-arm64) ==="
dotnet publish ProfileServer/ProfileServer.csproj \
  --configuration Release \
  --runtime linux-arm64 \
  --self-contained false \
  --output "$PUBLISH_DIR" \
  -p:PublishSingleFile=true \
  -p:IncludeSourceRevisionInInformationalVersion=false \
  -p:Version="$SERVER_VER" \
  -p:InformationalVersion="$SERVER_INFO_VER" \
  "${RESTORE_ARGS[@]}"

echo "=== Publishing ProfileService (win-x64) ==="
dotnet publish ProfileService/ProfileService.csproj \
  --configuration Release \
  --runtime win-x64 \
  --self-contained false \
  --output "$STAGE_DIR/service" \
  -p:PublishSingleFile=true \
  -p:IncludeSourceRevisionInInformationalVersion=false \
  -p:Version="$SERVICE_VER" \
  -p:InformationalVersion="$SERVICE_INFO_VER" \
  "${RESTORE_ARGS[@]}"

echo "=== Publishing Toast (win-x64) ==="
dotnet publish Toast/Toast.csproj \
  --configuration Release \
  --runtime win-x64 \
  --self-contained false \
  --output "$STAGE_DIR/toast" \
  -p:PublishSingleFile=true \
  -p:IncludeSourceRevisionInInformationalVersion=false \
  -p:Version="$TOAST_VER" \
  -p:InformationalVersion="$TOAST_INFO_VER" \
  "${RESTORE_ARGS[@]}"

DOWNLOADS_DIR="$PUBLISH_DIR/downloads"
mkdir -p "$DOWNLOADS_DIR"

cp "$STAGE_DIR/service/ProfileService.exe" "$DOWNLOADS_DIR/ProfileService.exe"
cp "$STAGE_DIR/service/install.ps1" "$DOWNLOADS_DIR/install.ps1"
cp "$STAGE_DIR/toast/LaikoLimitas.exe" "$DOWNLOADS_DIR/LaikoLimitas.exe"

BUNDLE_NAME="ProfileService-${CLIENT_CODE}.zip"
(
  cd "$DOWNLOADS_DIR"
  zip -9 -q "$BUNDLE_NAME" ProfileService.exe LaikoLimitas.exe install.ps1
)

python3 - "$DOWNLOADS_DIR" \
  "$SERVER_INFO_VER" "$SERVER_CODE" \
  "$CLIENT_INFO_VER" "$CLIENT_CODE" \
  "$SERVICE_INFO_VER" "$SERVICE_CODE" \
  "$TOAST_INFO_VER" "$TOAST_CODE" \
  "$BUNDLE_NAME" <<'PY'
import hashlib, json, os, sys

(
    downloads_dir,
    server_ver, server_code,
    client_ver, client_code,
    service_ver, service_code,
    toast_ver, toast_code,
    bundle_name
) = sys.argv[1:]

def entry(file_id, file_name, version, build_code):
    path = os.path.join(downloads_dir, file_name)
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return {
        "Id": file_id,
        "FileName": file_name,
        "Version": version,
        "BuildCode": build_code,
        "Size": os.path.getsize(path),
        "Sha256": h.hexdigest().upper(),
    }

manifest = {
    "ServerVersion": server_ver,
    "ServerBuildCode": server_code,
    "ClientVersion": client_ver,
    "ClientBuildCode": client_code,
    "ServiceVersion": service_ver,
    "ServiceBuildCode": service_code,
    "ToastVersion": toast_ver,
    "ToastBuildCode": toast_code,
    "Files": [
        entry("bundle", bundle_name, client_ver, client_code),
        entry("service", "ProfileService.exe", service_ver, service_code),
        entry("toast", "LaikoLimitas.exe", toast_ver, toast_code),
        entry("installer", "install.ps1", service_ver, service_code),
    ],
}

with open(os.path.join(downloads_dir, "manifest.json"), "w", encoding="utf-8") as f:
    json.dump(manifest, f, indent=2)
    f.write("\n")
PY

echo "=== Creating Release Archive: ${ARCHIVE_PATH} ==="
mkdir -p "$(dirname "$ARCHIVE_PATH")"
tar -czf "$ARCHIVE_PATH" -C "$PUBLISH_DIR" .
ls -lh "$ARCHIVE_PATH" "$DOWNLOADS_DIR"
