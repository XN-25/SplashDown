using System.Drawing;
using System.Runtime.InteropServices;
using SplashDown.Core.Models;

namespace SplashDown.Automation;

/// <summary>
/// Win32 synthesized input via SendInput and clipboard. Pointer positions are
/// physical screen pixels; callers apply DPI/canvas mapping first.
/// </summary>
public sealed class Win32InputSimulator : InputSimulatorBase, ITargetFocuser
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint MouseEventLeftDown = 0x0002;
    private const uint MouseEventLeftUp = 0x0004;
    private const uint MouseEventWheel = 0x0800;
    private const uint KeyEventExtendedKey = 0x0001;
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventUnicode = 0x0004;
    private const uint MapVkToVsc = 0;
    private const int NativeKeyHoldMs = 25;

    private static readonly IReadOnlyDictionary<string, ushort> VirtualKeys = BuildVirtualKeyMap();
    private static readonly HashSet<ushort> ExtendedVirtualKeys =
    [
        0x21, // PageUp
        0x22, // PageDown
        0x23, // End
        0x24, // Home
        0x25, // Left
        0x26, // Up
        0x27, // Right
        0x28, // Down
        0x2D, // Insert
        0x2E  // Delete
    ];

    private readonly Action<Point> _movePointer;
    private readonly Action _mouseButtonDown;
    private readonly Action _mouseButtonUp;
    private readonly Action<uint, uint> _sendMouseInput;
    private readonly Action<ushort, uint> _sendKeyboardInput;
    private readonly bool _isNativeKeyboard;

    public Win32InputSimulator()
        : base(new Win32Clipboard())
    {
        _movePointer = point => SetCursorPos(point.X, point.Y);
        _mouseButtonDown = () => SendMouseInput(MouseEventLeftDown, 0);
        _mouseButtonUp = () => SendMouseInput(MouseEventLeftUp, 0);
        _sendMouseInput = SendMouseInput;
        _sendKeyboardInput = SendKeyboardInput;
        _isNativeKeyboard = true;
    }

    public Win32InputSimulator(IClipboard clipboard)
        : base(clipboard)
    {
        _movePointer = point => SetCursorPos(point.X, point.Y);
        _mouseButtonDown = () => SendMouseInput(MouseEventLeftDown, 0);
        _mouseButtonUp = () => SendMouseInput(MouseEventLeftUp, 0);
        _sendMouseInput = SendMouseInput;
        _sendKeyboardInput = SendKeyboardInput;
        _isNativeKeyboard = true;
    }

    internal Win32InputSimulator(
        IClipboard clipboard,
        Action<Point> movePointer,
        Action mouseButtonDown,
        Action mouseButtonUp,
        Action<uint, uint> sendMouseInput,
        Action<ushort, uint>? sendKeyboardInput = null)
        : base(clipboard)
    {
        _movePointer = movePointer ?? throw new ArgumentNullException(nameof(movePointer));
        _mouseButtonDown = mouseButtonDown ?? throw new ArgumentNullException(nameof(mouseButtonDown));
        _mouseButtonUp = mouseButtonUp ?? throw new ArgumentNullException(nameof(mouseButtonUp));
        _sendMouseInput = sendMouseInput ?? throw new ArgumentNullException(nameof(sendMouseInput));
        _sendKeyboardInput = sendKeyboardInput ?? SendKeyboardInput;
        _isNativeKeyboard = sendKeyboardInput is null;
    }

    /// <summary>
    /// Optional overlay hook invoked with physical screen pixels and the
    /// pointer gesture kind ("click", "drag", "scroll", or "hover"). Never
    /// allowed to block or break synthesized input.
    /// </summary>
    public Action<int, int, string>? OnPointerAction { get; init; }

    public override void Click(Point point)
    {
        NotifyPointer(point, "click");
        MovePointer(point);
        MouseButtonDown();
        MouseButtonUp();
    }

    public override void Hover(Point point)
    {
        NotifyPointer(point, "hover");
        MovePointer(point);
    }

    public override void Drag(Point from, Point to, int steps)
    {
        var path = DragPath.Build(from, to, steps);
        NotifyPointer(path[0], "drag");
        MovePointer(path[0]);
        MouseButtonDown();
        try
        {
            for (var i = 1; i < path.Count; i++)
            {
                NotifyPointer(path[i], "drag");
                MovePointer(path[i]);
            }
        }
        finally
        {
            MouseButtonUp();
        }
    }

    /// <summary>
    /// Brings the window under the target element to the foreground so
    /// synthesized clicks/keystrokes land in the intended app.
    /// </summary>
    public void FocusTarget(UIElement? target)
    {
        if (target?.BoundingBox is not { } box)
        {
            return;
        }

        if (!double.IsFinite(box.X) ||
            !double.IsFinite(box.Y) ||
            !double.IsFinite(box.Width) ||
            !double.IsFinite(box.Height))
        {
            return;
        }

        var x = (int)Math.Round(box.X + (box.Width / 2.0));
        var y = (int)Math.Round(box.Y + (box.Height / 2.0));

        var hwnd = WindowFromPoint(new POINT { X = x, Y = y });
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var root = GetAncestor(hwnd, GaRoot);
        if (root == IntPtr.Zero)
        {
            root = hwnd;
        }

        if (IsIconic(root))
        {
            ShowWindow(root, SwRestore);
        }

        SetForegroundWindow(root);
        Thread.Sleep(120);
    }

    public override void Wheel(int delta, Point? at)
    {
        if (at is { } point)
        {
            NotifyPointer(point, "scroll");
            MovePointer(point);
        }

        _sendMouseInput(MouseEventWheel, unchecked((uint)delta));
    }

    public override void SendKeys(string keys)
    {
        ArgumentNullException.ThrowIfNull(keys);

        foreach (var ch in keys)
        {
            SendUnicodeCharacter(ch, KeyEventUnicode);
            SendUnicodeCharacter(ch, KeyEventUnicode | KeyEventKeyUp);
        }
    }

    public override void KeyCombo(string[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);

        var pressed = new List<ushort>(keys.Length);
        foreach (var key in keys)
        {
            if (string.IsNullOrWhiteSpace(key) || !VirtualKeys.TryGetValue(key.Trim(), out var virtualKey))
            {
                continue;
            }

            _sendKeyboardInput(virtualKey, BuildKeyFlags(virtualKey, 0));
            pressed.Add(virtualKey);
            if (_isNativeKeyboard && IsModifierVirtualKey(virtualKey))
            {
                // Heavy apps (Word) need a brief latch after a modifier is
                // held down before the next key is pressed, otherwise Ctrl+V
                // can drop the Ctrl and send a bare "v".
                Thread.Sleep(15);
            }
        }

        if (pressed.Count > 0 && _isNativeKeyboard)
        {
            // Frame-polled apps/games need a brief key-down window to see the tap.
            Thread.Sleep(NativeKeyHoldMs);
        }

        // Release non-modifiers first, then pause 15ms before releasing
        // modifiers so the character key lands while the modifier is still held.
        var nonModifiers = pressed.Where(vk => !IsModifierVirtualKey(vk)).ToList();
        var modifiers = pressed.Where(IsModifierVirtualKey).ToList();

        for (var i = nonModifiers.Count - 1; i >= 0; i--)
        {
            _sendKeyboardInput(nonModifiers[i], BuildKeyFlags(nonModifiers[i], KeyEventKeyUp));
        }

        if (modifiers.Count > 0 && _isNativeKeyboard)
        {
            Thread.Sleep(15);
        }

        for (var i = modifiers.Count - 1; i >= 0; i--)
        {
            _sendKeyboardInput(modifiers[i], BuildKeyFlags(modifiers[i], KeyEventKeyUp));
        }
    }

    /// <summary>
    /// Returns true for modifier virtual keys (Shift, Ctrl, Alt, Win) that need
    /// an extra latch pause in native keyboard mode. Returns false for all other
    /// keys including letters, digits, and navigation keys.
    /// </summary>
    internal static bool IsModifierVirtualKey(ushort vk)
    {
        return vk is 0x10 or 0x11 or 0x12 or 0x5B;
    }

    internal static uint BuildKeyFlags(ushort virtualKey, uint baseFlags)
    {
        return ExtendedVirtualKeys.Contains(virtualKey)
            ? baseFlags | KeyEventExtendedKey
            : baseFlags;
    }

    internal static ushort ResolveScanCode(ushort virtualKey)
    {
        return (ushort)MapVirtualKeyW(virtualKey, MapVkToVsc);
    }

    protected override void MovePointer(Point point)
    {
        _movePointer(point);
    }

    protected override void MouseButtonDown()
    {
        _mouseButtonDown();
    }

    protected override void MouseButtonUp()
    {
        _mouseButtonUp();
    }

    private void NotifyPointer(Point point, string kind)
    {
        var callback = OnPointerAction;
        if (callback is null)
        {
            return;
        }

        try
        {
            callback(point.X, point.Y, kind);
        }
        catch
        {
            // Overlay feedback is best-effort and must never break input.
        }
    }

    private static void SendMouseInput(uint flags, uint mouseData)
    {
        var input = new INPUT
        {
            Type = InputMouse,
            Union = new InputUnion
            {
                Mouse = new MOUSEINPUT
                {
                    Flags = flags,
                    MouseData = mouseData
                }
            }
        };

        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static void SendKeyboardInput(ushort virtualKey, uint flags)
    {
        var input = new INPUT
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KEYBDINPUT
                {
                    VirtualKey = virtualKey,
                    ScanCode = ResolveScanCode(virtualKey),
                    Flags = flags
                }
            }
        };

        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static void SendUnicodeCharacter(char character, uint flags)
    {
        var input = new INPUT
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KEYBDINPUT
                {
                    ScanCode = character,
                    Flags = flags
                }
            }
        };

        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static IReadOnlyDictionary<string, ushort> BuildVirtualKeyMap()
    {
        var map = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
        {
            ["ctrl"] = 0x11,
            ["control"] = 0x11,
            ["alt"] = 0x12,
            ["shift"] = 0x10,
            ["win"] = 0x5B,
            ["enter"] = 0x0D,
            ["return"] = 0x0D,
            ["tab"] = 0x09,
            ["esc"] = 0x1B,
            ["escape"] = 0x1B,
            ["space"] = 0x20,
            ["backspace"] = 0x08,
            ["delete"] = 0x2E,
            ["insert"] = 0x2D,
            ["up"] = 0x26,
            ["down"] = 0x28,
            ["left"] = 0x25,
            ["right"] = 0x27,
            ["home"] = 0x24,
            ["end"] = 0x23,
            ["pageup"] = 0x21,
            ["pagedown"] = 0x22
        };

        for (var c = 'A'; c <= 'Z'; c++)
        {
            map[c.ToString()] = c;
        }

        for (var c = '0'; c <= '9'; c++)
        {
            map[c.ToString()] = c;
        }

        for (var i = 1; i <= 12; i++)
        {
            map[$"f{i}"] = (ushort)(0x6F + i);
        }

        return map;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    private const uint GaRoot = 2;
    private const int SwRestore = 9;

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MOUSEINPUT Mouse;

        [FieldOffset(0)]
        public KEYBDINPUT Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    /// <summary>Win32 clipboard (CF_UNICODETEXT) so paste can save and restore it.</summary>
    private sealed class Win32Clipboard : IClipboard
    {
        private const uint CfUnicodeText = 13;
        private const uint GlobalMemMoveable = 0x0002;
        private const int OpenAttempts = 10;
        private const int OpenRetryDelayMs = 15;

        /// <summary>
        /// Another process often holds the clipboard briefly; a single
        /// OpenClipboard attempt silently failing would leave Paste sending
        /// Ctrl+V against the user's old clipboard contents.
        /// </summary>
        private static bool TryOpenClipboardWithRetry(
            int maxAttempts = OpenAttempts,
            int delayMs = OpenRetryDelayMs)
        {
            var attempts = Math.Max(1, maxAttempts);
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                if (OpenClipboard(IntPtr.Zero))
                {
                    return true;
                }

                if (attempt + 1 < attempts)
                {
                    Thread.Sleep(delayMs);
                }
            }

            return false;
        }

        public string? GetText()
        {
            if (!TryOpenClipboardWithRetry())
            {
                return null;
            }

            try
            {
                if (!IsClipboardFormatAvailable(CfUnicodeText))
                {
                    return null;
                }

                var handle = GetClipboardData(CfUnicodeText);
                if (handle == IntPtr.Zero)
                {
                    return null;
                }

                var pointer = GlobalLock(handle);
                if (pointer == IntPtr.Zero)
                {
                    return null;
                }

                try
                {
                    return Marshal.PtrToStringUni(pointer);
                }
                finally
                {
                    GlobalUnlock(handle);
                }
            }
            finally
            {
                CloseClipboard();
            }
        }

        public void SetText(string text)
        {
            // Restoring the previous clipboard is best-effort.
            _ = TrySetText(text);
        }

        public bool TrySetText(string text)
        {
            ArgumentNullException.ThrowIfNull(text);

            if (!TryOpenClipboardWithRetry())
            {
                return false;
            }

            try
            {
                if (!EmptyClipboard())
                {
                    return false;
                }

                var byteCount = (uint)((text.Length + 1) * sizeof(char));
                var global = GlobalAlloc(GlobalMemMoveable, (UIntPtr)byteCount);
                if (global == IntPtr.Zero)
                {
                    return false;
                }

                var pointer = GlobalLock(global);
                if (pointer == IntPtr.Zero)
                {
                    GlobalFree(global);
                    return false;
                }

                try
                {
                    if (text.Length > 0)
                    {
                        Marshal.Copy(text.ToCharArray(), 0, pointer, text.Length);
                    }

                    Marshal.WriteInt16(pointer, text.Length * sizeof(char), 0);
                }
                finally
                {
                    GlobalUnlock(global);
                }

                if (SetClipboardData(CfUnicodeText, global) == IntPtr.Zero)
                {
                    GlobalFree(global);
                    return false;
                }

                return true;
            }
            finally
            {
                CloseClipboard();
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetClipboardData(uint uFormat);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsClipboardFormatAvailable(uint format);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr hMem);
    }
}
