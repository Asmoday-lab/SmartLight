# WebLight

用旧手机（ARMv7）当服务器、电脑托盘当遥控器的网络开关灯方案。全链路 SSE 推流，状态秒级同步。

## 组成

| 目录 | 说明 |
|---|---|
| `server/` | Go 服务端，读写 sysfs 手电筒节点，提供 `/sse` 与 `/api/control` |
| `web/` | 网页前端，毛玻璃 UI + EventSource + 乐观 UI |
| `client/` | Windows 托盘客户端（C# / WinForms），全局热键 + 实时状态 |
| `scripts/weblight.sh` | 老手机开机自启与进程守护脚本 |

## 构建

推送到 `main`/`master` 或手动触发 Actions，产出两个 artifact：

- `WebLight-Server-Package`：`weblight_arm` + `index.html`
- `WebLight-Desktop-Client`：`WebLight.exe`（约 1 MB）

## 部署服务端

把 Server 包里的 `weblight_arm` 和 `index.html` 放进手机的 `/data/weblight/`，执行 `chmod 755 weblight_arm && ./weblight_arm`，或把 `scripts/weblight.sh` 放到 `/etc/init.d/`（Magisk 可放 `/data/adb/service.d/`）开机自启。

服务端用环境变量配置，均可选：

| 变量 | 默认值 | 说明 |
|---|---|---|
| `WEBLIGHT_ADDR` | `:80` | 监听地址 |
| `WEBLIGHT_STATIC_DIR` | `.` | 静态页面目录 |
| `WEBLIGHT_TORCH_PATH` | `/sys/class/leds/flashlight/brightness` | 手电筒 sysfs 节点 |
| `WEBLIGHT_ON_VALUE` | `100` | 开灯写入值（按机型调整） |
| `WEBLIGHT_OFF_VALUE` | `0` | 关灯写入值 |

守护脚本可用 `WEBLIGHT_DIR`、`WEBLIGHT_LOG`、`WEBLIGHT_CHECK_INTERVAL` 覆盖目录、日志路径与检查间隔。

## 部署客户端

解压 Desktop 包，双击 `WebLight.exe`。右键托盘图标 →「设置…」可改服务器地址与热键（默认 `Ctrl+F12`），配置存于同目录 `config_v2.ini`（前三行：修饰键 / 虚拟键 / 服务器地址，兼容旧两行格式）。

> 客户端为 framework-dependent 单文件发布，**目标 Windows 需安装 [.NET 10 桌面运行时](https://dotnet.microsoft.com/download/dotnet/10.0)**。这样 exe 才能控制在约 1 MB；若改成自包含，体积会在 40 MB 以上。

## 接口

- `GET /sse` — SSE 长连接，推送 `data: on` / `data: off`
- `GET /api/control?state=on|off` — 控制并回传当前状态；不带 `state` 仅查询状态
