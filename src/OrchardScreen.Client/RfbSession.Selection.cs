using System.Text;

namespace OrchardScreen.Client;

public enum SessionChoice { Cancel, Share, LogIn }

public sealed record SessionChoices(string ConsoleUser, bool CanShare, bool RequiresApproval, bool CanLogIn);

public sealed class SessionSelectionException(bool declined = false) : IOException(declined
    ? "The Mac declined the screen sharing request."
    : "The requested Mac session is unavailable.")
{
    public bool Declined { get; } = declined;
}

public sealed partial class RfbSession
{
    /// <summary>Invoked during sign-in only if the Mac asks which user's session to enter.</summary>
    public Func<SessionChoices, CancellationToken, Task<SessionChoice>>? ChooseSession { get; set; }
    public SessionChoice? SelectedSession { get; private set; }

    private async Task SelectSession(CancellationToken ct)
    {
        if (!HasApplePrefix) return;
        uint flags = Wire.U32(ServerNameField.Span, 2);
        if ((flags & 8) != 0) throw new SessionSelectionException();
        if ((flags & 4) == 0) return;

        // macOS 27.2.1 SessionSelect_SessionInfo is outside the ServerInit name length.
        // Its command mask is distinct from the ServerInit flags above.
        var info = await SelectionMessage(74, ct);
        uint commands = Wire.U32(info, 2);
        bool direct = (commands & 2) != 0;
        var choices = new SessionChoices(ConsoleName(info), (commands & 3) != 0,
            !direct && (commands & 1) != 0, (commands & 12) == 4);
        if (!choices.CanShare && !choices.CanLogIn) throw new SessionSelectionException();
        ct.ThrowIfCancellationRequested();
        var choice = await AskForSession(choices, ct);
        ct.ThrowIfCancellationRequested();

        // RFBSelectSession v1 carries only the selection and viewer name. The optional
        // v2 credential fields would forward the Mac password after authentication.
        var request = new byte[74];
        Wire.Put16(request, 0, request.Length - 2);
        Wire.Put16(request, 2, 1);
        request[8] = choice switch
        {
            SessionChoice.Share when choices.CanShare => direct ? (byte)1 : (byte)0,
            SessionChoice.LogIn when choices.CanLogIn => 2,
            SessionChoice.Cancel => throw new OperationCanceledException(ct),
            _ => throw new SessionSelectionException()
        };
        "OrchardScreen"u8.CopyTo(request.AsSpan(10));
        await io.Send("SelectSession", request, ct);
        var result = await SelectionMessage(80, ct);
        if (result[2] != 0)
            throw new SessionSelectionException(choice == SessionChoice.Share && result[2] == 1);
        SelectedSession = choice;
    }

    private async Task<SessionChoice> AskForSession(SessionChoices choices, CancellationToken ct)
    {
        var choose = ChooseSession ?? throw new NotSupportedException("The Mac requires a choice between sharing and a separate login.");
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var answer = choose(choices, waiting.Token);
        if (answer.IsCompleted) return await answer;

        // The Mac waits silently for our choice. If it closes the connection or
        // sends an early result, dismiss the prompt instead of leaving it open.
        var input = io.WaitForInputAsync(waiting.Token).AsTask();
        await Task.WhenAny(answer, input);
        waiting.Cancel();
        // Let both operations release the UI and the transport before proceeding.
        await Task.WhenAll(answer, input).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (input.IsCanceled) return await answer;
        await input;
        throw new SessionSelectionException();
    }

    private static string ConsoleName(byte[] info)
    {
        var name = info.AsSpan(10, 64);
        int end = name.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? name : name[..end]).ReplaceLineEndings(" ").Trim();
    }

    private async Task<byte[]> SelectionMessage(int minimum, CancellationToken ct)
    {
        int length = await ReadU16(ct);
        if (length < minimum) throw new InvalidDataException("Truncated session selection message.");
        var body = await io.Bytes(length, ct);
        if (Wire.U16(body) != 1) throw new InvalidDataException("Unsupported session selection version.");
        return body;
    }
}
