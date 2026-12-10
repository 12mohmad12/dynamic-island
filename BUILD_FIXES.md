# Build fixes in this revision

- Renamed the single-session pattern variable in `MainWindow.xaml.cs` to `singleSession` to avoid colliding with the `foreach (var session ...)` variable in the same method scope.
- Changed the two calendar UI dispatches in `LoadCalendarAsync` from fire-and-forget `Dispatcher.BeginInvoke` calls to awaited `Dispatcher.InvokeAsync` calls. This avoids CS4014 and ensures calendar rendering has completed before the async method finishes.

Build on Windows with the .NET 10 SDK:

```bat
build.bat
```

This source change has been inspected in the container, but a Windows WPF build could not be run here. Please share the next build output if any errors remain.
