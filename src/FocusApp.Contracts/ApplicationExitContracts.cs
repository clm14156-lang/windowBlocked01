namespace FocusApp.Contracts;

public static class ApplicationExitIpc
{
    public const string Prepare = "system.exit.prepare";
    public const string Cancel = "system.exit.cancel";
    public const string Commit = "system.exit.commit";
}

public sealed record ApplicationExitTicket(bool Allowed, Guid Ticket, int ServiceProcessId, string? Error = null);
public sealed record ApplicationExitCommand(Guid Ticket);
