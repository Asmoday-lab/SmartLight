# WebLight

用旧手机（ARMv7）当服务器、电脑托盘当遥控器的网络开关灯方案。状态走 SSE 长连接实时同步；桌面客户端的控制指令走 UDP 连发，绕开老设备 Wi-Fi 射频休眠导致的 TCP 建连高延迟。

## 组成

| 目录 | 说明 |
|---|---|
| `server/` | Go 服务端，读写 sysfs 手电筒节点，提供 `/sse`、`/api/control` 与 UDP 控制通道 |
| `web/` | 网页前端，毛玻璃 UI + EventSource + 乐观 UI |
| `client/` | Windows 托盘客户端（C# / WinForms），全局热键 + 实时状态 |
| `scripts/weblight.sh` | 老手机开机自启脚本 |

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
| `WEBLIGHT_STATIC_DIR` | 可执行文件所在目录 | 静态页面目录 |
| `WEBLIGHT_TORCH_PATH` | `/sys/class/leds/flashlight/brightness` | 手电筒 sysfs 节点 |
| `WEBLIGHT_ON_VALUE` | `100` | 开灯写入值（按机型调整） |
| `WEBLIGHT_OFF_VALUE` | `0` | 关灯写入值 |
| `WEBLIGHT_UDP_ADDR` | `:9999` | UDP 控制通道监听地址；设为空或 `-` 可关闭 |

## 部署客户端

解压 Desktop 包，双击 `WebLight.exe`。右键托盘图标 →「设置…」可改服务器地址与热键（默认 `Ctrl+F12`），配置存于同目录 `config_v2.ini`（四行：修饰键 / 虚拟键 / 服务器地址 / UDP 端口，兼容旧两到三行格式）。

客户端控制走 UDP：同一指令连发 3 个包（间隔 10ms）到服务器 9999 端口，服务端按序列号去重只执行一次。这是为了对抗老设备 Wi-Fi 省电——TCP 建连的 SYN 常因射频休眠丢失，重传退避造成 400ms+ 延迟，而 UDP 无连接、实测 92% 的包 1-2ms 到达。UDP 失败时自动回退到 HTTP。状态同步仍走 SSE，两条通道行为一致。

> 客户端为 framework-dependent 单文件发布，**目标 Windows 需安装 [.NET 10 桌面运行时](https://dotnet.microsoft.com/download/dotnet/10.0)**。这样 exe 才能控制在约 1 MB；若改成自包含，体积会在 40 MB 以上。

## 接口

- `GET /sse` — SSE 长连接，推送 `data: on` / `data: off`
- `GET /api/control?state=on|off` — 控制并回传当前状态；不带 `state` 仅查询状态（浏览器前端用此通道）
- UDP `:9999` — 数据报 `seq:state`（如 `1700000000123:on`）或裸 `state`；客户端连发同 seq 的包，服务端去重执行一次并广播 SSE（桌面客户端用此通道）
