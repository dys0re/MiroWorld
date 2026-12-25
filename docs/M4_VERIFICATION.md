# Milestone 4 — True Unity 验收

## Release 门槛

从仓库根目录，在允许本机回环连接的 Windows x64 环境运行：

```powershell
dotnet build MiroWorld.slnx -c Release --no-incremental
dotnet test MiroWorld.slnx -c Release --no-build
```

- [ ] 构建 0 Error、0 代码 Warning；82 项测试通过（M3：75，M4：7）。
- [ ] 仍为托管 `net10.0-windows` / x64；不含 `COMReference`、驱动、进程注入或系统补丁。

## Windows Explorer + 真实 WTS 子会话

- [ ] 在子会话打开两个不同应用，通过 `Ctrl+Alt+Space` 的双栏 Task View 投射。确认代理窗无宿主边框和工具条，在任务栏与 `Alt+Tab` 独立显示子窗口原始标题和应用图标。更改子窗口标题，确认约一个心跳周期后更新，无需重新投射。
- [ ] 悬停任务栏图标：按钮依次为接管/归还 Agent、打开 Task View、关闭投射。反复点击第一项，确认按钮提示及图标更新，Agent 有绿色任务栏进度和徽章，Human 清除进度并显示接管徽章。第二项打开或激活双栏总览；第三项关闭代理窗、停止投射但不关闭源应用。
- [ ] 用 `Ctrl+Alt+T` 操作活动投射窗；焦点不在投射窗上时操作最近激活的一扇，另一扇归属不变。Agent 窗只有最外圈 2 像素青线且不接收子会话输入，Human 窗无装饰。
- [ ] 在 Human 状态点击边缘命中区内侧、中央及右下区域，确认输入落在相应源像素，不存在标题栏补偿或黑边。验证 6 像素边缘与四个角的原生缩放，松手后源窗调整且以返回帧的实际像素尺寸显示；直接改变源窗口尺寸，也应自动同步。Agent 不绕过 M3 的缩放租约。
- [ ] 两种归属下均可用 `Alt+左键` 移动宿主代理窗而不移动或点击子窗；跨不同 DPI 的显示器后仍按源帧像素铺满客户区。
- [ ] 重启 Explorer 并确认缩略图按钮恢复；重复打开/关闭投射和切换归属，用任务管理器检查 Host / SessionAgent 的 GDI 对象数不随循环持续增长。Shell COM 不可用时仍可投射，并可通过快捷键切换归属。
