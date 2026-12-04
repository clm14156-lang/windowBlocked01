using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using FocusApp.Contracts.Updates;
using FocusApp.Desktop;
using FocusApp.Desktop.Services;
using FocusApp.Desktop.ViewModels;
using FocusApp.Desktop.Views;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var output = System.IO.Path.GetFullPath(".verify/startup-updates/ui-evidence");
        Directory.CreateDirectory(output);
        var root = System.IO.Path.Combine(output, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var rsa = RSA.Create(3072);
        var data = Encoding.UTF8.GetBytes(new string('x', 1048576));
        File.WriteAllBytes(System.IO.Path.Combine(root, "file.dll"), data);
        var manifest = new UpdateManifest(1, "2.0.0", "win-x64", "1.0.0", "界面测试更新说明", [new("client", "file.dll", data.Length, Convert.ToHexString(SHA256.HashData(data)), "file.dll")], null);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, UpdateFormat.Json);
        File.WriteAllBytes(System.IO.Path.Combine(root, "manifest.json"), bytes);
        File.WriteAllBytes(System.IO.Path.Combine(root, "manifest.sig"), rsa.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
        File.WriteAllText(System.IO.Path.Combine(root, "latest.json"), JsonSerializer.Serialize(new UpdateIndex("2.0.0", "manifest.json", "manifest.sig"), UpdateFormat.Json));
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        foreach (var resource in new[] { "Colors", "Spacing", "Typography", "Strings", "Styles" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri($"/FocusApp.Desktop;component/Resources/{resource}.xaml", UriKind.Relative) });
        var source = new Source(root);
        var installer = new Installer();
        var cache = System.IO.Path.Combine(root, "cache");
        SoftwareUpdateViewModel Updates(Version? version = null, TimeProvider? clock = null, string? cacheOverride = null) => new(sourceFactory: () => (source, rsa.ExportSubjectPublicKeyInfoPem()), installer: installer,
            installedRoots: new Dictionary<string, string>(), cacheRoot: cacheOverride ?? cache, currentVersion: version ?? new(1, 0, 0), clock: clock);
        using var updates = Updates();
        var home = new HomePageViewModel([new("5 分钟", "", true, 5)], focusSession: new FocusSessionViewModel(runTimer: false));
        var model = new MainWindowViewModel([new(NavigationPage.Home, "首页", "")], new(NavigationPage.Account, "账号", ""), home, softwareUpdates: updates);
        var window = new MainWindow(new FocusFloatingPositionStore(System.IO.Path.Combine(root, "position.json")))
            { DataContext = model, ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        try
        {
            window.Show(); Pump();
            var button = (Button)window.FindName("HomeDownloadButton");
            var dot = (Ellipse)window.FindName("HomeUpdateDot");
            var panel = (FrameworkElement)window.FindName("HomeUpdatePoptip");
            Check(button.Visibility == Visibility.Collapsed && button.ActualWidth == 0, "default icon collapsed without space");
            Check(dot.Visibility == Visibility.Collapsed, "no update has no dot");
            Click(button); Pump();
            Check(!panel.IsVisible && source.Checks == 0, "no update click is inert");
            Wait(updates.InitializeOnStartupAsync()); Pump();
            Check(source.Checks == 1 && dot.IsVisible && button.IsVisible, "verified newer offer shows icon and dot");
            Click(button); Pump();
            Check(panel.IsVisible && updates.Title.Contains("2.0.0") && updates.ReleaseNotes == "界面测试更新说明", "offer panel and notes");
            Capture(window, System.IO.Path.Combine(output, "offer.png"));
            Click((Button)window.FindName("HomeUpdateLaterButton")); Pump();
            Check(!panel.IsVisible && updates.HasUpdate, "closing retains state");
            Click(button); Pump();
            Check(panel.IsVisible && source.Checks == 1, "reopening makes no check");
            source.FailPayload = true;
            Wait(updates.ActAsync()); Pump();
            Check(button.IsVisible && updates.HasUpdate && updates.Title == "更新未完成", "download failure retains icon and verified offer");
            source.FailPayload = false;
            source.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var download = updates.ActAsync();
            PumpUntil(() => source.PayloadStarted);
            Pump();
            Check(button.IsVisible && updates.IsDownloading && ((ProgressBar)window.FindName("HomeUpdateProgress")).IsVisible, "download icon and progress visible");
            source.Gate.SetResult();
            PumpUntil(() => updates.DownloadPercent > 0 && updates.DownloadPercent < 100); Pump();
            Check(updates.Description.Contains('%') && updates.Description.Contains("MiB") && updates.DownloadPercent < 100, "live percentage and byte total");
            Capture(window, System.IO.Path.Combine(output, "progress.png"));
            Wait(download); Pump();
            Check(button.IsVisible && updates.ActionText == "安装更新" && !updates.IsDownloading, "ready update keeps icon");
            Capture(window, System.IO.Path.Combine(output, "ready.png"));
            Wait(updates.ActAsync());
            Check(installer.Calls == 1, "existing installer receives prepared update");
            using var restarted = Updates();
            Wait(restarted.InitializeOnStartupAsync());
            Check(restarted.HasUpdate && source.Checks == 1, "new instance restores without request");
            void Show(SoftwareUpdateViewModel value)
            {
                window.DataContext = new MainWindowViewModel([new(NavigationPage.Home, "首页", "")],
                    new(NavigationPage.Account, "账号", ""), home, softwareUpdates: value);
                Pump();
            }
            source.FailCheck = true;
            using var offline = Updates(clock: new FixedClock(DateTimeOffset.UtcNow.AddDays(8)));
            Wait(offline.InitializeOnStartupAsync()); Show(offline);
            Check(button.IsVisible && offline.HasUpdate, "offline due check retains verified cached icon");
            if (!panel.IsVisible) { Click(button); Pump(); }
            Check(panel.IsVisible, "offline cached offer panel opens");
            foreach (var version in new[] { new Version(2, 0, 0), new Version(3, 0, 0) })
            {
                using var upgraded = Updates(version, new FixedClock(DateTimeOffset.UtcNow.AddDays(8)));
                Wait(upgraded.InitializeOnStartupAsync()); Show(upgraded);
                Check(button.Visibility == Visibility.Collapsed && button.ActualWidth == 0 && !panel.IsVisible,
                    $"offline installed {version} filters cache, collapses icon and closes panel");
            }
            using var noCache = Updates(cacheOverride: System.IO.Path.Combine(root, "empty-cache"));
            Wait(noCache.InitializeOnStartupAsync()); Show(noCache);
            Check(button.Visibility == Visibility.Collapsed, "offline without cached offer hides icon");
            source.FailCheck = false;
            using var latest = Updates(new(2, 0, 0), cacheOverride: System.IO.Path.Combine(root, "latest-cache"));
            Wait(latest.InitializeOnStartupAsync()); Show(latest);
            Check(button.Visibility == Visibility.Collapsed && !latest.HasUpdate, "successful latest-version check hides icon");
            var about = new AboutAppModal { DataContext = model.AboutAppModal };
            Check(about.FindName("CheckUpdateButton") is null && typeof(AboutAppModalViewModel).GetProperty("CheckUpdateCommand") is null, "About manual check removed");
            Check(about.FindName("AppVersion") is not null, "About version preserved");
            Console.WriteLine("PASS WPF: collapsed icon; verified offer; download failure; progress; ready; cached/offline/latest/upgraded visibility; panel closure; installer handoff; About.");
            return 0;
        }
        finally { window.Close(); app.Shutdown(); }
    }
    private static void Check(bool value, string name) { if (!value) throw new Exception("FAIL: " + name); Console.WriteLine("PASS " + name); }
    private static void Click(Button button) => typeof(ButtonBase).GetMethod("OnClick", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(button, null);
    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    private static void PumpUntil(Func<bool> done)
    {
        var stop = DateTime.UtcNow.AddSeconds(20);
        while (!done()) { if (DateTime.UtcNow > stop) throw new TimeoutException(); Pump(); Thread.Sleep(10); }
    }
    private static void Wait(Task task) { PumpUntil(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
    private static void Capture(FrameworkElement view, string path)
    {
        var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var stream = File.Create(path); encoder.Save(stream);
    }
    private sealed class Installer : ISoftwareUpdateInstaller
    {
        public bool RequiresFullInstaller => false;
        public int Calls;
        public Task StartAsync(PreparedUpdate update) { Calls++; return Task.CompletedTask; }
    }
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
    private sealed class Source(string root) : IUpdateSource
    {
        private readonly LocalUpdateSource inner = new(root);
        public int Checks;
        public bool FailCheck, FailPayload;
        public volatile bool PayloadStarted;
        public TaskCompletionSource? Gate;
        public Task<UpdateIndex> GetLatestAsync(CancellationToken token) { Checks++; if (FailCheck) throw new IOException("Test offline"); return inner.GetLatestAsync(token); }
        public async Task<Stream> OpenReadAsync(string download, CancellationToken token)
        {
            if (download == "file.dll")
            {
                if (FailPayload) throw new IOException("Test download failure");
                PayloadStarted = true; if (Gate is not null) await Gate.Task.WaitAsync(token);
                return new SlowStream(await File.ReadAllBytesAsync(System.IO.Path.Combine(root, download), token));
            }
            return await inner.OpenReadAsync(download, token);
        }
    }
    private sealed class SlowStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { await Task.Delay(120, token); return await base.ReadAsync(buffer[..Math.Min(buffer.Length, 65536)], token); }
    }
}
