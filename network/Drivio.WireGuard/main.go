package main

import (
	"bufio"
	"bytes"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"io"
	"os"
	"unicode/utf8"

	"golang.zx2c4.com/wireguard/conn"
	"golang.zx2c4.com/wireguard/device"
	"golang.zx2c4.com/wireguard/tun/netstack"
)

const (
	maxFrameBytes  = 512 * 1024
	maxConfigChars = 64 * 1024
)

type startRequest struct {
	Config string `json:"config"`
}

type readyMessage struct {
	Port     int    `json:"port"`
	Username string `json:"username"`
	Password string `json:"password"`
}

type errorMessage struct {
	Error string `json:"error"`
}

func main() { os.Exit(run(os.Stdin, os.Stdout)) }

func run(input io.Reader, output io.Writer) int {
	reader := bufio.NewReader(input)
	frame, err := readFrame(reader)
	if err != nil {
		writeError(output, "invalid_config")
		return 1
	}
	var request startRequest
	decoder := json.NewDecoder(bytes.NewReader(frame))
	decoder.DisallowUnknownFields()
	if !utf8.Valid(frame) || decoder.Decode(&request) != nil || decoder.Decode(new(any)) != io.EOF ||
		request.Config == "" || utf8.RuneCountInString(request.Config) > maxConfigChars {
		writeError(output, "invalid_config")
		return 1
	}
	cfg, err := parseConfig(request.Config)
	if err != nil {
		writeError(output, "invalid_config")
		return 1
	}
	if err := serveTunnel(reader, output, cfg); err != nil {
		writeError(output, "startup_failed")
		return 1
	}
	return 0
}

func readFrame(reader *bufio.Reader) ([]byte, error) {
	frame := make([]byte, 0, 4096)
	for {
		b, err := reader.ReadByte()
		if err != nil {
			return nil, err
		}
		if b == '\n' {
			return frame, nil
		}
		if len(frame) == maxFrameBytes {
			return nil, errInvalidConfig
		}
		frame = append(frame, b)
	}
}

func randomCredential() (string, error) {
	var bytes [16]byte
	if _, err := rand.Read(bytes[:]); err != nil {
		return "", err
	}
	return hex.EncodeToString(bytes[:]), nil
}

func serveTunnel(reader io.Reader, output io.Writer, cfg tunnelConfig) error {
	tunDevice, tunnelNet, err := netstack.CreateNetTUN(cfg.addresses, cfg.dnsServers, cfg.mtu)
	if err != nil {
		return err
	}
	device := device.NewDevice(tunDevice, conn.NewDefaultBind(), device.NewLogger(device.LogLevelSilent, ""))
	defer device.Close()
	if err := device.IpcSet(cfg.ipcConfig()); err != nil {
		return err
	}
	if err := device.Up(); err != nil {
		return err
	}
	username, err := randomCredential()
	if err != nil {
		return err
	}
	password, err := randomCredential()
	if err != nil {
		return err
	}
	proxy, err := startProxy(tunnelNet, username, password)
	if err != nil {
		return err
	}
	defer proxy.Close()
	if err := json.NewEncoder(output).Encode(readyMessage{Port: proxy.Port(), Username: username, Password: password}); err != nil {
		return err
	}
	// The parent owns this process. Closing its stdin closes the proxy and the in-memory tunnel.
	_, _ = io.Copy(io.Discard, reader)
	return nil
}

func writeError(output io.Writer, code string) {
	_ = json.NewEncoder(output).Encode(errorMessage{Error: code})
}
