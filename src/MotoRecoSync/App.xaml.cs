using System.Windows;

namespace MotoRecoSync;

/// <summary>
/// Command line (for development and for the Windows start-up entry):
///   --server &lt;url&gt;      another server (default https://motoreco.jp; plain http only for 127.0.0.1)
///   --dev-login &lt;name&gt;  the local dev login of a test server (instead of Google)
///   --autostart         sync as soon as the window is up (the Windows start-up entry uses it)
/// </summary>
public partial class App : Application
{
    public const string DefaultServer = "https://motoreco.jp";

    public static string Server { get; private set; } = DefaultServer;
    public static string? DevLogin { get; private set; }
    public static bool AutoSync { get; private set; }

    private Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var a = e.Args;
        for (int i = 0; i < a.Length; i++)
        {
            switch (a[i])
            {
                case "--server" when i + 1 < a.Length: Server = a[++i]; break;
                case "--dev-login" when i + 1 < a.Length: DevLogin = a[++i]; break;
                case "--autostart": AutoSync = true; break;
            }
        }

        // one window per server and Windows user (two at once would fight over the same folder)
        _single = new Mutex(true, "MotoRecoSync-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Server)))[..12], out bool first);
        if (!first)
        {
            MessageBox.Show("MotoRecoSync はすでに起動しています。", "MotoRecoSync", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        MainWindow w;
        try
        {
            w = new MainWindow();
        }
        catch (ArgumentException ex)
        {
            MessageBox.Show("サーバーの指定が正しくありません。\n" + ex.Message, "MotoRecoSync", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }
        MainWindow = w;
        w.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _single?.Dispose();
        base.OnExit(e);
    }
}
