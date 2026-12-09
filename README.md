# Anonymous Chat

Desktop messenger with anonymous pairing, GOST-based message protection, and voice calls. The client is a **WPF application** (not a website). The server is a background ASP.NET Core process that clients connect to over WebSocket.

Version **0.0.1**.

## What it does

- Two users press “find a peer” and the server pairs them.
- After pairing they exchange keys and chat with encrypted, signed messages.
- Voice calls can go peer-to-peer (UDP) or be relayed through the server.

## Projects

| Project | Role |
|---|---|
| `ChatServer` | SignalR server (run this) |
| `ChatClient` | WPF desktop client for Windows |
| `ChatClient.Cross` | Shared Avalonia UI (Windows, macOS, Linux, Android) |
| `ChatClient.Cross.Desktop` | Avalonia desktop host |
| `ChatClient.Cross.Android` | Avalonia Android host (APK) |
| `ChatCore` | Protocol + SignalR session (used by Cross clients) |
| `WCF_Chat` / `ChatHost` | Previous WCF stack, kept only as reference |

## Requirements

- [.NET 9 SDK](https://dotnet.microsoft.com/download) to run the server
- .NET Framework 4.8 and a Windows machine to run the WPF client
- Visual Studio 2022 or `dotnet` CLI

## Cross-platform client (Windows, macOS, Linux, Android)

Shared protocol: `ChatCore`. UI: Avalonia (`ChatClient.Cross`).

**Requirements:** .NET 8 SDK, for Android — workload `android` (`dotnet workload install android`).

### Build everything

```powershell
.\scripts\build-cross.ps1
# или только desktop / android:
.\scripts\build-cross.ps1 -Target desktop
.\scripts\build-cross.ps1 -Target android
```

### Run

1. Start the server (listens on **port 8080** by default):

```bash
dotnet run --project ChatServer
```

2. Desktop:

```bash
dotnet run --project ChatClient.Cross.Desktop
```

Executable after build: `ChatClient.Cross.Desktop\bin\Debug\net8.0\ChatClient.Cross.Desktop.exe`

3. Android APK (install on device or emulator):

```bash
dotnet publish ChatClient.Cross.Android -c Debug -f net8.0-android -p:AndroidPackageFormat=apk
```

APK path: `ChatClient.Cross.Android\bin\Debug\net8.0-android\ru.wcfchat.client-Signed.apk` (or `publish\ru.wcfchat.client.apk`).

From Visual Studio: set **ChatClient.Cross.Android** as startup project, choose emulator, F5.

Deploy with adb (Android SDK platform-tools in PATH):

```bash
adb install -r ChatClient.Cross.Android\bin\Debug\net8.0-android\ru.wcfchat.client-Signed.apk
```

### Hub URL

Default hub address is chosen automatically:

| Platform | Default |
|----------|---------|
| Desktop | `http://localhost:8080/chat` |
| Android emulator | `http://10.0.2.2:8080/chat` |
| Phone on Wi‑Fi | set env `CHAT_HUB_URL=http://PC_LAN_IP:8080/chat` |

PowerShell before launch:

```powershell
$env:CHAT_HUB_URL = "http://192.168.1.10:8080/chat"
dotnet run --project ChatClient.Cross.Desktop
```

## How to run

### 1. Start the server

From the repository root:

```bash
dotnet run --project ChatServer
```

The hub listens at `http://localhost:8080/chat` (see `ChatServer/Properties/launchSettings.json`).  
Open `http://localhost:5000/` in a browser only to check that the process is up — the chat UI is the desktop app.

In Visual Studio: set **ChatServer** as the startup project and press F5.

### 2. Start the client

Run **ChatClient** (F5 with that project, or the built `ChatClient.exe`). Start **two** instances to talk to each other.

If the server is not running, the client shows a connection error.

Default URL is in `ChatClient/App.config`:

```xml
<add key="ChatHubUrl" value="http://localhost:8080/chat" />
```

On another machine point this to `http://SERVER_IP:8080/chat` (and open port 8080).

## Hosting

The server is a normal ASP.NET Core app: HTTP + WebSocket, no Windows / `net.tcp` required.

Docker (from the repository root):

```bash
docker build -t chat-server .
docker run -p 8080:8080 chat-server
```

Then set `ChatHubUrl` to `http://HOST:8080/chat`. Put Caddy or nginx with TLS in front for HTTPS.

Suitable hosts: Timeweb Cloud, Selectel, Hetzner, Railway (with the Dockerfile). Shared PHP hosting will not work.

## Protocol (hub `/chat`)

Client invokes: `CreateUser`, `Connect`, `Disconnect`, `RemoveUserSearch`, `SendMessage`, `SendSignedMessage`, `SendHashProtocol`, `SendHashEquals`, `SendCallRequest`, `SendCallAnswer`, `SendCallEnd`, `RelayVoice`, `SendVoiceKeys`.

Server pushes: `GetConnectionAndPublicKey`, `GetConnectionProtocol`, `CompareHMAC`, `LeftChat`, `MessageNotification`, `MessageCallBack`, `MessageCallBackSigned`, `IncomingCall`, `CallAnswered`, `CallEnded`, `ReceiveVoice`, `ReceiveVoiceKeys`.
