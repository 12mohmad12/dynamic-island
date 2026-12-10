# Dynamic Island for Windows 11

A WPF desktop companion inspired by Apple's Dynamic Island interaction model and Windows 11 Fluent design. The compact island presents the most useful live activity; its Home page combines media playback with a small Dock, while a separate centered Launchpad provides a personal application library.

## Requirements
- Windows 11 x64.
- .NET 10 SDK to build (the published app is self-contained).
- Windows permissions and supported hardware for selected integrations.

## Build and run
1. Install the .NET 10 SDK on Windows 11.
2. Extract this project to a writable folder.
3. Run `build.bat`.
4. The script restores packages, publishes a self-contained single-file x64 app to `app\DynamicIsland.exe`, and launches it.
5. Later, run `run.bat` or launch `app\DynamicIsland.exe` directly.

## Launchpad
- Tap the Windows key by itself to open or close a centered, floating Launchpad window on the monitor nearest the pointer. It is deliberately **not fullscreen**; the panel is sized to about 75% of the active monitor width and 84% of its height, leaving visible wallpaper margins around it. The first page is prepared from the saved app catalog during startup; the native HWND is pre-created while hidden (not shown as an invisible topmost window), and newly discovered items are merged in the background. Standard displays keep a seven-column grid to match the supplied reference; only ultra-wide panels use eight columns.
- Windows 11 Desktop Acrylic is requested through the documented DWM system-backdrop API (`DWMSBT_TRANSIENTWINDOW`). A very low-opacity smoke tint, specular edge reflections and subtle grain sit above the OS blur; they do not replace it with a solid black card. If the documented DWM backdrop is unavailable, an undocumented AccentPolicy acrylic blur is attempted as a compatibility fallback. If both paths fail, the surface remains clear rather than painting a fake opaque black panel. Enable **Settings → Personalization → Colors → Transparency effects** for the live backdrop.
- Applications are discovered automatically from the Windows `shell:AppsFolder` namespace, user/common Start Menu shortcuts, and uninstall registry entries with a valid executable icon path.
- The catalog is merged with saved user layout. Refresh the catalog after installing or removing apps.
- The grid supports category filters, Favorites, Recently Added, hidden apps, drag reordering, Ctrl-drag onto an app to create a folder, drag-to-folder, folder reordering/rename/delete, and per-app custom icon images.
- Right-click an app to change its category, pin/unpin it to the Home Dock, change/reset its icon image, move it to a folder, open its location, or hide it.
- Custom icon images are copied into `%LOCALAPPDATA%\DynamicIsland\LaunchpadIcons`; moving or deleting the original downloaded image does not break the custom icon.
- Apps added to Launchpad are **not automatically pinned to the Dock**. Launchpad is the full application library; Dock Favorites are a separate curated set.
- Search queries the Windows Search `SystemIndex` for indexed files/folders and merges app catalog / shortcut matches. Search results can be opened or added to Launchpad. Items outside Windows Search's index may not appear unless added manually.
- Portable apps that are not registered in AppsFolder, Start Menu, or uninstall metadata must be added manually with **Add app** or by dragging them from File Explorer.
- Press `Esc` or click the close button to close it. The palette stays visible when it loses activation so normal applications cannot accidentally dismiss it. If the Windows-key hook is unavailable, use `Ctrl + Alt + Space`.
- Launchpad is topmost above ordinary desktop windows. Windows secure desktop, protected exam/kiosk surfaces, and exclusive-fullscreen applications can intentionally prevent overlays; the application does not try to bypass those OS/application protections.

## Home and Dock
- Home shows the current Windows Global System Media Transport Controls (GSMTC) session: title, artist, source app, album/video artwork if provided, playback controls, and a session picker when Windows exposes multiple sessions.
- Browser media is visible only when the browser/site publishes a Windows media session. Some tabs and players do not expose metadata or playback controls.
- The Dock at the bottom of Home shows Favorites the user has explicitly pinned (in the saved Launchpad order), followed by currently visible desktop apps detected through Win32 window enumeration.
- A small dot indicates a running app. Click a running icon to restore/focus its window; right-click to close the window or pin/unpin it. The running list refreshes every four seconds while Home is expanded; native window enumeration and process metadata lookup run on a worker thread so they do not block WPF input.
- Windows may host some packaged apps through `ApplicationFrameHost`; the Dock attempts to match those windows to Launchpad entries by title. If Windows does not expose enough identity information, a host-process entry may appear instead.

## Everyday island interaction
- Click or pin the pill to show the separate rounded workspace below it. The pill HWND remains capsule-sized; the dashboard uses its own rounded acrylic window so DWM cannot paint a large rectangular backdrop behind the island. Hover expansion remains optional in Settings.
- Use the pin control or `Ctrl + Shift + I` to keep the island open; press `Escape` or use the collapse control to close it.
- Right-click the island for Settings, startup behavior, mode selection, and Exit.
- Scroll over the island to adjust master output volume; hold `Shift` while scrolling to adjust supported internal-display brightness.
- Drag files onto the pill to open the Smart Shelf.

## Shortcuts
- `Windows` (tap alone): open/close Launchpad (configurable in Settings).
- `Ctrl + Alt + Space`: Launchpad fallback shortcut.
- `Ctrl + Shift + Space`: open Spotlight.
- `Alt + Shift + O`: select a screen region on the primary display for OCR and translation.
- `Ctrl + Shift + I`: pin/collapse the island.

## Interface modes and sections
The expanded island contains Home, Launchpad shortcuts, Clipboard, Search, Shelf, System, Controls, Progress, Focus, and Calendar sections. The Home page combines the player and Dock.

- **Minimal**: smallest clock/status pill.
- **Activity**: media and live activities.
- **Workspace**: Launchpad shortcuts and productivity tools.
- **Control Center**: device toggles and audio controls.

## Implemented functionality
- Windows media sessions, title/artist/artwork, playback controls, seek bar, moving timeline (position extrapolated from GSMTC's LastUpdatedTime while playing), and session selection when Windows exposes multiple sessions.
- WASAPI loopback audio spectrum visualization with Goertzel frequency bands; endpoint peak is used as a fallback if loopback capture is unavailable.
- Automatic installed-app catalog plus custom `.exe`, `.lnk`, `.url`, and ClickOnce shortcuts; persistent category/order/folder/favorite/hidden state and custom icon images.
- Home Dock with Favorites and running desktop apps, activation, close-window action, and pin/unpin support.
- Windows Search `SystemIndex` integration for indexed files/folders, plus app catalog and shortcut matches.
- Session-only clipboard history for up to five text items and three image previews. History is intentionally not persisted to disk.
- Smart Shelf with drag-in/drag-out, copy path, open, show in folder, ZIP compression/extraction with real byte-based progress and cancellation, ZIP path traversal protection, and basic PNG/JPG conversion.
- Wi-Fi/Bluetooth radio toggles where exposed by Windows and supported by the device, default microphone mute, master volume, per-app audio-session volume, and internal display brightness controls.
- CPU, RAM, network throughput in per-second KB/s or MB/s, battery percentage/charging state, and best-effort GPU engine utilization (driver dependent). Network counters tolerate individual adapter failures. Detailed CPU/RAM/network/GPU sampling runs only while the expanded System Monitor page is visible and performs potentially blocking OS queries off the UI thread.
- Pomodoro focus timer, configurable durations, stopwatch, and completion sound.
- Private ICS URL calendar feed with a limited VEVENT parser.
- OCR using Windows OCR language packs and translation using an external MyMemory service.
- Best-effort microphone/camera privacy dots using Windows capability-access registry state.
- Browser temporary-file observations from the default Downloads folder; the UI shows measured size and byte rate rather than fabricating a progress percentage.
- Dark Liquid-Glass-inspired styling with live DWM Desktop Acrylic, a graduated specular rim, thin upper/lower edge reflections, subtle grain, pointer-following light bloom, adjustable black tint, DWM composition recovery, Arabic-aware search direction, 12-hour clock labels, compact/expanded transitions, configurable hover expansion, startup option, Settings dialog, tray menu, fullscreen/presentation auto-hide, global endpoint-volume OSD, and logging.

## Important limitations
- This is a taskbar companion, not a complete replacement for the Windows taskbar. Keep the native taskbar available until all workflows are validated. The application does not terminate or forcibly manipulate Explorer.
- Automatic app discovery is based on Windows app registration, Start Menu shortcuts, and uninstall metadata. Portable executables with no registration must be added manually.
- Windows notification history/quick actions are not included in this unpackaged EXE build. `UserNotificationListener` needs an MSIX package capability and explicit user permission.
- AI Q&A is not enabled. It needs a configurable provider or local model and secure credential storage; no API key is bundled.
- Reliable browser download progress requires browser-specific integration/extensions. Current monitoring sees known temporary-file extensions in the default Downloads folder and cannot know total size or percentage.
- Full virtual-desktop management, guaranteed camera/microphone per-process attribution, DDC/CI external-monitor brightness, and complete notification actions are not implemented.
- OCR region capture currently targets the primary display. OCR accuracy depends on installed Windows language packs. Translation sends selected text to an external endpoint; do not use it for confidential content.
- GPU monitoring is best-effort and depends on the Windows performance-counter provider/driver. Some systems will report GPU unavailable. External-monitor brightness uses best-effort DDC/CI and depends on monitor firmware, cable, and driver support.
- Wi-Fi/Bluetooth controls switch the radio where exposed by the platform; they do not replace the full Windows network picker or device-pairing experience.
- Clipboard content remains in memory for this app session only, by design.
- Windows-key remapping uses a low-level keyboard hook. Win-key combinations are replayed to Windows; the hook can be disabled in Settings, and `Ctrl + Alt + Space` remains a fallback. It does not run on the secure desktop and can fail if another utility already owns a conflicting hook.
- The code-behind still contains substantial application logic. A full Activity/Plugin + MVVM extraction remains future engineering work.

## Settings and logs
- Settings: `%AppData%\DynamicIsland\settings.json`
- Custom Launchpad icons: `%LOCALAPPDATA%\DynamicIsland\LaunchpadIcons\`
- Logs: `%LOCALAPPDATA%\DynamicIsland\Logs\`

The Settings dialog controls default mode, top offset, glass darkness, hover expansion, fullscreen/presentation behavior, system stats, privacy indicators, audio meter, download monitoring, Spotlight file indexing, clipboard capture, focus duration, ICS URL, target translation language, and Windows-key Launchpad behavior.

## Verification status
The XAML/project/manifest XML and XAML event-handler references were statically checked after the Launchpad/Home Dock updates. This editing environment does not contain the .NET SDK or Windows desktop runtime, so it cannot execute a Windows Release build or validate Windows Shell COM, DWM, GSMTC, and Win32 integrations. Run `build.bat` on Windows 11 and test the features on the target machine before daily use.


Recent Launchpad refinements: app tiles follow the user's saved order (favorites do not unexpectedly jump to the top), newly detected apps append after the saved layout, folders can be reordered by drag-and-drop, and apps can be dropped directly onto folders.


## Glass quality and performance

The island and Launchpad prefer the documented DWM Desktop Acrylic system backdrop, with a dark adjustable tint, layered rim highlights, subtle grain and a pointer-following specular bloom. The exact live Acrylic backdrop requires Windows 11 build 22621 or later and Windows Transparency effects enabled. On unsupported configurations the compatibility fallback is best-effort; the final desktop-image fallback is static rather than live.

Periodic system statistics and temporary-download scans are kept off the WPF UI thread and guarded against overlapping work. See `WINDOWS_TEST_CHECKLIST.md` for the required Windows device checks.

The glass surfaces also have a pointer-following specular highlight and a subtle grain layer. These are low-cost composition layers rather than full-window WPF blur effects. Launchpad icon tiles use a restrained dark squircle, and the grid increases from seven to nine columns on wider displays.
