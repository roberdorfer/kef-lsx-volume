using System.Runtime.InteropServices;

// Explorer owns the tray window and forwards clicks and hover, but not the wheel.
// Keep the icon's native identity so the shell can tell us its current screen bounds.
sealed unsafe class WheelTrayIcon : NativeWindow, IDisposable
{
    const int TrayMessage = 0x8000 + 19;
    const uint IconId = 1;
    static readonly uint TaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    readonly Action showMenu;
    readonly Action<int> scroll;
    readonly Func<bool> canScroll;
    Icon? icon;
    bool added;
    bool listening;
    Rectangle hoverBounds;
    nint hoverRoot;
    WheelSteps steps;

    public WheelTrayIcon(Action showMenu, Action<int> scroll, Func<bool> canScroll)
    {
        this.showMenu = showMenu;
        this.scroll = scroll;
        this.canScroll = canScroll;
        CreateHandle(new CreateParams()); // top-level to receive TaskbarCreated after Explorer restarts
    }

    public void SetIcon(Icon value)
    {
        icon = value;
        UpdateIcon();
    }

    public void EnsureAdded()
    {
        if (!added && icon != null) UpdateIcon();
    }

    void UpdateIcon()
    {
        if (Handle == 0 || icon == null) return;
        var data = IconData();
        data.flags = 1 | 2 | 4; // NIF_MESSAGE | NIF_ICON | NIF_TIP
        data.callback = TrayMessage;
        data.icon = icon.Handle;
        appName.AsSpan().CopyTo(new Span<char>(data.tip, 127));
        // Keep legacy Shell callbacks, as WinForms NotifyIcon did for left/right clicks.
        added = Shell_NotifyIconW(added ? 1u : 0u, ref data);
    }

    NotifyData IconData() => new() { size = (uint)sizeof(NotifyData), window = Handle, id = IconId };

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == TrayMessage && (uint)m.WParam == IconId)
        {
            switch ((int)m.LParam)
            {
                case 0x0200: // WM_MOUSEMOVE from our icon
                    if (!listening && canScroll()) BeginHover();
                    break;
                case 0x0202: // WM_LBUTTONUP
                case 0x0205: // WM_RBUTTONUP
                    EndHover();
                    showMenu();
                    break;
            }
            return;
        }
        if ((uint)m.Msg == TaskbarCreated)
        {
            EndHover();
            added = false;
            EnsureAdded();
        }
        else if (m.Msg == 0x00FF && listening) // WM_INPUT
        {
            ReadMouse(m.LParam);
        }
        base.WndProc(ref m);
    }

    Rectangle IconBounds()
    {
        var id = new IconIdentifier { size = (uint)sizeof(IconIdentifier), window = Handle, id = IconId };
        return Shell_NotifyIconGetRect(ref id, out var r) == 0
            ? Rectangle.FromLTRB(r.left, r.top, r.right, r.bottom) : Rectangle.Empty;
    }

    static nint RootAt(Point p) => GetAncestor(WindowFromPoint(p), 2); // GA_ROOT

    void BeginHover()
    {
        Point p = Cursor.Position;
        hoverBounds = IconBounds();
        if (!hoverBounds.Contains(p)) return;
        hoverRoot = RootAt(p);
        if (hoverRoot == 0) return;
        GetWindowThreadProcessId(hoverRoot, out uint target);
        GetWindowThreadProcessId(GetShellWindow(), out uint shell);
        if (target == 0 || target != shell) return;
        listening = RegisterMouse(0x100, Handle); // RIDEV_INPUTSINK, receive wheel without focus
    }

    void EndHover()
    {
        if (listening) RegisterMouse(1, 0); // RIDEV_REMOVE
        listening = false;
        steps = default;
    }

    void ReadMouse(nint packet)
    {
        uint pos = GetMessagePos();
        var p = new Point((short)pos, (short)(pos >> 16));
        if (!hoverBounds.Contains(p) || !canScroll())
        {
            EndHover();
            return;
        }
        RawInput input = default;
        uint size = (uint)sizeof(RawInput);
        if (GetRawInputData(packet, 0x10000003, &input, ref size, (uint)sizeof(RawHeader)) != sizeof(RawInput)
            || input.header.type != 0 || (input.mouse.buttonFlags & 0x0400) == 0) return; // RI_MOUSE_WHEEL

        // The overflow panel can close, the icon can move or another window can cover it
        // without the cursor moving. Check the live shell bounds and topmost window on each scroll.
        if (RootAt(p) != hoverRoot || !IconBounds().Contains(p))
        {
            EndHover();
            return;
        }
        int count = steps.Add(input.mouse.buttonData);
        if (count != 0) scroll(count);
    }

    static bool RegisterMouse(uint flags, nint window)
    {
        var device = new RawDevice { usagePage = 1, usage = 2, flags = flags, target = window };
        return RegisterRawInputDevices(ref device, 1, (uint)sizeof(RawDevice));
    }

    public void Dispose()
    {
        if (Handle == 0) return;
        EndHover();
        var data = IconData();
        Shell_NotifyIconW(2, ref data); // NIM_DELETE
        added = false;
        icon = null;
        DestroyHandle();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NotifyData
    {
        public uint size;
        public nint window;
        public uint id, flags, callback;
        public nint icon;
        public fixed char tip[128];
        public uint state, stateMask;
        public fixed char info[256];
        public uint version;
        public fixed char infoTitle[64];
        public uint infoFlags;
        public Guid guid;
        public nint balloonIcon;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct IconIdentifier { public uint size; public nint window; public uint id; public Guid guid; }
    [StructLayout(LayoutKind.Sequential)]
    struct Rect { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct RawDevice { public ushort usagePage, usage; public uint flags; public nint target; }
    [StructLayout(LayoutKind.Sequential)]
    struct RawHeader { public uint type, size; public nint device, wParam; }
    [StructLayout(LayoutKind.Sequential)]
    struct RawMouse
    {
        public ushort flags, padding, buttonFlags;
        public short buttonData;
        public uint rawButtons;
        public int x, y;
        public uint extra;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct RawInput { public RawHeader header; public RawMouse mouse; }

    [DllImport("shell32.dll", ExactSpelling = true)]
    static extern bool Shell_NotifyIconW(uint message, ref NotifyData data);
    [DllImport("shell32.dll", ExactSpelling = true)]
    static extern int Shell_NotifyIconGetRect(ref IconIdentifier id, out Rect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] static extern bool RegisterRawInputDevices(ref RawDevice device, uint count, uint size);
    [DllImport("user32.dll")] static extern uint GetRawInputData(nint packet, uint command, RawInput* data, ref uint size, uint headerSize);
    [DllImport("user32.dll")] static extern uint GetMessagePos();
    [DllImport("user32.dll")] static extern nint WindowFromPoint(Point p);
    [DllImport("user32.dll")] static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] static extern nint GetShellWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint pid);
}
