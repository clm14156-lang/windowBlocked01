using FocusApp.Core;

namespace FocusApp.Service;

public sealed partial class ServiceStateCoordinator
{
    private bool applicationExitPrepared;

    internal async Task<bool> PrepareApplicationExitAsync(CancellationToken token)
    {
        await EnsureInitializedAsync(token);
        await accountRequests.WaitAsync(token);
        try
        {
            await _mutationGate.WaitAsync(token);
            try
            {
                var state = await _store.LoadAsync(token);
                if (_focusRuntimeStatus is { IsForcedMode: true, SessionId: not null, State: not Contracts.FocusRuntimeState.Idle } ||
                    state.FocusSessions.Any(session => session.IsForcedMode && IsActiveSession(session)) ||
                    guestStore is IAccountFocusRecoveryStore recovery && await recovery.HasPendingFocusRecoveryAsync(token))
                    return false;
                applicationExitPrepared = true;
                return true;
            }
            finally { _mutationGate.Release(); }
        }
        finally { accountRequests.Release(); }
    }

    internal async Task CancelApplicationExitAsync()
    {
        await _mutationGate.WaitAsync();
        try { applicationExitPrepared = false; }
        finally { _mutationGate.Release(); }
    }
}
