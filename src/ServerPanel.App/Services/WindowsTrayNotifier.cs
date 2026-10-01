using System.Runtime.InteropServices;

namespace ServerPanel.App.Services;

/// <summary>Displays a Windows notification-area balloon owned by the panel window.</summary>
internal sealed class WindowsTrayNotifier : IDisposable
{
    private NotifyIconData _data;
    private bool _added;

    public void Show(nint window, string message)
    {
        if (!OperatingSystem.IsWindows() || window == 0) return;
        if (!_added)
        {
            _data = new NotifyIconData
            {
                Size = (uint)Marshal.SizeOf<NotifyIconData>(),
                Window = window,
                Id = 9145,
                Flags = 2 | 4,
                Icon = LoadIcon(0, 32515),
                Tip = "ServerPanel — уведомления",
                Info = string.Empty,
                InfoTitle = string.Empty,
            };
            _added = ShellNotifyIcon(0, ref _data);
        }
        if (!_added) return;
        _data.Flags = 16;
        _data.InfoTitle = "ServerPanel";
        _data.Info = message.Length > 255 ? message[..255] : message;
        _data.InfoFlags = 2;
        ShellNotifyIcon(1, ref _data);
    }

    public void Dispose()
    {
        if (!_added) return;
        ShellNotifyIcon(2, ref _data);
        _added = false;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid GuidItem;
        public nint BalloonIcon;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("user32.dll", EntryPoint = "LoadIconW")]
    private static extern nint LoadIcon(nint instance, nint name);
}
