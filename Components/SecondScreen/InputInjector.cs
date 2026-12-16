using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using ABB.Robotics.RobotStudio;

namespace SecondScreen
{
    /// <summary>
    /// Sends clicks, drags and scrolling to the FlexPendant window at desktop pixel positions.
    /// "Touch" uses Windows touch injection (behaves like the real touch screen, drag scrolls lists);
    /// "Mouse" uses SendInput with the real mouse cursor. Touch falls back to mouse if unavailable.
    /// All calls must come from the RobotStudio UI thread.
    /// </summary>
    internal static class InputInjector
    {
        private static bool _touchInitTried;
        private static bool _touchAvailable;
        private static bool _touchDown;
        private static bool _mouseDown;
        private static Point _lastPoint;
        private static int _lastInjectTick;
        private static readonly HashSet<IntPtr> _madeTopMost = new HashSet<IntPtr>();

        public static string LastError { get; private set; }

        private static bool UseTouch(string mode)
        {
            if (!string.Equals(mode, "Touch", StringComparison.OrdinalIgnoreCase)) return false;
            if (!_touchInitTried)
            {
                _touchInitTried = true;
                try
                {
                    _touchAvailable = NativeMethods.InitializeTouchInjection(1, NativeMethods.TOUCH_FEEDBACK_NONE);
                    if (!_touchAvailable)
                        Log("Touch injection unavailable (error " + Marshal.GetLastWin32Error() + "), using mouse input instead.", LogMessageSeverity.Warning);
                }
                catch (Exception ex)
                {
                    _touchAvailable = false;
                    Log("Touch injection unavailable (" + ex.Message + "), using mouse input instead.", LogMessageSeverity.Warning);
                }
            }
            return _touchAvailable;
        }

        /// <summary>
        /// Makes sure the FlexPendant window can receive input at <paramref name="screenPoint"/>.
        /// Returns false (and sets LastError) if the point is covered by another window.
        /// </summary>
        public static bool PrepareWindow(IntPtr hwnd, Point screenPoint, bool keepOnTop)
        {
            LastError = null;
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
            {
                LastError = "FlexPendant window not found.";
                return false;
            }
            using (DpiScope.PerMonitor())
            {
                if (NativeMethods.IsIconic(hwnd))
                {
                    LastError = "The FlexPendant window is minimized on the desktop. Restore it to use it here.";
                    return false;
                }
                if (keepOnTop)
                {
                    if (!NativeMethods.IsTopMost(hwnd))
                    {
                        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
                        _madeTopMost.Add(hwnd);
                    }
                }
                else
                {
                    NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOP, 0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
                }

                IntPtr under = NativeMethods.WindowFromPoint(new NativeMethods.POINT(screenPoint.X, screenPoint.Y));
                IntPtr root = under == IntPtr.Zero ? IntPtr.Zero : NativeMethods.GetAncestor(under, NativeMethods.GA_ROOT);
                if (root != hwnd)
                {
                    LastError = "Another window covers the FlexPendant on the desktop ('" + NativeMethods.GetText(root) +
                                "'). Move it away or keep the FlexPendant on top.";
                    return false;
                }
            }
            return true;
        }

        /// <summary>Restores the z-order of windows that were made top-most by PrepareWindow.</summary>
        public static void RestoreWindows()
        {
            foreach (IntPtr h in _madeTopMost)
            {
                if (NativeMethods.IsWindow(h))
                {
                    NativeMethods.SetWindowPos(h, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
                }
            }
            _madeTopMost.Clear();
        }

        public static bool IsPressed { get { return _touchDown || _mouseDown; } }

        public static void Down(Point p, string mode)
        {
            Cancel();
            using (DpiScope.PerMonitor())
            {
                if (UseTouch(mode) && Touch(p, NativeMethods.POINTER_FLAG_DOWN | NativeMethods.POINTER_FLAG_INRANGE | NativeMethods.POINTER_FLAG_INCONTACT))
                {
                    _touchDown = true;
                }
                else
                {
                    MouseMove(p);
                    Mouse(NativeMethods.MOUSEEVENTF_LEFTDOWN, 0);
                    _mouseDown = true;
                }
            }
            _lastPoint = p;
            _lastInjectTick = Environment.TickCount;
        }

        public static void Move(Point p)
        {
            bool moved = p != _lastPoint;
            int now = Environment.TickCount;
            using (DpiScope.PerMonitor())
            {
                if (_touchDown)
                {
                    // Touch contacts must be refreshed regularly even when they do not move.
                    if (moved || now - _lastInjectTick > 50)
                    {
                        if (!Touch(p, NativeMethods.POINTER_FLAG_UPDATE | NativeMethods.POINTER_FLAG_INRANGE | NativeMethods.POINTER_FLAG_INCONTACT))
                            _touchDown = false;
                        _lastInjectTick = now;
                    }
                }
                else if (_mouseDown && moved)
                {
                    MouseMove(p);
                    _lastInjectTick = now;
                }
            }
            _lastPoint = p;
        }

        public static void Up()
        {
            using (DpiScope.PerMonitor())
            {
                if (_touchDown)
                {
                    Touch(_lastPoint, NativeMethods.POINTER_FLAG_UP);
                    _touchDown = false;
                }
                if (_mouseDown)
                {
                    Mouse(NativeMethods.MOUSEEVENTF_LEFTUP, 0);
                    _mouseDown = false;
                }
            }
        }

        /// <summary>Releases any pressed contact (used when the VR session ends or a screen is removed).</summary>
        public static void Cancel()
        {
            if (_touchDown || _mouseDown) Up();
        }

        /// <summary>Scrolls with the mouse wheel at the given point (positive = up).</summary>
        public static void Wheel(Point p, int delta)
        {
            if (delta == 0) return;
            using (DpiScope.PerMonitor())
            {
                if (!_mouseDown) MouseMove(p);
                Mouse(NativeMethods.MOUSEEVENTF_WHEEL, delta);
            }
        }

        private static bool Touch(Point p, uint flags)
        {
            var info = new NativeMethods.POINTER_TOUCH_INFO();
            info.pointerInfo.pointerType = NativeMethods.PT_TOUCH;
            info.pointerInfo.pointerId = 0;
            info.pointerInfo.pointerFlags = flags;
            info.pointerInfo.ptPixelLocation = new NativeMethods.POINT(p.X, p.Y);
            info.touchFlags = 0;
            info.touchMask = NativeMethods.TOUCH_MASK_CONTACTAREA | NativeMethods.TOUCH_MASK_ORIENTATION | NativeMethods.TOUCH_MASK_PRESSURE;
            info.rcContact = new NativeMethods.RECT { Left = p.X - 2, Top = p.Y - 2, Right = p.X + 2, Bottom = p.Y + 2 };
            info.orientation = 90;
            info.pressure = 32000;
            bool ok = NativeMethods.InjectTouchInput(1, new[] { info });
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                Log("Touch injection failed (error " + err + "); switching to mouse input.", LogMessageSeverity.Warning);
                _touchAvailable = false;
                if ((flags & NativeMethods.POINTER_FLAG_DOWN) != 0)
                {
                    return false; // caller falls back to the mouse for this press
                }
            }
            return ok;
        }

        private static void MouseMove(Point p)
        {
            int vx = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
            int vy = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
            int vw = Math.Max(2, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN));
            int vh = Math.Max(2, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN));
            NativeMethods.SetCursorPos(p.X, p.Y);
            var input = new NativeMethods.INPUT { type = NativeMethods.INPUT_MOUSE };
            input.U.mi.dx = (int)Math.Round((p.X - vx) * 65535.0 / (vw - 1));
            input.U.mi.dy = (int)Math.Round((p.Y - vy) * 65535.0 / (vh - 1));
            input.U.mi.dwFlags = NativeMethods.MOUSEEVENTF_MOVE | NativeMethods.MOUSEEVENTF_ABSOLUTE | NativeMethods.MOUSEEVENTF_VIRTUALDESK;
            NativeMethods.SendInput(1, new[] { input }, Marshal.SizeOf(typeof(NativeMethods.INPUT)));
        }

        private static void Mouse(uint flags, int data)
        {
            var input = new NativeMethods.INPUT { type = NativeMethods.INPUT_MOUSE };
            input.U.mi.dwFlags = flags;
            input.U.mi.mouseData = unchecked((uint)data);
            NativeMethods.SendInput(1, new[] { input }, Marshal.SizeOf(typeof(NativeMethods.INPUT)));
        }

        internal static void Log(string text, LogMessageSeverity severity)
        {
            try { Logger.AddMessage(new LogMessage("Flexpendant scene: " + text, severity)); }
            catch { }
        }
    }
}
