namespace Haa.Wpf.ViewModels;

[Flags]
public enum UiPreferenceChangeScope
{
    None = 0,
    Appearance = 1 << 0,
    Title = 1 << 1,
    Tray = 1 << 2,
    Sleep = 1 << 3,
    TaskQueueUi = 1 << 4,
    LogDisplay = 1 << 5,
    Toast = 1 << 6,
    All = Appearance | Title | Tray | Sleep | TaskQueueUi | LogDisplay | Toast,
}
