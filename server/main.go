package main

import (
	"bufio"
	"context"
	"crypto/sha1"
	"encoding/base64"
	"encoding/binary"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"net/url"
	"os"
	"os/signal"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"time"
)

const (
	wsGUID       = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
	maxFrameSize = 4096
	pingInterval = 25 * time.Second
	// 无序列号指令的去重窗口：老客户端连发时视为同一条指令。
	dedupWindow = 250 * time.Millisecond
)

// config 集中所有可配置项，均由环境变量注入，便于不同机型/端口部署而无需重编译。
type config struct {
	addr        string // HTTP 监听地址
	staticDir   string // 静态文件目录
	torchPath   string // 手电筒 sysfs 节点
	onValue     string // 开灯写入值
	offValue    string // 关灯写入值
	wsPath      string // WebSocket 端点路径
	allowOrigin string // 允许的 Origin；空表示同源，* 表示任意
}

func loadConfig() config {
	// 默认从可执行文件所在目录读取 index.html，与开机脚本的 cwd 解耦。
	// 旧设备（如 HM2014011）的 init 环境 cwd 通常是 /，不能依赖相对路径。
	exeDir := "."
	if exe, err := os.Executable(); err == nil {
		exeDir = filepath.Dir(exe)
	}
	return config{
		addr:        envOr("WEBLIGHT_ADDR", ":80"),
		staticDir:   envOr("WEBLIGHT_STATIC_DIR", exeDir),
		torchPath:   envOr("WEBLIGHT_TORCH_PATH", "/sys/class/leds/flashlight/brightness"),
		onValue:     envOr("WEBLIGHT_ON_VALUE", "100"),
		offValue:    envOr("WEBLIGHT_OFF_VALUE", "0"),
		wsPath:      envOr("WEBLIGHT_WS_PATH", "/ws"),
		allowOrigin: os.Getenv("WEBLIGHT_ALLOW_ORIGIN"),
	}
}

func envOr(key, fallback string) string {
	if value, ok := os.LookupEnv(key); ok && strings.TrimSpace(value) != "" {
		return value
	}
	return fallback
}

// wsFrame 是一条待发送的 WebSocket 帧。控制帧（ping）和文本帧共用一条通道，
// 保证同一连接上的帧按序写出、不交错。
type wsFrame struct {
	opcode  byte
	payload []byte
}

// wsClient 是一条已升级的 WebSocket 连接。
// send 带缓冲：广播与写操作解耦，避免持全局锁做阻塞 I/O。
type wsClient struct {
	conn   net.Conn
	reader *bufio.Reader
	send   chan wsFrame
	once   sync.Once
}

func (c *wsClient) close() {
	c.once.Do(func() {
		close(c.send)
		c.conn.Close()
	})
}

// writePump 串行化所有写帧，保证帧边界不被并发写破坏。
func (c *wsClient) writePump() {
	for frame := range c.send {
		if err := c.writeFrame(frame.opcode, frame.payload); err != nil {
			c.close()
			return
		}
	}
}

// writeFrame 写服务端帧。RFC 6455 要求服务端帧不掩码。
func (c *wsClient) writeFrame(opcode byte, payload []byte) error {
	var head []byte
	switch n := len(payload); {
	case n < 126:
		head = []byte{0x80 | opcode, byte(n)}
	case n < 1<<16:
		head = make([]byte, 4)
		head[0], head[1] = 0x80|opcode, 126
		binary.BigEndian.PutUint16(head[2:], uint16(n))
	default:
		head = make([]byte, 10)
		head[0], head[1] = 0x80|opcode, 127
		binary.BigEndian.PutUint64(head[2:], uint64(n))
	}
	if err := writeAll(c.conn, head); err != nil {
		return err
	}
	if len(payload) > 0 {
		return writeAll(c.conn, payload)
	}
	return nil
}

func writeAll(w io.Writer, b []byte) error {
	for len(b) > 0 {
		n, err := w.Write(b)
		if err != nil {
			return err
		}
		b = b[n:]
	}
	return nil
}

// readFrame 读取一帧并解开客户端掩码。老浏览器只会发小文本帧，
// 这里仍按规范解析 16/64 位长度，并限制单帧大小防止异常内存占用。
func readFrame(br *bufio.Reader) (fin bool, opcode byte, payload []byte, err error) {
	b1, err := br.ReadByte()
	if err != nil {
		return
	}
	b2, err := br.ReadByte()
	if err != nil {
		return
	}
	fin = b1&0x80 != 0
	opcode = b1 & 0x0F
	masked := b2&0x80 != 0
	length := int64(b2 & 0x7F)
	switch length {
	case 126:
		var ext [2]byte
		if _, err = io.ReadFull(br, ext[:]); err != nil {
			return
		}
		length = int64(binary.BigEndian.Uint16(ext[:]))
	case 127:
		var ext [8]byte
		if _, err = io.ReadFull(br, ext[:]); err != nil {
			return
		}
		length = int64(binary.BigEndian.Uint64(ext[:]))
	}
	if length < 0 || length > maxFrameSize {
		err = fmt.Errorf("websocket 帧过大: %d", length)
		return
	}
	var mask [4]byte
	if masked {
		if _, err = io.ReadFull(br, mask[:]); err != nil {
			return
		}
	}
	payload = make([]byte, length)
	if length > 0 {
		if _, err = io.ReadFull(br, payload); err != nil {
			return
		}
	}
	if masked {
		for i := range payload {
			payload[i] ^= mask[i%4]
		}
	}
	return
}

// server 持有硬件状态、配置与所有 WebSocket 客户端。
type server struct {
	cfg     config
	log     *log.Logger
	mu      sync.Mutex
	clients map[*wsClient]struct{}

	// 控制指令去重：同一 seq 只执行一次，对抗客户端多连接连发。
	seqMu   sync.Mutex
	maxSeq  uint64
	lastCmd string
	lastAt  time.Time
}

func newServer(cfg config, logger *log.Logger) *server {
	return &server{cfg: cfg, log: logger, clients: make(map[*wsClient]struct{})}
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

// applyControl 是控制指令的唯一执行入口：写硬件 + 广播所有连接 + 返回状态。
func (s *server) applyControl(state string) (string, error) {
	if err := s.setTorch(state); err != nil {
		return "", err
	}
	// 读回一次作为权威状态，避免重复读 sysfs。
	current := s.status()
	s.broadcast(current)
	return current, nil
}

func (s *server) addClient(c *wsClient) {
	s.mu.Lock()
	s.clients[c] = struct{}{}
	s.mu.Unlock()
}

func (s *server) removeClient(c *wsClient) {
	s.mu.Lock()
	delete(s.clients, c)
	s.mu.Unlock()
}

func (s *server) broadcast(state string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	frame := wsFrame{opcode: 0x1, payload: []byte(state)}
	for c := range s.clients {
		select {
		case c.send <- frame: // 客户端处理慢则跳过，不阻塞控制请求
		default:
		}
	}
}

// pingAll 定期发送 ping 帧保温：老设备 Wi-Fi 省电会因空闲断链，
// 浏览器与 ClientWebSocket 都会自动回 pong。
func (s *server) pingAll() {
	s.mu.Lock()
	defer s.mu.Unlock()
	for c := range s.clients {
		select {
		case c.send <- wsFrame{opcode: 0x9}:
		default:
		}
	}
}

// closeAll 供优雅关闭使用：Hijack 后的连接不受 http.Server.Shutdown 管理。
func (s *server) closeAll() {
	s.mu.Lock()
	clients := make([]*wsClient, 0, len(s.clients))
	for c := range s.clients {
		clients = append(clients, c)
	}
	s.mu.Unlock()
	for _, c := range clients {
		c.close()
	}
}

// originAllowed 默认只允许同源；显式配置 WEBLIGHT_ALLOW_ORIGIN 时可放开。
// C# ClientWebSocket 不带 Origin，视为可信的本地客户端。
func (s *server) originAllowed(origin, host string) bool {
	if allowed := s.cfg.allowOrigin; allowed != "" && allowed != "*" {
		return origin == allowed
	}
	u, err := url.Parse(origin)
	if err != nil {
		return false
	}
	return strings.EqualFold(u.Host, host)
}

// handleMessage 解析 seq:state 或裸 state，去重后执行控制。
// 浏览器与 C# 客户端发同一指令的多条连接共享 seq，服务端只执行一次。
func (s *server) handleMessage(msg string) {
	seq, cmd := uint64(0), strings.ToLower(strings.TrimSpace(msg))
	if i := strings.IndexByte(cmd, ':'); i > 0 {
		if v, err := strconv.ParseUint(cmd[:i], 10, 64); err == nil {
			seq, cmd = v, strings.TrimSpace(cmd[i+1:])
		}
	}
	if cmd != "on" && cmd != "off" {
		return
	}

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
		return
	}

	if _, err := s.applyControl(cmd); err != nil {
		s.log.Printf("WebSocket 控制失败: %v", err)
	}
}

// wsHandler 完成一次握手后进入双向帧循环：收指令、发状态、回 pong。
func (s *server) wsHandler(w http.ResponseWriter, r *http.Request) {
	if !strings.EqualFold(r.Header.Get("Upgrade"), "websocket") ||
		!strings.Contains(strings.ToLower(r.Header.Get("Connection")), "upgrade") {
		http.Error(w, "websocket upgrade required", http.StatusBadRequest)
		return
	}
	key := r.Header.Get("Sec-WebSocket-Key")
	if key == "" {
		http.Error(w, "missing Sec-WebSocket-Key", http.StatusBadRequest)
		return
	}
	if origin := r.Header.Get("Origin"); origin != "" && !s.originAllowed(origin, r.Host) {
		http.Error(w, "origin not allowed", http.StatusForbidden)
		return
	}

	hj, ok := w.(http.Hijacker)
	if !ok {
		http.Error(w, "hijack unsupported", http.StatusInternalServerError)
		return
	}
	conn, brw, err := hj.Hijack()
	if err != nil {
		return
	}

	sum := sha1.Sum([]byte(key + wsGUID))
	accept := base64.StdEncoding.EncodeToString(sum[:])
	if _, err := fmt.Fprintf(conn,
		"HTTP/1.1 101 Switching Protocols\r\n"+
			"Upgrade: websocket\r\n"+
			"Connection: Upgrade\r\n"+
			"Sec-WebSocket-Accept: %s\r\n\r\n", accept); err != nil {
		conn.Close()
		return
	}

	c := &wsClient{conn: conn, reader: brw.Reader, send: make(chan wsFrame, 4)}
	s.addClient(c)
	defer func() {
		s.removeClient(c)
		c.close()
	}()

	go c.writePump()
	// 连上立刻推一次当前状态，前端据此纠正乐观 UI。
	select {
	case c.send <- wsFrame{opcode: 0x1, payload: []byte(s.status())}:
	default:
	}

	var frag []byte
	for {
		fin, opcode, payload, err := readFrame(c.reader)
		if err != nil {
			return
		}
		switch opcode {
		case 0x1: // text
			if fin {
				s.handleMessage(string(payload))
				frag = nil
			} else {
				frag = append(frag[:0], payload...)
			}
		case 0x0: // continuation
			frag = append(frag, payload...)
			if fin {
				s.handleMessage(string(frag))
				frag = nil
			}
		case 0x9: // ping -> pong
			select {
			case c.send <- wsFrame{opcode: 0xA, payload: payload}:
			default:
			}
		case 0xA: // pong，忽略
		case 0x8: // close
			return
		default:
			return
		}
	}
}

func (s *server) routes() http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc(s.cfg.wsPath, s.wsHandler)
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
		// WriteTimeout 必须为 0：WebSocket 是长连接。
	}

	// 优雅关闭：收到 SIGINT/SIGTERM 时给在途连接 5 秒收尾。
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	// 保温 ping：对抗老设备 Wi-Fi 休眠断链。
	go func() {
		ticker := time.NewTicker(pingInterval)
		defer ticker.Stop()
		for {
			select {
			case <-ctx.Done():
				return
			case <-ticker.C:
				srv.pingAll()
			}
		}
	}()

	errCh := make(chan error, 1)
	go func() {
		logger.Printf("WebLight 启动于 %s，WebSocket %s（手电筒节点 %s）", cfg.addr, cfg.wsPath, cfg.torchPath)
		if err := httpServer.ListenAndServe(); err != nil && !errors.Is(err, http.ErrServerClosed) {
			errCh <- err
		}
	}()

	select {
	case err := <-errCh:
		logger.Fatalf("HTTP 服务异常退出: %v", err)
	case <-ctx.Done():
		logger.Print("正在关闭…")
		srv.closeAll() // Hijack 后的连接需主动关闭
		shutdownCtx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		if err := httpServer.Shutdown(shutdownCtx); err != nil {
			logger.Printf("关闭失败: %v", err)
		}
	}
}
