using System.Collections.Generic;
using System.Diagnostics;
using RobotStudio.API.Internal;

namespace SecondScreen
{
    /// <summary>
    /// Left-hand controls of the Flexpendant scene. Runs before every other VR handler (priority 0):
    /// before RobotStudio's VR menus and teleporter (1) and before EDU Tools (100).
    /// <para>Not holding: left grip on (or pointing at) the screen picks it up into the left hand.</para>
    /// <para>Holding in the left hand:</para>
    /// <list type="bullet">
    /// <item>X = emergency stop (hold 2 s to release).</item>
    /// <item>Grip = enabling device (3 positions).</item>
    /// <item>Y = put the screen down.</item>
    /// <item>Menu panes (RobotStudio's and EDU Tools') are hidden.</item>
    /// <item>While a left button is pressed, no other handler sees the input, so the teleporter does not show
    /// its beam (left grip) or move you up and down (X / Y). The left thumbstick still walks and turns.</item>
    /// </list>
    /// Nothing in EDU Tools or RobotStudio is changed; the panes are only hidden while the screen is held
    /// and shown again when it is put down.
    /// </summary>
    internal sealed class PendantGuardHandler : VrUpdateHandler
    {
        /// <summary>True if this handler marked the current frame's input as used (not a VR menu).</summary>
        internal static bool ConsumedThisFrame;

        private readonly ScreenVrHandler _main;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _xHoldStart = -1;
        private bool _wasHolding;
        private ScreenRuntime _held;

        public PendantGuardHandler(ScreenVrHandler main)
        {
            _main = main;
            Priority = 0;
            AlwaysUpdate = true;
        }

        public override void Deactivate()
        {
            Leave(Session);
            base.Deactivate();
        }

        public override void Update(VrUpdateArgs args)
        {
            ConsumedThisFrame = false;
            VrSession session = Session;
            if (session == null) return;
            VrControllerUpdateArgs left = args.Left;
            VrHandController hand = session.LeftController;
            if (left == null || hand == null || !hand.Available) return;

            ScreenRuntime held = _main.LeftHolding;
            if (held == null)
            {
                if (_wasHolding) Leave(session);
                if (left.PressEvent(VrHandControllerButton.Grip) == VrPressEvent.Pressed &&
                    _main.TryPickUp(true, hand, session.Station))
                {
                    PendantSafety.OnPickedUp();
                    _wasHolding = true;
                    Consume(args);
                }
                return;
            }
            _wasHolding = true;
            _held = held;
            PaneHider.Hide(session);

            // Y puts the screen down. (Under SteamVR, RobotStudio reports Y as the menu button.)
            if (left.PressEvent(VrHandControllerButton.Button2) == VrPressEvent.Pressed ||
                left.PressEvent(VrHandControllerButton.Menu) == VrPressEvent.Pressed)
            {
                _main.PutDown(true);
                hand.HapticFeedback(2);
                Leave(session);
                Consume(args);
                return;
            }

            // Grip = enabling device.
            string message = PendantSafety.UpdateGrip(left.RawState.GetAnalogValue(VrHandControllerButton.Grip),
                                                      left.IsPressed(VrHandControllerButton.Grip), hand);
            if (message != null) held.ShowBanner(message);

            // X = emergency stop: press to stop; when stopped, hold to release.
            double now = _clock.Elapsed.TotalSeconds;
            if (left.PressEvent(VrHandControllerButton.Button1) == VrPressEvent.Pressed)
            {
                if (PendantSafety.EStopActive)
                {
                    _xHoldStart = now;
                }
                else
                {
                    PendantSafety.EngageEStop("X button");
                    hand.HapticFeedback(2);
                    _xHoldStart = -1;
                }
            }
            if (!left.IsPressed(VrHandControllerButton.Button1))
            {
                _xHoldStart = -1;
            }
            else if (_xHoldStart >= 0 && now - _xHoldStart >= PendantSafety.ReleaseHoldSeconds)
            {
                PendantSafety.ReleaseEStop("X button held");
                hand.HapticFeedback(1);
                _xHoldStart = -1;
            }
            held.XReleaseProgress = _xHoldStart >= 0 ? (now - _xHoldStart) / PendantSafety.ReleaseHoldSeconds : -1;

            // While a left button is in use, the teleporter, menus and EDU Tools must not react to it.
            if (left.IsPressed(VrHandControllerButton.Grip) ||
                left.RawState.GetAnalogValue(VrHandControllerButton.Grip) > 0.05 ||
                left.IsPressed(VrHandControllerButton.Trigger) ||
                left.IsPressed(VrHandControllerButton.Button1) ||
                left.IsPressed(VrHandControllerButton.Button2) ||
                left.IsPressed(VrHandControllerButton.Menu))
            {
                Consume(args);
            }
        }

        private void Leave(VrSession session)
        {
            if (!_wasHolding) return;
            _wasHolding = false;
            _xHoldStart = -1;
            if (_held != null) _held.XReleaseProgress = -1;
            _held = null;
            PendantSafety.OnReleased();
            PaneHider.Restore(session);
        }

        private static void Consume(VrUpdateArgs args)
        {
            args.Handled = true;
            ConsumedThisFrame = true;
        }
    }

    /// <summary>Hides the VR menu panes while the Flexpendant scene is in the left hand, and shows exactly
    /// those panes again afterwards.</summary>
    internal static class PaneHider
    {
        private static readonly List<VrPane> _hidden = new List<VrPane>();

        public static void Hide(VrSession session)
        {
            if (session == null || session.UserInterface == null) return;
            VrUserInterface ui = session.UserInterface;
            HideOne(ui.TabPane);
            HideOne(ui.TransientPane);
            foreach (VrPane p in ui.Panes) HideOne(p); // also catches panes opened later (e.g. by EDU Tools)
            ui.HideTip();
            ui.HideHelpText();
        }

        private static void HideOne(VrPane pane)
        {
            if (pane == null || !pane.Visible) return;
            pane.Visible = false;
            if (!_hidden.Contains(pane)) _hidden.Add(pane);
        }

        public static void Restore(VrSession session)
        {
            foreach (VrPane p in _hidden)
            {
                try { p.Visible = true; } catch { }
            }
            _hidden.Clear();
        }
    }
}
