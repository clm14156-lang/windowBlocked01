using System.Diagnostics;

namespace FocusApp.Desktop.Services.Cloud;

internal static class AccountWebsiteLinks
{
    internal static Uri? Registration { get; } = null;
    internal static Uri? PasswordRecovery { get; } = null;
    internal static Uri? ChangePassword { get; } = null;
    internal static Uri? DeleteAccount { get; } = null;
    internal static Uri? OfficialWebsite { get; } = null;
    internal static Uri? HelpCenter { get; } = null;
    internal static Uri? Feedback { get; } = null;
    internal static Uri? Contact { get; } = null;
    internal static Uri? PrivacyPolicy { get; } = null;
    internal static Uri? TermsOfService { get; } = null;

    internal static Uri? Membership { get; } = ReadMembershipUrl();

    internal static Uri? ResolveMembershipUrl(string? value, bool production)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            (uri.Scheme != Uri.UriSchemeHttps && (production || !uri.IsLoopback || uri.Scheme != Uri.UriSchemeHttp)))
            return null;
        return uri;
    }

    private static Uri? ReadMembershipUrl()
    {
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, "FocusTime.MembershipUrl.txt");
        try
        {
            var installed = System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : null;
#if FOCUSTIME_PRODUCTION
            return ResolveMembershipUrl(installed, production: true);
#else
            return ResolveMembershipUrl(Environment.GetEnvironmentVariable("FOCUSTIME_MEMBERSHIP_URL") ?? installed, production: false);
#endif
        }
        catch (System.IO.IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static bool OpenMembership()
    {
        if (Membership is not { } address) return false;
        try { Open(address); return true; }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        { return false; }
    }

    internal static void Open(Uri address)
    {
        using var browser = Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
    }
}
