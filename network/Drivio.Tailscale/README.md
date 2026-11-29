# Drivio Tailscale helper

The helper runs a userspace Tailscale node for a local Drivio profile. Drives configured for Tailscale share the node and its browser sign-in. It can connect to TCP services on the tailnet and destinations reachable through its approved subnet routers. Tailscale access rules still apply. Use a tailnet IP or MagicDNS name in the drive configuration. Tailnet DNS configuration takes precedence, with the system resolver available for names outside it.

The listener binds to `127.0.0.1` on a free port and requires a new random SOCKS5 password each time. Storage traffic uses the embedded node's TCP stack. Windows protects the node identity with the current user's DPAPI. Linux and macOS restrict the state directory to its owner. Keep the state directory private. Removing it requires Drivio to enroll a new node.

## Build

```sh
CGO_ENABLED=0 go build -mod=readonly -tags ts_omit_logtail -trimpath -ldflags '-s -w' -o Drivio.Tailscale .
go test -mod=readonly -tags ts_omit_logtail .
```

On Windows, name the binary `Drivio.Tailscale.exe`. Ship `THIRD-PARTY-LICENSES.txt` alongside it. The Logtail build tag keeps interactive sign-in URLs on the parent pipe. Tailnets that require Tailscale data-plane audit logs cannot connect through this helper.

## Parent process protocol

The parent writes one JSON line with the absolute `stateDirectory` path and an optional `hostname` (a lowercase DNS label). It keeps the pipe open while the tunnel is active and closes it to end the session. The helper emits distinct `authUrl` messages as needed, followed by `port`, `username`, and `password` in one readiness message. Failures emit a machine-readable `error` field. The parent handles opening the validated sign-in URL in the browser and must keep the protocol messages out of logs.
