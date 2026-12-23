using System.Text.Json;
using System.Text.Json.Nodes;
using Terminal.Gui;

// Linux/macOS: the curses driver needs the native ncurses library, which some systems lack (the error
// is "Error loading native library libncursesw.so.5"). Fall back to the managed NetDriver then.
// Do not call Application.Shutdown here: it ends the half-made CursesDriver, whose native functions
// never loaded, and crashes in Curses.flushinp. Init would do the same with a driver left in
// Application.Driver, so drop it unended; curses never took over the terminal.
try { Application.Init(); }
catch (Exception e) when (!OperatingSystem.IsWindows() && e.Message.Contains("Curses failed"))
{
    Application.Driver = null;
    Application.UseSystemConsole = true;
    Application.Init();
}
// Key bindings from the user's settings.json (see KeyMap). What was wrong in it is shown once the app runs.
var keyProblems = new List<string>();
KeyMap keys;
bool vimMode = false;   // Vim keys in Edit mode, from settings.json (see EditorSettings)
Toplevel top;
Panel left, right;
// Init has taken over the terminal, and only Shutdown gives it back. The try around Application.Run
// at the end covers the app once it runs; this one covers start-up. (The variables are declared
// above so the local functions below can use them.)
try
{
    CursesKeys.Fix();   // Ctrl/Alt + arrows on Linux and macOS; see the class
    ButtonKeys.Install();   // Y/N in a question work whichever button has the focus; see the class
    keys = KeyMap.Load(keyProblems);
    vimMode = EditorSettings.Load(keyProblems).Vim;
    top = Application.Top;

    // Linux/macOS: the shell's folder may have been deleted, and asking for it then throws. The home
    // folder is used instead.
    string startDir;
    try { startDir = Environment.CurrentDirectory; }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    { startDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); }
    left  = new Panel(startDir)
        { X = 0, Y = 0, Width = Dim.Percent(50), Height = Dim.Fill(1) };
    right = new Panel(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
        { X = Pos.Right(left), Y = 0, Width = Dim.Fill(), Height = Dim.Fill(1) };
}
catch
{
    Application.Shutdown();
    throw;
}

Panel Active()  => right.HasFocus ? right : left;
Panel Passive() => right.HasFocus ? left : right;

bool overwriteAll = false;   // "All" was chosen in the overwrite dialog; ForTargets resets it per command
// The mount points outside Windows, longest first, read once per command by MountPoints, for Transfer's
// Volume and Erase (reading the mount table for every file made moving many files slow). ForTargets resets it, so a drive
// mounted between commands is seen by the next one.
string[]? mounts = null;
// Copy, Move and Delete run on a worker thread (see RunInBackground). `cancelled` is the Cancel button
// of the command that is running; `working` is the entry in hand, written by the worker and shown in
// the progress dialog.
var cancelled = CancellationToken.None;
string working = "";
StatusBar? status = null;
// The bar's own items, put aside while Edit mode shows its short bar. The swap is needed, not only
// tidy: StatusBar swallows a key that matches any of its items, even a disabled one, so Del,
// Shift+Up or Ctrl+Left would never reach the editor.
StatusItem[]? browseItems = null;
ViewedFile? viewed = null;   // the file Edit mode is showing, with what a faithful save needs
bool viewSaved = false;      // the file was saved from Edit mode: reread the panels when it closes

// Copy, Move and Delete share this. They act on the entries marked in the active panel,
// or on the one under the cursor when nothing is marked. `action` runs on the worker thread; it gets
// the entry and its path in the other panel, and returns false if it did not process the entry in
// full (something was skipped).
// The run stops at the first error: entries fully done are unmarked, the rest stay marked.
// `permanent`: Erase, which deletes for good; its question says so, in the red error colours.
void ForTargets(string verb, bool toOtherPanel, Func<FileSystemInfo, string, bool> action, bool permanent = false)
{
    var active = Active();     // remember before the dialog steals focus
    var passive = Passive();
    var targets = active.Targets;
    if (targets.Count == 0) return;

    string what = targets.Count == 1 ? targets[0].Name : $"{targets.Count} marked items";
    string to = passive.Dir;
    if (toOtherPanel && to == "")
    {
        MessageBox.ErrorQuery("Error", "The other panel has no folder open.", "OK");
        active.SetFocus();
        return;
    }
    // Recycling is recoverable, so its confirmation opens on "Yes", like Copy and Move. Erase deletes
    // for good, so its confirmation opens on "No".
    string bin = OperatingSystem.IsWindows() ? "Recycle Bin" : "Trash";
    string question = toOtherPanel ? $"{verb} {what} to\n{to}?"
        : permanent ? $"Delete {what} PERMANENTLY?\nThis skips the {bin} and cannot be undone."
        : $"Move {what} to the {bin}?";
    int answer = permanent
        ? MessageBox.ErrorQuery(verb, question, 1, "Yes", "No")
        : MessageBox.Query(verb, question, 0, "Yes", "No");
    if (answer == 0)
    {
        overwriteAll = false;
        mounts = null;
        var done = new List<FileSystemInfo>();   // filled by the worker, read once it has finished
        var error = RunInBackground(verb, () =>
        {
            foreach (var t in targets)
                if (action(t, System.IO.Path.Combine(to, t.Name))) done.Add(t);
        });
        done.ForEach(active.Unmark);
        // Cancel, in the progress dialog or the overwrite dialog, ends the run quietly.
        if (error != null && error is not OperationCanceledException) MessageBox.ErrorQuery("Error", error.Message, "OK");
        active.Reload();
        passive.Reload();
    }
    active.SetFocus();
}

// Runs `work` on a worker thread so the UI stays alive, and returns the exception that ended it (null
// when it ran to the end). Work that takes longer than a moment gets a dialog that names the entry in
// hand and has a Cancel button; the worker notices Cancel at its next Step.
Exception? RunInBackground(string title, Action work)
{
    using var cancel = new CancellationTokenSource();
    cancelled = cancel.Token;
    working = "";
    Exception? error = null;
    Panel.Busy = true;   // a finished folder count must not reload the panels under the worker
    try { return RunWorker(); } finally { Panel.Busy = false; }

    Exception? RunWorker()
    {
        var task = Task.Run(() => { try { work(); } catch (Exception ex) { error = ex; } });
        if (task.Wait(200)) return error;   // quick work: no dialog flashes up

        var label = new Label("") { AutoSize = false, X = 1, Y = 1, Width = Dim.Fill(1), Height = 1 };
        var button = new Button("Cancel");
        button.Clicked += () => cancel.Cancel();
        var dialog = new Dialog(title, 70, 7);
        dialog.Add(label);
        dialog.AddButton(button);

        object timer = Application.MainLoop.AddTimeout(TimeSpan.FromMilliseconds(100), _ =>
        {
            if (task.IsCompleted)
            {
                // RequestStop closes whatever dialog is on top (an error box, say), so wait until it is this one.
                if (Application.Current != dialog) return true;
                Application.RequestStop(dialog);
                return false;
            }
            string text = cancel.IsCancellationRequested ? "Cancelling..." : Volatile.Read(ref working);
            int room = label.Frame.Width;
            // Too long: cut from the left, so the file name at the end stays visible.
            label.Text = room > 0 ? Panel.FitEnd(text, room) : text;
            return true;
        });
        // Esc (or Ctrl+Q) would close the dialog. While the work is still running that counts as Cancel,
        // and the dialog stays until the worker has stopped: the panels must not be reloaded under a
        // running command. It is run only once: Terminal.Gui disposes a dialog when its run ends, and
        // running it again crashed the app.
        dialog.Closing += e =>
        {
            if (task.IsCompleted) return;
            cancel.Cancel();
            e.Cancel = true;
        };
        Application.Run(dialog);
        Application.MainLoop.RemoveTimeout(timer);
        return error;
    }
}

// Called by the worker for every file and folder it handles: honours Cancel and names the entry in
// the progress dialog.
void Step(FileSystemInfo entry)
{
    cancelled.ThrowIfCancellationRequested();
    Volatile.Write(ref working, entry.FullName);
}

// Runs `ask` on the UI thread and waits for its answer. For the worker thread, which must not touch
// the UI itself.
T OnUi<T>(Func<T> ask)
{
    var answer = new TaskCompletionSource<T>();
    Application.MainLoop.Invoke(() =>
    {
        try { answer.SetResult(ask()); }
        catch (Exception ex) { answer.SetException(ex); }
    });
    return answer.Task.GetAwaiter().GetResult();
}

void Copy() => ForTargets("Copy", toOtherPanel: true, (src, dst) => Transfer(src, dst, move: false));

void Move() => ForTargets("Move", toOtherPanel: true, (src, dst) => Transfer(src, dst, move: true));

void Delete() => ForTargets("Delete", toOtherPanel: false, (item, _) => Remove(item));

void EraseTargets() => ForTargets("Erase", toOtherPanel: false, (item, _) => Erase(item), permanent: true);

// The panel that shows Edit mode, if one does.
Panel? Viewer() => right.IsEditMode ? right : left.IsEditMode ? left : null;

// Esc: close Edit mode. Unsaved changes are asked about first. Returns false when the view stays
// open: the user chose Cancel, or chose Save and the save failed. `quitting`: the app is about to
// exit, so the panels are not reread after a save (a slow folder would show a dialog during quit).
// `discard`: close without asking, dropping unsaved changes (Vim's :q!).
bool ExitEditMode(bool quitting = false, bool discard = false)
{
    if (Viewer() is not { } viewer) return true;
    if (!discard && viewer.EditModeDirty)
    {
        int answer = MessageBox.Query("Unsaved changes", $"Save changes to\n{viewed?.Path}?", 2, "Save", "Discard", "Cancel");
        bool stay = answer switch { 0 => !SaveEditMode(), 1 => false, _ => true };   // Esc (-1) is Cancel
        if (stay) { viewer.FocusEditMode(); return false; }
    }
    viewer.CloseEditMode();
    viewed = null;
    if (browseItems != null && status is { } bar)
    {
        bar.Items = browseItems;
        browseItems = null;
        bar.SetNeedsDisplay();
    }
    bool reread = viewSaved && !quitting;
    viewSaved = false;
    if (reread)
    {
        // The file's size and date have changed.
        var back = Active();   // a slow reread shows a dialog, which takes the focus
        left.Reload();
        right.Reload();
        back.SetFocus();
    }
    return true;
}

// Open settings.json in Edit mode wherever the panels are. Load creates the file at start-up, so it is
// missing only when that failed (the error was shown then). New key bindings take effect on restart.
void EditSettings()
{
    string? path = Settings.FilePath;
    if (path == null || !File.Exists(path))
    {
        MessageBox.ErrorQuery("Settings", path == null
            ? "The system names no config folder, so there is no settings file."
            : $"{path}\ndoes not exist.", "OK");
        Active().SetFocus();
        return;
    }
    EditMode(new FileInfo(path));
}

// F10 on the main bar: quit. In Edit mode F10 only closes the editor (see EditMode). Ctrl+Q quits
// from there too. Either way the user confirms first, and unsaved changes can keep the app open:
// see top.Closing below.
void Quit() => Application.RequestStop();

// Reads at most a fixed preview so large files cannot consume unbounded memory. Runs on the worker.
// Also notes what saving the text back unchanged needs: encoding, BOM, line ending.
ViewedFile ReadEditMode(FileInfo file)
{
    const int MaxCharacters = 1_000_000;
    Step(file);
    // A link is read and saved through to its target, so a save does not replace the link with a file.
    string path = file.LinkTarget != null && file.ResolveLinkTarget(returnFinalTarget: true) is { } end
        ? end.FullName : file.FullName;
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    var stamp = File.GetLastWriteTimeUtc(path);
    long length = stream.Length;
    var head = new byte[4];
    int got = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
    stream.Position = 0;

    using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
    var text = new System.Text.StringBuilder();
    var buffer = new char[8192];
    bool truncated = false;
    while (text.Length < MaxCharacters)
    {
        Step(file);
        int read = reader.Read(buffer, 0, Math.Min(buffer.Length, MaxCharacters - text.Length));
        if (read == 0) break;
        text.Append(buffer, 0, read);
    }
    if (text.Length >= MaxCharacters)
    {
        Step(file);
        int next = reader.Read();
        truncated = next >= 0;
        if (truncated && char.IsHighSurrogate(text[text.Length - 1]) && char.IsLowSurrogate((char)next))
            text.Append((char)next);
    }

    // The reader's UTF-8 always writes a BOM; write one only if the file has one.
    var encoding = reader.CurrentEncoding;
    if (encoding is System.Text.UTF8Encoding)
        encoding = new System.Text.UTF8Encoding(head.AsSpan(0, got).StartsWith(encoding.Preamble));

    string body = text.ToString();
    string newLine = !body.Contains('\n') ? Environment.NewLine : body.Contains("\r\n") ? "\r\n" : "\n";
    // A save writes one line ending for the whole file, so a file with both \r\n and bare \n lines
    // would have the bare ones rewritten.
    bool mixed = newLine == "\r\n" && body.Count(c => c == '\n') != body.Split("\r\n").Length - 1;
    string? viewOnly =
        truncated ? "too large" :   // a save would cut the file short
        body.Contains('\0') ? "not text" :
        // The reader puts U+FFFD where the bytes are not valid in the encoding (an ANSI file, say).
        body.Contains('�') ? "not UTF-8" :
        mixed ? "mixed line endings" : null;
    if (truncated) body += $"\n\n[Edit mode truncated after {MaxCharacters:N0} characters]";
    return new ViewedFile(path, body, encoding, newLine, stamp, length, viewOnly);
}

// F4: open the selected file for editing over both panels until Esc; F2 saves (SaveEditMode).
// A file that could not be saved back as it is (cut short, binary, not valid in its encoding) opens
// view-only, and the title says why.
// `file`: the file to open, else the entry under the cursor in the active panel.
void EditMode(FileInfo? file = null)
{
    if (left.IsEditMode || right.IsEditMode) return;
    var active = Active();
    var passive = Passive();
    file ??= active.Selected as FileInfo;
    if (file == null) return;

    ViewedFile? read = null;
    var error = RunInBackground("Edit", () => read = ReadEditMode(file));
    // A folder count that ended meanwhile could not re-sort its panel under the worker.
    active.CatchUp();
    passive.CatchUp();
    // The progress dialog or the error box took the focus: give it back when the file does not open.
    if (error is OperationCanceledException) { active.SetFocus(); return; }
    if (error != null) { MessageBox.ErrorQuery("Error", error.Message, "OK"); active.SetFocus(); return; }
    if (read == null) { active.SetFocus(); return; }

    try
    {
        active.ShowEditMode(file, read.Text, active, passive, () => ExitEditMode(), vimMode ? VimCommand : null);
        if (active.IsEditMode && status is { } bar)
        {
            // Last guard for editing: the text the viewer gives back must be the text it was given.
            if (read.ViewOnlyReason == null && !active.EditModeFaithful)
                read = read with { ViewOnlyReason = "unusual line endings" };
            active.BeginEdit(read.ViewOnlyReason);
            viewed = read;
            viewSaved = false;
            browseItems = bar.Items;
            bar.Items = new StatusItem[] {
                // The bar gets Esc before the editor: Vim uses it first to leave Insert mode.
                new(Key.Esc, "~Esc~ Back", () => { if (Viewer()?.EditModeEsc() != true) ExitEditMode(); }),
                new(keys["EditSave"], keys.Label("EditSave"), () => SaveEditMode(), () => Viewer()?.IsEditing == true),
                // The Quit key closes Edit mode here, like Esc; pressed again on the main bar it quits.
                new(keys["Quit"], keys.Label("Quit", "Close"), () => ExitEditMode()),
            };
            bar.SetNeedsDisplay();
        }
    }
    catch (Exception ex)
    {
        MessageBox.ErrorQuery("Error", ex.Message, "OK");
        if (!active.IsEditMode) active.SetFocus();
    }
}

// F2 in Edit mode: save the edited text in the file's own encoding and line ending. Asks first when
// the file has changed on disk since it was read. Returns false when nothing was saved.
bool SaveEditMode()
{
    if (Viewer() is not { IsEditing: true } viewer || viewed is not { } file) return false;
    try
    {
        var now = new FileInfo(file.Path);
        if ((!now.Exists || now.LastWriteTimeUtc != file.StampUtc || now.Length != file.Length)
            && MessageBox.Query("Save", $"{now.Name}\nwas changed or removed on disk since it was opened.\nSave over it?", 1, "Yes", "No") != 0)
            return false;

        string content = viewer.EditModeContent;   // lines joined with \n
        string text = file.NewLine == "\n" ? content : content.Replace("\n", file.NewLine);
        (DateTime Stamp, long Length) written = default;
        var error = RunInBackground("Save", () => written = WriteViewed(file, text));
        if (error is OperationCanceledException) return false;
        if (error != null) { MessageBox.ErrorQuery("Error", error.Message, "OK"); return false; }

        viewed = file with { StampUtc = written.Stamp, Length = written.Length };
        viewer.EditModeSaved(content);
        viewSaved = true;
        return true;
    }
    catch (Exception ex)
    {
        MessageBox.ErrorQuery("Error", ex.Message, "OK");
        return false;
    }
    finally { viewer.FocusEditMode(); }   // the dialogs took the focus
}

// Vim's ex commands in Edit mode (see Vim). Returns a message for the editor's title, or null.
string? VimCommand(string command)
{
    if (Viewer() is not { } viewer) return null;
    switch (command)
    {
        case "w":
            if (!viewer.IsEditing) return "View only";
            SaveEditMode();
            return null;
        case "q": ExitEditMode(); return null;
        case "q!": ExitEditMode(discard: true); return null;
        case "wq":
        case "x":   // also ZZ: saves only when there are changes
            if (viewer.EditModeDirty && !SaveEditMode()) return null;
            ExitEditMode();
            return null;
        default: return $"Not an editor command: {command}";
    }
}

// Writes the text beside the file and then swaps it in, so a failed save leaves the file as it was.
// Runs on the worker. Returns the new date and length, to compare at the next save.
// Outside Windows the swap is a rename, which gives the file a new inode: it would then belong to
// whoever runs the app, and a hard link's other names would keep the old text. So the file is
// written in place instead (not crash-safe, but the only way to keep it the same file) when the temp
// file cannot be created (a folder this user cannot write to), when the temp file got another owner or
// group than the file, when the file has more than one hard link, or when the path is a symbolic link
// (a rename would replace the link with a plain file).
(DateTime Stamp, long Length) WriteViewed(ViewedFile file, string text)
{
    var target = new FileInfo(file.Path);
    Step(target);
    byte[] bytes;   // encoded first, so the in-place write is as short as possible
    using (var buffer = new MemoryStream())
    {
        using (var writer = new StreamWriter(buffer, file.Encoding)) writer.Write(text);
        bytes = buffer.ToArray();
    }

    bool unix = !OperatingSystem.IsWindows();
    if (unix && target.Exists && target.LinkTarget != null) return WriteInPlace(target, bytes);
    string temp = System.IO.Path.Combine(target.DirectoryName ?? "", $".{Guid.NewGuid():N}.tmp");
    try
    {
        // The temp file is created with the file's own mode, so a private file (an SSH key, a .env) is
        // never readable by other users while it is written, nor if the app dies before the swap.
        FileStream output;
        try { output = new FileStream(temp, CreateOptions(target.Exists ? target : null)); }
        catch (Exception ex) when (unix && target.Exists && ex is UnauthorizedAccessException or IOException)
        {
            return WriteInPlace(target, bytes);   // the folder is not writable, the file may be
        }
        using (output) output.Write(bytes);
        if (unix && target.Exists && !SameOwnerSingleLink(target.FullName, temp))
        {
            File.Delete(temp);
            return WriteInPlace(target, bytes);
        }
        Step(target);   // last point where Cancel still leaves the file untouched
        // Replace needs the file to exist. On Windows it keeps the file's attributes and permissions.
        // Elsewhere it is a plain rename of the temp file, so the mode (the executable bit, say) is
        // copied over first.
        if (target.Exists && unix) File.SetUnixFileMode(temp, target.UnixFileMode);
        if (target.Exists) File.Replace(temp, target.FullName, null);
        else File.Move(temp, target.FullName);
    }
    catch
    {
        try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        throw;
    }
    target.Refresh();
    return (target.LastWriteTimeUtc, target.Length);
}

// Overwrites an existing file's contents without replacing the file, so its owner, group, mode, hard
// links and ACLs stay as they were. Written over the old bytes and only then cut to length, so a failure
// (a full disk) leaves no shorter file than needed. Runs on the worker; Cancel no longer applies.
(DateTime Stamp, long Length) WriteInPlace(FileInfo target, byte[] bytes)
{
    Step(target);   // last point where Cancel still leaves the file untouched
    using (var output = new FileStream(target.FullName, FileMode.Open, FileAccess.Write, FileShare.None, 1))
    {
        output.Write(bytes);
        output.SetLength(bytes.Length);
        output.Flush(flushToDisk: true);
    }
    target.Refresh();
    return (target.LastWriteTimeUtc, target.Length);
}

// Outside Windows: true when `file` and `temp` have the same owner and group and `file` has one hard
// link only, so renaming `temp` over `file` changes nothing but the contents. .NET has no call for the
// owner or the link count, so the system's stat tool reports them (GNU and BusyBox: -c, BSD and macOS:
// -f). When stat cannot tell, the answer is true and the save stays a rename, as before.
bool SameOwnerSingleLink(string file, string temp)
{
    var start = new System.Diagnostics.ProcessStartInfo("stat")
        { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (string a in OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD()
                 ? new[] { "-L", "-f", "%u %g %l" } : new[] { "-L", "-c", "%u %g %h" })
        start.ArgumentList.Add(a);
    start.ArgumentList.Add("--");
    start.ArgumentList.Add(file);
    start.ArgumentList.Add(temp);

    System.Diagnostics.Process? process;
    try { process = System.Diagnostics.Process.Start(start); }
    catch (System.ComponentModel.Win32Exception) { return true; }   // no stat
    if (process == null) return true;
    using (process)
    {
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        // As in Trash: a hung mount must not hang the worker, and Cancel kills the tool.
        while (!process.WaitForExit(100))
        {
            if (!cancelled.IsCancellationRequested) continue;
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new OperationCanceledException(cancelled);
        }
        process.WaitForExit();
        errors.Wait();
        var lines = output.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (process.ExitCode != 0 || lines.Length != 2) return true;
        var f = lines[0].Split(' ');
        var t = lines[1].Split(' ');
        if (f.Length != 3 || t.Length != 3) return true;
        return f[0] == t[0] && f[1] == t[1] && f[2] == "1";
    }
}

// Moves one entry to the Recycle Bin. The shell handles directory links without traversing targets.
// Some entries cannot be recycled (a network share, a drive without a bin, an entry larger than the
// bin). The shell would delete those for good, so WantNukeWarning makes it ask first, in a window of
// its own. Returns false when the user said no there: the entry is left alone and stays marked.
// Outside Windows, Trash does the work.
bool Remove(FileSystemInfo item)
{
    Step(item);
    if (!OperatingSystem.IsWindows()) { Trash(item); return true; }
    // Native.FileOp has the 64-bit layout; in a 32-bit process the shell would misread it.
    if (!Environment.Is64BitProcess)
        throw new PlatformNotSupportedException("Delete needs the 64-bit build of this app.");

    const int Cancelled = 1223;   // ERROR_CANCELLED
    var op = new Native.FileOp
    {
        Owner = Native.TerminalWindow(),   // so the shell's warning opens over the terminal, not behind it
        Function = Native.Delete,
        From = item.FullName + "\0\0",       // a list of paths: each ends with \0, the list with one more
        Flags = Native.AllowUndo | Native.NoConfirmation | Native.Silent
              | Native.NoConnectedElements | Native.WantNukeWarning,
    };
    int result = Native.SHFileOperation(ref op);
    if (op.Aborted || result == Cancelled) return false;
    // The shell has its own error codes here, not Win32 ones, and has already shown its own message.
    if (result != 0)
        throw new IOException($"{item.Name}: could not be moved to the Recycle Bin (shell error 0x{result:X}).");
    return true;
}

// Moves one entry to the trash outside Windows, where .NET has no call for it: the desktop's own tool
// does it, so the entry can be restored from there. Linux: gio (part of GLib), or trash-put from
// trash-cli. macOS: Finder. Without such a tool this fails; it never deletes for good instead.
void Trash(FileSystemInfo item)
{
    string path = item.FullName;
    (string Tool, string[] Arguments)[] tools = OperatingSystem.IsMacOS()
        ? new[] { ("osascript", new[] { "-e", "on run argv",
                                         "-e", "tell application \"Finder\" to delete POSIX file (item 1 of argv)",
                                         "-e", "end run", path }) }
        : new[] { ("gio", new[] { "trash", "--", path }), ("trash-put", new[] { "--", path }) };

    foreach (var (tool, arguments) in tools)
    {
        // Everything redirected: the tool must not write over the screen or wait for the keyboard.
        var start = new System.Diagnostics.ProcessStartInfo(tool)
            { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in arguments) start.ArgumentList.Add(a);

        System.Diagnostics.Process? process;
        try { process = System.Diagnostics.Process.Start(start); }
        catch (System.ComponentModel.Win32Exception) { continue; }   // not installed: try the next tool
        if (process == null) continue;
        using (process)
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();   // drained, so a full pipe cannot block the tool
            var errors = process.StandardError.ReadToEndAsync();
            // The tool can hang (an unresponsive gvfs or network mount), so wait in short steps and
            // let Cancel kill it. No wait after Kill: a process stuck in the kernel may never exit,
            // and the worker must end so the app can be closed.
            while (!process.WaitForExit(100))
            {
                if (!cancelled.IsCancellationRequested) continue;
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw new OperationCanceledException(cancelled);
            }
            process.WaitForExit();   // the int overload does not wait for the redirected output to close
            string complaint = errors.Result.Trim();
            output.Wait();
            if (process.ExitCode == 0) return;
            throw new IOException(complaint == "" ? $"{item.Name}: {tool} failed with exit code {process.ExitCode}."
                                                  : $"{item.Name}: {complaint}");
        }
    }
    throw new PlatformNotSupportedException(OperatingSystem.IsMacOS()
        ? "Cannot move to the Trash: osascript was not found."
        : "Cannot move to the Trash: install gio (GLib) or trash-cli.");
}

// Shift+Del: deletes one entry for good, skipping the Recycle Bin / Trash, on every platform. The walk
// is the app's own rather than Directory.Delete(recursive), so Cancel and the progress dialog work
// entry by entry (Step), and these rules hold:
// - A link or junction is removed itself; what it points to is never entered or touched.
// - Outside Windows, a folder that is a mount point (another drive, a bind mount) is refused, so the
//   walk never empties a file system mounted inside the folder. On Windows a mounted folder is a
//   reparse point, so the rule above already covers it.
// - On Windows the read-only attribute is cleared first (the user has confirmed the deletion), as the
//   system would refuse such an entry. Outside Windows the folder's own permissions decide, as for rm.
// The walk stops at the first error. A folder may then be partly deleted; the error says so, and
// the folder stays marked. Cancel stops it the same way, quietly, like every cancelled run.
bool Erase(FileSystemInfo item)
{
    // Mount points are real paths, so the walk starts from the entry's real place. The entry itself is
    // not resolved: when it is a link, it is the link that goes.
    string path = item.FullName;
    if (!OperatingSystem.IsWindows() && System.IO.Path.GetDirectoryName(path) is { } folder)
        path = System.IO.Path.Combine(RealPath(folder), item.Name);
    int erased = 0;
    try { Walk(item is DirectoryInfo ? new DirectoryInfo(path) : new FileInfo(path)); }
    catch (Exception ex) when (erased > 0 && ex is IOException or UnauthorizedAccessException)
    {
        throw new IOException($"{ex.Message}\nErase stopped; part of {item.Name} is already deleted.", ex);
    }
    return true;

    void Walk(FileSystemInfo entry)
    {
        Step(entry);
        bool link = entry.LinkTarget != null;
        if (OperatingSystem.IsWindows() && !link && entry.Attributes.HasFlag(FileAttributes.ReadOnly))
            entry.Attributes &= ~FileAttributes.ReadOnly;

        if (entry is DirectoryInfo dir && !link)
        {
            if (!OperatingSystem.IsWindows() && MountPoints().Contains(System.IO.Path.TrimEndingDirectorySeparator(dir.FullName)))
                throw new IOException($"{dir.FullName} is a mount point (another drive is mounted there), so it is not erased.");
            foreach (var child in dir.GetFileSystemInfos()) Walk(child);
            Step(dir);
            dir.Delete(recursive: false);   // empty by now; not recursive, so nothing goes unseen
        }
        // A link to a folder: on Windows RemoveDirectory takes the junction or symlink away, never its
        // target. Elsewhere it is a plain symlink, which unlink (File.Delete) removes.
        else if (entry is DirectoryInfo && OperatingSystem.IsWindows()) Directory.Delete(entry.FullName, recursive: false);
        else File.Delete(entry.FullName);   // a file, or a link to anything (the link only)
        erased++;
    }
}

// The mount points outside Windows, longest first, without a trailing separator except "/" itself.
// Read once per command (see `mounts`).
string[] MountPoints() => mounts ??= DriveInfo.GetDrives()
    .Select(d => d.Name.Length > 1 ? System.IO.Path.TrimEndingDirectorySeparator(d.Name) : d.Name)
    .OrderByDescending(mount => mount.Length).ToArray();

// The path with the links in it followed, so that two ways to the same folder compare as equal.
// The part that does not exist yet, and a link that cannot be resolved, stay as written.
static string RealPath(string path)
{
    path = System.IO.Path.GetFullPath(path);
    string real = System.IO.Path.GetPathRoot(path) ?? "";
    var separators = new[] { System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar };
    foreach (string part in path[real.Length..].Split(separators, StringSplitOptions.RemoveEmptyEntries))
    {
        real = System.IO.Path.Combine(real, part);
        try
        {
            var entry = new DirectoryInfo(real);
            if (entry.LinkTarget != null && entry.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                real = target.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Windows: a subst drive or a mapped drive is not a link, so the loop above misses it. The system
    // resolves those for the part that exists; the part that does not exist yet is added back.
    if (OperatingSystem.IsWindows())
    {
        string head = real, rest = "";
        while (!Directory.Exists(head) && System.IO.Path.GetDirectoryName(head) is { } up)
        {
            string last = System.IO.Path.GetFileName(head);
            rest = rest == "" ? last : System.IO.Path.Combine(last, rest);
            head = up;
        }
        if (Directory.Exists(head) && Native.FinalPath(head) is { } final)
            real = rest == "" ? final : System.IO.Path.Combine(final, rest);
    }
    return real;
}

// Copies or moves one entry to `dst`. A folder is merged into an existing folder of the same name;
// an existing file is replaced only after ConfirmOverwrite agrees. Returns false when something was
// skipped, i.e. the entry was not transferred in full. `parents` is for the recursion only: the real
// paths of the folders being copied above this entry.
bool Transfer(FileSystemInfo src, string dst, bool move, List<string>? parents = null)
{
    Step(src);
    char sep = System.IO.Path.DirectorySeparatorChar;
    StringComparison pathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
    string Slash(string path) => System.IO.Path.EndsInDirectorySeparator(path) ? path : path + sep;
    // True when `path` is `folder` itself or lies inside it.
    bool Inside(string path, string folder) => Slash(path).StartsWith(Slash(folder), pathComparison);

    // Compared as written at every level, and once more by real path for the entry the command
    // started with: the other panel may have reached a folder inside the source through a link, and
    // the copy would then nest into itself. Only the folder the source is in is resolved, not the
    // source: when that is a link, it is the link that must not contain the destination, not its target.
    // On Windows the entries are also compared by identity (Holds): a share of this very machine
    // (\\localhost\c$\work, or a drive mapped to it) names the same folder with a path that no
    // resolving turns into the local one.
    bool RealInside()
    {
        string? folder = System.IO.Path.GetDirectoryName(src.FullName);
        string realSrc = folder == null ? src.FullName : System.IO.Path.Combine(RealPath(folder), src.Name);
        return Inside(RealPath(dst), realSrc)
            || (src is FileInfo || src.LinkTarget == null) && Holds(src.FullName, dst);
    }
    // True when `path`, or a folder above it, is the very entry `entry` names, however it was reached.
    // Windows only; elsewhere, and for what cannot be opened, false.
    bool Holds(string entry, string path)
    {
        if (!OperatingSystem.IsWindows() || Native.Identity(entry) is not { } id) return false;
        for (string? p = path; p != null; p = System.IO.Path.GetDirectoryName(p))
            if (Native.Identity(p) is { } other && other == id) return true;
        return false;
    }
    if (Inside(dst, src.FullName) || parents == null && RealInside())
        throw new IOException($"{src.Name}: the destination is the source itself or a folder inside it.");

    if (src is FileInfo file)
    {
        if (Directory.Exists(dst)) throw new IOException($"{dst} is a folder, not a file.");
        if (!ConfirmOverwrite(file, new FileInfo(dst))) return false;
        // A move on one drive is a rename, which is never cut short (on Windows the system is asked
        // for a pure rename and says when the drives differ). Any other transfer goes through
        // CopyThroughTemp, so a cancelled or failed copy leaves an existing `dst` as it was.
        bool renamed = move && (OperatingSystem.IsWindows()
            ? Native.Rename(file.FullName, dst)
            : string.Equals(Volume(file.FullName), Volume(dst), pathComparison));
        if (renamed && !OperatingSystem.IsWindows())
            File.Move(file.FullName, dst, overwrite: true);
        if (!renamed)
        {
            CopyThroughTemp(file, dst);
            if (move) file.Delete();
        }
        return true;
    }

    var dir = (DirectoryInfo)src;
    if (File.Exists(dst)) throw new IOException($"{dst} is a file, not a folder.");
    // The drive a path is on. Outside Windows every path has the root "/", so there it is the
    // longest mount point the path lies in.
    // A rename happens inside the folder that holds the entry, so that folder is looked at, by real
    // path: a junction or mount point to another drive, or a subst drive, is then seen for what it is.
    string Volume(string path)
    {
        string folder = RealPath(System.IO.Path.GetDirectoryName(path) ?? path);
        return OperatingSystem.IsWindows()
            ? System.IO.Path.GetPathRoot(folder) ?? ""
            : MountPoints().FirstOrDefault(mount => Inside(folder, mount)) ?? "/";
    }
    // Fast path: nothing to merge with and no drive to cross, so the folder moves as one piece.
    // (A rename cannot cross drives; the entry-by-entry move below can.) On Windows the roots as
    // written must match too: Directory.Move refuses C:\ against a subst S:\ on the same volume, with
    // an error the catch below does not know.
    if (move && !Directory.Exists(dst) && string.Equals(Volume(dir.FullName), Volume(dst), pathComparison)
        && (!OperatingSystem.IsWindows()
            || string.Equals(System.IO.Path.GetPathRoot(dir.FullName), System.IO.Path.GetPathRoot(dst), pathComparison)))
    {
        try { Directory.Move(dir.FullName, dst); return true; }
        // A volume mounted in a folder can still look like the same drive (on Linux, a btrfs subvolume
        // that is not mounted on its own, too). The system then refuses the rename, and the
        // entry-by-entry move below does the work: ERROR_NOT_SAME_DEVICE on Windows, EXDEV elsewhere
        // (.NET puts the errno in HResult; 18 on Linux and macOS).
        catch (IOException ex) when (OperatingSystem.IsWindows() ? ex.HResult == unchecked((int)0x80070011) : ex.HResult == 18) { }
    }

    // A symlink or junction is copied by content and then removed itself, so the folder it points to
    // is never emptied. Following it must not lead back into the copy, or the copy would never end:
    // not through the destination, and not through a folder already being copied further up.
    bool link = dir.LinkTarget != null;
    string real = link ? dir.ResolveLinkTarget(returnFinalTarget: true)!.FullName : dir.FullName;
    parents ??= new();
    if (link && (Inside(dst, real) || Holds(real, dst) || parents.Any(p => Inside(p, real))))
        throw new IOException($"{dir.FullName}: this link leads back into what is being copied.");

    // Linux/macOS: a new folder gets the source's mode, so a private folder (like a 700 ~/.ssh) is not
    // copied as a world-listable 755 one. It is created with that mode plus full owner access, so it is
    // never more open than the source while it fills and a read-only source (555) can still be filled;
    // the exact mode is set once everything is inside. A folder that already exists (a merge) keeps its own.
    UnixFileMode? mode = null;
    if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dst);
    else if (!Directory.Exists(dst))
    {
        mode = new DirectoryInfo(real).UnixFileMode;   // a link's own mode says nothing; its target's does
        Directory.CreateDirectory(dst, mode.Value | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
    bool moveContents = move && !link;
    bool complete = true;
    parents.Add(real);
    foreach (var entry in dir.GetFileSystemInfos())
        complete &= Transfer(entry, System.IO.Path.Combine(dst, entry.Name), moveContents, parents);
    parents.RemoveAt(parents.Count - 1);
    if (mode != null && !OperatingSystem.IsWindows()) File.SetUnixFileMode(dst, mode.Value);
    if (move && complete) dir.Delete();   // not recursive: it goes only once everything inside has gone
    return complete;
}

// Options for a new temp file that only this app writes. Outside Windows it is created with the mode of
// `modeOf` (when given) from the start, so its contents are never more widely readable than the
// original's; the umask may still clear bits, so callers set the exact mode before the rename.
FileStreamOptions CreateOptions(FileInfo? modeOf)
{
    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 1 };
    if (modeOf != null && !OperatingSystem.IsWindows()) options.UnixCreateMode = modeOf.UnixFileMode;
    return options;
}

// Copies a file so that Cancel works inside a large file too. It is written to a temp file beside
// `dst` and renamed over it at the end, so a cancelled or failed copy (disk full, a dropped network)
// leaves an existing `dst` as it was, on every platform. Windows: the system's own copy (Native.Copy),
// which checks Cancel after every chunk. Elsewhere: in chunks, calling Step between them. The mode
// and the modified time are copied, like File.Copy.
void CopyThroughTemp(FileInfo file, string dst)
{
    string temp = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(dst) ?? "", $".{Guid.NewGuid():N}.tmp");
    try
    {
        if (OperatingSystem.IsWindows())
            Native.Copy(file.FullName, temp, () => cancelled.IsCancellationRequested);
        else
        {
            using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
            using var output = new FileStream(temp, CreateOptions(file));
            var buffer = new byte[1 << 20];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                Step(file);
                output.Write(buffer, 0, read);
            }
        }
        Step(file);   // last point where Cancel still leaves `dst` untouched
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, file.UnixFileMode);
        File.SetLastWriteTimeUtc(temp, file.LastWriteTimeUtc);
        File.Move(temp, dst, overwrite: true);
    }
    catch
    {
        try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        throw;
    }
}

// Asks before replacing an existing file, showing the size and date of both files.
// Returns false for Skip; Cancel (or Esc) aborts the whole command.
// Called on the worker thread, so the dialog is shown through OnUi.
bool ConfirmOverwrite(FileInfo src, FileInfo dst)
{
    if (!dst.Exists) return true;
    return OnUi(() =>
    {
        if (overwriteAll) return true;
        string Line(string label, FileInfo f) =>
            $"{label,-9} {f.Length,15:N0}  {f.LastWriteTime:yyyy-MM-dd HH:mm:ss}";
        int choice = MessageBox.Query("File already exists",
            $"{dst.FullName}\n\n{Line("New:", src)}\n{Line("Existing:", dst)}",
            "Overwrite", "All", "Skip", "Cancel");
        switch (choice)
        {
            case 0: return true;
            case 1: overwriteAll = true; return true;
            case 2: return false;
            default: throw new OperationCanceledException();
        }
    });
}

// A modal dialog with one text field, used by NewFile and Rename.
// Returns the trimmed text, or null when cancelled (Esc) or left empty. Text left as `initial` comes
// back untrimmed, so Rename does not rename a name with leading or trailing spaces that was not edited.
string? AskName(string title, string initial, string okText)
{
    string? name = null;
    var input = new TextField(initial) { X = 7, Y = 1, Width = Dim.Fill(1) };
    var ok = new Button(okText, is_default: true);   // default button: Enter in the text field accepts
    var cancel = new Button("Cancel");
    ok.Clicked += () => { name = input.Text.ToString(); Application.RequestStop(); };
    cancel.Clicked += () => Application.RequestStop();

    var dialog = new Dialog(title, 60, 7);
    dialog.Add(new Label("Name:") { X = 1, Y = 1 }, input);   // added before the buttons, so the field has the focus
    dialog.AddButton(ok);
    dialog.AddButton(cancel);
    Application.Run(dialog);
    return string.IsNullOrWhiteSpace(name) ? null : name == initial ? name : name.Trim();
}

// Full path of `name` inside `dir`. Rejects "." and "..", path separators and other characters a
// file name cannot contain, so the result never points outside `dir`.
static string PathIn(string dir, string name)
{
    // An empty folder would make the path relative to the working directory.
    if (dir == "") throw new IOException("No folder is open in this panel.");
    if (name is "." or ".." || name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
        throw new IOException($"\"{name}\" is not a valid name.");
    // Windows drops a trailing dot or space without a word, so "notes." would become "notes".
    if (OperatingSystem.IsWindows() && (name.EndsWith('.') || name.EndsWith(' ')))
        throw new IOException($"\"{name}\": a name cannot end in a dot or a space on Windows.");
    // A device name (CON, NUL, COM1...) opens the device instead of a file, with or without an
    // extension ("nul.txt" too, before Windows 11). The part before the first dot is compared, with
    // trailing spaces dropped as Windows does; COM and LPT also take the superscript digits ¹ ² ³.
    if (OperatingSystem.IsWindows())
    {
        string stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        bool device = stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "0123456789¹²³".Contains(stem[3]));
        if (device)
            throw new IOException($"\"{name}\": {stem} is a device name on Windows and cannot be used.");
    }
    return System.IO.Path.Combine(dir, name);
}

// Shift+F4: create an empty text file in the active panel. A name typed without an extension gets ".txt".
void NewFile()
{
    var active = Active();     // remember before the dialog steals focus
    var passive = Passive();
    if (AskName("New text file", "", "Create") is { } name)
    {
        // Trailing dots are dropped first, so "notes." gives "notes.txt", not "notes..txt".
        // A name of dots only ("." or "..") is left for PathIn to refuse.
        if (System.IO.Path.GetExtension(name) == "" && name.TrimEnd('.') is { Length: > 0 } stem)
            name = stem + ".txt";
        try
        {
            string path = PathIn(active.Dir, name);
            new FileStream(path, FileMode.CreateNew).Dispose();   // CreateNew fails instead of emptying an existing file
            active.Reload(path);   // put the cursor on the new file
            passive.Reload();
        }
        catch (Exception ex) { MessageBox.ErrorQuery("Error", ex.Message, "OK"); }
    }
    active.SetFocus();
}

// F2: rename the file or folder under the cursor, or, when entries are marked, the marked files
// (see RenameMarked). Fails if the new name is already taken; it never replaces anything.
void Rename()
{
    var active = Active();     // remember before the dialog steals focus
    var passive = Passive();
    if (active.HasMarks) { RenameMarked(active, passive); active.SetFocus(); return; }
    var item = active.Selected;
    if (item == null) return;
    if (AskName("Rename", item.Name, "Rename") is { } name && name != item.Name)
    {
        try
        {
            string path = PathIn(active.Dir, name);
            if (item is DirectoryInfo) Directory.Move(item.FullName, path);
            else File.Move(item.FullName, path);
            active.Reload(path);   // keep the cursor on the renamed entry
            passive.Reload();
        }
        catch (Exception ex) { MessageBox.ErrorQuery("Error", ex.Message, "OK"); }
    }
    active.SetFocus();
}

// F2 with entries marked: give all marked files one name, numbered in list order and each keeping its
// own extension: "name (1).txt", "name (2).jpg", ... Marked folders are left alone (and stay marked).
// A number whose name is already taken is skipped, so nothing is replaced; a file that already has its
// numbered name stays as it is. Runs on the worker like Copy: the run stops at the first error, and
// the files not renamed stay marked.
void RenameMarked(Panel active, Panel passive)
{
    var files = active.Targets.OfType<FileInfo>().ToList();
    if (files.Count == 0)
    {
        MessageBox.ErrorQuery("Rename", "Only folders are marked. Renaming many entries skips folders.", "OK");
        return;
    }
    string initial = System.IO.Path.GetFileNameWithoutExtension(files[0].Name);
    if (AskName($"Rename {files.Count} files", initial, "Rename") is not { } name) return;

    string dir = active.Dir;
    // Windows names ignore case: a file that only differs in case from its new name is itself, not a clash.
    var same = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    var done = new List<FileInfo>();   // filled by the worker, read once it has finished
    var error = RunInBackground("Rename", () =>
    {
        int n = 0;
        foreach (var file in files)
        {
            Step(file);
            string path;
            do path = PathIn(dir, $"{name} ({++n}){file.Extension}");
            while (!string.Equals(path, file.FullName, same) && (File.Exists(path) || Directory.Exists(path)));
            // File.Move fails if the name was taken meanwhile; a case-only change is allowed.
            if (path != file.FullName) File.Move(file.FullName, path);
            done.Add(file);
        }
    });
    done.ForEach(active.Unmark);
    if (error != null && error is not OperationCanceledException) MessageBox.ErrorQuery("Error", error.Message, "OK");
    active.Reload();
    passive.Reload();
}

// F7: create a folder in the active panel.
void NewFolder()
{
    var active = Active();     // remember before the dialog steals focus
    var passive = Passive();
    if (AskName("New folder", "", "Create") is { } name)
    {
        try
        {
            string path = PathIn(active.Dir, name);
            if (Directory.Exists(path) || File.Exists(path))
                throw new IOException($"\"{name}\" already exists.");
            Directory.CreateDirectory(path);
            active.Reload(path);   // put the cursor on the new folder
            passive.Reload();
        }
        catch (Exception ex) { MessageBox.ErrorQuery("Error", ex.Message, "OK"); }
    }
    active.SetFocus();
}

// Alt+F7: find files and folders by name below the active panel's directory. The search runs on a
// background thread and the result list fills in while it runs; Enter jumps to the chosen entry.
void Find()
{
    const int Limit = 10_000;   // stop here rather than fill memory when the pattern matches everything
    var active = Active();      // remember before the dialogs steal focus
    string root = active.Dir;
    if (AskName("Find files", "", "Find") is not { } pattern) { active.SetFocus(); return; }
    // Plain text finds names that contain it; with * or ? the whole name has to match.
    if (pattern.IndexOfAny(new[] { '*', '?' }) < 0) pattern = $"*{pattern}*";
    if (pattern == "*.*") pattern = "*";   // the usual way to say "everything", including names without a dot

    var found = new List<FileSystemInfo>();   // written by the search thread, read by the UI: always lock it
    var shown = new List<FileSystemInfo>();   // UI thread only: what the list displays
    bool searching = true, closed = false;    // UI thread only
    string? failed = null;                    // UI thread only: why the search broke off, if it did
    FileSystemInfo? chosen = null;
    var cancel = new CancellationTokenSource();

    var results = new TypeSearchListView(new PathRows(shown, root)) { Width = Dim.Fill(), Height = Dim.Fill(2) };
    var state = new Label("Searching...") { AutoSize = false, Y = Pos.Bottom(results), Width = Dim.Fill(), Height = 1 };
    var go = new Button("Go to", is_default: true);
    var close = new Button("Close");
    var dialog = new Dialog($"Find \"{pattern}\" in {root}");   // no size given: 85% of the screen
    dialog.Add(results, state);   // added before the buttons, so the list has the focus
    dialog.AddButton(go);
    dialog.AddButton(close);

    void Pick()
    {
        chosen = shown.ElementAtOrDefault(results.SelectedItem);
        if (chosen != null) Application.RequestStop();
    }
    results.OpenSelectedItem += _ => Pick();   // Enter on a result
    go.Clicked += Pick;
    close.Clicked += () => Application.RequestStop();

    // Copies what the search thread has found so far into the list.
    void Refresh()
    {
        if (closed) return;
        int before = shown.Count;
        lock (found) shown.AddRange(found.GetRange(shown.Count, found.Count - shown.Count));
        if (shown.Count > before)
        {
            // Only a fresh source refreshes the ListView's type-to-search index. It also resets the
            // cursor and the scroll position, so both are put back.
            int cursor = results.SelectedItem, top = results.TopItem;
            results.Source = new PathRows(shown, root);
            results.SelectedItem = cursor;
            results.TopItem = top;
        }
        state.Text = failed != null ? $"Search failed: {failed}"
                   : searching ? $"Searching... {shown.Count} found"
                   : shown.Count >= Limit ? $"Stopped at the first {Limit} matches"
                   : $"{shown.Count} found";
        results.SetNeedsDisplay();
    }

    // The list is refreshed on a timer, not per match, so a pattern that matches thousands of entries
    // does not flood the UI thread.
    object timer = Application.MainLoop.AddTimeout(TimeSpan.FromMilliseconds(200), _ => { Refresh(); return searching; });
    Task.Run(() =>
    {
        string? error = null;
        try
        {
            FindIn(new DirectoryInfo(root), pattern, cancel.Token, e =>
            {
                lock (found) { found.Add(e); if (found.Count >= Limit) cancel.Cancel(); }
            });
        }
        catch (OperationCanceledException) { }   // dialog closed, or the limit was reached
        catch (Exception ex) { error = ex.Message; }   // unexpected: say so, rather than "Searching..." forever
        Application.MainLoop?.Invoke(() => { searching = false; failed = error; Refresh(); });
    });

    Application.Run(dialog);
    closed = true;
    cancel.Cancel();   // stop a search that is still running
    Application.MainLoop.RemoveTimeout(timer);

    if (chosen != null) active.GoTo(chosen);
    active.SetFocus();
}

// Depth-first walk that reports every entry whose name matches. Like Panel.DirSize, it skips folders
// it cannot read and does not follow links or junctions.
static void FindIn(DirectoryInfo dir, string pattern, CancellationToken stop, Action<FileSystemInfo> found)
{
    try
    {
        foreach (var e in dir.EnumerateFileSystemInfos())
        {
            stop.ThrowIfCancellationRequested();
            if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, e.Name, ignoreCase: true)) found(e);
            if (e is DirectoryInfo d && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)) FindIn(d, pattern, stop, found);
        }
    }
    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
}

// Alt+F1: switch the active panel to another drive. On Windows the root of a drive has no ".." row,
// so this is the only way from one drive to another.
void ChangeDrive()
{
    var active = Active();     // remember before the dialog steals focus
    List<string> drives;
    // IsReady can block for a long time (a disconnected mapped drive) or for good (a stale "hard" NFS
    // or CIFS mount), so every drive is asked on a worker, and one that has not answered within a
    // moment is left out rather than freezing the app. Its worker is left to finish unseen.
    try
    {
        var all = DriveInfo.GetDrives();
        var ready = all.Select(d => Task.Run(() => d.IsReady)).ToArray();
        Task.WaitAny(new[] { Task.WhenAll(ready) }, TimeSpan.FromSeconds(1.5));   // WaitAny: does not throw
        drives = all.Where((d, i) => ready[i].IsCompletedSuccessfully && ready[i].Result).Select(d => d.Name).ToList();
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
    {
        MessageBox.ErrorQuery("Error", ex.Message, "OK");
        active.SetFocus();
        return;
    }
    string? chosen = null;

    var list = new TypeSearchListView(drives) { Width = Dim.Fill(), Height = Dim.Fill(2) };
    // The drive the panel is on: the longest root its folder lies in, compared whole folder names at a
    // time. Outside Windows "/" holds every path, and "/home" must not take "/homework".
    var same = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    string Slash(string p) => System.IO.Path.EndsInDirectorySeparator(p) ? p : p + System.IO.Path.DirectorySeparatorChar;
    int current = -1;
    for (int i = 0; i < drives.Count; i++)
        if (Slash(active.Dir).StartsWith(Slash(drives[i]), same) && (current < 0 || drives[i].Length > drives[current].Length))
            current = i;
    if (current > 0) list.SelectedItem = current;
    var go = new Button("Go to", is_default: true);
    var cancel = new Button("Cancel");
    var dialog = new Dialog("Drive", 30, Math.Clamp(drives.Count, 1, 15) + 4);
    dialog.Add(list);   // added before the buttons, so the list has the focus
    dialog.AddButton(go);
    dialog.AddButton(cancel);

    void Pick()
    {
        chosen = drives.ElementAtOrDefault(list.SelectedItem);
        Application.RequestStop();
    }
    list.OpenSelectedItem += _ => Pick();   // Enter on a drive
    go.Clicked += Pick;
    cancel.Clicked += () => Application.RequestStop();

    Application.Run(dialog);
    if (chosen != null) active.ChangeDir(chosen);
    active.SetFocus();
}

// Ctrl+Left / Ctrl+Right: point one panel at the other panel's folder. The focus stays where it was.
void MirrorDir(Panel from, Panel to)
{
    var active = Active();
    if (from.Dir != to.Dir) to.ChangeDir(from.Dir);
    active.SetFocus();
}

// Ctrl+U: swap the contents of the two panels. The focus moves with the content, so the folder the
// user was working in stays the active one, now on the other side.
void SwapPanels()
{
    bool rightWasActive = right.HasFocus;
    if (Panel.Swap(left, right)) (rightWasActive ? left : right).SetFocus();
    else (rightWasActive ? right : left).SetFocus();
}

// False while Edit mode is open. The editor has the focus then, and Active() is the panel that hosts it
// and the listings are hidden, so a command would act on an entry the user cannot see. Every
// command except Quit is switched off with this; the bar draws them as disabled.
bool Browsing() => !left.IsEditMode && !right.IsEditMode;

// A narrow terminal clips the bar on the right, so the plain keys come first (they fit in 80 columns),
// then the Shift/Alt commands (up to here fits in about 120), then the Ctrl shortcuts.
// One status bar item: the command's key and label come from the key map, so settings.json can rebind it.
StatusItem Command(string id, Action run, Func<bool>? canExecute = null) =>
    new(keys[id], keys.Label(id), run, canExecute);

status = new StatusBar(new StatusItem[] {
    // Only a label: Space is fixed in the panel list (Panel.SpaceKeyListView), which gets it before the
    // bar does, so it is not in the key map. F13, like the Sort label below, is a key nobody presses.
    new(Key.F13,               "~Spc~ DSize", null),
    Command("Rename",      Rename, Browsing),
    Command("Edit",        () => EditMode(), Browsing),
    Command("Copy",        Copy, Browsing),
    Command("Move",        Move, Browsing),
    Command("NewFolder",   NewFolder, Browsing),
    Command("Settings",    EditSettings, Browsing),
    Command("Quit",        Quit),
    // The default Delete key is DeleteChar. Key.Delete is code 127, which many terminals send for
    // Backspace, so binding it would make Backspace delete.
    Command("Delete",      Delete, Browsing),
    Command("NewFile",     NewFile, Browsing),
    // Shift+Del deletes for good, skipping the Recycle Bin / Trash. On Linux and macOS the curses
    // driver reports it only thanks to CursesKeys.
    Command("Erase",       EraseTargets, Browsing),
    Command("MarkUp",      () => Active().ToggleMark(moveDown: false), Browsing),
    Command("MarkDown",    () => Active().ToggleMark(moveDown: true), Browsing),
    Command("Find",        Find, Browsing),
    Command("ChangeDrive", ChangeDrive, Browsing),
    Command("SelectAll",   () => Active().SelectAll(), Browsing),
    Command("LeftToRight", () => MirrorDir(left, right), Browsing),
    Command("RightToLeft", () => MirrorDir(right, left), Browsing),
    Command("SwapPanels",  SwapPanels, Browsing),
    new(Key.F13,               "~Sort:~",   null),
    Command("SortName",      () => Active().SetSort(SortMode.Name), Browsing),
    Command("SortExtension", () => Active().SetSort(SortMode.Extension), Browsing),
    Command("SortDate",      () => Active().SetSort(SortMode.Date), Browsing),
    Command("SortSize",      () => Active().SetSort(SortMode.Size), Browsing),
    // Reread both panels, to pick up changes made outside the app.
    Command("Reload",      () => { left.Reload(); right.Reload(); }, Browsing),
});

// Black background like the panels instead of the default grey bar. The disabled items are dark grey.
status.ColorScheme = new ColorScheme
{
    Normal = new Terminal.Gui.Attribute(Color.Gray, Color.Black),
    Focus = new Terminal.Gui.Attribute(Color.Gray, Color.Black),
    HotNormal = new Terminal.Gui.Attribute(Color.BrightCyan, Color.Black),
    HotFocus = new Terminal.Gui.Attribute(Color.BrightCyan, Color.Black),
    Disabled = new Terminal.Gui.Attribute(Color.DarkGray, Color.Black),
};

// Every way out goes through here: F10, and Ctrl+Q, which Terminal.Gui binds as its own quit key
// and handles even while the editor has the focus. The user confirms first (the question opens on
// "No", like Erase's); then unsaved changes in Edit mode are asked about.
top.Closing += e =>
{
    var back = Active();   // the dialog takes the focus; captured before it opens
    if (MessageBox.Query("Quit", "Quit 2Panels?", 1, "Yes", "No") != 0)   // Esc (-1) is No
    {
        e.Cancel = true;
        if (Viewer() is { } viewer) viewer.FocusEditMode(); else back.SetFocus();
        return;
    }
    if (!ExitEditMode(quitting: true)) e.Cancel = true;
};

// Shutdown restores the terminal, so it must run even when something throws.
try
{
    top.Add(left, right, status);
    if (keyProblems.Count > 0)
        Application.MainLoop.Invoke(() => MessageBox.ErrorQuery("Settings",
            $"{Settings.FilePath}\n\n{string.Join("\n", keyProblems)}", "OK"));
    Application.Run();
}
finally { Application.Shutdown(); }

enum SortMode { Name, Extension, Date, Size }

// A file as Edit mode read it. `Path` is the file itself (a link resolved to its target). `NewLine`
// is the file's line ending. `StampUtc` and `Length` are the file's when it was read or last saved,
// to notice a change made outside. `ViewOnlyReason` is set when a save could not keep the file intact.
record ViewedFile(string Path, string Text, System.Text.Encoding Encoding, string NewLine,
    DateTime StampUtc, long Length, string? ViewOnlyReason);

class Panel : FrameView
{
    public string Dir { get; private set; } = "";
    public SortMode Sort { get; private set; } = SortMode.Name;
    public bool Descending { get; private set; }
    // True while a Copy/Move/Delete/Edit mode worker runs (set by RunInBackground, UI thread only).
    // The panels must not be reloaded then.
    public static bool Busy;

    readonly ListView list;
    List<FileSystemInfo> items = new();
    // Folder sizes requested with Space, by full path; null while still being counted. `Partial`
    // means some subfolders could not be read, so the real size is larger.
    // Only touched on the UI thread. Replaced (not cleared) when the directory changes,
    // so a count that finishes late writes into the old, discarded dictionary.
    Dictionary<string, (long Bytes, bool Partial)?> dirSizes = new();
    // Stops the folder counts of the directory the panel has left; replaced together with dirSizes.
    CancellationTokenSource sizeStop = new();
    // Entries marked for file operations, by full path. Always a subset of `items` (Load prunes it).
    readonly HashSet<string> marked = new();
    // A folder count ended while a worker ran (Busy), so the size order is out of date. See CatchUp.
    bool resort;
    EditModeText? editMode;
    Panel? editModeReturnFocus;
    string? editModeTitle;
    string? editModeName;
    string? editModeHeading;   // the title BeginEdit set; Vim adds its mode or pending keys after it
    // While Edit mode is open this panel covers the whole width and `hiddenPanel` is out of sight.
    Panel? hiddenPanel;
    Pos? savedX;
    Dim? savedWidth;
    public bool IsEditMode => editMode != null;
    // The open file can be changed (it is not view-only).
    public bool IsEditing => editMode is { ReadOnly: false };
    public bool EditModeDirty => editMode is { ReadOnly: false, Dirty: true };
    // The viewer gives back the text it was given; false means editing would not be safe.
    public bool EditModeFaithful => editMode is { Faithful: true };
    // The viewer's text, lines joined with \n.
    public string EditModeContent => editMode?.Content ?? "";
    public void EditModeSaved(string content) => editMode?.MarkSaved(content);
    public void FocusEditMode() => editMode?.SetFocus();
    // Esc on the Edit mode bar: true when Vim used it (left Insert mode, dropped a pending command).
    public bool EditModeEsc() => editMode?.Vim?.Esc() == true;

    // Makes the open file editable, or leaves it view-only and names the reason in the title.
    public void BeginEdit(string? viewOnlyReason)
    {
        if (editMode == null) return;
        editMode.ReadOnly = viewOnlyReason != null;
        editModeHeading = viewOnlyReason == null ? $"[Edit] {editModeName}" : $"[View only: {viewOnlyReason}] {editModeName}";
        Title = editModeHeading;
        editMode.Vim?.Show();
    }

    public Panel(string dir)
    {
        list = new SpaceKeyListView(CalcSize) { Width = Dim.Fill(), Height = Dim.Fill() };
        ColorScheme = new ColorScheme
        {
            Normal = new Terminal.Gui.Attribute(Color.Gray, Color.Black),
            Focus = new Terminal.Gui.Attribute(Color.Gray, Color.Black),
            HotNormal = new Terminal.Gui.Attribute(Color.Gray, Color.Black),
            HotFocus = new Terminal.Gui.Attribute(Color.Gray, Color.Black),
            Disabled = new Terminal.Gui.Attribute(Color.Gray, Color.Black),
        };
        list.ColorScheme = new ColorScheme
        {
            Normal = new Terminal.Gui.Attribute(Color.Gray, Color.Black),
            Focus = new Terminal.Gui.Attribute(Color.Black, Color.Gray),
            // The cursor of the panel without the focus.
            HotNormal = new Terminal.Gui.Attribute(Color.Gray, Color.Black),
            HotFocus = new Terminal.Gui.Attribute(Color.Black, Color.Gray),
            Disabled = new Terminal.Gui.Attribute(Color.Gray, Color.Black),
        };
        Add(list);
        list.OpenSelectedItem += _ => Open();   // Enter
        list.RowRender += ColorRow;
        // The start folder may be unreadable. Its error is shown once; then the nearest folder that
        // can be read is taken without further messages: a parent, or else the user's own folder.
        if (!Load(dir))
        {
            var fallbacks = new List<string>();
            try
            {
                for (var up = new DirectoryInfo(dir).Parent; up != null; up = up.Parent) fallbacks.Add(up.FullName);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or System.Security.SecurityException) { }
            fallbacks.Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            foreach (string fallback in fallbacks)
                if (fallback != "" && Load(fallback, quiet: true)) break;
        }
        list.KeystrokeNavigator.TypingDelay = 1500;
    }

    // `vimCommand`: runs Vim's ex commands (:w, :q); null when Vim keys are off.
    public void ShowEditMode(FileInfo file, string text, Panel returnFocus, Panel other, Action close,
        Func<string, string?>? vimCommand)
    {
        if (editMode != null) return;
        editModeReturnFocus = returnFocus;
        editModeTitle = Title.ToString();
        editModeName = file.Name;
        editMode = new EditModeText(text, close, file.Extension)
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ReadOnly = true,
            WordWrap = false,
        };
        if (vimCommand != null) editMode.Vim = new Vim(editMode, editMode.RawKey, vimCommand, ShowVimStatus);
        list.Visible = false;
        hiddenPanel = other;
        savedX = X;
        savedWidth = Width;
        other.Visible = false;
        X = 0;
        Width = Dim.Fill();
        Title = $"[Edit mode] {file.Name}";
        Add(editMode);
        editMode.SetFocus();
    }

    void ShowVimStatus(string status)
    {
        if (editMode == null || editModeHeading == null) return;
        Title = status == "" ? editModeHeading : $"{editModeHeading}  {status}";
    }

    public void CloseEditMode()
    {
        if (editMode == null) return;
        Remove(editMode);
        editMode = null;
        list.Visible = true;
        if (hiddenPanel != null) { hiddenPanel.Visible = true; hiddenPanel = null; }
        X = savedX!;
        Width = savedWidth!;
        Title = editModeTitle!;
        editModeTitle = null;
        editModeHeading = null;
        var returnFocus = editModeReturnFocus;
        editModeReturnFocus = null;
        returnFocus?.SetFocus();
    }

    public FileSystemInfo? Selected =>
        list.SelectedItem >= 0 && list.SelectedItem < items.Count && list.SelectedItem > (HasParent ? 0 : -1)
            ? items[list.SelectedItem] : null;

    bool HasParent { get; set; }   // set by Load: the directory has a parent, so row 0 is ".."

    // What Copy/Move/Delete act on: the marked entries in list order, or the one under the cursor
    // when nothing is marked. Never contains the ".." row.
    public List<FileSystemInfo> Targets =>
        marked.Count > 0 ? items.Where(e => marked.Contains(e.FullName)).ToList()
        : Selected is { } s ? new() { s } : new();

    // Shift+Up/Down: mark or unmark the entry under the cursor, then move in the pressed direction.
    public void ToggleMark(bool moveDown)
    {
        if (Selected is { } s && !marked.Remove(s.FullName)) marked.Add(s.FullName);
        if (moveDown) list.MoveDown(); else list.MoveUp();
        list.SetNeedsDisplay();
    }

    public void SelectAll()
    {
        foreach (var entry in items.Skip(HasParent ? 1 : 0))
            marked.Add(entry.FullName);
        list.SetNeedsDisplay();
    }

    public void Unmark(FileSystemInfo entry) => marked.Remove(entry.FullName);

    public bool HasMarks => marked.Count > 0;

    // Row colours: marked rows get red text. The background is the one the ListView would
    // have used, so the cursor bar is kept. The ListView resets the colour for the next row by itself.
    void ColorRow(ListViewRowEventArgs args)
    {
        var entry = items[args.Row];
        bool isMarked = marked.Contains(entry.FullName);
        if (!isMarked && entry is not FileInfo) return;

        bool cursor = args.Row == list.SelectedItem;
        var scheme = list.ColorScheme;
        var usual = !cursor ? scheme.Normal : list.HasFocus ? scheme.Focus : scheme.HotNormal;
        // Marked rows are red; other files are cyan. The cursor bar keeps its own colours.
        if (!isMarked && cursor) return;
        args.RowAttribute = new Terminal.Gui.Attribute(isMarked ? Color.Red : Color.Cyan, usual.Background);
    }

    // Same mode again -> reverse direction; new mode -> ascending.
    public void SetSort(SortMode mode)
    {
        if (mode == Sort) Descending = !Descending;
        else { Sort = mode; Descending = false; }
        Reload();
    }

    // Reload keeps the cursor on the same file (useful after sort or copy), or moves it to `select`
    // when a full path is given. When that file is gone (deleted, moved) the cursor keeps its row.
    public void Reload(string? select = null)
    {
        if (Dir == "") return;   // no folder could be read at startup: there is nothing to read again
        Load(Dir, select ?? Selected?.FullName, list.SelectedItem);
    }

    // Does the re-sort that a folder count had to skip while a worker ran. Called once the worker has ended.
    public void CatchUp()
    {
        if (resort) Reload();
    }

    // What a panel shows, as far as Swap carries it over. Counted folder sizes are not carried:
    // a count still running reports to the panel that started it.
    record View(string Dir, SortMode Sort, bool Descending, string? Selected, int Row, int Top, string[] Marks);

    View Snapshot() => new(Dir, Sort, Descending, Selected?.FullName, list.SelectedItem, list.TopItem, marked.ToArray());

    // Shows `v` through Load. Returns false, with the panel as it was, when the folder cannot be read.
    bool Show(View v)
    {
        var (sort, descending, marks) = (Sort, Descending, marked.ToArray());
        Sort = v.Sort; Descending = v.Descending;
        marked.Clear(); marked.UnionWith(v.Marks);   // Load drops the marks of entries that are gone
        if (!Load(v.Dir, v.Selected, v.Row))
        {
            Sort = sort; Descending = descending;
            marked.Clear(); marked.UnionWith(marks);
            return false;
        }
        if (items.Count > 0) list.TopItem = Math.Clamp(v.Top, 0, items.Count - 1);
        list.EnsureSelectedItemVisible();
        return true;
    }

    // Ctrl+U: exchange folder, sort order, cursor, scroll position and marks between two panels.
    // Returns false when it could not be done; both panels then show what they showed before.
    public static bool Swap(Panel a, Panel b)
    {
        if (a.Dir == "" || b.Dir == "") return false;   // a panel with no readable folder has nothing to give
        var (va, vb) = (a.Snapshot(), b.Snapshot());
        if (!a.Show(vb)) return false;
        if (b.Show(va)) return true;
        a.Show(va);   // put `a` back; if even that fails, it keeps b's folder, which is still valid
        return false;
    }

    // Show another directory (used by the drive list).
    public void ChangeDir(string dir) => Load(dir);

    // Show the folder that contains `entry`, with the cursor on it (used by Find).
    public void GoTo(FileSystemInfo entry)
    {
        if (System.IO.Path.GetDirectoryName(entry.FullName) is { } parent) Load(parent, entry.FullName);
    }

    // Space: count the size of the folder under the cursor in the background and show it in the size
    // column. Pressing Space again recounts. On a file or the ".." row it does nothing.
    public void CalcSize()
    {
        if (Selected is not DirectoryInfo dir) return;
        string path = dir.FullName;
        if (dirSizes.TryGetValue(path, out var known) && known == null) return;   // already counting

        var sizes = dirSizes;
        var stop = sizeStop.Token;
        sizes[path] = null;
        list.SetNeedsDisplay();
        Task.Run(() =>
        {
            long total = 0;
            bool partial = false;
            Exception? error = null;
            // A link or junction is not followed, here as below it: it holds nothing itself.
            try { total = dir.Attributes.HasFlag(FileAttributes.ReparsePoint) ? 0 : DirSize(dir, ref partial, stop); }
            catch (OperationCanceledException) { return; }   // the panel left the folder: nobody wants the number
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or System.Security.SecurityException or OverflowException)
            {
                error = ex;
            }
            Application.MainLoop?.Invoke(() =>
            {
                if (error == null) sizes[path] = (total, partial); else sizes.Remove(path);
                if (sizes != dirSizes) return;   // the panel has moved to another directory
                // A new size changes the order when sorting by size; Reload keeps the cursor on its entry.
                // Not while a worker runs: it is done when the command ends (a reload there, or CatchUp).
                if (Sort != SortMode.Size) list.SetNeedsDisplay();
                else if (Busy) { resort = true; list.SetNeedsDisplay(); }
                else Reload();
                if (error != null) MessageBox.ErrorQuery("Directory size", error.Message, "OK");
            });
        });
    }

    // Total size of all files below a folder. Links and junctions are not followed (CalcSize checks
    // `dir` itself). A subfolder that
    // cannot be read is left out and sets `partial`; only `dir` itself being unreadable is an error.
    static long DirSize(DirectoryInfo dir, ref bool partial, CancellationToken stop)
    {
        long total = 0;
        foreach (var e in dir.EnumerateFileSystemInfos())
        {
            stop.ThrowIfCancellationRequested();
            if (e is FileInfo f) total = checked(total + f.Length);
            else if (e is DirectoryInfo d && !d.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                try { total = checked(total + DirSize(d, ref partial, stop)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           or System.Security.SecurityException)
                {
                    partial = true;
                }
            }
        }
        return total;
    }

    // Reads a directory on a worker thread, so a huge or slow (network) folder does not freeze the
    // app. A read that takes longer than a moment gets a dialog with a Cancel button. A read cannot
    // be interrupted, so Cancel (or Esc) only stops waiting: null is returned and the read is left to
    // finish unseen. A folder that is gone (deleted or moved from the other panel) is replaced by
    // the nearest parent left. Errors of the read are thrown here, on the UI thread.
    static (DirectoryInfo Dir, DirectoryInfo[] Folders, FileInfo[] Files)? Read(string dir)
    {
        var read = Task.Run(() =>
        {
            var di = new DirectoryInfo(dir);
            while (!di.Exists && di.Parent is { } up) di = up;
            return (di, di.GetDirectories(), di.GetFiles());
        });
        if (Task.WaitAny(new Task[] { read }, 200) < 0)   // WaitAny, because Wait would throw the read's error wrapped
        {
            var dialog = new Dialog("Reading", 70, 7);
            var cancel = new Button("Cancel");
            cancel.Clicked += () => Application.RequestStop();
            dialog.Add(new Label(dir) { AutoSize = false, X = 1, Y = 1, Width = Dim.Fill(1), Height = 1 });
            dialog.AddButton(cancel);
            // RequestStop closes whatever dialog is on top, so wait until it is this one.
            object timer = Application.MainLoop.AddTimeout(TimeSpan.FromMilliseconds(100), _ =>
            {
                if (!read.IsCompleted || Application.Current != dialog) return true;
                Application.RequestStop();
                return false;
            });
            Application.Run(dialog);
            Application.MainLoop.RemoveTimeout(timer);
            if (!read.IsCompleted) return null;
        }
        return read.GetAwaiter().GetResult();
    }

    // `fallbackRow` is where the cursor goes when `selectPath` is not in the new listing.
    // Returns false when the panel was left as it was: the folder could not be read (an error box
    // says why, unless `quiet`), or the user cancelled a slow read.
    bool Load(string dir, string? selectPath = null, int fallbackRow = 0, bool quiet = false)
    {
        try
        {
            if (Read(dir) is not var (di, folders, files)) return false;
            if (!string.Equals(di.FullName, new DirectoryInfo(dir).FullName)) fallbackRow = 0;   // moved up to a parent
            // Folders always stay above files (like Far); each group is sorted by the chosen mode.
            var entries = Order(folders).Cast<FileSystemInfo>()
                .Concat(Order(files)).ToList();
            marked.IntersectWith(entries.Select(e => e.FullName));   // drop marks of entries that are gone
            if (di.Parent != null) entries.Insert(0, di.Parent);

            items = entries;
            resort = false;
            if (di.FullName != Dir)   // counted sizes survive a Reload, not a move
            {
                sizeStop.Cancel();   // counts still running for the old folder stop
                sizeStop = new();
                dirSizes = new();
            }
            Dir = di.FullName;
            HasParent = di.Parent != null;
            // A folder count that ends during Edit mode can reload this panel: the viewer keeps its
            // title, and the new one is shown when it closes.
            string title = $"[{Sort} {(Descending ? "↓" : "↑")}] {Dir}";
            if (editMode == null) Title = title; else editModeTitle = title;
            list.Source = new Rows(this);   // a fresh source also refreshes the type-to-search index

            int idx = selectPath == null ? -1 : items.FindIndex(e => e.FullName == selectPath);
            list.SelectedItem = idx >= 0 ? idx : Math.Clamp(fallbackRow, 0, Math.Max(items.Count - 1, 0));
            list.EnsureSelectedItemVisible();
            return true;
        }
        catch (Exception ex)
        {
            if (!quiet) MessageBox.ErrorQuery("Error", ex.Message, "OK");
            return false;
        }
    }

    const int SizeWidth = 8;   // widest values are "1023.9 M" and ">1023.9M"

    string DisplayName(int i) =>
        i == 0 && HasParent ? ".." : items[i] is DirectoryInfo ? $"/{items[i].Name}/" : items[i].Name;

    string SearchName(int i) => i == 0 && HasParent ? ".." : items[i].Name;

    // One row fitted to the panel width: name (takes whatever is left) | size | date.
    string Row(int i, int width)
    {
        var e = items[i];
        bool up = i == 0 && HasParent;
        // Narrow panels drop the time so the name keeps some room.
        string dateFormat = width >= 56 ? "yyyy-MM-dd HH:mm" : "yyyy-MM-dd";
        int dateWidth = dateFormat.Length;   // both formats print exactly as many characters as they have
        string size = up ? "<UP>" : "<ERR>";
        string date = "";
        try
        {
            size = up ? "<UP>"
                : e is FileInfo f ? Size(f.Length)
                : !dirSizes.TryGetValue(e.FullName, out var counted) ? "<DIR>"
                : counted is not var (bytes, partial) ? "..."
                // Some subfolders could not be read: "more than", without the space so it still fits.
                : partial ? ">" + Size(bytes).Replace(" ", "") : Size(bytes);
            date = up ? "" : e.LastWriteTime.ToString(dateFormat);
        }
        // Any error, not only file-system ones: a date outside .NET's range (a file touched to year
        // 5000000, say) throws ArgumentOutOfRangeException, and an exception here would end the app.
        catch (Exception)
        {
            size = "<ERR>";
        }

        int nameWidth = Math.Max(width - SizeWidth - dateWidth - 3, 1);
        char mark = marked.Contains(e.FullName) ? '*' : ' ';   // first column: marked entry
        return $"{mark}{Fit(DisplayName(i), nameWidth)} {size,SizeWidth} {date.PadRight(dateWidth)}";
    }

    // Screen columns a character takes: 2 for wide ones (CJK, most emoji), 0 for combining marks.
    static int Columns(System.Text.Rune r) => Math.Max(Rune.ColumnWidth((uint)r.Value), 0);

    // Cuts (with "…") or pads `text` to exactly `width` screen columns, so the columns after the name
    // line up whatever characters the name has.
    static string Fit(string text, int width)
    {
        int used = text.EnumerateRunes().Sum(Columns);
        if (used > width)
        {
            var cut = new System.Text.StringBuilder();
            used = 1;   // the "…"
            foreach (var r in text.EnumerateRunes())
            {
                if (used + Columns(r) > width) break;
                cut.Append(r.ToString());
                used += Columns(r);
            }
            text = cut + "…";
        }
        return text + new string(' ', Math.Max(width - used, 0));
    }

    // Like Fit, but cuts at the start (with "…"), so the end of a path, the file name, stays visible.
    public static string FitEnd(string text, int width)
    {
        var runes = text.EnumerateRunes().ToList();
        int used = runes.Sum(Columns);
        if (used > width)
        {
            used = 1;   // the "…"
            int from = runes.Count;
            while (from > 0 && used + Columns(runes[from - 1]) <= width) used += Columns(runes[--from]);
            text = "…" + string.Concat(runes.Skip(from));
        }
        return text + new string(' ', Math.Max(width - used, 0));
    }

    static string Size(long bytes)
    {
        string[] units = { "B", "K", "M", "G", "T" };
        double value = bytes;
        int u = 0;
        while (value >= 1024 && u < units.Length - 1) { value /= 1024; u++; }
        return u == 0 ? $"{bytes} B" : $"{value:0.0} {units[u]}";
    }

    // Draws the rows straight from `items` at paint time, so the columns always fit the current width.
    class Rows(Panel panel) : IListDataSource
    {
        public int Count => panel.items.Count;
        public int Length => 0;   // rows are fitted to the width, so there is nothing to scroll sideways
        // ListView's built-in marking is not used; marks live in Panel.marked and are drawn by Row.
        public bool IsMarked(int item) => false;
        public void SetMark(int item, bool value) { }

        // Used by the ListView for type-to-search.
        public System.Collections.IList ToList() =>
            Enumerable.Range(0, Count).Select(panel.SearchName).ToList();

        public void Render(ListView container, ConsoleDriver driver, bool selected, int item, int col, int line, int width, int start = 0)
        {
            container.Move(col, line);
            driver.AddStr(panel.Row(item, width));
        }
    }

    IEnumerable<T> Order<T>(IEnumerable<T> src) where T : FileSystemInfo
    {
        IOrderedEnumerable<T> sorted = Sort switch
        {
            SortMode.Extension => By(src, e => e.Extension.ToLowerInvariant()),
            // Metadata can fail to read (a link whose target is gone, outside Windows). Such an entry
            // sorts as the oldest or smallest; its row shows <ERR>.
            SortMode.Date      => By(src, e => Try(() => e.LastWriteTime, DateTime.MinValue)),
            // Folders sort by their counted size (Space); not counted yet means 0.
            SortMode.Size      => By(src, e => e is FileInfo f ? Try(() => f.Length, 0L) : dirSizes.GetValueOrDefault(e.FullName)?.Bytes ?? 0L),
            _                  => By(src, e => e.Name.ToLowerInvariant()),
        };
        // Tie-breaker: equal keys are always listed A→Z by name.
        return sorted.ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase);
    }

    // `read`, or `fallback` when the entry's metadata cannot be read (the errors Row shows as <ERR>),
    // including a date outside .NET's range.
    static T Try<T>(Func<T> read, T fallback)
    {
        try { return read(); }
        catch (Exception) { return fallback; }
    }

    IOrderedEnumerable<T> By<T, TKey>(IEnumerable<T> src, Func<T, TKey> key) =>
        Descending ? src.OrderByDescending(key) : src.OrderBy(key);

    void Open()
    {
        var item = items.ElementAtOrDefault(list.SelectedItem);
        if (item is DirectoryInfo d)
        {
            bool goingUp = list.SelectedItem == 0 && HasParent;
            // When going up via "..", put the cursor on the folder we just left.
            Load(d.FullName, goingUp ? Dir : null);
        }
        else if (item is FileInfo f)
        {
            // Fails when the file is gone, has no handler, or an elevation prompt is declined.
            try
            {
                if (OperatingSystem.IsWindows())
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(f.FullName) { UseShellExecute = true })?.Dispose();
                else OpenOutside(f);
            }
            catch (Exception ex) { MessageBox.ErrorQuery("Error", ex.Message, "OK"); }
        }
    }

    // Linux and macOS: shell-executing a file with the executable bit runs it, attached to this very
    // terminal, so its output would draw over the panels and it would read the keyboard along with the
    // app. The desktop's opener (xdg-open, or open on macOS) is run instead, away from the terminal, so
    // a script is handed to its application rather than run.
    // The opener is started through /bin/sh, which points its stdin and stdout at /dev/null and its
    // stderr at a temp file before exec'ing it. The application the opener starts inherits those, not
    // pipes held by 2Panels: an inherited pipe would kill it with SIGPIPE on its next console write
    // once 2Panels has quit (GTK and Electron apps often write). The file and the path are passed as
    // arguments, never spliced into the script. The opener's complaint (the temp file) is shown when it
    // fails. It is waited for in the background: the opener may stay until the application it started
    // exits.
    static void OpenOutside(FileInfo f)
    {
        string tool = OperatingSystem.IsMacOS() ? "open" : "xdg-open";
        string errors = Path.GetTempFileName();
        var start = new System.Diagnostics.ProcessStartInfo("/bin/sh")
            { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        // $0 = tool, $1 = file, $2 = error file. The sh's own pipes are replaced before the exec.
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("exec 2>\"$2\" </dev/null >/dev/null; exec \"$0\" \"$1\"");
        start.ArgumentList.Add(tool);
        start.ArgumentList.Add(f.FullName);
        start.ArgumentList.Add(errors);
        System.Diagnostics.Process? process;
        try { process = System.Diagnostics.Process.Start(start); }
        catch (System.ComponentModel.Win32Exception) { process = null; }
        if (process == null)
        {
            try { File.Delete(errors); } catch (Exception) { }
            throw new PlatformNotSupportedException("Cannot open files: /bin/sh could not be started.");
        }
        process.StandardInput.Close();
        Task.Run(() =>
        {
            using (process)
            {
                string complaint = "";
                try
                {
                    // The pipes close at the first exec; drained so the reads end.
                    process.StandardOutput.ReadToEnd();
                    process.StandardError.ReadToEnd();
                    process.WaitForExit();
                    if (process.ExitCode == 0) return;
                    try { complaint = File.ReadAllText(errors).Trim(); } catch (Exception) { }
                }
                finally { try { File.Delete(errors); } catch (Exception) { } }
                string message = process.ExitCode == 127 ? $"Cannot open files: {tool} was not found."
                               : complaint == ""         ? $"{f.Name}: {tool} failed with exit code {process.ExitCode}."
                                                         : $"{f.Name}: {complaint}";
                Application.MainLoop?.Invoke(() => MessageBox.ErrorQuery("Error", message, "OK"));
            }
        });
    }

    // Space counts the folder under the cursor (CalcSize, which ignores files). It is fixed here, not in
    // the key map: the list gets Space before the status bar, and ListView would otherwise take it as
    // type-to-search input. KeyMap.Allowed refuses plain Space for that reason.
    sealed class SpaceKeyListView(Action onSpace) : TypeSearchListView
    {
        public override bool ProcessKey(KeyEvent keyEvent)
        {
            if (keyEvent.Key != Key.Space) return base.ProcessKey(keyEvent);
            onSpace();
            return true;
        }
    }
}

// A ListView whose type-to-search works whatever the lock keys are. Terminal.Gui ignores a typed
// character while NumLock, CapsLock or ScrollLock is on, so the lock flags are dropped from the key
// before the ListView sees it. The key itself and Shift/Ctrl/Alt are passed on unchanged.
class TypeSearchListView : ListView
{
    public TypeSearchListView() { }
    public TypeSearchListView(System.Collections.IList source) : base(source) { }
    public TypeSearchListView(IListDataSource source) : base(source) { }

    public override bool ProcessKey(KeyEvent keyEvent)
    {
        if (keyEvent.IsCapslock || keyEvent.IsNumlock || keyEvent.IsScrolllock)
            keyEvent = new KeyEvent(keyEvent.Key, new KeyModifiers
            {
                Shift = keyEvent.IsShift, Ctrl = keyEvent.IsCtrl, Alt = keyEvent.IsAlt,
            });
        return base.ProcessKey(keyEvent);
    }
}

class EditModeText : TextView
{
    readonly Action close;
    string saved;   // Content as loaded or last saved
    readonly Syntax? syntax;

    // Syntax colours. TextView asks for the colour of each cell in turn (idx rises along a line), so the
    // line is tokenized once per pass and the result kept. Colouring is per line: a block comment or
    // string that spans lines is not carried over. Painting must not throw, so any error means plain text.
    char[] lineChars = Array.Empty<char>();
    Color?[] lineColors = Array.Empty<Color?>();
    List<Rune>? lineRef;
    int lastIdx;

    // Without curses (NetDriver) the driver's cursor visibility gets stuck on Invisible: EnsureCursorVisibility
    // overwrites the saved state, and TextView only tells the driver when its own wish changes. The driver
    // then hides the cursor on every refresh. Re-assert the wish while focused; the curses driver already
    // agrees, so this writes nothing there.
    public override void PositionCursor()
    {
        base.PositionCursor();
        if (HasFocus && (!Driver.GetCursorVisibility(out var current) || current != DesiredCursorVisibility))
            Driver.SetCursorVisibility(DesiredCursorVisibility);
    }

    protected override void SetNormalColor(List<Rune> line, int idx)
    {
        base.SetNormalColor(line, idx);
        Paint(line, idx, ColorScheme.Normal.Background);
    }

    protected override void SetReadOnlyColor(List<Rune> line, int idx)
    {
        base.SetReadOnlyColor(line, idx);
        Paint(line, idx, ColorScheme.Focus.Background);
    }

    void Paint(List<Rune> line, int idx, Color background)
    {
        if (syntax == null) return;
        try
        {
            if (!ReferenceEquals(line, lineRef) || idx <= lastIdx || line.Count != lineChars.Length
                || idx >= line.Count || lineChars[idx] != Ch(line[idx]))
            {
                lineChars = new char[line.Count];
                for (int i = 0; i < lineChars.Length; i++) lineChars[i] = Ch(line[i]);
                lineColors = syntax.Tokenize(lineChars);
                lineRef = line;
            }
            lastIdx = idx;
            if (idx < lineColors.Length && lineColors[idx] is { } color)
                Driver.SetAttribute(new Terminal.Gui.Attribute(color, background));
        }
        catch { }
    }

    static char Ch(Rune r) => r.Value < 0x10000 ? (char)r.Value : '�';

    public EditModeText(string text, Action close, string extension)
    {
        syntax = Syntax.For(extension);
        Text = text;
        this.close = close;
        saved = Content;
        Faithful = saved == Normalize(text);
    }

    // TextView joins lines with the platform's line ending whatever the text had; \n is used here.
    public string Content => Normalize(Text.ToString() ?? "");
    // False when TextView did not keep the text as given (it mishandles a lone \r, for one).
    public bool Faithful { get; }
    public bool Dirty => Content != saved;
    public void MarkSaved(string content) => saved = content;
    static string Normalize(string text) => text.Replace("\r\n", "\n");

    // Vim keys (see Vim); null when they are off.
    public Vim? Vim { get; set; }
    // The key as TextView alone handles it, for Vim's arrows, undo and redo.
    public bool RawKey(KeyEvent keyEvent) => base.ProcessKey(keyEvent);

    public override bool ProcessKey(KeyEvent keyEvent)
    {
        if (keyEvent.Key == Key.Esc)
        {
            if (Vim?.Esc() != true) close();
            return true;
        }
        if (Vim != null && Vim.ProcessKey(keyEvent)) return true;
        return base.ProcessKey(keyEvent);
    }
}

// Rules for colouring one kind of file, chosen by its extension. Plain text has none.
class Syntax
{
    string? comment;        // Line comment prefix
    bool blockComments;     // /* ... */ on one line
    bool tags;              // <...> markup
    bool markdown;          // Markdown: its own line rules, see TokenizeMarkdown
    string quotes = "\"'";
    HashSet<string> words = new();

    static Syntax Make(string? comment, string keywords, bool block = false, bool tags = false,
        string quotes = "\"'", bool ignoreCase = false) => new()
    {
        comment = comment, blockComments = block, tags = tags, quotes = quotes,
        words = new HashSet<string>(keywords.Split(' ', StringSplitOptions.RemoveEmptyEntries),
            ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal),
    };

    const string CKeys = "abstract as async await base bool break byte case catch char checked class const continue decimal default delegate do double else enum event explicit extern false finally fixed float for foreach goto if implicit in int interface internal is lock long namespace new null object operator out override params private protected public readonly record ref return sbyte sealed short sizeof static string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using var virtual void volatile while yield get set init where when with";
    const string JsKeys = "async await break case catch class const continue debugger default delete do else enum export extends false finally for from function if import in instanceof interface let new null of private protected public readonly return static super switch this throw true try type typeof undefined var void while with yield";
    const string GoRustKeys = "as async await break case chan const continue crate default defer else enum extern false fn for func go if impl import in interface let loop map match mod move mut package pub range ref return select self static struct switch trait true type unsafe use var where while";
    const string JavaKeys = "abstract boolean break byte case catch char class const continue default do double else enum extends false final finally float for if implements import instanceof int interface long new null package private protected public return short static super switch this throw throws true try void volatile while";
    const string CppKeys = "auto bool break case catch char class const constexpr continue default delete do double else enum extern false float for friend goto if inline int long namespace new nullptr operator private protected public register return short signed sizeof static struct switch template this throw true try typedef typename union unsigned using virtual void volatile while";
    const string PyKeys = "False None True and as assert async await break class continue def del elif else except finally for from global if import in is lambda nonlocal not or pass raise return try while with yield self";
    const string ShKeys = "if then else elif fi for while until do done case esac in function return exit local export set unset echo cd source true false";
    const string PsKeys = "begin break catch class continue data do dynamicparam else elseif end exit filter finally for foreach from function if in param process return switch throw trap try until using var while $true $false $null";
    const string SqlKeys = "select from where insert into values update set delete create alter drop table index view join inner left right outer full on group by order having limit offset union all distinct as and or not null is in like between exists case when then else end primary key foreign references default";
    const string JsonKeys = "true false null";
    const string YamlKeys = "true false null yes no on off";

    static readonly Dictionary<string, Syntax> map = Build();

    static Dictionary<string, Syntax> Build()
    {
        var d = new Dictionary<string, Syntax>(StringComparer.OrdinalIgnoreCase);
        void Add(string exts, Syntax s) { foreach (var e in exts.Split(' ')) d["." + e] = s; }
        Add("cs csx", Make("//", CKeys, block: true));
        Add("js jsx mjs cjs ts tsx", Make("//", JsKeys, block: true, quotes: "\"'`"));
        Add("go rs", Make("//", GoRustKeys, block: true, quotes: "\"'`"));
        Add("java kt", Make("//", JavaKeys, block: true));
        Add("c h cpp hpp cc cxx", Make("//", CppKeys, block: true));
        Add("css scss", Make(null, "", block: true));
        Add("py", Make("#", PyKeys));
        Add("sh bash zsh", Make("#", ShKeys));
        Add("ps1 psm1", Make("#", PsKeys, ignoreCase: true));
        Add("yml yaml toml ini conf", Make("#", YamlKeys, ignoreCase: true));
        Add("sql", Make("--", SqlKeys, ignoreCase: true));
        Add("json jsonc", Make("//", JsonKeys, quotes: "\""));
        Add("xml html htm xaml csproj props targets config svg", Make(null, "", tags: true));
        Add("md markdown mdx", new Syntax { markdown = true });
        return d;
    }

    public static Syntax? For(string extension) => map.GetValueOrDefault(extension);

    static readonly Color KeywordColor = Color.Cyan, CommentColor = Color.Green, StringColor = Color.Brown,
        NumberColor = Color.Magenta, TagColor = Color.Cyan;

    // One colour per character of the line, null for the normal colour.
    public Color?[] Tokenize(char[] s)
    {
        if (markdown) return TokenizeMarkdown(s);
        var colors = new Color?[s.Length];
        string text = new(s);
        bool inTag = false;
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (comment != null && string.CompareOrdinal(text, i, comment, 0, comment.Length) == 0)
            {
                Array.Fill(colors, CommentColor, i, s.Length - i);
                break;
            }
            if (blockComments && string.CompareOrdinal(text, i, "/*", 0, 2) == 0)
            {
                int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? s.Length : end + 2;
                Array.Fill(colors, CommentColor, i, end - i);
                i = end;
                continue;
            }
            if (tags && !inTag && string.CompareOrdinal(text, i, "<!--", 0, 4) == 0)
            {
                int end = text.IndexOf("-->", i + 4, StringComparison.Ordinal);
                end = end < 0 ? s.Length : end + 3;
                Array.Fill(colors, CommentColor, i, end - i);
                i = end;
                continue;
            }
            if (quotes.Contains(c) && (!tags || inTag))
            {
                int j = i + 1;
                while (j < s.Length && s[j] != c) j += s[j] == '\\' ? 2 : 1;
                j = Math.Min(j + 1, s.Length);
                Array.Fill(colors, StringColor, i, j - i);
                i = j;
                continue;
            }
            if (tags)
            {
                if (c == '<') inTag = true;
                if (inTag) colors[i] = TagColor;
                if (c == '>') inTag = false;
                i++;
                continue;
            }
            if (char.IsDigit(c) && (i == 0 || !(char.IsLetterOrDigit(s[i - 1]) || s[i - 1] == '_')))
            {
                int j = i;
                while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] == '.' || s[j] == '_')) j++;
                Array.Fill(colors, NumberColor, i, j - i);
                i = j;
                continue;
            }
            if (char.IsLetter(c) || c == '_' || c == '$')
            {
                int j = i + 1;
                while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] == '_')) j++;
                if (words.Contains(text.Substring(i, j - i))) Array.Fill(colors, KeywordColor, i, j - i);
                i = j;
                continue;
            }
            i++;
        }
        return colors;
    }

    static readonly Color MdHeading = Color.BrightYellow, MdCode = Color.Brown, MdQuote = Color.Green,
        MdMarker = Color.Magenta, MdEmphasis = Color.White, MdLink = Color.Cyan, MdUrl = Color.BrightBlue;

    // Markdown, one line at a time like the rest: a line inside a fenced code block is not known to be
    // code, only the ``` fence lines themselves are coloured. Block rules (fence, heading, rule, quote)
    // colour the whole line; otherwise a list marker is coloured and the line is scanned for inline code,
    // emphasis and links.
    static Color?[] TokenizeMarkdown(char[] s)
    {
        var colors = new Color?[s.Length];
        string text = new(s);
        int start = 0;
        while (start < s.Length && (s[start] == ' ' || s[start] == '\t')) start++;
        string rest = text[start..];
        void Fill(Color c, int from, int to) => Array.Fill(colors, c, from, to - from);

        if (rest.StartsWith("```") || rest.StartsWith("~~~")) { Fill(MdCode, start, s.Length); return colors; }
        if (rest.StartsWith('#'))
        {
            int h = 0;
            while (h < rest.Length && rest[h] == '#') h++;
            if (h <= 6 && (h == rest.Length || rest[h] == ' ')) { Fill(MdHeading, start, s.Length); return colors; }
        }
        string bare = rest.Replace(" ", "").TrimEnd('\t');
        if (bare.Length >= 3 && "-*_=".Contains(bare[0]) && bare.All(ch => ch == bare[0]))
        {
            Fill(MdMarker, start, s.Length);   // Horizontal rule or setext heading underline
            return colors;
        }
        if (rest.StartsWith('>')) { Fill(MdQuote, start, s.Length); return colors; }

        int i = start;
        if (rest.Length >= 2 && "-*+".Contains(rest[0]) && rest[1] == ' ') i = start + 1;
        else
        {
            int d = 0;
            while (d < rest.Length && char.IsDigit(rest[d])) d++;
            if (d > 0 && d < 10 && d + 1 < rest.Length && (rest[d] == '.' || rest[d] == ')') && rest[d + 1] == ' ')
                i = start + d + 1;
        }
        if (i > start) Fill(MdMarker, start, i);

        while (i < s.Length)
        {
            char c = s[i];
            if (c == '\\') { i += 2; continue; }
            if (c == '`')
            {
                int n = 0;
                while (i + n < s.Length && s[i + n] == '`') n++;
                int end = text.IndexOf(new string('`', n), i + n, StringComparison.Ordinal);
                end = end < 0 ? s.Length : end + n;
                Fill(MdCode, i, end);
                i = end;
                continue;
            }
            if ((c == '*' || c == '_') && (c == '*' || i == 0 || !char.IsLetterOrDigit(s[i - 1])))
            {
                int n = 0;
                while (i + n < s.Length && s[i + n] == c && n < 3) n++;
                string run = new(c, n);
                int end = i + n < s.Length && s[i + n] != ' '
                    ? text.IndexOf(run, i + n + 1, StringComparison.Ordinal) : -1;
                // A closing '_' run must not sit inside a word (snake_case is not emphasis).
                if (end > 0 && s[end - 1] != ' '
                    && (c == '*' || end + n >= s.Length || !char.IsLetterOrDigit(s[end + n])))
                {
                    Fill(MdEmphasis, i, end + n);
                    i = end + n;
                    continue;
                }
                i += n;
                continue;
            }
            if (c == '[' || (c == '!' && i + 1 < s.Length && s[i + 1] == '['))
            {
                int open = c == '[' ? i : i + 1;
                int close = text.IndexOf(']', open + 1);
                if (close > 0 && close + 1 < s.Length && s[close + 1] == '(')
                {
                    int paren = text.IndexOf(')', close + 2);
                    if (paren > 0)
                    {
                        Fill(MdLink, i, close + 1);
                        Fill(MdUrl, close + 1, paren + 1);
                        i = paren + 1;
                        continue;
                    }
                }
            }
            i++;
        }
        return colors;
    }
}

// Linux and macOS: makes Ctrl/Alt/Shift with the arrows, Home, End, PgUp, PgDn and Delete reach the app.
// Terminal.Gui v1's curses driver expects these keys as fixed ncurses codes (Ctrl+Left = 545, and so
// on), but ncurses numbers them at run time from the terminfo entry, and the numbers differ between
// ncurses versions and TERM values: ncurses 6.6 with xterm-256color gives Ctrl+Left 554. With the
// wrong code the key arrives as an unknown one, so Ctrl+Left/Right did nothing. define_key binds each
// xterm sequence to the code Terminal.Gui expects, and Konsole's form of F1-F4 with a modifier (see
// below). Any failure leaves the keys as they were.
static class CursesKeys
{
    delegate int DefineKey(string sequence, int code);

    public static void Fix()
    {
        if (OperatingSystem.IsWindows() || Application.Driver?.GetType().Name != "CursesDriver") return;
        try
        {
            // The same library Terminal.Gui loaded, so the same ncurses screen.
            string[] names = OperatingSystem.IsMacOS()
                ? new[] { "libncurses.dylib" }
                : new[] { "libncursesw.so.6", "libncursesw.so.5" };
            IntPtr lib = IntPtr.Zero;
            foreach (var name in names)
                if (System.Runtime.InteropServices.NativeLibrary.TryLoad(name, out lib)) break;
            if (lib == IntPtr.Zero) return;
            var define = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<DefineKey>(
                System.Runtime.InteropServices.NativeLibrary.GetExport(lib, "define_key"));

            // xterm modifier parameter: 3 Alt, 4 Shift+Alt, 5 Ctrl, 6 Shift+Ctrl, 7 Ctrl+Alt.
            // Codes from Terminal.Gui's Unix.Terminal.Curses constants; 0 where it has none.
            //             Alt  Sh+Alt Ctrl Sh+Ctrl Ctrl+Alt
            Bind(define, "\x1b[1;{0}D", 543, 544, 545, 546, 0);     // Left
            Bind(define, "\x1b[1;{0}C", 558, 559, 560, 561, 0);     // Right
            Bind(define, "\x1b[1;{0}A", 564, 565, 566, 567, 0);     // Up
            Bind(define, "\x1b[1;{0}B", 523, 524, 525, 526, 0);     // Down
            Bind(define, "\x1b[1;{0}H", 533, 534, 535, 536, 537);   // Home
            Bind(define, "\x1b[1;{0}F", 528, 529, 530, 531, 532);   // End
            Bind(define, "\x1b[5;{0}~", 553, 554, 555, 556, 557);   // PgUp
            Bind(define, "\x1b[6;{0}~", 548, 549, 550, 551, 552);   // PgDn

            // F1-F4 with a modifier. xterm sends "ESC [1;2S" for Shift+F4, which terminfo knows; Konsole
            // sends "ESC O2S", which ncurses does not, so it dropped "ESC O2" and passed a plain "S"
            // (type-to-search): Shift+F4, Ctrl+F4, Alt+F1 did nothing. Bind that form to the codes the
            // xterm form gets, KEY_F(n) shifted by 12 per modifier step, which Terminal.Gui maps back.
            //                                  Shift Alt  Sh+Alt  Ctrl  Sh+Ctrl
            foreach (var (mod, offset) in new[] { (2, 12), (3, 48), (4, 60), (5, 24), (6, 36) })
                for (int f = 1; f <= 4; f++)
                    if (264 + f + offset <= 327)   // KEY_F0 = 264; past KEY_F(63) are other keys (Shift+Alt+F4)
                        define($"\x1bO{mod}{(char)('O' + f)}", 264 + f + offset);   // P Q R S

            // Delete with a modifier ("ESC [3;2~" is Shift+Del). ncurses gives these codes Terminal.Gui
            // does not know: Shift+Del arrived as an unknown key, so it could not be bound, and Ctrl+Del
            // and Alt+Del as wrong ones (Alt+End, Ctrl+Shift+Down). Unbound here, the sequence reaches
            // Terminal.Gui's own decoder, which reads it right but names it Key.Delete (code 127) plus
            // the modifier. That is put back as DeleteChar plus the modifier below, the key the Windows
            // and .NET drivers report, so one binding (Shift+Del for Erase) works with every driver.
            // A plain Key.Delete is left alone: it is what Backspace sends in many terminals.
            for (int mod = 2; mod <= 8; mod++) define($"\x1b[3;{mod}~", 0);
            const Key Mods = Key.ShiftMask | Key.CtrlMask | Key.AltMask;
            Application.RootKeyEvent += e =>
            {
                if ((e.Key & ~Mods) == Key.Delete && (e.Key & Mods) != 0) e.Key = (e.Key & Mods) | Key.DeleteChar;
                return false;   // only renamed: the key goes on to the bar and the views as usual
            };
        }
        catch { }
    }

    static void Bind(DefineKey define, string format, params int[] codes)
    {
        for (int i = 0; i < codes.Length; i++)
            if (codes[i] != 0) define(string.Format(format, i + 3), codes[i]);
    }
}

// Terminal.Gui v1 lets a plain letter press a button only while that button has the focus (Alt+letter
// works on any), so in "Quit 2Panels?" Y did nothing until the cursor was moved to Yes. When the top
// window is a dialog made only of buttons and text (every MessageBox), a plain letter presses the
// enabled button whose hotkey it is, wherever the focus is. A dialog with anything else that takes
// the focus (a text field, a list) is left alone, so letters typed there stay text.
static class ButtonKeys
{
    public static void Install() => Application.RootKeyEvent += e =>
    {
        if ((e.Key & (Key.CtrlMask | Key.AltMask)) != 0 || Application.Current is not Dialog dialog) return false;
        uint ch = (uint)(e.Key & Key.CharMask);
        if (ch > char.MaxValue || !char.IsLetterOrDigit((char)ch)) return false;
        var buttons = new List<Button>();
        if (!OnlyButtons(dialog, buttons)) return false;
        char upper = char.ToUpperInvariant((char)ch);
        foreach (var button in buttons)
            if (button.Enabled && button.Visible
                && char.ToUpperInvariant((char)(uint)(button.HotKey & Key.CharMask)) == upper && button.HotKey != Key.Null)
            {
                button.OnClicked();
                return true;
            }
        return false;
    };

    // Collects the buttons; false when a view other than a button can take the focus.
    static bool OnlyButtons(View view, List<Button> buttons)
    {
        foreach (var sub in view.Subviews)
        {
            if (sub is Button button) buttons.Add(button);
            else if (sub.Subviews.Count > 0) { if (!OnlyButtons(sub, buttons)) return false; }
            else if (sub.CanFocus) return false;
        }
        return true;
    }
}

// Windows calls needed by Remove.
static class Native
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern IntPtr GetConsoleWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr GetAncestor(IntPtr window, uint which);

    // The window the app is shown in. Under Windows Terminal the console window is a hidden one owned
    // by the terminal's window, so its root owner (GA_ROOTOWNER) is taken; the classic console is its own.
    public static IntPtr TerminalWindow() => GetAncestor(GetConsoleWindow(), 3);

    // The shell's file operation, used by Remove to recycle. SHFILEOPSTRUCTW: this layout is the
    // 64-bit one (32-bit Windows packs the structure differently).
    public const uint Delete = 3;                     // FO_DELETE
    public const ushort Silent = 0x0004;              // FOF_SILENT: no progress window
    public const ushort NoConfirmation = 0x0010;      // FOF_NOCONFIRMATION: the app has asked already
    public const ushort AllowUndo = 0x0040;           // FOF_ALLOWUNDO: to the Recycle Bin, when possible
    public const ushort NoConnectedElements = 0x2000; // FOF_NO_CONNECTED_ELEMENTS: only the entry named
    public const ushort WantNukeWarning = 0x4000;     // FOF_WANTNUKEWARNING: ask before deleting for good

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential,
        CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    public struct FileOp
    {
        public IntPtr Owner;
        public uint Function;
        public string From;
        public string? To;
        public ushort Flags;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public bool Aborted;
        public IntPtr NameMappings;
        public string? ProgressTitle;
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    public static extern int SHFileOperation(ref FileOp op);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security,
                                     uint disposition, uint flags, IntPtr template);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern uint GetFinalPathNameByHandleW(IntPtr file, char[] buffer, uint length, uint flags);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    static extern bool CloseHandle(IntPtr handle);

    // The path of an existing folder as the system itself names it: links, junctions, subst drives and
    // mapped drives are all resolved, so two ways to the same folder give the same text. Null when it
    // cannot be opened.
    public static string? FinalPath(string folder)
    {
        IntPtr handle = Open(folder);
        if (handle == new IntPtr(-1)) return null;
        try
        {
            var buffer = new char[1024];
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length > buffer.Length)
            {
                buffer = new char[length];
                length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            }
            if (length == 0 || length > buffer.Length) return null;
            string path = new string(buffer, 0, (int)length);
            return path.StartsWith(@"\\?\UNC\") ? @"\\" + path[8..]
                 : path.StartsWith(@"\\?\") ? path[4..]
                 : path;
        }
        finally { CloseHandle(handle); }
    }

    // .NET adds this prefix to long paths by itself; a direct call has to do it, or the system
    // refuses a path of 260 characters or more.
    static string Long(string path) =>
        path.Length < 248 || path.StartsWith(@"\\?\") ? path
        : path.StartsWith(@"\\") ? @"\\?\UNC\" + path[2..]
        : @"\\?\" + path;

    // Opens a file or folder without reading it (links are followed). new IntPtr(-1) when it cannot be opened.
    static IntPtr Open(string path)
    {
        const uint ShareAll = 7, OpenExisting = 3, BackupSemantics = 0x02000000;   // BackupSemantics: lets a folder be opened
        return CreateFileW(Long(path), 0, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandle(IntPtr file, [System.Runtime.InteropServices.Out] uint[] info);

    // What an existing file or folder is, whatever path led to it: the serial number of its volume
    // and its number on that volume. Equal for a local path and a share of this machine that names
    // the same entry. Null when it cannot be opened.
    public static (uint Volume, ulong File)? Identity(string path)
    {
        IntPtr handle = Open(path);
        if (handle == new IntPtr(-1)) return null;
        try
        {
            // BY_HANDLE_FILE_INFORMATION is 13 DWORDs: [7] volume serial, [11] and [12] file index high and low.
            var info = new uint[13];
            if (!GetFileInformationByHandle(handle, info)) return null;
            return (info[7], (ulong)info[11] << 32 | info[12]);
        }
        finally { CloseHandle(handle); }
    }

    delegate uint Progress(long total, long done, long streamTotal, long streamDone, uint stream,
                           uint reason, IntPtr from, IntPtr to, IntPtr data);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    static extern bool CopyFileExW(string from, string to, Progress progress, IntPtr data, IntPtr cancel, uint flags);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    static extern bool MoveFileExW(string from, string to, uint flags);

    static IOException Error(string from, int error) =>
        new($"{System.IO.Path.GetFileName(from)}: {new System.ComponentModel.Win32Exception(error).Message}",
            unchecked((int)0x80070000 | error));

    // Copies one file to `to`, which must not exist yet (CopyThroughTemp passes a new temp file and
    // renames it over the real destination itself, so an existing file is never what gets cut short).
    // The call File.Copy makes, but with a progress routine: the system calls `stop` after every
    // chunk, on this thread; when it says true the unfinished copy is removed and
    // OperationCanceledException is thrown.
    public static void Copy(string from, string to, Func<bool> stop)
    {
        const uint Continue = 0, Cancel = 1, FailIfExists = 1;
        const int Aborted = 1235;   // ERROR_REQUEST_ABORTED
        Progress progress = (_, _, _, _, _, _, _, _, _) => stop() ? Cancel : Continue;
        bool ok = CopyFileExW(Long(from), Long(to), progress, IntPtr.Zero, IntPtr.Zero, FailIfExists);
        int error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
        GC.KeepAlive(progress);   // the system holds the routine until the call returns
        if (ok) return;
        if (error == Aborted) throw new OperationCanceledException();
        throw Error(from, error);
    }

    // Renames a file to `to`, replacing it, without ever copying (no MOVEFILE_COPY_ALLOWED, which
    // File.Move adds): the old `to` is either replaced whole or left as it was. False when the two
    // are on different volumes, so the caller copies instead.
    public static bool Rename(string from, string to)
    {
        const uint ReplaceExisting = 1;
        const int NotSameDevice = 17;   // ERROR_NOT_SAME_DEVICE
        if (MoveFileExW(Long(from), Long(to), ReplaceExisting)) return true;
        int error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
        if (error == NotSameDevice) return false;
        throw Error(from, error);
    }
}

// The Find results: paths relative to the search root, drawn from a list that keeps growing while
// the search runs (so Count is read live, and nothing is cached).
class PathRows(List<FileSystemInfo> entries, string root) : IListDataSource
{
    public int Count => entries.Count;
    public int Length => 0;   // rows are fitted to the width, so there is nothing to scroll sideways
    public bool IsMarked(int item) => false;
    public void SetMark(int item, bool value) { }
    public System.Collections.IList ToList() => entries.Select(Text).ToList();

    string Text(FileSystemInfo e)
    {
        string path = System.IO.Path.GetRelativePath(root, e.FullName);
        return e is DirectoryInfo ? path + System.IO.Path.DirectorySeparatorChar : path;
    }

    public void Render(ListView container, ConsoleDriver driver, bool selected, int item, int col, int line, int width, int start = 0)
    {
        if (width <= 0) return;
        container.Move(col, line);
        // Too long: cut from the left, so the file name at the end stays visible.
        driver.AddStr(Panel.FitEnd(Text(entries[item]), width));
    }
}

// User settings, kept as one JSON object in settings.json under the user's config folder
// (%APPDATA%\2Panels on Windows, $XDG_CONFIG_HOME/2Panels or ~/.config/2Panels on Linux, the same
// ~/.config/2Panels on macOS). Comments and trailing commas are allowed when it is read. Each part of
// the app reads its own key in the object and leaves the others alone; so far there are "keys"
// (see KeyMap) and "editor" (see EditorSettings). The app was called Panels before; a settings.json left in the old "Panels" folder
// is copied over once, when the new one does not exist yet. The old file is kept.
static class Settings
{
    static readonly string? ConfigDir =
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData,
                                  Environment.SpecialFolderOption.DoNotVerify) is { Length: > 0 } dir ? dir : null;

    // Null when the system names no config folder (no home directory): then nothing is read or saved.
    public static string? FilePath { get; } =
        ConfigDir == null ? null : Path.Combine(ConfigDir, "2Panels", "settings.json");

    // Where the settings were kept under the app's old name.
    static readonly string? LegacyPath =
        ConfigDir == null ? null : Path.Combine(ConfigDir, "Panels", "settings.json");

    // Null when there is no file yet. Throws when the file cannot be read or is not a JSON object.
    public static JsonObject? Read()
    {
        if (FilePath == null) return null;
        if (!File.Exists(FilePath) && LegacyPath != null && File.Exists(LegacyPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.Copy(LegacyPath, FilePath);
        }
        if (!File.Exists(FilePath)) return null;
        var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        string text = File.ReadAllText(FilePath);
        // JsonNode parses a name given twice without complaint, then throws when the object is first
        // read, far from any check. So the names are checked here, where errors are reported.
        using (var document = JsonDocument.Parse(text, options)) RejectDuplicates(document.RootElement, "the file");
        return JsonNode.Parse(text, documentOptions: options) as JsonObject
            ?? throw new InvalidDataException("the file does not hold a JSON object");
    }

    // Throws when an object in `element` names a member twice (say a key rebound on a new line
    // without removing the old one). `where` names the object for the message.
    static void RejectDuplicates(JsonElement element, string where)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);   // JsonObject compares names this way
            foreach (var member in element.EnumerateObject())
            {
                if (!seen.Add(member.Name))
                    throw new InvalidDataException($"\"{member.Name}\" appears twice in {where}; remove one.");
                RejectDuplicates(member.Value, $"\"{member.Name}\"");
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) RejectDuplicates(item, where);
    }

    // Goes through a temp file beside it, so a failed write leaves the old file whole.
    public static void Write(JsonObject root)
    {
        if (FilePath == null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        string temp = FilePath + ".tmp";
        File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions
            { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        File.Move(temp, FilePath, overwrite: true);
    }

    // Adds `entries` (a name and its value as JSON text) to the `section` object ("keys", "editor") of the
    // existing file by inserting text right after its "{", so everything else in the file, comments and
    // layout included, stays as the user wrote it. When the file has no such section, the object is
    // inserted at the start of the root. The result is parsed before it is saved; if it is not right, the
    // file is left alone and this throws.
    public static void Add(string section, IReadOnlyList<(string Name, string Json)> entries)
    {
        if (FilePath == null || entries.Count == 0) return;
        byte[] bytes = File.ReadAllBytes(FilePath);
        int bom = bytes.AsSpan().StartsWith("\xEF\xBB\xBF"u8) ? 3 : 0;
        var json = bytes.AsMemory(bom);
        string nl = json.Span.IndexOf("\r\n"u8) >= 0 ? "\r\n" : "\n";

        var (at, inSection, hasMembers) = FindSection(json.Span, section);
        string Str(string s) => JsonSerializer.Serialize(s);
        string members = string.Join(",", entries.Select(e => $"{nl}        {Str(e.Name)}: {e.Json}"));
        string text = inSection ? members : $"{nl}    {Str(section)}: {{{members}{nl}    }}";
        if (hasMembers) text += ",";

        int cut = bom + at;
        byte[] result = [.. bytes.AsSpan(0, cut), .. System.Text.Encoding.UTF8.GetBytes(text), .. bytes.AsSpan(cut)];

        var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        if (JsonNode.Parse(result.AsSpan(bom), documentOptions: options) is not JsonObject { } check
            || check[section] is not JsonObject added || entries.Any(e => !added.ContainsKey(e.Name)))
            throw new InvalidDataException($"adding the missing \"{section}\" settings to the file went wrong; it was left as it was");

        string temp = FilePath + ".tmp";
        File.WriteAllBytes(temp, result);
        File.Move(temp, FilePath, overwrite: true);
    }

    // Where to insert in the file: just after the "{" of `section` (inSection), or of the root when there
    // is no such section. `hasMembers`: that object already has members, so the insert needs a comma after it.
    static (int At, bool InSection, bool HasMembers) FindSection(ReadOnlySpan<byte> json, string section)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions
            { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("the file does not hold a JSON object");
        int rootAt = (int)reader.TokenStartIndex + 1;
        bool rootHasMembers = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            rootHasMembers = true;
            bool isSection = reader.ValueTextEquals(section);
            reader.Read();
            if (isSection)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                    throw new InvalidDataException($"\"{section}\" is not a JSON object");
                int at = (int)reader.TokenStartIndex + 1;
                reader.Read();
                return (at, true, reader.TokenType != JsonTokenType.EndObject);
            }
            reader.Skip();
        }
        return (rootAt, false, rootHasMembers);
    }
}

// The "editor" object of settings.json, read the way KeyMap reads "keys": every option has its default
// here, and one the file does not name is added to it with that default, so the file always lists them
// all. Values already in the file are never rewritten; a bad one is reported at start-up and the
// default is used.
sealed class EditorSettings
{
    static readonly (string Name, bool Default)[] Options =
    {
        ("vim", false),   // Vim keys in Edit mode (see Vim)
    };

    readonly Dictionary<string, bool> values;
    EditorSettings(Dictionary<string, bool> values) => this.values = values;

    public bool Vim => values["vim"];

    public static EditorSettings Load(List<string> problems)
    {
        var values = Options.ToDictionary(o => o.Name, o => o.Default);
        JsonObject? read;
        try { read = Settings.Read(); }
        catch { return new EditorSettings(values); }   // KeyMap.Load has reported the file already
        var root = read ?? new JsonObject();

        if (root["editor"] is not JsonObject editor)
        {
            if (root["editor"] != null)
            {
                problems.Add("\"editor\" is not a JSON object.");
                return new EditorSettings(values);
            }
            root["editor"] = editor = new JsonObject();
        }

        var missing = new List<(string Name, bool Value)>();
        foreach (var (name, def) in Options)
        {
            if (!editor.ContainsKey(name)) missing.Add((name, def));
            else if (editor[name] is JsonValue value && value.TryGetValue(out bool on)) values[name] = on;
            else problems.Add($"editor.{name}: must be true or false.");
        }

        // As in KeyMap.Load: a new file is written whole, an existing one gets the text inserted.
        if (missing.Count > 0)
            try
            {
                if (read != null) Settings.Add("editor", missing.Select(m => (m.Name, m.Value ? "true" : "false")).ToList());
                else
                {
                    foreach (var (name, value) in missing) editor[name] = value;
                    Settings.Write(root);
                }
            }
            catch (Exception e) { problems.Add($"Could not save the settings: {e.Message}"); }
        return new EditorSettings(values);
    }
}

// The key of every command on the status bars, except Space (folder size), which is fixed in the panel
// list (see Panel.SpaceKeyListView), and Esc Back in Edit mode. Defaults are below; settings.json can change them in
// its "keys" object, which maps a command id to a key name such as "F5", "Ctrl+F3", "Shift+Up",
// "Alt+F7", "Ctrl+Shift+D" or "Ctrl+Space". A command the file does not name keeps its default, and the
// file is then saved with it added, so it always lists the whole map. Values already in the file are
// never rewritten, so a typo stays there for the user to fix rather than being lost.
// A bad name, a key that is not allowed (see Allowed) or one bound twice on the same bar is reported
// at start-up; a bad entry keeps its default, and a clash puts every key back to its default.
sealed class KeyMap
{
    // In status-bar order. Bars: B is the main bar, E the Edit mode bar (whose Esc Back is fixed).
    // A key may be used once per bar. Quit is on both.
    static readonly (string Id, Key Default, string Title, string Bars)[] Commands =
    {
        ("Rename",        Key.F2,                        "Ren",    "B"),
        ("Edit",          Key.F4,                        "Edt",    "B"),
        ("Copy",          Key.F5,                        "Cp",     "B"),
        ("Move",          Key.F6,                        "Mv",     "B"),
        ("NewFolder",     Key.F7,                        "Mkd",    "B"),
        ("Settings",      Key.F9,                        "Cfg",    "B"),
        ("Quit",          Key.F10,                       "Qt",     "BE"),
        ("Delete",        Key.DeleteChar,                "Del",    "B"),
        ("NewFile",       Key.ShiftMask | Key.F4,        "File",   "B"),
        ("Erase",         Key.ShiftMask | Key.DeleteChar,"Erase",  "B"),
        ("MarkUp",        Key.ShiftMask | Key.CursorUp,  "Mark",   "B"),
        ("MarkDown",      Key.ShiftMask | Key.CursorDown,"Mark",   "B"),
        ("Find",          Key.AltMask | Key.F7,          "Find",   "B"),
        ("ChangeDrive",   Key.AltMask | Key.F1,          "Drv",    "B"),
        ("SelectAll",     Key.CtrlMask | Key.A,          "All",    "B"),
        ("LeftToRight",   Key.CtrlMask | Key.CursorRight,"L→R",    "B"),
        ("RightToLeft",   Key.CtrlMask | Key.CursorLeft, "R→L",    "B"),
        ("SwapPanels",    Key.CtrlMask | Key.U,          "Swap",   "B"),
        ("SortName",      Key.CtrlMask | Key.F3,         "Nm",     "B"),
        ("SortExtension", Key.CtrlMask | Key.F4,         "Ext",    "B"),
        ("SortDate",      Key.CtrlMask | Key.F5,         "Dt",     "B"),
        ("SortSize",      Key.CtrlMask | Key.F6,         "Sz",     "B"),
        ("Reload",        Key.CtrlMask | Key.R,          "Reload", "B"),
        ("EditSave",      Key.F2,                        "Save",   "E"),
    };

    const Key Mods = Key.ShiftMask | Key.CtrlMask | Key.AltMask;

    // Key names for the file, case-insensitive. The first name of a key is the one written.
    static readonly List<(string Name, Key Key)> Names = BuildNames();

    static List<(string, Key)> BuildNames()
    {
        var names = new List<(string, Key)>();
        for (int i = 1; i <= 12; i++) names.Add(($"F{i}", Enum.Parse<Key>($"F{i}")));
        for (char c = 'A'; c <= 'Z'; c++) names.Add((c.ToString(), Enum.Parse<Key>(c.ToString())));
        for (char c = '0'; c <= '9'; c++) names.Add((c.ToString(), Enum.Parse<Key>($"D{c}")));
        names.AddRange(new (string, Key)[] {
            ("Space", Key.Space), ("Delete", Key.DeleteChar), ("Del", Key.DeleteChar),
            ("Insert", Key.InsertChar), ("Ins", Key.InsertChar),
            ("Up", Key.CursorUp), ("Down", Key.CursorDown), ("Left", Key.CursorLeft), ("Right", Key.CursorRight),
            ("Home", Key.Home), ("End", Key.End),
            ("PageUp", Key.PageUp), ("PgUp", Key.PageUp), ("PageDown", Key.PageDown), ("PgDn", Key.PageDown),
            // Known only so they are refused by name rather than reported as unknown.
            ("Esc", Key.Esc), ("Enter", Key.Enter), ("Tab", Key.Tab), ("Backspace", Key.Backspace),
        });
        return names;
    }

    readonly Dictionary<string, Key> keys;
    KeyMap(Dictionary<string, Key> keys) => this.keys = keys;

    public Key this[string id] => keys[id];

    // The status bar text: the key between tildes (the bar's highlight), then the title.
    // `title` replaces the command's own, for a key that does something else on another bar.
    public string Label(string id, string? title = null) =>
        $"~{Short(keys[id])}~ {title ?? Commands.First(c => c.Id == id).Title}";

    // Reads the "keys" of settings.json and saves the file back when it lacked any command. What went
    // wrong is added to `problems` for the caller to show; the map is usable either way.
    public static KeyMap Load(List<string> problems)
    {
        var defaults = Commands.ToDictionary(c => c.Id, c => c.Default);
        var keys = new Dictionary<string, Key>(defaults);

        JsonObject? read;
        try { read = Settings.Read(); }
        catch (Exception e)
        {
            // Do not save over a file that could not be read: the user's settings would be lost.
            problems.Add(e.Message);
            return new KeyMap(keys);
        }
        var root = read ?? new JsonObject();

        if (root["keys"] is not JsonObject map)
        {
            if (root["keys"] != null)
            {
                problems.Add("\"keys\" is not a JSON object.");
                return new KeyMap(keys);
            }
            root["keys"] = map = new JsonObject();
        }

        var missing = new List<(string Id, string Key)>();
        foreach (var (id, def, _, bars) in Commands)
        {
            if (!map.ContainsKey(id)) { missing.Add((id, Format(def))); continue; }
            if (map[id] is not JsonValue value || !value.TryGetValue(out string? text))
                problems.Add($"{id}: the key must be a string such as \"Ctrl+F3\".");
            else if (!TryParse(text, out var key))
                problems.Add($"{id}: \"{text}\" is not a key name.");
            else if (Allowed(key, editBar: bars.Contains('E')) is { } why)
                problems.Add($"{id}: {text} {why}");
            else
                keys[id] = key;
        }
        foreach (var (id, _) in map)
            if (!defaults.ContainsKey(id)) problems.Add($"\"{id}\" is not a command; it is ignored.");

        // A key bound twice on one bar would run only the first command; use the defaults instead.
        foreach (char bar in "BE")
            foreach (var clash in Commands.Where(c => c.Bars.Contains(bar)).GroupBy(c => keys[c.Id]).Where(g => g.Count() > 1))
            {
                problems.Add($"{Format(clash.Key)} is bound to {string.Join(" and ", clash.Select(c => c.Id))}; all keys are back to their defaults.");
                keys = new Dictionary<string, Key>(defaults);
            }

        // A new file is written whole. An existing one gets the missing keys inserted into its text, so
        // the user's comments and layout stay.
        if (missing.Count > 0)
            try
            {
                if (read != null) Settings.Add("keys", missing.Select(m => (m.Id, JsonSerializer.Serialize(m.Key))).ToList());
                else
                {
                    foreach (var (id, key) in missing) map[id] = key;
                    Settings.Write(root);
                }
            }
            catch (Exception e) { problems.Add($"Could not save the settings: {e.Message}"); }
        return new KeyMap(keys);
    }

    // "Ctrl+Shift+F5": modifiers in any order, then one key name.
    public static bool TryParse(string text, out Key key)
    {
        key = 0;
        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        Key mods = 0;
        foreach (var part in parts[..^1])
            switch (part.ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= Key.CtrlMask; break;
                case "alt": mods |= Key.AltMask; break;
                case "shift": mods |= Key.ShiftMask; break;
                default: return false;
            }
        foreach (var (name, k) in Names)
            if (string.Equals(name, parts[^1], StringComparison.OrdinalIgnoreCase)) { key = mods | k; return true; }
        return false;
    }

    public static string Format(Key key)
    {
        string text = "";
        if ((key & Key.CtrlMask) != 0) text += "Ctrl+";
        if ((key & Key.AltMask) != 0) text += "Alt+";
        if ((key & Key.ShiftMask) != 0) text += "Shift+";
        Key bare = key & ~Mods;
        return text + Names.First(n => n.Key == bare).Name;
    }

    // The short form the status bar shows: ^ for Ctrl, arrows as arrows.
    static string Short(Key key)
    {
        string text = "";
        if ((key & Key.CtrlMask) != 0) text += "^";
        if ((key & Key.AltMask) != 0) text += "Alt+";
        if ((key & Key.ShiftMask) != 0) text += "Sh+";
        return text + (key & ~Mods) switch
        {
            Key.Space => "Spc", Key.DeleteChar => "Del", Key.InsertChar => "Ins",
            Key.CursorUp => "↑", Key.CursorDown => "↓", Key.CursorLeft => "←", Key.CursorRight => "→",
            Key.PageUp => "PgUp", Key.PageDown => "PgDn",
            var bare => Names.First(n => n.Key == bare).Name,
        };
    }

    // Null when `key` may be bound, else why not. Some keys belong to the panels or the editor: Enter
    // opens, Tab switches panels, Esc leaves Edit mode, plain letters and digits start a type-to-search
    // (and are typed in the editor), plain arrows and paging move the cursor. Ctrl+Q is Terminal.Gui's
    // own quit key. A key on the Edit mode bar must not be one the editor types or moves with.
    static bool IsFKey(Key bare) => Names.Any(n => n.Key == bare && n.Name.Length > 1 && n.Name[0] == 'F');

    static string? Allowed(Key key, bool editBar)
    {
        Key bare = key & ~Mods;
        if (key == (Key.CtrlMask | Key.Q)) return "is Terminal.Gui's own quit key.";
        if (bare is Key.Esc or Key.Enter or Key.Tab or Key.Backspace) return "is used by the panels and the editor.";
        if ((key & (Key.CtrlMask | Key.AltMask)) != 0 || IsFKey(bare)) return null;
        if (editBar) return "would be typed in the editor; use an F key or add Ctrl or Alt.";
        // Plain Space never reaches the status bar: the panel list takes it first to count a folder
        // (see SpaceKeyListView).
        if (bare == Key.Space) return "counts folder sizes in the panels; add Ctrl or Alt.";
        if (bare is Key.DeleteChar or Key.InsertChar) return null;
        if ((key & Key.ShiftMask) != 0 && bare is Key.CursorUp or Key.CursorDown or Key.CursorLeft or Key.CursorRight
            or Key.Home or Key.End or Key.PageUp or Key.PageDown) return null;
        return "is needed for moving in or searching the panels; add Ctrl or Alt.";
    }
}
