using Microsoft.UI.Xaml;

namespace FamilySafeTransfer.Desktop;

public partial class App : Microsoft.UI.Xaml.Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
#if FST_FAST_COPY_UI_LAB
        // The acceptance window never instantiates MainWindow or its USB discovery service.
        string[] labArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
        bool selfTestTree = labArgs.SequenceEqual(["--self-test-tree-name-choices"]);
        _window = selfTestTree || labArgs.SequenceEqual(["--tree-name-choices"])
            ? new FastTreeNameAcceptanceWindow(selfTestTree)
            : new FastCopyAcceptanceWindow(labArgs.SequenceEqual(["--self-test-fast-copy"]));
        _window.AppWindow.Show(activateWindow: false);
#else
#if !FST_G3_REPORT_LAB && !FST_FAST_COPY_MAIN_WINDOW_LAB && !FST_G2_LIVE_RECOVERY_LAB
        if (!Environment.GetCommandLineArgs().Skip(1).Any(argument =>
            argument.StartsWith("--layout-acceptance=", StringComparison.Ordinal)
            || argument.StartsWith("--recovery-ui-synthetic=", StringComparison.Ordinal)))
            ReadLocalPreference();
#endif
        _window = new MainWindow();
#if FST_G3_REPORT_LAB || FST_FAST_COPY_MAIN_WINDOW_LAB
        // The fixture is started by a non-interactive test worker; it needs its own presentation surface to render.
        _window.AppWindow.Show(activateWindow: false);
#endif
#endif
        _window.Activate();
    }
}
