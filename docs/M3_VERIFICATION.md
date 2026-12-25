# Milestone 3 (VMware Unity Mode & Local CUA) Verification Checklist

1. Build and run all 73 unit tests:
   ```powershell
   dotnet build MiroWorld.slnx -c Release --no-incremental
   dotnet test MiroWorld.slnx -c Release --no-build
   ```
2. Launch `MiroWorld.Host`:
   ```powershell
   dotnet run --project src/MiroWorld.Host/MiroWorld.Host.csproj
   ```
3. Verify P0 fixes:
   - Click **Connect** -> embedded RDP view refreshes live (because `EnableFrameBufferRedirection` defaults to `false`).
   - Auto-handshake retries up to 20s and completes automatically after fresh logon.
4. Verify P1 Unity Bidirectional Interaction:
   - Click **Launch Notepad (RPC)** -> press `Ctrl+Alt+Space` -> click **Project** on Notepad.
   - On the standalone `ProjectedWindowForm`, click **Take Over** -> click inside Notepad, type text, scroll, and resize the projected window -> verify Notepad in Child Session updates live and never steals host cursor when returned to **Agent**.
5. Verify P2 Tray Keep-Alive:
   - Click **Hide to Tray (Unity)** -> main RDP console moves off-screen without minimizing; Notepad projected window stays alive and responsive on the host desktop.
   - Double-click tray icon or press `Ctrl+Alt+Space` to restore.
6. Verify P3 Local App-Scoped HTTP CUA Executor:
   - Copy the CUA URL and Bearer Token from the diagnostics bar.
   - Call `GET /windows` without token -> `401 Unauthorized`; with token -> `200 OK` JSON list.
   - Call `GET /windows/{hwnd}/screenshot` -> `200 OK` valid PNG image.
   - Call `POST /windows/{hwnd}/action` while owned by `Agent` -> `200 OK`; switch window to `Human` (or RDP Take Over) and retry -> `409 Conflict`.
