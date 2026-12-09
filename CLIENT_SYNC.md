# CLIENT_SYNC — 客户端镜像改动记录

服务端仓库在 `ClientMirror/` 维护客户端代码的镜像。镜像里的每一处改动都记录在这里，并能导出成可直接在客户端仓库 `git apply` 的补丁，客户端侧照着它反向对齐。

## 基线

| 项 | 值 |
|---|---|
| 当前 vendor tag | `server-base-v1` |
| 客户端提交 | `cb303b40a1367a76b182834601dd2adcde20cb5c` |
| vendor 提交 (`client-vendor`) | `d26b153` (`vendor: client server-base-v1 cb303b40a1367a76b182834601dd2adcde20cb5c`) |
| 基线合并提交 (主分支) | `9619ad5` |
| 基线 `run_all.sh` | Combat 2 项失败 (「起跳后落地触发 onLand」「落地前移 0.9 后惯性清零」，客户端遗留问题)，其余全部通过 |

镜像路径 (相对客户端仓库根，原样副本，不含 `.meta`)：`.agents/`、`Assets/Scripts/`、`Assets/Editor/`、`Tests/LogicTests/`、`.editorconfig`、`.gitattributes`、`.gitignore`、`action_template.json`、`example.json`、`skills_example.json`、`spawns_example.json` (Combat 场景 14 读取仓库根的 `action_template.json`)。

## 规则

1. `client-vendor` 分支只放客户端 tag 的原样副本，永不修改；用 `tools/vendor_client.sh <客户端仓库> <tag>` 生成 `vendor: client <tag> <sha>` 提交，再合并进主分支。
2. 镜像改动只在主分支做，一次改动一个提交，提交信息以 `mirror: M-编号` 开头，同一提交在本文件追加一条记录；镜像改动不混进服务端提交。
3. 记录的「提交」字段在改动提交之后由 `tools/export_client_patches.sh --fill-sha` 回填 (提交无法包含自身的 sha)；导出脚本按提交信息 `mirror: M-编号` 查找提交。
4. 补丁：`tools/export_client_patches.sh` 输出到 `CLIENT_SYNC/patches/`，每条记录一个 `M-编号.patch` (逐条审阅)，另有汇总补丁 `all-vs-<vendor tag>.patch` (= `git diff client-vendor HEAD --relative=ClientMirror`，以它为准在客户端 tag 上 `git apply`)。
5. 客户端发布新 tag：`tools/vendor_client.sh` → 合并进主分支 (冲突以客户端为准，镜像改动在新代码上重做并在记录中写明) → 已对齐的记录标「已对齐 @<tag>」→ `git diff client-vendor -- ClientMirror` 只剩未对齐的记录 → 重跑 `run_all.sh`、`--verify-replay` 与受影响的验收项。

## 记录
