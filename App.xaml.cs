using System;
using System.Windows;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Application = System.Windows.Application;

namespace TouchLock;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        ApplySystemTheme();
        SystemEvents.UserPreferenceChanged += (_, args) =>
        {
            if (args.Category == UserPreferenceCategory.General)
                Dispatcher.BeginInvoke(ApplySystemTheme);
        };
        base.OnStartup(e);
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Logger.Log("UNHANDLED: " + args.ExceptionObject);
    }

    public static void ApplySystemTheme()
    {
        var system = ApplicationThemeManager.GetSystemTheme();
        var theme = system is SystemTheme.Dark or SystemTheme.Glow
            or SystemTheme.CapturedMotion or SystemTheme.HCBlack
            or SystemTheme.HC1 or SystemTheme.HC2
            ? ApplicationTheme.Dark : ApplicationTheme.Light;
        ApplyTheme(theme);
    }

    public static void ApplyTheme(ApplicationTheme theme) =>
        ApplicationThemeManager.Apply(theme, WindowBackdropType.Mica, true);
}
