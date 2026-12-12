# WebLight

用旧手机（ARMv7）当服务器、电脑托盘当遥控器的网络开关灯方案。

浏览器和桌面客户端都通过 **80 端口的 WebSocket 长连接** 同时完成状态同步与控制：页面打开时握手一次，之后点击不再新建 TCP 连接。客户端开 3 条独立连接并发送同一序号，服务端按序号去重只执行一次，用来对抗老设备 Wi-Fi 的高丢包与射频休眠。

## 组成

| 目录 | 说明 |
|---|---|
| `server/` | Go 服务端，读写 sysfs 手电筒节点，只提供 `/ws`（手写 RFC6455，无第三方依赖）与静态页 |
| `web/` | 网页前端，毛玻璃 UI + 3 条 WebSocket + 乐观 UI |
| `client/` | Windows 托盘客户端（C# / WinForms），全局热键 + 3 条 `ClientWebSocket` |
| `scripts/weblight.sh` | 老手机开机自启脚本 |

服务端只监听一个端口（默认 80），不再有 UDP 9999 / SSE / HTTP 控制接口。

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
| `WEBLIGHT_STATIC_DIR` | 可执行文件所在目录 | 静态页面目录（与 cwd 解耦） |
| `WEBLIGHT_TORCH_PATH` | `/sys/class/leds/flashlight/brightness` | 手电筒 sysfs 节点 |
| `WEBLIGHT_ON_VALUE` | `100` | 开灯写入值（按机型调整） |
| `WEBLIGHT_OFF_VALUE` | `0` | 关灯写入值 |
| `WEBLIGHT_WS_PATH` | `/ws` | WebSocket 端点路径 |
| `WEBLIGHT_ALLOW_ORIGIN` | 空（仅同源） | 显式允许的 Origin；`*` 放开。C# 客户端不带 Origin，不受限 |

服务端每 25 秒向所有连接发一次 ping 保温，浏览器与 `ClientWebSocket` 自动回 pong。

## Nginx 反代

WebSocket 需要协议升级，必须在 `location` 里加 `Upgrade` / `Connection`：

```nginx
map $http_upgrade $connection_upgrade {
    default upgrade;
    ''      close;
}

server {
    # 前端在 /light/ 下，页面会自动连 /light/ws
    location = /light { return 301 /light/; }

    location /light/ {
        proxy_pass http://192.168.1.11:80/;   # 末尾 / 不能少，去掉 /light 前缀
        proxy_http_version 1.1;
        proxy_set_header Host $http_host;     # 同源校验依赖此头，不能用 $host（会丢端口）
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection $connection_upgrade;
        proxy_read_timeout 3600s;
        proxy_send_timeout 3600s;
    }
}
```

`proxy_pass` 末尾的 `/` 必须保留：浏览器请求 `/light/ws`，后端收到的才是 `/ws`。

## 部署客户端

解压 Desktop 包，双击 `WebLight.exe`。右键托盘图标 →「设置…」可改服务器地址与热键（默认 `Ctrl+F12`），配置存于同目录 `config_v2.ini`（两行：键码列表 / 服务器地址）。

热键是**任意键组合**，不是「修饰键 + 单键」的固定套路：`End+PageDown`、`Ctrl+Alt+K`、`Win+Shift+F5`、`F8` 都行。点「点此录制」后依次按下要用的键，**停手约 1 秒自动完成**（按住不放或逐一点按都认），`Esc` 取消。录制和触发都走低级键盘钩子，所以 Win 键、功能键、方向键、小键盘全都能用。

触发条件是「当前按下的键集合」与配置**完全一致**（顺序无关）；命中时只吞掉触发那一下，其余按键照常传给前台。代价是组合里的键会被热键占用，例如设了 `End+PageDown` 后单独按 `End` 仍可用、但组合期间不再翻页。

单个字母、数字或符号键会和日常打字冲突，一律拒绝；要单键请用 `F1`~`F24`。带 `--settings` 参数启动可直接弹出设置窗口，方便做快捷方式。

客户端不写日志文件，诊断信息只在调试器可见。

服务器地址可带路径前缀，例如 `http://域名/light`，客户端会自动推导 WebSocket 地址为 `ws://域名:80/light/ws`。

客户端控制指令格式为 `毫秒时间戳:on|off`，三条连接各发一次，服务端按时间戳去重，只写一次 sysfs 并广播状态。旧版三行 `config_v2.ini`（修饰键 / 虚拟键 / 地址）会在读取时自动转成键码列表，第四行以前是 UDP 端口，直接忽略。

> 客户端为 framework-dependent 单文件发布，**目标 Windows 需安装 [.NET 10 桌面运行时](https://dotnet.microsoft.com/download/dotnet/10.0)**。这样 exe 才能控制在约 1 MB；若改成自包含，体积会在 40 MB 以上。

## 接口

- `GET /ws` — 唯一的动态端点。升级为 WebSocket 后：
  - 连接建立时立即推一次当前状态（`on` / `off`）
  - 收到 `seq:state`（如 `1734000000000:on`）或裸 `state` 时写硬件并广播
  - 收到 ping 回 pong；每 25 秒服务端主动 ping 保温
- `GET /` — 静态页面（默认读可执行文件同目录的 `index.html`）

## 为什么是 WebSocket

原先的 `fetch` 每次都要新建 TCP，老手机 Wi-Fi 丢包约 12%，SYN 一丢就触发几百毫秒到数秒的 RTO；SSE 长连接又独占一条 TCP，控制请求无法复用。WebSocket 把双向通信收进同一条连接，打开页面付一次握手成本，之后所有控制都走已建立的连接。

单条 TCP 仍可能因丢包触发重传，所以前端和客户端各开 3 条独立连接并发同一指令：单条丢包概率 12% 时三条全丢约 0.17%，服务端按 seq 去重保证只执行一次。这样仍然只用 80 一个端口。
