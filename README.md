<p align="center">
  <img src="assets/miroworld-icon.png" width="88" height="88" alt="MiroWorld Icon" />
</p>

<h1 align="center">MiroWorld</h1>

<p align="center">
  <strong>MirrorWorld — Same-User Seamless Agent Workspace for Windows Computer Use Agents (CUA)</strong>
</p>

<p align="center">
  <a href="https://github.com/dys0re/MiroWorld/releases/latest">
    <img src="https://img.shields.io/github/v/release/dys0re/MiroWorld?style=flat-square&color=8ab4f8" alt="Latest Release" />
  </a>
  <img src="https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0078D6?style=flat-square" alt="Windows 10/11 x64" />
  <img src="https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square" alt=".NET 10" />
  <img src="https://img.shields.io/badge/MCP-Native%20Stdio-00D2FF?style=flat-square" alt="MCP Native Stdio" />
</p>

<p align="center">
  <img src="assets/miroworld-hero.png" width="100%" alt="MiroWorld Hero Banner" />
</p>

> **应用不动，画面流动，控制权切换。**  
> **Same User · Separate Sessions · Exclusive Ownership**

**MiroWorld**（源自 *MirrorWorld* 镜像世界）为 Windows 上的 Computer Use Agent（Codex Desktop、Claude、DeepSeek Harness 及任意 MCP Agent）提供一个与你主桌面**同一 Windows 用户身份**、但**完全独立交互会话**的镜像工作空间。

你可以在主桌面照常写代码、浏览网页、回消息，同时让 AI Agent 在同一个用户的登录态下独立操作浏览器、办公软件或任意桌面应用——**绝不抢鼠标、绝不抢键盘、绝不抢前台焦点**。

---

## 核心特性

- **同一用户，独立会话（Same-User WTS Child Session）**  
  复用你当前的 Windows 账号、登录态、凭据与文件系统，同时将 Agent 的鼠标、键盘与前台焦点完全隔离在独立的子会话中。
- **零侵入、安全合规**  
  - 零自研内核驱动  
  - 零进程注入 / API Hook  
  - 零系统文件补丁（不影响 Windows Update）  
  - 零安全策略修改（不干扰杀软与反作弊）
- **Unity 无缝多窗口投影（True Multi-HWND Satellite Projection）**  
  直接将子会话中的应用主窗口、弹出菜单与派生对话框实时无缝投射到主桌面，支持主桌面任务栏独立卡片、`Ctrl+Alt+Space` 任务视图与 `Ctrl+Alt+T` 一键接管/移交，支持宿主原生中文输入法（IME）与原生标题栏拖拽。
- **直观的控制权视觉反馈**  
  - **Agent 控制中**：青蓝紫渐变边框 + 实时同步的子会话发光虚拟光标  
  - **人工接管中**：暖琥珀珊瑚渐变边框（自动隐藏虚拟光标并释放 Agent 按键）
- **资源管理器右键「为 Agent 打开」**  
  在任意 `.exe`、`.lnk` 快捷方式或文档上右键选择 **为 Agent 打开**，自动冷启动镜像工作区并拉起目标应用（对 Edge / Chrome / Electron 等浏览器自动做跨会话 Profile 隔离）。
- **原生 MCP Server（`MiroWorld.Mcp.exe`）**  
  零额外依赖的独立 stdio MCP 服务端，内置 10 个计算机视觉与控制工具（`list_windows`、`screenshot`、`click`、`double_click`、`right_click`、`mouse_move`、`scroll`、`drag`、`type`、`key`），支持在控制台一键「复制 MCP 配置」接入 Codex Desktop 等客户端。
- **一键安装与自动更新**  
  基于 Velopack 打包，纯用户态安装至 `%LOCALAPPDATA%\MiroWorld`，运行时数据隔离在 `%LOCALAPPDATA%\MiroWorld.Data`，支持增量自动更新与安全关闭子会话。

---

## 快速开始

### 1. 安装 MiroWorld

前往 [Releases](https://github.com/dys0re/MiroWorld/releases/latest) 下载并运行 **`MiroWorld-win-Setup.exe`**（或解压便携版 `MiroWorld-win-Portable.zip`）。

> [!IMPORTANT]
> **系统要求与前置条件**：
> - **系统版本**：仅支持 **Windows 10 / 11 Pro / Education / Enterprise (x64)**（**不支持 Windows Home 家庭版**，因系统不包含完整的 Remote Desktop Services / Child Sessions 组件）。
> - **开启远程桌面 (RDP)**：使用前需在 Windows 中开启远程桌面（`设置 → 系统 → 远程桌面 → 开启远程桌面`）。
> - **启用 Child Sessions**：首次运行 MiroWorld 时，在界面点击一次「启用工作区 (UAC)」即可。

### 2. 把应用交给 Agent

1. 在 MiroWorld 控制台点击 **「注册右键菜单」**（安装版默认可随时开关）。
2. 在桌面或资源管理器中，右键任意应用快捷方式或文件 → 选择 **「为 Agent 打开」**。
3. 应用会以青蓝紫渐变边框无缝出现在主桌面上；随时可点击任务栏缩略图按钮或按 `Ctrl+Alt+T` 在 **Agent 控制** 与 **人工接管** 之间切换。

### 3. 接入 MCP Agent（如 Codex Desktop）

在 MiroWorld 主窗口点击 **「复制 MCP 配置」**，将其粘贴到你的 MCP 客户端配置中即可（以 `mcpServers` JSON 为例）：

```json
{
  "mcpServers": {
    "miroworld": {
      "command": "%LOCALAPPDATA%\\MiroWorld\\current\\MiroWorld.Mcp.exe"
    }
  }
}
```

可用 MCP 工具一览：

| 工具 | 说明 |
| --- | --- |
| `miroworld_list_windows` | 列出当前处于 Agent 控制权下的可见应用窗口 |
| `miroworld_screenshot` | 截取目标窗口画面（默认 JPEG 压缩 + `screenshot_id` 坐标锚定，支持 `png`） |
| `miroworld_click` / `double_click` / `right_click` | 基于截图坐标的精准点击 |
| `miroworld_mouse_move` | 移动 Agent 虚拟指针 |
| `miroworld_scroll` | 上/下/左/右四向滚动 |
| `miroworld_drag` | 平滑插值拖拽（人工接管时立即安全中断） |
| `miroworld_type` | Unicode 文本输入 |
| `miroworld_key` | 原子快捷键组合（如 `Ctrl+L`、`Alt+F4`、`Enter`） |

---

## 从源码构建

需要 **.NET 10 SDK**（Windows x64）：

```powershell
# 构建并运行全部单元测试（419 项）
dotnet build MiroWorld.slnx -c Debug
dotnet test MiroWorld.slnx -c Debug --no-build

# 打包 Velopack 安装程序（artifacts\releases\MiroWorld-win-Setup.exe）
dotnet tool restore
powershell -ExecutionPolicy Bypass -File scripts\pack-release.ps1 -Version 0.9.0
```

## 项目结构

```text
src/
├── MiroWorld.Core          # 状态机、RPC 协议、所有权模型
├── MiroWorld.Windows       # WTS Child Session、RDP 宿主、V5 共享内存帧通道、Win32/IME 互操作
├── MiroWorld.SessionAgent  # 运行在子会话内的无界面代理（捕获、输入事务、窗口管理）
├── MiroWorld.Host          # Material Design 3 控制台、Unity 多窗口投影、托盘、CUA/MCP 桥接与自动更新
└── MiroWorld.Mcp           # 零依赖 MCP stdio 服务端
tests/
└── MiroWorld.Tests         # 419 项单元测试覆盖协议、共享内存、输入事务、MCP 与 UI 恢复逻辑
```
