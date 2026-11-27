namespace FocusApp.Desktop.Services.Cloud;

public interface ICloudSessionEvents
{
    // Persist the current local focus before changing its account scope.
    event Func<Task>? SessionEnding;
    event EventHandler? SessionEnded;
    string? LastSessionEndCode { get; }
}
