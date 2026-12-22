#!/usr/bin/env bash
# 导出镜像改动补丁到 CLIENT_SYNC/patches/ (客户端侧据此反向对齐)：
#   - M-编号.patch        每条记录一个 (git format-patch --relative=ClientMirror)，按提交信息 "mirror: M-编号" 查找提交，便于逐条审阅
#   - all-vs-<tag>.patch  汇总补丁 = git diff client-vendor HEAD --relative=ClientMirror；在客户端该 tag 上 git apply 以它为准
# 自检 (任何一项失败则退出码非零)：
#   1. 每条记录恰好对应一个 mirror 提交，且每个 mirror 提交都有记录
#   2. 逐条补丁按编号顺序打到 vendor 副本上，结果与 HEAD 的 ClientMirror 逐字节一致
#   3. 汇总补丁在 vendor 副本上 git apply --check 通过；给出 --client 时再在客户端仓库的该 tag 上检查
#
# 用法: tools/export_client_patches.sh [--fill-sha] [--client <客户端仓库路径>]
#   --fill-sha  把 CLIENT_SYNC.md 中各记录的「提交: (待回填)」回填为该记录提交的短 sha (之后需单独提交 CLIENT_SYNC.md)
#   --client    额外在客户端仓库的 vendor tag 上检查汇总补丁 (只读：git archive 导出 tag 内容到临时目录)
set -euo pipefail

REPO=$(git -C "$(dirname "$0")/.." rev-parse --show-toplevel)
cd "$REPO"
MIRROR=ClientMirror
VENDOR=client-vendor
SYNC=CLIENT_SYNC.md
OUT=CLIENT_SYNC/patches
FILL_SHA=0
CLIENT_REPO=

while [ $# -gt 0 ]; do
  case "$1" in
    --fill-sha) FILL_SHA=1; shift ;;
    --client) CLIENT_REPO=${2:?--client 需要客户端仓库路径}; shift 2 ;;
    *) echo "未知参数: $1" >&2; exit 2 ;;
  esac
done

fail() { echo "错误: $*" >&2; exit 1; }

git show-ref --verify --quiet "refs/heads/$VENDOR" || fail "没有 $VENDOR 分支"
VENDOR_SUBJECT=$(git log -1 --format=%s "$VENDOR")
# "vendor: client <tag> <sha>"
read -r _ _ TAG CLIENT_SHA <<<"$VENDOR_SUBJECT"
[ -n "${TAG:-}" ] && [ -n "${CLIENT_SHA:-}" ] || fail "$VENDOR 最新提交信息不是 'vendor: client <tag> <sha>': $VENDOR_SUBJECT"
git merge-base --is-ancestor "$VENDOR" HEAD || fail "$VENDOR 尚未合并进当前分支"

# ---- 1. 记录 ↔ 提交 ----
mapfile -t RECORDS < <(grep -oE '^## M-[0-9]+' "$SYNC" | sed 's/^## //')
[ ${#RECORDS[@]} -gt 0 ] || fail "$SYNC 中没有记录"
declare -A SHA_OF
for id in "${RECORDS[@]}"; do
  mapfile -t found < <(git log --format=%H -E --grep="^mirror: $id( |\$)" "$VENDOR..HEAD")
  [ ${#found[@]} -eq 1 ] || fail "记录 $id 对应 ${#found[@]} 个提交 (应为 1 个，提交信息以 'mirror: $id ' 开头)"
  SHA_OF[$id]=${found[0]}
done
while read -r sha subject; do
  id=$(sed -nE 's/^mirror: (M-[0-9]+).*/\1/p' <<<"$subject")
  [ -n "$id" ] || fail "提交 $sha 以 mirror: 开头但没有记录编号: $subject"
  [ "${SHA_OF[$id]:-}" = "$sha" ] || fail "提交 $sha ($subject) 没有对应的 $SYNC 记录"
done < <(git log --format='%H %s' -E --grep='^mirror:' "$VENDOR..HEAD")

# 镜像改动不能混在非 mirror 提交里 (合并提交与 vendor 提交除外)
while read -r sha subject; do
  case "$subject" in mirror:*|vendor:*) continue ;; esac
  if [ -n "$(git diff-tree --no-commit-id --name-only -r "$sha" -- "$MIRROR")" ]; then
    fail "非 mirror 提交 $sha ($subject) 改动了 $MIRROR/"
  fi
done < <(git log --no-merges --format='%H %s' "$VENDOR..HEAD")

# ---- 回填 sha ----
if [ "$FILL_SHA" = 1 ]; then
  tmp=$(mktemp)
  awk -v map="$(for id in "${RECORDS[@]}"; do printf '%s=%s;' "$id" "$(git rev-parse --short=7 "${SHA_OF[$id]}")"; done)" '
    BEGIN { n = split(map, kv, ";"); for (i = 1; i <= n; i++) if (kv[i] != "") { split(kv[i], p, "="); sha[p[1]] = p[2] } }
    /^## M-[0-9]+/ { id = $2 }
    /^- 提交: / && id in sha { sub(/^- 提交: [^ ]+( \(待回填\))?/, "- 提交: " sha[id]) }
    { print }
  ' "$SYNC" > "$tmp"
  if cmp -s "$tmp" "$SYNC"; then echo "提交 sha 已是最新"; rm -f "$tmp"; else mv "$tmp" "$SYNC"; echo "已回填 $SYNC 的提交 sha (请单独提交)"; fi
fi

# ---- 导出 ----
mkdir -p "$OUT"
rm -f "$OUT"/*.patch
for id in "${RECORDS[@]}"; do
  git format-patch -1 "${SHA_OF[$id]}" --relative="$MIRROR" --binary --stdout > "$OUT/$id.patch"
  [ -s "$OUT/$id.patch" ] && grep -q '^diff --git' "$OUT/$id.patch" || fail "$id 的提交没有改动 $MIRROR/"
done
ALL="$OUT/all-vs-$TAG.patch"
git diff --binary "$VENDOR" HEAD --relative="$MIRROR" > "$ALL"

# ---- 2/3. 自检 ----
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
mkdir -p "$WORK/vendor" "$WORK/head" "$WORK/step"
git archive "$VENDOR" "$MIRROR" | tar -x -C "$WORK/vendor"
git archive HEAD "$MIRROR" | tar -x -C "$WORK/head"
cp -a "$WORK/vendor/$MIRROR" "$WORK/step/"

(cd "$WORK/step/$MIRROR" && for id in "${RECORDS[@]}"; do
  git apply --whitespace=nowarn "$REPO/$OUT/$id.patch" || { echo "错误: $id.patch 不能按顺序打到 vendor 副本上" >&2; exit 1; }
done)
diff -r "$WORK/step/$MIRROR" "$WORK/head/$MIRROR" >/dev/null || fail "逐条补丁按顺序打完后与 HEAD 的 $MIRROR 不一致"
(cd "$WORK/vendor/$MIRROR" && git apply --check --whitespace=nowarn "$REPO/$ALL") || fail "汇总补丁在 vendor 副本上 apply --check 失败"

CLIENT_CHECK="未检查 (未给出 --client)"
if [ -n "$CLIENT_REPO" ]; then
  git -C "$CLIENT_REPO" rev-parse --verify --quiet "refs/tags/$TAG" >/dev/null || fail "客户端仓库没有 tag $TAG"
  [ "$(git -C "$CLIENT_REPO" rev-parse "$TAG^{commit}")" = "$CLIENT_SHA" ] || fail "客户端 tag $TAG 指向的提交与 vendor 记录的 $CLIENT_SHA 不同"
  mkdir -p "$WORK/client"
  git -C "$CLIENT_REPO" archive "$TAG" | tar -x -C "$WORK/client"
  (cd "$WORK/client" && git apply --check --whitespace=nowarn "$REPO/$ALL") || fail "汇总补丁在客户端 $TAG 上 apply --check 失败"
  CLIENT_CHECK="通过 ($CLIENT_REPO @ $TAG)"
fi

echo "vendor: $TAG ($CLIENT_SHA)"
echo "记录 ${#RECORDS[@]} 条：${RECORDS[*]}"
echo "逐条补丁按顺序打到 vendor 后与 HEAD 镜像一致：通过"
echo "汇总补丁 $ALL ($(grep -c '^diff --git' "$ALL") 个文件) 在 vendor 副本上 apply --check：通过"
echo "汇总补丁在客户端仓库上 apply --check：$CLIENT_CHECK"
