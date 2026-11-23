using FocusApp.Contracts;

namespace FocusApp.Service;

// A connection-owned reservation closes the race between checking forced focus
// and saving/closing the desktop. Disconnecting the owner rolls the reservation back.
internal sealed class ApplicationExitCoordinator
{
    private readonly object registryGate = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly HashSet<ServiceStateCoordinator> coordinators = [];
    private bool preparing, committed;
    private Guid owner, ticket;

    internal bool Register(ServiceStateCoordinator coordinator)
    {
        lock (registryGate)
        {
            if (coordinators.Contains(coordinator)) return !committed;
            if (preparing) return false;
            return coordinators.Add(coordinator);
        }
    }

    internal async Task<ApplicationExitTicket> PrepareAsync(Guid connection, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (preparing)
                return new(owner == connection && !committed, owner == connection ? ticket : Guid.Empty,
                    Environment.ProcessId, "另一个退出请求正在处理。");
            ServiceStateCoordinator[] snapshot;
            lock (registryGate) { preparing = true; snapshot = coordinators.ToArray(); }
            var prepared = new List<ServiceStateCoordinator>();
            try
            {
                foreach (var coordinator in snapshot)
                {
                    if (!await coordinator.PrepareApplicationExitAsync(token))
                        return new(false, Guid.Empty, Environment.ProcessId, "强制专注期间暂无法退出，请在专注结束后重试。");
                    prepared.Add(coordinator);
                }
                owner = connection;
                ticket = Guid.NewGuid();
                return new(true, ticket, Environment.ProcessId);
            }
            finally
            {
                if (owner != connection)
                {
                    foreach (var coordinator in prepared) await coordinator.CancelApplicationExitAsync();
                    lock (registryGate) preparing = false;
                }
            }
        }
        finally { gate.Release(); }
    }

    internal async Task<bool> CommitAsync(Guid connection, Guid expectedTicket)
    {
        await gate.WaitAsync();
        try
        {
            if (!preparing || owner != connection || ticket != expectedTicket || ticket == Guid.Empty) return false;
            lock (registryGate) committed = true;
            return true;
        }
        finally { gate.Release(); }
    }

    internal async Task CancelAsync(Guid connection)
    {
        await gate.WaitAsync();
        try
        {
            if (!preparing || committed || owner != connection) return;
            foreach (var coordinator in coordinators) await coordinator.CancelApplicationExitAsync();
            owner = ticket = Guid.Empty;
            lock (registryGate) preparing = false;
        }
        finally { gate.Release(); }
    }
}
