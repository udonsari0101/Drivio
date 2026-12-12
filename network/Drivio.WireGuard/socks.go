package main

import (
	"context"
	"crypto/subtle"
	"encoding/binary"
	"io"
	"net"
	"strconv"
	"strings"
	"sync"
	"time"

	"golang.zx2c4.com/wireguard/tun/netstack"
)

const (
	socksVersion = 5
	socksAuth    = 2
)

type tunnelDial func(context.Context, string, string) (net.Conn, error)

type proxyServer struct {
	listener net.Listener
	dial     tunnelDial
	username string
	password string
	ctx      context.Context
	cancel   context.CancelFunc
	mu       sync.Mutex
	clients  map[net.Conn]net.Conn
	closed   bool
	once     sync.Once
	wg       sync.WaitGroup
}

func startProxy(tunnelNet *netstack.Net, username, password string) (*proxyServer, error) {
	return newProxy(tunnelNet.DialContext, username, password)
}

func newProxy(dial tunnelDial, username, password string) (*proxyServer, error) {
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		return nil, err
	}
	ctx, cancel := context.WithCancel(context.Background())
	proxy := &proxyServer{
		listener: listener,
		dial:     dial,
		username: username,
		password: password,
		ctx:      ctx,
		cancel:   cancel,
		clients:  make(map[net.Conn]net.Conn),
	}
	proxy.wg.Add(1)
	go proxy.accept()
	return proxy, nil
}

func (proxy *proxyServer) Port() int {
	return proxy.listener.Addr().(*net.TCPAddr).Port
}

func (proxy *proxyServer) Close() {
	proxy.once.Do(func() {
		proxy.cancel()
		_ = proxy.listener.Close()
		proxy.mu.Lock()
		proxy.closed = true
		for client, remote := range proxy.clients {
			_ = client.Close()
			if remote != nil {
				_ = remote.Close()
			}
		}
		proxy.mu.Unlock()
		proxy.wg.Wait()
	})
}

func (proxy *proxyServer) accept() {
	defer proxy.wg.Done()
	limit := make(chan struct{}, 64)
	for {
		client, err := proxy.listener.Accept()
		if err != nil {
			return
		}
		select {
		case limit <- struct{}{}:
		case <-proxy.ctx.Done():
			_ = client.Close()
			return
		default:
			_ = client.Close()
			continue
		}
		proxy.wg.Add(1)
		go func() {
			defer proxy.wg.Done()
			defer func() { <-limit }()
			proxy.handle(client)
		}()
	}
}

func (proxy *proxyServer) handle(client net.Conn) {
	proxy.mu.Lock()
	if proxy.closed {
		proxy.mu.Unlock()
		_ = client.Close()
		return
	}
	proxy.clients[client] = nil
	proxy.mu.Unlock()
	defer func() {
		proxy.mu.Lock()
		remote := proxy.clients[client]
		delete(proxy.clients, client)
		proxy.mu.Unlock()
		_ = client.Close()
		if remote != nil {
			_ = remote.Close()
		}
	}()
	_ = client.SetDeadline(time.Now().Add(10 * time.Second))
	if !proxy.authenticate(client) {
		return
	}
	target, ok := readConnectRequest(client)
	if !ok {
		return
	}
	dialContext, cancel := context.WithTimeout(proxy.ctx, 30*time.Second)
	remote, err := proxy.dial(dialContext, "tcp", target)
	cancel()
	// Dialing a sleeping peer may take longer than the greeting timeout.
	// The final SOCKS reply needs its own budget on both success and failure.
	_ = client.SetWriteDeadline(time.Now().Add(10 * time.Second))
	if err != nil {
		writeReply(client, 1)
		return
	}
	proxy.mu.Lock()
	if proxy.closed {
		proxy.mu.Unlock()
		_ = remote.Close()
		return
	}
	proxy.clients[client] = remote
	proxy.mu.Unlock()
	if !writeReply(client, 0) {
		return
	}
	_ = client.SetDeadline(time.Time{})
	uploadDone := make(chan struct{})
	go func() {
		relay(remote, client)
		close(uploadDone)
	}()
	relay(client, remote)
	<-uploadDone
}

func relay(dst, src net.Conn) {
	// EOF only ends one direction. The other peer may still have a request
	// or response in flight, including after the server sends its final byte.
	_, err := io.Copy(dst, src)
	if half, ok := dst.(interface{ CloseWrite() error }); ok {
		if closeErr := half.CloseWrite(); err == nil && closeErr == nil {
			return
		}
	} else {
		_ = dst.Close()
	}
	// On I/O failure bound the reverse copy, leaving time to drain a reply
	// already in flight (e.g. a server refusing an upload).
	deadline := time.Now().Add(5 * time.Second)
	_ = dst.SetReadDeadline(deadline)
	_ = src.SetWriteDeadline(deadline)
}

func (proxy *proxyServer) authenticate(client net.Conn) bool {
	var greeting [2]byte
	if _, err := io.ReadFull(client, greeting[:]); err != nil || greeting[0] != socksVersion || greeting[1] == 0 {
		return false
	}
	methods := make([]byte, greeting[1])
	if _, err := io.ReadFull(client, methods); err != nil {
		return false
	}
	accepted := false
	for _, method := range methods {
		accepted = accepted || method == socksAuth
	}
	if !accepted {
		_, _ = client.Write([]byte{socksVersion, 0xff})
		return false
	}
	if _, err := client.Write([]byte{socksVersion, socksAuth}); err != nil {
		return false
	}
	var header [2]byte
	if _, err := io.ReadFull(client, header[:]); err != nil || header[0] != 1 || header[1] == 0 {
		return false
	}
	username := make([]byte, header[1])
	if _, err := io.ReadFull(client, username); err != nil {
		return false
	}
	var passwordLength [1]byte
	if _, err := io.ReadFull(client, passwordLength[:]); err != nil || passwordLength[0] == 0 {
		return false
	}
	password := make([]byte, passwordLength[0])
	if _, err := io.ReadFull(client, password); err != nil {
		return false
	}
	valid := subtle.ConstantTimeCompare(username, []byte(proxy.username)) == 1 &&
		subtle.ConstantTimeCompare(password, []byte(proxy.password)) == 1
	if !valid {
		_, _ = client.Write([]byte{1, 1})
		return false
	}
	_, err := client.Write([]byte{1, 0})
	return err == nil
}

func readConnectRequest(client net.Conn) (string, bool) {
	var header [4]byte
	if _, err := io.ReadFull(client, header[:]); err != nil || header[0] != socksVersion || header[2] != 0 {
		return "", false
	}
	if header[1] != 1 {
		writeReply(client, 7)
		return "", false
	}
	var host string
	switch header[3] {
	case 1:
		var address [4]byte
		if _, err := io.ReadFull(client, address[:]); err != nil {
			return "", false
		}
		host = net.IP(address[:]).String()
	case 3:
		var length [1]byte
		if _, err := io.ReadFull(client, length[:]); err != nil || length[0] == 0 {
			return "", false
		}
		name := make([]byte, length[0])
		if _, err := io.ReadFull(client, name); err != nil {
			return "", false
		}
		host = string(name)
		if strings.ContainsAny(host, "\x00\r\n\t /@%") {
			writeReply(client, 4)
			return "", false
		}
	case 4:
		var address [16]byte
		if _, err := io.ReadFull(client, address[:]); err != nil {
			return "", false
		}
		host = net.IP(address[:]).String()
	default:
		writeReply(client, 8)
		return "", false
	}
	var portBytes [2]byte
	if _, err := io.ReadFull(client, portBytes[:]); err != nil {
		return "", false
	}
	port := binary.BigEndian.Uint16(portBytes[:])
	if port == 0 {
		writeReply(client, 4)
		return "", false
	}
	return net.JoinHostPort(host, strconv.Itoa(int(port))), true
}

func writeReply(client net.Conn, status byte) bool {
	_, err := client.Write([]byte{socksVersion, status, 0, 1, 0, 0, 0, 0, 0, 0})
	return err == nil
}
