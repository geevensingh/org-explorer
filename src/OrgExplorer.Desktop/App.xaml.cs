using System.Windows;

namespace OrgExplorer.Desktop;

public partial class App : Application
{
    private static int altAccessKeyConfigured;

    static App() => RequireAltForAccessKeys();

    internal static void RequireAltForAccessKeys()
    {
        if (Interlocked.Exchange(ref altAccessKeyConfigured, 1) == 0)
            CoreCompatibilityPreferences.IsAltKeyRequiredInAccessKeyDefaultScope = true;
    }
}
