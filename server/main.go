package main

import (
	"context"
	"errors"
	"fmt"
	"log"
	"net"
	"net/http"
	"os"
	"os/signal"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"time"
)

// 无序列号指令的去重窗口：连发包在这个窗口内视为同一条指令。
const dedupWindow = 250 * time.Millisecond

// config 集中所有可配置项，均由环境变量注入，便于不同机型/端口部署而无需重编译。
type config struct {
	addr      string // HTTP 监听地址
	staticDir string // 静态文件目录
	torchPath string // 手电筒 sysfs 节点
	onValue   string // 开灯写入值
	offValue  string // 关灯写入值
	udpAddr   string // UDP 控制通道监听地址，空或 "-" 表示禁用
}

func loadConfig() config {
	// 默认从可执行文件所在目录读取 index.html，与开机脚本的 cwd 解耦。
	// 旧设备（如 HM2014011）的 init 环境 cwd 通常是 /，不能依赖相对路径。
	exeDir := "."
	if exe, err := os.Executable(); err == nil {
		exeDir = filepath.Dir(exe)
	}
	return config{
		addr:      envOr("WEBLIGHT_ADDR", ":80"),
		staticDir: envOr("WEBLIGHT_STATIC_DIR", exeDir),
		torchPath: envOr("WEBLIGHT_TORCH_PATH", "/sys/class/leds/flashlight/brightness"),
		onValue:   envOr("WEBLIGHT_ON_VALUE", "100"),
		offValue:  envOr("WEBLIGHT_OFF_VALUE", "0"),
		udpAddr:   envOr("WEBLIGHT_UDP_ADDR", ":9999"),
	}
}

func envOr(key, fallback string) string {
	if value, ok := os.LookupEnv(key); ok && strings.TrimSpace(value) != "" {
		return value
	}
	return fallback
}

// server 持有配置与 SSE 客户端集合，替代原来的全局变量。
type server struct {
	cfg         config
	log         *log.Logger
	mu          sync.Mutex
	subscribers map[chan string]struct{}

	// UDP 连发去重：带序列号时按序列号，否则按时间窗。
	seqMu   sync.Mutex
	maxSeq  uint64
	lastCmd string
	lastAt  time.Time
}

func newServer(cfg config, logger *log.Logger) *server {
	return &server{cfg: cfg, log: logger, subscribers: make(map[chan string]struct{})}
}

// torchOn 判断当前亮度是否代表"开"。
func (s *server) torchOn() bool {
	data, err := os.ReadFile(s.cfg.torchPath)
	if err != nil {
		s.log.Printf("读取手电筒状态失败: %v", err)
		return false
	}
	return strings.TrimSpace(string(data)) != s.cfg.offValue
}

func (s *server) status() string {
	if s.torchOn() {
		return "on"
	}
	return "off"
}

func (s *server) setTorch(state string) error {
	value := s.cfg.offValue
	if state == "on" {
		value = s.cfg.onValue
	}
	if err := os.WriteFile(s.cfg.torchPath, []byte(value), 0o644); err != nil {
		return fmt.Errorf("写入手电筒状态失败: %w", err)
	}
	return nil
}

// applyControl 是控制指令的唯一执行入口：写硬件 + 广播 SSE + 返回当前状态。
// HTTP 与 UDP 两条通道共用，保证状态机与推送行为一致。
func (s *server) applyControl(state string) (string, error) {
	if err := s.setTorch(state); err != nil {
		return "", err
	}
	// 写入后立即读回一次作为权威状态，供广播与响应复用（避免重复读 sysfs）。
	current := s.status()
	s.broadcast(current)
	return current, nil
}

func (s *server) subscribe() chan string {
	ch := make(chan string, 1)
	s.mu.Lock()
	s.subscribers[ch] = struct{}{}
	s.mu.Unlock()
	return ch
}

func (s *server) unsubscribe(ch chan string) {
	s.mu.Lock()
	delete(s.subscribers, ch)
	s.mu.Unlock()
}

func (s *server) broadcast(status string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	for ch := range s.subscribers {
		select {
		case ch <- status:
		default: // 客户端处理慢则跳过，避免阻塞控制请求
		}
	}
}

// sseHandler 保持长连接，推送状态变化。
func (s *server) sseHandler(w http.ResponseWriter, r *http.Request) {
	flusher, ok := w.(http.Flusher)
	if !ok {
		http.Error(w, "streaming unsupported", http.StatusInternalServerError)
		return
	}

	w.Header().Set("Content-Type", "text/event-stream")
	w.Header().Set("Cache-Control", "no-cache")
	w.Header().Set("Connection", "keep-alive")
	w.Header().Set("Access-Control-Allow-Origin", "*")

	ch := s.subscribe()
	defer s.unsubscribe(ch)

	fmt.Fprintf(w, "data: %s\n\n", s.status())
	flusher.Flush()

	for {
		select {
		case <-r.Context().Done():
			return
		case status := <-ch:
			fmt.Fprintf(w, "data: %s\n\n", status)
			flusher.Flush()
		}
	}
}

// controlHandler 处理 /api/control?state=on|off，无 state 时仅返回当前状态。
func (s *server) controlHandler(w http.ResponseWriter, r *http.Request) {
	w.Header().Set("Access-Control-Allow-Origin", "*")
	w.Header().Set("Cache-Control", "no-store")

	state := r.URL.Query().Get("state")
	switch state {
	case "on", "off":
		current, err := s.applyControl(state)
		if err != nil {
			s.log.Print(err)
			http.Error(w, "control failed", http.StatusInternalServerError)
			return
		}
		fmt.Fprint(w, current)
		return
	case "":
		fmt.Fprint(w, s.status())
		return
	default:
		http.Error(w, "invalid state", http.StatusBadRequest)
		return
	}
}

// udpLoop 提供低延迟控制通道。老设备的 Wi-Fi 射频休眠会让 TCP 建连的 SYN
// 频繁丢失，重传退避导致 400ms+ 延迟；UDP 无连接，实测 92% 的包 1-2ms 到达。
// 客户端对同一指令连发多次，这里用序列号去重，只执行第一次到达的包。
func (s *server) udpLoop(ctx context.Context, addr string) error {
	lc := net.ListenConfig{}
	pc, err := lc.ListenPacket(ctx, "udp", addr)
	if err != nil {
		return err
	}
	defer pc.Close()
	s.log.Printf("UDP 控制通道于 %s（连发去重）", addr)

	// 优雅关闭时唤醒阻塞的 ReadFrom。
	go func() {
		<-ctx.Done()
		pc.Close()
	}()

	buf := make([]byte, 128)
	for {
		n, _, err := pc.ReadFrom(buf)
		if err != nil {
			if ctx.Err() != nil {
				return nil
			}
			return err
		}

		// 指令格式：seq:state（seq 为递增正整数），或裸 state。
		seq, cmd := uint64(0), strings.ToLower(strings.TrimSpace(string(buf[:n])))
		if i := strings.IndexByte(cmd, ':'); i > 0 {
			if v, err := strconv.ParseUint(cmd[:i], 10, 64); err == nil {
				seq, cmd = v, strings.TrimSpace(cmd[i+1:])
			}
		}
		if cmd != "on" && cmd != "off" {
			continue
		}

		// 去重：带 seq 时丢弃重复/过期序号；否则用时间窗合并连发。
		s.seqMu.Lock()
		now := time.Now()
		duplicate := false
		if seq > 0 {
			if seq <= s.maxSeq {
				duplicate = true
			} else {
				s.maxSeq = seq
			}
		} else if cmd == s.lastCmd && now.Sub(s.lastAt) < dedupWindow {
			duplicate = true
		}
		if !duplicate {
			s.lastCmd, s.lastAt = cmd, now
		}
		s.seqMu.Unlock()
		if duplicate {
			continue
		}

		if _, err := s.applyControl(cmd); err != nil {
			s.log.Printf("UDP 控制失败: %v", err)
		}
	}
}

func (s *server) routes() http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("GET /sse", s.sseHandler)
	mux.HandleFunc("GET /api/control", s.controlHandler)
	mux.Handle("/", http.FileServer(http.Dir(s.cfg.staticDir)))
	return mux
}

func main() {
	cfg := loadConfig()
	logger := log.New(os.Stdout, "weblight: ", log.LstdFlags)
	if _, err := strconv.Atoi(cfg.onValue); err != nil {
		logger.Printf("提示: WEBLIGHT_ON_VALUE=%q 非数字，部分机型可能不生效", cfg.onValue)
	}
	srv := newServer(cfg, logger)

	httpServer := &http.Server{
		Addr:              cfg.addr,
		Handler:           srv.routes(),
		ReadHeaderTimeout: 10 * time.Second,
		// WriteTimeout 必须为 0，否则 SSE 长连接会被切断
	}

	// 优雅关闭：收到 SIGINT/SIGTERM 时给在途连接 5 秒收尾。
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	httpErr := make(chan error, 1)
	go func() {
		logger.Printf("WebLight 启动于 %s（手电筒节点 %s）", cfg.addr, cfg.torchPath)
		if err := httpServer.ListenAndServe(); err != nil && !errors.Is(err, http.ErrServerClosed) {
			httpErr <- err
		}
	}()

	udpErr := make(chan error, 1)
	if cfg.udpAddr != "" && cfg.udpAddr != "-" {
		go func() {
			if err := srv.udpLoop(ctx, cfg.udpAddr); err != nil {
				udpErr <- err
			}
		}()
	}

	select {
	case err := <-httpErr:
		logger.Fatalf("HTTP 服务异常退出: %v", err)
	case err := <-udpErr:
		logger.Fatalf("UDP 服务异常退出: %v", err)
	case <-ctx.Done():
		logger.Print("正在关闭…")
		shutdownCtx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		if err := httpServer.Shutdown(shutdownCtx); err != nil {
			logger.Printf("关闭失败: %v", err)
		}
	}
}
