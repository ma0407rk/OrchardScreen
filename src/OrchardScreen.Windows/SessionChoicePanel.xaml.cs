using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Sessions;

namespace OrchardScreen.Windows;

/// <summary>Asks whether to share the screen in use on the Mac or log in to a separate desktop. The host supplies
/// the title and Cancel, and keeps the initial focus off the choices, so a stray Enter never shares.</summary>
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
        LogInButton.Visibility = choices.CanLogIn ? Visibility.Visible : Visibility.Collapsed;
        ShareButton.Visibility = choices.CanShare ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(this, Message.Text);
        AutomationProperties.SetHelpText(LogInButton, LogInDescription.Text);
        AutomationProperties.SetName(ShareButton, ShareTitle.Text);
        AutomationProperties.SetHelpText(ShareButton, ShareDescription.Text);

        var pending = answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelled = ct.Register(() => pending.TrySetResult(SessionChoice.Cancel));
        var choice = await pending.Task;
        // Cancel may have come after the click but before this continuation.
        return ct.IsCancellationRequested ? SessionChoice.Cancel : choice;
    }

    internal void Cancel() => answer?.TrySetResult(SessionChoice.Cancel);
    private void OnLogIn(object sender, RoutedEventArgs e) => answer?.TrySetResult(SessionChoice.LogIn);
    private void OnShare(object sender, RoutedEventArgs e) => answer?.TrySetResult(SessionChoice.Share);
}
