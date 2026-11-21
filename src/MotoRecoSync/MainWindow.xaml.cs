using System.Diagnostics;
using System.Reflection;
using System.Windows;
using MotoRecoSync.Core;

namespace MotoRecoSync;

public sealed record DayRow(string Day, string Source, int Dat, int Phone, long Bytes)
{
    public string SizeText => Bytes >= 1_000_000_000 ? $"{Bytes / 1e9:F1} GB" : $"{Bytes / 1e6:F1} MB";
}

public partial class MainWindow : Window
{
    private readonly string _dataDir = AppSettings.DataDir();
    private readonly AppSettings _settings;
    private readonly DpapiTokenStore _tokens;
    private readonly ApiClient _api;
    private string? _token;
    private CancellationTokenSource? _cts;
    private bool _busy;
    private string? _updateUrl;
    private bool _loading = true;

    public MainWindow()
    {
        InitializeComponent();
        var server = new Uri(App.Server);
        _tokens = new DpapiTokenStore(_dataDir, server.GetLeftPart(UriPartial.Authority));
        _token = _tokens.Load();
        _api = new ApiClient(server, () => _token);
        _settings = AppSettings.Load(_dataDir);
        var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 1, 0);
        VersionText.Text = $"MotoRecoSync {v.Major}.{v.Minor}.{v.Build}" + (App.Server == App.DefaultServer ? "" : $"  ・  {App.Server}");
        Title = "MotoRecoSync" + (App.Server == App.DefaultServer ? "" : "（テスト用サーバー）");

        AutostartBox.IsChecked = Autostart.IsOn();
        AutostartBox.IsEnabled = App.Server == App.DefaultServer; // the start-up entry always means the real server
        _loading = false;

        RefreshAll();
        Loaded += async (_, _) =>
        {
            _ = CheckUpdateAsync(v);
            if (App.AutoSync && _token is null && App.DevLogin is not null) await LoginAsync(); // test servers only
            if (App.AutoSync && _token is not null) await RunSyncAsync();
        };
        Closing += (_, e) =>
        {
            if (_busy && MessageBox.Show(this, "同期の途中です。中止して閉じますか？\n（取り込み済みのファイルはそのまま残り、次回は続きから取り込みます）", "MotoRecoSync", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _cts?.Cancel();
        };
    }

    private string SaveDir => string.IsNullOrWhiteSpace(_settings.SaveDir) ? AppSettings.DefaultSaveDir() : _settings.SaveDir!;

    // ---- screen ----

    private void RefreshAll()
    {
        bool loggedIn = _token is not null;
        AccountText.Text = loggedIn
            ? (string.IsNullOrEmpty(_settings.UserName) ? "ログイン中" : $"ログイン中：{_settings.UserName}")
            : "ログインしていません。ログインすると、motoreco.jp にある自分の走行を取り込めます。";
        LoginButton.Visibility = loggedIn ? Visibility.Collapsed : Visibility.Visible;
        LogoutButton.Visibility = loggedIn ? Visibility.Visible : Visibility.Collapsed;
        LoginButton.IsEnabled = !_busy;
        LogoutButton.IsEnabled = !_busy;
        SyncButton.IsEnabled = loggedIn && !_busy;
        ChangeFolderButton.IsEnabled = !_busy;
        FolderText.Text = SaveDir;
        RefreshDays();
    }

    private void RefreshDays()
    {
        try
        {
            var st = SyncState.Load(SaveDir);
            DaysList.ItemsSource = st.Days().Select(d => new DayRow(d.Day, d.Source, d.Dat, d.Phone, d.Bytes)).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            DaysList.ItemsSource = null;
        }
    }

    private void ShowProblems(IEnumerable<string> lines)
    {
        var list = lines.ToList();
        ProblemBox.Text = string.Join(Environment.NewLine, list);
        ProblemBox.Visibility = list.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---- login / logout ----

    private async void Login_Click(object sender, RoutedEventArgs e) => await LoginAsync();

    private async Task LoginAsync()
    {
        if (_busy) return;
        SetBusy(true, cancellable: true);
        ShowProblems(Array.Empty<string>());
        _cts = new CancellationTokenSource();
        ProgressText.Text = "ブラウザが開きます。ログインしたら、このアプリに戻ってください…";
        CurrentText.Text = "";
        try
        {
            var r = await LoginFlow.RunAsync(_api, OpenBrowserAsync, $"MotoRecoSync（{Environment.MachineName}）", App.DevLogin, _cts.Token);
            _tokens.Save(r.Token);
            _token = r.Token;
            _settings.UserName = r.UserName;
            _settings.Save(_dataDir);
            ProgressText.Text = "ログインできました。";
        }
        catch (OperationCanceledException)
        {
            ProgressText.Text = "ログインを中止しました。";
        }
        catch (Exception ex) when (ex is ApiException or InvalidDataException or IOException or HttpRequestException)
        {
            ProgressText.Text = "ログインできませんでした。";
            ShowProblems(new[] { ex.Message });
        }
        finally
        {
            SetBusy(false);
            RefreshAll();
        }
    }

    private static async Task OpenBrowserAsync(Uri url)
    {
        if (App.DevLogin is not null && url.IsLoopback)
        {
            // the local test server's dev login: no browser is needed, the "browser" is this request
            using var h = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            var r = await h.GetAsync(url);
            if (r.Headers.Location is { } back) await h.GetAsync(back);
            return;
        }
        Process.Start(new ProcessStartInfo(url.ToString()) { UseShellExecute = true });
    }

    private async void Logout_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _token is null) return;
        if (MessageBox.Show(this, "ログアウトします。取り込み済みのファイルはそのまま残ります。", "MotoRecoSync", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        string? note = null;
        try
        {
            await _api.RevokeAsync(_token, CancellationToken.None);
        }
        catch (ApiException)
        {
            note = "サーバーに接続できなかったため、サーバー側のログインは残っています。motoreco.jp の「アプリのトークン」から取り消せます。";
        }
        _tokens.Clear();
        _token = null;
        _settings.UserName = null;
        _settings.Save(_dataDir);
        ProgressText.Text = "ログアウトしました。";
        ShowProblems(note is null ? Array.Empty<string>() : new[] { note });
        RefreshAll();
    }

    // ---- folder ----

    private void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "取り込み先のフォルダーを選んでください", InitialDirectory = Directory.Exists(SaveDir) ? SaveDir : null };
        if (dlg.ShowDialog(this) != true) return;
        _settings.SaveDir = dlg.FolderName;
        _settings.Save(_dataDir);
        RefreshAll();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(SaveDir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{SaveDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "フォルダーを開けませんでした。\n" + ex.Message, "MotoRecoSync", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---- sync ----

    private async void Sync_Click(object sender, RoutedEventArgs e) => await RunSyncAsync();

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void SetBusy(bool busy, bool cancellable = false)
    {
        _busy = busy;
        CancelButton.Visibility = busy && cancellable ? Visibility.Visible : Visibility.Collapsed;
        SyncButton.IsEnabled = !busy && _token is not null;
        LoginButton.IsEnabled = !busy;
        LogoutButton.IsEnabled = !busy;
        ChangeFolderButton.IsEnabled = !busy;
        if (!busy) Bar.Visibility = Visibility.Collapsed;
    }

    private async Task RunSyncAsync()
    {
        if (_busy || _token is null) return;
        SetBusy(true, cancellable: true);
        ShowProblems(Array.Empty<string>());
        Bar.Visibility = Visibility.Visible;
        Bar.IsIndeterminate = true;
        _cts = new CancellationTokenSource();
        var progress = new Progress<SyncProgress>(p =>
        {
            if (p.Total > 0)
            {
                Bar.IsIndeterminate = false;
                Bar.Value = p.BytesTotal > 0 ? Math.Min(100.0, 100.0 * p.BytesDone / p.BytesTotal) : 100.0 * p.Done / p.Total;
                ProgressText.Text = $"{p.Done} / {p.Total} 本　・　{p.BytesDone / 1e6:F1} / {p.BytesTotal / 1e6:F1} MB";
            }
            else
            {
                ProgressText.Text = p.Message;
            }
            CurrentText.Text = p.Total > 0 ? p.Message : "";
        });
        try
        {
            Directory.CreateDirectory(SaveDir);
            var res = await Task.Run(() => new Syncer(_api, SaveDir).RunAsync(progress, _cts.Token));
            CurrentText.Text = "";
            ProgressText.Text = res.DatWritten + res.PackagesWritten + res.DatSame + res.PackagesSame == 0 && res.Ok
                ? "新しい走行はありません。"
                : $"完了：Pico の記録 {res.DatWritten} 本、スマホの走行 {res.PackagesWritten} 本を保存しました（{res.BytesDownloaded / 1e6:F1} MB）" + (res.Ok ? "。" : $"。うまくいかなかったもの {res.Failed.Count} 件");
            if (!res.Ok) ShowProblems(res.Failed.Prepend("次に「今すぐ同期」を押すと、うまくいかなかったものをもう一度試します。").Take(60));
        }
        catch (AuthExpiredException)
        {
            _tokens.Clear();
            _token = null;
            ProgressText.Text = "ログインの有効期限が切れたか、取り消されました。もう一度ログインしてください。";
            CurrentText.Text = "";
        }
        catch (OperationCanceledException)
        {
            ProgressText.Text = "中止しました。取り込み済みのものは残っています。次回は続きから取り込みます。";
            CurrentText.Text = "";
        }
        catch (Exception ex) when (ex is ApiException or IOException or UnauthorizedAccessException or HttpRequestException or InvalidDataException)
        {
            ProgressText.Text = "同期できませんでした。";
            CurrentText.Text = "";
            ShowProblems(new[] { Describe(ex) });
        }
        finally
        {
            SetBusy(false);
            RefreshAll();
        }
    }

    private static string Describe(Exception ex) => ex switch
    {
        RateLimitedException => "サーバーが混み合っています。1 分ほど待ってから、もう一度「今すぐ同期」を押してください（取り込み済みのものは残り、続きから取り込みます）。",
        ApiException { Status: 0 } => "サーバーに接続できませんでした。インターネットの接続を確かめてください。",
        HttpRequestException => "サーバーに接続できませんでした。インターネットの接続を確かめてください。",
        UnauthorizedAccessException => "保存先のフォルダーに書き込めません。別のフォルダーを選んでください。\n" + ex.Message,
        _ => ex.Message,
    };

    // ---- settings ----

    private void Autostart_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            Autostart.Set(AutostartBox.IsChecked == true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            _loading = true;
            AutostartBox.IsChecked = Autostart.IsOn();
            _loading = false;
            MessageBox.Show(this, "設定を変えられませんでした。\n" + ex.Message, "MotoRecoSync", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---- update notice ----

    private async Task CheckUpdateAsync(Version current)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var n = await UpdateCheck.CheckAsync(current, http, UpdateCheck.LatestUrl, CancellationToken.None);
        if (n is null) return;
        _updateUrl = n.Url;
        UpdateText.Text = $"新しい版 {n.Version} が出ています。";
        UpdateBanner.Visibility = Visibility.Visible;
    }

    private void UpdateLink_Click(object sender, RoutedEventArgs e)
    {
        // the page was checked to be this project's own (UpdateCheck.Parse); the app only opens it, it downloads and runs nothing
        if (_updateUrl is not null) Process.Start(new ProcessStartInfo(_updateUrl) { UseShellExecute = true });
    }
}
