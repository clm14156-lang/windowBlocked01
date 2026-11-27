using FocusApp.Desktop.ViewModels;
using Xunit;

namespace FocusApp.Tests.Desktop;

public sealed class AccountSyncModalViewModelTests
{
    [Theory]
    [InlineData("alice@focusapp.local", "a***@focusapp.local")]
    [InlineData("b@example.test", "b***@example.test")]
    [InlineData("", "—")]
    [InlineData("missing-domain@", "—")]
    public void OpenDisplaysOnlyTheMaskedCurrentEmail(string email, string expected)
    {
        var model = new AccountSyncModalViewModel();

        model.Open(email);

        Assert.True(model.IsOpen);
        Assert.Equal(expected, model.MaskedEmail);
    }

    [Theory]
    [InlineData("ChangePassword")]
    [InlineData("DeleteAccount")]
    public void WebsiteEntryShowsPlaceholderAndKeepsModalOpen(string action)
    {
        var model = new AccountSyncModalViewModel();
        model.Open("alice@example.test");

        model.OpenAccountWebsiteCommand.Execute(action);

        Assert.True(model.IsOpen);
        Assert.Equal("该功能将在官网开放，敬请期待", model.WebsiteStatus);
        Assert.Equal("a***@example.test", model.MaskedEmail);
        model.CloseCommand.Execute(null);
        Assert.Empty(model.MaskedEmail);
        Assert.Empty(model.WebsiteStatus);

        model.Open("bob@example.test");
        Assert.Equal("b***@example.test", model.MaskedEmail);
        Assert.Empty(model.WebsiteStatus);
    }
}
