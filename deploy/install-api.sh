#!/usr/bin/env bash
#
# FIDM 后端安装 / 升级脚本（Debian、Ubuntu、CentOS、Rocky、Alpine 均可）
#
# 用法（在服务器上以 root 执行）：
#   FIDM_LISTEN=http://127.0.0.1:5279 \
#   FIDM_DOWNLOAD_DIR=/var/lib/fidm/downloads \
#   bash install-api.sh /tmp/fidm-api-1.0.0-linux-x64.tar.gz
#
# 设计取舍：
#   1. 只监听回环，对外统一走 Nginx 反代。API 没有内置鉴权，
#      直接把 5279 暴露到公网等于给陌生人一个「往你磁盘写文件」的接口。
#   2. 用独立系统用户运行，且 systemd 开了 ProtectSystem=strict，
#      进程只能写 /var/lib/fidm，被拿下也扩大不了战果。
#   3. 解压到临时目录再整体替换，避免升级中途失败留下半新半旧的程序目录。

set -euo pipefail

ARCHIVE="${1:-}"
INSTALL_DIR="${FIDM_INSTALL_DIR:-/opt/fidm}"
DATA_DIR="${FIDM_DATA_DIR:-/var/lib/fidm}"
SERVICE_USER="${FIDM_USER:-fidm}"
LISTEN="${FIDM_LISTEN:-http://127.0.0.1:5279}"
DOWNLOAD_DIR="${FIDM_DOWNLOAD_DIR:-$DATA_DIR/downloads}"
ENV_DIR=/etc/fidm
ENV_FILE="$ENV_DIR/fidm.env"
UNIT_FILE=/etc/systemd/system/fidm-api.service
SERVICE_NAME=fidm-api

info()  { printf '\033[36m==>\033[0m %s\n' "$*"; }
warn()  { printf '\033[33m警告:\033[0m %s\n' "$*"; }
fail()  { printf '\033[31m错误:\033[0m %s\n' "$*" >&2; exit 1; }

# ---------- 前置检查 ----------

[ "$(id -u)" -eq 0 ] || fail '需要 root 权限运行（或 sudo bash install-api.sh ...）'

[ -n "$ARCHIVE" ] || fail '缺少参数：tar.gz 包路径。例：bash install-api.sh /tmp/fidm-api-1.0.0-linux-x64.tar.gz'
[ -f "$ARCHIVE" ] || fail "找不到安装包：$ARCHIVE"

command -v systemctl >/dev/null 2>&1 || fail '本机没有 systemd，无法安装为服务。容器里请直接用 Dockerfile 部署。'

if ! command -v tar >/dev/null 2>&1; then
    fail '缺少 tar，先安装：apt install tar / yum install tar'
fi

# ---------- 用户与目录 ----------

if id "$SERVICE_USER" >/dev/null 2>&1; then
    info "复用已有用户 $SERVICE_USER"
else
    NOLOGIN=/usr/sbin/nologin
    [ -x "$NOLOGIN" ] || NOLOGIN=/sbin/nologin
    [ -x "$NOLOGIN" ] || NOLOGIN=/bin/false

    info "创建系统用户 $SERVICE_USER"
    useradd --system --home-dir "$DATA_DIR" --no-create-home --shell "$NOLOGIN" "$SERVICE_USER"
fi

# 先停服务再替换文件：正在运行的进程持有旧 dll，直接覆盖会遇到「文本文件忙」。
if systemctl is-active --quiet "$SERVICE_NAME"; then
    info "停止旧服务"
    systemctl stop "$SERVICE_NAME"
fi

info "解压到 $INSTALL_DIR"
TMP_DIR="$(mktemp -d)"
trap 'rm -rf "$TMP_DIR"' EXIT
tar -xzf "$ARCHIVE" -C "$TMP_DIR"

[ -f "$TMP_DIR/Fidm.Api" ] || fail '压缩包里没有 Fidm.Api，确认传的是 fidm-api-*-linux-*.tar.gz'

install -d -m 0755 "$INSTALL_DIR"
# 清空但不删目录本身：目录的属主与权限要保持，否则下次升级又要修一遍。
find "$INSTALL_DIR" -mindepth 1 -maxdepth 1 -exec rm -rf {} +
cp -a "$TMP_DIR"/. "$INSTALL_DIR"/
chmod 0755 "$INSTALL_DIR/Fidm.Api"
chown -R root:root "$INSTALL_DIR"

info "准备数据目录 $DATA_DIR"
install -d -m 0750 -o "$SERVICE_USER" -g "$SERVICE_USER" "$DATA_DIR"
install -d -m 0750 -o "$SERVICE_USER" -g "$SERVICE_USER" "$DATA_DIR/state"
install -d -m 0750 -o "$SERVICE_USER" -g "$SERVICE_USER" "$DOWNLOAD_DIR"

# ---------- 运行配置 ----------

info "写入 $ENV_FILE"
install -d -m 0750 "$ENV_DIR"
cat > "$ENV_FILE" <<EOF
# 由 install-api.sh 生成，升级时会被覆盖。想长期改动请改本脚本或改用 override。
FIDM_LISTEN=$LISTEN
FIDM_STATE_DIR=$DATA_DIR/state
FIDM_DOWNLOAD_DIR=$DOWNLOAD_DIR
EOF
chmod 0640 "$ENV_FILE"

# ---------- systemd ----------

info "写入 $UNIT_FILE"
# 这里用不带引号的 heredoc，让路径与用户名跟着脚本变量走。
cat > "$UNIT_FILE" <<EOF
[Unit]
Description=FIDM API (Free IDM backend)
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=$SERVICE_USER
Group=$SERVICE_USER
WorkingDirectory=$INSTALL_DIR
EnvironmentFile=$ENV_FILE
ExecStart=$INSTALL_DIR/Fidm.Api
Restart=on-failure
RestartSec=5s

# 只给数据目录写权限，其余文件系统只读。被拿下来也改不了二进制。
StateDirectory=fidm
StateDirectoryMode=0750
NoNewPrivileges=true
PrivateTmp=true
ProtectSystem=strict
ProtectHome=true
ProtectKernelTunables=true
ProtectControlGroups=true
RestrictSUIDSGID=true
LockPersonality=true

[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload
systemctl enable "$SERVICE_NAME" >/dev/null 2>&1 || true
systemctl restart "$SERVICE_NAME"

# ---------- 健康检查 ----------

PORT="$(printf '%s' "$LISTEN" | sed -E 's|.*:([0-9]+).*|\1|')"
[ -n "$PORT" ] || PORT=5279

info "等待服务就绪（端口 $PORT）"
READY=0
for _ in $(seq 1 20); do
    if curl -fsS --max-time 2 "http://127.0.0.1:$PORT/api/health" >/dev/null 2>&1; then
        READY=1
        break
    fi
    sleep 0.5
done

if [ "$READY" -ne 1 ]; then
    warn '健康检查未通过，下面是最近日志：'
    journalctl -u "$SERVICE_NAME" -n 40 --no-pager || true
    fail '服务启动失败。'
fi

info '服务已启动并通过健康检查'
echo
echo "  安装目录  $INSTALL_DIR"
echo "  数据目录  $DATA_DIR"
echo "  下载目录  $DOWNLOAD_DIR"
echo "  监听地址  $LISTEN"
echo
echo "  查看状态  systemctl status $SERVICE_NAME"
echo "  查看日志  journalctl -u $SERVICE_NAME -f"
echo

if printf '%s' "$LISTEN" | grep -qE '0\.0\.0\.0|\*|\[::\]'; then
    warn '当前直接监听所有网卡。API 没有内置鉴权，任何人都能提交下载任务并往磁盘写文件。'
    warn '建议改成 127.0.0.1 并用 Nginx 反代，参考 deploy/nginx-fidm.conf。'
else
    echo '  对外访问请用 Nginx 反代，示例见 deploy/nginx-fidm.conf（含 Basic Auth）。'
    echo
fi
