# Centered Launchpad glass and Windows Search

## Centered Launchpad glass

Launchpad is a floating, centered panel on the monitor nearest the pointer. It is intentionally not a full-screen overlay. Its width and height are calculated from the active monitor, with desktop-friendly maximum dimensions and a responsive icon grid.

On supported Windows 11 builds, it requests the documented Desktop Acrylic system backdrop (`DWMSBT_TRANSIENTWINDOW`). If native Acrylic is unavailable or Windows transparency effects are disabled, Launchpad captures the desktop behind its panel before it appears and applies a blurred image snapshot as a fallback. The fallback is not a live blur and does not update while Launchpad is open.

## Automatic application catalog

The app grid is populated from Windows `shell:AppsFolder`, per-user/common Start Menu shortcuts, and uninstall registry entries with a usable `DisplayIcon`. The result is merged with saved user settings by stable IDs, preserving manual sort order, categories, Favorites, hidden items, folder membership, and custom icon paths.

The catalog covers apps registered with Windows. Portable executables not registered through these sources must be added manually. A **Refresh applications** action rescans the catalog after installs or removals.

## Organization and custom icons

Apps can be dragged to reorder. Ctrl-drag one app onto another to create a folder. Right-click offers category assignment, Home Dock pinning, custom icon selection/reset, folder actions, open location, and hide. Custom images are copied into `%LOCALAPPDATA%\DynamicIsland\LaunchpadIcons` and persist after moving the original image file.

## Windows Search

Launchpad search uses the Windows Search OLE DB provider (`Search.CollatorDSO.1`) to query `SystemIndex` with `CONTAINS` prefix matching. It can return files and folders within Windows Search's indexed locations. Results are combined with the app catalog and local Start Menu shortcuts. Search rows support opening a result or adding it to Launchpad.

Windows Search only returns items that Windows has indexed. To include additional drives or folders, add them under **Settings > Privacy & security > Searching Windows** or the indexed locations controls available on that Windows build.

## Home and Dock

Home shows the current Windows GSMTC media session and a Dock at the bottom. The Dock contains explicitly pinned Favorites followed by currently visible desktop apps. Adding an app to Launchpad does not automatically pin it to Dock. The Dock refreshes every four seconds while Home is expanded.

Some packaged apps are hosted by `ApplicationFrameHost`. The Dock tries to match a hosted window to the installed-app catalog by its title; if the app identity is not exposed, a generic host-process entry may appear.

## Clock

Island and Launchpad time labels use a 12-hour format (`h:mm tt`) and the system's current culture for AM/PM labels.
