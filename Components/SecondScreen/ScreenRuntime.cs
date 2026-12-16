using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using ABB.Robotics.Math;
using ABB.Robotics.RobotStudio;
using ABB.Robotics.RobotStudio.Stations;
using ABB.Robotics.RobotStudio.Stations.Forms;
using RobotStudio.API.Internal;

namespace SecondScreen
{
    /// <summary>Result of pointing a VR controller ray at a screen.</summary>
    internal sealed class ScreenHit
    {
        public ScreenRuntime Screen;
        public double Distance;   // along the ray, meters
        public Vector3 World;     // hit point in station coordinates
        public double U;          // 0..1 left to right on the display
        public double VDown;      // 0..1 top to bottom on the display
        public bool OnDisplay;    // inside the image area
        public bool OnBody;       // anywhere on the bezel or handle (for grabbing)
        public int Side;          // -1 = front, +1 = back; the picture is shown on both
        public bool OnEStop;      // on the red emergency stop button (front side)
    }

    /// <summary>
    /// Runtime state for one SecondScreen component: the live display graphics, the capture
    /// worker and the geometry used for VR hit testing. Lives on the RobotStudio UI thread.
    /// </summary>
    internal sealed class ScreenRuntime : IDisposable
    {
        internal static readonly List<ScreenRuntime> All = new List<ScreenRuntime>();
        private static System.Windows.Forms.Timer _timer;

        public readonly SmartComponent Component;

        private CaptureWorker _worker;
        private TemporaryGraphic _display;
        private Texture _texture;
        private Bitmap _placeholder;
        private Frame _current, _previous;
        private Station _station;
        private bool _disposed;
        private string _lastStatus;
        private string _placeholderText;
        private string _banner;
        private DateTime _bannerUntil;
        private DateTime _lastFrameTime = DateTime.MinValue;
        private int _texW = 1280, _texH = 800;
        private bool _wasInVr;

        // Settings (from the component's properties).
        public bool Enabled = true;
        public string WindowTitle = "FlexPendant";
        public int RefreshRate = 15;
        public string InputMode = "Touch";
        public bool KeepOnTop = false;
        public bool CropTitleBar = true;
        public bool ShowCursor = true;
        public double PointerRange = 3.0;
        public double HoldTilt = 0.0;

        // All geometry below is in "pendant" coordinates (meters): X = right and Z = up as seen by the
        // person holding it, the front (with the picture and the red button) faces -Y.
        // The pendant frame is the component frame turned 180 degrees about Z (see PendantToComponent):
        // the front faces the component's +Y side, which is the side the station's camera looks at.
        // A second copy of the picture is on the back (BackY), so it also reads from behind.
        public double DisplayX0, DisplayZ0, DisplayW, DisplayH, DisplayY, BackY;
        public Vector3 BodyMin, BodyMax;
        public Vector3 GripPoint;

        // Safety devices drawn next to the screen, like on the real FlexPendant: the red emergency
        // stop on a white wing at the left, the black enabling device bar along the right edge.
        public double EStopX, EStopZ, EStopRadius;
        private Vector3 _leftWingMin, _leftWingSize, _rightWingMin, _rightWingSize, _barMin, _barSize;
        private TemporaryGraphic _leftWing, _rightWing, _eStopRing, _eStopCap, _enableBar;
        private Color _capColor, _barColor;
        private bool _capPressedIn;

        /// <summary>0..1 while the emergency stop is being held to release it (X button / pointer), else -1.</summary>
        public double XReleaseProgress = -1, PointerReleaseProgress = -1;
        public double ReleaseProgress { get { return Math.Max(XReleaseProgress, PointerReleaseProgress); } }
        private string _stickyBanner;

        private static readonly Color HousingColor = Color.FromArgb(255, 232, 232, 232);
        private static readonly Color RingColor = Color.FromArgb(255, 245, 200, 20);
        private static readonly Color CapColor = Color.FromArgb(255, 200, 25, 25);
        private static readonly Color CapActiveColor = Color.FromArgb(255, 255, 70, 50);
        private static readonly Color BarOffColor = Color.FromArgb(255, 25, 25, 28);
        private static readonly Color BarEnabledColor = Color.FromArgb(255, 40, 175, 60);
        private static readonly Color BarWaitColor = Color.FromArgb(255, 235, 150, 20);
        private static readonly Color BarPushedColor = Color.FromArgb(255, 200, 40, 30);

        public Frame CurrentFrame { get { return _current; } }

        /// <summary>Pendant coordinates to component coordinates: a half turn about Z.</summary>
        private static readonly Matrix4 PendantToComponent =
            new Matrix4(new Vector3(-1, 0, 0), new Vector3(0, -1, 0), new Vector3(0, 0, 1), new Vector3(0, 0, 0));

        /// <summary>The pendant frame in station coordinates.</summary>
        public Matrix4 PendantGlobal { get { return Component.Transform.GlobalMatrix * PendantToComponent; } }

        // How the screen sits in the left hand, like a real FlexPendant: the hand is behind the lower
        // left part, the screen is tilted back towards the eyes.
        private static readonly double PendantTilt = 40.0 * Math.PI / 180.0;
        private static readonly Vector3 HandInPendant = new Vector3(-0.12, 0.055, -0.06);

        public ScreenRuntime(SmartComponent component)
        {
            Component = component;
            All.Add(this);
            ReadSettings();
            EnsureTimer();
            VrInteraction.EnsureHooked();
        }

        private static void EnsureTimer()
        {
            if (_timer != null) return;
            // The timer must live on RobotStudio's UI thread (it has the message loop).
            var forms = System.Windows.Forms.Application.OpenForms;
            System.Windows.Forms.Form main = forms.Count > 0 ? forms[0] : null;
            if (main != null && main.InvokeRequired)
            {
                main.BeginInvoke((Action)EnsureTimer);
                return;
            }
            _timer = new System.Windows.Forms.Timer { Interval = 30 };
            _timer.Tick += delegate
            {
                foreach (ScreenRuntime r in All.ToArray())
                {
                    try { r.Tick(); }
                    catch (Exception ex) { r.ReportOnce("Update failed: " + ex.Message); }
                }
            };
            _timer.Start();
        }

        // ------------------------------------------------------------------ settings

        public void ReadSettings()
        {
            Enabled = Get("Enabled", true);
            WindowTitle = Get("WindowTitle", "FlexPendant");
            RefreshRate = Math.Max(1, Math.Min(60, Get("RefreshRate", 15)));
            InputMode = Get("InputMode", "Touch");
            KeepOnTop = Get("KeepWindowOnTop", false);
            CropTitleBar = Get("CropTitleBar", true);
            ShowCursor = Get("ShowCursor", true);
            PointerRange = Math.Max(0.1, Get("PointerRange", 3.0));
            HoldTilt = Get("HoldTilt", 0.0);
            if (_worker != null)
            {
                _worker.WindowTitle = WindowTitle;
                _worker.Enabled = Enabled;
                _worker.CropTitleBar = CropTitleBar;
                _worker.Poke();
            }
            if (_display != null && !_display.IsDeleted) _display.Visible = Enabled;
            foreach (TemporaryGraphic g in SafetyGraphics())
            {
                if (g != null && !g.IsDeleted) g.Visible = Enabled;
            }
        }

        private T Get<T>(string name, T fallback)
        {
            try
            {
                DynamicProperty p = Component.Properties[name];
                if (p != null && p.Value is T) return (T)p.Value;
            }
            catch { }
            return fallback;
        }

        // ------------------------------------------------------------------ per-tick update

        private void Tick()
        {
            if (_disposed) return;
            Station station = Component.ContainingProject as Station;
            if (station == null)
            {
                DestroyGraphics();
                return;
            }
            if (_station != station || _display == null || _display.IsDeleted)
            {
                Build(station);
            }

            bool inVr = VrEnvironment.Session != null;
            if (_worker != null)
            {
                // Full rate in VR; a calmer preview rate on the desktop.
                _worker.RefreshRate = inVr ? RefreshRate : Math.Min(RefreshRate, 5);
            }
            if (inVr && !_wasInVr) OnVrSessionStarted();
            _wasInVr = inVr;
            UpdateSafetyVisuals(inVr);

            Frame f = _worker != null ? _worker.TakeLatest() : null;
            if (f != null)
            {
                if (!Enabled || _texture == null || f.Image.Width != _texW || f.Image.Height != _texH)
                {
                    f.Dispose();
                }
                else
                {
                    DrawBanner(f.Image);
                    _texture.SetImage(f.Image);
                    if (_previous != null) _previous.Dispose();
                    _previous = _current;
                    _current = f;
                    _lastFrameTime = DateTime.UtcNow;
                    _placeholderText = null;
                    Repaint(inVr);
                }
            }
            else if (Enabled && _texture != null && (DateTime.UtcNow - _lastFrameTime).TotalSeconds > 1.5)
            {
                // No live image: show the reason on the screen itself (useful inside VR).
                string text = _worker != null ? _worker.Status : "Starting";
                if (text != _placeholderText || (_banner != null && DateTime.UtcNow > _bannerUntil))
                {
                    _placeholderText = text;
                    if (_banner != null && DateTime.UtcNow > _bannerUntil) _banner = null;
                    ShowPlaceholder(text);
                    Repaint(inVr);
                }
            }

            UpdateStatus();
        }

        private static void Repaint(bool inVr)
        {
            if (inVr) return; // the VR view is redrawn every frame anyway
            GraphicControl gc = GraphicControl.ActiveGraphicControl;
            if (gc == null) return;
            // A new texture image is not a scene change, so the 3D view must be told to render again
            // (this is what RobotStudio's own ApplicationWindowPanel does). Invalidate() alone only
            // repaints the last rendered picture.
            try
            {
                IApiGfxView view = gc.GetView();
                if (view != null)
                {
                    view.Redraw(true);
                    return;
                }
            }
            catch { }
            gc.Invalidate();
        }

        private void UpdateStatus()
        {
            string status = _worker != null ? _worker.Status : "Waiting for the station";
            if (status == _lastStatus) return;
            bool wasShowing = _lastStatus != null && _lastStatus.StartsWith("Showing");
            bool isShowing = status.StartsWith("Showing");
            _lastStatus = status;
            try
            {
                DynamicProperty p = Component.Properties["Status"];
                if (p != null) p.Value = status;
            }
            catch { }
            if (isShowing && !wasShowing) InputInjector.Log(status, LogMessageSeverity.Information);
            else if (!isShowing && status.StartsWith("FlexPendant window not found")) InputInjector.Log(status, LogMessageSeverity.Warning);
        }

        private string _reported;
        private void ReportOnce(string text)
        {
            if (text == _reported) return;
            _reported = text;
            InputInjector.Log(text, LogMessageSeverity.Error);
        }

        public void OnVrSessionStarted()
        {
            // Only refresh; the FlexPendant window itself is left exactly as it is.
            if (_worker == null) return;
            _worker.Poke();
        }

        /// <summary>Shows a short message across the top of the screen (e.g. why a click was ignored).</summary>
        public void ShowBanner(string text)
        {
            _banner = text;
            _bannerUntil = DateTime.UtcNow.AddSeconds(4);
            _placeholderText = null;
        }

        private void DrawBanner(Bitmap image)
        {
            if (_banner != null && DateTime.UtcNow > _bannerUntil) _banner = null;
            string text = _banner ?? _stickyBanner;
            if (text == null) return;
            using (Graphics g = Graphics.FromImage(image))
            using (var bg = new SolidBrush(Color.FromArgb(235, 190, 40, 30)))
            using (var font = new Font("Segoe UI", image.Height / 30f, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                var rect = new RectangleF(0, 0, image.Width, image.Height / 9f);
                g.FillRectangle(bg, rect);
                var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(text, font, Brushes.White, rect, fmt);
                if (_banner == null && ReleaseProgress >= 0)
                {
                    // Progress of "hold to release" along the bottom of the banner.
                    float w = (float)(image.Width * Math.Min(1.0, ReleaseProgress));
                    g.FillRectangle(Brushes.White, 0, rect.Bottom - image.Height / 90f, w, image.Height / 90f);
                }
            }
        }

        private void ShowPlaceholder(string text)
        {
            if (_placeholder == null || _placeholder.Width != _texW || _placeholder.Height != _texH)
            {
                if (_placeholder != null) _placeholder.Dispose();
                _placeholder = new Bitmap(_texW, _texH, PixelFormat.Format32bppArgb);
            }
            using (Graphics g = Graphics.FromImage(_placeholder))
            using (var title = new Font("Segoe UI", _texH / 14f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var body = new Font("Segoe UI", _texH / 24f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var accent = new SolidBrush(Color.FromArgb(255, 255, 120, 0)))
            using (var textBrush = new SolidBrush(Color.FromArgb(255, 225, 225, 225)))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(255, 24, 24, 26));
                var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("Flexpendant scene", title, accent, new RectangleF(0, _texH * 0.18f, _texW, _texH * 0.2f), fmt);
                g.DrawString(text ?? string.Empty, body, textBrush, new RectangleF(_texW * 0.08f, _texH * 0.42f, _texW * 0.84f, _texH * 0.4f), fmt);
            }
            DrawBanner(_placeholder);
            _texture.SetImage(_placeholder);
        }

        // ------------------------------------------------------------------ graphics

        private void Build(Station station)
        {
            DestroyGraphics();
            ComputeGeometry();

            _texW = 1280;
            _texH = Math.Max(64, (int)Math.Round(_texW * DisplayH / DisplayW));

            if (_placeholder != null) _placeholder.Dispose();
            _placeholder = new Bitmap(_texW, _texH, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(_placeholder)) g.Clear(Color.FromArgb(255, 24, 24, 26));
            _texture = new Texture(_placeholder);

            var material = new Material(_texture)
            {
                TextureLuminosity = 1f,
                Specular = Color.Black,
                BlendMode = BlendMode.Disable
            };

            // Two textured rectangles, bottom-left corner (as seen by the viewer) first.
            // Texture v=0 is the TOP image row (as in RobotStudio's own MeshHelpers.AddRectangle).
            // The back copy is mirrored in X so that it reads correctly for someone standing behind
            // the screen instead of showing a black bezel.
            double x0 = DisplayX0, x1 = DisplayX0 + DisplayW, z0 = DisplayZ0, z1 = DisplayZ0 + DisplayH;
            var body = new MeshBody();
            body.Faces.Add(MakeQuad(
                new Vector3(x0, DisplayY, z0), new Vector3(x1, DisplayY, z0),
                new Vector3(x1, DisplayY, z1), new Vector3(x0, DisplayY, z1),
                new Vector3(0, -1, 0), material));
            body.Faces.Add(MakeQuad(
                new Vector3(x1, BackY, z0), new Vector3(x0, BackY, z0),
                new Vector3(x0, BackY, z1), new Vector3(x1, BackY, z1),
                new Vector3(0, 1, 0), material));
            var mesh = new MeshPart();
            mesh.Bodies.Add(body);

            _display = station.TemporaryGraphics.DrawMesh(Matrix4.Identity, mesh);
            _display.Attach(Component);
            _display.Matrix = PendantToComponent; // the mesh is in pendant coordinates
            _display.Visible = Enabled;
            BuildSafetyGraphics(station);

            if (_station != station)
            {
                if (_station != null) _station.Closed -= Station_Closed;
                _station = station;
                _station.Closed += Station_Closed;
            }

            if (_worker == null)
            {
                _worker = new CaptureWorker
                {
                    WindowTitle = WindowTitle,
                    Enabled = Enabled,
                    CropTitleBar = CropTitleBar,
                    RefreshRate = RefreshRate
                };
            }
            _worker.TextureWidth = _texW;
            _worker.TextureHeight = _texH;
            _worker.Poke();
            _lastFrameTime = DateTime.MinValue;
            // Never start as a plain dark rectangle: say what is happening until the first picture arrives.
            _placeholderText = "Looking for the FlexPendant window...";
            ShowPlaceholder(_placeholderText);
            Repaint(VrEnvironment.Session != null);
        }

        private static MeshFace MakeQuad(Vector3 bl, Vector3 br, Vector3 tr, Vector3 tl, Vector3 normal, Material material)
        {
            var face = new MeshFace();
            face.Vertices.AddRange(new[] { bl, br, tr, tl });
            face.Normals.AddRange(new[] { normal, normal, normal, normal });
            face.TextureCoordinates.AddRange(new[] { new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0), new Vector2(0, 0) });
            face.TriangleIndices.AddRange(new[] { 0, 1, 2, 0, 2, 3 });
            face.Material = material;
            face.Flags |= MeshFlags.DisableBackFaceCull;
            return face;
        }

        private void Station_Closed(object sender, EventArgs e)
        {
            Dispose();
        }

        private void DestroyGraphics()
        {
            if (_display != null && !_display.IsDeleted)
            {
                try { _display.Delete(); } catch { }
            }
            _display = null;
            _texture = null;
            foreach (TemporaryGraphic g in SafetyGraphics())
            {
                if (g != null && !g.IsDeleted)
                {
                    try { g.Delete(); } catch { }
                }
            }
            _leftWing = _rightWing = _eStopRing = _eStopCap = _enableBar = null;
        }

        private IEnumerable<TemporaryGraphic> SafetyGraphics()
        {
            return new[] { _leftWing, _rightWing, _eStopRing, _eStopCap, _enableBar };
        }

        private TemporaryGraphic Mount(TemporaryGraphic g, Matrix4 offset)
        {
            g.Attach(Component);
            g.Matrix = PendantToComponent * offset; // offset is in pendant coordinates
            g.Visible = Enabled;
            return g;
        }

        private void BuildSafetyGraphics(Station station)
        {
            TemporaryGraphicCollection tg = station.TemporaryGraphics;
            _leftWing = Mount(tg.DrawBox(Matrix4.Identity, _leftWingSize, HousingColor), new Matrix4(_leftWingMin));
            _rightWing = Mount(tg.DrawBox(Matrix4.Identity, _rightWingSize, HousingColor), new Matrix4(_rightWingMin));
            _enableBar = Mount(tg.DrawBox(Matrix4.Identity, _barSize, BarOffColor), new Matrix4(_barMin));
            _eStopRing = Mount(tg.DrawCylinder(Matrix4.Identity, EStopRadius + 0.007, 0.004, RingColor), EStopFrame(0));
            _eStopCap = Mount(tg.DrawCylinder(Matrix4.Identity, EStopRadius, 0.020, CapColor), EStopFrame(0));
            _capColor = CapColor;
            _barColor = BarOffColor;
            _capPressedIn = false;
        }

        /// <summary>A frame on the front face at the button centre whose Z axis points out of the screen (-Y).</summary>
        private Matrix4 EStopFrame(double pushIn)
        {
            return new Matrix4(new Vector3(1, 0, 0), new Vector3(0, 0, 1), new Vector3(0, -1, 0),
                               new Vector3(EStopX, BodyFrontY + pushIn, EStopZ));
        }

        private double BodyFrontY { get { return DisplayY + 0.0015; } }

        /// <summary>Colours the red button and the black bar after the controller state and the left grip.</summary>
        private void UpdateSafetyVisuals(bool inVr)
        {
            if (_eStopCap == null || _eStopCap.IsDeleted) return;
            bool eStop = PendantSafety.EStopActive;
            bool heldLeft = inVr && VrInteraction.LeftHolding == this;

            Color cap = eStop ? CapActiveColor : CapColor;
            if (cap != _capColor)
            {
                _capColor = cap;
                _eStopCap.Color = cap;
            }
            if (eStop != _capPressedIn)
            {
                _capPressedIn = eStop;
                _eStopCap.Matrix = PendantToComponent * EStopFrame(eStop ? 0.008 : 0); // pushed in while stopped
            }

            Color bar = BarOffColor;
            if (heldLeft)
            {
                switch (PendantSafety.GripPosition)
                {
                    case PendantSafety.Position.Enabled:
                        bar = PendantSafety.Enabling ? BarEnabledColor : BarWaitColor;
                        break;
                    case PendantSafety.Position.PushedThrough:
                        bar = BarPushedColor;
                        break;
                }
            }
            if (bar != _barColor)
            {
                _barColor = bar;
                _enableBar.Color = bar;
            }

            string sticky = null;
            if (eStop)
            {
                sticky = ReleaseProgress >= 0
                    ? "Keep holding to release the emergency stop..."
                    : "EMERGENCY STOP  -  hold X (or the red button) for 2 s to release";
            }
            else if (heldLeft && PendantSafety.GripPosition == PendantSafety.Position.PushedThrough)
            {
                sticky = "Enabling device squeezed too hard - release it completely";
            }
            if (sticky != _stickyBanner)
            {
                _stickyBanner = sticky;
                _placeholderText = null; // redraw the placeholder (if shown) with the new banner
            }
        }

        private Part FindPart(string name)
        {
            foreach (GraphicComponent gc in Component.GraphicComponents)
            {
                Part p = gc as Part;
                if (p != null && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p;
            }
            return null;
        }

        private static bool LocalBounds(Part part, out Vector3 min, out Vector3 max)
        {
            min = max = new Vector3(0, 0, 0);
            if (part == null) return false;
            BoundingBox box = part.GetBoundingBox(false);
            Vector3 a = box.min, b = box.max;
            if ((b - a).Length() < 1e-6) return false;
            // Express the part's box in pendant coordinates.
            Matrix4 m = PendantToComponent.InverseRigid() * part.Transform.Matrix;
            bool first = true;
            for (int i = 0; i < 8; i++)
            {
                var c = m.MultiplyPoint(new Vector3((i & 1) == 0 ? a.x : b.x, (i & 2) == 0 ? a.y : b.y, (i & 4) == 0 ? a.z : b.z));
                if (first)
                {
                    min = max = c;
                    first = false;
                }
                else
                {
                    min = new Vector3(Math.Min(min.x, c.x), Math.Min(min.y, c.y), Math.Min(min.z, c.z));
                    max = new Vector3(Math.Max(max.x, c.x), Math.Max(max.y, c.y), Math.Max(max.z, c.z));
                }
            }
            return true;
        }

        private void ComputeGeometry()
        {
            const double border = 0.010;
            Vector3 bmin, bmax, hmin, hmax;
            if (!LocalBounds(FindPart("Bezel"), out bmin, out bmax))
            {
                bmin = new Vector3(-0.24, -0.007, -0.155);
                bmax = new Vector3(0.24, 0.007, 0.155);
            }
            DisplayX0 = bmin.x + border;
            DisplayZ0 = bmin.z + border;
            DisplayW = Math.Max(0.02, (bmax.x - bmin.x) - 2 * border);
            DisplayH = Math.Max(0.02, (bmax.z - bmin.z) - 2 * border);
            DisplayY = bmin.y - 0.0015; // just in front of the bezel
            BackY = bmax.y + 0.0015;    // just behind it

            // Safety devices around the bezel (component coordinates, meters).
            double midZ = (bmin.z + bmax.z) / 2;
            double frontY = bmin.y, depth = bmax.y - bmin.y;
            _leftWingMin = new Vector3(bmin.x - 0.064, frontY, midZ - 0.10);
            _leftWingSize = new Vector3(0.064, depth, 0.20);
            _rightWingMin = new Vector3(bmax.x, frontY, midZ - 0.12);
            _rightWingSize = new Vector3(0.050, depth, 0.24);
            _barMin = new Vector3(bmax.x + 0.050, frontY - 0.004, midZ - 0.11);
            _barSize = new Vector3(0.018, depth + 0.020, 0.22);
            EStopRadius = 0.022;
            EStopX = bmin.x - 0.032;
            EStopZ = midZ + 0.03;

            BodyMin = new Vector3(_leftWingMin.x, bmin.y, bmin.z);
            BodyMax = new Vector3(_barMin.x + _barSize.x, bmax.y + 0.016, bmax.z);
            bmin = BodyMin;
            bmax = BodyMax;
            if (LocalBounds(FindPart("Handle"), out hmin, out hmax))
            {
                BodyMin = new Vector3(Math.Min(bmin.x, hmin.x), Math.Min(bmin.y, hmin.y), Math.Min(bmin.z, hmin.z));
                BodyMax = new Vector3(Math.Max(bmax.x, hmax.x), Math.Max(bmax.y, hmax.y), Math.Max(bmax.z, hmax.z));
                GripPoint = (hmin + hmax) * 0.5; // middle of the orange handle
            }
            else
            {
                GripPoint = new Vector3(bmin.x, 0, (bmin.z + bmax.z) / 2);
            }
        }

        // ------------------------------------------------------------------ VR helpers

        public bool IsLiveIn(Station station)
        {
            return !_disposed && Enabled && _display != null && !_display.IsDeleted && station != null &&
                   Component.ContainingProject == station;
        }

        /// <summary>Intersects a station-space ray with the screen (front or back picture).</summary>
        /// <param name="unbounded">If true, also returns hits outside the screen (used while dragging).</param>
        /// <param name="side">0 = the side the ray comes from; -1 / +1 = force front / back (used while dragging).</param>
        public ScreenHit HitTest(Vector3 origin, Vector3 direction, double maxDistance, bool unbounded, int side = 0)
        {
            Matrix4 global = PendantGlobal;
            Matrix4 inv = global.InverseRigid();
            Vector3 o = inv.MultiplyPoint(origin);
            Vector3 d = inv.MultiplyVector(direction);
            if (Math.Abs(d.y) < 1e-9) return null;
            if (side == 0)
            {
                if (o.y < DisplayY) side = -1;
                else if (o.y > BackY) side = 1;
                else return null; // the controller is inside the bezel
            }
            double planeY = side < 0 ? DisplayY : BackY;
            double t = (planeY - o.y) / d.y;
            if (t <= 0 || t > maxDistance) return null;
            Vector3 p = o + d * t;
            double uFront = (p.x - DisplayX0) / DisplayW;
            double u = side < 0 ? uFront : 1.0 - uFront; // the back picture is mirrored
            double vUp = (p.z - DisplayZ0) / DisplayH;
            bool onDisplay = u >= 0 && u <= 1 && vUp >= 0 && vUp <= 1;
            const double pad = 0.02;
            bool onBody = p.x >= BodyMin.x - pad && p.x <= BodyMax.x + pad && p.z >= BodyMin.z - pad && p.z <= BodyMax.z + pad;
            if (!unbounded && !onBody) return null;
            return new ScreenHit
            {
                Screen = this,
                Distance = t,
                World = global.MultiplyPoint(new Vector3(p.x, planeY + side * 0.002, p.z)),
                U = u,
                VDown = 1.0 - vUp,
                OnDisplay = onDisplay,
                OnBody = onBody,
                Side = side,
                OnEStop = side < 0 && (p.x - EStopX) * (p.x - EStopX) + (p.z - EStopZ) * (p.z - EStopZ) <=
                          (EStopRadius + 0.012) * (EStopRadius + 0.012)
            };
        }

        /// <summary>Distance from a station-space point to the screen's body (bezel and handle).</summary>
        public double DistanceTo(Vector3 worldPoint)
        {
            Vector3 p = PendantGlobal.InverseRigid().MultiplyPoint(worldPoint);
            double dx = Math.Max(0, Math.Max(BodyMin.x - p.x, p.x - BodyMax.x));
            double dy = Math.Max(0, Math.Max(BodyMin.y - p.y, p.y - BodyMax.y));
            double dz = Math.Max(0, Math.Max(BodyMin.z - p.z, p.z - BodyMax.z));
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        /// <summary>
        /// Pose of the screen relative to the left controller, like a real FlexPendant in the hand: the
        /// controller is behind the lower left part, the screen faces the eyes, tilted back by about 40
        /// degrees (plus HoldTilt).
        /// </summary>
        public Matrix4 PendantHoldOffset()
        {
            return HoldOffset(HandInPendant);
        }

        /// <summary>Pose of the screen relative to a controller that holds it by the orange handle.</summary>
        public Matrix4 HandleHoldOffset()
        {
            return HoldOffset(GripPoint);
        }

        /// <summary>Component pose relative to a controller that sits at <paramref name="handPoint"/>
        /// (pendant coordinates), with the screen facing the user.</summary>
        private Matrix4 HoldOffset(Vector3 handPoint)
        {
            // Pendant axes in controller coordinates (controller: X right, Y up, -Z forward, as used by
            // RobotStudio's teleporter). The front (-Y) faces up and back towards the user.
            double a = PendantTilt + HoldTilt;
            Vector3 cx = new Vector3(1, 0, 0);
            Vector3 cy = new Vector3(0, -Math.Sin(a), -Math.Cos(a));
            Vector3 cz = new Vector3(0, Math.Cos(a), -Math.Sin(a));
            Matrix4 rot = new Matrix4(cx, cy, cz, new Vector3(0, 0, 0));
            Matrix4 pendantInController = new Matrix4(cx, cy, cz, new Vector3(0, 0, 0) - rot.MultiplyVector(handPoint));
            return pendantInController * PendantToComponent.InverseRigid();
        }

        // ------------------------------------------------------------------ cleanup

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            All.Remove(this);
            VrInteraction.OnScreenRemoved(this);
            if (_station != null)
            {
                try { _station.Closed -= Station_Closed; } catch { }
                _station = null;
            }
            DestroyGraphics();
            if (_worker != null)
            {
                _worker.Dispose();
                _worker = null;
            }
            if (_current != null) _current.Dispose();
            if (_previous != null) _previous.Dispose();
            _current = _previous = null;
            if (_placeholder != null) _placeholder.Dispose();
            _placeholder = null;
        }
    }
}
