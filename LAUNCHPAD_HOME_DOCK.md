# Launchpad and Home Dock — implementation notes

## Launchpad

The standalone Launchpad is a centered, non-fullscreen WPF window. Its size is calculated from the monitor nearest the mouse pointer and is capped to a desktop-friendly panel size. The grid adapts to up to seven columns on ordinary desktop displays and reduces the column count on smaller panels.

The installed-app catalog is populated automatically from three Windows sources:

1. The `shell:AppsFolder` namespace (including packaged apps exposed by Windows).
2. Per-user and common Start Menu shortcuts (`.lnk`, `.url`, and `.appref-ms`).
3. Uninstall registry entries with a resolvable executable `DisplayIcon`.

The catalog is merged with user settings by a stable ID. User sort order, category, favorite state, hidden state, folder membership, and custom icon paths are preserved across refreshes. The Refresh button re-scans Windows after installing or removing applications.

Available organization actions:

- Drag an app onto another app to reorder it; Ctrl-drag onto another app to create a folder.
- Drag a folder onto another folder to reorder folders, drop an app directly onto a folder to move it, or drop a folder on the empty grid area to move it to the end.
- Right-click an app to change its category, add/remove it from Favorites, move it to a folder, hide it, or replace/reset its icon image.
- Right-click a folder to rename or delete it (deleting a folder keeps its apps).
- Drag application files or folders from Explorer onto the Launchpad, or use Add app.
- Custom icons are copied into `%LOCALAPPDATA%\DynamicIsland\LaunchpadIcons`, so they continue working when the original downloaded image is moved or deleted.

The catalog is intended for installed applications. Portable executables that are not registered with AppsFolder, Start Menu, or the uninstall registry must be added manually. Some entries may be duplicated or have generic icons depending on how their installer registers them; the user can hide or replace those entries.

## Home media and Dock

The Home page shows the active Windows Global System Media Transport Controls (GSMTC) session, including title, artist, source application, album/video artwork when provided, playback controls, and the session picker when more than one session is available.

Media metadata depends on the source app/site publishing a Windows media session. Not every browser tab or media player exposes metadata or transport controls.

The bottom Dock has two groups:

- Pinned/Favorite apps: applications the user explicitly adds to Favorites in Launchpad, or pins from the Dock context menu.
- Running desktop apps: visible top-level windows detected through Win32 enumeration. The list refreshes every four seconds while Home is expanded. Clicking a running item attempts to restore and activate its window. Right-click offers Close window and Pin to Dock.

Adding an app to Launchpad does not automatically pin it to the Dock. This keeps Launchpad useful as a full application library while keeping the Dock curated. Packaged apps hosted by `ApplicationFrameHost` are matched to catalog entries when their window title allows it; otherwise Windows may expose only the generic host process.

## Build and verification

Build on Windows with the .NET 10 SDK:

```bat
build.bat
```

This development environment can validate XAML/XML structure and source-level wiring, but cannot run WPF, Windows Shell COM, DWM, GSMTC, or Win32 window enumeration. A Windows Release build and interactive test are still required before considering the package verified.


### Latest layout refinements

- Manual `SortOrder` is authoritative in the main grid; the Favorites filter no longer forces pinned apps to jump ahead of the user's chosen positions.
- Newly discovered applications are appended after the existing saved layout instead of being inserted into its order.
- Folders can be reordered by dragging one folder tile onto another, and apps can be dropped directly onto a folder tile. Apps can still be Ctrl-dragged onto another app to create a folder.
- The Home Dock remains a separate collection: user-pinned favorites appear first, with detected open windows following them.
