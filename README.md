# L0reVPN 0.1

C++17 / Qt 6 desktop client for Linux and Windows. Early functional UI, not a finished system VPN.

## Build on Arch / EndeavourOS

```sh
sudo pacman -S --needed base-devel cmake qt6-base
cmake -S . -B build -DCMAKE_BUILD_TYPE=Release
cmake --build build --parallel 2
./build/L0reVPN
```

## Build on Ubuntu 24.04

```sh
sudo apt update
sudo apt install build-essential cmake qt6-base-dev
cmake -S . -B build -DCMAKE_BUILD_TYPE=Release
cmake --build build --parallel 2
./build/L0reVPN
```

## Windows

Install Qt 6.4+ Widgets with its matching compiler and CMake, open a Qt developer terminal:

```powershell
cmake -S . -B build
cmake --build build --config Release
windeployqt build\Release\L0reVPN.exe
```

For a single-configuration generator the executable is in `build` instead of `build/Release`.

## Usage

1. Download sing-box from https://github.com/SagerNet/sing-box/releases for your operating system. Select the extracted executable using **Выбрать ядро**. Core is not bundled or auto-downloaded.
2. Import a VLESS link (TCP, WebSocket or gRPC; TLS / Reality), or create a profile by pasting a sing-box outbound JSON object. Supported types: VLESS, VMess, Trojan, Shadowsocks, Hysteria 2, TUIC, SOCKS and HTTP. The selected core version must support the supplied outbound fields. Templates require your real server credentials and may require additional protocol-specific fields.
3. Start the core. The UI explicitly reports process startup, not verified VPN connectivity. Read the log for configuration errors.
4. Configure the application/browser to use HTTP or SOCKS5 at `127.0.0.1:2080`. With SOCKS choose remote DNS where available. Test, for example: `curl --proxy socks5h://127.0.0.1:2080 https://api.ipify.org`.
5. Disconnect to stop the child process. Closing the app stops it too.

## Scope and limitations

- No WireGuard or AmneziaWG.
- No system TUN, kill switch, system DNS management, automatic failover, traffic counters or server provisioning yet. Other application traffic does not automatically use the proxy.
- XHTTP import is not implemented; do not use an XHTTP link with this version. A separate Xray backend is needed for Xray-specific transports.
- Hysteria 2 / TUIC require UDP and may fail on filtered networks. Adding a protocol does not guarantee circumvention.
- Profile credentials persist in QSettings **without encryption**. On Linux these normally live in `~/.config/L0reVPN/L0reVPN.conf`; on Windows in the user's registry. Treat them as secrets. Do not paste production keys into screenshots or bug reports.
- The runtime JSON is in a temporary directory with owner permissions on Unix and is deleted when the core exits. Windows inherits temporary-directory ACLs.
- No admin privileges are required for the local proxy. The core executable runs with your user privileges: only select a trusted binary.
- GUI validation covers basic structure. Protocol authentication, reachability and full outbound validation are delegated to sing-box; errors appear in the core log.
