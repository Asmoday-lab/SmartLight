package main

import (
	"context"
	"errors"
	"fmt"
	"log"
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

// config 集中所有可配置项，均由环境变量注入，便于不同机型/端口部署而无需重编译。
type config struct {
	addr      string // 监听地址
	staticDir string // 静态文件目录
	torchPath string // 手电筒 sysfs 节点
	onValue   string // 开灯写入值
	offValue  string // 关灯写入值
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

	switch state := r.URL.Query().Get("state"); state {
	case "on", "off":
		if err := s.setTorch(state); err != nil {
			s.log.Print(err)
			http.Error(w, "control failed", http.StatusInternalServerError)
			return
		}
		s.broadcast(s.status())
	case "":
		// 查询当前状态
	default:
		http.Error(w, "invalid state", http.StatusBadRequest)
		return
	}

	fmt.Fprint(w, s.status())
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

	// 优雅关闭：收到 SIGINT/SIGTERM 时给在途连接 5 秒收尾
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	errCh := make(chan error, 1)
	go func() {
		logger.Printf("WebLight 启动于 %s（手电筒节点 %s）", cfg.addr, cfg.torchPath)
		if err := httpServer.ListenAndServe(); err != nil && !errors.Is(err, http.ErrServerClosed) {
			errCh <- err
		}
	}()

	select {
	case err := <-errCh:
		logger.Fatalf("服务异常退出: %v", err)
	case <-ctx.Done():
		logger.Print("正在关闭…")
		shutdownCtx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		if err := httpServer.Shutdown(shutdownCtx); err != nil {
			logger.Printf("关闭失败: %v", err)
		}
	}
}
