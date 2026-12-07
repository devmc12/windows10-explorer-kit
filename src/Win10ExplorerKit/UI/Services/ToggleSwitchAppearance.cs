// Keeps the library switch knob round while preserving its existing template and animations
using System.Windows;
using System.Windows.Data;
using Wpf.Ui.Controls;

namespace Win10ExplorerKit.UI.Services
{
    internal static class ToggleSwitchAppearance
    {
        // Opt-in template adjustment shared by all application switches
        public static readonly DependencyProperty KeepRoundOnPressProperty = DependencyProperty.RegisterAttached(
            "KeepRoundOnPress", typeof(bool), typeof(ToggleSwitchAppearance), new PropertyMetadata(false, Changed));

        /// <summary>Reads whether the switch retains a round knob when pressed</summary>
        /// <param name="target">Switch being styled</param><returns>Whether the adjustment is enabled</returns>
        public static bool GetKeepRoundOnPress(DependencyObject target) => (bool)target.GetValue(KeepRoundOnPressProperty);

        /// <summary>Enables the shared switch template adjustment</summary>
        /// <param name="target">Switch being styled</param><param name="value">Whether to retain round knobs</param>
        public static void SetKeepRoundOnPress(DependencyObject target, bool value) => target.SetValue(KeepRoundOnPressProperty, value);

        /// <summary>Applies the adjustment after the library template becomes available</summary>
        /// <param name="target">Styled switch</param><param name="args">Attached property change</param>
        private static void Changed(DependencyObject target, DependencyPropertyChangedEventArgs args)
        {
            if (!(target is ToggleSwitch control)) return;
            control.Loaded -= Loaded;
            if ((bool)args.NewValue) control.Loaded += Loaded;
            if (control.IsLoaded) Apply(control);
        }

        /// <summary>Updates newly loaded template parts without replacing the control style</summary>
        /// <param name="sender">Loaded switch</param><param name="args">Load notification</param>
        private static void Loaded(object sender, RoutedEventArgs args) => Apply((ToggleSwitch)sender);

        /// <summary>Overrides only pressed knob stretching and its compensating offset</summary>
        /// <param name="control">Switch whose template is ready</param>
        private static void Apply(ToggleSwitch control)
        {
            foreach (string name in new[] { "ToggleEllipse", "ActiveToggleEllipse" })
            {
                if (!(control.Template?.FindName(name, control) is FrameworkElement knob)) continue;
                if (GetKeepRoundOnPress(control))
                {
                    knob.SetBinding(FrameworkElement.WidthProperty, new Binding(nameof(FrameworkElement.Height)) { Source = knob });
                    knob.SetValue(UIElement.RenderTransformProperty, knob.RenderTransform);
                }
                else
                {
                    BindingOperations.ClearBinding(knob, FrameworkElement.WidthProperty);
                    knob.ClearValue(UIElement.RenderTransformProperty);
                }
            }
        }
    }
}
