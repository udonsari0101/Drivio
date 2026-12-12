package main

import (
	"bufio"
	"bytes"
	"context"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"net"
	"net/netip"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"time"
	"unicode/utf8"

	"github.com/gofrs/flock"
	"tailscale.com/envknob"
	"tailscale.com/feature/buildfeatures"
	"tailscale.com/ipn"
	"tailscale.com/ipn/store"
	"tailscale.com/net/socks5"
	"tailscale.com/tsnet"
	"tailscale.com/types/logger"
)

const (
	maxFrameBytes = 256 * 1024
	proxyUser     = "tsnet"
)

var (
	errInvalidRequest   = errors.New("invalid request")
	errUntrustedAuthURL = errors.New("untrusted sign-in URL")
	errNotRunning       = errors.New("Tailscale is not running")
	errRouteUnavailable = errors.New("tailnet route unavailable")
	nodeName            = regexp.MustCompile(`^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$`)
)

type startRequest struct {
	StateDirectory string `json:"stateDirectory"`
	Hostname       string `json:"hostname"`
}

type message struct {
	AuthURL  string `json:"authUrl,omitempty"`
	Port     int    `json:"port,omitempty"`
	Username string `json:"username,omitempty"`
	Password string `json:"password,omitempty"`
	Error    string `json:"error,omitempty"`
}

func main() {
	// The embedded logger can include the sign-in URL. Only builds with
	// Tailscale's Logtail feature disabled may start a node.
	if buildfeatures.HasLogTail {
		_ = json.NewEncoder(os.Stdout).Encode(message{Error: "unsafe_build"})
		os.Exit(1)
	}
	// Drivio's sign-in is interactive. Inherited automation credentials must
	// not silently enroll the node with an unrelated account.
	for _, name := range []string{
		"TS_AUTHKEY", "TS_AUTH_KEY", "TS_CLIENT_SECRET", "TS_CLIENT_ID",
		"TS_ID_TOKEN", "TS_AUDIENCE", "TSNET_FORCE_LOGIN",
	} {
		envknob.Setenv(name, "")
	}
	// Reject tailnets that require audit uploads this client cannot send.
	envknob.SetNoLogsNoSupport()
	os.Exit(run(os.Stdin, os.Stdout))
}

func run(input io.Reader, output io.Writer) int {
	reader := bufio.NewReaderSize(input, maxFrameBytes+1)
	encoder := json.NewEncoder(output)
	request, err := readRequest(reader)
	if err != nil {
		_ = encoder.Encode(message{Error: "invalid_config"})
		return 1
	}

	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	go func() {
		// Closing the parent's pipe cancels sign-in or tears down the proxy.
		_, _ = io.Copy(io.Discard, reader)
		cancel()
	}()

	if err := serve(ctx, encoder, request); err != nil && ctx.Err() == nil {
		code := "startup_failed"
		if errors.Is(err, errUntrustedAuthURL) {
			code = "invalid_auth_url"
		}
		_ = encoder.Encode(message{Error: code})
		return 1
	}
	return 0
}

func readRequest(reader *bufio.Reader) (startRequest, error) {
	var request startRequest
	frame, err := reader.ReadSlice('\n')
	if err != nil || len(frame) > maxFrameBytes || !utf8.Valid(frame) {
		return request, errInvalidRequest
	}
	decoder := json.NewDecoder(bytes.NewReader(frame))
	decoder.DisallowUnknownFields()
	if decoder.Decode(&request) != nil || decoder.Decode(new(any)) != io.EOF ||
		!filepath.IsAbs(request.StateDirectory) {
		return request, errInvalidRequest
	}
	request.StateDirectory = filepath.Clean(request.StateDirectory)
	if filepath.Dir(request.StateDirectory) == request.StateDirectory {
		return request, errInvalidRequest
	}
	if request.Hostname == "" {
		request.Hostname = "drivio"
	}
	if !nodeName.MatchString(request.Hostname) {
		return request, errInvalidRequest
	}
	return request, nil
}

func serve(ctx context.Context, output *json.Encoder, request startRequest) error {
	if err := ctx.Err(); err != nil {
		return err
	}
	if err := os.MkdirAll(request.StateDirectory, 0700); err != nil {
		return err
	}
	directory, err := os.Lstat(request.StateDirectory)
	if err != nil {
		return err
	}
	if !directory.IsDir() {
		return errInvalidRequest
	}
	if err := protectDirectory(request.StateDirectory, directory.Mode()); err != nil {
		return err
	}
	lock := flock.New(filepath.Join(request.StateDirectory, "drivio.lock"))
	defer lock.Close()
	if locked, err := lock.TryLock(); err != nil {
		return err
	} else if !locked {
		return errors.New("Tailscale state directory is in use")
	}

	statePath := filepath.Join(request.StateDirectory, "tailscaled.state")
	if existing, err := os.Lstat(statePath); err == nil && !existing.Mode().IsRegular() {
		return errInvalidRequest
	} else if err != nil && !errors.Is(err, os.ErrNotExist) {
		return err
	}
	state, err := store.NewFileStore(logger.Discard, statePath)
	if err != nil {
		return err
	}
	server := &tsnet.Server{
		Dir:        request.StateDirectory,
		Store:      protectState(state),
		Hostname:   request.Hostname,
		ControlURL: ipn.DefaultControlURL,
		UserLogf:   logger.Discard,
		Logf:       logger.Discard,
	}
	defer server.Close()
	if err := waitForRunning(ctx, server, output); err != nil {
		return err
	}
	return serveProxy(ctx, output, tailnetDial(server))
}

func waitForRunning(ctx context.Context, server *tsnet.Server, output *json.Encoder) error {
	client, err := server.LocalClient()
	if err != nil {
		return err
	}
	// Accept approved subnet routes in the embedded stack on every platform.
	// The upstream default differs between Windows, Linux, and macOS.
	_, err = client.EditPrefs(ctx, &ipn.MaskedPrefs{
		Prefs:       ipn.Prefs{RouteAll: true},
		RouteAllSet: true,
	})
	if err != nil {
		return err
	}
	watcher, err := client.WatchIPNBus(ctx, ipn.NotifyInitialState|ipn.NotifyNoPrivateKeys)
	if err != nil {
		return err
	}
	defer watcher.Close()

	seen := make(map[string]bool)
	for {
		n, err := watcher.Next()
		if err != nil {
			return err
		}
		if n.ErrMessage != nil {
			return errNotRunning
		}
		if n.BrowseToURL != nil && *n.BrowseToURL != "" && !seen[*n.BrowseToURL] {
			target := *n.BrowseToURL
			if !isLoginURL(target) {
				return errUntrustedAuthURL
			}
			seen[target] = true
			if err := output.Encode(message{AuthURL: target}); err != nil {
				return err
			}
		}
		if n.State != nil && *n.State == ipn.Running {
			ipv4, ipv6 := server.TailscaleIPs()
			if !ipv4.IsValid() && !ipv6.IsValid() {
				return errNotRunning
			}
			return nil
		}
	}
}

func isLoginURL(raw string) bool {
	if len(raw) > 8192 {
		return false
	}
	login, err := url.Parse(raw)
	return err == nil && login.Scheme == "https" && login.User == nil &&
		(login.Host == "login.tailscale.com" || login.Host == "controlplane.tailscale.com") && login.Path != ""
}

type proxyDial func(context.Context, string, string) (net.Conn, error)

func tailnetDial(server *tsnet.Server) proxyDial {
	// Server.Dial can use the system TCP stack for destinations without a
	// tailnet route. Pin the transport to this node's own TCP/IP stack.
	dialer := server.Sys().Dialer.Get()
	return func(ctx context.Context, network, address string) (net.Conn, error) {
		if network != "tcp" || dialer.UseNetstackForIP == nil || dialer.NetstackDialTCP == nil {
			return nil, errRouteUnavailable
		}
		host, service, err := net.SplitHostPort(address)
		if err != nil {
			return nil, err
		}
		port, err := strconv.ParseUint(service, 10, 16)
		if err != nil || port == 0 {
			return nil, errRouteUnavailable
		}
		addresses := []netip.Addr(nil)
		if ip, err := netip.ParseAddr(host); err == nil {
			addresses = append(addresses, ip.Unmap())
		} else {
			addresses, err = server.LookupIP(ctx, "ip", host)
			if err != nil {
				return nil, err
			}
		}
		for _, ip := range addresses {
			if !dialer.UseNetstackForIP(ip) {
				continue
			}
			conn, err := dialer.NetstackDialTCP(ctx, netip.AddrPortFrom(ip, uint16(port)))
			if err == nil {
				return conn, nil
			}
		}
		return nil, errRouteUnavailable
	}
}

// Closing the listener only stops new accepts. Tie existing sockets, including
// clients still in the greeting, to the lifetime of this helper too.
type proxyListener struct {
	*net.TCPListener
	ctx context.Context
}

func (l proxyListener) Accept() (net.Conn, error) {
	client, err := l.AcceptTCP()
	if err != nil {
		return nil, err
	}
	stop := context.AfterFunc(l.ctx, func() { _ = client.Close() })
	return &proxyClient{client, stop}, nil
}

type proxyClient struct {
	*net.TCPConn
	stop func() bool
}

func (c *proxyClient) Close() error {
	c.stop()
	return c.TCPConn.Close()
}

func serveProxy(ctx context.Context, output *json.Encoder, dial proxyDial) error {
	ctx, stop := context.WithCancel(ctx)
	defer stop()
	listener, err := net.ListenTCP("tcp4", &net.TCPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if err != nil {
		return err
	}
	defer listener.Close()
	var token [16]byte
	if _, err := rand.Read(token[:]); err != nil {
		return err
	}
	password := hex.EncodeToString(token[:])
	// socks5.Server creates a separate five-second background context. Use
	// the helper's lifetime and full DNS + connection budget instead.
	connect := func(_ context.Context, network, address string) (net.Conn, error) {
		dialCtx, cancel := context.WithTimeout(ctx, 30*time.Second)
		defer cancel()
		return dial(dialCtx, network, address)
	}
	proxy := &socks5.Server{Dialer: connect, Username: proxyUser, Password: password, Logf: logger.Discard}
	done := make(chan error, 1)
	go func() { done <- proxy.Serve(proxyListener{listener, ctx}) }()
	if err := output.Encode(message{Port: listener.Addr().(*net.TCPAddr).Port, Username: proxyUser, Password: password}); err != nil {
		return err
	}
	select {
	case <-ctx.Done():
		return nil
	case err := <-done:
		return err
	}
}
