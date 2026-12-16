using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Win32;

namespace MusicSpin.App.Services.Taskbar;

/// <summary>
/// The Windows taskbar thumbnail buttons (#142): <c>ITaskbarList3::ThumbBarAddButtons</c> and
/// <c>ThumbBarUpdateButtons</c> on the main window's HWND, with clicks read from the window procedure (a
/// <see cref="Win32Properties"/> hook) as <c>WM_COMMAND</c> / <c>THBN_CLICKED</c>. The <c>TaskbarButtonCreated</c>
/// message says when buttons can be added: when the window first shows, and again after Explorer restarts.
/// <para>The pictures are the player bar's icons (<see cref="TaskbarIcons"/>) at the small-icon size for the window's
/// DPI, white on a dark taskbar and near black on a light one; all four glyphs are cached together and drawn again only
/// when the DPI or the taskbar's theme changes. Out-of-proc <c>ITaskbarList3</c> COM calls and Registry reads run on a
/// dedicated STA worker thread with coalescing so the UI thread never blocks on Explorer (#236).</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class WindowsTaskbarThumbnail : ITaskbarThumbnail
{
    private static readonly Guid TaskbarListClass = new("56fdf344-fd6d-11d0-958a-006097c9a090");
    private static readonly Guid ITaskbarList3 = new("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf");

    private const int HrInitSlot = 3;
    private const int ThumbBarAddButtonsSlot = 15;
    private const int ThumbBarUpdateButtonsSlot = 16;

    private const uint WmSettingChange = 0x001A;
    private const uint WmCommand = 0x0111;
    private const uint WmDpiChanged = 0x02E0;
    private const int ThbnClicked = 0x1800;
    private const uint ThbIcon = 0x2;
    private const uint ThbTooltip = 0x4;
    private const uint ThbFlags = 0x8;
    private const uint ThbfDisabled = 0x1;
    private const int SmCxSmIcon = 49;
    private const uint MsgfltAllow = 1;
    private const uint ClsctxInprocServer = 1;
    private const uint CoinitApartmentThreaded = 0x2;
    private const int RpcEChangedMode = unchecked((int)0x80010106);

    private static readonly TimeSpan DisposeJoinTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly Color DarkTaskbarGlyph = Colors.White;
    private static readonly Color LightTaskbarGlyph = Color.FromRgb(0x1F, 0x1F, 0x1F);
    private static readonly ThumbGlyph[] AllGlyphs = [ThumbGlyph.Previous, ThumbGlyph.Play, ThumbGlyph.Pause, ThumbGlyph.Next];

    private readonly object _gate = new();
    private readonly Window _window;
    private readonly IntPtr _hwnd;
    private readonly uint _buttonCreated;
    private readonly AppLog _log;
    private readonly IUiDispatcher? _ui;
    private readonly Win32Properties.CustomWndProcHookCallback _hook;
    private readonly Dictionary<ThumbGlyph, IntPtr> _icons = [];
    private readonly List<IntPtr> _retiredIcons = [];
    private readonly Thread _worker;

    // Owned by _worker.
    private IntPtr _taskbar;
    private bool _workerIsLight;

    // Owned by UI thread.
    private IReadOnlyList<ThumbButton>? _buttons;
    private bool _isLight;
    private int _iconSize;

    // Guarded by _gate.
    private PendingTaskbarOperation<ButtonSnapshot[]> _pending;
    private bool _pendingThemeCheck;
    private bool _failed;
    private bool _disposed;

    private WindowsTaskbarThumbnail(Window window, IntPtr hwnd, AppLog log, IUiDispatcher? ui)
    {
        _window = window;
        _hwnd = hwnd;
        _log = log;
        _ui = ui;
        _buttonCreated = RegisterWindowMessageW("TaskbarButtonCreated");
        if (_buttonCreated == 0)
        {
            Marshal.ThrowExceptionForHR(Marshal.GetHRForLastWin32Error());
        }

        // An elevated app gets neither message from Explorer unless it lets them through (a no-op otherwise).
        _ = ChangeWindowMessageFilterEx(hwnd, _buttonCreated, MsgfltAllow, IntPtr.Zero);
        _ = ChangeWindowMessageFilterEx(hwnd, WmCommand, MsgfltAllow, IntPtr.Zero);

        Exception? initError = null;
        var initialLight = false;
        using var initReady = new ManualResetEventSlim();
        _worker = new Thread(() => WorkerLoop(initReady, light => initialLight = light, error => initError = error))
        {
            Name = "MusicSpin Taskbar",
            IsBackground = true,
        };
        _worker.SetApartmentState(ApartmentState.STA);
        _worker.Start();
        initReady.Wait();
        if (initError is not null)
        {
            _worker.Join(DisposeJoinTimeout);
            ExceptionDispatchInfo.Capture(initError).Throw();
        }

        _isLight = initialLight;
        _hook = WndProc;
        Win32Properties.AddWndProcHookCallback(window, _hook);
    }

    /// <summary>The thumbnail buttons of <paramref name="window"/>, or null where there are none (not a Win32 window,
    /// or a taskbar that can't be reached: logged).</summary>
    public static WindowsTaskbarThumbnail? TryCreate(Window window, AppLog log, IUiDispatcher? ui = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(log);
        if (window.TryGetPlatformHandle() is not { HandleDescriptor: "HWND" } handle)
        {
            return null; // the headless tests' window, or another backend
        }

        try
        {
            return new WindowsTaskbarThumbnail(window, handle.Handle, log, ui);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.Write($"The taskbar thumbnail buttons are off: the taskbar can't be reached ({ex.Message}).", ex);
            return null;
        }
    }

    public bool IsReady { get; private set; }

    public event EventHandler? Ready;

    public event EventHandler<int>? Clicked;

    public event EventHandler? Failed;

    public void Add(IReadOnlyList<ThumbButton> buttons) => Enqueue(isAdd: true, buttons);

    public void Update(IReadOnlyList<ThumbButton> buttons) => Enqueue(isAdd: false, buttons);

    public void Dispose()
    {
        List<IntPtr>? iconsToRetire = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pending.Clear();
            _pendingThemeCheck = false;
        }

        Win32Properties.RemoveWndProcHookCallback(_window, _hook);
        if (_icons.Count > 0)
        {
            iconsToRetire = [.. _icons.Values];
            _icons.Clear();
        }

        lock (_gate)
        {
            if (iconsToRetire is not null)
            {
                _retiredIcons.AddRange(iconsToRetire);
            }

            Monitor.PulseAll(_gate);
        }

        if (Environment.CurrentManagedThreadId != _worker.ManagedThreadId)
        {
            _worker.Join(DisposeJoinTimeout);
        }
    }

    private void Enqueue(bool isAdd, IReadOnlyList<ThumbButton> buttons)
    {
        ArgumentNullException.ThrowIfNull(buttons);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed)
            {
                return;
            }
        }

        EnsureIcons();
        var snapshot = new ButtonSnapshot[buttons.Count];
        for (var i = 0; i < buttons.Count; i++)
        {
            var button = buttons[i];
            snapshot[i] = new ButtonSnapshot((uint)button.Id, _icons[button.Glyph], button.ToolTip, button.IsEnabled);
        }

        _buttons = buttons;
        lock (_gate)
        {
            if (_disposed || _failed)
            {
                return;
            }

            if (isAdd)
            {
                _pending.EnqueueAdd(snapshot);
            }
            else
            {
                _pending.EnqueueUpdate(snapshot);
            }

            Monitor.PulseAll(_gate);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (Volatile.Read(ref _disposed))
        {
            return IntPtr.Zero;
        }

        if (msg == _buttonCreated)
        {
            IsReady = true;
            _buttons = null;
            Ready?.Invoke(this, EventArgs.Empty);
        }
        else if (msg == WmCommand && (int)(((ulong)wParam >> 16) & 0xFFFF) == ThbnClicked)
        {
            handled = true;
            Clicked?.Invoke(this, (int)((ulong)wParam & 0xFFFF));
        }
        else if (msg == WmDpiChanged)
        {
            Redraw();
        }
        else if (msg == WmSettingChange && lParam != IntPtr.Zero && Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet")
        {
            lock (_gate)
            {
                if (!_disposed && !_failed)
                {
                    _pendingThemeCheck = true;
                    Monitor.PulseAll(_gate);
                }
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>A new DPI or taskbar theme: the pictures are drawn again, and the buttons shown get them.</summary>
    private void Redraw()
    {
        RetireCurrentIcons();
        try
        {
            if (_buttons is { } buttons)
            {
                Update(buttons);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Write($"The taskbar thumbnail buttons could not be drawn again ({ex.Message}).", ex);
        }
    }

    private void EnsureIcons()
    {
        var size = GetSystemMetricsForDpi(SmCxSmIcon, GetDpiForWindow(_hwnd));
        if (size <= 0)
        {
            size = 16;
        }

        if (_icons.Count == AllGlyphs.Length && _iconSize == size)
        {
            return;
        }

        RetireCurrentIcons();
        var color = _isLight ? LightTaskbarGlyph : DarkTaskbarGlyph;
        var created = new Dictionary<ThumbGlyph, IntPtr>(AllGlyphs.Length);
        try
        {
            foreach (var glyph in AllGlyphs)
            {
                var pixels = TaskbarIcons.Render(TaskbarIcons.Geometry(_window, glyph), size, color);
                created[glyph] = CreateIcon(pixels, size);
            }
        }
        catch
        {
            DestroyIcons(created.Values);
            throw;
        }

        foreach (var (glyph, icon) in created)
        {
            _icons[glyph] = icon;
        }

        _iconSize = size;
    }

    private void RetireCurrentIcons()
    {
        if (_icons.Count == 0)
        {
            return;
        }

        var old = _icons.Values.ToList();
        _icons.Clear();
        _iconSize = 0;
        lock (_gate)
        {
            _retiredIcons.AddRange(old);
            Monitor.PulseAll(_gate);
        }
    }

    private void WorkerLoop(ManualResetEventSlim initReady, Action<bool> setInitialLight, Action<Exception> setInitError)
    {
        var comInitialized = false;
        try
        {
            var hr = CoInitializeEx(IntPtr.Zero, CoinitApartmentThreaded);
            if (hr >= 0)
            {
                comInitialized = true;
            }
            else if (hr != RpcEChangedMode)
            {
                Check(hr);
            }

            Check(CoCreateInstance(TaskbarListClass, IntPtr.Zero, ClsctxInprocServer, ITaskbarList3, out _taskbar));
            Check(((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(_taskbar, HrInitSlot))(_taskbar));
            _workerIsLight = IsTaskbarLight();
            setInitialLight(_workerIsLight);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_taskbar != IntPtr.Zero)
            {
                Marshal.Release(_taskbar);
                _taskbar = IntPtr.Zero;
            }

            if (comInitialized)
            {
                CoUninitialize();
            }

            setInitError(ex);
            initReady.Set();
            return;
        }

        initReady.Set();
        try
        {
            while (true)
            {
                var hasOp = false;
                var isAdd = false;
                ButtonSnapshot[]? buttons = null;
                var checkTheme = false;
                List<IntPtr>? retired = null;

                lock (_gate)
                {
                    while (!_disposed && !_pending.HasPending && !_pendingThemeCheck && _retiredIcons.Count == 0)
                    {
                        Monitor.Wait(_gate);
                    }

                    if (_disposed)
                    {
                        break;
                    }

                    if (_pending.TryTake(out isAdd, out buttons))
                    {
                        hasOp = true;
                    }
                    else if (_pendingThemeCheck)
                    {
                        _pendingThemeCheck = false;
                        checkTheme = true;
                    }
                    else if (_retiredIcons.Count > 0)
                    {
                        retired = [.. _retiredIcons];
                        _retiredIcons.Clear();
                    }
                }

                if (hasOp && buttons is not null)
                {
                    SendOnWorker(isAdd, buttons);
                    DrainRetiredIcons();
                }
                else if (checkTheme)
                {
                    CheckThemeOnWorker();
                }
                else if (retired is not null)
                {
                    DestroyIcons(retired);
                }
            }
        }
        finally
        {
            DrainRetiredIcons();
            if (_taskbar != IntPtr.Zero)
            {
                Marshal.Release(_taskbar);
                _taskbar = IntPtr.Zero;
            }

            if (comInitialized)
            {
                CoUninitialize();
            }
        }
    }

    private void SendOnWorker(bool isAdd, ButtonSnapshot[] buttons)
    {
        try
        {
            var native = stackalloc NativeThumbButton[buttons.Length];
            for (var i = 0; i < buttons.Length; i++)
            {
                var button = buttons[i];
                native[i] = new NativeThumbButton
                {
                    Mask = ThbIcon | ThbTooltip | ThbFlags,
                    Id = button.Id,
                    Icon = button.Icon,
                    Flags = button.IsEnabled ? 0 : ThbfDisabled,
                };
                var tip = button.ToolTip.AsSpan(0, Math.Min(button.ToolTip.Length, NativeThumbButton.TipLength - 1));
                tip.CopyTo(new Span<char>(native[i].Tip, NativeThumbButton.TipLength));
            }

            var slot = isAdd ? ThumbBarAddButtonsSlot : ThumbBarUpdateButtonsSlot;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, NativeThumbButton*, int>)Slot(_taskbar, slot))(_taskbar, _hwnd, (uint)buttons.Length, native));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            lock (_gate)
            {
                if (_disposed || _failed)
                {
                    return;
                }

                _failed = true;
                _pending.Clear();
                _pendingThemeCheck = false;
            }

            _log.Write($"The taskbar thumbnail buttons are off: they could not {(isAdd ? "add" : "update")} ({ex.Message}).", ex);
            PostToUi(() =>
            {
                if (!Volatile.Read(ref _disposed))
                {
                    Failed?.Invoke(this, EventArgs.Empty);
                }
            });
        }
    }

    private void CheckThemeOnWorker()
    {
        bool isLight;
        try
        {
            isLight = IsTaskbarLight();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return;
        }

        if (isLight == _workerIsLight)
        {
            return;
        }

        _workerIsLight = isLight;
        PostToUi(() =>
        {
            if (Volatile.Read(ref _disposed) || _isLight == isLight)
            {
                return;
            }

            _isLight = isLight;
            Redraw();
        });
    }

    private void DrainRetiredIcons()
    {
        List<IntPtr>? retired = null;
        lock (_gate)
        {
            // Only destroy retired icons once no pending operation might still reference an older icon set.
            if (!_pending.HasPending && _retiredIcons.Count > 0)
            {
                retired = [.. _retiredIcons];
                _retiredIcons.Clear();
            }
        }

        if (retired is not null)
        {
            DestroyIcons(retired);
        }
    }

    private void PostToUi(Action action)
    {
        if (_ui is not null)
        {
            _ui.Post(action);
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    /// <summary>The taskbar follows the system theme (not the apps' one).</summary>
    private static bool IsTaskbarLight()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("SystemUsesLightTheme") is int light && light != 0;
    }

    /// <summary>A 32-bit icon with alpha from top-down BGRA pixels.</summary>
    private static IntPtr CreateIcon(byte[] pixels, int size)
    {
        var header = new BitmapInfoHeader
        {
            Size = (uint)sizeof(BitmapInfoHeader),
            Width = size,
            Height = -size, // top down
            Planes = 1,
            BitCount = 32,
        };
        var color = CreateDIBSection(IntPtr.Zero, &header, 0, out var bits, IntPtr.Zero, 0);
        if (color == IntPtr.Zero)
        {
            throw new InvalidOperationException("The thumbnail button's picture could not be made (CreateDIBSection).");
        }

        var mask = IntPtr.Zero;
        try
        {
            Marshal.Copy(pixels, 0, (IntPtr)bits, pixels.Length);
            // An all-clear mask: the colour bitmap's alpha decides what shows (rows of 1-bit pixels, word aligned).
            var zeros = new byte[(size + 15) / 16 * 2 * size];
            fixed (byte* maskBits = zeros)
            {
                mask = CreateBitmap(size, size, 1, 1, (IntPtr)maskBits);
            }

            var info = new IconInfo { IsIcon = 1, Mask = mask, Color = color };
            var icon = CreateIconIndirect(&info);
            return icon != IntPtr.Zero ? icon : throw new InvalidOperationException("The thumbnail button's icon could not be made (CreateIconIndirect).");
        }
        finally
        {
            _ = DeleteObject(color);
            if (mask != IntPtr.Zero)
            {
                _ = DeleteObject(mask);
            }
        }
    }

    private static void DestroyIcons(IEnumerable<IntPtr> icons)
    {
        foreach (var icon in icons)
        {
            _ = DestroyIcon(icon);
        }
    }

    private static IntPtr Slot(IntPtr instance, int slot) => (*(IntPtr**)instance)[slot];

    private static void Check(int hr)
    {
        if (hr < 0)
        {
            Marshal.ThrowExceptionForHR(hr);
        }
    }

    private readonly record struct ButtonSnapshot(uint Id, IntPtr Icon, string ToolTip, bool IsEnabled);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeThumbButton
    {
        public const int TipLength = 260;
        public uint Mask;
        public uint Id;
        public uint Bitmap;
        public IntPtr Icon;
        public fixed char Tip[TipLength];
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public int IsIcon;
        public uint HotspotX;
        public uint HotspotY;
        public IntPtr Mask;
        public IntPtr Color;
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(IntPtr reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, IntPtr outer, uint context, in Guid iid, out IntPtr instance);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial uint RegisterWindowMessageW(string name);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action, IntPtr filterStatus);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetricsForDpi(int index, uint dpi);

    [LibraryImport("user32.dll")]
    private static partial IntPtr CreateIconIndirect(IconInfo* info);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr icon);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr CreateDIBSection(IntPtr hdc, BitmapInfoHeader* info, uint usage, out void* bits, IntPtr section, uint offset);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr CreateBitmap(int width, int height, uint planes, uint bitCount, IntPtr bits);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(IntPtr gdiObject);
}
