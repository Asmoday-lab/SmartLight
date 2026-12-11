#!/system/xbin/sh
sleep 3
killall httpd 2>/dev/null
cd /data/weblight
nohup ./weblight_arm >/dev/null 2>&1 &
