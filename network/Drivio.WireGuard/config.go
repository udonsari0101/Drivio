package main

import (
	"encoding/base64"
	"encoding/hex"
	"errors"
	"net"
	"net/netip"
	"strconv"
	"strings"
)

var errInvalidConfig = errors.New("invalid_config")

type peerConfig struct {
	publicKey           string
	presharedKey        string
	endpoint            string
	allowedIPs          []netip.Prefix
	persistentKeepalive int
}

type tunnelConfig struct {
	privateKey string
	addresses  []netip.Addr
	dnsServers []netip.Addr
	mtu        int
	peers      []peerConfig
}

// parseConfig accepts only the WireGuard keys used by a client tunnel. In particular, wg-quick
// hooks, routing directives, and shell commands are never passed to an interpreter.
func parseConfig(text string) (tunnelConfig, error) {
	cfg := tunnelConfig{mtu: 1420}
	section := ""
	interfaceSeen := false
	interfaceFields := make(map[string]bool)
	var peer *peerConfig
	peerFields := make(map[string]bool)
	for _, raw := range strings.Split(text, "\n") {
		line := strings.TrimSpace(strings.TrimSuffix(raw, "\r"))
		if mark := strings.IndexByte(line, '#'); mark >= 0 {
			line = strings.TrimSpace(line[:mark])
		}
		if line == "" {
			continue
		}
		if strings.ContainsRune(line, 0) {
			return tunnelConfig{}, errInvalidConfig
		}
		if strings.HasPrefix(line, "[") {
			if !strings.HasSuffix(line, "]") {
				return tunnelConfig{}, errInvalidConfig
			}
			switch strings.ToLower(strings.TrimSpace(line[1 : len(line)-1])) {
			case "interface":
				if interfaceSeen || peer != nil {
					return tunnelConfig{}, errInvalidConfig
				}
				interfaceSeen = true
				section = "interface"
			case "peer":
				if !interfaceSeen {
					return tunnelConfig{}, errInvalidConfig
				}
				cfg.peers = append(cfg.peers, peerConfig{})
				peer = &cfg.peers[len(cfg.peers)-1]
				peerFields = make(map[string]bool)
				section = "peer"
			default:
				return tunnelConfig{}, errInvalidConfig
			}
			continue
		}
		key, value, found := strings.Cut(line, "=")
		if !found || section == "" {
			return tunnelConfig{}, errInvalidConfig
		}
		key = strings.ToLower(strings.TrimSpace(key))
		value = strings.TrimSpace(value)
		if value == "" {
			return tunnelConfig{}, errInvalidConfig
		}
		fields := interfaceFields
		if section == "peer" {
			fields = peerFields
		}
		if fields[key] {
			return tunnelConfig{}, errInvalidConfig
		}
		fields[key] = true
		switch section + "." + key {
		case "interface.privatekey":
			cfg.privateKey = decodeKey(value)
			if cfg.privateKey == "" {
				return tunnelConfig{}, errInvalidConfig
			}
		case "interface.address":
			for _, item := range strings.Split(value, ",") {
				prefix, err := netip.ParsePrefix(strings.TrimSpace(item))
				if err != nil || prefix.Addr().Zone() != "" || prefix.Addr().Is4In6() {
					return tunnelConfig{}, errInvalidConfig
				}
				cfg.addresses = append(cfg.addresses, prefix.Addr())
			}
		case "interface.dns":
			for _, item := range strings.Split(value, ",") {
				addr, err := netip.ParseAddr(strings.TrimSpace(item))
				if err != nil || addr.Zone() != "" || addr.Is4In6() {
					return tunnelConfig{}, errInvalidConfig
				}
				cfg.dnsServers = append(cfg.dnsServers, addr)
			}
		case "interface.mtu":
			mtu, err := strconv.Atoi(value)
			if err != nil || mtu < 576 || mtu > 9000 {
				return tunnelConfig{}, errInvalidConfig
			}
			cfg.mtu = mtu
		case "peer.publickey":
			peer.publicKey = decodeKey(value)
			if peer.publicKey == "" {
				return tunnelConfig{}, errInvalidConfig
			}
		case "peer.presharedkey":
			peer.presharedKey = decodeKey(value)
			if peer.presharedKey == "" {
				return tunnelConfig{}, errInvalidConfig
			}
		case "peer.endpoint":
			host, portText, err := net.SplitHostPort(value)
			port, portErr := strconv.Atoi(portText)
			if err != nil || portErr != nil || port < 1 || port > 65535 || host == "" ||
				strings.ContainsAny(host, " \t\r\n/@%") {
				return tunnelConfig{}, errInvalidConfig
			}
			peer.endpoint = net.JoinHostPort(host, portText)
		case "peer.allowedips":
			for _, item := range strings.Split(value, ",") {
				prefix, err := netip.ParsePrefix(strings.TrimSpace(item))
				if err != nil || prefix.Addr().Zone() != "" || prefix.Addr().Is4In6() {
					return tunnelConfig{}, errInvalidConfig
				}
				peer.allowedIPs = append(peer.allowedIPs, prefix.Masked())
			}
		case "peer.persistentkeepalive":
			seconds, err := strconv.Atoi(value)
			if err != nil || seconds < 0 || seconds > 65535 {
				return tunnelConfig{}, errInvalidConfig
			}
			peer.persistentKeepalive = seconds
		default:
			return tunnelConfig{}, errInvalidConfig
		}
	}
	if cfg.privateKey == "" || len(cfg.addresses) == 0 || len(cfg.peers) == 0 {
		return tunnelConfig{}, errInvalidConfig
	}
	if cfg.mtu < 1280 {
		for _, addr := range cfg.addresses {
			if addr.Is6() {
				return tunnelConfig{}, errInvalidConfig
			}
		}
	}
	for _, peer := range cfg.peers {
		if peer.publicKey == "" || peer.endpoint == "" || len(peer.allowedIPs) == 0 {
			return tunnelConfig{}, errInvalidConfig
		}
	}
	return cfg, nil
}

func decodeKey(encoded string) string {
	key, err := base64.StdEncoding.DecodeString(encoded)
	if err != nil || len(key) != 32 {
		return ""
	}
	return hex.EncodeToString(key)
}

// ipcConfig is wireguard-go's UAPI format. It contains private key material and must never be logged.
func (cfg tunnelConfig) ipcConfig() string {
	var out strings.Builder
	out.WriteString("private_key=")
	out.WriteString(cfg.privateKey)
	out.WriteString("\nlisten_port=0\nreplace_peers=true\n")
	for _, peer := range cfg.peers {
		out.WriteString("public_key=")
		out.WriteString(peer.publicKey)
		out.WriteByte('\n')
		if peer.presharedKey != "" {
			out.WriteString("preshared_key=")
			out.WriteString(peer.presharedKey)
			out.WriteByte('\n')
		}
		out.WriteString("replace_allowed_ips=true\n")
		for _, prefix := range peer.allowedIPs {
			out.WriteString("allowed_ip=")
			out.WriteString(prefix.String())
			out.WriteByte('\n')
		}
		out.WriteString("endpoint=")
		out.WriteString(peer.endpoint)
		out.WriteString("\npersistent_keepalive_interval=")
		out.WriteString(strconv.Itoa(peer.persistentKeepalive))
		out.WriteByte('\n')
	}
	return out.String()
}
