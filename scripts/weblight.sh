#!/system/xbin/sh
sleep 5

# 清理旧进程防止冲突
killall httpd 2>/dev/null
killall weblight_arm 2>/dev/null

# 进入程序目录（请确保解压后的文件在这里）
cd /data/weblight

# 赋予可执行权限
chmod 755 weblight_arm

# 进程守护死循环
while true; do
    if ! pgrep -f "weblight_arm" > /dev/null; then
        nohup ./weblight_arm > /dev/null 2>&1 &
    fi
    sleep 10
done
