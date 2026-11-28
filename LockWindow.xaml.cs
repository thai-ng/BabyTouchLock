using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Point = System.Windows.Point;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace TouchLock;

public partial class LockWindow : Window
{
    public event EventHandler? Unlocked;

    private const double BarWidth = 320;
    private const double ThumbSize = 52;
    private const double ThumbStart = 6;
    private const double MaxDrag = BarWidth - ThumbSize - 2 * ThumbStart;
    private const double UnlockFraction = 0.80;
    private const int HoldMs = 1000;
    private const double HoldMoveTolerance = 32;

    private bool _isLocked;
    private bool _isHolding;
    private bool _isArmed;
    private bool _isDragging;
    private DateTime _holdStart;
    private Point _pressStartScreen;
    private double _thumbOffset;
    private bool _pointerActive;
    private uint _activePointerId;

    private readonly DispatcherTimer _holdTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private HwndSource? _hwndSource;
    private bool _touchRegistered;
    private bool _penRegistered;

    public LockWindow()
    {
        InitializeComponent();
        foreach (var element in new UIElement[] { this, ThumbBorder })
        {
            Stylus.SetIsPressAndHoldEnabled(element, false);
            Stylus.SetIsFlicksEnabled(element, false);
            Stylus.SetIsTapFeedbackEnabled(element, false);
        }
        Left = 0;
        Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;
        _holdTimer.Tick += HoldTimer_Tick;
        SourceInitialized += (_, _) =>
        {
            var helper = new WindowInteropHelper(this);
            _hwndSource = HwndSource.FromHwnd(helper.Handle);
            _hwndSource?.AddHook(WndProc);
            var ex = Native.GetWindowLong(helper.Handle, Native.GWL_EXSTYLE);
            Native.SetWindowLong(helper.Handle, Native.GWL_EXSTYLE, ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW);
            try
            {
                ushort atom = Native.GlobalAddAtom("MICROSOFT_TABLETPENSERVICE_PROPERTY");
                if (atom != 0)
                {
                    Native.SetProp(helper.Handle, (IntPtr)atom, (IntPtr)(long)Native.TABLET_DISABLE_GESTURES);
                    Native.GlobalDeleteAtom(atom);
                }
            }
            catch { }
            CoverScreen();
        };
        ThumbBorder.MouseLeftButtonDown += Thumb_MouseLeftButtonDown;
        MouseMove += Window_MouseMove;
        MouseLeftButtonUp += Window_MouseLeftButtonUp;
    }

    private void CoverScreen()
    {
        var handle = new WindowInteropHelper(this).Handle;
        Native.SetWindowPos(handle, Native.HWND_TOPMOST, 0, 0,
            Native.GetSystemMetrics(Native.SM_CXSCREEN), Native.GetSystemMetrics(Native.SM_CYSCREEN),
            Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
    }

    public void Lock()
    {
        ResetSlide();
        _isLocked = true;
        _pointerActive = false;
        CoverScreen();

        var hwnd = new WindowInteropHelper(this).Handle;
        _touchRegistered = Native.RegisterPointerInputTarget(hwnd, Native.PT_TOUCH);
        Logger.Log($"RegisterPointerInputTarget(PT_TOUCH) = {_touchRegistered}, err={Marshal.GetLastWin32Error()}");
        _penRegistered = Native.RegisterPointerInputTarget(hwnd, Native.PT_PEN);
        Logger.Log($"RegisterPointerInputTarget(PT_PEN) = {_penRegistered}, err={Marshal.GetLastWin32Error()}");

        if (_touchRegistered || _penRegistered)
        {
            var hr = Native.AccSetRunningUtilityState(hwnd, Native.ANRUS_TOUCH_MODIFICATION_ACTIVE, Native.ANRUS_TOUCH_MODIFICATION_ACTIVE);
            Logger.Log($"AccSetRunningUtilityState hr=0x{hr:X8}");
        }
        else
        {
            Logger.Log("INTERCEPTION UNAVAILABLE: RegisterPointerInputTarget failed for touch and pen. Overlay-only fallback, edge gestures may not be blocked.");
        }
    }

    public void Unlock()
    {
        if (!_isLocked) return;
        _isLocked = false;
        _holdTimer.Stop();
        _pointerActive = false;
        var hwnd = new WindowInteropHelper(this).Handle;
        try { Native.AccSetRunningUtilityState(hwnd, Native.ANRUS_TOUCH_MODIFICATION_ACTIVE, 0); } catch { }
        if (_touchRegistered)
        {
            Native.UnregisterPointerInputTarget(hwnd, Native.PT_TOUCH);
            _touchRegistered = false;
        }
        if (_penRegistered)
        {
            Native.UnregisterPointerInputTarget(hwnd, Native.PT_PEN);
            _penRegistered = false;
        }
        Hide();
        Unlocked?.Invoke(this, EventArgs.Empty);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_TABLET_QUERYSYSTEMGESTURESTATUS)
        {
            handled = true;
            return (IntPtr)(long)Native.TABLET_DISABLE_GESTURES;
        }

        if (!_isLocked) return IntPtr.Zero;

        if (msg == Native.WM_CONTEXTMENU || msg == Native.WM_RBUTTONDOWN ||
            msg == Native.WM_RBUTTONUP || msg == Native.WM_GESTURE ||
            msg == Native.WM_GESTURENOTIFY)
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (msg != Native.WM_POINTERDOWN && msg != Native.WM_POINTERUPDATE &&
            msg != Native.WM_POINTERUP && msg != Native.WM_POINTERLEAVE &&
            msg != Native.WM_POINTERCAPTURECHANGED)
            return IntPtr.Zero;

        var pt = Native.GetPointFromLParam(lParam);
        uint pointerId = Native.GetPointerId(wParam);

        if (msg == Native.WM_POINTERDOWN)
        {
            var topLeft = ThumbBorder.PointToScreen(new Point(0, 0));
            const double pad = 10;
            if (pt.X >= topLeft.X - pad && pt.X <= topLeft.X + ThumbBorder.ActualWidth + pad
                && pt.Y >= topLeft.Y - pad && pt.Y <= topLeft.Y + ThumbBorder.ActualHeight + pad)
            {
                _pointerActive = true;
                _activePointerId = pointerId;
                Native.SetPointerCapture(pointerId, hwnd);
                BeginHold(pt);
            }
        }
        else if (msg == Native.WM_POINTERUPDATE)
        {
            if (_pointerActive && pointerId == _activePointerId && (_isHolding || _isArmed || _isDragging))
                UpdateHoldOrDrag(pt);
        }
        else if (_pointerActive && pointerId == _activePointerId)
        {
            try { Native.ReleasePointerCapture(pointerId); } catch { }
            _pointerActive = false;
            if (_isHolding || _isArmed || _isDragging)
                EndPress();
        }
        handled = true;
        return IntPtr.Zero;
    }

    private void Thumb_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_pointerActive) { e.Handled = true; return; }
        BeginHold(PointToScreen(e.GetPosition(this)));
        ThumbBorder.CaptureMouse();
        e.Handled = true;
    }

    private void Window_MouseMove(object sender, MouseEventArgs e)
    {
        if (_pointerActive) return;
        if (!_isLocked || (!_isHolding && !_isArmed && !_isDragging)) return;
        if (e.LeftButton != MouseButtonState.Pressed) return;
        UpdateHoldOrDrag(PointToScreen(e.GetPosition(this)));
    }

    private void Window_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_pointerActive) return;
        if (_isHolding || _isArmed || _isDragging) EndPress();
        try { ThumbBorder.ReleaseMouseCapture(); } catch { }
    }

    private void BeginHold(Point screenPt)
    {
        if (!_isLocked || _isHolding || _isArmed) return;
        _isHolding = true;
        _holdStart = DateTime.Now;
        _pressStartScreen = screenPt;
        _holdTimer.Start();
        StatusText.Text = "Keep holding…";
    }

    private void HoldTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isHolding) { _holdTimer.Stop(); return; }
        var progress = Math.Min(1.0, (DateTime.Now - _holdStart).TotalMilliseconds / HoldMs);
        HoldFill.Width = BarWidth * progress;
        if (progress < 1.0) return;
        _holdTimer.Stop();
        _isHolding = false;
        _isArmed = true;
        _isDragging = true;
        StatusText.Text = "Slide to unlock →";
        UnlockBar.BorderBrush = System.Windows.Media.Brushes.LimeGreen;
    }

    private void UpdateHoldOrDrag(Point screenPt)
    {
        if (_isHolding)
        {
            if (Math.Abs(screenPt.X - _pressStartScreen.X) > HoldMoveTolerance ||
                Math.Abs(screenPt.Y - _pressStartScreen.Y) > HoldMoveTolerance)
                ResetSlide();
            return;
        }
        if (!_isArmed && !_isDragging) return;
        _isDragging = true;
        _thumbOffset = Math.Max(0, Math.Min(MaxDrag, screenPt.X - _pressStartScreen.X));
        UpdateThumbUI();
        if (_thumbOffset >= UnlockFraction * MaxDrag)
            Unlock();
    }

    private void EndPress()
    {
        if (!_isLocked) return;
        if (_isHolding || _isArmed || _isDragging)
            ResetSlide();
    }

    private void ResetSlide()
    {
        _holdTimer.Stop();
        _isHolding = false;
        _isArmed = false;
        _isDragging = false;
        _thumbOffset = 0;
        UpdateThumbUI();
        StatusText.Text = "Hold handle 1s,\nthen slide to unlock";
        UnlockBar.BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF));
    }

    private void UpdateThumbUI()
    {
        System.Windows.Controls.Canvas.SetLeft(ThumbBorder, ThumbStart + _thumbOffset);
        HoldFill.Width = _isArmed || _isDragging
            ? ThumbStart + _thumbOffset + ThumbSize
            : _isHolding ? HoldFill.Width : 0;
    }
}
