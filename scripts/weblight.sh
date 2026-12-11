#!/system/xbin/sh
# WebLight 服务端守护脚本（init.d / Magisk service.d 通用）
# 可用环境变量覆盖：WEBLIGHT_DIR / WEBLIGHT_LOG / WEBLIGHT_CHECK_INTERVAL

APP_DIR="${WEBLIGHT_DIR:-/data/weblight}"
LOG_FILE="${WEBLIGHT_LOG:-$APP_DIR/weblight.log}"
INTERVAL="${WEBLIGHT_CHECK_INTERVAL:-10}"
BIN="weblight_arm"

log() {
    echo "[$(date '+%Y-%m-%d %H:%M:%S')] $*" >> "$LOG_FILE" 2>/dev/null
}

sleep 5

# 清理可能占用 80 端口的旧服务，避免启动冲突
killall httpd 2>/dev/null
killall "$BIN" 2>/dev/null

if [ ! -d "$APP_DIR" ]; then
    log "目录不存在：$APP_DIR"
    exit 1
fi
cd "$APP_DIR" || exit 1

if [ ! -f "$BIN" ]; then
    log "未找到可执行文件：$APP_DIR/$BIN"
    exit 1
fi
chmod 755 "$BIN"

log "守护进程启动，间隔 ${INTERVAL}s"

# 被终止时先停掉子进程再退出
trap 'killall "$BIN" 2>/dev/null; log "守护进程退出"; exit 0' INT TERM

while true; do
    if ! pgrep -f "$BIN" >/dev/null 2>&1; then
        log "进程未运行，正在拉起"
        nohup "./$BIN" >> "$LOG_FILE" 2>&1 &
    fi
    sleep "$INTERVAL"
done
