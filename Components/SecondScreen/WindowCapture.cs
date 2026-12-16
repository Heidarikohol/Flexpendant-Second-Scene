using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Threading;

namespace SecondScreen
{
    /// <summary>One captured FlexPendant image, already letter-boxed to the texture size.</summary>
    internal sealed class Frame : IDisposable
    {
        public Bitmap Image;              // TextureWidth x TextureHeight, ready for Texture.SetImage
        public RectangleF ContentInImage; // where the FlexPendant content was drawn inside Image (pixels)
        public Rectangle ContentOnScreen; // the same content on the Windows desktop (physical pixels)
        public IntPtr Window;             // top-level FlexPendant window

        /// <summary>
        /// Maps a point on the texture (u to the right, v downwards, both 0..1) to a desktop pixel.
        /// Returns false if the point lies in the letter-box border.
        /// </summary>
        public bool TryMapToScreen(double u, double vDown, bool clamp, out Point screen)
        {
            double tx = u * Image.Width;
            double ty = vDown * Image.Height;
            double fx = (tx - ContentInImage.X) / ContentInImage.Width;
            double fy = (ty - ContentInImage.Y) / ContentInImage.Height;
            bool inside = fx >= 0 && fx <= 1 && fy >= 0 && fy <= 1;
            if (!inside && !clamp)
            {
                screen = Point.Empty;
                return false;
            }
            fx = Math.Max(0, Math.Min(1, fx));
            fy = Math.Max(0, Math.Min(1, fy));
            int sx = ContentOnScreen.X + (int)Math.Round(fx * (ContentOnScreen.Width - 1));
            int sy = ContentOnScreen.Y + (int)Math.Round(fy * (ContentOnScreen.Height - 1));
            screen = new Point(sx, sy);
            return true;
        }

        public void Dispose()
        {
            if (Image != null)
            {
                Image.Dispose();
                Image = null;
            }
        }
    }

    /// <summary>
    /// Background thread that finds the FlexPendant window and captures it at a fixed rate.
    /// Only GDI/Win32 work happens here; RobotStudio objects are only touched on the UI thread.
    /// </summary>
    internal sealed class CaptureWorker : IDisposable
    {
        private const string CoreWindowClass = "Windows.UI.Core.CoreWindow";

        private readonly object _lock = new object();
        private readonly Thread _thread;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private volatile bool _stop;
        private Frame _latest;
        private Bitmap _raw;
        private IntPtr _hwnd;
        private int _hwndScore;
        private DateTime _lastSearch = DateTime.MinValue;

        // Settings, written by the UI thread.
        public volatile string WindowTitle = "FlexPendant";
        public volatile int RefreshRate = 15;
        public volatile bool Enabled = true;
        public volatile bool CropTitleBar = true;
        public volatile int TextureWidth = 1280;
        public volatile int TextureHeight = 800;

        /// <summary>Human readable state, shown in the component's Status property.</summary>
        public volatile string Status = "Starting";

        /// <summary>The FlexPendant top-level window, or IntPtr.Zero if not found.</summary>
        public IntPtr Window { get { return _hwnd; } }

        public CaptureWorker()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "SecondScreen capture", Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }

        /// <summary>Takes ownership of the newest frame, or returns null if there is none.</summary>
        public Frame TakeLatest()
        {
            lock (_lock)
            {
                Frame f = _latest;
                _latest = null;
                return f;
            }
        }

        /// <summary>Forces an immediate window search and capture.</summary>
        public void Poke()
        {
            _resetRequested = true;
            _wake.Set();
        }

        private volatile bool _resetRequested;

        private void Run()
        {
            try { NativeMethods.SetThreadDpiAwarenessContext(NativeMethods.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); }
            catch (EntryPointNotFoundException) { }

            var sw = new Stopwatch();
            while (!_stop)
            {
                sw.Restart();
                int sleep = 250;
                try
                {
                    sleep = Step();
                }
                catch (Exception ex)
                {
                    Status = "Capture error: " + ex.Message;
                    sleep = 1000;
                }
                int remaining = sleep - (int)sw.ElapsedMilliseconds;
                if (remaining < 1) remaining = 1;
                _wake.WaitOne(remaining);
            }
        }

        private int Step()
        {
            if (!Enabled)
            {
                Status = "Disabled";
                return 300;
            }

            if (_resetRequested)
            {
                // Settings changed or VR started: look for the window again right away.
                _resetRequested = false;
                _hwnd = IntPtr.Zero;
                _hwndScore = 0;
                _lastSearch = DateTime.MinValue;
            }
            if (_hwnd != IntPtr.Zero && !NativeMethods.IsWindow(_hwnd))
            {
                _hwnd = IntPtr.Zero;
                _hwndScore = 0;
            }
            // Search when nothing is found yet, and keep looking for the real FlexPendant app
            // while only a weaker match (e.g. a detached UWP frame) is being shown.
            bool searchDue = (DateTime.UtcNow - _lastSearch).TotalMilliseconds >= (_hwnd == IntPtr.Zero ? 1000 : 2000);
            if ((_hwnd == IntPtr.Zero || _hwndScore < ScoreOmniCoreApp) && searchDue)
            {
                _lastSearch = DateTime.UtcNow;
                int score;
                IntPtr found = FindFlexPendantWindow(WindowTitle, out score);
                if (found != IntPtr.Zero && (score > _hwndScore || _hwnd == IntPtr.Zero))
                {
                    _hwnd = found;
                    _hwndScore = score;
                }
            }
            if (_hwnd == IntPtr.Zero)
            {
                Status = "FlexPendant window not found. Open it in RobotStudio: Controller tab > FlexPendant.";
                return 1000;
            }

            if (NativeMethods.IsIconic(_hwnd))
            {
                Status = "FlexPendant window is minimized. Restore it on the desktop to show it here.";
                return 500;
            }

            Frame frame = Capture(_hwnd);
            if (frame != null)
            {
                lock (_lock)
                {
                    if (_latest != null) _latest.Dispose();
                    _latest = frame;
                }
            }
            int rate = Math.Max(1, Math.Min(60, RefreshRate));
            return 1000 / rate;
        }

        // How sure we are that a window is the FlexPendant (higher is better).
        internal const int ScoreExactTitle = 1;     // any other window whose title is exactly WindowTitle
        internal const int ScoreUwpFrame = 2;       // a Store-app frame whose title contains WindowTitle
        internal const int ScoreIrc5Pendant = 3;    // the old IRC5 "Virtual FlexPendant.exe"
        internal const int ScoreOmniCoreApp = 4;    // the OmniCore FlexPendant app (ABB.Robotics.Apps.Shell)

        /// <summary>Finds the FlexPendant window (see the Score constants); IntPtr.Zero if there is none.</summary>
        public static IntPtr FindFlexPendantWindow(string titlePart)
        {
            int score;
            return FindFlexPendantWindow(titlePart, out score);
        }

        /// <summary>
        /// Finds the FlexPendant window. Windows are recognised by the program that owns them, not by a
        /// word in their title, so a terminal, folder or browser tab called "...FlexPendant..." is never picked.
        /// Any other program is only used if its title is exactly <paramref name="titlePart"/>.
        /// </summary>
        public static IntPtr FindFlexPendantWindow(string titlePart, out int bestScore)
        {
            if (string.IsNullOrEmpty(titlePart)) titlePart = "FlexPendant";
            uint ownPid = (uint)Process.GetCurrentProcess().Id;
            IntPtr best = IntPtr.Zero;
            int found = 0;
            NativeMethods.EnumWindows(delegate (IntPtr h, IntPtr l)
            {
                if (!NativeMethods.IsWindowVisible(h) || NativeMethods.IsCloaked(h)) return true;
                uint pid;
                NativeMethods.GetWindowThreadProcessId(h, out pid);
                if (pid == ownPid) return true; // never capture RobotStudio's own windows
                NativeMethods.RECT r;
                NativeMethods.GetWindowRect(h, out r);
                if (r.Width < 50 || r.Height < 50) return true;

                string title = NativeMethods.GetText(h);
                bool titleContains = title.IndexOf(titlePart, StringComparison.OrdinalIgnoreCase) >= 0;
                int score = 0;
                if (NativeMethods.GetClass(h) == "ApplicationFrameWindow")
                {
                    // Store-style app: the content is a CoreWindow owned by the app's own process.
                    IntPtr core = NativeMethods.FindWindowEx(h, IntPtr.Zero, CoreWindowClass, null);
                    uint corePid;
                    if (core != IntPtr.Zero && NativeMethods.GetWindowThreadProcessId(core, out corePid) != 0 &&
                        ProcessNameStartsWith(corePid, "ABB.Robotics"))
                    {
                        score = ScoreOmniCoreApp;
                    }
                    else if (titleContains)
                    {
                        score = ScoreUwpFrame;
                    }
                }
                else if (ProcessNameStartsWith(pid, "Virtual FlexPendant"))
                {
                    score = ScoreIrc5Pendant;
                }
                else if (string.Equals(title.Trim(), titlePart.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    score = ScoreExactTitle;
                }
                if (score > found)
                {
                    best = h;
                    found = score;
                }
                return true;
            }, IntPtr.Zero);
            bestScore = found;
            return best;
        }

        private static bool ProcessNameStartsWith(uint pid, string prefix)
        {
            try
            {
                using (Process p = Process.GetProcessById((int)pid))
                {
                    return p.ProcessName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return false;
            }
        }

        private Frame Capture(IntPtr hwnd)
        {
            NativeMethods.RECT wr;
            if (!NativeMethods.GetWindowRect(hwnd, out wr) || wr.Width <= 0 || wr.Height <= 0) return null;

            // Content area: the app's CoreWindow (drops the title bar), else the visible frame.
            NativeMethods.RECT content = wr;
            bool cropped = false;
            IntPtr coreWnd = NativeMethods.FindWindowEx(hwnd, IntPtr.Zero, CoreWindowClass, null);
            NativeMethods.RECT coreRect = wr;
            bool hasCore = coreWnd != IntPtr.Zero && NativeMethods.GetWindowRect(coreWnd, out coreRect) &&
                           coreRect.Width > 10 && coreRect.Height > 10;
            if (!hasCore) coreRect = wr;
            if (CropTitleBar && hasCore)
            {
                content = coreRect;
                cropped = true;
            }
            if (!cropped)
            {
                NativeMethods.RECT fr;
                if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS, out fr, 16) == 0 && fr.Width > 10)
                    content = fr;
            }
            content = Intersect(content, wr);
            if (content.Width <= 0 || content.Height <= 0) return null;

            if (_raw == null || _raw.Width != wr.Width || _raw.Height != wr.Height)
            {
                if (_raw != null) _raw.Dispose();
                _raw = new Bitmap(wr.Width, wr.Height, PixelFormat.Format32bppRgb);
            }

            var src = new Rectangle(content.Left - wr.Left, content.Top - wr.Top, content.Width, content.Height);
            bool ok;
            using (Graphics g = Graphics.FromImage(_raw))
            {
                IntPtr hdc = g.GetHdc();
                try { ok = NativeMethods.PrintWindow(hwnd, hdc, NativeMethods.PW_RENDERFULLCONTENT); }
                finally { g.ReleaseHdc(hdc); }
            }

            // Check the app content (not the title bar, which Windows always draws) for a black picture.
            NativeMethods.RECT probeRect = Intersect(hasCore ? coreRect : content, wr);
            var probe = new Rectangle(probeRect.Left - wr.Left, probeRect.Top - wr.Top, probeRect.Width, probeRect.Height);
            if (probe.Width <= 0 || probe.Height <= 0) probe = src;

            string mode = "window capture";
            if (!ok || LooksBlank(_raw, probe))
            {
                // Fallback: copy the pixels from the desktop. That is only correct where nothing
                // covers the FlexPendant, so never show (or click on) somebody else's pixels.
                if (!IsUncovered(hwnd, content))
                {
                    Status = "The FlexPendant picture is black and the window is covered on the desktop. " +
                             "Bring the FlexPendant to the front (or set KeepWindowOnTop = on).";
                    return null;
                }
                CopyFromScreen(_raw, wr, src);
                mode = "screen copy";
            }

            int tw = Math.Max(16, TextureWidth), th = Math.Max(16, TextureHeight);
            var frame = new Frame
            {
                Image = new Bitmap(tw, th, PixelFormat.Format32bppArgb),
                ContentOnScreen = new Rectangle(content.Left, content.Top, content.Width, content.Height),
                Window = hwnd
            };
            double scale = Math.Min((double)tw / src.Width, (double)th / src.Height);
            float dw = (float)(src.Width * scale), dh = (float)(src.Height * scale);
            frame.ContentInImage = new RectangleF((tw - dw) / 2f, (th - dh) / 2f, dw, dh);
            using (Graphics g = Graphics.FromImage(frame.Image))
            {
                g.Clear(Color.FromArgb(255, 24, 24, 26));
                g.CompositingMode = CompositingMode.SourceCopy;
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(_raw, frame.ContentInImage, src, GraphicsUnit.Pixel);
            }

            Status = string.Format("Showing '{0}' ({1}x{2}, {3})", NativeMethods.GetText(hwnd), src.Width, src.Height, mode);
            return frame;
        }

        private static NativeMethods.RECT Intersect(NativeMethods.RECT a, NativeMethods.RECT b)
        {
            var r = new NativeMethods.RECT
            {
                Left = Math.Max(a.Left, b.Left),
                Top = Math.Max(a.Top, b.Top),
                Right = Math.Min(a.Right, b.Right),
                Bottom = Math.Min(a.Bottom, b.Bottom)
            };
            return r;
        }

        /// <summary>True if the window is the top-most one at a 3x3 grid of points inside the area.</summary>
        private static bool IsUncovered(IntPtr hwnd, NativeMethods.RECT area)
        {
            for (int i = 0; i < 3; i++)
            {
                for (int j = 0; j < 3; j++)
                {
                    int x = area.Left + (int)((i + 0.5) * area.Width / 3.0);
                    int y = area.Top + (int)((j + 0.5) * area.Height / 3.0);
                    IntPtr under = NativeMethods.WindowFromPoint(new NativeMethods.POINT(x, y));
                    IntPtr root = under == IntPtr.Zero ? IntPtr.Zero : NativeMethods.GetAncestor(under, NativeMethods.GA_ROOT);
                    if (root != hwnd) return false;
                }
            }
            return true;
        }

        private static bool LooksBlank(Bitmap bmp, Rectangle area)
        {
            // Sample a 6x6 grid; an all-black result means PrintWindow could not render the content.
            for (int i = 0; i < 6; i++)
            {
                for (int j = 0; j < 6; j++)
                {
                    int x = area.X + (int)((i + 0.5) * area.Width / 6.0);
                    int y = area.Y + (int)((j + 0.5) * area.Height / 6.0);
                    Color c = bmp.GetPixel(x, y);
                    if (c.R > 8 || c.G > 8 || c.B > 8) return false;
                }
            }
            return true;
        }

        private static void CopyFromScreen(Bitmap target, NativeMethods.RECT wr, Rectangle src)
        {
            IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
            try
            {
                using (Graphics g = Graphics.FromImage(target))
                {
                    IntPtr hdc = g.GetHdc();
                    try
                    {
                        NativeMethods.BitBlt(hdc, src.X, src.Y, src.Width, src.Height, screenDc,
                            wr.Left + src.X, wr.Top + src.Y, NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT);
                    }
                    finally { g.ReleaseHdc(hdc); }
                }
            }
            finally
            {
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        public void Dispose()
        {
            _stop = true;
            _wake.Set();
            if (!_thread.Join(2000)) { /* background thread, will die with the process */ }
            lock (_lock)
            {
                if (_latest != null) _latest.Dispose();
                _latest = null;
            }
            if (_raw != null) _raw.Dispose();
            _raw = null;
        }
    }
}
