using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Resources;

namespace OrchardScreen.Linux.Tests;

[Collection("Avalonia headless")]
public class SessionChoiceTests
{
    private static readonly SessionChoices Both = new("Bob", CanShare: true, RequiresApproval: true, CanLogIn: true);

    private static void OnUi(Func<LauncherWindow, Task> test)
    {
        using var ui = HeadlessUnitTestSession.StartNew(typeof(LauncherWindowTests));
        ui.Dispatch(async () =>
        {
            var launcher = new LauncherWindow();
            try { await test(launcher); }
            finally { launcher.Close(); }
            return true;
        }, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
    }

    private static void Click(Control root, string name) =>
        Find<Button>(root, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static T Find<T>(Control root, string name) where T : Control => root.FindControl<T>(name)!;

    [Fact]
    public void AskingFromTheDialogKeepsTheFormAndSaysItIsWaiting()
    {
        OnUi(async launcher =>
        {
            Click(launcher, "AddButton");
            Find<TextBox>(launcher, "AddressBox").Text = "mini.local";
            Find<TextBox>(launcher, "PasswordBox").Text = "typed";
            var panel = Find<SessionChoicePanel>(launcher, "SessionPanel");

            var choosing = launcher.ChooseSessionAsync(Both, "alice", CancellationToken.None);
            Assert.True(panel.IsVisible);
            Assert.False(Find<Control>(launcher, "LoginFields").IsVisible);
            Assert.False(Find<Button>(launcher, "ConnectButton").IsVisible);
            Assert.True(Find<Button>(panel, "LogInButton").IsVisible);
            Assert.Equal(Strings.SessionAskToShare, Find<TextBlock>(panel, "ShareTitle").Text);
            Assert.False(choosing.IsCompleted);

            Click(panel, "ShareButton");
            Assert.Equal(SessionChoice.Share, await choosing);
            Assert.False(panel.IsVisible);
            Assert.True(Find<Control>(launcher, "LoginOverlay").IsVisible);
            Assert.True(Find<Control>(launcher, "LoginFields").IsVisible);
            Assert.True(Find<Button>(launcher, "ConnectButton").IsVisible);
            Assert.Equal("mini.local", Find<TextBox>(launcher, "AddressBox").Text);
            Assert.Equal("typed", Find<TextBox>(launcher, "PasswordBox").Text);
            Assert.Equal(Strings.SessionWaiting, Find<TextBlock>(launcher, "DialogBusyText").Text);
        });
    }

    [Fact]
    public void ASavedMacOpensTheChoiceAndReturnsToTheCards()
    {
        OnUi(async launcher =>
        {
            var choosing = launcher.ChooseSessionAsync(Both, "alice", CancellationToken.None);
            Assert.True(Find<Control>(launcher, "LoginOverlay").IsVisible);
            Assert.False(Find<Control>(launcher, "MainPane").IsEnabled);
            Click(Find<SessionChoicePanel>(launcher, "SessionPanel"), "LogInButton");
            Assert.Equal(SessionChoice.LogIn, await choosing);
            Assert.False(Find<Control>(launcher, "LoginOverlay").IsVisible);
            Assert.True(Find<Control>(launcher, "MainPane").IsEnabled);
            Assert.NotEqual(Strings.SessionWaiting, Find<TextBlock>(launcher, "ConnectingText").Text);
        });
    }

    [Fact]
    public void ShareAloneStillWaitsForAClick()
    {
        OnUi(async launcher =>
        {
            using var cancel = new CancellationTokenSource();
            var choosing = launcher.ChooseSessionAsync(new("", CanShare: true, RequiresApproval: false, CanLogIn: false), "alice", cancel.Token);
            var panel = Find<SessionChoicePanel>(launcher, "SessionPanel");
            Assert.False(Find<Button>(panel, "LogInButton").IsVisible);
            Assert.Equal(Strings.SessionShare, Find<TextBlock>(panel, "ShareTitle").Text);
            Assert.False(choosing.IsCompleted);

            // Cancel wins over a click that hasn't been delivered yet.
            Click(panel, "ShareButton");
            cancel.Cancel();
            Assert.Equal(SessionChoice.Cancel, await choosing);
            Assert.False(Find<Control>(launcher, "LoginOverlay").IsVisible);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CancelAndClosingTheLauncherEndTheAttempt(bool close)
    {
        OnUi(async launcher =>
        {
            var next = new RfbSession(new ConnectionOptions("localhost", "alice"));
            SessionChoice? chosen = null;
            var connecting = launcher.ViewModel.Connection.OpenAsync(next,
                async ct => chosen = await next.ChooseSession!(Both, ct),
                _ => Assert.Fail("A cancelled choice cannot open a viewer."), () => { },
                (choices, ct) => launcher.ChooseSessionAsync(choices, "alice", ct));
            Assert.True(Find<Control>(launcher, "LoginOverlay").IsVisible);
            if (close) launcher.Close();
            else Click(launcher, "DialogCancelButton");
            Assert.False(await connecting.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(SessionChoice.Cancel, chosen);
            Assert.False(launcher.ViewModel.Connection.IsConnecting);
        });
    }
}
