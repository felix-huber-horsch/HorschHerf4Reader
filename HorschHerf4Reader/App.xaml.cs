using System.Windows;

namespace HorschHerf4Reader;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        Theme.Initialize();   // before the main window is created, so it starts in the right theme
        base.OnStartup(e);
    }
}
