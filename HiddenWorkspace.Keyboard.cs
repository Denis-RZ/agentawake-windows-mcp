using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

internal sealed partial class HiddenWorkspace
{
    private const uint CharacterInput = 0x0102, SystemKeyDown = 0x0104, SystemKeyUp = 0x0105, SystemCharacter = 0x0106;
    private const int ShiftKey = 0x10, ControlKey = 0x11, AltKey = 0x12, LeftShift = 0xA0, LeftControl = 0xA2, LeftAlt = 0xA4;
    private const byte Pressed = 0x80;
    private const int MaximumText = 5000;
    private const uint MenuKey = 0x79; // F10
    private static readonly TimeSpan TypingTimeout = TimeSpan.FromSeconds(40);

    private static readonly Dictionary<string, uint> KeyCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Backspace"] = 0x08, ["Tab"] = 0x09, ["Enter"] = 0x0D, ["Escape"] = 0x1B, ["Space"] = 0x20,
        ["PageUp"] = 0x21, ["PageDown"] = 0x22, ["End"] = 0x23, ["Home"] = 0x24,
        ["Left"] = 0x25, ["Up"] = 0x26, ["Right"] = 0x27, ["Down"] = 0x28, ["Insert"] = 0x2D, ["Delete"] = 0x2E,
        ["Plus"] = 0xBB, ["Comma"] = 0xBC, ["Minus"] = 0xBD, ["Period"] = 0xBE
    };

    /// <summary>
    /// Types text into a control. Returns how many characters were sent, which is less than the
    /// length of the text if the app was too slow or still busy when the time limit passed.
    /// </summary>
    public int TypeText(string windowId, int? index, string text)
    {
        text = text.Replace("\r\n", "\n");
        if (text.Length is 0 or > MaximumText)
            throw new ArgumentException($"Provide between 1 and {MaximumText} characters.");
        if (text.Any(character => char.IsControl(character) && character != '\n'))
            throw new ArgumentException("Text can contain line breaks, but no other control characters. Use desktop_key for Tab and other keys.");

        // A short text may be a code whose boxes pass the focus on after each character or two.
        int portion = text.Length <= 100 ? 1 : 50;
        int typed = 0;
        try
        {
            UseKeyboard(windowId, index, (window, expired) =>
            {
                while (typed < text.Length)
                {
                    var target = FocusedControl(window);
                    if (text[typed] == '\n')
                    {
                        expired.ThrowIfCancellationRequested();
                        typed++;
                        PostKey(target, new KeyPress(KeyCodes["Enter"], false, false, false), expired);
                        continue;
                    }
                    int end = Math.Min(typed + portion, text.Length);
                    if (text.IndexOf('\n', typed, end - typed) is var line && line >= 0)
                        end = line;
                    if (end < text.Length && char.IsLowSurrogate(text[end]))
                        end++;
                    string part = text[typed..end];
                    expired.ThrowIfCancellationRequested();
                    typed = end; // Counted before posting: all of them arrive, even if the time limit passes meanwhile.
                    foreach (char character in part)
                        PostInput(target, CharacterInput, character, new IntPtr(1));
                    WaitForInput(target, expired);
                }
            }, () => typed);
        }
        catch (Exception error) when (typed > 0 && error is InvalidOperationException or Win32Exception)
        {
            throw new InvalidOperationException($"{error.Message} The first {typed} of {text.Length} characters were already typed.");
        }
        return typed;
    }

    /// <summary>Presses one key with optional modifiers. Returns false if the app was still busy when the time limit passed.</summary>
    public bool PressKey(string windowId, int? index, string key, bool useClipboard)
    {
        var press = KeyPress.Parse(key);
        if (press.UsesClipboard && !useClipboard)
            throw new ArgumentException($"{key} uses the clipboard, which this workspace shares with the user's desktop. "
                + "Use desktop_type or set_value instead, or ask the user and then pass useClipboard: true.");
        return UseKeyboard(windowId, index, (window, expired) => PostKey(FocusedControl(window), press, expired));
    }

    private bool UseKeyboard(string windowId, int? index, Action<IntPtr, CancellationToken> send, Func<int>? progress = null)
    {
        var window = ResolveInputWindow(windowId);
        var element = index is int id ? InspectedElement(window, id) : null;
        RequireResponse(window);
        return RunAction(expired =>
        {
            uint current = Native.GetCurrentThreadId();
            uint thread = Native.GetWindowThreadProcessId(window, out _);
            // Sharing the input state lets this thread move the focus and hold the modifier keys for the app.
            if (!Native.AttachThreadInput(current, thread, true))
                throw Error();
            try
            {
                SetKeyboardFocus(window, element);
                send(window, expired);
            }
            finally
            {
                Native.AttachThreadInput(current, thread, false);
            }
        }, progress);
    }

    private void SetKeyboardFocus(IntPtr window, AutomationElement? element)
    {
        if (element is null)
        {
            var focus = Native.GetFocus();
            if (focus == IntPtr.Zero || (focus != window && !Native.IsChild(window, focus)))
                Native.SetFocus(window); // The window passes the focus on to its active control.
            return;
        }

        if (!OwnsProcess((uint)element.Current.ProcessId))
            throw new InvalidOperationException("The control no longer belongs to this workspace.");
        if (!element.Current.IsEnabled)
            throw new InvalidOperationException("The control is disabled.");
        var own = new IntPtr(element.Current.NativeWindowHandle);
        if (own != IntPtr.Zero)
        {
            Native.SetFocus(own);
            var focus = Native.GetFocus();
            if (focus == own || Native.IsChild(own, focus))
                return;
        }
        else
        {
            Native.SetFocus(HostWindow(element));
            element.SetFocus();
            for (int attempt = 0; attempt < 20; attempt++)
            {
                if (element.Current.HasKeyboardFocus)
                    return;
                Thread.Sleep(50);
            }
        }
        throw new InvalidOperationException("The control did not take the keyboard focus. Click it with desktop_click, then send the input without element.");
    }

    private static IntPtr FocusedControl(IntPtr window)
    {
        var focus = Native.GetFocus();
        if (focus == IntPtr.Zero)
            return window;
        if (focus != window && !Native.IsChild(window, focus))
            throw new InvalidOperationException("Keyboard focus is in a different window. Use the window that has it.");
        return focus;
    }

    private void PostKey(IntPtr target, KeyPress key, CancellationToken expired)
    {
        const uint scanCodeWithPrefix = 4; // MAPVK_VK_TO_VSC_EX
        uint scan = Native.MapVirtualKey(key.Code, scanCodeWithPrefix);
        uint flags = 1 | ((scan & 0xff) << 16);
        if ((scan & 0xff00) == 0xe000)
            flags |= 1u << 24;
        bool system = (key.Alt && !key.Control) || key.Code == MenuKey;
        if (key.Alt && !key.Control)
            flags |= 1u << 29;

        var before = new byte[256];
        Native.GetKeyboardState(before);
        var during = (byte[])before.Clone();
        // Apps ask for either the general or the left key.
        foreach (var (used, general, left) in new[] { (key.Control, ControlKey, LeftControl), (key.Shift, ShiftKey, LeftShift), (key.Alt, AltKey, LeftAlt) })
            if (used)
                during[general] = during[left] = Pressed;

        expired.ThrowIfCancellationRequested();
        if (!Native.SetKeyboardState(during))
            throw Error();
        try
        {
            PostInput(target, system ? SystemKeyDown : KeyDown, key.Code, new IntPtr(unchecked((int)flags)));
            if (key.Alt && system && key.Code is >= 'A' and <= 'Z' && !LayoutTypes(target, key.Code))
            {
                // With a Russian layout, for example, Alt+Q would look for a label marked with another letter.
                PostInput(target, SystemCharacter, char.ToLowerInvariant((char)key.Code), new IntPtr(unchecked((int)flags)));
            }
            WaitForInput(target, expired);
            if (OwnsWindow(target)) // The key may have closed the window.
                PostInput(target, system ? SystemKeyUp : KeyUp, key.Code, new IntPtr(unchecked((int)(flags | 0xc0000000))));
            WaitForInput(target, expired);
        }
        finally
        {
            Native.SetKeyboardState(before);
        }
    }

    private static bool LayoutTypes(IntPtr target, uint letter)
    {
        const uint keepState = 4;
        var layout = Native.GetKeyboardLayout(Native.GetWindowThreadProcessId(target, out _));
        var typed = new char[8];
        return Native.ToUnicodeEx(letter, 0, new byte[256], typed, typed.Length, keepState, layout) == 1
            && char.ToUpperInvariant(typed[0]) == letter;
    }

    /// <summary>
    /// Waits until the app has handled the posted input: its window thread has emptied the queue and waits for
    /// more. Until then the modifier keys must stay held, and the focus may still move.
    /// </summary>
    private static void WaitForInput(IntPtr target, CancellationToken expired)
    {
        uint thread = Native.GetWindowThreadProcessId(target, out uint process);
        long started = Stopwatch.GetTimestamp();
        for (int idle = 0; idle < 2 && thread != 0;)
        {
            expired.ThrowIfCancellationRequested();
            bool? waiting = ThreadActivity.WaitsForInput(process, thread);
            if (waiting is null)
                return; // The window has closed.
            idle = waiting.Value ? idle + 1 : 0;
            // An app that draws all the time never waits. It still answers between two messages.
            if (idle == 0 && Stopwatch.GetElapsedTime(started) > ContinuousApp
                && Native.SendMessageTimeout(target, 0, IntPtr.Zero, IntPtr.Zero, 3, 100, out _) != IntPtr.Zero)
                return;
            Thread.Sleep(1);
        }
    }

    private static readonly TimeSpan ContinuousApp = TimeSpan.FromSeconds(3);

    private sealed record KeyPress(uint Code, bool Control, bool Shift, bool Alt)
    {
        // Copy, cut and paste, in both forms that Windows supports.
        public bool UsesClipboard => Control ? Code is 'C' or 'X' or 'V' || Code == KeyCodes["Insert"]
            : Shift && (Code == KeyCodes["Insert"] || Code == KeyCodes["Delete"]);

        public static KeyPress Parse(string value)
        {
            string[] parts = value.Split('+', StringSplitOptions.TrimEntries);
            bool control = false, shift = false, alt = false;
            foreach (string modifier in parts[..^1])
            {
                bool repeated = modifier.ToLowerInvariant() switch
                {
                    "ctrl" => control == (control = true),
                    "shift" => shift == (shift = true),
                    "alt" => alt == (alt = true),
                    _ => true
                };
                if (repeated)
                    throw Unknown();
            }

            string name = parts[^1];
            if (name.Length == 1 && char.IsAsciiLetterOrDigit(name[0]))
                return new(char.ToUpperInvariant(name[0]), control, shift, alt);
            if (KeyCodes.TryGetValue(name, out uint code))
                return new(code, control, shift, alt);
            if (name.Length is 2 or 3 && name[0] is 'F' or 'f' && int.TryParse(name.AsSpan(1), out int number) && number is >= 1 and <= 24)
                return new((uint)(0x6F + number), control, shift, alt);
            throw Unknown();

            static ArgumentException Unknown() =>
                new("Use a key such as Enter, F5 or S, with optional Ctrl, Shift and Alt: Ctrl+Shift+S.");
        }
    }
}

/// <summary>Reads from Windows what a thread of another process is waiting for.</summary>
internal static class ThreadActivity
{
    private const int ProcessInformation = 5, LengthMismatch = unchecked((int)0xC0000004);
    private const int WaitingState = 5, WaitingForMessages = 13; // WrUserRequest
    // Offsets in the 64-bit SYSTEM_PROCESS_INFORMATION and the SYSTEM_THREAD_INFORMATION entries after it.
    private const int ThreadCount = 0x04, ProcessId = 0x50, Threads = 0x100;
    private const int ThreadSize = 0x50, ThreadId = 0x30, State = 0x44, WaitReason = 0x48;

    /// <summary>Null if the thread no longer exists.</summary>
    public static bool? WaitsForInput(uint process, uint thread)
    {
        for (int size = 1 << 20; ; size *= 2)
        {
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                int status = NtQuerySystemInformation(ProcessInformation, buffer, size, out _);
                if (status == LengthMismatch && size < 1 << 26)
                    continue;
                if (status < 0)
                    throw new Win32Exception("Windows did not report whether the app has handled the input.");
                for (IntPtr entry = buffer; ; entry += Marshal.ReadInt32(entry))
                {
                    if (Marshal.ReadInt64(entry, ProcessId) == process)
                    {
                        for (int i = 0; i < Marshal.ReadInt32(entry, ThreadCount); i++)
                        {
                            IntPtr item = entry + Threads + i * ThreadSize;
                            if (Marshal.ReadInt64(item, ThreadId) == thread)
                                return Marshal.ReadInt32(item, State) == WaitingState
                                    && Marshal.ReadInt32(item, WaitReason) == WaitingForMessages;
                        }
                        return null;
                    }
                    if (Marshal.ReadInt32(entry) == 0)
                        return null;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int kind, IntPtr buffer, int size, out int needed);
}
