#!/system/bin/sh
# ============================================================
# ClusterMirror「仪表盘投屏RS」一键安装 v4（含边界处理 + 自检）
#
# 用法（车机 adb root 的 "#" 下）：
#     sh /data/local/tmp/install_new_car.sh          只安装
#     sh /data/local/tmp/install_new_car.sh auto     安装完自动 reboot（推荐）
#
# 前置：电脑已 adb push 好 APK
#     adb push <APK> /data/local/tmp/ClusterMirrorRS.apk
#
# 本脚本可在【全新车】和【已装过该应用的车】上直接跑：
#   * 已装过 → 覆盖升级，旧的 priv-app APK / 权限白名单 / init 头都会先备份
#   * init 头无论旧版(含 oneshot) / 新版 / 无 / 有无缩进，都能整块剥离后重插（幂等）
#   * remount 多重兜底（/dev/root、/、/system、按槽位 blockdev --setrw）
#   * 装完自动自检并给出 通过/失败 汇总
# ============================================================

PKG=com.driver.clustermirror.rs
APK=/data/local/tmp/ClusterMirrorRS.apk
DIR=/system/priv-app/ClusterMirrorRS
SYSAPK=$DIR/ClusterMirrorRS.apk
XML=/system/etc/permissions/privapp-permissions-clustermirror-rs.xml
HW=/system/etc/init/hw
SRC=$HW/init.aee.rc
TMP=/data/local/tmp
AUTO="$1"
PASS=0
FAIL=0

ok() { echo "   [OK]   $1"; PASS=$((PASS + 1)); }
ng() { echo "   [FAIL] $1"; FAIL=$((FAIL + 1)); }
note() { echo "   [注意] $1"; }

strip_head() {
  awk '
    BEGIN { head = 1 }
    head {
      if ($0 ~ /^service clustermirror[ ]/) next
      if ($0 ~ /^[[:space:]]*user[[:space:]]+root[[:space:]]*$/) next
      if ($0 ~ /^[[:space:]]*group[[:space:]]+root[[:space:]]+graphics[[:space:]]+input[[:space:]]*$/) next
      if ($0 ~ /^[[:space:]]*disabled[[:space:]]*$/) next
      if ($0 ~ /^[[:space:]]*oneshot[[:space:]]*$/) next
      if ($0 ~ /^[[:space:]]*on[[:space:]]+boot[[:space:]]*$/) next
      if ($0 ~ /^[[:space:]]*on[[:space:]]+property:sys\.boot_completed=1[[:space:]]*$/) next
      if ($0 ~ /^[[:space:]]*start[[:space:]]+clustermirror[[:space:]]*$/) next
      if ($0 ~ /^[[:space:]]*$/) next
      head = 0
    }
    { print }
  ' "$1"
}

echo "============================================================"
echo " ClusterMirror 一键安装 v4"
echo "============================================================"

# ================= 【0】前置检查 =================
echo "[0/6] 前置检查"
if [ -f "$APK" ]; then
  SZ=$(ls -l $APK | awk '{print $5}')
  echo "   APK : $APK"
  echo "   大小: $SZ 字节"
  if [ "$SZ" -gt 100000 ] 2>/dev/null; then ok "APK 大小正常"; else ng "APK 太小，push 可能不完整"; fi
else
  echo "   !! 找不到 $APK"
  echo "      请在电脑执行： adb push \"<你的APK完整路径>\" $APK"
  exit 1
fi

if [ -f "$SRC" ]; then ok "找到 $SRC"; else ng "找不到 $SRC（固件不同？请把该文件发我）"; exit 1; fi

SLOT=$(getprop ro.boot.slot_suffix)
UP=$(cat /proc/uptime | awk '{print int($1)}')
echo "   槽位 slot_suffix=[$SLOT]  uptime=${UP}s  (uptime 很小说明刚真重启过)"
echo "   当前守护进程状态 init.svc.clustermirror=[$(getprop init.svc.clustermirror)]"

if pm list packages 2>/dev/null | grep -q "^package:$PKG$"; then
  echo "   环境: 该应用【已安装过】→ 将覆盖升级"
else
  echo "   环境: 该应用【未安装】→ 全新安装"
fi
[ -f "$SYSAPK" ] && echo "   priv-app: 已有旧 APK → 先备份再覆盖" || echo "   priv-app: 无旧 APK → 直接放置"
[ -f "$XML" ] && echo "   权限白名单: 已存在 → 重写" || echo "   权限白名单: 不存在 → 新建"
[ -f "$HW/clustermirror.rc" ] && note "遗留 $HW/clustermirror.rc（无害，可删）"
[ -f /system/etc/init/clustermirror.rc ] && note "遗留 /system/etc/init/clustermirror.rc（该目录不被加载，无害，可删）"
echo ""

# ================= 【1】remount =================
echo "[1/6] remount 根分区可写"
RW=0
mount -o rw,remount /dev/root / 2>/dev/null && RW=1
[ $RW -eq 0 ] && mount -o rw,remount / 2>/dev/null && RW=1
[ $RW -eq 0 ] && mount -o rw,remount /system 2>/dev/null && RW=1
[ $RW -eq 0 ] && mount -o remount,rw / 2>/dev/null && RW=1
if [ $RW -eq 0 ]; then
  for p in /dev/block/by-name/system$SLOT /dev/block/by-name/system \
           /dev/block/by-name/system_a /dev/block/by-name/system_b; do
    if [ -e "$p" ]; then
      RDEV=$(readlink -f "$p" 2>/dev/null)
      [ -n "$RDEV" ] && echo "   尝试 blockdev --setrw $RDEV"
      blockdev --setrw "$RDEV" 2>/dev/null
      mount -o rw,remount / 2>/dev/null && RW=1
      break
    fi
  done
fi
if touch /system/.cmwrite 2>/dev/null; then
  rm -f /system/.cmwrite
  ok "/system 可写"
else
  ng "/system 不可写"
  echo "   → 请手动 remount（见教程 6.1）后重跑本脚本"
  exit 1
fi
FREE=$(df /system 2>/dev/null | tail -1 | awk '{print $4}')
echo "   /system 剩余空间(约,KB)=${FREE}"
[ -n "$FREE" ] && [ "$FREE" -lt 2000 ] 2>/dev/null && note "空间偏小，APK 约 950KB，注意别写满"
echo ""

# ================= 【2】放置 priv-app =================
echo "[2/6] 放置 priv-app"
mkdir -p $DIR
if [ -f "$SYSAPK" ]; then
  cp -f "$SYSAPK" $TMP/ClusterMirrorRS.apk.sysbak
  echo "   旧 priv-app APK 已备份 → $TMP/ClusterMirrorRS.apk.sysbak"
fi
rm -f "$SYSAPK"
if cp -f "$APK" "$SYSAPK"; then ok "已复制 APK"; else ng "复制 APK 失败"; fi
chmod 644 "$SYSAPK"
chown root:root "$SYSAPK"
ls -l "$SYSAPK"
echo ""

# ================= 【3】权限白名单 =================
echo "[3/6] 权限白名单"
[ -f "$XML" ] && cp -f "$XML" $TMP/privapp-permissions-clustermirror-rs.xml.bak
cat > $XML << 'EOF'
<?xml version="1.0" encoding="utf-8"?>
<permissions>
    <privapp-permissions package="com.driver.clustermirror.rs">
        <permission name="android.permission.CAPTURE_VIDEO_OUTPUT"/>
    </privapp-permissions>
</permissions>
EOF
chmod 644 $XML
if grep -q "$PKG" "$XML"; then ok "权限白名单已写入且包含包名"; else ng "权限白名单内容异常"; fi
echo ""

# ================= 【4】init 服务定义（幂等）=================
echo "[4/6] init 服务定义"
cp -f "$SRC" $TMP/init.aee.rc.before
echo "   已备份原文件 → $TMP/init.aee.rc.before"
strip_head "$SRC" > $TMP/aee.body
BEL=$(wc -l < $TMP/aee.body)
echo "   剥离旧头后原始内容行数: $BEL"
head -3 $TMP/aee.body | sed 's/^/     | /'
if [ "$BEL" -lt 5 ]; then ng "内容异常，未改 .rc，中止"; exit 1; fi

cat > $TMP/head.txt << 'EOF'
service clustermirror /system/bin/app_process -Djava.class.path=/system/priv-app/ClusterMirrorRS/ClusterMirrorRS.apk /system/bin com.driver.clustermirror.rs.CaptureServer socket 24680 1920 720 30
    user root
    group root graphics input
    disabled

on boot
    start clustermirror

on property:sys.boot_completed=1
    start clustermirror

EOF

cat $TMP/head.txt $TMP/aee.body > $TMP/init.aee.rc.new
SVC=$(grep -c '^service clustermirror ' $TMP/init.aee.rc.new)
ST=$(grep -cE '^[[:space:]]*start[[:space:]]+clustermirror[[:space:]]*$' $TMP/init.aee.rc.new)
NH=$(head -12 $TMP/init.aee.rc.new)
ID1=$(echo "$NH" | grep -c '^    user root')
OSH=$(echo "$NH" | grep -c 'oneshot')
echo "   校验: service=$SVC(须1) start-clustermirror=$ST(须2) 缩进user=$ID1(须1) oneshot=$OSH(须0)"
if [ "$SVC" != "1" ] || [ "$ST" != "2" ] || [ "$ID1" != "1" ] || [ "$OSH" != "0" ]; then
  ng "校验未通过，未改 .rc，中止。请把以上输出发我"
  exit 1
fi
cp -f $TMP/init.aee.rc.new "$SRC"
chmod 644 "$SRC"
chown root:root "$SRC"
ok "init 服务定义已写入"
head -12 "$SRC" | sed 's/^/     | /'
echo ""

# ================= 【5】装数据区 App =================
echo "[5/6] 安装数据区 App"
if pm install -r -d "$APK"; then
  ok "数据区 App 安装成功"
else
  ng "数据区 App 安装失败（守护进程不受影响；桌面可能没图标，可稍后重跑 pm install -r -d）"
fi
echo ""

# ================= 【6】自检 =================
echo "[6/6] 安装结果自检"
[ -f "$SYSAPK" ] && ok "priv-app APK 在位" || ng "priv-app APK 缺失"
A1=$(ls -l $APK 2>/dev/null | awk '{print $5}')
A2=$(ls -l "$SYSAPK" 2>/dev/null | awk '{print $5}')
if [ -n "$A1" ] && [ "$A1" = "$A2" ]; then ok "priv-app APK 与源文件大小一致 ($A1)"; else ng "priv-app APK 大小不一致 ($A1 vs $A2)"; fi
[ -f "$XML" ] && grep -q "$PKG" "$XML" && ok "权限白名单内容正确" || ng "权限白名单缺失或内容不对"
SVC2=$(grep -c '^service clustermirror ' "$SRC")
ST2=$(grep -cE '^[[:space:]]*start[[:space:]]+clustermirror[[:space:]]*$' "$SRC")
OSH2=$(head -12 "$SRC" | grep -c 'oneshot')
[ "$SVC2" = "1" ] && ok "init: service 定义唯一" || ng "init: service 定义数=$SVC2"
[ "$ST2" = "2" ] && ok "init: 双触发就绪（on boot + boot_completed）" || ng "init: 触发数=$ST2"
[ "$OSH2" = "0" ] && ok "init: 无 oneshot（进程死后可自动拉起）" || ng "init: 仍有 oneshot"
if pm path "$PKG" >/dev/null 2>&1; then ok "数据区 App 可查到安装路径"; else ng "数据区 App 查不到（可能没装上）"; fi

echo ""
echo "============================================================"
echo " 自检结果：通过 $PASS 项，失败 $FAIL 项"
if [ "$FAIL" -gt 0 ]; then
  echo " !! 有未通过项，建议把以上完整输出发我。"
else
  echo " 全部通过。"
fi
echo "============================================================"

if [ "$AUTO" = "auto" ]; then
  echo " 3 秒后自动重启（必须真重启，不能只锁车待机）..."
  sleep 3
  reboot
else
  echo " 现在请执行:  reboot"
fi
echo " 重启后验证（重连 adb 后跑 diag_daemon.sh，或手动）："
echo "   getprop init.svc.clustermirror      # 期望 running"
echo "   ps -A | grep CaptureServer"
echo " 然后断 adb、切 U 盘模式，打开「仪表盘投屏RS」点开始投屏"
echo " 若桌面无图标： am start -n $PKG/.MainActivity"
