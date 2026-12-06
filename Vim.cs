using System.Reflection;
using System.Text.Json.Nodes;
using Terminal.Gui;

// Vim keys for Edit mode, on when settings.json has "editor": { "vim": true } (see Enabled). The editor
// opens in Normal mode; i a I A o O switch to Insert mode, where TextView types as usual, and Esc comes
// back. Esc in Normal mode with nothing pending closes Edit mode, as without Vim.
//   motions  h j k l  w b e  0 ^ $  gg G  Space  Ctrl+D Ctrl+U, arrows and paging keys; with a count (5j)
//   edits    x X r<c> dd D dw de db d$ d0 dj dk dG dgg, the same with c and y, cc C cw S s yy Y p P
//            u Ctrl+R; with a count (3dd)
//   search   /text Enter, n N (case-sensitive, wraps around)
//   ex       :w :q :q! :wq :x ZZ :<line>
// Not supported: visual mode, text objects, the . repeat, named registers, macros, counts after an
// operator (d3w). The register is Vim's own, not the system clipboard (Terminal.Gui needs xclip for that).
// Edits go through TextView's own operations so that u (TextView's undo) takes them back.
sealed class Vim
{
    // Reads "editor": { "vim": ... } from settings.json; off when missing. Problems go to `problems`.
    public static bool Enabled(List<string> problems)
    {
        JsonObject? root;
        try { root = Settings.Read(); }
        catch { return false; }   // KeyMap.Load has reported the file already
        if (root?["editor"] is not { } editor) return false;
        if (editor is not JsonObject settings) { problems.Add("\"editor\" is not a JSON object."); return false; }
        if (settings["vim"] is not { } vim) return false;
        if (vim is JsonValue value && value.TryGetValue(out bool on)) return on;
        problems.Add("editor.vim: must be true or false.");
        return false;
    }

    readonly TextView view;
    readonly Func<KeyEvent, bool> raw;     // the key as TextView alone handles it
    readonly Func<string, string?> ex;    // runs w q q! wq x; returns a message to show, or null
    readonly Action<string> show;         // shows the mode, the keys typed so far or a message
    public bool Insert { get; private set; }
    string pending = "";                  // keys of an unfinished command, or the : / line being typed
    string? message;
    string register = "";
    bool registerLines;                   // the register holds whole lines (dd, yy)
    int[]? search;
    int[][]? text;                        // the lines as code points; null after a change, rebuilt on use

    public Vim(TextView view, Func<KeyEvent, bool> raw, Func<string, string?> ex, Action<string> show)
    {
        this.view = view;
        this.raw = raw;
        this.ex = ex;
        this.show = show;
    }

    // Esc: leaves Insert mode or drops what is pending. False when there was nothing to do.
    public bool Esc()
    {
        bool done = Insert || pending != "" || message != null;
        if (Insert)
        {
            Insert = false;
            text = null;
            Go(view.CursorPosition.X - 1, view.CursorPosition.Y);
        }
        pending = "";
        message = null;
        Show();
        return done;
    }

    // True when the key was handled here (in Normal mode every key is). A bad command must not break the
    // editor, so an error ends the command and is shown as its message.
    public bool ProcessKey(KeyEvent e)
    {
        if (Insert) return false;
        text = null;
        message = null;
        try { Handle(e.Key); }
        catch (Exception ex) { pending = ""; message = (ex.InnerException ?? ex).Message; }
        Show();
        return true;
    }

    public void Show() => show(Insert ? "-- INSERT --" : message ?? pending);

    static readonly Key[] navigation = {
        Key.CursorUp, Key.CursorDown, Key.CursorLeft, Key.CursorRight, Key.PageUp, Key.PageDown,
        Key.Home, Key.End, Key.CtrlMask | Key.Home, Key.CtrlMask | Key.End,
        Key.CtrlMask | Key.CursorLeft, Key.CtrlMask | Key.CursorRight,
    };

    void Handle(Key key)
    {
        if (pending.StartsWith(':') || pending.StartsWith('/')) { CommandLine(key); return; }
        if (navigation.Contains(key))
        {
            pending = "";
            raw(new KeyEvent(key, new KeyModifiers()));
            Go(view.CursorPosition.X, view.CursorPosition.Y);
            return;
        }
        var p = view.CursorPosition;
        if (key == (Key.CtrlMask | Key.D) || key == (Key.CtrlMask | Key.U))
        {
            pending = "";
            int half = Math.Max(view.Frame.Height / 2, 1);
            Go(p.X, key == (Key.CtrlMask | Key.D) ? p.Y + half : p.Y - half);
            return;
        }
        if (key == (Key.CtrlMask | Key.R))
        {
            pending = "";
            raw(new KeyEvent(key, new KeyModifiers { Ctrl = true }));   // TextView's redo
            Clamp();
            return;
        }
        if (Char(key) is not { } c) { pending = ""; return; }
        pending += c;
        Run();
    }

    // A printable character, or null for control, Ctrl/Alt and special keys.
    static string? Char(Key key)
    {
        uint v = (uint)(key & ~Key.ShiftMask);
        if (v < 32 || v == 127 || v >= 0x100000 || v is >= 0xD800 and <= 0xDFFF) return null;
        return char.ConvertFromUtf32((int)v);
    }

    void CommandLine(Key key)
    {
        if (key == Key.Enter) { string line = pending; pending = ""; Execute(line); }
        else if (key is Key.Backspace or Key.Delete) pending = pending[..^1];   // emptied: the line is dropped
        else if (Char(key) is { } c) pending += c;
    }

    void Execute(string line)
    {
        if (line[0] == '/')
        {
            if (line.Length > 1) search = Codes(line[1..]);
            Find(forward: true, 1);
            return;
        }
        string command = line[1..].Trim();
        if (command == "") return;
        if (int.TryParse(command, out int number))
        {
            int row = Math.Clamp(number, 1, Text.Length) - 1;
            Go(FirstNonBlank(row), row);
            return;
        }
        message = ex(command);
    }

    // Splits `pending` into a count and a command and runs it once it is complete.
    void Run()
    {
        int digits = 0;
        while (digits < pending.Length && char.IsDigit(pending[digits]) && !(digits == 0 && pending[0] == '0')) digits++;
        string command = pending[digits..];
        if (command == "") return;   // the count is still being typed
        int count = digits == 0 ? 1 : int.TryParse(pending[..digits], out int n) ? Math.Max(n, 1) : int.MaxValue;
        if (command is ":" or "/") { pending = command; return; }   // a count before : or / is dropped
        if (Do(command, count, counted: digits > 0)) pending = "";
    }

    // Runs `command`. False when it needs more keys.
    bool Do(string command, int n, bool counted)
    {
        var p = view.CursorPosition;
        command = command switch
        {
            "x" => "dl", "X" => "dh", "D" => "d$", "C" => "c$", "s" => "cl", "S" => "cc", "Y" => "yy", " " => "l",
            _ => command,
        };
        if (command is "g" or "d" or "c" or "y" or "r" or "Z" or "dg" or "cg" or "yg") return false;

        if (command.Length >= 2 && command[0] is 'd' or 'c' or 'y')
        {
            char op = command[0];
            string motion = command[1..];
            if (motion == op.ToString())
            {
                Operate(op, p, new Point(0, Math.Min(p.Y + Math.Min(n, Text.Length) - 1, Text.Length - 1)), lines: true, inclusive: false);
                return true;
            }
            if (op == 'c' && motion == "w" && Kind(p) != 0) motion = "e";   // Vim's cw changes to the word's end
            if (Motion(p, motion, n, counted, out bool lines, out bool inclusive) is not { } to) return true;
            if (motion == "w" && to.Y > p.Y) to = new Point(Len(p.Y), p.Y);   // dw stops at the line's end
            Operate(op, p, to, lines, inclusive);
            return true;
        }

        if (Motion(p, command, n, counted, out _, out _) is { } target)
        {
            Go(target.X, target.Y);
            return true;
        }

        switch (command)
        {
            case "i": StartInsert(p.X, p.Y); break;
            case "a": StartInsert(Math.Min(p.X + 1, Len(p.Y)), p.Y); break;
            case "I": StartInsert(FirstNonBlank(p.Y), p.Y); break;
            case "A": StartInsert(Len(p.Y), p.Y); break;
            case "o":
                if (!Editable()) break;
                view.CursorPosition = new Point(Len(p.Y), p.Y);
                Put("\n");
                Insert = true;
                break;
            case "O":
                if (!Editable()) break;
                view.CursorPosition = new Point(0, p.Y);
                Put("\n");
                view.CursorPosition = new Point(0, p.Y);
                Insert = true;
                break;
            case "p": Paste(after: true, n); break;
            case "P": Paste(after: false, n); break;
            case "u":
                for (int i = 0; i < n && i < 10000; i++)
                    raw(new KeyEvent(Key.CtrlMask | Key.Z, new KeyModifiers { Ctrl = true }));   // TextView's undo
                Clamp();
                break;
            case "n": Find(forward: true, n); break;
            case "N": Find(forward: false, n); break;
            case "ZZ": message = ex("x"); break;
            default:
                if (command.Length > 1 && command[0] == 'r')   // r<c>: replace the character under the cursor
                {
                    if (Len(p.Y) == 0 || !Editable()) break;
                    Delete(p, new Point(p.X + 1, p.Y));
                    Put(command[1..]);
                    Go(p.X, p.Y);
                }
                break;   // anything else is not a command: dropped
        }
        return true;
    }

    // Where `motion`, typed `n` times, takes the cursor from `p`; null when it is not a motion.
    // `lines`: an operator acts on whole lines. `inclusive`: it acts on the character at the end too.
    Point? Motion(Point p, string motion, int n, bool counted, out bool lines, out bool inclusive)
    {
        lines = false;
        inclusive = false;
        int last = Text.Length - 1;
        switch (motion)
        {
            case "h": return new Point(Math.Max(p.X - n, 0), p.Y);
            case "l": return new Point((int)Math.Min((long)p.X + n, Len(p.Y)), p.Y);
            case "j": lines = true; return new Point(p.X, (int)Math.Min((long)p.Y + n, last));
            case "k": lines = true; return new Point(p.X, Math.Max(p.Y - n, 0));
            case "0": return new Point(0, p.Y);
            case "^": return new Point(FirstNonBlank(p.Y), p.Y);
            case "$":
            {
                inclusive = true;
                int row = (int)Math.Min((long)p.Y + n - 1, last);
                return new Point(Math.Max(Len(row) - 1, 0), row);
            }
            case "G" or "gg":
            {
                lines = true;
                int row = counted ? Math.Min(n, last + 1) - 1 : motion == "G" ? last : 0;
                return new Point(FirstNonBlank(row), row);
            }
            case "w": for (int i = 0; i < n && i < 100000; i++) p = WordStart(p); return p;
            case "b": for (int i = 0; i < n && i < 100000; i++) p = WordBack(p); return p;
            case "e": inclusive = true; for (int i = 0; i < n && i < 100000; i++) p = WordEnd(p); return p;
            default: return null;
        }
    }

    // d, c or y from `from` to `to`.
    void Operate(char op, Point from, Point to, bool lines, bool inclusive)
    {
        if (op != 'y' && !Editable()) return;
        if (lines)
        {
            int first = Math.Min(from.Y, to.Y), last = Math.Max(from.Y, to.Y);
            Yank(string.Concat(Text[first..(last + 1)].Select(line => Str(line) + "\n")), lines: true);
            if (op == 'y') { Go(from.X, first); return; }
            if (op == 'c')
            {
                Delete(new Point(0, first), new Point(Len(last), last));
                StartInsert(0, first);
                return;
            }
            // The line break that goes with the lines: the one after them, or before them at the end.
            if (last + 1 < Text.Length) Delete(new Point(0, first), new Point(0, last + 1));
            else if (first > 0) Delete(new Point(Len(first - 1), first - 1), new Point(Len(last), last));
            else Delete(new Point(0, 0), new Point(Len(last), last));
            int row = Math.Min(first, Text.Length - 1);
            Go(FirstNonBlank(row), row);
            return;
        }
        var (a, b) = Before(from, to) ? (from, to) : (to, from);
        if (inclusive) b = new Point(Math.Min(b.X + 1, Len(b.Y)), b.Y);
        Yank(Between(a, b), lines: false);
        if (op == 'y') { Go(a.X, a.Y); return; }
        Delete(a, b);
        if (op == 'c') StartInsert(a.X, a.Y); else Go(a.X, a.Y);
    }

    void Paste(bool after, int n)
    {
        if (register == "" || !Editable()) return;
        string pasted = string.Concat(Enumerable.Repeat(register, Math.Min(n, 1000)));
        var p = view.CursorPosition;
        if (registerLines)
        {
            int row = after ? p.Y + 1 : p.Y;
            if (row < Text.Length) { view.CursorPosition = new Point(0, row); Put(pasted); }
            else { view.CursorPosition = new Point(Len(p.Y), p.Y); Put("\n" + pasted[..^1]); }
            Go(FirstNonBlank(row), row);
        }
        else
        {
            view.CursorPosition = new Point(after && Len(p.Y) > 0 ? p.X + 1 : p.X, p.Y);
            Put(pasted);
            Go(view.CursorPosition.X - 1, view.CursorPosition.Y);
        }
    }

    void Find(bool forward, int n)
    {
        if (search is not { Length: > 0 } what) { message = "No previous search"; return; }
        var p = view.CursorPosition;
        for (int i = 0; i < n && i < 10000; i++)
        {
            if (FindFrom(p, what, forward) is not { } found) { message = "Pattern not found: " + Str(what); return; }
            p = found;
        }
        Go(p.X, p.Y);
    }

    // The next match after `p` (or before it), wrapping around the end of the text.
    Point? FindFrom(Point p, int[] what, bool forward)
    {
        int rows = Text.Length;
        for (int i = 0; i <= rows; i++)
        {
            int row = ((forward ? p.Y + i : p.Y - i) % rows + rows) % rows;
            int[] line = Text[row];
            int lastStart = line.Length - what.Length;
            if (forward)
            {
                for (int x = i == 0 ? p.X + 1 : 0; x <= lastStart; x++)
                    if (line.AsSpan(x, what.Length).SequenceEqual(what)) return new Point(x, row);
            }
            else
            {
                for (int x = Math.Min(i == 0 ? p.X - 1 : lastStart, lastStart); x >= 0; x--)
                    if (line.AsSpan(x, what.Length).SequenceEqual(what)) return new Point(x, row);
            }
        }
        return null;
    }

    // Words as Vim's w b e see them: kind 0 is blank (spaces, tabs, line ends), 2 letters, digits and _,
    // 1 any other character. An empty line counts as a word. A position at a line's length is its end.
    int Kind(Point p)
    {
        int[] line = Text[p.Y];
        if (p.X >= line.Length || line[p.X] is ' ' or '\t') return 0;
        return line[p.X] == '_' || System.Text.Rune.IsLetterOrDigit(new System.Text.Rune(line[p.X])) ? 2 : 1;
    }

    bool Step(ref Point p)
    {
        if (p.X < Len(p.Y)) p.X++;
        else if (p.Y < Text.Length - 1) p = new Point(0, p.Y + 1);
        else return false;
        return true;
    }

    bool Back(ref Point p)
    {
        if (p.X > 0) p.X--;
        else if (p.Y > 0) p = new Point(Len(p.Y - 1), p.Y - 1);
        else return false;
        return true;
    }

    Point WordStart(Point p)
    {
        var start = p;
        int kind = Kind(p);
        if (kind != 0)
            while (Kind(p) == kind)
                if (!Step(ref p)) return p;
        while (Kind(p) == 0)
        {
            if (Len(p.Y) == 0 && (p.X != start.X || p.Y != start.Y)) return p;
            if (!Step(ref p)) return p;
        }
        return p;
    }

    Point WordEnd(Point p)
    {
        if (!Step(ref p)) return p;
        while (Kind(p) == 0)
            if (!Step(ref p)) return p;
        int kind = Kind(p);
        var next = p;
        while (Step(ref next) && Kind(next) == kind) p = next;
        return p;
    }

    Point WordBack(Point p)
    {
        if (!Back(ref p)) return p;
        while (Kind(p) == 0)
        {
            if (Len(p.Y) == 0) return p;
            if (!Back(ref p)) return p;
        }
        int kind = Kind(p);
        var previous = p;
        while (Back(ref previous) && Kind(previous) == kind) p = previous;
        return p;
    }

    // TextView's own multi-line insert, which records one undo step and is what its Paste uses. It is
    // private, so it is found by name; the package is pinned (1.17.1). Should it go, typing the text key
    // by key still works, only with one undo step per character.
    static readonly MethodInfo? insertText = typeof(TextView).GetMethod("InsertText",
        BindingFlags.Instance | BindingFlags.NonPublic, new[] { typeof(NStack.ustring) });

    void Put(string s)
    {
        if (insertText != null) insertText.Invoke(view, new object[] { NStack.ustring.Make(s) });
        else
            foreach (char c in s)
                raw(new KeyEvent(c == '\n' ? Key.Enter : (Key)c, new KeyModifiers()));
        text = null;
    }

    // Removes the text from `a` up to `b` (not included) as a selection, the way TextView deletes one.
    void Delete(Point a, Point b)
    {
        if (a.X == b.X && a.Y == b.Y) return;
        view.CursorPosition = a;
        view.SelectionStartRow = a.Y;
        view.SelectionStartColumn = a.X;
        view.CursorPosition = b;
        view.DeleteCharLeft();
        text = null;
    }

    void Yank(string s, bool lines)
    {
        if (s == "") return;
        register = s;
        registerLines = lines;
    }

    void StartInsert(int x, int y)
    {
        if (!Editable()) return;
        view.CursorPosition = new Point(x, y);
        Insert = true;
    }

    bool Editable()
    {
        if (!view.ReadOnly) return true;
        message = "View only";
        return false;
    }

    // Normal mode keeps the cursor on a character: never past the last one of the line.
    void Go(int x, int y)
    {
        int row = Math.Clamp(y, 0, Text.Length - 1);
        view.CursorPosition = new Point(Math.Clamp(x, 0, Math.Max(Len(row) - 1, 0)), row);
    }

    void Clamp()
    {
        text = null;
        Go(view.CursorPosition.X, view.CursorPosition.Y);
    }

    int[][] Text => text ??= (view.Text.ToString() ?? "").Replace("\r\n", "\n").Split('\n').Select(Codes).ToArray();
    int Len(int row) => Text[row].Length;

    int FirstNonBlank(int row)
    {
        int[] line = Text[row];
        int x = Array.FindIndex(line, c => c is not (' ' or '\t'));
        return x >= 0 ? x : Math.Max(line.Length - 1, 0);
    }

    static bool Before(Point a, Point b) => a.Y < b.Y || a.Y == b.Y && a.X <= b.X;

    string Between(Point a, Point b)
    {
        if (a.Y == b.Y) return Str(Text[a.Y][a.X..b.X]);
        var parts = new List<string> { Str(Text[a.Y][a.X..]) };
        for (int row = a.Y + 1; row < b.Y; row++) parts.Add(Str(Text[row]));
        parts.Add(Str(Text[b.Y][..b.X]));
        return string.Join("\n", parts);
    }

    static int[] Codes(string s) => s.EnumerateRunes().Select(r => r.Value).ToArray();
    static string Str(int[] codes) => string.Concat(codes.Select(char.ConvertFromUtf32));
}
