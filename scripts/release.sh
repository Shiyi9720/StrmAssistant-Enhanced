#!/usr/bin/env bash
# 一键发布脚本：bump 版本 → 构建 → 打包 → 更新 manifest/CHANGELOG → 提交打 tag → 建 Release
#
# 用法：
#   scripts/release.sh 1.0.2                     # 用 CHANGELOG 里该版本的小节作为发布说明
#   scripts/release.sh 1.0.2 --notes-file n.md   # 或用指定文件作为发布说明
#   scripts/release.sh 1.0.2 --dry-run           # 只做构建/打包/校验，不改 git、不发 Release
#
# 前置：dotnet、zip、gh（已登录且有发布仓库权限）、git 工作区干净
#
# 发布仓库与推送远端写死，不要用 `gh repo view` 猜：本仓库配了 origin/pub/upstream
# 三个 remote，gh 会解析到 upstream `sjtuross/StrmAssistant`，v1.0.9 就这样把
# manifest.sourceUrl 写成了上游地址。需要发到别处时用环境变量覆盖：
#   REPO_SLUG=owner/name PUSH_REMOTE=pub scripts/release.sh 1.0.10
set -euo pipefail

REPO_SLUG="${REPO_SLUG:-Shiyi9720/StrmAssistant-Enhanced}"
PUSH_REMOTE="${PUSH_REMOTE:-pub}"

VERSION=""
NOTES_FILE=""
DRY_RUN=0
while [ $# -gt 0 ]; do
  case "$1" in
    --dry-run) DRY_RUN=1; shift ;;
    --notes-file) NOTES_FILE="$2"; shift 2 ;;
    -h|--help) sed -n '2,12p' "$0"; exit 0 ;;
    *) VERSION="$1"; shift ;;
  esac
done

[ -n "$VERSION" ] || VERSION=""   # 允许省略：省略时取 manifest 当前版本

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"

# 从 manifest.json 读取 targetAbi 与 Emby 版本号（单一来源，避免与 csproj / manifest 漂移）
MANIFEST="$ROOT/manifest.json"
[ -f "$MANIFEST" ] || { echo "找不到 $MANIFEST" >&2; exit 1; }
read -r TARGET_ABI EMBY_VERSION MANIFEST_VERSION < <(python3 - "$MANIFEST" <<'PY'
import json, re, sys
data = json.load(open(sys.argv[1], encoding="utf-8"))
cur = data[0]["versions"][0]
abi = cur["targetAbi"]
ver = cur["version"]
m = re.search(r"Emby\s+(\d+\.\d+\.\d+)", data[0].get("description", ""))
if not m:
    sys.exit("manifest.json 的 description 中找不到 Emby 版本号（应形如「Emby 4.10.3」）")
print(abi, m.group(1), ver)
PY
)
[ -n "${TARGET_ABI:-}" ] && [ -n "${EMBY_VERSION:-}" ] \
  || { echo "无法从 manifest.json 解析 targetAbi / Emby 版本号" >&2; exit 1; }
# 未显式给版本号时，直接用 manifest 当前版本
[ -n "$VERSION" ] || VERSION="$MANIFEST_VERSION"
[ -n "$VERSION" ] || { echo "用法: scripts/release.sh [x.y.z] [--dry-run] [--notes-file f]（省略版本号时取 manifest 当前版本）"; exit 1; }
echo "$VERSION" | grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+$' || { echo "版本号必须是 x.y.z"; exit 1; }

TAG="v$VERSION"
PROJ="StrmAssistant/StrmAssistant.csproj"
OUT="StrmAssistant/bin/Release/netstandard2.1"
DIST="$ROOT/dist"
EMBY_MM="${EMBY_VERSION%.*}"          # 4.10.3 -> 4.10，用于产物命名
RESOLVED_SLUG="$(gh repo view "$REPO_SLUG" --json nameWithOwner -q .nameWithOwner 2>/dev/null || true)"

if [ "$RESOLVED_SLUG" != "$REPO_SLUG" ]; then
  echo "发布仓库校验失败：期望 ${REPO_SLUG}，gh 解析为 ${RESOLVED_SLUG:-<空>}" >&2
  echo "请先 gh auth status 确认已登录，或用 REPO_SLUG / PUSH_REMOTE 覆盖。" >&2
  exit 1
fi

if ! git remote get-url "$PUSH_REMOTE" >/dev/null 2>&1; then
  echo "推送远端 $PUSH_REMOTE 不存在：请先 git remote add $PUSH_REMOTE <url>，或用 PUSH_REMOTE 指定已有远端。" >&2
  echo "当前已配置远端：$(git remote | tr '\n' ' ')" >&2
  exit 1
fi

echo "==> 版本 ${VERSION}（tag ${TAG}），仓库 ${REPO_SLUG}，推送远端 ${PUSH_REMOTE}"

# 1. 版本号
python3 - "$PROJ" "$VERSION" "$EMBY_VERSION" <<'PY'
import re, sys, pathlib
proj, ver, emby = pathlib.Path(sys.argv[1]), sys.argv[2], sys.argv[3]
s = proj.read_text(encoding="utf-8")
def set_tag(tag, value, text):
    if re.search(rf"<{tag}>[^<]*</{tag}>", text):
        return re.sub(rf"<{tag}>[^<]*</{tag}>", f"<{tag}>{value}</{tag}>", text)
    # 没有该属性时补到 TargetFrameworks 之后
    return re.sub(r"(<TargetFrameworks>[^<]*</TargetFrameworks>)",
                  rf"\1\n    <{tag}>{value}</{tag}>", text, count=1)
s = set_tag("Version", ver, s)
s = set_tag("AssemblyVersion", ver, s)
s = set_tag("FileVersion", ver, s)
s = re.sub(r"<InformationalVersion>[^<]*</InformationalVersion>",
           f"<InformationalVersion>{ver}+emby.{emby}.0</InformationalVersion>", s)
proj.write_text(s, encoding="utf-8")
print("   版本号已写入", proj)
PY

# 2. 构建
echo "==> 构建"
export PATH="$HOME/.dotnet:$PATH"
dotnet build -c Release "$PROJ" 2>&1 | grep -E "error|Build succeeded" | tail -3
ls "$OUT/StrmAssistantLite.dll" >/dev/null || { echo "构建产物缺失"; exit 1; }

# 2b. 验证门禁：验证工程不全绿就不打包，也不发版。
echo "==> 验证"
if ! dotnet run -c Release --project tests/StrmAssistant.Verification; then
  echo "验证工程未通过，中止发布（未产出包）" >&2
  exit 1
fi

# 3. 打包（两种布局：插件目录布局 + 目录源布局）
echo "==> 打包"
rm -rf "$DIST/plugins"; mkdir -p "$DIST/plugins/StrmAssistantLite.deps" "$DIST/plugins/zh" "$DIST/plugins/zh-hant"
cp "$OUT/StrmAssistantLite.dll" "$DIST/plugins/"
for f in "$OUT"/*.dll; do b="$(basename "$f")"; [ "$b" = "StrmAssistantLite.dll" ] && continue; cp "$f" "$DIST/plugins/StrmAssistantLite.deps/"; done
# System.Runtime.Loader 已从项目中移除（代码不用它），分发时不应该出现。
rm -f "$DIST/plugins/StrmAssistantLite.deps/System.Runtime.Loader.dll"
cp "$OUT/zh/StrmAssistantLite.resources.dll" "$DIST/plugins/zh/" 2>/dev/null || true
cp "$OUT/zh-hant/StrmAssistantLite.resources.dll" "$DIST/plugins/zh-hant/" 2>/dev/null || true

FULL_ZIP="StrmAssistantLite-${TAG}-emby${EMBY_MM}.zip"
CAT_ZIP="StrmAssistant-${VERSION}.zip"
( cd "$DIST" && shasum -a 256 $(find plugins -type f | sort) > SHA256SUMS.txt && rm -f "$FULL_ZIP" && zip -qr "$FULL_ZIP" plugins README-安装说明.md SHA256SUMS.txt )
rm -rf "$DIST/catalog_pkg"; mkdir -p "$DIST/catalog_pkg"; cp -R "$DIST/plugins/." "$DIST/catalog_pkg/"
( cd "$DIST/catalog_pkg" && rm -f "../$CAT_ZIP" && zip -qr "../$CAT_ZIP" . )
if command -v md5 >/dev/null 2>&1 && [ "$(uname)" = "Darwin" ]; then SUM="$(md5 -q "$DIST/$CAT_ZIP" | tr 'a-f' 'A-F')"; else SUM="$(md5sum "$DIST/$CAT_ZIP" | cut -d' ' -f1 | tr 'a-f' 'A-F')"; fi
echo "   完整包 $FULL_ZIP / 目录包 ${CAT_ZIP}（MD5 ${SUM}）"

# 4. 更新 manifest.json
echo "==> 更新 manifest.json"
python3 - "$ROOT/manifest.json" "$VERSION" "$REPO_SLUG" "$SUM" "$TAG" "$NOTES_FILE" "$TARGET_ABI" <<'PY'
import json, sys, pathlib, datetime, re
mf, ver, slug, checksum, tag, notes_file, target_abi = sys.argv[1:8]
p = pathlib.Path(mf); data = json.loads(p.read_text(encoding="utf-8"))
entry = data[0]
changelog = ""
if notes_file and pathlib.Path(notes_file).exists():
    changelog = pathlib.Path(notes_file).read_text(encoding="utf-8").strip()
else:
    cl = pathlib.Path("CHANGELOG.md")
    if cl.exists():
        text = cl.read_text(encoding="utf-8")
        m = re.search(rf"^##\s+{re.escape(ver)}[^\n]*\n(.*?)(?=^##\s|\Z)", text, re.S | re.M)
        if m: changelog = m.group(1).strip()
versions = [v for v in entry.get("versions", []) if v.get("version") != ver]
versions.insert(0, {
    "version": ver,
    "changelog": changelog or f"{ver}",
    "targetAbi": target_abi,
    "sourceUrl": f"https://github.com/{slug}/releases/download/{tag}/StrmAssistant-{ver}.zip",
    "checksum": checksum,
    "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    "dependencies": [],
})
entry["versions"] = versions
p.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
print(f"   manifest 已加入 {ver}")
PY

if [ "$DRY_RUN" = "1" ]; then
  echo "==> dry-run：已跳过 git 提交、打 tag 与创建 Release"
  echo "    产物：$DIST/$FULL_ZIP"
  echo "          $DIST/$CAT_ZIP"
  exit 0
fi

# 5. 提交 + tag + 推送
echo "==> 提交并打 tag"
git add -A "$PROJ" manifest.json CHANGELOG.md
git commit -m "chore(release): v$VERSION" || echo "   （无变更可提交）"
git tag -f "$TAG"
BRANCH="$(git rev-parse --abbrev-ref HEAD)"
git push "$PUSH_REMOTE" "$BRANCH"
git push -f "$PUSH_REMOTE" "$TAG"

# 6. 建 Release
echo "==> 创建 Release $TAG"
NOTES="$DIST/RELEASE-NOTES-$TAG.md"
if [ -n "$NOTES_FILE" ] && [ -f "$NOTES_FILE" ]; then cp "$NOTES_FILE" "$NOTES"; else
  python3 - "$VERSION" "$NOTES" "$EMBY_VERSION" "$TARGET_ABI" <<'PY'
import sys, pathlib, re
ver, out = sys.argv[1], pathlib.Path(sys.argv[2])
emby, abi = sys.argv[3], sys.argv[4]
text = pathlib.Path("CHANGELOG.md").read_text(encoding="utf-8")
m = re.search(rf"^##\s+{re.escape(ver)}[^\n]*\n(.*?)(?=^##\s|\Z)", text, re.S | re.M)
body = (m.group(1).strip() if m else ver)
out.write_text(f"**版本 {ver}**｜适配 Emby {emby}（`{abi}`）\n\n{body}\n\n"
               "**升级方式**：插件内置 `Update Plugin` 任务会自动更新主程序；若本次改动了依赖或中文资源，请下载完整包覆盖。\n",
               encoding="utf-8")
PY
fi
gh release create "$TAG" --repo "$REPO_SLUG" --target "$BRANCH" \
  --title "$TAG for Emby $EMBY_VERSION ($TARGET_ABI)" \
  --notes-file "$NOTES" \
  "$DIST/$FULL_ZIP" "$DIST/$CAT_ZIP" "$DIST/plugins/StrmAssistantLite.dll"

echo "==> 完成：$(gh release view "$TAG" --repo "$REPO_SLUG" --json url -q .url)"
