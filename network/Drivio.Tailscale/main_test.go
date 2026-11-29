package main

import (
	"bufio"
	"bytes"
	"context"
	"encoding/json"
	"io"
	"net"
	"path/filepath"
	"strconv"
	"strings"
	"testing"
	"time"
)

func TestProtocolRejectsUnknownFieldsAndUntrustedSignInURLs(t *testing.T) {
	statePath := t.TempDir()
	request, err := json.Marshal(startRequest{StateDirectory: statePath, Hostname: "drivio-test"})
	if err != nil {
		t.Fatal(err)
	}
	got, err := readRequest(bufio.NewReader(bytes.NewReader(append(request, '\n'))))
	if err != nil || got.StateDirectory != filepath.Clean(statePath) || got.Hostname != "drivio-test" {
		t.Fatalf("valid request rejected: %v", err)
	}
	raw := string(request[:len(request)-1]) + `,"authKey":"test"}` + "\n"
	var output bytes.Buffer
	if code := run(strings.NewReader(raw), &output); code != 1 || output.String() != "{\"error\":\"invalid_config\"}\n" {
		t.Fatalf("unknown request field got exit %d and output %q", code, output.String())
	}
	for _, candidate := range []string{"https://login.tailscale.com/a/example", "https://controlplane.tailscale.com/a/example"} {
		if !isLoginURL(candidate) {
			t.Errorf("did not accept the official URL %q", candidate)
		}
	}
	for _, candidate := range []string{
		"http://login.tailscale.com/a/example",
		"https://login.tailscale.com.evil.test/a/example",
		"https://login.tailscale.com@evil.test/a/example",
		"https://login.tailscale.com:8443/a/example",
		"//login.tailscale.com/a/example",
	} {
		if isLoginURL(candidate) {
			t.Errorf("accepted unexpected URL %q", candidate)
		}
	}
}

func TestProxyRequiresCredentialsAndPassesTheDestinationToItsDialer(t *testing.T) {
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	read, write := io.Pipe()
	defer read.Close()
	defer write.Close()
	target := make(chan string, 1)
	done := make(chan error, 1)
	go func() {
		done <- serveProxy(ctx, json.NewEncoder(write), func(_ context.Context, network, address string) (net.Conn, error) {
			target <- network + "/" + address
			client, server := net.Pipe()
			_ = server.Close()
			return client, nil
		})
		_ = write.Close()
	}()

	var ready message
	if err := json.NewDecoder(read).Decode(&ready); err != nil {
		t.Fatal(err)
	}
	if ready.Port < 1 || ready.Username != proxyUser || len(ready.Password) != 32 {
		t.Fatal("did not obtain ephemeral loopback credentials")
	}
	dialLoopback := func() net.Conn {
		t.Helper()
		loopback := net.JoinHostPort("127.0.0.1", strconv.Itoa(ready.Port))
		conn, err := net.DialTimeout("tcp", loopback, time.Second)
		if err != nil {
			t.Fatal(err)
		}
		if err := conn.SetDeadline(time.Now().Add(2 * time.Second)); err != nil {
			t.Fatal(err)
		}
		t.Cleanup(func() { _ = conn.Close() })
		return conn
	}
	send := func(conn net.Conn, frame []byte) {
		t.Helper()
		if _, err := conn.Write(frame); err != nil {
			t.Fatal(err)
		}
	}
	receive := func(conn net.Conn, want []byte) {
		t.Helper()
		got := make([]byte, len(want))
		if _, err := io.ReadFull(conn, got); err != nil || !bytes.Equal(got, want) {
			t.Fatalf("received %v, want %v: %v", got, want, err)
		}
	}

	noAuth := dialLoopback()
	send(noAuth, []byte{5, 1, 0})
	receive(noAuth, []byte{5, 255})

	auth := dialLoopback()
	send(auth, []byte{5, 1, 2})
	receive(auth, []byte{5, 2})
	login := append([]byte{1, byte(len(ready.Username))}, ready.Username...)
	login = append(login, byte(len(ready.Password)))
	login = append(login, ready.Password...)
	send(auth, login)
	receive(auth, []byte{1, 0})
	const host = "nas.example.ts.net"
	request := append([]byte{5, 1, 0, 3, byte(len(host))}, host...)
	request = append(request, 0, 22)
	send(auth, request)
	select {
	case address := <-target:
		if address != "tcp/nas.example.ts.net:22" {
			t.Fatalf("proxy changed the destination: %q", address)
		}
	case <-time.After(2 * time.Second):
		t.Fatal("authenticated request never reached the dialer")
	}
	cancel()
	select {
	case err := <-done:
		if err != nil {
			t.Fatal(err)
		}
	case <-time.After(2 * time.Second):
		t.Fatal("proxy did not stop on cancellation")
	}
}
