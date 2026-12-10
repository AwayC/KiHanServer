#!/usr/bin/env bash
# 本机联调：在 run/ 目录 (可用 RUN_DIR 指定) 后台启动 / 停止服务端。
#   tools/local_server.sh start [--Key value ...]   编译 (Release)、缺数据包时导出开发数据包、后台启动并等待端口就绪
#   tools/local_server.sh stop                      SIGTERM 优雅退出 (10 秒后仍未退出则 SIGKILL)
#   tools/local_server.sh status                    运行状态与 /api/admin/stats
# 端口用环境变量覆盖：KH_HTTP_PORT (默认 8080)、KH_GATEWAY_PORT (9000)、KH_BATTLE_PORT (8888)
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/.." && pwd)
RUN=${RUN_DIR:-$ROOT/run}
HTTP_PORT=${KH_HTTP_PORT:-8080}
GATEWAY_PORT=${KH_GATEWAY_PORT:-9000}
BATTLE_PORT=${KH_BATTLE_PORT:-8888}
SERVER=$ROOT/Naruto.Server/bin/Release/net8.0/Naruto.Server
HEADLESS=$ROOT/KiHan.HeadlessClient/bin/Release/net8.0/KiHan.HeadlessClient
PID_FILE=$RUN/server.pid

cmd=${1:-status}
shift || true

running() { [[ -f $PID_FILE ]] && kill -0 "$(cat "$PID_FILE")" 2>/dev/null; }

case $cmd in
  start)
    if running; then echo "服务端已在运行 (pid $(cat "$PID_FILE"))"; exit 0; fi
    dotnet build "$ROOT/KiHan.sln" -c Release -v quiet -nologo >/dev/null
    mkdir -p "$RUN"
    cd "$RUN"
    [[ -f server.json ]] || cp "$ROOT/Naruto.Server/server.json" .
    [[ -f data/logic_data.json ]] || "$HEADLESS" export-dev-pack data/logic_data.json
    nohup "$SERVER" --HttpPort "$HTTP_PORT" --GatewayPort "$GATEWAY_PORT" --BattlePort "$BATTLE_PORT" --LogFile logs/server.log "$@" > server.out 2>&1 &
    echo $! > "$PID_FILE"
    for _ in $(seq 1 100); do
      if curl -sf "http://127.0.0.1:$HTTP_PORT/api/admin/stats" >/dev/null 2>&1; then
        echo "服务端已启动 (pid $(cat "$PID_FILE"))：HTTP $HTTP_PORT，网关 $GATEWAY_PORT，战斗 UDP $BATTLE_PORT，目录 $RUN"
        exit 0
      fi
      if ! running; then echo "服务端启动失败："; tail -20 server.out; exit 1; fi
      sleep 0.1
    done
    echo "等待服务端就绪超时"; tail -20 server.out; exit 1
    ;;
  stop)
    if ! running; then echo "服务端未运行"; rm -f "$PID_FILE"; exit 0; fi
    pid=$(cat "$PID_FILE")
    kill -TERM "$pid"
    for _ in $(seq 1 100); do kill -0 "$pid" 2>/dev/null || { echo "服务端已停止"; rm -f "$PID_FILE"; exit 0; }; sleep 0.1; done
    echo "10 秒内未退出，SIGKILL"; kill -KILL "$pid"; rm -f "$PID_FILE"
    ;;
  status)
    if running; then
      echo "运行中 (pid $(cat "$PID_FILE"))"
      curl -s "http://127.0.0.1:$HTTP_PORT/api/admin/stats"; echo
    else
      echo "未运行"
    fi
    ;;
  *)
    echo "用法: $0 start|stop|status [--Key value ...]"; exit 2
    ;;
esac
