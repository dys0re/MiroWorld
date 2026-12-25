# M1 本机验收清单

## 准备

- 在本地 Windows x64 交互桌面以普通权限运行，安装 .NET 10 SDK、Windows Desktop Runtime 和系统自带的 RDP ActiveX。不要从 Session 0 或管理员终端启动日常宿主。
- 在仓库根目录运行 `dotnet build`、`dotnet test`。测试包含同一会话内的 Named Pipe 环回和真实 Win32 对端验证，不会启用 Child Session、启动 Notepad 或修改系统策略。还原测试依赖需要可用的 NuGet 源或本地缓存。
- 运行 `src\MiroWorld.Host\bin\Debug\net10.0-windows\MiroWorld.Host.exe`。同一目录应有 `MiroWorld.SessionAgent.exe` 和对应运行时文件。若尚未启用 Child Session，点 **Enable Child Session (UAC)** 并确认；不支持的系统或拒绝 UAC 时检查日志，不要更改策略或系统文件。

## 闭环与输入隔离

1. 点 **Connect**，等待 `ConnectedReadOnly`。记录 Parent Session ID、Child Session ID，两者必须不同。记录 `EnableFrameBufferRedirection`：设置接受或不支持并降级均可，但必须仍能连接及显示子会话画面。
2. 点 **Start Agent / Handshake**。宿主在 `Connect()` 前已把带参数的 Agent 命令设为 RDP 初始程序；按钮探测它而不会在父会话启动 Agent。若当前 Windows 忽略了初始程序，且子会话提供桌面，点 **Take Over**，从子会话的开始菜单打开「运行」，输入日志中的完整命令，然后 **Release** 并重试握手。**Copy Agent Command** 只复制到父会话剪贴板，不会将剪贴板重定向给子会话。若既没有自动启动也没有可操作的子桌面，该机器的启动路径未通过验收。
3. 确认握手日志有 PID、版本和 `User SID matches`。点 **Heartbeat**，核对 UTC 时间和 Child Session ID。点 **Launch Notepad (RPC)**，确认窗口显示在子会话、而非父会话；记录返回的进程启动 PID（新版记事本可能把窗口转交给现有实例）。
4. 子会话记事本获取过焦点后，点 **Release**。在画面内点击、滚动、键入和按 Tab，均不得改变子 Notepad；父会话应仍可正常输入。点 **Take Over**，确认子 Notepad 可输入；再点 **Release**，确认输入被封锁、画面仍可更新。宿主的模式按钮始终可用于释放。
5. 连续三次点击 **Disconnect / Reconnect** 断开、再点击重连。每次等到 `ConnectedReadOnly`，确认计数为 1、2、3，并重新做握手和心跳。断开 RDP 不会终止同一子会话里的 Agent；若它已退出，请按第 2 步启动。
6. 最后点 **Shutdown Agent**，确认收到应答，再断开并关闭宿主。如果 Agent 是作为初始 shell 运行的，退出后 Windows 可能结束子会话，这是系统的 shell 生命周期行为。
