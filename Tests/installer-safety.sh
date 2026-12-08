#!/usr/bin/env bash
# Executes the production script with device paths redirected to isolated local fixtures.
# Requires Bash (Git for Windows is sufficient). No ADB or real device is used.
set -eu
repo=$(cd "$(dirname "$0")/.." && pwd)
out="$repo/artifacts/installer-safety"
mkdir -p "$out"
run=$(mktemp -d "$out/run.XXXXXX")
export TEST_ROOT TEST_SCENARIO

mount() { return 0; }
chown() { [[ "$TEST_SCENARIO" != metadata-failure ]]; }
id() { echo 0; }
getenforce() {
    if [[ "$TEST_SCENARIO" == enforcing || "$TEST_SCENARIO" == relabel-failure ]]; then echo Enforcing; else echo Disabled; fi
}
ls() {
    if [[ "${1:-}" == -Zd ]]; then echo "u:object_r:system_file:s0 $2"; else command ls "$@"; fi
}
chcon() { return 0; }
restorecon() { [[ "$TEST_SCENARIO" != relabel-failure ]]; }
getprop() { printf '\n'; }
sync() { return 0; }
stat() { echo '644 0 0'; }
reboot() { touch "$TEST_ROOT/reboot-called"; }
pm() {
    case "$1" in
        install)
            touch "$TEST_ROOT/pm-called"
            if [[ "$TEST_SCENARIO" == pm-failure ]]; then return 1; fi
            echo Success ;;
        path) echo package:/data/app/fixture.apk ;;
        *) return 0 ;;
    esac
}
cp() {
    local destination="${@: -1}"
    if [[ "$destination" == */.cm-apk.*/new ]]; then
        if [[ "$TEST_SCENARIO" == apk-write-failure || "$TEST_SCENARIO" == apk-corrupt-copy ]]; then
            printf 'partial APK' > "$destination"
            [[ "$TEST_SCENARIO" == apk-corrupt-copy ]]
            return $?
        fi
    fi
    if [[ "$destination" == */original && "$TEST_SCENARIO" == backup-failure ]]; then return 1; fi
    command cp "$@"
}
cat() {
    if [[ "${1:-}" == */.cm-init.*/header && "$TEST_SCENARIO" == init-write-failure ]]; then
        head -c 40 "$1"
        return 1
    fi
    command cat "$@"
}
mv() {
    local source="${@: -2:1}"
    if [[ "$source" == */.cm-init.*/new && ( "$TEST_SCENARIO" == init-rename-failure || "$TEST_SCENARIO" == rollback-* ) ]]; then return 1; fi
    if [[ "$source" == */.cm-xml.*/restore && "$TEST_SCENARIO" == rollback-failure ]]; then return 1; fi
    if [[ "$source" == */.cm-xml.*/restore && "$TEST_SCENARIO" == rollback-noop ]]; then return 0; fi
    command mv "$@" || return $?
    case "$TEST_SCENARIO:$source" in
        signal-apk:*/.cm-apk.*/new|signal-xml:*/.cm-xml.*/new|signal-init:*/.cm-init.*/new|fresh-signal-apk:*/.cm-apk.*/new)
            kill -TERM "$BASHPID" ;;
    esac
}
export -f mount chown id getenforce getprop sync stat reboot pm cp cat mv ls chcon restorecon

count=0
for scenario in healthy reinstall crlf-init enforcing backup-failure apk-write-failure apk-corrupt-copy init-write-failure init-rename-failure metadata-failure relabel-failure pm-failure rollback-failure rollback-noop fresh-pm-failure short-init signal-apk signal-xml signal-init fresh-signal-apk; do
    TEST_SCENARIO=$scenario
    [[ "$scenario" != fresh-pm-failure ]] || TEST_SCENARIO=pm-failure
    TEST_ROOT="$run/$scenario"
    mkdir -p "$TEST_ROOT/system/etc/init/hw" "$TEST_ROOT/system/etc/permissions" "$TEST_ROOT/system/priv-app/ClusterMirrorRS" "$TEST_ROOT/tmp"
    init="$TEST_ROOT/system/etc/init/hw/init.aee.rc"
    apk="$TEST_ROOT/system/priv-app/ClusterMirrorRS/ClusterMirrorRS.apk"
    xml="$TEST_ROOT/system/etc/permissions/privapp-permissions-clustermirror-rs.xml"
    printf '# original car configuration\non early-init\n    mkdir /dev/example\n\non property:example=1\n    start example\n' > "$init"
    if [[ "$scenario" == short-init ]]; then printf '# original\non boot\n    start original\n# last line\n' > "$init"; fi
    command cp "$init" "$TEST_ROOT/normalized-init"
    if [[ "$scenario" == crlf-init ]]; then sed 's/$/\r/' "$TEST_ROOT/normalized-init" > "$init"; fi
    command cp "$init" "$TEST_ROOT/original-init"
    if [[ "$scenario" != fresh-* ]]; then
        printf 'old APK' > "$apk"
        printf 'old XML' > "$xml"
        command cp "$apk" "$TEST_ROOT/original-apk"
        command cp "$xml" "$TEST_ROOT/original-xml"
    fi
    head -c 120000 /dev/zero > "$TEST_ROOT/tmp/ClusterMirrorRS.apk"
    sed -e "s|/data/local/tmp|$TEST_ROOT/tmp|g" -e "s|/system|$TEST_ROOT/system|g" \
        "$repo/Assets/Installer/install_safe_car.sh" > "$TEST_ROOT/installer.sh"
    set +e
    bash "$TEST_ROOT/installer.sh" auto > "$TEST_ROOT/output.log" 2>&1
    code=$?
    set -e
    [[ ! -e "$TEST_ROOT/reboot-called" ]] || { echo "FAIL $scenario: unexpected reboot"; exit 1; }
    if [[ "$scenario" == healthy || "$scenario" == reinstall || "$scenario" == crlf-init || "$scenario" == enforcing ]]; then
        [[ "$code" == 0 ]] || { echo "FAIL $scenario: exit code $code"; exit 1; }
        grep -q '失败 0 项' "$TEST_ROOT/output.log"
        cmp "$TEST_ROOT/tmp/ClusterMirrorRS.apk" "$apk"
        tail -n 6 "$init" | cmp - "$TEST_ROOT/normalized-init"
        if [[ "$scenario" == reinstall ]]; then
            command cp "$init" "$TEST_ROOT/first-installed-init"
            bash "$TEST_ROOT/installer.sh" > "$TEST_ROOT/reinstall.log" 2>&1
            cmp "$init" "$TEST_ROOT/first-installed-init"
        fi
    else
        cmp "$init" "$TEST_ROOT/original-init"
        if [[ "$scenario" == rollback-* ]]; then
            [[ "$code" == 2 ]] || { echo "FAIL $scenario: exit code $code"; exit 1; }
            grep -q '恢复未完成，请勿重启' "$TEST_ROOT/output.log"
            for recovery in "$TEST_ROOT"/system/etc/permissions/.cm-xml.*/original; do
                cmp "$recovery" "$TEST_ROOT/original-xml"
            done
        else
            [[ "$code" == 1 ]] || { echo "FAIL $scenario: exit code $code"; exit 1; }
            if [[ "$scenario" == fresh-* ]]; then
                [[ ! -e "$apk" && ! -e "$xml" ]]
            else
                cmp "$apk" "$TEST_ROOT/original-apk"
                cmp "$xml" "$TEST_ROOT/original-xml"
            fi
        fi
        if [[ "$TEST_SCENARIO" != pm-failure ]]; then [[ ! -e "$TEST_ROOT/pm-called" ]]; fi
    fi
    count=$((count + 1))
    echo "PASS $scenario"
done
echo "$count installer scenarios passed. Evidence: $run"
