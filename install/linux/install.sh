#!/usr/bin/env bash
# Ameto — Linux installer (systemd service)
# Usage:
#   sudo ./install.sh                            # a new install, or an upgrade of the one that is here
#   sudo ./install.sh --binary /path/to/Ameto.Server
#   sudo ./install.sh --port 5341 --data /var/lib/ameto/data
#   sudo ./install.sh --uninstall                # asks before it deletes the data
#
# An upgrade keeps config.yml and goes on with the data where it is. --port changes the port of an
# install that is here; --data is refused while that install has its data in another directory.
set -euo pipefail

# ── Defaults ──────────────────────────────────────────────────────────────────
BINARY_PATH=""
INSTALL_DIR=""            # --install-dir; else where the service runs from, else /opt/ameto
DATA_DIR=""               # --data; else what the install has, else /var/lib/<service>/data
HTTP_PORT=""              # --port; else what config.yml has
SERVICE_NAME="ameto"
SERVICE_USER="ameto"
UNINSTALL=0
UNIT_DIR="/etc/systemd/system"
SCRIPT="${BASH_SOURCE[0]-}"

# ── Color helpers ─────────────────────────────────────────────────────────────
CYAN='\033[0;36m'; GREEN='\033[0;32m'; YELLOW='\033[1;33m'; RED='\033[0;31m'; NC='\033[0m'
step()  { echo -e "${CYAN}  >> $*${NC}"; }
ok()    { echo -e "${GREEN}     $*${NC}"; }
warn()  { echo -e "${YELLOW}     $*${NC}"; }
error() { echo -e "${RED}  ERROR: $*${NC}"; exit 1; }

require_root() { [[ $EUID -eq 0 ]] || error "This script must be run as root (sudo)."; }
has_terminal() { [[ -t 0 ]]; }

# ── What the server reads ─────────────────────────────────────────────────────
# config.yml, and over it the environment of the service (Ameto__<key>), as in Program.cs.

# edit_config <file> <key>: prints what stands after the key directly under `Ameto:`, its colon
# included. With a third argument: prints the whole file, with that as the value of the key.
edit_config() {
    KEY="$2" VALUE="${3-}" awk -v set="$(( $# > 2 ))" '
        function spaces(n,   s) { s = ""; while (n-- > 0) s = s " "; return s }
        function write_key(n) { print spaces(n) ENVIRON["KEY"] ": " ENVIRON["VALUE"] cr; done = 1 }
        {
            cr = sub(/\r$/, "") ? "\r" : ""
            if ($0 ~ /^[ \t]*(#|$)/) { if (set) print $0 cr; next }
            match($0, /^ */); pad = RLENGTH
            rest = substr($0, pad + 1); colon = index(rest, ":")
            name = tolower(substr(rest, 1, colon - 1)); gsub(/["\047 \t]/, "", name)
            if (pad == 0) {
                if (set && inside && !done) write_key(level ? level : 2)
                inside = (name == "ameto"); level = 0
            } else if (inside) {
                if (!level) level = pad
                if (pad == level && !done && name == tolower(ENVIRON["KEY"])) {
                    if (set) { write_key(pad); next }
                    print substr(rest, colon); exit
                }
            }
            if (set) print $0 cr
        }
        END { if (set && !done) { if (!inside) print "Ameto:"; write_key(level ? level : 2) } }
    ' "$1"
}

# config_value <file> <key>: prints nothing where the key is not there. Fails on a value that is empty,
# and on one written in a way this script does not read: better no answer than a wrong directory.
config_value() {
    local raw single="^'(([^']|'')*)'" double='^"([^"\]*)"'
    [[ -f "$1" ]] || return 0
    raw="$(edit_config "$1" "$2")"
    [[ -n "$raw" ]] || return 0
    raw="${raw#:}"
    raw="${raw#"${raw%%[![:space:]]*}"}"
    if   [[ "$raw" =~ $single ]]; then raw="${BASH_REMATCH[1]//\'\'/\'}"
    elif [[ "$raw" =~ $double ]]; then raw="${BASH_REMATCH[1]}"
    else
        case "$raw" in "~"|\'*|\"*|\|*|\>*|\&*|\**|\!*|\{*|\[*|\#*) return 1 ;; esac
        raw="${raw%%[[:space:]]#*}"
        raw="${raw%"${raw##*[![:space:]]}"}"
    fi
    [[ -n "$raw" ]] || return 1
    printf '%s\n' "$raw"
}

# set_config <key> <value>: one line of config.yml changes, the rest of the file stays as it is.
set_config() {
    local file new
    file="$(realpath -- "$CONFIG_PATH")"
    new="$(mktemp "$file.XXXXXX")"
    cp -p -- "$file" "$new"
    edit_config "$file" "$1" "$2" > "$new"
    mv -- "$new" "$file"
}

# yaml_word <path>: the path as it can stand in config.yml.
yaml_word() {
    if [[ "$1" =~ ^[A-Za-z0-9/._-]+$ ]]; then printf '%s\n' "$1"; else printf "'%s'\n" "${1//\'/\'\'}"; fi
}

unit_show()   { systemctl show "$SERVICE_NAME" -p "$1" --value 2>/dev/null || true; }
unit_exists() { [[ -n "$(unit_show FragmentPath)" ]]; }

# unit_value <key>: Ameto__<key> in the environment of the service, its drop-ins and files included.
unit_value() {
    {
        unit_show Environment | xargs -rn1 printf '%s\n'
        unit_show EnvironmentFiles | sed -n 's/ (ignore_errors=.*)$//p' | while IFS= read -r file; do
            sed -E "s/\r$//; s/^([^=]*)=[\"'](.*)[\"']$/\1=\2/" "$file" 2>/dev/null || true
            echo
        done
    } | sed -nE "s/^Ameto__$1=//Ip" | tail -n 1
}

# setting <key>: what the server has for it, and nothing where neither names it.
setting() {
    local value
    value="$(unit_value "$1")"
    if [[ -n "$value" ]]; then printf '%s\n' "$value"; else config_value "$CONFIG_PATH" "$1"; fi
}

# The data directory as the server resolves it: a relative one counts from its working directory.
data_directory() {
    local dir base="$INSTALL_DIR"
    dir="$(setting DataDirectory)" || return 1
    if unit_exists; then base="$(unit_show WorkingDirectory)"; base="${base#[-!]}"; fi
    [[ "${dir:=data}" == /* ]] || dir="$base/$dir"
    dir="$(realpath -ms -- "$dir")"
    # Its own name stays as it is where it is a link: what is removed around it must not take the link.
    if [[ "$dir" != / ]]; then base="$(realpath -m -- "$(dirname -- "$dir")")"; dir="${base%/}/$(basename -- "$dir")"; fi
    printf '%s\n' "$dir"
}

# Where the service runs from. An install in a directory of its own is found without --install-dir.
service_directory() {
    local exe
    exe="$(unit_show ExecStart | sed -nE 's/^\{ path=(.*) ; argv\[\]=.*/\1/p' | head -n 1)"
    [[ "$(basename -- "$exe")" == Ameto.Server ]] || return 1
    realpath -m -- "$(dirname -- "$exe")"
}

has_files() { [[ -d "$1" && -n "$(find -L "$1" -mindepth 1 -maxdepth 1 ! -name lost+found -print -quit)" ]]; }
same_path() { [[ "$(realpath -m -- "$1")" == "$(realpath -m -- "$2")" ]]; }

# Directories that hold more than Ameto, whatever an option or config.yml says: never deleted, and
# never given to the user of the service as a whole.
shared_directory() {
    [[ "$1" =~ ^/home/[^/]+$ ]] && return 0
    case "$1" in
        /|/bin|/boot|/dev|/etc|/home|/lib|/lib64|/media|/mnt|/opt|/proc|/root|/run|/sbin|/srv|/sys|/tmp) return 0 ;;
        /usr|/usr/bin|/usr/lib|/usr/sbin|/usr/share|/usr/local|/usr/local/bin|/usr/local/lib|/usr/local/sbin) return 0 ;;
        /var|/var/lib|/var/log|/var/opt|/var/tmp) return 0 ;;
    esac
    return 1
}

# The options that name this install where it is not the usual one.
install_options() {
    [[ "$SERVICE_NAME" == ameto ]]     || printf ' --service %q' "$SERVICE_NAME"
    [[ "$INSTALL_DIR" == /opt/ameto ]] || printf ' --install-dir %q' "$INSTALL_DIR"
}

# ── Uninstall ─────────────────────────────────────────────────────────────────

# clear_directory <dir> <kept>...: removes what is in it, except the kept paths and what leads to
# them, and the directory itself if nothing is left.
clear_directory() {
    local dir="${1:?}" entry kept; shift
    for entry in "$dir"/* "$dir"/.[!.]* "$dir"/..?*; do
        [[ -e "$entry" || -L "$entry" ]] || continue
        for kept in "$@"; do
            [[ "$entry" != "$kept" ]] || continue 2
            if [[ "$kept" == "$entry"/* ]]; then clear_directory "$entry" "$@"; continue 2; fi
        done
        rm -rf -- "${entry:?}"
    done
    rmdir -- "$dir" 2>/dev/null || true
}

uninstall() {
    local data="" real="" answer="" dir note="" mixed=0 unused=() kept=()

    # The directory the server uses. --data is for an install whose config.yml is gone.
    if [[ -f "$CONFIG_PATH" ]] || unit_exists; then
        data="$(data_directory)" || warn "DataDirectory in $CONFIG_PATH cannot be read: no data is deleted."
        [[ -z "$DATA_DIR" || -z "$data" ]] || same_path "$DATA_DIR" "$data" || \
            error "the data of this server is in $data, not in $DATA_DIR. Nothing was changed: leave --data out."
    else
        for dir in "$DATA_DIR" "$INSTALL_DIR/data" "/var/lib/$SERVICE_NAME/data"; do
            if [[ -z "$data" ]] && has_files "$dir"; then data="$(realpath -ms -- "$dir")"; fi
        done
    fi
    if [[ -n "$data" ]] && has_files "$data"; then real="$(realpath -- "$data")"; fi

    # Asked before anything is touched. Without a yes the data stays.
    if [[ -n "$real" ]]; then
        echo "  The data of this server is in $data ($(du -sh -- "$real" 2>/dev/null | cut -f1)):"
        echo "  logs, traces, metrics, accounts, API keys, alert rules."
        [[ "$real" == "$data" ]] || echo "  That is a link to $real."
        echo ""
        if shared_directory "$real" || [[ "$INSTALL_DIR" == "$real"/* ]]; then
            warn "The directory holds more than that, and this script does not delete it."
        elif ! has_terminal; then
            warn "No terminal to answer in: the data stays."
        else
            read -rp "  Delete $data and everything in it, for good? Type yes to delete, Enter to keep it: " answer || true
        fi
        echo ""
    fi

    step "Stopping and disabling service '$SERVICE_NAME' ..."
    systemctl stop    "$SERVICE_NAME" 2>/dev/null || true
    systemctl disable "$SERVICE_NAME" 2>/dev/null || true

    step "Removing service unit file ..."
    rm -f -- "${UNIT_DIR:?}/${SERVICE_NAME:?}.service"
    systemctl daemon-reload

    if [[ "${answer,,}" == yes ]]; then
        step "Deleting $data ..."
        rm -rf -- "${real:?}" || true
        if has_files "$real"; then
            warn "Not all of it could be deleted."
        else
            if [[ -L "$data" ]]; then rm -f -- "${data:?}"; fi
            real=""
            ok "Data directory removed."
        fi
    fi
    [[ -z "$real" ]] || kept+=("$data" "$real")

    # Nobody was asked about data that no setting names, as of a server that was pointed elsewhere since.
    while IFS= read -r dir; do
        if [[ -z "$real" ]] || ! same_path "$dir" "$real"; then unused+=("$dir"); kept+=("$dir"); fi
    done < <(find "$INSTALL_DIR" -name Ameto.db -exec dirname {} \; 2>/dev/null)

    # config.yml stays with the data it names: an install after this one goes on with both.
    if [[ ${#kept[@]} -gt 0 && -f "$CONFIG_PATH" ]]; then kept+=("$CONFIG_PATH"); fi

    step "Removing the program from $INSTALL_DIR ..."
    for dir in "${kept[@]}"; do [[ "$INSTALL_DIR/" != "$dir"/* ]] || mixed=1; done
    if [[ $mixed -eq 1 ]]; then
        warn "The data is in that directory itself: nothing in it was removed."
    else
        clear_directory "$INSTALL_DIR" "${kept[@]}"
    fi

    if [[ ${#kept[@]} -eq 0 ]]; then
        if grep -qsx "User=$SERVICE_USER" "$UNIT_DIR"/*.service; then
            ok "The user '$SERVICE_USER' stays: another service runs as it."
        else
            step "Removing service user '$SERVICE_USER' ..."
            userdel "$SERVICE_USER" 2>/dev/null || warn "User '$SERVICE_USER' not found."
        fi
        echo ""
        ok "Uninstall complete."
    else
        echo ""
        ok "Uninstall complete. Kept:"
        [[ -z "$real" ]] || echo "    Data:    $data"
        [[ -z "$data" ]] || note=" (the server did not use it)"
        for dir in "${unused[@]}"; do echo "    Data:    $dir$note"; done
        [[ ! -f "$CONFIG_PATH" ]] || echo "    Config:  $CONFIG_PATH"
        echo "    User:    $SERVICE_USER, who owns them"
        echo ""
        echo "  To go on with them:   sudo ./install.sh$(install_options)"
        [[ -z "$real" ]] || echo "  To delete the data:   sudo ./install.sh --uninstall$(install_options)"
    fi
    echo ""
}

# ── Install ───────────────────────────────────────────────────────────────────

# An install goes on with the data it has: another directory is an empty one until the data is in it.
refuse_to_leave_data() {
    echo -e "${RED}  ERROR: this install has its data in $1, and --data names $2.${NC}"
    echo ""
    echo "  Nothing was changed. To go on with the data where it is, leave --data out."
    echo "  To move it, stop the server, move the directory, and run this again:"
    echo ""
    echo "    sudo systemctl stop $SERVICE_NAME"
    printf '    sudo mkdir -p %q\n' "$(dirname -- "$2")"
    printf '    sudo mv -T %q %q\n' "$1" "$2"
    echo ""
    exit 1
}

# own_files <data directory>: gives the service its files. The data and config.yml are for its user and
# group alone; what the server writes later is so by the UMask of the unit.
own_files() {
    local data config
    data="$(realpath -- "$1")"
    config="$(realpath -- "$CONFIG_PATH")"

    chown -R "$SERVICE_USER:$SERVICE_USER" "$INSTALL_DIR"
    # By name: where config.yml is a link, the line above changed the link and not the file.
    # A file that cannot be changed stays as it is: the service is stopped here, and has to start again.
    { chown ":$SERVICE_USER" "$config" && chmod g+r,o-rwx "$config"; } || warn "The rights of $config could not be set."

    if shared_directory "$data"; then
        # It is others' too: only what the service has in it.
        find "$data" -mindepth 1 -user "$SERVICE_USER" ! -type l -exec chmod o-rwx {} + || warn "Not all rights in $data could be set."
    else
        chown -R "$SERVICE_USER:$SERVICE_USER" "$data"
        chmod -R o-rwx "$data" || warn "Not all rights in $data could be set."
    fi
}

# unit_path <path>: the path as it can stand in a unit file.
unit_path() { printf '%s' "${1//%/%%}"; }

install() {
    local script_dir="" source_dir config current entry key value had_unit=0 capability="" scheme=http

    # ── Locate binary ─────────────────────────────────────────────────────────
    if [[ -f "$SCRIPT" ]]; then script_dir="$(cd "$(dirname -- "$SCRIPT")" && pwd)"; fi
    if [[ -z "$BINARY_PATH" && -n "$script_dir" ]]; then
        for entry in \
            "$script_dir/Ameto.Server" \
            "$(dirname "$script_dir")/Ameto.Server" \
            "$(dirname "$(dirname "$script_dir")")/publish/Ameto.Server"; do
            if [[ -f "$entry" ]]; then BINARY_PATH="$entry"; break; fi
        done
    fi
    [[ -n "$BINARY_PATH" && -f "$BINARY_PATH" ]] || error "Ameto.Server binary not found. Specify with --binary <path>."
    ok "Binary: $BINARY_PATH"
    source_dir="$(realpath -- "$(dirname -- "$BINARY_PATH")")"

    # ── Where the data is and which port ──────────────────────────────────────
    # Settled before anything is touched.
    if unit_exists; then had_unit=1; fi
    config="$CONFIG_PATH"
    [[ -f "$config" ]] || config="$source_dir/config.yml"
    [[ -f "$config" ]] || error "there is no config.yml beside $BINARY_PATH."

    for key in DataDirectory HttpPort; do
        if [[ $key == HttpPort ]]; then entry="$HTTP_PORT"; else entry="$DATA_DIR"; fi
        value="$(unit_value $key)"
        [[ -z "$entry" || -z "$value" || "$entry" == "$value" ]] || \
            error "Ameto__$key=$value is set for the service '$SERVICE_NAME' and wins over config.yml. Nothing was changed: change it there (systemctl cat $SERVICE_NAME), or leave the option out."
    done

    current="$(data_directory)" || error "DataDirectory in $CONFIG_PATH cannot be read, so where the data is cannot be told. Nothing was changed."
    if has_files "$current"; then
        [[ -z "$DATA_DIR" ]] || same_path "$DATA_DIR" "$current" || refuse_to_leave_data "$current" "$DATA_DIR"
        DATA_DIR="$current"
        [[ $had_unit -eq 1 ]] || ok "Found the data of an earlier install: $current"
    elif [[ -n "$DATA_DIR" ]]; then
        if has_files "$DATA_DIR"; then ok "Found files in $DATA_DIR: the server goes on with them."; fi
    elif [[ $had_unit -eq 1 ]]; then
        DATA_DIR="$current"
        warn "There is no data in $current: the server starts anew there. If you moved it, name its directory with --data."
    else
        # The relative directory of the bundle would be inside the program's own.
        DATA_DIR="$(config_value "$config" DataDirectory)" || DATA_DIR=""
        [[ "$DATA_DIR" == /* ]] || DATA_DIR="/var/lib/$SERVICE_NAME/data"
        if has_files "$DATA_DIR"; then ok "Found the data of an earlier install: $DATA_DIR"; fi
    fi

    if [[ -z "$HTTP_PORT" ]]; then
        HTTP_PORT="$(unit_value HttpPort)"
        [[ -n "$HTTP_PORT" ]] || HTTP_PORT="$(config_value "$config" HttpPort)" || error "HttpPort in $config cannot be read. Nothing was changed."
        HTTP_PORT="${HTTP_PORT:-5341}"
    fi

    # ── Create service user ───────────────────────────────────────────────────
    step "Creating system user '$SERVICE_USER' ..."
    if id "$SERVICE_USER" &>/dev/null; then
        warn "User '$SERVICE_USER' already exists — skipping."
    else
        useradd --system --no-create-home --shell /usr/sbin/nologin "$SERVICE_USER"
        ok "User '$SERVICE_USER' created."
    fi

    # ── Stop running service (upgrade-safe) ─────────────────────────────────────
    # If an existing instance is running it holds the binary open, which makes the
    # copy below fail with "Text file busy". Stop it first; it is restarted at the end.
    if systemctl is-active --quiet "$SERVICE_NAME" 2>/dev/null; then
        step "Stopping running service '$SERVICE_NAME' for upgrade ..."
        systemctl stop "$SERVICE_NAME"
        ok "Service stopped."
    fi

    # ── Install files ─────────────────────────────────────────────────────────
    step "Installing to $INSTALL_DIR ..."
    mkdir -p "$INSTALL_DIR"
    if [[ ! "$source_dir" -ef "$INSTALL_DIR" ]]; then
        for entry in "$source_dir"/* "$source_dir"/.[!.]*; do
            [[ -e "$entry" && "$entry" != "$source_dir/config.yml" ]] || continue
            # A server that was tried out from the bundle left its data there. Copied, it would overwrite
            # the data of the install.
            if [[ -e "$entry/Ameto.db" ]]; then warn "Not copied: $entry, the data of a server that ran from there."; continue; fi
            cp -R -- "$entry" "$INSTALL_DIR/"
        done
    fi
    # Older ones than this script delete the data on --uninstall: this one is at hand from now on.
    if [[ -f "$SCRIPT" && ! "$SCRIPT" -ef "$INSTALL_DIR/install.sh" ]]; then cp -- "$SCRIPT" "$INSTALL_DIR/install.sh"; fi
    chmod +x "$INSTALL_DIR/Ameto.Server"
    [[ ! -f "$INSTALL_DIR/install.sh" ]] || chmod +x "$INSTALL_DIR/install.sh"

    if [[ -f "$CONFIG_PATH" ]]; then
        warn "Kept the config.yml that was here."
    else
        cp -- "$config" "$CONFIG_PATH"
    fi

    # ── Create data directory ─────────────────────────────────────────────────
    step "Data directory: $DATA_DIR"
    mkdir -p "$DATA_DIR"

    # ── Install systemd service ───────────────────────────────────────────────
    if [[ "$HTTP_PORT" -lt 1024 ]]; then capability=$'\n# For a port below 1024\nAmbientCapabilities=CAP_NET_BIND_SERVICE\n'; fi
    step "Writing systemd unit: $UNIT_DIR/${SERVICE_NAME}.service ..."
    cat > "$UNIT_DIR/${SERVICE_NAME}.service" <<UNIT
[Unit]
Description=Ameto — high-performance structured log server
Documentation=https://github.com/AMeto-Observability/AMeto-Observability
After=network-online.target
Wants=network-online.target

[Service]
Type=exec
User=$SERVICE_USER
Group=$SERVICE_USER
WorkingDirectory=$(unit_path "$INSTALL_DIR")
ExecStart="$(unit_path "$INSTALL_DIR")/Ameto.Server"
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
UMask=0027
NoNewPrivileges=true
ProtectSystem=strict
ReadWritePaths="$(unit_path "$(realpath -- "$DATA_DIR")")" "$(unit_path "$INSTALL_DIR")"
PrivateTmp=true
$capability
[Install]
WantedBy=multi-user.target
UNIT
    systemctl daemon-reload

    # ── config.yml says what was settled above ────────────────────────────────
    # Compared as the server reads it, the new unit included: one that was edited by hand may have named
    # the directory or the port itself, and is written anew.
    same_path "$(data_directory)" "$DATA_DIR" || set_config DataDirectory "$(yaml_word "$DATA_DIR")"
    [[ "$(setting HttpPort)" == "$HTTP_PORT" ]] || set_config HttpPort "$HTTP_PORT"
    if value="$(setting SslCertPath)" && [[ -n "$value" ]]; then scheme=https; fi

    own_files "$DATA_DIR"

    systemctl enable "$SERVICE_NAME"

    # ── Start service ─────────────────────────────────────────────────────────
    step "Starting $SERVICE_NAME ..."
    STARTED_AT="$(date +%s)"
    systemctl start "$SERVICE_NAME" || true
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
    if [[ "$STARTED_LOG" == *"Listening on:"* ]] && systemctl is-active --quiet "$SERVICE_NAME"; then
        echo -e "${GREEN}═══════════════════════════════════════════${NC}"
        echo -e "${GREEN}  Installation complete!${NC}"
        echo -e "${GREEN}═══════════════════════════════════════════${NC}"
    else
        echo -e "${YELLOW}═══════════════════════════════════════════${NC}"
        echo -e "${YELLOW}  Installed, but the server has not started: journalctl -u $SERVICE_NAME -n 50${NC}"
        echo -e "${YELLOW}═══════════════════════════════════════════${NC}"
    fi
    echo ""
    echo -e "${CYAN}  UI:      $scheme://localhost:${HTTP_PORT}${NC}"
    echo -e "${YELLOW}  Login:   ${LOGIN[0]}${NC}"
    for entry in "${LOGIN[@]:1}"; do echo -e "${YELLOW}           ${entry}${NC}"; done
    echo -e "${CYAN}  Config:  ${CONFIG_PATH}${NC}"
    echo -e "${CYAN}  Data:    ${DATA_DIR}${NC}"
    echo ""
    echo "  Manage:"
    echo "    Status:    systemctl status $SERVICE_NAME"
    echo "    Logs:      journalctl -u $SERVICE_NAME -f"
    echo "    Stop:      systemctl stop $SERVICE_NAME"
    echo "    Restart:   systemctl restart $SERVICE_NAME"
    echo "    Uninstall: sudo $INSTALL_DIR/install.sh --uninstall$(install_options)"
    echo ""
}

# ── Main ──────────────────────────────────────────────────────────────────────
main() {
    local running

    while [[ $# -gt 0 ]]; do
        case "$1" in
            --binary|--install-dir|--data|--port|--service)
                [[ -n "${2-}" ]] || error "$1 needs a value."
                case "$1" in
                    --binary)      BINARY_PATH="$2"  ;;
                    --install-dir) INSTALL_DIR="$2"  ;;
                    --data)        DATA_DIR="$2"     ;;
                    --port)        HTTP_PORT="$2"    ;;
                    --service)     SERVICE_NAME="$2" ;;
                esac
                shift 2 ;;
            --uninstall) UNINSTALL=1; shift ;;
            *) error "Unknown option: $1" ;;
        esac
    done

    echo ""
    echo -e "${CYAN}═══════════════════════════════════════════${NC}"
    echo -e "${CYAN}  Ameto  ·  Linux Installer (systemd)${NC}"
    echo -e "${CYAN}═══════════════════════════════════════════${NC}"
    echo ""
    require_root

    [[ -z "$HTTP_PORT" ]] || [[ "$HTTP_PORT" =~ ^[1-9][0-9]{0,4}$ && "$HTTP_PORT" -le 65535 ]] || error "--port takes a number from 1 to 65535, not '$HTTP_PORT'."
    [[ "$INSTALL_DIR$DATA_DIR" != *[\"\\\$[:cntrl:]]* ]] || error "a directory with a quote, a backslash, a dollar sign or a line break in its name cannot be used."
    if [[ -n "$DATA_DIR" ]]; then
        DATA_DIR="$(realpath -ms -- "$DATA_DIR")"
        ! shared_directory "$DATA_DIR" || error "--data takes a directory of its own for the data, not $DATA_DIR."
    fi

    if unit_exists; then
        running="$(service_directory)" || error "the service '$SERVICE_NAME' does not run Ameto.Server. Nothing was changed: give another name with --service."
        [[ -z "$INSTALL_DIR" ]] || same_path "$INSTALL_DIR" "$running" || \
            error "the service '$SERVICE_NAME' runs from $running, not from $INSTALL_DIR. Nothing was changed: leave --install-dir out, or name another service with --service."
        INSTALL_DIR="$running"
    fi
    INSTALL_DIR="$(realpath -m -- "${INSTALL_DIR:-/opt/ameto}")"
    ! shared_directory "$INSTALL_DIR" || error "$INSTALL_DIR holds more than Ameto: give a directory of its own with --install-dir."
    CONFIG_PATH="$INSTALL_DIR/config.yml"

    if [[ $UNINSTALL -eq 1 ]]; then uninstall; else install; fi
}

# The tests read the functions and run them apart (InstallScriptTests).
if [[ "${SCRIPT:-$0}" == "$0" ]]; then main "$@"; exit 0; fi
