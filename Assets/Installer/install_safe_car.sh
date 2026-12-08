#!/system/bin/sh
# Tool-managed installer for the pinned ClusterMirror v1.37-only-ok release.
# Stage complete files on the destination filesystem before replacing anything.
PKG=com.driver.clustermirror.rs
APK=/data/local/tmp/ClusterMirrorRS.apk
SYSAPK=/system/priv-app/ClusterMirrorRS/ClusterMirrorRS.apk
XML=/system/etc/permissions/privapp-permissions-clustermirror-rs.xml
SRC=/system/etc/init/hw/init.aee.rc
APK_STAGE=
XML_STAGE=
INIT_STAGE=
APK_REPLACE_STARTED=0
XML_REPLACE_STARTED=0
INIT_REPLACE_STARTED=0
COMPLETE=0

fail() { echo "[FAIL] $*" >&2; exit 1; }
hash() { sha256sum "$1" | awk '{print $1}'; }
same() {
    left=$(hash "$1") && right=$(hash "$2") &&
        [ "${#left}" -eq 64 ] && [ "$left" = "$right" ]
}
remove_stage() {
    [ -n "$1" ] || return 0
    rm -f "$1/new" "$1/original" "$1/absent" "$1/restore" "$1/body" "$1/header" && rmdir "$1"
}
restore() {
    stage=$1 target=$2 replace_started=$3
    [ "$replace_started" = 1 ] || return 0
    [ ! -L "$target" ] || return 1
    matches_backup "$target" "$stage" && return 0
    if [ -f "$stage/original" ] && [ ! -e "$stage/absent" ]; then
        # An extra name for the backup inode keeps the recovery copy available
        # until the restored file has been verified, even when space is tight.
        [ ! -e "$target" ] || [ -f "$target" ] || return 1
        if ! ln "$stage/original" "$stage/restore"; then
            cp -p "$stage/original" "$stage/restore" && preserve_context "$stage/original" "$stage/restore" || return 1
        fi
        mv -f "$stage/restore" "$target" || return 1
    elif [ -f "$stage/absent" ] && [ ! -e "$stage/original" ]; then
        rm -f "$target" || return 1
    else
        return 1
    fi
    matches_backup "$target" "$stage"
}
finish() {
    result=$?
    trap - EXIT
    trap '' HUP INT TERM
    if [ "$COMPLETE" != 1 ]; then
        result=1
        restored=1
        restore "$INIT_STAGE" "$SRC" "$INIT_REPLACE_STARTED" || restored=0
        restore "$XML_STAGE" "$XML" "$XML_REPLACE_STARTED" || restored=0
        restore "$APK_STAGE" "$SYSAPK" "$APK_REPLACE_STARTED" || restored=0
        sync || restored=0
        if [ "$restored" != 1 ]; then
            echo "[FAIL] 系统文件恢复未完成，请勿重启。保留以下目录及电脑备份：" >&2
            echo "$INIT_STAGE $XML_STAGE $APK_STAGE" >&2
            exit 2
        fi
        echo "[FAIL] 安装中止；已撤回本次已完成的系统文件替换，不会自动重启。" >&2
        echo "应用数据区安装结果请另行核对；电脑备份仍保留。" >&2
    fi
    remove_stage "$INIT_STAGE" || echo "[注意] 暂存目录未清理：$INIT_STAGE"
    remove_stage "$XML_STAGE" || echo "[注意] 暂存目录未清理：$XML_STAGE"
    remove_stage "$APK_STAGE" || echo "[注意] 暂存目录未清理：$APK_STAGE"
    exit "$result"
}
trap finish EXIT
trap 'exit 1' HUP INT TERM

# Preserve the original security label when the target already exists. New files
# are relabeled at their final path before installation can be reported successful.
file_context() {
    context=$(ls -Zd "$1" | awk '{print $1}')
    case "$context" in *:*:*:*) printf '%s\n' "$context" ;; *) return 1 ;; esac
}
preserve_context() {
    [ "$SELINUX" != Disabled ] || return 0
    context=$(file_context "$1") && chcon "$context" "$2"
}
file_metadata() {
    stat -c '%a %u %g' "$1" || return 1
    [ "$SELINUX" = Disabled ] || file_context "$1"
}
backup() {
    target=$1 stage=$2
    [ ! -L "$target" ] || fail "不支持符号链接：$target"
    if [ -e "$target" ]; then
        [ -f "$target" ] || fail "目标不是普通文件：$target"
        cp -p "$target" "$stage/original" && preserve_context "$target" "$stage/original" &&
            matches_backup "$target" "$stage" || fail "原文件备份失败：$target"
    else
        : > "$stage/absent" || fail "无法记录原文件不存在：$target"
    fi
}
prepare() {
    target=$1 stage=$2
    chmod 644 "$stage/new" && chown root:root "$stage/new" || fail "设置暂存文件权限失败：$target"
    if [ -f "$target" ]; then
        preserve_context "$target" "$stage/new" || fail "保留文件安全标签失败：$target"
    fi
}
matches_backup() {
    target=$1 stage=$2
    [ ! -L "$target" ] || return 1
    if [ -f "$stage/original" ]; then
        [ -f "$target" ] && same "$target" "$stage/original" &&
            target_metadata=$(file_metadata "$target") && original_metadata=$(file_metadata "$stage/original") &&
            [ "$target_metadata" = "$original_metadata" ]
    else
        [ -f "$stage/absent" ] && [ ! -e "$target" ]
    fi
}

[ "$(id -u)" = 0 ] || fail "需要 root 权限"
[ -f "$APK" ] && [ ! -L "$APK" ] || fail "缺少 APK 或 APK 为符号链接"
[ "$(wc -c < "$APK")" -gt 100000 ] || fail "APK 文件过小"
[ -f "$SRC" ] && [ ! -L "$SRC" ] || fail "缺少原系统启动配置"
SELINUX=$(getenforce) || fail "无法确认 SELinux 状态"
case "$SELINUX" in Enforcing|Permissive|Disabled) ;; *) fail "未知 SELinux 状态" ;; esac

echo "[1/4] remount 并准备系统文件"
RW=0
mount -o rw,remount /dev/root / 2>/dev/null && RW=1
[ "$RW" = 1 ] || { mount -o rw,remount / 2>/dev/null && RW=1; }
[ "$RW" = 1 ] || { mount -o rw,remount /system 2>/dev/null && RW=1; }
if [ "$RW" = 0 ]; then
    SLOT=$(getprop ro.boot.slot_suffix)
    case "$SLOT" in ''|_a|_b) ;; *) fail "未知系统槽位" ;; esac
    for block in /dev/block/by-name/system$SLOT /dev/block/by-name/system; do
        if [ -e "$block" ]; then
            blockdev --setrw "$(readlink -f "$block")" && mount -o rw,remount / && RW=1
            break
        fi
    done
fi
# Creating staging directories is also the actual write probe.
[ ! -L /system/priv-app/ClusterMirrorRS ] || fail "不支持符号链接的应用目录"
mkdir -p /system/priv-app/ClusterMirrorRS || fail "创建应用目录失败"
APK_STAGE=$(mktemp -d /system/priv-app/ClusterMirrorRS/.cm-apk.XXXXXX) || fail "系统分区不可写"
XML_STAGE=$(mktemp -d /system/etc/permissions/.cm-xml.XXXXXX) || fail "权限目录不可写"
INIT_STAGE=$(mktemp -d /system/etc/init/hw/.cm-init.XXXXXX) || fail "启动配置目录不可写"
echo "系统恢复副本目录：$APK_STAGE $XML_STAGE $INIT_STAGE"
backup "$SYSAPK" "$APK_STAGE"
backup "$XML" "$XML_STAGE"
backup "$SRC" "$INIT_STAGE"

cp "$APK" "$APK_STAGE/new" && same "$APK" "$APK_STAGE/new" || fail "暂存 APK 失败"
cat > "$XML_STAGE/new" << 'EOF'
<?xml version="1.0" encoding="utf-8"?>
<permissions>
    <privapp-permissions package="com.driver.clustermirror.rs">
        <permission name="android.permission.CAPTURE_VIDEO_OUTPUT"/>
    </privapp-permissions>
</permissions>
EOF
[ "$?" = 0 ] || fail "暂存权限白名单失败"

cat > "$INIT_STAGE/header" << 'EOF'
service clustermirror /system/bin/app_process -Djava.class.path=/system/priv-app/ClusterMirrorRS/ClusterMirrorRS.apk /system/bin com.driver.clustermirror.rs.CaptureServer socket 24680 1920 720 30
    user root
    group root graphics input
    disabled

on boot
    start clustermirror

on property:sys.boot_completed=1
    start clustermirror

EOF
[ "$?" = 0 ] || fail "暂存服务定义失败"
awk '
    BEGIN { head = 1 }
    { sub(/\r$/, "") }
    head {
        if ($0 ~ /^service clustermirror[ ]/) next
        if ($0 ~ /^[[:space:]]*user[[:space:]]+root[[:space:]]*$/) next
        if ($0 ~ /^[[:space:]]*group[[:space:]]+root[[:space:]]+graphics[[:space:]]+input[[:space:]]*$/) next
        if ($0 ~ /^[[:space:]]*(disabled|oneshot)[[:space:]]*$/) next
        if ($0 ~ /^[[:space:]]*on[[:space:]]+boot[[:space:]]*$/) next
        if ($0 ~ /^[[:space:]]*on[[:space:]]+property:sys\.boot_completed=1[[:space:]]*$/) next
        if ($0 ~ /^[[:space:]]*start[[:space:]]+clustermirror[[:space:]]*$/) next
        if ($0 ~ /^[[:space:]]*$/) next
        head = 0
    }
    { print }
' "$INIT_STAGE/original" > "$INIT_STAGE/body" || fail "读取原启动配置失败"
[ "$(wc -l < "$INIT_STAGE/body")" -ge 5 ] || fail "原启动配置正文过短"
cat "$INIT_STAGE/header" "$INIT_STAGE/body" > "$INIT_STAGE/new" || fail "暂存启动配置失败"
[ "$(grep -c '^service clustermirror ' "$INIT_STAGE/new")" = 1 ] &&
    [ "$(grep -cE '^[[:space:]]*start[[:space:]]+clustermirror[[:space:]]*$' "$INIT_STAGE/new")" = 2 ] || fail "启动服务定义不正确"
prepare "$SYSAPK" "$APK_STAGE"
prepare "$XML" "$XML_STAGE"
prepare "$SRC" "$INIT_STAGE"
sync || fail "同步暂存文件失败"
matches_backup "$SYSAPK" "$APK_STAGE" && matches_backup "$XML" "$XML_STAGE" && matches_backup "$SRC" "$INIT_STAGE" || fail "准备期间原文件已变化"

echo "[2/4] 原子替换已准备的系统文件"
# Record the attempt before rename. A signal can arrive as soon as mv returns.
APK_REPLACE_STARTED=1
mv -f "$APK_STAGE/new" "$SYSAPK" || fail "替换 APK 失败"
XML_REPLACE_STARTED=1
mv -f "$XML_STAGE/new" "$XML" || fail "替换权限白名单失败"
INIT_REPLACE_STARTED=1
mv -f "$INIT_STAGE/new" "$SRC" || fail "替换启动配置失败"
if [ "$SELINUX" != Disabled ]; then
    restorecon "$SYSAPK" "$XML" "$SRC" || fail "恢复系统文件安全标签失败"
fi
sync || fail "同步系统文件失败"

echo "[3/4] 安装数据区应用"
pm install -r -d "$APK" || fail "数据区应用安装失败"
echo "[4/4] 核对安装结果"
same "$APK" "$SYSAPK" || fail "系统 APK 摘要不符"
cat "$INIT_STAGE/header" "$INIT_STAGE/body" > "$INIT_STAGE/new" || fail "生成核对文件失败"
same "$INIT_STAGE/new" "$SRC" || fail "系统启动配置不符"
grep -q "$PKG" "$XML" || fail "权限白名单不符"
for file in "$SYSAPK" "$XML" "$SRC"; do
    [ "$(stat -c '%a %u %g' "$file")" = '644 0 0' ] || fail "文件权限不符：$file"
done
pm path "$PKG" || fail "应用未正确安装"
COMPLETE=1
echo "自检结果：通过 7 项，失败 0 项"
echo "系统安装完成。由电脑工具核对后决定重启。"
# Never reboot in the device script, including when an unexpected argument is supplied.
exit 0
