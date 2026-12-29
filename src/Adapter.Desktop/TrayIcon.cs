using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Adapter.Desktop;

/// <summary>One shell registration per main HWND. WPF owns both the HWND and the icon handles.</summary>
internal sealed class TrayIcon : IDisposable
{
    internal enum Operation : uint { Add = 0, Modify = 1, Delete = 2, SetVersion = 4 }
    internal delegate bool Notify(Operation operation, ref IconData data);
    internal enum Item { None, Open, Profiles, Status, Start, Stop, Restart, Exit, Routes, Host }
    internal delegate Item Track(nint menu, int x, int y, nint owner);

    private const int IconId = 1;
    internal const int Callback = 0x8000 + 81; // WM_APP + 81
    private const int Select = 0x400, KeySelect = 0x401, ContextMenu = 0x7B;
    private const int GetIcon = 0x7F;
    private const uint Message = 1, Icon = 2, Tip = 4, ShowTip = 0x80;
    private const uint ReturnCommand = 0x100, RightButton = 2, NoNotify = 0x80;
    private const uint Grayed = 1, Separator = 0x800;
    internal const uint FirstRouteId = 100;
    private readonly MainWindow _window;
    private readonly DesktopViewModel _model;
    private readonly HwndSource _source;
    private readonly Notify _notify;
    private readonly Track _track;
    private readonly int _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    private bool _registered;
    private bool _disposed;

    internal TrayIcon(MainWindow window, DesktopViewModel model, Notify? notify, Track? track)
    {
        _window = window;
        _model = model;
        _notify = notify ?? Shell_NotifyIconW;
        _track = track ?? TrackNativeMenu;
        _source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle)!;
        _source.AddHook(WindowProc);
    }

    private IconData Identity() => new()
    {
        Size = Marshal.SizeOf<IconData>(), Window = _source.Handle, Id = IconId
    };

    internal bool EnsureRegistered()
    {
        if (_disposed || _taskbarCreated == 0) return false;
        var data = Identity();
        data.Flags = Message | Icon | Tip | ShowTip;
        data.CallbackMessage = Callback;
        data.Icon = SendMessageW(data.Window, GetIcon, 0, 0); // ICON_SMALL
        if (data.Icon == 0) data.Icon = SendMessageW(data.Window, GetIcon, 1, 0);
        if (data.Icon == 0) return false;
        data.Tip = _model.Title;

        // Explorer may restart between initial registration and the request to hide.
        if (_registered && _notify(Operation.Modify, ref data)) return true;
        _registered = _notify(Operation.Add, ref data);
        if (!_registered) return false;
        data.Version = 4;
        if (_notify(Operation.SetVersion, ref data)) return true;
        Remove();
        return false;
    }

    private nint WindowProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (_disposed) return 0;
        if (message == _taskbarCreated && message != 0)
        {
            _window.Dispatcher.InvokeAsync(() => _window.EnsureTray());
            return 0;
        }
        if (message != Callback || ((lParam >> 16) & 0xffff) != IconId) return 0;
        handled = true;
        // Do not close the owner underneath the wizard, an editor or a confirmation.
        if (!_registered || !IsWindowEnabled(hwnd)) return 0;
        switch ((int)(lParam & 0xffff))
        {
            case Select:
            case KeySelect:
                _window.RestoreFromTray();
                break;
            case ContextMenu:
                var choice = ShowMenu(hwnd, (short)wParam, (short)(wParam >> 16));
                if (choice != Item.None)
                    _window.Dispatcher.InvokeAsync(() => OnMenuCommand(choice));
                break;
        }
        return 0;
    }

    private static Item TrackNativeMenu(nint menu, int x, int y, nint hwnd)
    {
        SetForegroundWindow(hwnd);
        var choice = TrackPopupMenu(menu, ReturnCommand | RightButton | NoNotify, x, y, 0, hwnd, 0);
        PostMessageW(hwnd, 0, 0, 0); // WM_NULL lets the shell dismiss a subsequent popup.
        return (Item)choice;
    }

    private Item ShowMenu(nint hwnd, int x, int y)
    {
        var menu = CreatePopupMenu();
        if (menu == 0) return Item.None;
        bool Add(Item item) => AppendMenuW(menu, 0, (nuint)item, _model["Tray" + item]);
        bool Divider() => AppendMenuW(menu, Separator, 0, "");
        uint routeRows = 0;
        void InsertRoute(string text)
        {
            if (InsertMenuW(menu, (uint)Item.Host, Grayed, FirstRouteId + routeRows, text))
                routeRows++;
        }
        void Update(object? sender, EventArgs args)
        {
            ModifyMenuW(menu, (uint)Item.Status, Grayed, (nuint)Item.Status, $"{_model["Server"]}: {_model.Status}");
            var routes = _model.ReadRoutes(4);
            ModifyMenuW(menu, (uint)Item.Routes, Grayed, (nuint)Item.Routes, routes.Counts);
            while (routeRows != 0) DeleteMenu(menu, FirstRouteId + --routeRows, 0);
            foreach (var endpoint in routes.Endpoints)
            {
                var url = endpoint.Url.Length <= 56 ? endpoint.Url : endpoint.Url[..55] + "…";
                InsertRoute($"{url}  ·  {endpoint.Label}");
            }
            if (routes.Total > routes.Endpoints.Count)
                InsertRoute(_model.MoreRoutes(routes.Total - routes.Endpoints.Count));
            ModifyMenuW(menu, (uint)Item.Host, Grayed, (nuint)Item.Host, routes.Host);
            EnableMenuItem(menu, (uint)Item.Profiles, _model.Busy ? Grayed : 0);
            foreach (var item in new[] { Item.Start, Item.Stop, Item.Restart })
                EnableMenuItem(menu, (uint)item, _model.ControlCommand.CanExecute(item.ToString()) ? 0 : Grayed);
        }
        try
        {
            if (!Add(Item.Open) || !Add(Item.Profiles) || !Divider() ||
                !AppendMenuW(menu, Grayed, (nuint)Item.Status, "") ||
                !AppendMenuW(menu, Grayed, (nuint)Item.Routes, "") ||
                !AppendMenuW(menu, Grayed, (nuint)Item.Host, "") ||
                !Add(Item.Start) || !Add(Item.Stop) || !Add(Item.Restart) ||
                !Divider() || !Add(Item.Exit)) return Item.None;
            Update(null, EventArgs.Empty);
            // TrackPopupMenu runs a nested message loop. A pending server command may finish here.
            _model.ControlCommand.CanExecuteChanged += Update;
            return _track(menu, x, y, hwnd);
        }
        finally
        {
            _model.ControlCommand.CanExecuteChanged -= Update;
            DestroyMenu(menu);
        }
    }

    private async void OnMenuCommand(Item choice)
    {
        if (_disposed || !_registered || !IsWindowEnabled(_source.Handle)) return;
        switch (choice)
        {
            case Item.Open:
                _window.RestoreFromTray();
                break;
            case Item.Profiles when !_model.Busy:
                _window.RestoreFromTray();
                _model.Page = (int)DesktopPage.Profiles;
                break;
            case Item.Exit:
                _window.ExitApplication();
                break;
            case Item.Start or Item.Stop or Item.Restart:
                // Recheck after closing the menu; never queue a stale or duplicate operation.
                var action = choice.ToString();
                if (!_model.ControlCommand.CanExecute(action)) return;
                await _model.ControlCommand.ExecuteAsync(action);
                if (!_disposed && (_model.Error != null || _model.SetupCancelled || _model.PreferenceError != null))
                    _window.RestoreFromTray();
                break;
        }
    }

    private void Remove()
    {
        if (!_registered) return;
        _registered = false;
        var data = Identity();
        _notify(Operation.Delete, ref data);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _source.RemoveHook(WindowProc);
        Remove();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct IconData
    {
        public int Size;
        public nint Window;
        public int Id;
        public uint Flags;
        public int CallbackMessage;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string? InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    internal static extern bool Shell_NotifyIconW(Operation operation, ref IconData data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] private static extern nint SendMessageW(nint hwnd, int message, nint w, nint l);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hwnd, int message, nint w, nint l);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string text);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool InsertMenuW(nint menu, uint before, uint flags, nuint id, string text);
    [DllImport("user32.dll")] private static extern bool DeleteMenu(nint menu, uint item, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool ModifyMenuW(nint menu, uint position, uint flags, nuint id, string text);
    [DllImport("user32.dll")] private static extern int EnableMenuItem(nint menu, uint item, uint flags);
    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);
}
