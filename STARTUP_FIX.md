# Startup diagnostic fix

The startup error dialog previously used a normal interpolated C# string split across physical lines, which caused CS1039/CS1010 and follow-on parser errors.

The dialog message is now assembled with `string.Join(Environment.NewLine, ...)`, avoiding a multiline regular string while preserving readable line breaks.

Build on Windows with the .NET 10 SDK using `build.bat`.


## Expanded dashboard owner timing

The expanded dashboard must not set `Owner = MainWindow` inside `MainWindow`'s constructor. WPF requires an owner window to have been shown previously. The owner is now assigned immediately before the dashboard is first shown, after the main island has loaded.
