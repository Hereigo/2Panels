# 2Panels

A two-panel console file manager in the style of Far Manager and Norton Commander. It runs on Windows, Linux and macOS.

## Requirements

- .NET 10 SDK
- On Linux, `gio` or `trash-put`, which Delete uses to move files to the trash

## Build and run

```sh
dotnet build
dotnet run
```

2Panels takes over the whole terminal. Press F10 to quit.

## Keys

| Key | Action |
| --- | --- |
| F2 | Rename |
| F4 | Edit file (F2 saves, Esc closes); code and Markdown are syntax-highlighted |
| Shift+F4 | New file |
| F5 / F6 | Copy / Move to the other panel |
| F7 | New folder |
| Del | Move to Recycle Bin / trash |
| Space | Count folder size |
| Shift+↑ / Shift+↓, Ctrl+A | Mark entries / mark all |
| Alt+F7 | Find |
| Alt+F1 | Change drive |
| Ctrl+→ / Ctrl+← | Open the left panel's folder in the right one / the right panel's in the left |
| Ctrl+U | Swap the two panels (folder, sort, cursor and marks) |
| Ctrl+F3 … Ctrl+F6 | Sort by name, extension, date, size |
| Ctrl+R | Reload both panels |
| F10 | Quit |
