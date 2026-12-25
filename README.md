[![LICENSE](https://img.shields.io/github/license/okawali/Shark.svg)](./LICENSE)
[![Build Status](https://github.com/okawali/shark/workflows/Build/badge.svg)](https://github.com/okawali/Shark/actions)

# Shark
A high-performance .NET 10 proxy tunnel with pluggable transports, authenticators, and AEAD ciphers.

## Installation (choose one)
### Pre-compiled package
1. Download the pre-packaged executable zip from GitHub Releases.
1. Unzip the archive.

### dotnet tool package (local)
1. Download the packed dotnet tool `.nupkg` files from GitHub Releases.
1. `dotnet tool install shark -g --add-source <folder of nupkg files>` (or `shark-server`).

### dotnet tool package (GitHub Package Registry)
1. Add the GitHub Package Registry: `https://nuget.pkg.github.com/okawali/index.json`
1. `dotnet tool install shark -g --ignore-failed-sources` (or `shark-server`).

## How to start
### CLI

```sh
shark-server | shark -h
-c, --config=VALUE         config file path, default ./config.yml then ${appRoot}/config.yml
-h, --help                 show this message and exit
-v, --version              show version information and exit
```

When `-c` / `--config` is not passed, Shark probes `./config.yml` in the current working directory first, then falls back to `${appRoot}/config.yml`.

Print only the version number, without build metadata or starting the client or server:

```sh
shark --version
shark-server --version
```

### Security & Transport Defaults (v9)

Shark v9 uses an ephemeral ECDH (NIST P-256) + HKDF/Scrypt + mutual HMAC-SHA256 handshake with directional AEAD session encryption, authenticated headers, and anti-replay **0-RTT** support (cold-start PSK 0-RTT under `simple` auth, rotating semi-static ECDH ticket 0-RTT under `none` auth, and transparent 1-RTT fallback with full forward-secret ephemeral key upgrade):

- **Ciphers (`shark.crypto`)**: `aes-256-gcm` (default) and `chacha20-poly1305` (built-in).
- **Key Derivation (`shark.keygen`)**: `hkdf` (default, built-in HKDF-SHA256) and `scrypt` (built-in RFC 7914 Scrypt).
- **Authenticators (`shark.auth`)**: `none` (default, forward-secret unauthenticated ECDH) and `simple` (via the `Shark.SimpleAuth` plugin using Scrypt).
- **Transports (`shark.transport`)**:
  - `tcp` (default, built-in): multiplexed TCP tunnel with `TCP_NODELAY`, bounded per-stream queues, half-close (`HALF_CLOSE`), and single-buffer pooled AEAD framing.
  - `quic` (via the `Shark.Quic` plugin): native .NET 10 `System.Net.Quic` (TLS 1.3 ALPN `shark-v9`) with zero cross-flow head-of-line blocking, native per-flow bidirectional QUIC streams, and SHA-256 TLS certificate channel binding into the Shark v9 mutual handshake on Control Stream 0 (defeating active MITM even with zero-config ephemeral self-signed certificates).
    - Linux hosts require `libmsquic` (installable from `packages.microsoft.com`).

- **Local Proxy Listeners (`client`)**:
  - `socks5` (RFC 1928 TCP `CONNECT` + 64 KB `UDP ASSOCIATE`), `http` (RFC 9110/9112 `CONNECT` + plain HTTP with `Content-Length`/chunked body framing), and `mixed` (zero-copy first-byte auto-detection serving HTTP and SOCKS5 on the same port).
  - When `client.protocol` is `mixed`, all bound ports share one unified upstream Shark tunnel pool:
    - Single port (e.g. `client.port: 1080`) binds `1080` (`mixed`), `1081` (`socks5`), and `1082` (`http`) simultaneously (`port <= 65533`; `0` binds three ephemeral OS-assigned ports).
    - Array `client.port: [mixed, socks5, http]` (e.g. `[1080, 1081, 8080]`, or `[1080, ~, 8080]` to skip a slot) binds explicit ports per protocol with fail-closed validation against duplicates or invalid entries.

### Config

```yaml
pluginRoot: ${appRoot}/plugins
backlog: ~
logLevel: 2

shark:
  host: 127.0.0.1
  port: 12306
  max: 0
  # Built-in: tcp. Install the Shark.Quic plugin to use: quic
  transport: tcp
  auth: none
  keygen: hkdf
  crypto: aes-256-gcm

client:
  host: 127.0.0.1
  # Protocol: socks5 | http | mixed
  # Under mixed:
  #   port: 1080               -> binds 1080 (mixed), 1081 (socks5), 1082 (http)
  #   port: [1080, 1081, 8080] -> binds explicit [mixed, socks5, http] ports (~ skips a slot)
  port: 1080
  protocol: mixed

# Optional Shark.Quic plugin configuration (when shark.transport: quic):
quic:
  # Server: optional .pfx/.p12 or .pem certificate; omit to auto-generate an ephemeral ECDSA P-256 certificate
  certPath: ~
  # Optional separate PEM private key file (for split cert.pem + key.pem deployments)
  keyPath: ~
  # Optional password for .pfx/.p12 or encrypted PEM private key
  certPassword: ~
  # Client: optional TLS SNI override and SHA-256 certificate pin
  serverName: ~
  serverCertSha256: ~
  allowSelfSignedCert: true
```

### Plugins

Plugins are loaded once, before the client or server builds its service provider.
Set `pluginRoot` to the plugin directory; when omitted, Shark probes `${configRoot}/plugins` first, then `${appRoot}/plugins`.
Each immediate subdirectory must contain a DLL with the same name:

```text
plugins/
  Shark.SimpleAuth/
    Shark.SimpleAuth.dll
    Shark.SimpleAuth.deps.json
    ...plugin dependencies...
  Shark.Quic/
    Shark.Quic.dll
    Shark.Quic.deps.json
    ...plugin dependencies...
```

Plugin entry types implement `Shark.Plugins.IPlugin`, have a public parameterless
constructor, and register services in `Configure` (ciphers, key material derivers,
authenticators, and transports via `INamedServiceFactory<ITransport>`). The type itself
may be `internal`. Publish plugins as complete output directories, including their
dependency files.

Shark owns its loader, built on .NET's `AssemblyLoadContext` and
`AssemblyDependencyResolver`. Each plugin has its own context, with these rules:

- Shared contract and runtime assemblies (`Shark.Commons`, `Microsoft.Extensions.*.Abstractions`,
  `Microsoft.Extensions.Options`, and `System.*`) resolve from the host context; all other
  managed dependencies resolve from the plugin's `.deps.json` and plugin directory first
  (or the validated culture subdirectory for satellite assemblies) so private libraries stay isolated.
- Native dependencies use the plugin's `.deps.json`, then adjacent libraries with
  the platform's normal filename variations, then the runtime's system-library search.
- Plugins keep their private dependencies separate. They are trusted, run in the
  host process, and stay loaded until the process exits; hot reload is not supported.
- Missing plugin directories are allowed. Empty or omitted service names fall back to
  the configured defaults (`aes-256-gcm`, `hkdf`, `none`, and `tcp`), while explicitly
  configured unknown names fail closed at startup. Name matching is case-insensitive.
  Invalid assemblies and missing required dependencies still fail.

The loader does not add custom probing paths from plugin `runtimeconfig.json` or
`runtimeconfig.dev.json` files, or download missing dependencies. Deploy plugin
dependencies with the plugin instead.
