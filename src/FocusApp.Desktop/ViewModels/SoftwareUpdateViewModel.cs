using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.CompilerServices;
using FocusApp.Contracts.Updates;
using FocusApp.Desktop.Services;

namespace FocusApp.Desktop.ViewModels;

public sealed class SoftwareUpdateViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Func<bool> installationBlocked;
    private readonly Func<(IUpdateSource? Source, string PublicKey)> sourceFactory;
    private readonly ISoftwareUpdateInstaller installer;
    private readonly IReadOnlyDictionary<string, string> installedRoots;
    private readonly string cacheRoot;
    private readonly Version currentVersion;
    private UpdatePreparation? preparation;
    private SignedUpdate? available;
    private PreparedUpdate? prepared;
    private IDisposable? ownedSource;
    private readonly CancellationTokenSource lifetime = new();
    private readonly object progressGate = new();
    private int preparationGeneration;
    private bool busy;
    private readonly SoftwareUpdateStateStore stateStore;
    private readonly TimeProvider clock;
    private int startupCheckStarted;
    private bool downloading;
    private UpdateProgress? downloadProgress;
    public static readonly TimeSpan CheckInterval = TimeSpan.FromDays(7);
    public DateTimeOffset? LastSuccessfulCheckUtc { get; private set; }
    private bool installationStarted;
    private string title = "软件更新";
    private string description = "暂无可用更新";

    public SoftwareUpdateViewModel(Func<bool>? installationBlocked = null,
        Func<(IUpdateSource? Source, string PublicKey)>? sourceFactory = null,
        ISoftwareUpdateInstaller? installer = null, IReadOnlyDictionary<string, string>? installedRoots = null,
        string? cacheRoot = null, Version? currentVersion = null, TimeProvider? clock = null)
    {
        this.installationBlocked = installationBlocked ?? (() => false);
        this.sourceFactory = sourceFactory ?? UpdateConfiguration.CreateSource;
        this.installer = installer ?? new SoftwareUpdateInstaller();
        this.installedRoots = installedRoots ?? new Dictionary<string, string>
        {
            ["client"] = AppContext.BaseDirectory,
            ["service"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FocusApp Service")
        };
        this.cacheRoot = cacheRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FocusApp", "Updates");
        this.currentVersion = currentVersion ?? ReadCurrentVersion();
        this.clock = clock ?? TimeProvider.System;
        stateStore = new SoftwareUpdateStateStore(this.cacheRoot);
        ActionCommand = new AsyncCommand(ActAsync, () => HasUpdate && !busy && !installationStarted);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public AsyncCommand ActionCommand { get; }
    public string Title => title;
    public string Description => description;
    public bool IsBusy => busy;
    public bool HasUpdate => available is not null;
    public string ReleaseNotes => available?.Manifest.Notes ?? "";
    public bool HasReleaseNotes => ReleaseNotes.Length > 0;
    public bool IsDownloading => downloading;
    public bool IsProgressIndeterminate => downloadProgress?.TotalDownloadBytes is null;
    public double DownloadPercent => downloadProgress?.TotalDownloadBytes is { } total
        ? total == 0 ? 100 : Math.Clamp(downloadProgress.DownloadedBytes * 100d / total, 0, 100) : 0;
    public string ActionText => installationStarted ? "正在安装" : busy ? "请稍候" : prepared is not null ? "安装更新" : "下载更新";

    // One startup invocation; no runtime polling or UI-triggered check.
    public async Task InitializeOnStartupAsync()
    {
        if (Interlocked.Exchange(ref startupCheckStarted, 1) != 0 || lifetime.IsCancellationRequested) return;
        SetBusy(true);
        try
        {
            var config = await Task.Run(sourceFactory, lifetime.Token);
            if (lifetime.IsCancellationRequested) { (config.Source as IDisposable)?.Dispose(); return; }
            ownedSource = config.Source as IDisposable;
            if (config.Source is null || string.IsNullOrWhiteSpace(config.PublicKey)) return;
            preparation = new(config.Source, config.PublicKey);
            var sourceName = config.Source switch
            {
                LocalUpdateSource local => local.Identity,
                PresignedUpdateSource presigned => presigned.Identity,
                HttpUpdateSource http => http.Identity,
                _ => config.Source.GetType().FullName ?? config.Source.GetType().Name
            };
            var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceName + "\n" + config.PublicKey)));
            var now = clock.GetUtcNow().ToUniversalTime();
            SoftwareUpdateState? state = null;
            try
            {
                var restored = await Task.Run(async () =>
                {
                    var saved = await stateStore.ReadAsync(lifetime.Token);
                    if (saved is null || saved.SourceIdentity != identity || saved.LastSuccessfulCheckUtc > now)
                        return (State: (SoftwareUpdateState?)null, Offer: (SignedUpdate?)null);
                    SignedUpdate? cached = null;
                    if (saved.ManifestBytes is { } bytes && saved.SignatureBytes is { } signature)
                    {
                        var manifest = UpdateSecurity.Verify(bytes, signature, config.PublicKey);
                        if (UpdateSecurity.ParseVersion(manifest.Version) > currentVersion) cached = new(manifest, bytes, signature);
                    }
                    return (State: saved, Offer: cached);
                }, lifetime.Token);
                state = restored.State;
                LastSuccessfulCheckUtc = state?.LastSuccessfulCheckUtc;
                SetOffer(restored.Offer);
            }
            catch (Exception error) when (!lifetime.IsCancellationRequested)
            { DesktopDiagnostics.RecordException("SoftwareUpdate.Restore", error); }
            if (state is not null && now - state.LastSuccessfulCheckUtc < CheckInterval) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var offer = await Task.Run(() => preparation.CheckAsync(currentVersion, timeout.Token), timeout.Token);
            SetOffer(offer);
            var checkedAt = clock.GetUtcNow().ToUniversalTime();
            await Task.Run(() => stateStore.WriteAsync(new(1, identity, checkedAt, offer?.ManifestBytes, offer?.SignatureBytes), lifetime.Token), lifetime.Token);
            LastSuccessfulCheckUtc = checkedAt;
        }
        catch (Exception error)
        {
            // Keep the last verified offer on a failed due check. Next launch
            // retries because no successful-check timestamp has been written.
            if (!lifetime.IsCancellationRequested) DesktopDiagnostics.RecordException("SoftwareUpdate.Startup", error);
        }
        finally { SetBusy(false); }
    }

    private void SetOffer(SignedUpdate? offer)
    {
        available = offer;
        Changed(nameof(HasUpdate)); Changed(nameof(ReleaseNotes)); Changed(nameof(HasReleaseNotes));
        SetText(offer is null ? "软件更新" : $"发现新版本 v{offer.Manifest.Version}", offer is null ? "暂无可用更新" : "可下载并准备更新");
        Changed(nameof(ActionText)); ActionCommand.NotifyCanExecuteChanged();
    }

    public async Task ActAsync()
    {
        if (busy || installationStarted || lifetime.IsCancellationRequested) return;
        if (available is null || preparation is null) return;
        SetBusy(true);
        try
        {
            if (prepared is null)
            {
                downloading = true; downloadProgress = null; NotifyProgress();
                SetText($"正在准备 v{available.Manifest.Version}", "正在比较文件并计算下载大小…");
                var generation = Interlocked.Increment(ref preparationGeneration);
                var progress = new Progress<UpdateProgress>(value =>
                {
                    lock (progressGate)
                    {
                        if (generation == preparationGeneration && busy && downloading && prepared is null)
                        {
                            downloadProgress = value; NotifyProgress();
                            SetText(title, value.TotalDownloadBytes is { } total
                                ? $"下载 {DownloadPercent:0.0}% · {FormatBytes(value.DownloadedBytes)} / {FormatBytes(total)} · 文件 {value.CompletedFiles}/{value.TotalFiles}"
                                : "正在比较文件并计算下载大小…");
                        }
                    }
                });
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromHours(1));
                var result = await Task.Run(() => preparation.PrepareAsync(available, installedRoots, cacheRoot,
                    installer.RequiresFullInstaller, progress, timeout.Token));
                lock (progressGate)
                {
                    prepared = result;
                    SetText("更新已准备好", installationBlocked() ? "请在专注结束后点击安装更新" : "点击安装更新，程序将保存并重新启动");
                }
                return;
            }
            if (installationBlocked()) { SetText("更新已准备好", "请在专注结束后点击安装更新"); return; }
            await installer.StartAsync(prepared);
            installationStarted = true;
            SetText("更新安装已启动", "请完成系统授权；程序会保存状态后退出");
        }
        catch (Exception error) { ShowError(error); }
        finally { downloading = false; NotifyProgress(); SetBusy(false); }
    }

    private void NotifyProgress()
    {
        Changed(nameof(IsDownloading)); Changed(nameof(IsProgressIndeterminate)); Changed(nameof(DownloadPercent));
    }
    private static string FormatBytes(long value) => value >= 1048576 ? $"{value / 1048576d:0.00} MiB" : value >= 1024 ? $"{value / 1024d:0.00} KiB" : $"{value} B";

    private void ShowError(Exception error)
    {
        DesktopDiagnostics.RecordException("SoftwareUpdate", error);
        lock (progressGate)
        {
            Interlocked.Increment(ref preparationGeneration);
            SetText("更新未完成", error is System.ComponentModel.Win32Exception { NativeErrorCode: 1223 }
                ? "已取消安装，可稍后重试" : error is InvalidOperationException ? error.Message : "检查、下载或校验失败，请重试");
        }
    }
    private void SetText(string heading, string detail)
    {
        title = heading; description = detail;
        Changed(nameof(Title)); Changed(nameof(Description));
    }
    private void SetBusy(bool value)
    {
        busy = value;
        Changed(nameof(IsBusy)); Changed(nameof(ActionText));
        ActionCommand.NotifyCanExecuteChanged();
    }
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    public void Dispose()
    {
        lifetime.Cancel();
        Interlocked.Increment(ref preparationGeneration);
        ownedSource?.Dispose();
        ownedSource = null;
    }
    private static Version ReadCurrentVersion()
    {
        var marker = Path.Combine(AppContext.BaseDirectory, "FocusTime.ReleaseVersion.txt");
        var value = File.Exists(marker) ? File.ReadAllText(marker).Trim() : typeof(SoftwareUpdateViewModel).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "1.0.0";
        return UpdateSecurity.ParseVersion(value);
    }
}
