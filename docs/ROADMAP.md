# MiroWorld Architecture & Roadmap

## Core Design Principles
- **Same User, Separate Sessions, Exclusive Ownership**
- **Zero Custom Drivers** (No kernel drivers, no IddCx/virtual HID by default)
- **Zero Process Injection / API Hooking** (Safe for Anti-Cheat & AV/EDR)
- **Zero System File Patching** (Safe for Windows Updates; never touch `termsrv.dll`)
- **Zero Security Policy Modification**

## Tech Stack
- **C# / .NET 10 (`net10.0-windows`) / x64 / WinForms**
- Pure managed solution with explicit P/Invoke & COM Interop (`dotnet build` & `dotnet test` standalone, no MSVC/CMake/Visual Studio COMReference dependency).

## Repository Layout
```text
MiroWorld.slnx
├─ src/
│  ├─ MiroWorld.Core/          # Protocols, models, ownership state machine
│  ├─ MiroWorld.Windows/       # WTS, COM/ActiveX interop, Win32 & Pipe ACL wrappers
│  ├─ MiroWorld.Host/          # Host desktop WinForms UI, AxHost(MsTscAx), orchestration
│  └─ MiroWorld.SessionAgent/  # Child-session worker & RPC server
├─ tests/
│  └─ MiroWorld.Tests/         # xUnit unit & protocol tests
└─ docs/                       # Architecture, roadmap & manual verification checklists
```

## Milestones

### M1: Same-User Child Session Minimal Closed Loop (Current)
- WTS Child Session status detection (`WTSIsChildSessionsEnabled`, `WTSGetChildSessionId`) and on-demand UAC elevation helper for first-time `WTSEnableChildSessions(TRUE)`.
- WinForms custom `AxHost` embedding `MsTscAx` with explicit COM interop (no `COMReference`), setting `ConnectToChildSession = true` and probing `EnableFrameBufferRedirection` (graceful fallback on failure) **before** `Connect()`.
- Launch `MiroWorld.SessionAgent` inside Child Session (via RDP initial program / startup mechanism or same-user session launcher) and establish Named Pipe bidirectional RPC (ACL locked to current user SID, reject remote clients, verify real Session ID via `GetNamedPipeClientSessionId`).
- RPC commands: `Handshake` (returns PID, SessionId, UserSID), `Heartbeat`, `LaunchApp` (strict allowlist, e.g., `notepad`, `calc`).
- Host UI: default **Read-Only** mode (blocks user mouse/keyboard input to child session), explicit **Take Over / Release** toggle, **Reconnect** button, and live diagnostics panel.

**M1 Acceptance Criteria:**
- `dotnet build` and `dotnet test` pass cleanly.
- Parent & Child Session share identical User SID but have different Session IDs.
- Host launches allowlisted `notepad.exe` inside Child Session via RPC.
- Parallel typing/clicking in Host and Child Session with zero interference; Read-Only blocks input.
- 3 consecutive disconnect/reconnect cycles succeed.

### M2: Seamless Window Projection & Agent Task View
- Pure user-mode `WGC` + `D3D11/DXGI Shared Resource` + `DirectComposition` proxy windows on Host desktop (with graceful fallback encoding path).
- Custom `Agent Task View` switcher (`Ctrl+Alt+Space`).
- Two-level locking: `Application Lease` + `Input Lease`.

### M3: Application Ownership Governance & CUA Runtime
- `Application Ownership Manager` (Hot Lease + Warm Handoff for Chrome/Office/WeChat + Semantic Delegation via CDP/COM/UIA).
- `App-Scoped Shell` & standardized MCP/HTTP CUA Executor.
