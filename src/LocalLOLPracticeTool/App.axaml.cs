using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace LocalLOLPracticeTool;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // A command-line run goes straight to the training ground (that is how the verification shots work);
            // a plain double-click starts at the pick screen, the way the client does.
            // Double-clicking the program goes straight into the training ground, which is what it is for. The pick
            // screens are parked until they can be built from the client own layout data rather than approximated.
            desktop.MainWindow = new PracticeWindow();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
