using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Sessions;

namespace OrchardScreen.Linux;

/// <summary>Asks whether to share the screen in use on the Mac or log in to a separate desktop. The host supplies
/// Cancel and focuses it, so a stray Enter never shares.</summary>
public sealed partial class SessionChoicePanel : UserControl
{
    private TaskCompletionSource<SessionChoice>? answer;

    public SessionChoicePanel() => InitializeComponent();

    internal async Task<SessionChoice> AskAsync(SessionChoices choices, string account, CancellationToken ct)
    {
        Message.Text = SessionChoiceText.Message(choices, account);
        LogInDescription.Text = SessionChoiceText.LogInDescription(account);
        ShareTitle.Text = SessionChoiceText.Share(choices);
        ShareDescription.Text = SessionChoiceText.ShareDescription(choices);
        LogInButton.IsVisible = choices.CanLogIn;
        ShareButton.IsVisible = choices.CanShare;
        AutomationProperties.SetHelpText(LogInButton, LogInDescription.Text);
        AutomationProperties.SetName(ShareButton, ShareTitle.Text);
        AutomationProperties.SetHelpText(ShareButton, ShareDescription.Text);

        var pending = answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelled = ct.Register(() => pending.TrySetResult(SessionChoice.Cancel));
        var choice = await pending.Task;
        // Cancel may have come after the click but before this continuation.
        return ct.IsCancellationRequested ? SessionChoice.Cancel : choice;
    }

    private void OnLogIn(object? sender, RoutedEventArgs e) => answer?.TrySetResult(SessionChoice.LogIn);
    private void OnShare(object? sender, RoutedEventArgs e) => answer?.TrySetResult(SessionChoice.Share);
}
