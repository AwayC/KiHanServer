#!/usr/bin/env bash
# 本机验收 (任务书第七节 2~7)：服务端须已用 tools/local_server.sh start 启动 (同样的 KH_* 端口环境变量)。
#   tools/acceptance.sh [项 ...]     项：2 3 4 5 6 7 (默认全部)；输出保存在 $RUN_DIR/acceptance/
# 第 1 项 (黄金对拍) 需要客户端提供 P2 数据包与 P7 回放：KiHan.HeadlessClient --verify-replay <回放> --data <数据包>
set -uo pipefail

ROOT=$(cd "$(dirname "$0")/.." && pwd)
RUN=${RUN_DIR:-$ROOT/run}
HTTP_PORT=${KH_HTTP_PORT:-8080}
GATEWAY_PORT=${KH_GATEWAY_PORT:-9000}
HC=$ROOT/KiHan.HeadlessClient/bin/Release/net8.0/KiHan.HeadlessClient
SERVER=$ROOT/Naruto.Server/bin/Release/net8.0/Naruto.Server
OUT=$RUN/acceptance
NET="--http http://127.0.0.1:$HTTP_PORT --gateway 127.0.0.1:$GATEWAY_PORT"
LOG=$RUN/server.out

cd "$RUN" || { echo "运行目录不存在: $RUN"; exit 2; }
mkdir -p "$OUT"
curl -sf "http://127.0.0.1:$HTTP_PORT/api/admin/stats" >/dev/null || { echo "服务端未运行 (tools/local_server.sh start)"; exit 2; }

ITEMS=("$@")
[[ ${#ITEMS[@]} -eq 0 ]] && ITEMS=(2 3 4 5 6 7)
declare -A RESULT

pass() { RESULT[$1]="通过 $2"; echo "== 验收 $1 通过 $2"; }
fail() { RESULT[$1]="失败 $2"; echo "== 验收 $1 失败 $2"; }
room_of() { grep -oE '^\[(OK|FAIL)\] 房间 [0-9]+' "$1" | head -1 | awk '{print $3}'; }
log_since() { tail -c +"$(( $1 + 1 ))" "$LOG"; }   # 本项开始之后新增的服务端日志
log_size() { stat -c %s "$LOG"; }

item2() {
  echo "== 验收 2：2 个 bot 打完一整场 3v3"
  "$HC" $NET --input bot --record "$OUT/02_records" > "$OUT/02_bot.txt" 2>&1
  local rc=$?
  tail -2 "$OUT/02_bot.txt"
  local room; room=$(room_of "$OUT/02_bot.txt")
  # 双方客户端录制的回放 (逐帧哈希) 离线重放
  "$HC" --verify-replay "$OUT/02_records" > "$OUT/02_verify_records.txt" 2>&1
  local rc2=$?
  tail -1 "$OUT/02_verify_records.txt"
  [[ $rc -eq 0 && $rc2 -eq 0 ]] && pass 2 "(房间 $room)" || fail 2 "(exit $rc / 录制回放重放 exit $rc2)"
}

item3() {
  echo "== 验收 3：损伤网络 loss 0.2 delay 80 jitter 30 reorder 0.05 dup 0.02"
  "$HC" $NET --input bot --loss 0.2 --delay 80 --jitter 30 --reorder 0.05 --dup 0.02 > "$OUT/03_impaired.txt" 2>&1
  local rc=$?
  tail -2 "$OUT/03_impaired.txt"
  [[ $rc -eq 0 ]] && pass 3 "(房间 $(room_of "$OUT/03_impaired.txt"))" || fail 3 "(exit $rc)"
}

item4() {
  echo "== 验收 4：对局中 kill -9 一个客户端"
  local tag="kill$(date +%s)" s0; s0=$(log_size)
  "$HC" $NET --input bot --clients 1 --user-prefix "${tag}a" > "$OUT/04_survivor.txt" 2>&1 & local a=$!
  sleep 0.3
  "$HC" $NET --input bot --clients 1 --user-prefix "${tag}b" > "$OUT/04_killed.txt" 2>&1 & local b=$!
  sleep 20
  local t0; t0=$(date +%s.%N)
  kill -9 $b; wait $b 2>/dev/null
  echo "kill -9 于 $(date -d @"$t0" +%T.%3N)"
  wait $a; local rc=$?
  local t1; t1=$(date +%s.%N)
  tail -2 "$OUT/04_survivor.txt"
  log_since "$s0" | grep -E "kcp2k 超时|对局中掉线|结算: reason" | cut -c1-220 | tee "$OUT/04_server.txt"
  local dt; dt=$(awk -v a="$t0" -v b="$t1" 'BEGIN { printf "%.1f", b - a }')
  echo "存活方从 kill 到退出 ${dt}s"
  if [[ $rc -eq 0 ]] && grep -q "reason 1" "$OUT/04_survivor.txt" && grep -q "大厅已结算" "$OUT/04_survivor.txt"; then
    pass 4 "(kill 后 ${dt}s 收到 2007 reason 1 并退出)"
  else
    fail 4 "(exit $rc)"
  fi
}

item5() {
  echo "== 验收 5：c1 在 2006 谎报胜者、2014 上报假哈希"
  local s0; s0=$(log_size)
  "$HC" $NET --input bot --tamper-result --tamper-hash --tamper-client 1 > "$OUT/05_tamper.txt" 2>&1
  local rc=$?
  tail -2 "$OUT/05_tamper.txt"
  local room; room=$(room_of "$OUT/05_tamper.txt")
  log_since "$s0" | grep -E "房间 $room .*(\[Desync\]|\[ResultMismatch\]|上报 2006|结算:)|\[(Desync|ResultMismatch)\] 房间 $room " | cut -c1-260 | tee "$OUT/05_server.txt"
  if [[ $rc -eq 0 ]] && grep -q "\[Desync\]" "$OUT/05_server.txt" && grep -q "\[ResultMismatch\]" "$OUT/05_server.txt" && grep -q "来源 server" "$OUT/05_server.txt"; then
    pass 5 "(房间 $room 结果不变，不同步已记录)"
  else
    fail 5 "(exit $rc)"
  fi
}

item6() {
  echo "== 验收 6：版本 / 数据包不一致的客户端进房"
  "$HC" $NET --fake-data-hash deadbeefdeadbeef > "$OUT/06_data_hash.txt" 2>&1; local rc1=$?
  "$HC" $NET --fake-version 999 > "$OUT/06_version.txt" 2>&1; local rc2=$?
  grep -E "^\[OK\]|^\[FAIL\]" "$OUT/06_data_hash.txt" "$OUT/06_version.txt" | cut -c1-200
  local n; n=$(cat "$OUT/06_data_hash.txt" "$OUT/06_version.txt" | grep -c "进房 -3005 (符合预期，已被断开)")
  [[ $rc1 -eq 0 && $rc2 -eq 0 && $n -eq 4 ]] && pass 6 "(4 个客户端均收到 -3005 并被断开)" || fail 6 "(exit $rc1/$rc2，符合预期 $n/4)"
}

item7() {
  echo "== 验收 7：--rooms 100 并发 (random 输入，每局不同)，服务器回放逐局离线重放；校验器 bench"
  local s0; s0=$(log_size)
  local r0; r0=$(wc -l < data/game_results.jsonl 2>/dev/null || echo 0)
  local start; start=$(date +%s)
  "$HC" $NET --input random --seed "${SEED:-7}" --rooms 100 --quiet > "$OUT/07_rooms100.txt" 2>&1
  local rc=$?
  echo "联机用时 $(( $(date +%s) - start ))s"
  tail -1 "$OUT/07_rooms100.txt"
  # 本轮各房间的服务器回放 (大厅结算日志的 replay 字段)，复制到单独目录后逐个单房间重放
  rm -rf "$OUT/07_server_replays" && mkdir -p "$OUT/07_server_replays"
  tail -n +"$(( r0 + 1 ))" data/game_results.jsonl | jq -r '.replay // empty' | while read -r f; do cp "$f" "$OUT/07_server_replays/"; done
  local nrep; nrep=$(ls "$OUT/07_server_replays" | wc -l)
  "$HC" --verify-replay "$OUT/07_server_replays" > "$OUT/07_verify_server_replays.txt" 2>&1
  local rc2=$?
  tail -1 "$OUT/07_verify_server_replays.txt"
  log_since "$s0" | grep "\[stats\]" | grep -E "对局中 [1-9]" | tail -1 | cut -c1-220
  "$SERVER" bench --rooms 100 --games 16 --StatsLogIntervalSec 0 2>&1 | grep -E "\[bench\]|BENCH" | tee "$OUT/07_bench.txt" | tail -1
  local rc3=${PIPESTATUS[0]}
  if [[ $rc -eq 0 && $rc2 -eq 0 && $rc3 -eq 0 && $nrep -eq 100 ]]; then
    pass 7 "(100 房间完成，服务器回放 $nrep 个单房间重放一致，bench 一致)"
  else
    fail 7 "(联机 exit $rc，回放 $nrep 个 重放 exit $rc2，bench exit $rc3)"
  fi
}

for i in "${ITEMS[@]}"; do "item$i"; echo; done

echo "== 汇总"
failed=0
for i in "${ITEMS[@]}"; do
  echo "验收 $i: ${RESULT[$i]}"
  [[ ${RESULT[$i]} == 通过* ]] || failed=1
done
exit $failed
