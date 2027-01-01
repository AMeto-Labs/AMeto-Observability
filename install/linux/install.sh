#!/usr/bin/env bash
# Ameto — Linux installer (systemd service)
# Usage:
#   sudo ./install.sh                            # interactive
#   sudo ./install.sh --binary /path/to/Ameto.Server
#   sudo ./install.sh --port 5341 --data /var/lib/ameto/data
#   sudo ./install.sh --uninstall
set -euo pipefail

# ── Defaults ──────────────────────────────────────────────────────────────────
BINARY_PATH=""
INSTALL_DIR="/opt/ameto"
DATA_DIR="/var/lib/ameto/data"
HTTP_PORT=5341
SERVICE_NAME="ameto"
SERVICE_USER="ameto"
UNINSTALL=0

# ── Argument parsing ──────────────────────────────────────────────────────────
while [[ $# -gt 0 ]]; do
    case "$1" in
        --binary)    BINARY_PATH="$2";  shift 2 ;;
        --install-dir) INSTALL_DIR="$2"; shift 2 ;;
        --data)      DATA_DIR="$2";     shift 2 ;;
        --port)      HTTP_PORT="$2";    shift 2 ;;
        --service)   SERVICE_NAME="$2"; shift 2 ;;
        --uninstall) UNINSTALL=1;       shift   ;;
        *) echo "Unknown option: $1"; exit 1 ;;
    esac
done

# ── Color helpers ─────────────────────────────────────────────────────────────
CYAN='\033[0;36m'; GREEN='\033[0;32m'; YELLOW='\033[1;33m'; RED='\033[0;31m'; NC='\033[0m'
step()  { echo -e "${CYAN}  >> $*${NC}"; }
ok()    { echo -e "${GREEN}     $*${NC}"; }
warn()  { echo -e "${YELLOW}     $*${NC}"; }
error() { echo -e "${RED}  ERROR: $*${NC}"; exit 1; }

echo ""
echo -e "${CYAN}═══════════════════════════════════════════${NC}"
echo -e "${CYAN}  Ameto  ·  Linux Installer (systemd)${NC}"
echo -e "${CYAN}═══════════════════════════════════════════${NC}"
echo ""

[[ $EUID -ne 0 ]] && error "This script must be run as root (sudo)."

# ── Uninstall ─────────────────────────────────────────────────────────────────
if [[ $UNINSTALL -eq 1 ]]; then
    step "Stopping and disabling service '$SERVICE_NAME' ..."
    systemctl stop    "$SERVICE_NAME" 2>/dev/null || true
    systemctl disable "$SERVICE_NAME" 2>/dev/null || true

    step "Removing service unit file ..."
    rm -f "/etc/systemd/system/${SERVICE_NAME}.service"
    systemctl daemon-reload

    step "Removing install directory $INSTALL_DIR ..."
    rm -rf "$INSTALL_DIR"

    read -rp "  Remove data directory '$DATA_DIR'? [y/N] " yn
    if [[ "$yn" =~ ^[Yy]$ ]]; then
        rm -rf "$DATA_DIR"
        ok "Data directory removed."
    fi

    step "Removing service user '$SERVICE_USER' ..."
    userdel "$SERVICE_USER" 2>/dev/null || warn "User '$SERVICE_USER' not found."

    echo ""
    ok "Uninstall complete."
    echo ""
    exit 0
fi

# ── Locate binary ─────────────────────────────────────────────────────────────
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

if [[ -z "$BINARY_PATH" ]]; then
    for candidate in \
        "$SCRIPT_DIR/Ameto.Server" \
        "$(dirname "$SCRIPT_DIR")/Ameto.Server" \
        "$(dirname "$(dirname "$SCRIPT_DIR")")/publish/Ameto.Server"; do
        if [[ -f "$candidate" ]]; then
            BINARY_PATH="$candidate"
            break
        fi
    done
fi

[[ -z "$BINARY_PATH" || ! -f "$BINARY_PATH" ]] && \
    error "Ameto.Server binary not found. Specify with --binary <path>."

ok "Binary: $BINARY_PATH"

# ── Create service user ───────────────────────────────────────────────────────
step "Creating system user '$SERVICE_USER' ..."
if id "$SERVICE_USER" &>/dev/null; then
    warn "User '$SERVICE_USER' already exists — skipping."
else
    useradd --system --no-create-home --shell /usr/sbin/nologin "$SERVICE_USER"
    ok "User '$SERVICE_USER' created."
fi

# ── Stop running service (upgrade-safe) ─────────────────────────────────────────
# If an existing instance is running it holds the binary open, which makes the
# copy below fail with "Text file busy". Stop it first; it is restarted at the end.
if systemctl is-active --quiet "$SERVICE_NAME" 2>/dev/null; then
    step "Stopping running service '$SERVICE_NAME' for upgrade ..."
    systemctl stop "$SERVICE_NAME"
    ok "Service stopped."
fi

# ── Install files ─────────────────────────────────────────────────────────────
step "Installing to $INSTALL_DIR ..."
mkdir -p "$INSTALL_DIR"
SOURCE_DIR="$(dirname "$BINARY_PATH")"

# Preserve the user's existing config across the copy. The release bundle ships
# a default config.yml; a plain `cp -r` would clobber a customised one (e.g. a
# changed HttpPort). Stash it first and restore it after the copy.
PRESERVED_CONFIG=""
if [[ -f "$INSTALL_DIR/config.yml" ]]; then
    PRESERVED_CONFIG="$(mktemp)"
    cp "$INSTALL_DIR/config.yml" "$PRESERVED_CONFIG"
fi

cp -r "$SOURCE_DIR/." "$INSTALL_DIR/"
chmod +x "$INSTALL_DIR/Ameto.Server"

if [[ -n "$PRESERVED_CONFIG" ]]; then
    cp "$PRESERVED_CONFIG" "$INSTALL_DIR/config.yml"
    rm -f "$PRESERVED_CONFIG"
    warn "Preserved existing config.yml — your settings (e.g. HttpPort) are kept."
fi

# ── Create data directory ─────────────────────────────────────────────────────
step "Creating data directory: $DATA_DIR"
mkdir -p "$DATA_DIR"
chown -R "$SERVICE_USER:$SERVICE_USER" "$DATA_DIR"

# ── Write config.yml ──────────────────────────────────────────────────────────
CONFIG_PATH="$INSTALL_DIR/config.yml"
if [[ ! -f "$CONFIG_PATH" ]]; then
    step "Writing default config.yml ..."
    cat > "$CONFIG_PATH" <<EOF
Ameto:
  NodeId: 0
  DataDirectory: $DATA_DIR
  HttpPort: $HTTP_PORT

  SslCertPath: ""
  SslCertPassword: ""

  # How much of this machine the server may take. 0 = no limit; restart the service after a change.
  Limits:
    CpuCores: 0              # logical processors
    MemoryMB: 0              # megabytes (2 GB = 2048), 512 or more

  RamTargetPercent: 99       # with a MemoryMB above, set this to 75: it is a share of that limit then

  HotTier:
    MaxSizeBytes: 67108864   # 64 MB
    MaxAge: "00:05:00"
    FlushConcurrency: 0      # 0 = auto (cores/2, 2-8). Lower = less RAM, higher = more throughput

  Indexing:
    MaxPropertyFlattenDepth: 5

  Retention:
    VerboseDays: 3
    DebugDays: 3
    InformationDays: 90
    WarningDays: 90
    ErrorDays: 90
    FatalDays: 90

  Replication:
    Enabled: false
    SeedNodes: []
EOF
    ok "Config written to $CONFIG_PATH"
else
    warn "config.yml already exists — skipping (edit manually if needed)."
fi

chown -R "$SERVICE_USER:$SERVICE_USER" "$INSTALL_DIR"

# ── Install systemd service ───────────────────────────────────────────────────
UNIT_FILE="/etc/systemd/system/${SERVICE_NAME}.service"
step "Writing systemd unit: $UNIT_FILE ..."
cat > "$UNIT_FILE" <<EOF
[Unit]
Description=Ameto — high-performance structured log server
Documentation=https://github.com/AMeto-Observability/AMeto-Observability
After=network-online.target
Wants=network-online.target

[Service]
Type=exec
User=$SERVICE_USER
Group=$SERVICE_USER
WorkingDirectory=$INSTALL_DIR
ExecStart=$INSTALL_DIR/Ameto.Server
Restart=on-failure
RestartSec=5s

# Cap glibc malloc arenas. .NET on Linux otherwise spawns up to 8×ncpu
# per-thread arenas that retain freed native memory, inflating RSS by tens
# of MB. Two arenas is plenty for this workload and cut anon RSS ~60 MB.
Environment=MALLOC_ARENA_MAX=2

# Trim RAM after ingest bursts: the GC compacts and returns the ballooned
# heap to the OS instead of keeping it committed until the next gen2.
Environment=DOTNET_GCConserveMemory=5

# Hardening
NoNewPrivileges=true
ProtectSystem=strict
ReadWritePaths=$DATA_DIR $INSTALL_DIR
PrivateTmp=true

# Ensure the server can bind low ports if needed (not required for 5341)
# AmbientCapabilities=CAP_NET_BIND_SERVICE

[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload
systemctl enable "$SERVICE_NAME"

# ── Start service ─────────────────────────────────────────────────────────────
step "Starting $SERVICE_NAME ..."
STARTED_AT="$(date +%s)"
systemctl start "$SERVICE_NAME"
sleep 1
systemctl is-active --quiet "$SERVICE_NAME" && ok "Service is running." || \
    { warn "Service did not start cleanly. Check: journalctl -u $SERVICE_NAME -n 50"; }

# ── What to sign in with ──────────────────────────────────────────────────────
# The server makes admin's password only where it has no accounts yet, and this run may be over an
# install that has them. Its log says which it was, before the line that it is listening.
STARTED_LOG=""
for _ in $(seq 1 20); do
    STARTED_LOG="$(journalctl -u "$SERVICE_NAME" --since "@$STARTED_AT" -o cat --no-pager 2>/dev/null || true)"
    [[ "$STARTED_LOG" == *"Listening on:"* ]] && break
    sleep 1
done
FIND_PASSWORD="sudo journalctl -u $SERVICE_NAME | grep 'RANDOM password' | tail -n 1"
case "$STARTED_LOG" in
    *"RANDOM password"*)
        LOGIN=("admin, with a password made for this install. It is in the log:"
               "  $FIND_PASSWORD"
               "Change it under Settings → Users.") ;;
    *"from Ameto:Auth:AdminPassword"*)
        LOGIN=("admin, with the password set in Ameto:Auth:AdminPassword.") ;;
    *"default password (123123)"*)
        LOGIN=("as before. admin still has the old default password, 123123:"
               "change it now, under Settings → Users.") ;;
    *"Listening on:"*)
        LOGIN=("as before: the accounts and passwords of this install are kept."
               "Never signed in yet? The password made at its first start is in the log, while it keeps that day:"
               "  $FIND_PASSWORD") ;;
    *)
        LOGIN=("the log does not show the server's start yet. A new install makes a password for"
               "admin as it starts, and writes it to the log:"
               "  $FIND_PASSWORD"
               "An install that was here before keeps its accounts and passwords.") ;;
esac

echo ""
echo -e "${GREEN}═══════════════════════════════════════════${NC}"
echo -e "${GREEN}  Installation complete!${NC}"
echo -e "${GREEN}═══════════════════════════════════════════${NC}"
echo ""
echo -e "${CYAN}  UI:      http://localhost:${HTTP_PORT}${NC}"
echo -e "${YELLOW}  Login:   ${LOGIN[0]}${NC}"
for line in "${LOGIN[@]:1}"; do echo -e "${YELLOW}           ${line}${NC}"; done
echo -e "${CYAN}  Config:  ${CONFIG_PATH}${NC}"
echo -e "${CYAN}  Data:    ${DATA_DIR}${NC}"
echo ""
echo "  Manage:"
echo "    Status:    systemctl status $SERVICE_NAME"
echo "    Logs:      journalctl -u $SERVICE_NAME -f"
echo "    Stop:      systemctl stop $SERVICE_NAME"
echo "    Restart:   systemctl restart $SERVICE_NAME"
echo "    Uninstall: sudo ./install.sh --uninstall"
echo ""
