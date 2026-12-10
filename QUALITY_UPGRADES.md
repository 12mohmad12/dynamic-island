# Quality upgrades in this build

## Material and rendering
- Native DWM Desktop Acrylic is the preferred live backdrop on supported Windows 11 builds.
- The black tint is now user-adjustable in Settings (Glass darkness).
- The central surface uses a dark gradient, a multi-stop graduated specular rim, a restrained top reflection, a subtle grain tile, and a pointer-following radial light bloom rather than multiple opaque overlays.
- A fallback desktop image is pre-blurred at reduced resolution outside WPF's effect pipeline; it is static and is used only when native/compatibility backdrops are unavailable.
- DWM composition changes reapply the backdrop; DPI changes refresh the island's native rounded region.
- System statistics and temporary-download enumeration run off the WPF dispatcher with single-flight guards; these periodic samples are reduced while the island is collapsed.

## Activity and system behavior
- Media time advances between GSMTC timeline events using the documented last-update timestamp; the seek control respects the actual seek interval.
- Master endpoint volume changes from external controls trigger the island OSD.
- Network throughput is normalized to elapsed seconds and one failing network interface no longer aborts the whole sample.
- Audio visualization uses WASAPI loopback and seven Goertzel frequency bands; capture stops when it is not required.
- Shelf compression/extraction reports real byte progress, supports cancellation, chooses non-overwriting output names, ignores reparse points during folder compression, and prevents ZIP path traversal.
- Launchpad icon reads are asynchronous, capped at four concurrent reads, and cancellation/generation-aware.

## Settings
- Added `GlassTint` (0–100, default 60), copied during settings cloning and normalized on load. Changing it updates both the island and an open Launchpad, including the AccentPolicy fallback when active.

## What is not claimed
- This is not a pixel-perfect copy of Apple's Liquid Glass. Windows Desktop Acrylic supplies a live frosted backdrop; tint, specular edges, gradients, and highlights are layered by this app.
- Static snapshot fallback is not live blur.
- Actual Windows build and hardware verification must be performed on the target PC.

## Glass fidelity and platform boundaries

- The visual recipe now layers native DWM Desktop Acrylic, a near-black translucent tint, multi-stop rim highlights, top sheen, subtle noise, and pointer-following specular light.
- This is an approximation of Liquid Glass, not Apple's native renderer: Windows Desktop Acrylic provides a live frosted backdrop, while Apple's material also describes optical reflection/refraction and fluid behavior. No pixel-level refraction shader is claimed in this WPF build.
- The documented `DWMSBT_TRANSIENTWINDOW` system backdrop is supported on Windows 11 build 22621 and later. If Windows transparency effects are disabled or DWM refuses the attribute, the app falls back to AccentPolicy where available, then to a static pre-blurred snapshot.
- A pointer-following radial specular bloom now shifts across the island and Launchpad glass surface, with a short fade when the pointer leaves. This adds dynamic lighting without a continuously running render timer.
- Launchpad icon tiles now use a restrained dark squircle backing and a fine light edge. The hover scale is centered on the icon rather than expanding from its top-left corner.
- Launchpad chooses between seven and nine columns based on usable panel width, so larger screens gain capacity without stretching the gaps between icons.


## Final responsiveness and optical-detail pass

- DWM Acrylic initialization now remains successful when the documented system-backdrop attribute succeeds even if the legacy frame-extension compatibility call is rejected.
- The undocumented AccentPolicy fallback uses a lighter alpha range, preserving more visible backdrop blur.
- Home Dock process/window enumeration is off the UI thread with a coalescing single-flight refresh gate.
- CPU/RAM/GPU/network sampling is restricted to the expanded System Monitor tab.
- Added narrow specular highlight accents to the upper and lower glass edges without adding a large opaque overlay.
