package main

import (
	"bufio"
	"fmt"
	"io"
	"log"
	"net"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

// sendMaskedFrame 模拟浏览器：客户端帧必须带掩码。
func sendMaskedFrame(t *testing.T, conn net.Conn, text string) {
	t.Helper()
	payload := []byte(text)
	mask := [4]byte{0x12, 0x34, 0x56, 0x78}
	if _, err := conn.Write([]byte{0x81, 0x80 | byte(len(payload))}); err != nil {
		t.Fatal(err)
	}
	if _, err := conn.Write(mask[:]); err != nil {
		t.Fatal(err)
	}
	masked := make([]byte, len(payload))
	for i := range payload {
		masked[i] = payload[i] ^ mask[i%4]
	}
	if _, err := conn.Write(masked); err != nil {
		t.Fatal(err)
	}
}

func TestWebSocketHandshakeControlAndDedup(t *testing.T) {
	dir := t.TempDir()
	torch := filepath.Join(dir, "brightness")
	if err := os.WriteFile(torch, []byte("0"), 0o644); err != nil {
		t.Fatal(err)
	}

	cfg := config{
		addr:      ":0",
		staticDir: dir,
		torchPath: torch,
		onValue:   "100",
		offValue:  "0",
		wsPath:    "/ws",
	}
	srv := newServer(cfg, log.New(io.Discard, "", 0))
	ts := httptest.NewServer(srv.routes())
	defer ts.Close()

	host := strings.TrimPrefix(ts.URL, "http://")
	conn, err := net.Dial("tcp", host)
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close()

	// 1. 握手必须是 101，且 Sec-WebSocket-Accept 与标准值一致。
	fmt.Fprintf(conn,
		"GET /ws HTTP/1.1\r\nHost: %s\r\nUpgrade: websocket\r\n"+
			"Connection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n"+
			"Sec-WebSocket-Version: 13\r\n\r\n", host)
	reader := bufio.NewReader(conn)
	line, err := reader.ReadString('\n')
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(line, "101") {
		t.Fatalf("期望 101，实际: %s", line)
	}
	accept := ""
	for {
		line, err = reader.ReadString('\n')
		if err != nil {
			t.Fatal(err)
		}
		if line == "\r\n" {
			break
		}
		if strings.HasPrefix(line, "Sec-WebSocket-Accept:") {
			accept = strings.TrimSpace(strings.TrimPrefix(line, "Sec-WebSocket-Accept:"))
		}
	}
	if accept != "s3pPLMBiTxaQ9kYGzzhZRbK+xOo=" {
		t.Fatalf("Accept 计算错误: %q", accept)
	}

	// 2. 连上立刻推当前状态（初始 off）。
	_, op, payload, err := readFrame(reader)
	if err != nil {
		t.Fatal(err)
	}
	if op != 0x1 || string(payload) != "off" {
		t.Fatalf("初始状态错误: opcode=%d payload=%q", op, payload)
	}

	// 3. 带 seq 的指令应写硬件并广播。
	sendMaskedFrame(t, conn, "1000:on")
	_, _, payload, err = readFrame(reader)
	if err != nil {
		t.Fatal(err)
	}
	if string(payload) != "on" {
		t.Fatalf("广播状态错误: %q", payload)
	}
	data, err := os.ReadFile(torch)
	if err != nil {
		t.Fatal(err)
	}
	if strings.TrimSpace(string(data)) != "100" {
		t.Fatalf("硬件未写入: %q", data)
	}

	// 4. 同一 seq 重发应被丢弃：先把节点改回 0，再发旧 seq:off。
	if err := os.WriteFile(torch, []byte("0"), 0o644); err != nil {
		t.Fatal(err)
	}
	sendMaskedFrame(t, conn, "1000:off")
	if err := conn.SetReadDeadline(time.Now().Add(200 * time.Millisecond)); err != nil {
		t.Fatal(err)
	}
	if _, _, _, err := readFrame(reader); err == nil {
		t.Fatal("重复 seq 不应触发广播")
	}
	// 清除上一步设置的读超时，否则后续读帧会立即超时
	if err := conn.SetReadDeadline(time.Time{}); err != nil {
		t.Fatal(err)
	}
	data, err = os.ReadFile(torch)
	if err != nil {
		t.Fatal(err)
	}
	if strings.TrimSpace(string(data)) != "0" {
		t.Fatalf("重复 seq 被错误执行: %q", data)
	}

	// 5. 更大的 seq 才允许执行。
	sendMaskedFrame(t, conn, "1001:on")
	if _, _, payload, err = readFrame(reader); err != nil {
		t.Fatal(err)
	}
	if string(payload) != "on" {
		t.Fatalf("新 seq 广播错误: %q", payload)
	}
}

func TestWebSocketPingPong(t *testing.T) {
	dir := t.TempDir()
	torch := filepath.Join(dir, "brightness")
	if err := os.WriteFile(torch, []byte("0"), 0o644); err != nil {
		t.Fatal(err)
	}
	cfg := config{addr: ":0", staticDir: dir, torchPath: torch,
		onValue: "100", offValue: "0", wsPath: "/ws"}
	srv := newServer(cfg, log.New(io.Discard, "", 0))
	ts := httptest.NewServer(srv.routes())
	defer ts.Close()

	host := strings.TrimPrefix(ts.URL, "http://")
	conn, err := net.Dial("tcp", host)
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close()

	fmt.Fprintf(conn,
		"GET /ws HTTP/1.1\r\nHost: %s\r\nUpgrade: websocket\r\n"+
			"Connection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n"+
			"Sec-WebSocket-Version: 13\r\n\r\n", host)
	reader := bufio.NewReader(conn)
	if _, err := reader.ReadString('\n'); err != nil {
		t.Fatal(err)
	}
	for {
		line, err := reader.ReadString('\n')
		if err != nil {
			t.Fatal(err)
		}
		if line == "\r\n" {
			break
		}
	}
	// 消费初始状态
	if _, _, _, err := readFrame(reader); err != nil {
		t.Fatal(err)
	}

	// 客户端 ping，服务端应回 pong（opcode 0xA）。
	if _, err := conn.Write([]byte{0x89, 0x81, 0x01, 0x02, 0x03, 0x04, 0x41 ^ 0x01}); err != nil {
		t.Fatal(err)
	}
	_, op, payload, err := readFrame(reader)
	if err != nil {
		t.Fatal(err)
	}
	if op != 0xA || string(payload) != "A" {
		t.Fatalf("pong 错误: opcode=%d payload=%q", op, payload)
	}
}
