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

2Panels takes over the whole terminal. Press F10 to quit; it asks first, with "No" selected.

## Keys

The default keys, in the order the status bar shows them. Everything except Space can be rebound (see [Settings](#settings)).

| Key | Action |
| --- | --- |
| Space | Count the size of the folder under the cursor (again to recount); does nothing on a file |
| F2 | Rename; with entries marked, give all marked files one numbered name |
| F4 | Edit file (F2 saves, Esc or F10 closes); code and Markdown are syntax-highlighted |
| F5 / F6 | Copy / Move to the other panel |
| F7 | New folder |
| F9 | Open the settings file in the editor |
| F10 | Quit |
| Del | Move to Recycle Bin / trash |
| Shift+F4 | New file |
| Shift+↑ / Shift+↓ | Mark or unmark the entry and move up / down |
| Alt+F7 | Find |
| Alt+F1 | Change drive |
| Ctrl+A | Mark all |
| Ctrl+→ / Ctrl+← | Open the left panel's folder in the right one / the right panel's in the left |
| Ctrl+U | Swap the two panels (folder, sort, cursor and marks) |
| Ctrl+F3 … Ctrl+F6 | Sort by name, extension, date, size (again to reverse) |
| Ctrl+R | Reload both panels |

Fixed keys: Enter opens a folder or file, Tab switches panels, typing a name jumps to it, Ctrl+Q also quits, even from the editor.

## Settings

Key bindings live in `settings.json`, in `%APPDATA%\2Panels` on Windows and `~/.config/2Panels` (or `$XDG_CONFIG_HOME/2Panels`) on Linux and macOS. F9 opens it. The `"keys"` object maps each command to a key name such as `"F5"`, `"Ctrl+F3"`, `"Shift+Up"` or `"Alt+F7"`. Missing commands are added with their defaults; comments are allowed and kept. Changes take effect on restart. A bad or clashing key is reported at start-up. Plain Space, Enter, Tab, Esc, Backspace, letters, digits, plain arrows, Home, End, PgUp, PgDn and Ctrl+Q can't be bound.

### GNOME and Xfce

On these desktops some default keys never reach 2Panels, because the desktop or the terminal takes them first:

- Alt+F7 (Find) and Alt+F1 (Change drive): the window manager uses them (Alt+F7 moves the window, Alt+F1 opens the applications menu).
- F10 (Quit): GNOME Terminal and Xfce Terminal open their own menu. Ctrl+Q still quits, or turn the menu key off in the terminal's preferences.

Press F9 to open `settings.json` and, in its existing `"keys"` object, change those commands to free keys (edit the lines already there rather than adding a second copy), for example:

```json
"Find": "Shift+F7",
"ChangeDrive": "Shift+F1",
```

Save with F2, close with Esc, and restart 2Panels.
