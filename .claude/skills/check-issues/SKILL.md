---
name: check-issues
description: Audit the whole 2Panels app (not just a diff) for bugs, potential bugs and broken CLAUDE.md rules, and report them ranked by severity. Use when the user asks "are there any issues or potential issues in the app now", "check the app", "audit the code", "anything broken?" or similar.
---

# Check 2Panels for issues

A read-only audit of the current state of the app. Report findings; do not change code unless the user asks for fixes afterwards.

## 1. Build

Run `dotnet build` in the project root. Every warning and error is a finding (CLAUDE.md requires 0 and 0). Quote the compiler message and location.

Do not run the app (`dotnet run`): it takes over the terminal and cannot be driven from here.

## 2. Read the code

All code is in `Program.cs` (about 2,400 lines, too big for one read). Read it in full, in chunks of about 400 lines with `offset`/`limit`, before judging anything. Also read `2Panels.csproj`.

Note what changed recently (`git log --oneline -10`, `git diff HEAD~3 --stat`): new code is the most likely place for bugs, but the audit covers the whole file.

## 3. Check against the project rules

Go through every rule in `CLAUDE.md` and verify the code still follows it. In particular:

- **Commands**: each command is in `KeyMap.Commands` and has a `Command("<id>", ...)` bar item; no hard-coded key in a `StatusItem`; `Browsing` is the `canExecute` (only Quit exempt); bar order is plain keys, then Shift/Alt, then Ctrl; Delete is bound as `Key.DeleteChar`, never `Key.Delete`.
- **Dialogs**: `Active()`/`Passive()` captured before a dialog opens, `active.SetFocus()` at the end; hand-built `Dialog` adds its main view before buttons; timers check `Application.Current == dialog` before `RequestStop`.
- **Panels**: all state changes go through `Panel.Load`; no file-system work in `Load`; entries taken via `Selected`/`Targets`, never `items[list.SelectedItem]`; the `..` row can never be marked, copied, moved, renamed or deleted; refresh by assigning a fresh `Source` and restoring cursor/scroll; `Row` cannot throw; widths via `Panel.Fit`.
- **Threading**: workers in `RunInBackground` never touch UI (only through `OnUi`); `Step` called per entry/chunk; no reload while `Busy`; `dirSizes` touched only on the UI thread; `found` in `Find` only appended under `lock (found)`; Windows copy goes through `Native.CopyOrMove`, not `File.Copy`.
- **Safety decisions**: Delete only recycles and `Remove` keeps `WantNukeWarning`; nothing is overwritten silently (`ConfirmOverwrite`, `FileMode.CreateNew`, Rename fails on a taken name); `PathIn` validates every typed name; folder walks don't follow links/junctions; `Transfer` checks "destination inside source" by `RealPath`/`Holds`; confirmations for Quit and Delete open on "No"; partial folder counts shown as a lower bound (`>`).
- **Edit mode**: view-only checks in `ViewedFile.ViewOnlyReason` not loosened; save goes through `WriteViewed` (temp file, keeps encoding/BOM/line ending, asks if changed on disk); unsaved changes asked about on Esc and F10; Edit mode bar swap restored by `ExitEditMode`; `EditModeText.Paint` swallows exceptions; Markdown `_` emphasis off inside words.
- **Terminal.Gui v1**: no v2 APIs; `Terminal.Gui.Attribute` written in full; only the 16 console colours.

## 4. Hunt for bugs beyond the rules

Look for real failure scenarios, for example:

- Null dereferences (nullable warnings suppressed with `!`), off-by-one on the `..` row, empty directory, empty marks.
- Exceptions not caught on file-system calls (access denied, path too long, file vanished between list and action, removable drive gone).
- Races between worker threads and the UI thread, shared state without a lock, callbacks landing after the panel changed directory.
- Cancellation: `OperationCanceledException` swallowed silently but other exceptions reported; partially copied files left behind; marks cleared for entries that failed.
- Platform differences: Windows vs Linux/macOS paths, case sensitivity, `Native` P/Invoke only reached on Windows.
- Encoding/line-ending round-trips in Edit mode; wide characters in column layout.
- `KeyMap`/`settings.json`: malformed JSON, unknown ids, clashes, keys disallowed by `KeyMap.Allowed`.
- Resource leaks (undisposed streams, timers never removed), unbounded memory (huge directories, huge files).

Only report something you can tie to concrete code and a concrete scenario. Re-read the code around each candidate to confirm it before reporting; drop what you cannot confirm or mark it clearly as "potential".

## 5. Report

Reply in the terminal (no file, no artifact unless asked), most severe first, grouped:

1. **Bugs**: confirmed wrong behaviour, crash or data loss.
2. **Potential issues**: plausible but depends on environment or timing.
3. **Rule violations**: code that breaks a CLAUDE.md rule without a visible bug yet.
4. **Minor**: small cleanups worth noting (keep this short).

For each: `[Program.cs:LINE](Program.cs#LLINE)` link, one-line statement, the scenario that triggers it, and a suggested fix in a sentence. If a group is empty, say so. End with the build result and a plain note that the app was not run, then offer to fix selected items.
