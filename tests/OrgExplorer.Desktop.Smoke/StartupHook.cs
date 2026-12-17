// The runtime requires this global type for DOTNET_STARTUP_HOOKS.
internal static class StartupHook
{
    public static void Initialize()
    {
        // Let Main configure WPF compatibility first; Send runs before Application's queued Startup.
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Send,
            new Action(OrgExplorer.Desktop.Smoke.Program.ObserveFirstPlacementFrame));
    }
}
