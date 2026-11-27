using FocusApp.Contracts;

namespace FocusApp.Desktop.Services.Cloud;

public sealed partial class FocusUploadCoordinator
{
    private Task? windowSync;
    private bool websitePending;
    private int focusRequests;
    private int websiteRequests;
    private SyncSections NetworkSections =>
        (Volatile.Read(ref focusRequests) > 0 ? SyncSections.Focus : SyncSections.None) |
        (Volatile.Read(ref websiteRequests) > 0 ? SyncSections.Websites : SyncSections.None);

    internal Task SyncPendingOnOpenAsync()
    {
        lock (requestGate)
            return windowSync is { IsCompleted: false } ? windowSync : windowSync = SyncPendingAsync();
    }

    private async Task SyncPendingAsync()
    {
        var version = generation;
        await Task.Yield();
        if (disposed || deferLocalSignOut || version != generation || !service.IsConnected) return;
        // Per-section locks reuse work already in progress, without queuing
        // another full synchronization behind it.
        await Task.WhenAll(
            TickSectionAsync(SyncSections.Focus, SyncSections.Focus, waitForTurn: false,
                manual: true, expectedGeneration: version, pendingOnly: true),
            accountClient is null ? Task.CompletedTask :
                TickSectionAsync(SyncSections.Websites, SyncSections.None, waitForTurn: false,
                    manual: true, expectedGeneration: version, pullWebsites: true, forceWebsites: true, pendingOnly: true));
    }

    private async Task<bool> HasPendingLocalChangesAsync(SyncSections section, CloudSyncBinding bound, int version, CancellationToken token)
    {
        if (section == SyncSections.Focus)
        {
            var local = await service.FocusSyncRequestAsync<CloudSyncBindingCommand, CloudSyncStatus>(
                FocusSyncIpc.Status, new(bound.BindingId), token);
            if (version != generation) return false;
            snapshot = local;
            // An empty outbox cannot confirm a never-initialized cloud download.
            if (local.Pending == 0 && local.Blocked == 0 && local.DeferredDeletes == 0 && !local.HasMoreChanges)
            {
                var cursor = await service.FocusSyncRequestAsync<CloudSyncBindingCommand, CloudSyncCursor>(
                    FocusSyncIpc.Cursor, new(bound.BindingId), token);
                if (version != generation) return false;
                if (cursor.Cursor is not null && recordDisplayError is null) recordServerConfirmed = true;
            }
            return local.Pending > 0;
        }
        var delta = await service.FocusSyncRequestAsync<ReadWebsiteDelta, WebsiteDeltaState>(WebsiteSyncIpc.ReadDelta,
            new(UploadThroughUtc: DateTimeOffset.MinValue, ExpectedAccountSession: service.AccountSession), token);
        if (version != generation) return false;
        websitePending = delta.BatchStartedAtUtc is not null || delta.Edits.Count > 0;
        if (delta.HasConflicts) websiteDisplayError ??= DescribeSyncCode("网站配置同步", "website_rules_changed");
        else if (!websitePending && delta.IsInitialized && websiteDisplayError is null) websiteServerConfirmed = true;
        return websitePending;
    }

    private void CancelScheduledSection(SyncSections section, int? confirmedEdits = null)
    {
        lock (requestGate)
        {
            if (confirmedEdits is not null && confirmedEdits != Volatile.Read(ref websiteEdits)) return;
            if (section == SyncSections.Focus) { focusDue = null; focusScheduleEpoch++; }
            else
            {
                websitesDue = null;
                websiteScheduleEpoch++;
                websitePullRequested = websiteUploadForced = false;
            }
            retryRequested &= ~section;
            SignalScheduleChanged();
        }
    }

    private void SyncRequestChanged(SyncSections sections, bool started)
    {
        var delta = started ? 1 : -1;
        if (sections.HasFlag(SyncSections.Focus)) Interlocked.Add(ref focusRequests, delta);
        if (sections.HasFlag(SyncSections.Websites)) Interlocked.Add(ref websiteRequests, delta);
        Changed();
    }

    private async Task<T> TrackRequestAsync<T>(SyncSections section, Func<Task<T>> request)
    {
        // Interface-only transports have no HTTP activity event.
        SyncRequestChanged(section, true);
        try { return await request(); }
        finally { SyncRequestChanged(section, false); }
    }
}
