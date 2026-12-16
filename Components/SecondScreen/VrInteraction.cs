using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using ABB.Robotics.Math;
using ABB.Robotics.RobotStudio;
using ABB.Robotics.RobotStudio.Stations;
using ABB.Robotics.RobotStudio.Stations.Forms;
using RobotStudio.API.Internal;

namespace SecondScreen
{
    /// <summary>Connects the FlexPendant screens to RobotStudio's VR session.</summary>
    internal static class VrInteraction
    {
        private static bool _hooked;
        private static ScreenVrHandler _handler;
        private static PendantGuardHandler _guard;

        /// <summary>The screen currently held in the left hand (the Flexpendant scene), or null.</summary>
        internal static ScreenRuntime LeftHolding { get { return _handler != null ? _handler.LeftHolding : null; } }

        public static void EnsureHooked()
        {
            if (!_hooked)
            {
                _hooked = true;
                VrEnvironment.SessionStarted += OnSessionStarted;
                VrEnvironment.SessionEnded += OnSessionEnded;
            }
            if (VrEnvironment.Session != null && _handler == null) Attach(VrEnvironment.Session);
        }

        private static void OnSessionStarted(object sender, EventArgs e)
        {
            try
            {
                if (VrEnvironment.Session != null) Attach(VrEnvironment.Session);
            }
            catch (Exception ex)
            {
                InputInjector.Log("Could not attach to the VR session: " + ex.Message, LogMessageSeverity.Error);
            }
        }

        private static void Attach(VrSession session)
        {
            if (_handler != null)
            {
                _handler.Cleanup();
                try { if (_handler.Session != null) _handler.Session.UpdateHandlers.Remove(_handler); } catch { }
            }
            if (_guard != null)
            {
                try { if (_guard.Session != null) _guard.Session.UpdateHandlers.Remove(_guard); } catch { }
            }
            _handler = new ScreenVrHandler();
            _guard = new PendantGuardHandler(_handler);
            session.UpdateHandlers.Add(_guard);
            session.UpdateHandlers.Add(_handler);
            LogRuntime(session);
            foreach (ScreenRuntime r in ScreenRuntime.All) r.OnVrSessionStarted();
        }

        /// <summary>Tells which VR runtime RobotStudio uses, because the left-hand controls depend on it.</summary>
        private static void LogRuntime(VrSession session)
        {
            string type = session.GetType().Name;
            if (type.IndexOf("Oculus", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                InputInjector.Log("VR runs on the Meta (Oculus) runtime: X = emergency stop, grip = 3-position enabling device, Y = put down.",
                                  LogMessageSeverity.Information);
            }
            else if (type.IndexOf("OpenVr", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                InputInjector.Log("VR runs on SteamVR (OpenVR). RobotStudio does not pass the X button or the grip pressure of Quest " +
                                  "controllers here: use the right trigger on the red button for the emergency stop; the grip works as " +
                                  "an on/off enabling device. Y = put down.", LogMessageSeverity.Warning);
            }
            else
            {
                InputInjector.Log("VR session started (" + type + ").", LogMessageSeverity.Information);
            }
        }

        private static void OnSessionEnded(object sender, EventArgs e)
        {
            if (_handler != null)
            {
                _handler.Cleanup();
                _handler = null;
            }
            _guard = null;
            PendantSafety.OnReleased();
            PaneHider.Restore(null);
            InputInjector.Cancel();
            InputInjector.RestoreWindows();
        }

        public static void OnScreenRemoved(ScreenRuntime screen)
        {
            if (_handler != null) _handler.Forget(screen);
        }
    }

    /// <summary>
    /// Per-frame VR input: trigger = tap/drag on the FlexPendant, thumbstick = scroll,
    /// grip = pick the screen up into that hand (press grip again to put it down).
    /// Runs right after RobotStudio's own VR menus, so menus still win when you point at them.
    /// </summary>
    internal sealed class ScreenVrHandler : VrUpdateHandler
    {
        private sealed class HandState
        {
            public ScreenRuntime Pressing;   // screen receiving a tap/drag from this hand
            public int PressSide;            // which side of it (front -1 / back +1) the tap started on
            public ScreenRuntime Holding;    // screen carried by this hand
            public Matrix4 HoldOffset;
            public TemporaryGraphic Dot, Beam;
            public double WheelAccumulator;
            public double EStopHoldStart = -1; // pointer held on the red button to release it
            public ScreenRuntime EStopScreen;  // screen whose release progress this hand shows
        }

        private readonly HandState _right = new HandState();
        private readonly HandState _left = new HandState();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _lastTime;

        public ScreenVrHandler()
        {
            Priority = 5;          // after the VR menu handler (1), before tools and input modes (100)
            AlwaysUpdate = true;   // keep a held screen in the hand even while a menu consumes input
        }

        public override void Deactivate()
        {
            Cleanup();
            base.Deactivate();
        }

        public void Cleanup()
        {
            foreach (HandState s in new[] { _right, _left })
            {
                ClearCursor(s);
                s.Holding = null;
                s.Pressing = null;
            }
            InputInjector.Cancel();
        }

        /// <summary>The screen held in the left hand (the Flexpendant scene), or null.</summary>
        internal ScreenRuntime LeftHolding { get { return _left.Holding; } }

        internal List<ScreenRuntime> LiveScreens(Station station)
        {
            var screens = new List<ScreenRuntime>();
            foreach (ScreenRuntime r in ScreenRuntime.All)
            {
                if (r.IsLiveIn(station)) screens.Add(r);
            }
            return screens;
        }

        /// <summary>
        /// Picks a screen up into a hand if the controller is on it (within 12 cm) or points at it.
        /// Left hand: the screen always goes into the hand like a real FlexPendant (hand behind the lower
        /// left part, screen facing the eyes). Right hand: up close it keeps its angle (to move it
        /// somewhere), by pointing it comes into the hand by the orange handle.
        /// Returns true if a screen was picked up.
        /// </summary>
        internal bool TryPickUp(bool left, VrHandController controller, Station station)
        {
            HandState state = left ? _left : _right;
            HandState other = left ? _right : _left;
            List<ScreenRuntime> screens = LiveScreens(station);
            ScreenRuntime target = null;
            bool near = false;
            foreach (ScreenRuntime s in screens)
            {
                if (s.DistanceTo(controller.Transform.Translation) < 0.12)
                {
                    target = s;
                    near = true;
                    break;
                }
            }
            if (target == null)
            {
                Matrix4 pointer = controller.PointerTransform;
                ScreenHit best = null;
                foreach (ScreenRuntime s in screens)
                {
                    ScreenHit h = s.HitTest(pointer.Translation, pointer.GetAxisVector(Axis.Z), s.PointerRange, false);
                    if (h != null && h.OnBody && (best == null || h.Distance < best.Distance)) best = h;
                }
                if (best != null) target = best.Screen;
            }
            if (target == null) return false;
            if (other.Holding == target) other.Holding = null;
            if (state.Pressing != null)
            {
                InputInjector.Up();
                state.Pressing = null;
            }
            state.Holding = target;
            if (left)
                state.HoldOffset = target.PendantHoldOffset();
            else if (near)
                state.HoldOffset = controller.Transform.InverseRigid() * target.Component.Transform.GlobalMatrix;
            else
                state.HoldOffset = target.HandleHoldOffset();
            target.Component.Transform.GlobalMatrix = controller.Transform * state.HoldOffset;
            controller.HapticFeedback(2);
            return true;
        }

        /// <summary>Leaves the screen where it is now (in the air, at the hand's position).</summary>
        internal void PutDown(bool left)
        {
            (left ? _left : _right).Holding = null;
        }

        public void Forget(ScreenRuntime screen)
        {
            foreach (HandState s in new[] { _right, _left })
            {
                if (s.Pressing == screen)
                {
                    InputInjector.Cancel();
                    s.Pressing = null;
                }
                if (s.Holding == screen) s.Holding = null;
            }
        }

        public override void Update(VrUpdateArgs args)
        {
            VrSession session = Session;
            if (session == null) return;
            Station station = session.Station;

            double now = _clock.Elapsed.TotalSeconds;
            double dt = Math.Min(0.1, Math.Max(0, now - _lastTime));
            _lastTime = now;

            var screens = new List<ScreenRuntime>();
            foreach (ScreenRuntime r in ScreenRuntime.All)
            {
                if (r.IsLiveIn(station)) screens.Add(r);
            }

            // A VR menu pane is being used (input the left-hand guard took for itself does not count).
            bool menuHasInput = args.Handled && !PendantGuardHandler.ConsumedThisFrame;
            bool consumed = false;
            consumed |= ProcessHand(args.Right, session.RightController, _right, _left, screens, station, menuHasInput, dt);
            consumed |= ProcessHand(args.Left, session.LeftController, _left, _right, screens, station, menuHasInput, dt);
            if (consumed) args.Handled = true;
        }

        private bool ProcessHand(VrControllerUpdateArgs input, VrHandController controller, HandState state, HandState other,
                                 List<ScreenRuntime> screens, Station station, bool menuHasInput, double dt)
        {
            if (input == null || controller == null || !controller.Available)
            {
                ClearCursor(state);
                return false;
            }
            bool consumed = false;

            // Carry the held screen.
            if (state.Holding != null)
            {
                if (!screens.Contains(state.Holding)) state.Holding = null;
                else state.Holding.Component.Transform.GlobalMatrix = controller.Transform * state.HoldOffset;
            }

            Matrix4 pointer = controller.PointerTransform;
            Vector3 origin = pointer.Translation;
            Vector3 direction = pointer.GetAxisVector(Axis.Z);

            // What is this hand pointing at? (Never the screen it is holding.)
            ScreenHit hit = null;
            foreach (ScreenRuntime s in screens)
            {
                if (s == state.Holding) continue;
                ScreenHit h = s.HitTest(origin, direction, s.PointerRange, false);
                if (h != null && (hit == null || h.Distance < hit.Distance)) hit = h;
            }

            // ---- Grip (right hand): pick up / put down ----------------------------------------
            // The left grip is the enabling device while the left hand holds the screen; picking up
            // and putting down with the left hand is done by PendantGuardHandler.
            if (state == _right && input.PressEvent(VrHandControllerButton.Grip) == VrPressEvent.Pressed && !menuHasInput)
            {
                if (state.Holding != null)
                {
                    state.Holding = null;
                    controller.HapticFeedback(2);
                    consumed = true;
                }
                else if (TryPickUp(false, controller, station))
                {
                    consumed = true;
                    hit = null;
                }
            }

            // ---- Trigger on the red button: emergency stop (hold 2 s to release) --------------
            double nowSec = _clock.Elapsed.TotalSeconds;
            if (state.Pressing == null && hit != null && hit.OnEStop && !menuHasInput)
            {
                if (input.PressEvent(VrHandControllerButton.Trigger) == VrPressEvent.Pressed)
                {
                    if (PendantSafety.EStopActive)
                    {
                        state.EStopHoldStart = nowSec;
                    }
                    else
                    {
                        PendantSafety.EngageEStop("red button");
                        controller.HapticFeedback(2);
                        state.EStopHoldStart = -1;
                    }
                }
                if (!input.IsPressed(VrHandControllerButton.Trigger))
                {
                    state.EStopHoldStart = -1;
                }
                else if (state.EStopHoldStart >= 0 && nowSec - state.EStopHoldStart >= PendantSafety.ReleaseHoldSeconds)
                {
                    PendantSafety.ReleaseEStop("red button held");
                    controller.HapticFeedback(1);
                    state.EStopHoldStart = -1;
                }
                if (state.EStopScreen != null && state.EStopScreen != hit.Screen) state.EStopScreen.PointerReleaseProgress = -1;
                state.EStopScreen = hit.Screen;
                hit.Screen.PointerReleaseProgress = state.EStopHoldStart >= 0 ? (nowSec - state.EStopHoldStart) / PendantSafety.ReleaseHoldSeconds : -1;
                if (input.IsPressed(VrHandControllerButton.Trigger)) consumed = true;
                UpdateCursor(state, hit, origin, station, menuHasInput);
                return consumed;
            }
            state.EStopHoldStart = -1;
            if (state.EStopScreen != null)
            {
                state.EStopScreen.PointerReleaseProgress = -1;
                state.EStopScreen = null;
            }

            // ---- Trigger: tap and drag ----------------------------------------------------
            VrPressEvent trigger = input.PressEvent(VrHandControllerButton.Trigger);
            if (state.Pressing != null)
            {
                ScreenRuntime s = state.Pressing;
                ScreenHit drag = screens.Contains(s) ? s.HitTest(origin, direction, 100.0, true, state.PressSide) : null;
                Frame f = s.CurrentFrame;
                Point p;
                if (drag != null && f != null && f.TryMapToScreen(drag.U, drag.VDown, true, out p)) InputInjector.Move(p);
                if (trigger == VrPressEvent.Released || !input.IsPressed(VrHandControllerButton.Trigger) || drag == null)
                {
                    InputInjector.Up();
                    state.Pressing = null;
                }
                if (drag != null && drag.OnDisplay) hit = drag;
                consumed = true;
            }
            else if (trigger == VrPressEvent.Pressed && hit != null && hit.OnDisplay && !menuHasInput && !InputInjector.IsPressed)
            {
                Frame f = hit.Screen.CurrentFrame;
                Point p;
                if (f == null)
                {
                    hit.Screen.ShowBanner("The FlexPendant window is not available yet.");
                }
                else if (f.TryMapToScreen(hit.U, hit.VDown, false, out p))
                {
                    if (InputInjector.PrepareWindow(f.Window, p, hit.Screen.KeepOnTop))
                    {
                        InputInjector.Down(p, hit.Screen.InputMode);
                        state.Pressing = hit.Screen;
                        state.PressSide = hit.Side;
                        controller.HapticFeedback(1);
                    }
                    else
                    {
                        hit.Screen.ShowBanner(InputInjector.LastError);
                    }
                }
                consumed = true;
            }

            // ---- Thumbstick: scroll ---------------------------------------------------------
            if (hit != null && hit.OnDisplay && state.Pressing == null && !menuHasInput)
            {
                double y = StickY(input);
                if (Math.Abs(y) > 0.3)
                {
                    state.WheelAccumulator += y * 900.0 * dt; // ~7 wheel notches per second at full tilt
                    int delta = (int)state.WheelAccumulator;
                    if (Math.Abs(delta) >= 40)
                    {
                        Frame f = hit.Screen.CurrentFrame;
                        Point p;
                        if (f != null && f.TryMapToScreen(hit.U, hit.VDown, false, out p)) InputInjector.Wheel(p, delta);
                        state.WheelAccumulator -= delta;
                    }
                    consumed = true;
                }
                else
                {
                    state.WheelAccumulator = 0;
                }
            }

            UpdateCursor(state, hit, origin, station, menuHasInput);
            return consumed;
        }

        private static double StickY(VrControllerUpdateArgs input)
        {
            try
            {
                Vector2? v = input.RawState.GetPositionValue(VrHandControllerButton.Joystick);
                if (v.HasValue && Math.Abs(v.Value.v) > 0.01) return v.Value.v;
                if (input.IsPressed(VrHandControllerButton.TouchPad))
                {
                    v = input.RawState.GetPositionValue(VrHandControllerButton.TouchPad);
                    if (v.HasValue) return v.Value.v;
                }
            }
            catch { }
            return 0;
        }

        private static void UpdateCursor(HandState state, ScreenHit hit, Vector3 origin, Station station, bool menuHasInput)
        {
            ClearCursor(state);
            if (hit == null || menuHasInput || !hit.Screen.ShowCursor || station == null) return;
            Color color = state.Pressing != null ? Color.OrangeRed : (hit.OnDisplay ? Color.DeepSkyBlue : Color.Gold);
            try
            {
                state.Beam = station.TemporaryGraphics.DrawLine(origin, hit.World, 1.0, Color.FromArgb(160, color));
                state.Dot = station.TemporaryGraphics.DrawSphere(hit.World, state.Pressing != null ? 0.004 : 0.006, color);
            }
            catch { }
        }

        private static void ClearCursor(HandState state)
        {
            if (state.Dot != null && !state.Dot.IsDeleted) state.Dot.Delete();
            if (state.Beam != null && !state.Beam.IsDeleted) state.Beam.Delete();
            state.Dot = null;
            state.Beam = null;
        }
    }
}
