# Windows 11 visual and behavior test checklist

## Before testing
- Windows 11 build 22621 or later is required for the documented DWM Desktop Acrylic backdrop selected by this project.
- Turn on **Settings → Personalization → Colors → Transparency effects**.
- Avoid testing over Remote Desktop, Battery Saver, or High Contrast first; Windows may suppress backdrop materials in those environments.
- Run the app as a normal user. Do not add `uiAccess` or administrator elevation just to force the overlay above other applications.

## 1. Capsule and dashboard
1. Start the app and leave it idle. The main island HWND should remain approximately 132×38 DIP.
2. Click the capsule once. The capsule should remain 260×38 DIP; the workspace appears as a separate rounded panel below it.
3. Check that the wallpaper and normal desktop windows are visible through the blurred surface. The app-owned tint is intentionally near zero by default.
4. Collapse the island. The separate workspace must disappear; no 680×504 dark rectangle should remain.
5. Open `%APPDATA%\DynamicIsland\Logs\` and inspect the log for `glass initialized`, `Applied`, `CompatibilityFallback`, HRESULT, and the Windows build.

## 2. Launchpad startup and opening latency
1. Restart Windows or sign out/in, then wait for Dynamic Island to finish loading.
2. Press the Windows key by itself. Launchpad should open centered on the monitor containing the pointer.
3. The first viewport should already contain app tiles when a saved catalogue exists; remaining tiles are created as the user scrolls.
4. Close with Escape and open it again. It should reuse the same hidden window and cached icon sources instead of reconstructing the catalogue.
5. A standard monitor should show seven columns, matching the provided macOS reference image; the panel should use about 75% of the monitor width and 84% of its height.

## 3. Normal app overlay
- Test over ordinary desktop windows (Explorer, Notepad, a normal browser window).
- Launchpad should be topmost during normal desktop usage, subject to Windows foreground activation policy.

## 4. Protected surfaces
- Do not attempt to force Launchpad over UAC secure desktop, exam/kiosk lockdown, protected content, or exclusive fullscreen surfaces.
- Windows intentionally restricts cross-process UI and secure desktops. If a learning/exam application intentionally suppresses overlays, use the app's supported windowed mode or accept that the overlay is unavailable there.

## 5. Report back
- Send one screenshot of the idle capsule and one of the expanded workspace over a colorful wallpaper.
- If the backdrop still appears opaque/black, send the glass log lines and confirm whether Transparency effects are enabled.
- If Launchpad is still slow on repeated opens, include the log section from startup through the second open.
