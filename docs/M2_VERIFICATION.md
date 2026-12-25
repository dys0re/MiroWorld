# Milestone 2 Manual Verification Checklist

1. Build and run all unit tests:
   ```powershell
   dotnet build MiroWorld.slnx --no-incremental
   dotnet test MiroWorld.slnx
   ```
2. Launch `MiroWorld.Host`:
   ```powershell
   dotnet run --project src/MiroWorld.Host/MiroWorld.Host.csproj
   ```
3. Connect to Child Session, complete `Start Agent / Handshake`, and click `Launch Notepad (RPC)`.
4. Press `Ctrl+Alt+Space` (or click `Task View`) to open `AgentTaskViewForm`:
   - Left pane lists Host desktop windows; right pane lists Child Session windows (including Notepad) with their current owner (`Agent` / `Human`).
5. Click **Project** on Notepad in the right pane:
   - A standalone `ProjectedWindowForm` opens on the Host desktop (visible in Taskbar and `Alt+Tab`) rendering live frames from Child Session via the user-ACL anonymous file-backed shared memory channel.
6. Test ownership transitions (`ApplicationLease` + `InputLease`):
   - Click **Take Over** on the projected window or Task View -> owner switches to `Human` and takes input lease; click **Release to Agent** -> returns to `Agent`.
7. Disconnect RDP and verify all projected windows close cleanly, leases are released, and temporary `.shm` files under `%LOCALAPPDATA%\MiroWorld\Frames` are cleaned up.
