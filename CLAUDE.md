# 2Panels

A Far/Norton-Commander-style two-panel console file manager. One C# project (`net10.0`, nullable enabled, see `2Panels.csproj`). The code is in `Program.cs`, except Edit mode's Vim keys, which are in `Vim.cs`. The code is commented in detail; this file holds only the rules and pitfalls that are easy to miss when reading it. Do not repeat here what the code or git history already shows.

## Commands

- Build: `dotnet build`
- Run: `dotnet run`. It starts a full-screen app that takes over the terminal (quit with F10) and cannot be driven from a non-interactive shell, so do not run it from the agent.
- There are no tests and no lint or format configuration.

## Verifying a change

1. `dotnet build` must finish with 0 warnings and 0 errors.
2. The app cannot be run from here, so ask the user to check the behaviour in a real terminal and say plainly that it was not run.

## Terminal.Gui is v1

- The UI uses Terminal.Gui 1.19.0, the v1 API. Most current docs and samples target v2, a breaking rewrite. Do not copy v2 code.
- The v1 names in use: `Application.Top`, `StatusBar`/`StatusItem`, `Key.CtrlMask | Key.F3`, `ListView.Source`, `ListView.OpenSelectedItem`, `MessageBox.Query` (returns the button index, `-1` on Esc).
- Write `Terminal.Gui.Attribute` in full. `Attribute` alone is ambiguous with `System.Attribute`.
- v1 draws only the 16 console colours.

## Adding a command

- A command is a local function in the top-level statements, an entry in `KeyMap.Commands` (id, default key, title, bar), and a `Command("<id>", ...)` item in the `StatusBar`. Never hard-code a key in a `StatusItem`: keys come from `KeyMap`, which the user can override in `settings.json` (see `Settings`).
- `KeyMap.Load` adds missing ids to `settings.json` but never rewrites a value already there. A bad, disallowed (`KeyMap.Allowed`) or clashing key is reported at start-up; a clash on one bar resets every key to its default.
- New local functions go above `enum SortMode`, the first type declaration (top-level statements must precede types).
- Pass `Browsing` as the command's `canExecute`, so the command is off while Edit mode is open. The editor has the focus then, and `Active()` is the panel that hosts it. Only Quit is exempt.
- `StatusBar` swallows a key that matches any of its items, even a disabled one. That is why Edit mode swaps the whole bar for its own short one (Esc Back, F2 Save, F10 Close: in Edit mode F10 closes the editor, not the app) and `ExitEditMode` puts the old items back: otherwise Del, Shift+Up or Ctrl+Left would never reach the editor.
- Space (count a folder's size; nothing on a file) is the one fixed key outside `KeyMap`: the panel list (`SpaceKeyListView`) gets it before the `StatusBar` does, so a bar item could never run it. Its bar entry is a label on the unused `Key.F13`, and `KeyMap.Allowed` refuses plain Space.
- Bind the Delete key as `Key.DeleteChar`. `Key.Delete` is code 127, which many terminals send for Backspace.
- Keep the order of the status bar: plain keys first (they fit in 80 columns), then Shift/Alt commands (fit in about 120), then Ctrl shortcuts. A narrow terminal clips the bar on the right.
- Capture `Active()` and `Passive()` before opening a dialog. They are derived from `right.HasFocus`, and a modal dialog takes the focus. Call `active.SetFocus()` when the command ends.
- A hand-built `Dialog` adds its main view before its buttons, so that view gets the focus.
- In a dialog made only of buttons and text (every `MessageBox`), a plain letter presses the button with that hotkey wherever the focus is (`ButtonKeys`, a `RootKeyEvent` hook; v1 does it only for the focused button). A dialog with a text field or list is left out, so typing there stays text.

## Panel rules

- `Panel.Load` is the only place panel state changes. Navigation, `Reload`, `ChangeDir`, `GoTo`, `SetSort` and `Swap` (Ctrl+U) all go through it. `Swap` sets sort and marks before `Load` and puts them back if it fails; it never carries counted folder sizes, since a running count reports to the panel that started it.
- `Load` reads the directory through `Panel.Read`, on a worker thread behind a modal "Reading" dialog. Do no file-system work in `Load` itself, and keep sorting there: it reads UI-thread state. `Load` returns `false` when it left the panel as it was (an error, or the user cancelled a slow read).
- Use `Panel.Selected` and `Panel.Targets` to get entries, never `items[list.SelectedItem]`. Row 0 is the `..` row when the directory has a parent, and it must never be marked, copied, moved, renamed or deleted.
- Assign a new data source to refresh a `ListView`. Only a fresh `Source` rebuilds the type-to-search index. It also resets the cursor and scroll position, so restore them (see `Refresh` in `Find`).
- Row painting must not throw. `Panel.Row` catches metadata errors and shows `<ERR>`; keep new columns inside that `try`.
- Measure names in screen columns with `Panel.Fit`, not in characters, so wide characters (CJK, emoji) do not shift the columns.

## Threading rules

- Copy, Move, Delete and Edit mode run on a worker thread through `RunInBackground`. The worker must not touch the UI. Anything it needs from the user goes through `OnUi`.
- The worker calls `Step` for each entry or chunk it handles. That is where Cancel takes effect and the progress dialog gets its text. The one exception: on Windows a file is copied through `Native.Copy`, which also checks Cancel inside a large file. Do not replace it with `File.Copy`. On every platform a file copy goes through `CopyThroughTemp` (a temp file beside the destination, renamed over it at the end), so a cancelled or failed copy never harms the file being overwritten; a move on one drive is a rename (`Native.Rename` on Windows, which never copies).
- Do not reload the panels while the worker is running. Marks are removed on the UI thread after it finishes.
- In `Find`, the search thread only appends to `found` under `lock (found)`. Everything else there is UI-thread only.
- `Panel.Busy` is true while `RunInBackground` runs. Code that can fire meanwhile (a finished folder count) must not reload a panel then.
- `Panel.dirSizes` is UI-thread only. It is replaced, not cleared, when the directory changes, so a late count lands in the discarded dictionary.
- `Application.RequestStop` closes whatever dialog is on top, even when given another one. A timer that closes its own dialog must first check `Application.Current == dialog` (see `Panel.Read`).

## Decisions to keep

- Quitting (F10, Ctrl+Q) asks "Quit 2Panels?" first, opening on "No", in `top.Closing`, which every way out goes through; unsaved Edit mode changes are asked about after that.
- Delete (Del) sends entries to the Recycle Bin and its confirmation opens on "Yes" (it can be undone from the bin). Outside Windows, `Trash` runs the desktop's tool (`gio trash` or `trash-put` on Linux, Finder on macOS) and fails when there is none; it never falls back to deleting for good.
- Erase (Shift+Del) is the only permanent deletion. Its confirmation is a red `ErrorQuery` that opens on "No". `Erase` walks the tree itself (not `Directory.Delete(recursive)`) so that Cancel works per entry, a link or junction is removed without touching its target, and outside Windows a folder that is a mount point (`MountPoints`) is refused rather than emptied. Keep these rules.
- On the curses driver ncurses gives Delete with a modifier codes Terminal.Gui does not know (Shift+Del arrived as an unknown key). `CursesKeys.Fix` unbinds those sequences and renames the resulting `Key.Delete` + modifier to `Key.DeleteChar` + modifier in `RootKeyEvent`, so Shift/Ctrl/Alt+Del match what the Windows and .NET drivers report. A plain `Key.Delete` must stay as it is (Backspace).
- A folder count (Space) leaves out subfolders it cannot read and shows the total as a lower bound, like `>1.2G`. Do not show such a total as exact.
- `Transfer` checks "destination inside source" by real path (`RealPath`) and, on Windows, by file identity (`Holds`) as well as by text, and picks rename or entry-by-entry move by volume (`Volume`), not by path root.
- `Remove` calls `SHFileOperation` directly and must keep `WantNukeWarning`. Without it the shell silently deletes for good whatever cannot be recycled (a network share, a drive without a bin, an entry larger than the bin).
- Nothing is overwritten silently. Copy and Move ask through `ConfirmOverwrite`; New file uses `FileMode.CreateNew`; Rename fails if the name is taken.
- F4 opens the selected file for editing over both panels (it takes the active panel's frame, widened to the full width, and hides the other); F2 saves. There is no separate read-only viewer. A save keeps the file's encoding, BOM and line ending, goes through a temp file beside it (`WriteViewed`), and asks first if the file changed on disk. Unsaved changes are asked about on Esc and F10.
- Outside Windows the temp-file swap is a rename, which makes a new file: it would take the owner of whoever runs the app and cut a hard link loose. So `WriteViewed` writes in place (`WriteInPlace`) when the folder is not writable, the temp file's owner or group differs from the file's, the file has more than one hard link (both checked by `SameOwnerSingleLink` through the `stat` tool), or the path is a symbolic link. Keep these checks.
- A file that cannot be saved back intact opens view-only, with the reason in the title (`ViewedFile.ViewOnlyReason`): a preview cut at 1,000,000 characters, a binary file, text that is not valid UTF-8, a file that mixes CRLF and bare LF line endings, or text `TextView` does not give back unchanged. Do not loosen these checks.
- Edit mode colours text by extension through `Syntax` (`Syntax.For`); an unknown extension gets none. Colouring works one line at a time with no state carried between lines, so a multi-line construct (a `/* */` block, a Markdown fenced code block) is not tracked: in Markdown only the fence lines are coloured. `Tokenize` returns one colour per character of the line, and `EditModeText.Paint` swallows any exception so a bad rule cannot break drawing. Markdown (`md markdown mdx`) has its own rules in `TokenizeMarkdown`; keep `_` emphasis off inside words, so snake_case stays plain.
- Vim keys in Edit mode (`Vim.cs`) are opt-in: `"editor": { "vim": true }` in `settings.json`. `EditorSettings` holds the "editor" options with their defaults and, like `KeyMap`, adds missing ones to the file (through `Settings.Add`) without rewriting values already there. The Edit mode bar gets Esc before the editor, so its Esc item asks `Vim.Esc` first (leave Insert mode, drop a pending command) and closes Edit mode only when Vim had nothing to do. Vim's edits go through TextView's own operations (a selection plus `DeleteCharLeft`, and the private multi-line `InsertText` found by reflection, so the Terminal.Gui version must stay pinned) so that `u` undoes them. Its register is its own, not the system clipboard.
- `PathIn` validates every name the user types, so a path can never leave the panel's directory.
- Folder walks (`DirSize`, `FindIn`) do not follow links or junctions. `Transfer` copies a link by content and refuses one that leads back into what is being copied.
- A cancelled run ends quietly: `OperationCanceledException` shows no error box.
- A file operation stops at the first error. Entries not fully processed stay marked.
- Nothing watches the file system. Ctrl+R rereads both panels.
