using System.Net;
using System.Net.Http;

namespace FocusApp.Desktop.Services.Cloud;

internal sealed class CloudRetryBackoff(TimeSpan initialDelay, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly object gate = new();
    private int step;
    private long? started;
    private TimeSpan delay;

    internal TimeSpan Remaining
    {
        get
        {
            lock (gate)
                return started is { } timestamp
                    ? TimeSpan.FromTicks(Math.Max(0, (delay - clock.GetElapsedTime(timestamp)).Ticks))
                    : TimeSpan.Zero;
        }
    }

    internal TimeSpan ScheduleFailure(bool endpointUnavailable)
    {
        // Missing endpoints will not recover through rapid retries. Keep a slow
        // check so a server upgrade can restore synchronization without a restart.
        lock (gate)
        {
            var seconds = endpointUnavailable ? 1800 : Math.Min(300, initialDelay.TotalSeconds * (1 << step));
            step = Math.Min(6, step + 1);
            delay = TimeSpan.FromSeconds(seconds * (0.8 + Random.Shared.NextDouble() * 0.4));
            started = clock.GetTimestamp();
            return delay;
        }
    }

    internal void Reset()
    {
        lock (gate)
        {
            step = 0;
            started = null;
            delay = TimeSpan.Zero;
        }
    }

    internal static bool IsEndpointUnavailable(Exception error) => error switch
    {
        CloudApiException api => IsUnavailableStatus(api.StatusCode),
        HttpRequestException http => IsUnavailableStatus(http.StatusCode),
        _ => false
    };

    private static bool IsUnavailableStatus(HttpStatusCode? status) => status is
        HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented;
}
