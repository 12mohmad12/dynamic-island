# Engineering notes — current refinement

This note is a companion to `README.md`. The README is the user-facing source of truth for the current feature set and limitations.

## Current engineering work
- .NET 10 WPF project with dependency injection, settings persistence, and rolling Serilog logs.
- Settings are edited on a cloned model, validated, and atomically persisted so Cancel does not mutate live state.
- A centered Launchpad replaces the app-switcher role with a complete user-organized app library. The catalog auto-discovers AppsFolder entries, Start Menu shortcuts, and uninstall registry metadata; it preserves categories, ordering, folders, hidden apps, Favorites, and custom icon images.
- Spotlight indexes Start Menu shortcuts, pinned apps, and selected user folders. It supports direct paths, websites, and simple arithmetic. This is not a full-disk search engine.
- Media session selection follows the sessions exposed by Windows GSMTC.
- The compact audio visualizer captures system output through NAudio WASAPI loopback and computes seven Goertzel frequency bands from a rolling sample buffer. The endpoint peak meter is the fallback.
- Pomodoro uses an absolute end time; stopwatch uses `Stopwatch` rather than UI tick counts.
- Download monitoring observes common temporary file extensions in the default Downloads folder and reports measured size / byte rate only.
- Clipboard text and image history remains session-only to avoid silently persisting sensitive data.
- Shutdown cleanup releases timers, hotkeys, clipboard notifications, media event handlers, DWM thumbnails, NAudio capture, audio endpoints, and the tray icon.

## Known engineering gaps
- Home contains a media player and a bottom Dock combining user-pinned Favorites and currently visible desktop apps. Launchpad membership and Dock pinning are intentionally separate.
- The application is still a taskbar companion, not a complete replacement for the native Windows taskbar.
- `MainWindow` still contains substantial code-behind. A full MVVM and activity-plugin extraction is future work.
- Windows notification history / quick actions need an MSIX capability and explicit user consent; the unpackaged self-contained EXE does not provide that path.
- AI Q&A requires a configurable service or local model and protected secret storage; it is intentionally not represented as a fake feature.
- Reliable browser download progress needs browser-specific integrations. File-size observation cannot provide a true total percentage.
- External monitor brightness, complete virtual-desktop control, and reliable per-process camera / microphone attribution remain platform-dependent or unimplemented.
- GPU telemetry depends on Windows performance counters and the graphics driver.
- OCR selection currently targets the primary display; OCR language packs must be installed. Translation sends selected text to an external provider.

## Verification
- XAML and project XML can be parsed and XAML event handler names can be checked statically.
- A Release build and device-integration checks must be run on Windows 11 with the .NET 10 SDK. This editing environment has no .NET SDK or Windows desktop runtime and cannot claim a successful Windows build.


## Launchpad ordering and Home Dock polish

- The main Launchpad grid uses saved `SortOrder` as the primary order; the Favorites filter is separate and no longer overrides a user's manually arranged positions.
- Newly discovered apps are appended after existing items, preserving a previously customized layout.
- Folder tiles support drag reordering, apps can be dropped directly onto a folder, and Ctrl-drag between apps still creates a new folder.
- Home Dock favorites are displayed using their saved Launchpad sort order, followed by detected running windows.


## Quality and glass/performance pass (December 2026)

- Preferred material: documented DWM system backdrop `DWMSBT_TRANSIENTWINDOW` (Desktop Acrylic on supported Windows 11 builds). A near-black WPF tint, top specular sheen, and graduated rim are composited above it. The `GlassTint` setting changes only the authored tint, not the Windows backdrop. AccentPolicy remains a best-effort, undocumented compatibility fallback.
- Earlier experimental notes described a static Launchpad screenshot fallback. That fallback is no longer part of the current code. The current implementation prefers DWM Desktop Acrylic, tries the undocumented AccentPolicy acrylic path if DWM is unavailable, and otherwise leaves the surface clear without pretending a static screenshot is live blur.
- DWM composition changes trigger reapplication of the island backdrop. DPI change messages schedule a native pill-region refresh.
- Media timeline display extrapolates from GSMTC `LastUpdatedTime` while playback is active, and the seek range respects `StartTime`, `MinSeekTime`, and `MaxSeekTime`. Seeking still depends on the media session's support.
- Master endpoint volume notifications now drive an OSD for keyboard, hardware, and external volume changes. Endpoint replacement detaches the old callback before disposal and subscribes to the new endpoint.
- Network throughput is computed from byte deltas divided by real elapsed sample time. Adapter query failures are isolated so one unavailable interface does not discard all samples.
- Smart Shelf ZIP/extract operations run in background tasks, report byte-based progress, can be cancelled, avoid overwriting outputs, and guard against ZIP path traversal. Folder compression skips reparse points.
- The real audio spectrum uses WASAPI loopback with a 2048-sample ring and seven Goertzel bands. Capture and 60-fps UI sampling are active only while media visualization is enabled.
- Launchpad icon extraction is bounded to four concurrent jobs and uses generation/cancellation checks so stale icons cannot update a refreshed list.

### Verification boundaries

- The current build environment cannot run Windows WPF, DWM, Core Audio, GSMTC, Shell COM, WMI, or DDC/CI. Static checks can validate XML, handler names, syntax balance, and archive integrity, but cannot replace a Windows Release build and manual device tests.
- DWM Desktop Acrylic is the closest documented WPF-compatible OS material used here, not Apple's proprietary Liquid Glass renderer. AccentPolicy is not a documented API. If both backdrop paths are unavailable, the app cannot provide live blur; it logs the condition and does not substitute an opaque black surface.
- External-monitor DDC/CI brightness depends on display firmware and connection path.


## Runtime responsiveness and interaction polish

- System CPU/RAM/network sampling now runs on a worker thread with a single-flight guard, and only starts while the island is expanded. The UI controls are updated through the WPF dispatcher.
- Temporary-download directory enumeration and metadata sampling now run off the UI thread, with a single-flight guard and stale-result protection when download monitoring is disabled.
- Both the island and Launchpad have a subtle pointer-following radial specular highlight. The highlight updates only on pointer movement and fades on exit; it does not run a permanent animation loop.
- `WINDOWS_TEST_CHECKLIST.md` describes the device-level tests needed for DWM materials, monitor DPI, media seeking, audio notifications, archive safety, indexing and idle performance.
- Launchpad icon tiles use a subtle dark squircle backing and a centered hover scale; the app grid scales from seven columns on common laptop resolutions to nine on wider panels.


### DWM backdrop reliability and Dock responsiveness

- Native backdrop success is determined by `DWMWA_SYSTEMBACKDROP_TYPE`; the legacy full-frame extension is best-effort and can no longer incorrectly force an Acrylic fallback after DWM already accepted the backdrop.
- AccentPolicy's fallback tint is less opaque so it does not bury the blur under a dark overlay. AccentPolicy remains undocumented and is not the primary path.
- Home Dock window enumeration and process metadata lookup run on a worker thread. A single-flight/pending-refresh gate prevents overlapping scans and coalesces refresh requests before rendering on the WPF dispatcher.
- System CPU/RAM/GPU/network sampling is now started only when the expanded System Monitor tab is visible, avoiding needless background polling on other tabs.
- Added a thin top specular streak and a restrained lower edge reflection to the island and Launchpad. These are edge accents rather than opaque full-surface overlays, preserving more of the live Acrylic backdrop.


## Glass and overlay corrections

- The main Dynamic Island HWND is now sized to the animated pill dimensions. DWM no longer paints a large 720x560 acrylic rectangle behind a small 132x38 pill.
- The DWM system backdrop remains the primary material. The legacy frame extension was removed because the system backdrop applies behind the full HWND and the extension is unnecessary for this custom borderless window.
- Default authored tint was reduced from a dark smoke to a very light cool tint; noise overlays were reduced to subtle texture so the live desktop remains visible.
- Launchpad is kept alive and hidden after dismissal, preserving its discovered app model and asynchronous icon cache.
- Launchpad no longer auto-dismisses simply because another application takes foreground activation. It closes on Escape, the Windows-key toggle, or after launching an app. Windows secure desktops and protected/exclusive surfaces are not bypassed.


## Glass, focus and startup cache correction (December 2026)

- The Dynamic Island remains a 132–260 × 38 DIP capsule. The expanded workspace is hosted in a separate 680 × 504 DIP rounded HWND below the capsule, each with its own rounded native window region. The capsule no longer grows its own acrylic HWND into a large rectangle.
- Both surfaces use the documented DWM `DWMSBT_TRANSIENTWINDOW` Desktop Acrylic backdrop first. The app explicitly asks for the light DWM non-client treatment and layers only a low-alpha smoke tint and specular rim above the backdrop. If DWM refuses the backdrop on a supported configuration, the undocumented AccentPolicy Acrylic path is attempted. If both paths fail, the app avoids a fake opaque black fallback and logs the failure.
- Windows Transparency effects are treated as a user preference. Enable Settings → Personalization → Colors → Transparency effects for the live desktop blur. The exact Apple Liquid Glass renderer/refraction is proprietary and is not reproduced by WPF/DWM.
- Launchpad's saved catalog is considered immediately usable at startup. Its first 21-ish tiles are prepared while hidden at application-idle priority and the first 28 icons are preloaded asynchronously; the live Shell discovery refresh is de-duplicated and merged in the background. This moves first-open work out of the hotkey path. Remaining app tiles are paged as the user scrolls; this is deferred creation, not a true VirtualizingPanel.
- The Launchpad column width targets the reference's seven-column rhythm on a ~980 DIP panel and increases only on wider displays.
- Launchpad attempts a foreground activation after asserting HWND_TOPMOST. This works for ordinary desktop windows but is not a bypass for protected/secure desktops, exclusive-fullscreen surfaces, or app-enforced overlay restrictions.


### Black-surface and prewarm correction

- The expanded workspace card's authored background is now transparent at the default glass tint; its content cards provide local contrast, while DWM is responsible for the desktop blur. This removes the extra dark film that made the panel read as a black rectangle.
- Launchpad's own surface tint has been reduced to a near-clear optical coating. The material is not simulated by stacking dark rectangles.
- Folder-modal dimming is now translucent rather than near-opaque.
- Launchpad prewarm now uses `WindowInteropHelper.EnsureHandle()` without calling `Show()`. It primes the HWND and DWM backdrop without briefly showing an invisible topmost window. The saved first page can be built while the actual window remains hidden; `Present()` performs the visible fade-in.
- Windows app discovery starts concurrently with media initialization, so the app catalogue scan no longer waits for media session setup.
- A standard monitor uses exactly seven app columns, following the provided macOS Launchpad reference; eight columns are reserved for ultra-wide panels.
- Windows Transparency effects disabled is now treated as a user preference: the app does not force an undocumented blur in that state and logs the reason.
