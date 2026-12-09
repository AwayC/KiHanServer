#!/usr/bin/env bash
# 用客户端某个已推送的 tag 整体替换 client-vendor 分支上的 ClientMirror/ (原样副本，不含 .meta)，提交 "vendor: client <tag> <sha>"。
# 只在 client-vendor 上提交；不会改动当前工作区与当前分支。合并进主分支由人工执行 (见 CLIENT_SYNC.md「客户端更新后的同步」)。
#
# 用法: tools/vendor_client.sh <客户端仓库路径> <tag>
#   例: tools/vendor_client.sh ~/workspaces/KiHan server-base-v1
set -euo pipefail

CLIENT_REPO=${1:?用法: tools/vendor_client.sh <客户端仓库路径> <tag>}
TAG=${2:?缺少 tag}
SERVER_REPO=$(git -C "$(dirname "$0")/.." rev-parse --show-toplevel)
BRANCH=client-vendor
MIRROR=ClientMirror

# 镜像的客户端路径 (相对客户端仓库根)。增删路径时同步修改 CLIENT_SYNC.md 头部说明
PATHS=(
  .agents
  Assets/Scripts
  Assets/Editor
  Tests/LogicTests
  .editorconfig
  .gitattributes
  .gitignore
  action_template.json
  example.json
  skills_example.json
  spawns_example.json
)

# 只认已推送到远端的 tag
git -C "$CLIENT_REPO" fetch --quiet origin "refs/tags/$TAG:refs/tags/$TAG"
if ! git -C "$CLIENT_REPO" ls-remote --exit-code --tags origin "refs/tags/$TAG" >/dev/null; then
  echo "tag $TAG 不在客户端远端上" >&2; exit 1
fi
SHA=$(git -C "$CLIENT_REPO" rev-parse "$TAG^{commit}")

WT=$(mktemp -d)
trap 'git -C "$SERVER_REPO" worktree remove --force "$WT" >/dev/null 2>&1 || true; rm -rf "$WT"' EXIT

if git -C "$SERVER_REPO" show-ref --verify --quiet "refs/heads/$BRANCH"; then
  git -C "$SERVER_REPO" worktree add --quiet "$WT" "$BRANCH"
else
  # 首次：无历史的孤儿分支，只含 ClientMirror/
  git -C "$SERVER_REPO" worktree add --quiet --detach "$WT"
  git -C "$WT" checkout --quiet --orphan "$BRANCH"
  git -C "$WT" rm -rf --quiet . >/dev/null
  git -C "$WT" clean -fdxq
fi

rm -rf "${WT:?}/$MIRROR"
mkdir -p "$WT/$MIRROR"
git -C "$CLIENT_REPO" archive --format=tar "$SHA" -- "${PATHS[@]}" | tar -x -C "$WT/$MIRROR"
find "$WT/$MIRROR" -name '*.meta' -type f -delete

# 原样副本：客户端 .gitignore 可能忽略其中被强制跟踪的文件，这里一律 -f
git -C "$WT" add -A -f "$MIRROR"
if git -C "$WT" diff --cached --quiet; then
  echo "ClientMirror 与 $TAG 无差异，不提交"
else
  git -C "$WT" commit --quiet -m "vendor: client $TAG $SHA"
  echo "已提交 $(git -C "$WT" rev-parse --short HEAD) vendor: client $TAG $SHA"
fi
