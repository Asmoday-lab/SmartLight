# WebLight

**把闲置的旧安卓手机变成一盏可以用浏览器和电脑托盘控制的灯。**

[![Build](https://github.com/Asmoday-lab/WebLight/actions/workflows/build.yml/badge.svg)](https://github.com/Asmoday-lab/WebLight/actions/workflows/build.yml)
![Go](https://img.shields.io/badge/Go-1.27-00ADD8?logo=go&logoColor=white)
![.NET](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![Server](https://img.shields.io/badge/Server-ARMv7%20Linux-lightgrey)
![Client](https://img.shields.io/badge/Client-Windows-0078D6?logo=windows&logoColor=white)
![Port](https://img.shields.io/badge/Port-80%20only-brightgreen)
![Dependencies](https://img.shields.io/badge/第三方依赖-0-success)

旧手机常年插着电躺在抽屉里，唯一还有用的部件是那颗闪光灯。这个项目让它重新上班：手机跑一个 6 MB 的 Go 程序当服务端，浏览器打开网页就能开关灯，Windows 托盘客户端用一个全局快捷键就能开关灯——不用解锁、不用找 App。

整个系统只占用 **一个 80 端口**，服务端零第三方依赖，客户端单文件约 1 MB。

---

## 为什么值得折腾

- **没有云、没有账号、没有 App**：局域网内直连，指令从按下到亮灯只走一条已经建好的 TCP。
- **一个端口**：页面、WebSocket、控制指令全在 80 上，路由器不用做端口映射，nginx 一条 `location` 就能挂到现有站点下。
- **抗丢包**：老手机的 Wi-Fi 丢包率实测 12%，所以前端和客户端各自开 3 条独立连接发同一条指令，服务端按序号去重，只写一次硬件。
- **任意键组合**：`End+PageDown`、`Ctrl+Alt+K`、`Win+Shift+F5` 都行，不是只能「修饰键 + 单键」。

## 架构

```mermaid
flowchart LR
    B["浏览器<br/>http://host/light/"] <-->|"3 × WebSocket<br/>/light/ws"| N["nginx :80"]
    C["Windows 托盘<br/>3 × ClientWebSocket"] <-->|"WebSocket /ws"| N
    N <-->|"proxy_pass"| S["weblight_arm<br/>旧手机 :80"]
    S -->|"写 sysfs"| T["/sys/class/leds/flashlight/brightness"]
```

一条指令的完整路径：点击 → 3 条连接各发一次 `seq:on` → 服务端按 `seq` 去重 → 写一次 sysfs → 向所有连接广播新状态。任何一条连接先到就算成功，重复的包直接丢弃。

## 快速开始

### 1. 服务端：旧手机

需要 root（要写 `/sys/class/leds/...`）。从 Actions 下载 `WebLight-Server-Package`：

```bash
mkdir -p /data/weblight
cp weblight_arm index.html /data/weblight/
chmod 755 /data/weblight/weblight_arm
/data/weblight/weblight_arm
```

看到监听日志后，同一局域网的设备访问 `http://手机IP/` 就能开灯。

开机自启用 `scripts/weblight.sh`：Magisk 放进 `/data/adb/service.d/`，或传统 init 放进 `/etc/init.d/`（记得 `chmod 755`）。

### 2. 反向代理（可选）

想把页面挂到已有站点的 `/light/` 下，加两个 `location` 即可：

```nginx
location = /light { return 301 /light/; }

location /light/ {
    proxy_pass http://192.168.1.11:80/;
    proxy_http_version 1.1;
    proxy_set_header Host $http_host;
    proxy_set_header Upgrade $http_upgrade;
    proxy_set_header Connection "upgrade";
    proxy_read_timeout 3600s;
}
```

两个容易踩的点：`proxy_pass` 末尾的 `/` 不能少（否则 `/light/ws` 打到后端还是 `/light/ws`）；`Host` 必须用 `$http_host`，用 `$host` 会丢掉端口，服务端的同源校验会直接回 403。

页面会根据自身路径推导 WebSocket 地址，`/light/` 下自动连 `/light/ws`，不用改任何配置。

### 3. 客户端：Windows

从 Actions 下载 `WebLight-Desktop-Client`，解压双击 `WebLight.exe`。托盘右键 →「设置…」填服务器地址、录制热键。

默认热键 `Ctrl+F12`，配置写在 exe 同目录的 `config_v2.ini`：

```ini
35,34
http://192.168.1.11
```

第一行是虚拟键码列表（`35,34` 即 `End+PageDown`），第二行是服务器地址，可带路径前缀如 `http://域名/light`。

> 客户端是 framework-dependent 单文件发布，目标机器需要 [.NET 10 桌面运行时](https://dotnet.microsoft.com/download/dotnet/10.0)。这也是体积能压在 1 MB 的原因——改成自包含会在 40 MB 以上。

## 快捷键怎么录

点「点此录制」，然后**依次按下**想用的键，停手约 1 秒自动完成；按住不放、逐一点按都认，`Esc` 取消。

- 触发条件是「当前按下的键集合」与配置**完全一致**，与顺序无关。
- 录制和触发都走低级键盘钩子，所以 Win 键、功能键、方向键、小键盘全都能用。
- 单个字母/数字/符号会被拒绝（会和打字冲突），要单键请用 `F1`~`F24`。
- 命中时只吞掉触发的那一下，其余按键照常传给前台；代价是组合里的键在按下期间会被占用。
- 左右 `Ctrl`/`Alt`/`Shift` 与两个 `Win` 键会归一化，录右 Ctrl、按左 Ctrl 一样生效。
- 加 `--settings` 启动可直接弹出设置窗，方便做快捷方式。

客户端不写任何日志文件，诊断信息只在调试器里可见。

## 服务端配置

全部通过环境变量，均可省略：

| 变量 | 默认值 | 说明 |
|---|---|---|
| `WEBLIGHT_ADDR` | `:80` | 监听地址 |
| `WEBLIGHT_STATIC_DIR` | 可执行文件所在目录 | 静态页面目录，与 cwd 解耦 |
| `WEBLIGHT_TORCH_PATH` | `/sys/class/leds/flashlight/brightness` | 手电筒 sysfs 节点 |
| `WEBLIGHT_ON_VALUE` | `100` | 开灯写入值，按机型调整 |
| `WEBLIGHT_OFF_VALUE` | `0` | 关灯写入值 |
| `WEBLIGHT_WS_PATH` | `/ws` | WebSocket 端点路径 |
| `WEBLIGHT_ALLOW_ORIGIN` | 空（仅同源） | 显式允许的 Origin，`*` 放开 |

服务端每 25 秒向所有连接发一次 ping 保温，浏览器与 `ClientWebSocket` 会自动回 pong。

## 接口

只有一个动态端点：

- `GET /ws` — 升级为 WebSocket 后：
  - 连上立刻推一次当前状态（`on` / `off`）
  - 收到 `seq:state`（如 `1734000000000:on`）或裸 `state` 时写硬件并广播
  - 收到 ping 回 pong
- `GET /` — 静态页面

同源校验默认开启（`Origin` 的主机必须与 `Host` 一致），`C#` 客户端不带 `Origin`，不受影响。

## 常见问题

**为什么不用 SSE + 普通请求？**
`fetch` 每次点击都要新建 TCP，老手机 Wi-Fi 丢包 12%，SYN 一丢就是几百毫秒到数秒的 RTO；SSE 又独占一条连接，控制请求没法复用它。WebSocket 让「打开页面」付一次握手成本，之后所有控制都走已有连接。

**为什么要三条连接？**
单条 TCP 遇上丢包仍会触发重传。三条独立连接并发同一指令，单条丢包 12% 时三条全丢约 0.17%，再叠加上服务端按 `seq` 去重，用户感知到的就是「按一下就亮」。

**按了组合键，最后一个键没在别的程序里生效？**
钩子会吞掉触发的那一下，这是有意的。组合里的其他键不受影响。

**灯没反应？**
先确认 `WEBLIGHT_TORCH_PATH` 存在（不同机型节点名不同），再试着把 `WEBLIGHT_ON_VALUE` 改成 `1` 或 `255`。部分机型要求先打开相机权限才能点灯。

**页面是 HTTPS，连不上 `ws://`？**
浏览器会拦截混合内容。要么页面也走 HTTP，要么在代理上加 TLS 终结并改用 `wss://`——服务端本身只讲明文。

## 目录结构

```
server/     Go 服务端，手写 RFC6455，零依赖
web/         单页前端，毛玻璃 UI，3 条连接 + 乐观 UI
client/      WinForms 托盘客户端，全局热键 + 3 条 ClientWebSocket
scripts/     手机开机自启脚本
.github/     Actions：交叉编译 ARMv7 + 发布 Windows 客户端
```

## 构建

推送到 `main`/`master` 或手动触发 Actions，产出两个 artifact：

- `WebLight-Server-Package`：`weblight_arm` + `index.html`
- `WebLight-Desktop-Client`：`WebLight.exe`

本地编译：

```bash
cd server && CGO_ENABLED=0 GOOS=linux GOARCH=arm GOARM=7 go build -o weblight_arm main.go
cd client && dotnet publish -c Release -o publish
```

## 说明

仓库原名 `SmartLight`，2026-12 起统一为 `WebLight`，旧地址会自动跳转过来。

如果它刚好也点亮了你的抽屉，欢迎点个 Star，或者把机型适配的 sysfs 路径提上来。
