using System.Windows;

namespace Citadel.Setting.Components;

/// <summary>
/// Optional chrome for the shared ComboBox style. A consumer that shows the
/// selected value in a narrow cell can hide the dropdown chevron and reclaim
/// the space the shared template reserves for it, without copying the shared
/// template into its own screen.
/// </summary>
public static class SettingComboBoxChrome
{
    public static readonly DependencyProperty ShowChevronProperty =
        DependencyProperty.RegisterAttached(
            "ShowChevron",
            typeof(bool),
            typeof(SettingComboBoxChrome),
            new FrameworkPropertyMetadata(true));

    public static bool GetShowChevron(DependencyObject obj)
        => (bool)obj.GetValue(ShowChevronProperty);

    public static void SetShowChevron(DependencyObject obj, bool value)
        => obj.SetValue(ShowChevronProperty, value);
}
