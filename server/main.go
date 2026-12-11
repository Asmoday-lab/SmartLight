package main

import (
	"fmt"
	"log"
	"net/http"
	"os"
	"strings"
	"sync"
	"time"
)

const torchPath = "/sys/class/leds/flashlight/brightness"

var (
	clients   = make(map[chan string]bool)
	clientsMu sync.Mutex
)

func getTorchStatus() string {
	data, err := os.ReadFile(torchPath)
	if err == nil && strings.TrimSpace(string(data)) != "0" {
		return "on"
	}
	return "off"
}

func setTorch(state string) {
	val := "0"
	if state == "on" {
		val = "100" // 根据你的红米1S实际情况
	}
	_ = os.WriteFile(torchPath, []byte(val), 0644)
}

func broadcastStatus() {
	status := getTorchStatus()
	clientsMu.Lock()
	for ch := range clients {
		select {
		case ch <- status:
		default:
		}
	}
	clientsMu.Unlock()
}

func sseHandler(w http.ResponseWriter, r *http.Request) {
	w.Header().Set("Content-Type", "text/event-stream")
	w.Header().Set("Cache-Control", "no-cache")
	w.Header().Set("Connection", "keep-alive")
	w.Header().Set("Access-Control-Allow-Origin", "*")

	flusher, ok := w.(http.Flusher)
	if !ok {
		http.Error(w, "Streaming unsupported!", http.StatusInternalServerError)
		return
	}

	ch := make(chan string)
	clientsMu.Lock()
	clients[ch] = true
	clientsMu.Unlock()

	defer func() {
		clientsMu.Lock()
		delete(clients, ch)
		clientsMu.Unlock()
		close(ch)
	}()

	fmt.Fprintf(w, "data: %s\n\n", getTorchStatus())
	flusher.Flush()

	for {
		select {
		case <-r.Context().Done():
			return
		case msg := <-ch:
			fmt.Fprintf(w, "data: %s\n\n", msg)
			flusher.Flush()
		}
	}
}

func controlHandler(w http.ResponseWriter, r *http.Request) {
	w.Header().Set("Access-Control-Allow-Origin", "*")
	state := r.URL.Query().Get("state")
	if state == "on" || state == "off" {
		setTorch(state)
		broadcastStatus()
	}
	fmt.Fprintf(w, getTorchStatus())
}

func main() {
	// 静态文件服务 (托管同目录下的 index.html)
	http.Handle("/", http.FileServer(http.Dir(".")))
	http.HandleFunc("/sse", sseHandler)
	http.HandleFunc("/api/control", controlHandler)

	server := &http.Server{
		Addr:         ":80", // 使用 80 端口
		ReadTimeout:  10 * time.Second,
		WriteTimeout: 0, // SSE 必须为 0
	}
	fmt.Println("WebLight Server running on port 80")
	log.Fatal(server.ListenAndServe())
}
