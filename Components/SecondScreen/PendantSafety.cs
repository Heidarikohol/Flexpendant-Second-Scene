using System;
using System.Threading.Tasks;
using ABB.Robotics.RobotStudio;
using ABB.Robotics.RobotStudio.Controllers;
using RobotStudio.API.Internal;
using RobotStudio.Services.RobApi;

namespace SecondScreen
{
    /// <summary>
    /// The two safety devices of the Flexpendant scene, connected to the station's virtual controller
    /// through RobotStudio's own virtual panel (the same calls as Controller tab > Control Panel):
    /// <list type="bullet">
    /// <item>Emergency stop (red button): press = stop; hold for <see cref="ReleaseHoldSeconds"/> = release
    /// (like twisting the real button) and acknowledge with the Motors On button.</item>
    /// <item>Enabling device (black bar, left grip): a 3-position switch. Released = off, pressed lightly =
    /// enabled, squeezed fully = off. After squeezing fully it stays off until it is released completely,
    /// like the real device.</item>
    /// </list>
    /// All methods run on the RobotStudio UI thread.
    /// </summary>
    internal static class PendantSafety
    {
        public enum Position { Released, Enabled, PushedThrough }

        // Grip value (0 = released, 1 = squeezed fully) where the middle position starts and ends.
        public const double EnableFrom = 0.15;
        public const double PushThroughFrom = 0.90;
        private const double Hysteresis = 0.03;
        public const double ReleaseHoldSeconds = 2.0;

        /// <summary>Position of the grip on the left controller while it holds the Flexpendant scene.</summary>
        public static Position GripPosition { get; private set; }

        /// <summary>Last analog grip value (0..1); -1 if the VR runtime does not report one.</summary>
        public static double GripValue { get; private set; }

        /// <summary>True while the grip must be released completely before it can enable again.</summary>
        public static bool WaitingForRelease { get { return !_armed || _latched; } }

        /// <summary>True while the enabling device is "on" for the controller.</summary>
        public static bool Enabling { get { return _sentEnable; } }

        private static bool _armed;
        private static bool _latched;
        private static bool _sentEnable;
        private static bool _autoModeHintShown;
        private static DateTime _localEStopUntil = DateTime.MinValue;
        private static DateTime _localReleaseUntil = DateTime.MinValue;
        private static Task _chain = Task.FromResult(0);
        private static RobControllerConnection _conn;
        private static DateTime _connCheckedAt = DateTime.MinValue;
        private static RobControllerState _state = RobControllerState.Unknown;
        private static RobControllerOperatingMode _mode = RobControllerOperatingMode.Unknown;
        private static DateTime _stateReadAt = DateTime.MinValue;

        // ------------------------------------------------------------------ enabling device

        /// <summary>Called when the left hand picks the Flexpendant scene up: the grip that did the
        /// picking up must be released once before it works as the enabling device.</summary>
        public static void OnPickedUp()
        {
            _armed = false;
            _latched = false;
            GripPosition = Position.Released;
        }

        /// <summary>Called when the Flexpendant scene leaves the left hand (or VR ends).</summary>
        public static void OnReleased()
        {
            _armed = false;
            _latched = false;
            GripPosition = Position.Released;
            GripValue = 0;
            if (_sentEnable) SendEnable(false);
        }

        /// <summary>Feeds the left grip into the 3-position logic. Returns a short message to show on the
        /// screen when something noteworthy happens (or null).</summary>
        public static string UpdateGrip(double analog, bool pressed, VrHandController hand)
        {
            // Under SteamVR, RobotStudio reports the grip only as pressed / not pressed (no value):
            // then a press counts as the middle position and "squeezed fully" cannot be detected.
            bool hasValue = analog > 0.0001 || !pressed;
            double g = hasValue ? analog : 0.5;
            GripValue = hasValue ? analog : -1;

            Position pos = GripPosition;
            switch (GripPosition)
            {
                case Position.Released:
                    if (g >= PushThroughFrom) pos = Position.PushedThrough;
                    else if (g >= EnableFrom + Hysteresis) pos = Position.Enabled;
                    break;
                case Position.Enabled:
                    if (g >= PushThroughFrom) pos = Position.PushedThrough;
                    else if (g < EnableFrom - Hysteresis) pos = Position.Released;
                    break;
                case Position.PushedThrough:
                    if (g < EnableFrom - Hysteresis) pos = Position.Released;
                    else if (g < PushThroughFrom - Hysteresis) pos = Position.Enabled;
                    break;
            }

            string message = null;
            if (pos == Position.Released)
            {
                _armed = true;
                _latched = false;
            }
            if (pos == Position.PushedThrough && GripPosition != Position.PushedThrough)
            {
                _latched = true;
                if (hand != null) hand.HapticFeedback(2);
                message = "Enabling device squeezed too hard: release it completely, then press it lightly.";
            }
            GripPosition = pos;

            bool enable = _armed && !_latched && pos == Position.Enabled;
            if (enable != _sentEnable)
            {
                SendEnable(enable);
                if (enable && hand != null) hand.HapticFeedback(1);
                if (enable && !_autoModeHintShown && ReadMode() == RobControllerOperatingMode.Auto)
                {
                    _autoModeHintShown = true;
                    message = "The controller is in Auto mode: the enabling device only matters in Manual mode.";
                }
            }
            return message;
        }

        private static void SendEnable(bool on)
        {
            _sentEnable = on;
            InputInjector.Log("enabling device " + (on ? "pressed (enabled)" : "off"), LogMessageSeverity.Information);
            Enqueue(on ? "enable the robot" : "release the enabling device", delegate (IRobVcPanel p)
            {
                return p.SetEnablingDeviceState(on ? RobEnablingDeviceState.Enabled : RobEnablingDeviceState.Disabled);
            });
        }

        // ------------------------------------------------------------------ emergency stop

        /// <summary>True while the controller is in emergency stop (or we just pressed it).</summary>
        public static bool EStopActive
        {
            get
            {
                DateTime now = DateTime.UtcNow;
                if (now < _localEStopUntil) return true;
                if (now < _localReleaseUntil) return false;
                return ReadState() == RobControllerState.EmergencyStop;
            }
        }

        public static void EngageEStop(string source)
        {
            _localEStopUntil = DateTime.UtcNow.AddSeconds(3);
            _localReleaseUntil = DateTime.MinValue;
            InputInjector.Log("EMERGENCY STOP pressed (" + source + ")", LogMessageSeverity.Warning);
            Enqueue("press the emergency stop", delegate (IRobVcPanel p) { return p.SetEmergencyStop(true); });
        }

        public static void ReleaseEStop(string source)
        {
            _localEStopUntil = DateTime.MinValue;
            _localReleaseUntil = DateTime.UtcNow.AddSeconds(3);
            InputInjector.Log("emergency stop released (" + source + ")", LogMessageSeverity.Information);
            Enqueue("release the emergency stop", async delegate (IRobVcPanel p)
            {
                await p.SetEmergencyStop(false);
                // Like on the real cabinet: after releasing the button, press Motors On to acknowledge.
                await Task.Delay(500);
                _stateReadAt = DateTime.MinValue;
                if (ReadState() == RobControllerState.EmergencyStopReset) await p.PressMotorsOn();
            });
        }

        // ------------------------------------------------------------------ controller access

        private static RobControllerConnection Connection()
        {
            if (_conn != null && !_conn.IsDisposed && _conn.IsConnected && (DateTime.UtcNow - _connCheckedAt).TotalSeconds < 3)
                return _conn;
            _connCheckedAt = DateTime.UtcNow;
            _conn = null;
            try
            {
                foreach (ControllerObjectReference r in ControllerManager.ControllerReferences)
                {
                    if (r == null || !r.IsStationController) continue;
                    RobControllerConnection c = r.RobControllerConnection;
                    if (c == null || c.IsDisposed || !c.IsConnected || c.VcPanel == null) continue;
                    _conn = c;
                    break;
                }
            }
            catch (Exception ex)
            {
                InputInjector.Log("Could not find the station's virtual controller: " + ex.Message, LogMessageSeverity.Warning);
            }
            return _conn;
        }

        private static void ReadRetained()
        {
            if ((DateTime.UtcNow - _stateReadAt).TotalMilliseconds < 200) return;
            _stateReadAt = DateTime.UtcNow;
            try
            {
                RobControllerConnection c = Connection();
                if (c == null) return;
                var retained = c.GetRetained();
                _state = retained.State.ControllerState;
                _mode = retained.State.OperatingMode;
            }
            catch { }
        }

        private static RobControllerState ReadState()
        {
            ReadRetained();
            return _state;
        }

        private static RobControllerOperatingMode ReadMode()
        {
            ReadRetained();
            return _mode;
        }

        /// <summary>Runs controller calls one after another, in the order they were requested.</summary>
        private static void Enqueue(string what, Func<IRobVcPanel, Task> action)
        {
            RobControllerConnection c = Connection();
            if (c == null || c.VcPanel == null)
            {
                InputInjector.Log("Could not " + what + ": no virtual controller is connected to the station.", LogMessageSeverity.Warning);
                return;
            }
            _chain = RunAfter(_chain, c.VcPanel, action, what);
        }

        private static async Task RunAfter(Task previous, IRobVcPanel panel, Func<IRobVcPanel, Task> action, string what)
        {
            try { await previous; } catch { }
            try
            {
                await action(panel);
            }
            catch (Exception ex)
            {
                InputInjector.Log("Could not " + what + ": " + ex.Message, LogMessageSeverity.Warning);
            }
            _stateReadAt = DateTime.MinValue;
        }
    }
}
