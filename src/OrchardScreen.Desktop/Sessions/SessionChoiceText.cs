using System.Globalization;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Resources;

namespace OrchardScreen.Desktop.Sessions;

internal static class SessionChoiceText
{
    internal static string Message(SessionChoices choices, string account) => string.IsNullOrWhiteSpace(choices.ConsoleUser)
        ? string.Format(CultureInfo.CurrentCulture, Strings.SessionInUseUnknown, account)
        : string.Format(CultureInfo.CurrentCulture, Strings.SessionInUse, choices.ConsoleUser, account);

    internal static string Share(SessionChoices choices) =>
        choices.RequiresApproval ? Strings.SessionAskToShare : Strings.SessionShare;

    internal static string ShareDescription(SessionChoices choices) =>
        choices.RequiresApproval ? Strings.SessionAskToShareDescription : Strings.SessionShareDescription;

    internal static string LogInDescription(string account) =>
        string.Format(CultureInfo.CurrentCulture, Strings.SessionLogInDescription, account);
}
