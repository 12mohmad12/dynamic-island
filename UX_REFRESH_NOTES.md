# UX and feature refinement notes

## Product design direction
The compact state now presents one primary activity and only the small amount of system status that is useful at a glance. The expanded state is a coherent workspace with clear navigation rather than a permanently dense mini taskbar. Hover reveals more detail; the explicit pin control keeps the interface open, and Escape or the collapse control closes it.

The visual direction uses a dark translucent surface, subdued borders, consistent rounded cards, generous hit targets, and short labels. The interaction structure is informed by Apple Live Activities guidance on compact, minimal, and expanded presentations and by Microsoft Fluent guidance emphasizing calm, coherent, familiar experiences. The application uses WPF styling rather than attempting to reproduce Apple's native implementation.

## Improvements in this refinement
- Reworked the main window as a Fluent-inspired, dark translucent workspace with a single glanceable compact state and an expanded ten-section interface.
- Added clear media empty-state content and disabled transport controls when no media session is active.
- Added a filter field and refresh action to the running / pinned app switcher.
- Added an explicit pin / unpin control, Escape to collapse, and a documented global toggle hotkey.
- Replaced fixed shaped bars with WASAPI loopback capture and seven Goertzel frequency bands from a longer rolling sample buffer; endpoint peak is used as fallback if capture is unavailable.
- Reduced download-directory scanning to a two-second cadence and cached app-window enumeration so typing in the app filter does not repeatedly scan every process.
- Improved the Settings dialog's Control Center label and keyboard shortcut guidance.
- Spotlight refreshes its app / common-folder index periodically.

## Known gaps retained intentionally
Windows notification-history access needs the `userNotificationListener` package capability and user permission. The current EXE packaging does not provide that package identity/capability path. AI queries need an explicit model/provider and secret storage. Browser download percentages need browser-specific integration. These are not represented by fake buttons or fabricated data.

## Verification
XML parsing passed for App.xaml, MainWindow.xaml, SettingsWindow.xaml, project, and manifest. XAML event-handler names were checked against source methods. A Windows .NET 10 Release build and real integration tests must still be run on the user's PC; this environment cannot execute WPF or Windows Runtime APIs.

## Launchpad and Home Dock update
- Replaced the conceptual running-window app page with a centered application catalog modeled on macOS Launchpad rather than a fullscreen overlay.
- The catalog automatically merges AppsFolder, Start Menu shortcuts, and installed-program registry metadata. User layout is preserved by stable entry IDs.
- Added adaptive grid metrics targeting up to seven columns, category filters, folders, manual sorting, hide/show, and per-app custom image icons.
- Separated Launchpad membership from Dock favorites: adding an app to the library no longer pins it automatically.
- Home combines the current GSMTC media session with a bottom Dock containing user Favorites and currently visible desktop apps. Running apps show a small active indicator, can be focused, closed, or pinned.
- Shortcut icons are extracted through the Windows Shell so `.lnk`, `.url`, and `.appref-ms` entries can display their registered icons.
