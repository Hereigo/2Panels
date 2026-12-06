---
name: check-issues
description: Audit the whole 2Panels app (not just a diff) for issues that can crash or hang it, and for commands that do not work correctly on Windows or Linux, and report them ranked by severity. Use when the user asks "are there any issues or potential issues in the app now", "check the app", "audit the code", "can it crash or hang?", "does it work on Windows/Linux?", "anything broken?" or similar.
---

# Check 2Panels for crashes, hangs and platform issues

A read-only audit of the current state of the app. Report findings; do not change code unless the user asks for fixes afterwards.

**Scope: two things only.**

1. Issues that can crash the app or make it hang (freeze, deadlock, stop responding, spin forever, never close a dialog).
2. Commands that do not work correctly on Windows or on Linux (section 3).

Leave out everything else: style, cleanups, and CLAUDE.md rule breaks that cannot lead to a crash, a hang or a broken command on one of the two platforms.

Do not build or run the app (`dotnet run` takes over the terminal and cannot be driven from here).

## 1. Read the code

All code is in `Program.cs` (about 2,400 lines, too big for one read). Read it in full, in chunks of about 400 lines with `offset`/`limit`, before judging anything.

Note what changed recently (`git log --oneline -10`, `git diff HEAD~3 --stat`): new code is the most likely place for bugs, but the audit covers the whole file.

## 2. What counts

**Crash**: an exception that escapes to Terminal.Gui's main loop or a worker thread and ends the app, or a process-level failure (stack overflow, out of memory). Look for:

- Unhandled exceptions from file-system calls (access denied, path too long, file or drive gone between listing and action, broken link, invalid name) outside a `try`.
- Null dereferences, including values forced with `!`; index out of range (the `..` row, empty directory, empty marks, cursor past the end after a reload).
- Exceptions inside drawing code: `Panel.Row` must catch metadata errors, `EditModeText.Paint` must swallow exceptions; any new drawing path without such a guard.
- A worker thread (`RunInBackground`, folder count, `Find` search) touching UI objects instead of going through `OnUi`, or an exception on a worker that is not caught and reported.
- Unbounded recursion (folder walks following links or junctions, `DirSize`, `FindIn`, `Transfer`), unbounded memory (huge directory, huge file read whole).
- `KeyMap`/`settings.json`: malformed JSON, wrong types, unknown ids, clashes or disallowed keys that throw at start-up instead of being reported.
- Parsing and conversion that can throw (`int.Parse`, encoding decode, `Path` methods on bad input).
- `Native` P/Invoke reached on a platform where it does not exist.

**Hang**: the UI stops responding or the app cannot be closed. Look for:

- Blocking I/O on the UI thread (a slow network or removable drive, a huge file) instead of a worker behind a dialog; `Panel.Load` must do no file-system work itself.
- Waiting on a worker from the UI thread (`.Wait()`, `.Result`, `Join`) while the worker waits on `OnUi`: a deadlock.
- Locks taken in different orders, or held while calling back into the UI (`lock (found)` in `Find`).
- `Application.RequestStop` closing the wrong dialog: a timer that closes its own dialog must check `Application.Current == dialog`, otherwise the dialog it meant stays open forever or another one closes.
- A modal progress dialog that is never closed when the worker throws or is cancelled.
- Cancel that never takes effect: a long loop or a large-file copy that does not call `Step` (or, on Windows, `Native.CopyOrMove`).
- Loops that may never end: retrying on error, walking up a path that never reaches the root, a cycle through links.
- A key that can never reach its handler and leaves the user stuck (e.g. Edit mode bar not restored by `ExitEditMode`, so Esc/F10 do nothing).

## 3. Windows and Linux

Go through every command in `KeyMap.Commands`, plus Space, Edit mode (open, edit, save, close) and start-up, and trace each one's code path on **Windows** and on **Linux**. For each, ask: does it do what its title says on both, and does any branch (`OperatingSystem.IsWindows()`, `RuntimeInformation`, `Path.DirectorySeparatorChar`, `#if`) leave one platform with a missing, wrong or crashing path? Look for:

- Code reached only through `Native` (P/Invoke to Windows DLLs such as `SHFileOperation`, `CopyOrMove`, `Holds`) without a Linux branch, or a Linux branch that never gets called.
- Delete: on Windows `Remove` through `SHFileOperation` with `WantNukeWarning`; on Linux `Trash` runs `gio trash` or `trash-put` and must fail with a clear error, not crash or hang, when neither exists or the process does not exit.
- Paths: hard-coded `\` or `/`, drive letters, `C:\` vs `/` as the root, UNC paths, `..` at the root on each platform, case-sensitive names on Linux (two files differing only by case, rename that only changes case on Windows), names valid on Linux but not on Windows (`:`, `*`, `?`, trailing dot or space, `CON`/`NUL`) in `PathIn`, Rename, New file and Copy/Move.
- Links: symlinks on Linux vs symlinks and junctions on Windows in `DirSize`, `FindIn`, `Transfer` and `RealPath`; `Volume` picking rename vs entry-by-entry move correctly on both (mount points on Linux, drive letters on Windows).
- File metadata in `Panel.Row`: hidden files (dot prefix on Linux, attribute on Windows), permissions, sizes and dates that differ by platform.
- Moving or copying over a file that is open or locked (Windows) or read-only.
- Edit mode: CRLF vs LF kept as found, BOM and encoding round-trip, temp file plus replace in `WriteViewed` (`File.Replace`/`File.Move` behave differently on each platform, and on Windows fail if the target is open elsewhere).
- Keys: a default key in `KeyMap` that a common Linux terminal or the Windows console does not deliver (e.g. Backspace sent as 127, Shift/Alt/Ctrl combos that Terminal.Gui's driver on that platform does not report), so the command cannot be used there.
- `settings.json` location and access on each platform.

Report a broken command only with the platform, the code path, and the input or environment that breaks it.

## 4. Confirm each candidate

Only report something you can tie to concrete code and a concrete scenario that ends in a crash, a hang, or a command that misbehaves on one platform. Re-read the code around each candidate, including any `try`/`catch` further up the call chain, before reporting. Drop what is caught or cannot happen; mark what depends on environment or timing as "potential".

## 5. Report

Reply in the terminal (no file, no artifact unless asked), most severe first, grouped:

1. **Crashes**: confirmed paths that end the app.
2. **Hangs**: confirmed paths that freeze it or leave it unable to close.
3. **Potential crashes or hangs**: plausible, but depend on environment or timing.
4. **Windows / Linux**: commands that misbehave on one platform, each tagged `[Windows]`, `[Linux]` or `[both]`.

For each: `[Program.cs:LINE](Program.cs#LLINE)` link, one-line statement, the scenario that triggers it, and a suggested fix in a sentence. If a group is empty, say so. End with a plain note that the app was not built or run, then offer to fix selected items.
