using System.Globalization;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Hosts;
using OrchardScreen.Desktop.Sessions;

namespace OrchardScreen.Desktop.Tests;

public class SessionChoiceTextTests
{
    [Theory]
    [InlineData("en-US")]
    [InlineData("zh-Hans")]
    [InlineData("ja")]
    public void NamesBothAccountsAndTellsAskingFromSharing(string language)
    {
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        var ask = new SessionChoices("Bob", CanShare: true, RequiresApproval: true, CanLogIn: true);
        var direct = ask with { RequiresApproval = false };
        Assert.Contains("Bob", SessionChoiceText.Message(ask, "alice"));
        Assert.Contains("alice", SessionChoiceText.Message(ask, "alice"));
        Assert.Contains("alice", SessionChoiceText.LogInDescription("alice"));
        Assert.NotEqual(SessionChoiceText.Share(ask), SessionChoiceText.Share(direct));
        Assert.NotEqual(SessionChoiceText.ShareDescription(ask), SessionChoiceText.ShareDescription(direct));

        string unnamed = SessionChoiceText.Message(ask with { ConsoleUser = "" }, "alice");
        Assert.Contains("alice", unnamed);
        Assert.NotEqual(SessionChoiceText.Message(ask with { ConsoleUser = "x" }, "alice").Replace("x", ""), unnamed);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("zh-Hans")]
    [InlineData("ja")]
    public void SelectionErrorsAreNotReportedAsALostConnection(string language)
    {
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        var host = new SavedHost("mini.local", 5900, "alice", DateTimeOffset.Now);
        var declined = new SessionSelectionException(declined: true);
        string[] messages =
        [
            Errors.Describe(declined, host),
            Errors.Describe(new SessionSelectionException(), host),
            Errors.Describe(new ShareApprovalTimeoutException(), host),
            Errors.Describe(new OperationCanceledException(), host),
            Errors.Describe(new IOException(), host),
        ];
        Assert.Equal(messages.Length, messages.Distinct().Count());
        Assert.All(messages, message => Assert.Contains(host.Address, message));
        Assert.All(messages, message => Assert.DoesNotContain(declined.Message, message));
    }
}
