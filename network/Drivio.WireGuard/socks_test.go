package main

import (
	"bytes"
	"context"
	"io"
	"net"
	"strconv"
	"testing"
	"time"
)

func connect(t *testing.T, client net.Conn) {
	t.Helper()
	t.Cleanup(func() { client.Close() })
	if err := client.SetDeadline(time.Now().Add(4 * time.Second)); err != nil {
		t.Fatal(err)
	}
	for _, step := range []struct{ request, response []byte }{
		{[]byte{5, 1, 2}, []byte{5, 2}},
		{[]byte{1, 1, 'u', 1, 'p'}, []byte{1, 0}},
		{[]byte{5, 1, 0, 1, 127, 0, 0, 1, 0, 22}, []byte{5, 0, 0, 1, 0, 0, 0, 0, 0, 0}},
	} {
		if _, err := client.Write(step.request); err != nil {
			t.Fatal(err)
		}
		got := make([]byte, len(step.response))
		if _, err := io.ReadFull(client, got); err != nil || !bytes.Equal(got, step.response) {
			t.Fatalf("proxy reply = %v, want %v, error %v", got, step.response, err)
		}
	}
}

func TestSlowDialCanReplyAfterGreetingDeadline(t *testing.T) {
	client, incoming := net.Pipe()
	remote, peer := net.Pipe()
	defer peer.Close()
	proxy := &proxyServer{
		ctx: context.Background(), clients: make(map[net.Conn]net.Conn), username: "u", password: "p",
		dial: func(context.Context, string, string) (net.Conn, error) {
			// Simulate a successful connection after the initial greeting budget.
			_ = incoming.SetDeadline(time.Now().Add(-time.Second))
			return remote, nil
		},
	}
	go proxy.handle(incoming)
	connect(t, client)
}

func TestRemoteHalfCloseDoesNotTruncateClientUpload(t *testing.T) {
	listener, err := net.ListenTCP("tcp4", &net.TCPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if err != nil {
		t.Fatal(err)
	}
	defer listener.Close()
	if err := listener.SetDeadline(time.Now().Add(4 * time.Second)); err != nil {
		t.Fatal(err)
	}
	proxy, err := newProxy(func(ctx context.Context, _, _ string) (net.Conn, error) {
		return (&net.Dialer{}).DialContext(ctx, "tcp4", listener.Addr().String())
	}, "u", "p")
	if err != nil {
		t.Fatal(err)
	}
	defer proxy.Close()
	client, err := net.DialTimeout("tcp4", net.JoinHostPort("127.0.0.1", strconv.Itoa(proxy.Port())), time.Second)
	if err != nil {
		t.Fatal(err)
	}
	connect(t, client)
	peer, err := listener.AcceptTCP()
	if err != nil {
		t.Fatal(err)
	}
	defer peer.Close()
	if err := peer.SetDeadline(time.Now().Add(4 * time.Second)); err != nil {
		t.Fatal(err)
	}
	if err := peer.CloseWrite(); err != nil {
		t.Fatal(err)
	}
	if _, err := io.ReadAll(client); err != nil {
		t.Fatal(err)
	}
	payload := bytes.Repeat([]byte("after server EOF"), 8192)
	if _, err := client.Write(payload); err != nil {
		t.Fatal(err)
	}
	if err := client.(*net.TCPConn).CloseWrite(); err != nil {
		t.Fatal(err)
	}
	if got, err := io.ReadAll(peer); err != nil || !bytes.Equal(got, payload) {
		t.Fatalf("upload after remote EOF: got %d, want %d, error %v", len(got), len(payload), err)
	}
}
