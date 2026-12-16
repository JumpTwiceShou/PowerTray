## What's New

- Refactored device handling, battery reporting, and settings to remove duplicate code. The app now has 51% fewer lines of C# and XAML than v1.5.3.
- Reduced unnecessary tray icon redraws and repeated writes to the settings file.
- Redesigned Settings with collapsible device cards and color-coded battery levels. The tray menu now lists battery levels for each connected device.
- Fixed cases where custom tooltips failed to appear or got stuck in the top-left corner of the screen.
