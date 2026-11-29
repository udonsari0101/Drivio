using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Drivio.Desktop;

internal sealed partial class App(DesktopOptions options) : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // The emphasis weight of headings, the current tab and the current step (Theme.axaml); the main window makes it
        // Bold for a language whose script has no 600 weight in its fallback face.
        Resources["HeadingWeight"] = Avalonia.Media.FontWeight.SemiBold;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow(options);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
