#!/usr/bin/env bash
# Ameto — Linux installer (systemd service)
# Usage:
#   sudo ./install.sh                            # a new install, or an upgrade of the one that is here
#   sudo ./install.sh --binary /path/to/Ameto.Server
#   sudo ./install.sh --port 5341 --data /var/lib/ameto/data
#   sudo ./install.sh --uninstall                # asks before it deletes the data
#   sudo ./install.sh --service NAME --install-dir DIR    # one more install, in a directory of its own
#
# An upgrade keeps config.yml and goes on with the data where it is. --port changes the port of an
# install that is here; --data is refused while that install has its data in another directory.
# The unit file is written anew, with the lines in it that are yours (README.md says which).
set -euo pipefail

# ── Defaults ──────────────────────────────────────────────────────────────────
BINARY_PATH=""
INSTALL_DIR=""            # --install-dir; else where the service runs from, else /opt/ameto
DATA_DIR=""               # --data; else what the install has, else /var/lib/<service>/data
HTTP_PORT=""              # --port; else what config.yml has
SERVICE_NAME="ameto"
SERVICE_USER="ameto"      # made by this script, for an install that has no user yet
UNINSTALL=0
UNIT_DIR="/etc/systemd/system"
SCRIPT="${BASH_SOURCE[0]-}"
GIVEN_DIR=""              # --install-dir as it was given
OTHERS=""                 # the other Ameto services of this machine: other_services
WORK=""                   # a directory of this run in the program's own; finish takes it away
TOUCHED=0                 # from the stop of a service that is here to its start
WAS_RUNNING=0

# What a release puts into the program directory, and an uninstall takes from it. All else there is the owner's.
PROGRAM=(Ameto.Server Ameto.Server.staticwebassets.endpoints.json libe_sqlite3.so wwwroot)
# And what an update out of Settings → Updates may leave there when it is cut off.
LEFTOVERS=(.update Ameto.Server.new)

# ── Color helpers ─────────────────────────────────────────────────────────────
CYAN='\033[0;36m'; GREEN='\033[0;32m'; YELLOW='\033[1;33m'; RED='\033[0;31m'; NC='\033[0m'
step()  { echo -e "${CYAN}  >> $*${NC}"; }
ok()    { echo -e "${GREEN}     $*${NC}"; }
warn()  { echo -e "${YELLOW}     $*${NC}"; }
error() { echo -e "${RED}  ERROR: $*${NC}"; exit 1; }

require_root() { [[ $EUID -eq 0 ]] || error "This script must be run as root (sudo)."; }
has_terminal() { [[ -t 0 ]]; }

# ── What the server reads ─────────────────────────────────────────────────────
# config.yml, over it the environment of the service (Ameto__<key>), and over both its arguments
# (--Ameto:<key>=), as in Program.cs.

# unread_config <file>: names the first line of it that this script does not read, and prints nothing where
# it reads them all. `Ameto:` has to stand once, on a line of its own, with its keys indented under it: in
# another form its keys would be passed over, and the server would go on with an empty directory.
unread_config() {
    [[ -r "$1" ]] || { echo "line 1 (the file may not be read)"; return 0; }
    [[ "$(tr -d '\0' < "$1" | wc -c)" -eq "$(wc -c < "$1")" ]] || { echo "line 1 (the file is not in UTF-8)"; return 0; }
    LC_ALL=C awk '
        function unread() { print "line " NR; exit }
        { if (NR == 1) sub(/^\357\273\277/, ""); sub(/\r$/, "") }
        /^[ \t]*(#|$)/ || /^%/ { next }
        /^(---|\.\.\.)/ { if (seen || $0 !~ /^(---|\.\.\.)[ \t]*(#.*)?$/) unread(); next }
        /^[^ ]/ {
            if ($0 ~ /^[\t{[&*!?]/) unread()
            name = tolower($0); gsub(/["\047 \t]/, "", name); colon = index($0, ":")
            seen = 1; inside = (name ~ /^ameto:/); level = 0
            if (inside && (found++ || substr($0, colon + 1) !~ /^[ \t]*(#.*)?$/)) unread()
            next
        }
        !seen { unread() }
        inside {
            match($0, /^ */)
            if (!level) { level = RLENGTH; if (substr($0, level + 1) ~ /^[\t{[&*!|>-]/) unread() }
            if (RLENGTH == level && substr($0, level + 1) ~ /^(<<|\?)/) unread()
        }
    ' "$1"
}

# edit_config <file> <key>: prints what stands after the key directly under `Ameto:`, its colon
# included. With a third argument: prints the whole file, with that as the value of the key.
edit_config() {
    KEY="$2" VALUE="${3-}" LC_ALL=C awk -v set="$(( $# > 2 ))" '
        function spaces(n,   s) { s = ""; while (n-- > 0) s = s " "; return s }
        function write_key(n) { print spaces(n) ENVIRON["KEY"] ": " ENVIRON["VALUE"] cr; done = 1 }
        # The mark of UTF-8 that an editor puts at the start stays, and is no part of the first name.
        NR == 1 && sub(/^\357\273\277/, "") && set { printf "\357\273\277" }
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
    [[ -z "$(unread_config "$1")" ]] || return 1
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
# Fails where it cannot be written, and the file is then as it was.
set_config() {
    local file new
    file="$(realpath -- "$CONFIG_PATH")" && new="$(mktemp "$file.XXXXXX")" || return 1
    if cp -p -- "$file" "$new" && edit_config "$file" "$1" "$2" > "$new" && mv -f -- "$new" "$file"; then return 0; fi
    rm -f -- "$new"
    return 1
}

# yaml_word <path>: the path as it can stand in config.yml.
yaml_word() {
    if [[ "$1" =~ ^[A-Za-z0-9/._-]+$ ]]; then printf '%s\n' "$1"; else printf "'%s'\n" "${1//\'/\'\'}"; fi
}

unit_show()   { systemctl show "$SERVICE_NAME" -p "$1" --value 2>/dev/null || true; }
unit_exists() { [[ -n "$(unit_show FragmentPath)" ]]; }

# drop_ins <name>: what the drop-ins of the service give it. An uninstall leaves them, and systemctl shows
# nothing of them while there is no unit; the next install gets them all the same.
drop_ins() { cat -- "$UNIT_DIR/$SERVICE_NAME.service.d/"*.conf 2>/dev/null | sed -nE "s/\r$//; s/^[ \t]*$1[ \t]*=[ \t]*//p" || true; }

# words: a line for each word of what it reads, in the quotes and backslashes of systemd.
words() {
    LC_ALL=C awk '{
        word = ""; some = 0; open = ""
        for (i = 1; i <= length($0); i++) {
            c = substr($0, i, 1)
            if (c == "\\") { word = word substr($0, ++i, 1); some = 1 }
            else if (open != "" && c == open) open = ""
            else if (open == "" && (c == "\"" || c == "\047")) { open = c; some = 1 }
            else if (open == "" && (c == " " || c == "\t")) { if (some) print word; word = ""; some = 0 }
            else { word = word c; some = 1 }
        }
        if (some) print word
    }'
}

# environment_file <file>: its NAME=value lines as systemd reads them, with blanks and quotes around the value
# taken off. A quote counts at the start of the value only.
environment_file() {
    LC_ALL=C awk '
        function value(s,   out, c, i, open, plain, end) {
            out = ""; open = ""; plain = 0; end = 0
            for (i = 1; i <= length(s); i++) {
                c = substr(s, i, 1)
                if (c == "\\" && open != "\047") { c = substr(s, ++i, 1); if (open == "") plain = 1 }
                else if (open != "") { if (c == open) { open = ""; continue } }
                else if (c == " " || c == "\t") { if (plain) out = out c; continue }
                else if (!plain && (c == "\"" || c == "\047")) { open = c; continue }
                else plain = 1
                out = out c; end = length(out)
            }
            return substr(out, 1, end)
        }
        {
            sub(/\r$/, ""); line = line $0
            if (line !~ /^[ \t]*[#;]/ && match(line, /\\+$/) && RLENGTH % 2) { line = substr(line, 1, length(line) - 1); next }
            text = line; line = ""; sub(/^[ \t]+/, "", text); at = index(text, "=")
            if (text ~ /^[#;]/ || !at) next
            name = substr(text, 1, at - 1); sub(/[ \t]+$/, "", name)
            print name "=" value(substr(text, at + 1))
        }
    ' "$1" 2>/dev/null || true
}

# environment_value <key>: Ameto__<key> in the environment of the service, its drop-ins and files included.
environment_value() {
    local file
    {
        if unit_exists; then unit_show Environment; else drop_ins Environment; fi | words
        if unit_exists; then unit_show EnvironmentFiles | sed -n 's/ (ignore_errors=.*)$//p'; else drop_ins EnvironmentFile | sed 's/^-//'; fi |
            while IFS= read -r file; do compgen -G "$file" || true; done |
            while IFS= read -r file; do environment_file "$file"; done
    } | sed -nE "s/^Ameto__$1=//Ip" | tail -n 1
}

# argument_value <key>: --Ameto:<key>= in the arguments of the service. systemctl shows them without their
# quotes, so one with a blank or a variable in it cannot be told, and fails.
argument_value() {
    local value
    value="$(unit_show ExecStart | sed -nE 's/^\{ path=(.*) ; argv\[\]=(.*) ; ignore_errors=.*/\2/p' | head -n 1 |
             sed -nE "s/.* (--|\/)?Ameto:$1[= ](.*)/\2/Ip")"
    value="${value%% --*}"
    value="${value%"${value##*[![:space:]]}"}"
    [[ "$value" != *[[:space:]\$]* ]] || return 1
    [[ -z "$value" ]] || printf '%s\n' "$value"
}

# service_value <key>: what the service gives the server over config.yml, and nothing where it does not.
service_value() {
    local value
    value="$(argument_value "$1")" || return 1
    [[ -n "$value" ]] || value="$(environment_value "$1")"
    [[ -z "$value" ]] || printf '%s\n' "$value"
}

# setting <key>: what the server has for it, and nothing where nobody names it.
setting() {
    local value
    value="$(service_value "$1")" || return 1
    if [[ -n "$value" ]]; then printf '%s\n' "$value"; else config_value "$CONFIG_PATH" "$1"; fi
}

# resolved <directory> <base>: as the server finds it. Its own name stays as it is where it is a link: what is
# removed around it must not take the link.
resolved() {
    local dir="$1" base
    [[ "$dir" == /* ]] || dir="$2/$dir"
    dir="$(realpath -ms -- "$dir")"
    if [[ "$dir" != / ]]; then base="$(realpath -m -- "$(dirname -- "$dir")")"; dir="${base%/}/$(basename -- "$dir")"; fi
    printf '%s\n' "$dir"
}

# The data directory of the server. A relative one counts from its working directory.
data_directory() {
    local dir base="$INSTALL_DIR"
    dir="$(setting DataDirectory)" || return 1
    if unit_exists; then base="$(unit_show WorkingDirectory)"; base="${base#[-!]}"; fi
    resolved "${dir:-data}" "${base:-/}"
}

# Where the service runs from. An install in a directory of its own is found without --install-dir.
service_directory() {
    local exe
    exe="$(unit_show ExecStart | sed -nE 's/^\{ path=(.*) ; argv\[\]=.*/\1/p' | head -n 1)"
    [[ "$(basename -- "$exe")" == Ameto.Server ]] || return 1
    realpath -m -- "$(dirname -- "$exe")"
}

# Who the service runs as, its drop-ins included: the files are given to that user and group.
service_account() {
    RUN_USER="$SERVICE_USER"; RUN_GROUP="$SERVICE_USER"
    unit_exists || return 0
    RUN_USER="$(unit_show User)";   RUN_USER="${RUN_USER:-root}"
    RUN_GROUP="$(unit_show Group)"; RUN_GROUP="${RUN_GROUP:-$(id -gn "$RUN_USER" 2>/dev/null || true)}"; RUN_GROUP="${RUN_GROUP:-$RUN_USER}"
}

# has_files <directory>: true too where root may not look into it, as on a share that takes root for a
# stranger. Nobody is told then that there is no data.
has_files() {
    local at="$1" first
    [[ -n "$at" ]] || return 1
    while [[ ! -e "$at" && "$at" == /*/* ]]; do at="${at%/*}"; done
    if [[ "$at" != "$1" ]]; then [[ -d "$at" && ! -x "$at" ]]; return; fi
    [[ -d "$at" ]] || return 1
    first="$(find -L "$at" -mindepth 1 -maxdepth 1 ! -name lost+found -print -quit 2>/dev/null)" || return 0
    [[ -n "$first" ]]
}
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

# ── Other installs ────────────────────────────────────────────────────────────

# other_services: a line for each other service that runs Ameto.Server: its name, where it runs from, and where
# its data is, or a question mark where that cannot be read.
other_services() {
    local own name
    own="$(unit_show Id)"
    { grep -lsF Ameto.Server "$UNIT_DIR"/*.service "$UNIT_DIR"/*.wants/*.service "$UNIT_DIR"/*.service.d/*.conf \
        {/run,/usr/local/lib,/usr/lib}/systemd/system/*.service || true; } |
        sed -E 's#\.service\.d/[^/]*$##; s#.*/##; s#\.service$##; s#@$#@any#' | sort -u |
        while IFS= read -r name; do
            (
                SERVICE_NAME="$name"
                unit_exists && [[ "$(unit_show Id)" != "$own" ]] || exit 0
                INSTALL_DIR="$(service_directory)" || exit 0
                CONFIG_PATH="$INSTALL_DIR/config.yml"
                printf '%s\t%s\t%s\n' "$name" "$INSTALL_DIR" "$(data_directory || echo '?')"
            )
        done
}

# used_by <directory>: names another service that runs from it or has its data there, or below it.
used_by() {
    local name program data dir
    dir="$(realpath -m -- "$1")"
    while IFS=$'\t' read -r name program data; do
        [[ -n "$name" ]] || continue
        if [[ "$program/" == "$dir"/* || "$(realpath -m -- "$data")/" == "$dir"/* ]]; then
            printf '%s\n' "$name"
            return 0
        fi
    done <<< "$OTHERS"
    return 1
}

# The options that name this install where it is not the usual one.
install_options() {
    [[ "$SERVICE_NAME" == ameto ]] || printf ' --service %q' "$SERVICE_NAME"
    [[ "$SERVICE_NAME" == ameto && "$INSTALL_DIR" == /opt/ameto ]] || printf ' --install-dir %q' "$INSTALL_DIR"
}

# ── Uninstall ─────────────────────────────────────────────────────────────────

# says_directory <data directory>: whether config.yml by itself leads to it.
says_directory() {
    local value
    [[ -f "$CONFIG_PATH" ]] && value="$(config_value "$CONFIG_PATH" DataDirectory)" || return 1
    [[ "$(resolved "${value:-data}" "$INSTALL_DIR")" == "$1" ]]
}

uninstall() {
    local data="" real="" answer="" unread=0 named="" other="" entry dir kept note="" runs_here="" unused=() rest=() again

    if ! unit_exists; then
        # Only the usual install may be taken apart without its service, and no install that another service runs.
        other="$(cut -f1 <<< "$OTHERS" | paste -sd, - | sed 's/,/, /g')"
        [[ "$SERVICE_NAME" == ameto || -n "$GIVEN_DIR" ]] || \
            error "there is no service '$SERVICE_NAME'${other:+ (Ameto runs here as: $other)}. Nothing was changed: for an install whose service is gone, name its directory with --install-dir."
        ! other="$(used_by "$INSTALL_DIR")" || \
            error "there is no service '$SERVICE_NAME', and $INSTALL_DIR belongs to the service '$other'. Nothing was changed: to remove that one, add --service $other."
    fi

    # The directory the server uses. --data is for an install that no longer names it.
    if unit_exists || [[ -f "$CONFIG_PATH" || -n "$(environment_value DataDirectory)" ]]; then
        data="$(data_directory)" || { unread=1; warn "DataDirectory of this server cannot be read: no data is deleted."; }
    fi
    if [[ -n "$data" && -n "$DATA_DIR" ]] && ! same_path "$DATA_DIR" "$data"; then
        ! has_files "$data" || error "the data of this server is in $data, not in $DATA_DIR. Nothing was changed: leave --data out."
        data=""
    fi
    if [[ -z "$data" && $unread -eq 0 ]]; then
        for dir in "$DATA_DIR" "$INSTALL_DIR/data" "/var/lib/$SERVICE_NAME/data"; do
            if [[ -z "$data" && -n "$dir" && -e "$dir/Ameto.db" ]] && ! used_by "$dir" > /dev/null; then data="$(realpath -ms -- "$dir")"; fi
        done
    fi
    if [[ -n "$data" ]] && has_files "$data"; then real="$(realpath -m -- "$data")"; fi

    # Asked before anything is touched. Without a yes the data stays.
    if [[ -n "$real" ]]; then
        echo "  The data of this server is in $data ($(du -sh -- "$real" 2>/dev/null | cut -f1)):"
        echo "  logs, traces, metrics, accounts, API keys, alert rules."
        [[ "$real" == "$data" ]] || echo "  That is a link to $real."
        echo ""
        if shared_directory "$real" || [[ "$INSTALL_DIR/" == "$real"/* ]]; then
            warn "The directory holds more than that, and this script does not delete it."
        elif other="$(used_by "$real")"; then
            warn "The service '$other' has its data there too: this script does not delete it."
        elif [[ "$OTHERS" == *$'\t?'* ]]; then
            warn "Where another Ameto service has its data cannot be read, and it may be there: this script does not delete it."
        elif ! has_terminal; then
            warn "No terminal to answer in: the data stays."
        else
            read -rp "  Delete $data and everything in it, for good? Type yes to delete, Enter to keep it: " answer || true
        fi
        echo ""
    fi
    if other="$(cut -f1,2 <<< "$OTHERS" | awk -F '\t' -v dir="$INSTALL_DIR" '$2 == dir { print $1; exit }')" && [[ -n "$other" ]]; then runs_here="$other"; fi

    step "Stopping and disabling service '$SERVICE_NAME' ..."
    systemctl stop    "$SERVICE_NAME" 2>/dev/null || true
    systemctl disable "$SERVICE_NAME" 2>/dev/null || true

    step "Removing service unit file ..."
    entry="${UNIT_DIR:?}/${SERVICE_NAME:?}.service"
    if [[ $unread -eq 1 && -f "$entry" ]]; then
        mv -- "$entry" "$entry.old"
        warn "It stays as $entry.old: it may name the directory of the data."
    fi
    rm -f -- "$entry"
    systemctl daemon-reload

    if [[ "${answer,,}" == yes ]]; then
        step "Deleting $data ..."
        rm -rf -- "${real:?}" 2>/dev/null || true
        if has_files "$real"; then
            warn "Not all of it could be deleted."
        else
            if [[ -L "$data" ]]; then rm -f -- "${data:?}"; fi
            real=""
            ok "Data directory removed."
        fi
    fi

    if [[ -n "$runs_here" ]]; then
        ok "The program in $INSTALL_DIR stays: the service '$runs_here' runs from there."
    else
        # Nobody was asked about data that no setting names, as of a server that was pointed elsewhere since.
        while IFS= read -r dir; do
            if [[ -z "$real" ]] || ! same_path "$dir" "$real"; then unused+=("$dir"); fi
        done < <(find "$INSTALL_DIR" -name Ameto.db -exec dirname {} \; 2>/dev/null)

        # By name: what else is there is not of the release. A link to the data, or on the way to it, is not either.
        step "Removing the program from $INSTALL_DIR ..."
        for entry in "${PROGRAM[@]}" "${LEFTOVERS[@]}"; do
            dir="$INSTALL_DIR/$entry"
            for kept in "$data" "$real" "${unused[@]}"; do [[ "$kept/" != "$dir"/* ]] || continue 2; done
            rm -rf -- "${dir:?}" || warn "$dir could not be removed."
        done
        rm -rf -- "${INSTALL_DIR:?}"/.install.??????
    fi

    if [[ -z "$real$runs_here" && $unread -eq 0 && ${#unused[@]} -eq 0 ]]; then
        rm -f -- "$CONFIG_PATH" "$INSTALL_DIR/install.sh"
        rm -rf -- "${INSTALL_DIR:?}/.aspnet"      # keys that the server made for itself
    elif [[ -z "$runs_here" ]]; then
        # What named the directory may have gone with the unit: config.yml says it from now on, for the next install.
        if [[ -n "$real" ]] && ! says_directory "$data"; then
            if [[ -f "$CONFIG_PATH" && -z "$(unread_config "$CONFIG_PATH")" ]] && set_config DataDirectory "$(yaml_word "$data")"; then
                ok "config.yml names the directory of the data from now on."
            elif [[ -f "$CONFIG_PATH" && -n "$(unread_config "$CONFIG_PATH")" ]]; then
                warn "$CONFIG_PATH cannot be read at $(unread_config "$CONFIG_PATH"), and nothing else names the data:"
                warn "before the next install write it anew, with 'DataDirectory: $(yaml_word "$data")' under 'Ameto:'."
            else
                named="$(printf ' --data %q' "$data")"
            fi
        fi
        # For the day the data is to go too. An older one than this would delete it unasked.
        if [[ -d "$INSTALL_DIR" && -f "$SCRIPT" && ! "$SCRIPT" -ef "$INSTALL_DIR/install.sh" ]]; then
            cp -- "$SCRIPT" "$INSTALL_DIR/install.sh" && chmod +x "$INSTALL_DIR/install.sh" || warn "install.sh could not be left in $INSTALL_DIR."
        fi
    fi
    rmdir -- "$INSTALL_DIR" 2>/dev/null || true

    for entry in "$INSTALL_DIR"/* "$INSTALL_DIR"/.[!.]* "$INSTALL_DIR"/..?*; do
        [[ ( -e "$entry" || -L "$entry" ) && "$data" != "$INSTALL_DIR" ]] || continue
        for dir in "$CONFIG_PATH" "$INSTALL_DIR"/{install.sh,.aspnet} "$data" "${unused[@]}"; do [[ "$entry" != "$dir" ]] || continue 2; done
        rest+=("$(basename -- "$entry")")
    done

    echo ""
    if [[ -n "$runs_here" ]]; then
        ok "Uninstall complete: the service '$SERVICE_NAME' is gone."
        [[ -z "$real" ]] || echo "    Its data stays in $data."
        echo ""
        return
    fi
    if [[ -z "$real" && $unread -eq 0 && ${#unused[@]} -eq 0 && ${#rest[@]} -eq 0 ]]; then
        if grep -qsx "User=$SERVICE_USER" "$UNIT_DIR"/*.service "$UNIT_DIR"/*.service.d/*.conf; then
            ok "The user '$SERVICE_USER' stays: another service runs as it."
        else
            step "Removing service user '$SERVICE_USER' ..."
            userdel "$SERVICE_USER" 2>/dev/null || warn "User '$SERVICE_USER' not found."
        fi
        echo ""
        ok "Uninstall complete."
        echo ""
        return
    fi

    ok "Uninstall complete. Kept:"
    [[ -z "$real" ]] || echo "    Data:    $data"
    note=""; [[ -z "$data" ]] || note=" (the server did not use it)"
    for dir in "${unused[@]}"; do echo "    Data:    $dir$note"; done
    [[ $unread -eq 0 ]] || echo "    Data:    not touched, in the directory that could not be read"
    [[ ! -f "$CONFIG_PATH" ]] || echo "    Config:  $CONFIG_PATH"
    [[ ${#rest[@]} -eq 0 ]] || echo "    Yours:   $(printf '%s, ' "${rest[@]}" | sed 's/, $//') in $INSTALL_DIR"
    echo "    User:    $RUN_USER, who owns them"
    echo ""
    if [[ -n "$real" || ${#unused[@]} -gt 0 || $unread -eq 1 ]]; then
        again="$INSTALL_DIR/install.sh"; [[ -f "$again" ]] || again="./install.sh"
        echo "  To go on with them, from the directory of a release:   sudo ./install.sh$(install_options)$named"
        [[ -z "$real" ]] || echo "  To delete the data:   sudo $(printf %q "$again") --uninstall$(install_options)$named"
        echo ""
    fi
}

# ── Install ───────────────────────────────────────────────────────────────────

# An install goes on with the data it has: another directory is an empty one until the data is in it.
refuse_to_leave_data() {
    echo -e "${RED}  ERROR: this install has its data in $1, and --data names $2.${NC}"
    echo ""
    echo "  Nothing was changed. To go on with the data where it is, leave --data out."
    if has_files "$2"; then
        echo "  To move it, name a directory that is empty: there are files in $2 already."
    else
        echo "  To move it, stop the server, move the directory, and run this again:"
        echo ""
        echo "    sudo systemctl stop $SERVICE_NAME"
        printf '    sudo mkdir -p %q\n' "$(dirname -- "$2")"
        printf '    sudo mv -T %q %q\n' "$1" "$2"
    fi
    echo ""
    exit 1
}

# own <directory>: gives it to the user of the service, with what is in it. Only what is another's is touched,
# and a refusal, as of a share that changes no owner, is a warning: the server could read it before.
own() {
    find "$1" \( ! -user "$RUN_USER" -o ! -group "$RUN_GROUP" \) -exec chown -h "$RUN_USER:$RUN_GROUP" {} + 2>/dev/null || \
        warn "Not all of $1 could be given to $RUN_USER:$RUN_GROUP."
}

# own_files <data directory>: gives the service its files. The data and config.yml are for its user and
# group alone; what the server writes later is so by the UMask of the unit. The service is stopped here, and
# has to start again: nothing in it may end the script.
own_files() {
    local data config
    data="$(realpath -m -- "$1")"
    config="$(realpath -m -- "$CONFIG_PATH")"

    own "$INSTALL_DIR"
    # By name: where config.yml is a link, the line above changed the link and not the file.
    { chown ":$RUN_GROUP" "$config" && chmod g+r,o-rwx "$config"; } 2>/dev/null || warn "The rights of $config could not be set."

    if ! shared_directory "$data"; then
        own "$data"
        find "$data" ! -type l -perm /007 -exec chmod o-rwx {} + 2>/dev/null || warn "Not all rights in $data could be set."
    elif [[ "$RUN_USER" == "$SERVICE_USER" ]]; then
        # It is others' too: only what the service has in it.
        find "$data" -mindepth 1 -user "$SERVICE_USER" ! -type l -perm /007 -exec chmod o-rwx {} + 2>/dev/null || warn "Not all rights in $data could be set."
    fi
}

# unit_path <path>: the path as it can stand in a unit file.
unit_path() { printf '%s' "${1//%/%%}"; }

unit_text() {
    local capability=""
    if [[ "$HTTP_PORT" -lt 1024 ]]; then capability=$'\n# For a port below 1024\nAmbientCapabilities=CAP_NET_BIND_SERVICE\n'; fi
    cat <<UNIT
[Unit]
Description=Ameto — high-performance structured log server
Documentation=https://github.com/AMeto-Observability/AMeto-Observability
After=network-online.target
Wants=network-online.target

[Service]
Type=exec
User=$RUN_USER
Group=$RUN_GROUP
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
ReadWritePaths="$(unit_path "$(realpath -m -- "$DATA_DIR")")" "$(unit_path "$INSTALL_DIR")"
PrivateTmp=true
$capability
[Install]
WantedBy=multi-user.target
UNIT
}

# merge_unit <new> <old> <lost>: prints the new unit with the owner's lines of the old one: every setting that
# the new one does not name, each Environment=, and what stands after the program in ExecStart. A setting
# that both name is the new one's, and the old line goes to the file <lost>.
merge_unit() {
    LC_ALL=C awk -v lost="$3" '
        function key(s)   { sub(/=.*/, "", s); gsub(/[ \t]/, "", s); return s }
        function plain(s) { gsub(/"/, "", s); gsub(/[ \t\n\\]+/, " ", s); sub(/ $/, "", s); return s }
        # What stands after the program, in its quotes or up to the first blank.
        function after(s) {
            sub(/^[^=]*=[ \t]*/, "", s)
            if (s ~ /^"/) { s = substr(s, 2); return substr(s, index(s, "\"") + 1) }
            return match(s, /[ \t]/) ? substr(s, RSTART) : ""
        }
        function put_kept(s) { if (kept[s] != "") printf "# From the unit file that was here before\n%s\n", kept[s]; kept[s] = "" }

        FNR == NR {
            if ($0 ~ /^\[/) { section = $0; known[section] = 1 }
            else if ($0 !~ /^[ \t]*([#;]|$)/) { named[section, key($0)] = 1; same[section, plain($0)] = 1 }
            text[++n] = $0
            next
        }
        {
            sub(/\r$/, "")
            if ($0 ~ /^[ \t]*([#;]|$)/) next
            whole = (whole == "") ? $0 : whole "\n" $0
            if (match($0, /\\+$/) && RLENGTH % 2) next
            line = whole; whole = ""
            if (line ~ /^[ \t]*\[/) { section = line; gsub(/[ \t]/, "", section); if (!(section in known)) { known[section] = 1; more[++extra] = section }; next }
            name = key(line)
            if (section == "[Service]" && name == "ExecStart") {
                rest = after(line)
                if (plain(substr(line, 1, length(line) - length(rest))) ~ /\/Ameto\.Server$/) {
                    arguments = rest
                    line = substr(line, 1, length(line) - length(rest))
                }
            }
            if ((section, plain(line)) in same || line == "AmbientCapabilities=CAP_NET_BIND_SERVICE") next
            if (!((section, name) in named) || name ~ /^(Environment|After|Before|Wants|Requires|WantedBy)$/) kept[section] = kept[section] line "\n"
            else print line > lost
        }
        END {
            section = ""
            for (i = 1; i <= n; i++) {
                if (text[i] ~ /^\[/) { put_kept(section); section = text[i] }
                print text[i] (text[i] ~ /^ExecStart=/ ? arguments : "")
            }
            if (kept[section] != "") print ""
            put_kept(section)
            for (i = 1; i <= extra; i++) { print "\n" more[i]; put_kept(more[i]) }
        }
    ' "$1" "$2"
}

# write_unit: puts the unit of this install in place, and says what of the old one is not in it.
write_unit() {
    local unit="$UNIT_DIR/$SERVICE_NAME.service" old=/dev/null line
    [[ ! -f "$WORK/unit.old" ]] || old="$WORK/unit.old"
    : > "$WORK/lost"
    unit_text > "$WORK/unit.release"
    merge_unit "$WORK/unit.release" "$old" "$WORK/lost" > "$WORK/unit"
    [[ -s "$WORK/unit" ]] || error "the unit file could not be written."
    if [[ -s "$WORK/lost" && ! -e "$WORK/told" ]]; then
        : > "$WORK/told"
        cp -p --backup=numbered -- "$WORK/unit.old" "$unit.old"
        warn "Not taken over from the unit file that was here (it is kept as $unit.old):"
        while IFS= read -r line; do warn "  $line"; done < "$WORK/lost"
        warn "To have them again, put them into a drop-in: systemctl edit $SERVICE_NAME"
    fi
    cat -- "$WORK/unit" > "$unit"
    systemctl daemon-reload
}

# Whatever ends an upgrade half way, the server that ran before runs again, by the unit it had.
finish() {
    local code=$?
    if [[ $code -ne 0 && $TOUCHED -eq 1 ]]; then
        echo ""
        warn "The upgrade did not come to its end: the unit file is put back as it was."
        cat -- "$WORK/unit.old" > "$UNIT_DIR/$SERVICE_NAME.service" || true
        systemctl daemon-reload || true
        if [[ $WAS_RUNNING -eq 1 ]]; then
            warn "The service '$SERVICE_NAME' is started again."
            systemctl start "$SERVICE_NAME" || true
        fi
    elif [[ $code -ne 0 ]] && unit_exists; then
        warn "The server was not stopped, and its files are as they were."
    fi
    [[ -z "$WORK" ]] || rm -rf -- "${WORK:?}"
}

install() {
    local script_dir="" source_dir config current entry key value had_unit=0 other scheme=http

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
    if [[ $had_unit -eq 0 ]] && other="$(used_by "$INSTALL_DIR")"; then
        error "$INSTALL_DIR belongs to the service '$other'. Nothing was changed: to upgrade that one, add --service $other; for one more install, give a directory of its own with --install-dir."
    fi

    config="$CONFIG_PATH"
    [[ -f "$config" ]] || config="$source_dir/config.yml"
    [[ -f "$config" ]] || error "there is no config.yml beside $BINARY_PATH."
    value="$(unread_config "$config")"
    [[ -z "$value" ]] || error "$config cannot be read at $value. Nothing was changed: 'Ameto:' has to stand there once, on a line of its own, with its keys indented under it."

    for key in DataDirectory HttpPort; do
        if [[ $key == HttpPort ]]; then entry="$HTTP_PORT"; else entry="$DATA_DIR"; fi
        value="$(service_value $key)" || error "$key in the arguments of the service '$SERVICE_NAME' cannot be read. Nothing was changed: set it in $CONFIG_PATH instead (systemctl cat $SERVICE_NAME)."
        [[ -z "$entry" || -z "$value" || "$entry" == "$value" ]] || \
            error "$key is set to $value for the service '$SERVICE_NAME' itself, over config.yml. Nothing was changed: change it there (systemctl cat $SERVICE_NAME), or leave the option out."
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
    elif [[ -n "$(service_value DataDirectory)" ]]; then
        DATA_DIR="$current"
    else
        # The relative directory of the bundle would be inside the program's own.
        DATA_DIR="$(config_value "$config" DataDirectory)" || DATA_DIR=""
        [[ "$DATA_DIR" == /* ]] || DATA_DIR="/var/lib/$SERVICE_NAME/data"
        if has_files "$DATA_DIR"; then ok "Found the data of an earlier install: $DATA_DIR"; fi
    fi
    if [[ $had_unit -eq 0 ]] && other="$(used_by "$DATA_DIR")"; then
        error "$DATA_DIR has the data of the service '$other', and two servers cannot share it. Nothing was changed: give another directory with --data."
    fi

    if [[ -z "$HTTP_PORT" ]]; then
        HTTP_PORT="$(service_value HttpPort)"
        [[ -n "$HTTP_PORT" ]] || HTTP_PORT="$(config_value "$config" HttpPort)" || error "HttpPort in $config cannot be read. Nothing was changed."
        HTTP_PORT="${HTTP_PORT:-5341}"
    fi

    # ── The user of the service ───────────────────────────────────────────────
    if id "$RUN_USER" &>/dev/null; then
        ok "The service runs as the user '$RUN_USER', who is here."
    elif [[ "$RUN_USER" == "$SERVICE_USER" ]]; then
        step "Creating system user '$SERVICE_USER' ..."
        useradd --system --no-create-home --shell /usr/sbin/nologin "$SERVICE_USER"
        ok "User '$SERVICE_USER' created."
    else
        warn "The service is set to run as '$RUN_USER', and there is no such user."
    fi

    # ── Copy the files beside the ones in use ─────────────────────────────────
    # The server runs until they are all here: on a full disk it goes on as it was. Then they take the place of
    # the old ones by their names, which a file in use allows.
    step "Copying the program to $INSTALL_DIR ..."
    mkdir -p "$INSTALL_DIR"
    trap finish EXIT
    rm -rf -- "${INSTALL_DIR:?}"/.install.??????      # of a run that was killed
    WORK="$(mktemp -d "$INSTALL_DIR/.install.XXXXXX")"
    mkdir "$WORK/program"
    if [[ ! "$source_dir" -ef "$INSTALL_DIR" ]]; then
        for entry in "$source_dir"/* "$source_dir"/.[!.]*; do
            [[ -e "$entry" && "$entry" != "$source_dir/config.yml" ]] || continue
            # A server that was tried out from the bundle left its data there. Copied, it would overwrite
            # the data of the install.
            if [[ -e "$entry/Ameto.db" ]]; then warn "Not copied: $entry, the data of a server that ran from there."; continue; fi
            cp -R -- "$entry" "$WORK/program/"
        done
    fi
    # Older ones than this script delete the data on --uninstall: this one is at hand from now on.
    if [[ -f "$SCRIPT" && ! "$SCRIPT" -ef "$INSTALL_DIR/install.sh" ]]; then cp -- "$SCRIPT" "$WORK/program/install.sh"; fi
    if [[ $had_unit -eq 1 ]]; then cat -- "$(unit_show FragmentPath)" > "$WORK/unit.old"; fi

    # ── Stop the running service ──────────────────────────────────────────────
    if [[ $had_unit -eq 1 ]]; then
        if [[ "$(unit_show ActiveState)" == @(active|activating|reloading) ]]; then
            step "Stopping running service '$SERVICE_NAME' for upgrade ..."
            WAS_RUNNING=1
        fi
        TOUCHED=1
        systemctl stop "$SERVICE_NAME"
    fi

    # ── Install files ─────────────────────────────────────────────────────────
    while IFS= read -r -d '' entry; do
        if [[ -d "$WORK/program/$entry" && ! -L "$WORK/program/$entry" ]]; then
            mkdir -p -- "$INSTALL_DIR/$entry"
        else
            mv -fT -- "$WORK/program/$entry" "$INSTALL_DIR/$entry"
        fi
    done < <(cd "$WORK/program" && find . -mindepth 1 -print0)
    rm -rf -- "${LEFTOVERS[@]/#/"${INSTALL_DIR:?}/"}"
    chmod +x "$INSTALL_DIR/Ameto.Server"
    [[ ! -f "$INSTALL_DIR/install.sh" ]] || chmod +x "$INSTALL_DIR/install.sh"

    if [[ -f "$CONFIG_PATH" ]]; then
        warn "Kept the config.yml that was here."
    else
        cp -- "$config" "$CONFIG_PATH"
    fi

    # ── Create data directory ─────────────────────────────────────────────────
    step "Data directory: $DATA_DIR"
    mkdir -p "$DATA_DIR" || [[ $had_unit -eq 1 ]]

    # ── Install systemd service ───────────────────────────────────────────────
    step "Writing systemd unit: $UNIT_DIR/${SERVICE_NAME}.service ..."
    write_unit

    # ── config.yml says what was settled above ────────────────────────────────
    # Compared as the server reads it, the new unit included: a relative directory counted from the working
    # directory of the old one.
    if ! same_path "$(data_directory)" "$DATA_DIR"; then
        set_config DataDirectory "$(yaml_word "$DATA_DIR")" || error "$CONFIG_PATH could not be written."
        current="$(data_directory)"
        if ! same_path "$current" "$DATA_DIR"; then
            # Said by a drop-in in a way that only systemd reads.
            warn "The service itself names $current: that is its data directory."
            DATA_DIR="$current"
            mkdir -p "$DATA_DIR"
            write_unit
        fi
    fi
    [[ "$(setting HttpPort)" == "$HTTP_PORT" ]] || set_config HttpPort "$HTTP_PORT" || error "$CONFIG_PATH could not be written."
    if value="$(setting SslCertPath)" && [[ -n "$value" ]]; then scheme=https; fi

    service_account     # a drop-in of an earlier install may name another one
    own_files "$DATA_DIR"

    systemctl enable "$SERVICE_NAME" || warn "The service could not be enabled: it will not start with the machine."

    # ── Start service ─────────────────────────────────────────────────────────
    step "Starting $SERVICE_NAME ..."
    STARTED_AT="$(date +%s)"
    TOUCHED=0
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
                    --service)     SERVICE_NAME="${2%.service}" ;;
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

    GIVEN_DIR="$INSTALL_DIR"
    if unit_exists; then
        running="$(service_directory)" || error "the service '$SERVICE_NAME' does not run Ameto.Server. Nothing was changed: give another name with --service."
        [[ -z "$INSTALL_DIR" ]] || same_path "$INSTALL_DIR" "$running" || \
            error "the service '$SERVICE_NAME' runs from $running, not from $INSTALL_DIR. Nothing was changed: leave --install-dir out, or name another service with --service."
        INSTALL_DIR="$running"
    fi
    INSTALL_DIR="$(realpath -m -- "${INSTALL_DIR:-/opt/ameto}")"
    ! shared_directory "$INSTALL_DIR" || error "$INSTALL_DIR holds more than Ameto: give a directory of its own with --install-dir."
    CONFIG_PATH="$INSTALL_DIR/config.yml"
    OTHERS="$(other_services)"
    service_account

    if [[ $UNINSTALL -eq 1 ]]; then uninstall; else install; fi
}

# The tests read the functions and run them apart (InstallScriptTests).
if [[ "${SCRIPT:-$0}" == "$0" ]]; then main "$@"; exit 0; fi
