using System;
using ABB.Robotics.RobotStudio;
using ABB.Robotics.RobotStudio.Stations;

namespace SecondScreen
{
    /// <summary>
    /// Code-behind for the SecondScreen Smart Component: a hand-held screen in the station that
    /// mirrors the virtual FlexPendant window and can be operated with the VR controllers.
    /// One instance per component (perInstanceCodeBehind="true"); RobotStudio calls Dispose when
    /// the component is deleted.
    /// </summary>
    public class CodeBehind : SmartComponentCodeBehind, IDisposable
    {
        private ScreenRuntime _runtime;

        public override void OnInitialize(SmartComponent component)
        {
            base.OnInitialize(component);
            Safe(delegate { Ensure(component); });
        }

        public override void OnLoad(SmartComponent component)
        {
            base.OnLoad(component);
            Safe(delegate { Ensure(component); });
        }

        public override void OnLibraryReplaced(SmartComponent component)
        {
            base.OnLibraryReplaced(component);
            Safe(delegate
            {
                if (_runtime != null) _runtime.Dispose();
                _runtime = null;
                Ensure(component);
            });
        }

        public override void OnPropertyValueChanged(SmartComponent component, DynamicProperty changedProperty, object oldValue)
        {
            base.OnPropertyValueChanged(component, changedProperty, oldValue);
            if (changedProperty.Name == "Status") return;
            Safe(delegate
            {
                Ensure(component);
                _runtime.ReadSettings();
            });
        }

        public void Dispose()
        {
            Safe(delegate
            {
                if (_runtime != null) _runtime.Dispose();
                _runtime = null;
            });
        }

        private void Ensure(SmartComponent component)
        {
            if (_runtime != null && _runtime.Component == component) return;
            if (_runtime != null) _runtime.Dispose();
            _runtime = new ScreenRuntime(component);
        }

        private static void Safe(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                InputInjector.Log(ex.GetType().Name + ": " + ex.Message, LogMessageSeverity.Error);
            }
        }
    }
}
