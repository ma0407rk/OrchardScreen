using System.Text;

namespace OrchardScreen.Client.Tests;

public class SessionSelectionTests
{
    // In macOS 27.2.1 the extra message follows the entire ServerInit name field.
    internal static byte[] Prompt(uint commands, string user = "")
    {
        byte[] init = Convert.FromHexString("000200012018000100FF00FF00FF10080000000000000019");
        var name = new byte[22];
        name[5] = 0x14;
        var info = new byte[76];
        Wire.Put16(info, 0, 74);
        Wire.Put16(info, 2, 1);
        Wire.Put32(info, 4, commands);
        Encoding.UTF8.GetBytes(user, info.AsSpan(12));
        return [.. init, .. name, .. "Mac"u8, .. info];
    }

    private sealed class Exchange(byte[] input) : MemoryStream(input)
    {
        public readonly MemoryStream Sent = new();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
            Sent.WriteAsync(buffer, ct);
    }

    [Fact]
    public async Task NoImplicitSharingWhenTheMacNeedsAChoice()
    {
        using var wire = new Exchange(Prompt(5));
        await using var session = new RfbSession(new("localhost", "fixture"));
        await Assert.ThrowsAsync<NotSupportedException>(() => session.Initialize(new(wire, null),
            new(new byte[16]), TestContext.Current.CancellationToken));
        Assert.Equal(Messages.ClientInit, wire.Sent.ToArray());
    }

    [Fact]
    public async Task LosingTheMacDismissesAnUnansweredPrompt()
    {
        using var wire = new Exchange(Prompt(5));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        await using var session = new RfbSession(new("localhost", "fixture"));
        bool dismissed = false;
        session.ChooseSession = async (_, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { dismissed = true; }
            return SessionChoice.Cancel;
        };
        await Assert.ThrowsAsync<EndOfStreamException>(() => session.Initialize(new(wire, null), new(new byte[16]), timeout.Token));
        Assert.True(dismissed);
        Assert.Equal(Messages.ClientInit, wire.Sent.ToArray());
    }

    [Fact]
    public async Task CancellingNeverSendsASelection()
    {
        using var wire = new Exchange(Prompt(5));
        await using var session = new RfbSession(new("localhost", "fixture"))
        {
            ChooseSession = (_, _) => Task.FromResult(SessionChoice.Cancel)
        };
        await Assert.ThrowsAsync<OperationCanceledException>(() => session.Initialize(new(wire, null),
            new(new byte[16]), TestContext.Current.CancellationToken));
        Assert.Equal(Messages.ClientInit, wire.Sent.ToArray());
    }

    internal static byte[] Result(byte status = 0) =>
        [0, 80, 0, 1, status, .. new byte[77]];

    [Theory]
    [InlineData(5, SessionChoice.LogIn, 2)]
    [InlineData(5, SessionChoice.Share, 0)]
    [InlineData(7, SessionChoice.Share, 1)]
    [InlineData(13, SessionChoice.Share, 0)]
    [InlineData(4, SessionChoice.LogIn, 2)]
    public async Task ChoicePrecedesViewerInfoAndDoesNotConfigureTheConsole(uint commands, SessionChoice choice, int opcode)
    {
        byte[] rekey = [.. Convert.FromHexString("0000000100000000000000000000044F00000001"), .. new byte[32]];
        using var wire = new Exchange([.. Prompt(commands, "测试账号"), .. Result(), .. rekey]);
        await using var session = new RfbSession(new("localhost", "fixture"));
        session.ChooseSession = (choices, _) =>
        {
            Assert.Equal(Messages.ClientInit, wire.Sent.ToArray());
            Assert.Equal(new SessionChoices("测试账号", commands != 4, commands is 5 or 13, commands != 13), choices);
            return Task.FromResult(choice);
        };
        var logs = new List<string>();
        await session.Initialize(new(wire, logs.Add), new(new byte[16]), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(logs, line => line.Contains("测试账号"));
        Assert.Equal("Mac", session.DesktopName);
        Assert.Equal(choice, session.SelectedSession);
        var sent = wire.Sent.ToArray();
        byte[] expected = [.. Messages.ClientInit, 0, 72, 0, 1, 0, 0, 0, 0, (byte)opcode, 0,
            .. "OrchardScreen"u8, .. new byte[51], .. Messages.ViewerInfo(), .. Messages.Encryption1, .. Messages.Encryption2];
        Assert.Equal(expected, sent[..expected.Length]);
        using var records = new RecordLayer(new byte[16]);
        records.Install(rekey[16..]);
        Assert.Equal(Messages.SetEncodings(Messages.Encodings),
            records.Decrypt(sent.AsSpan(expected.Length + 2, Wire.U16(sent, expected.Length))));
    }

    [Theory]
    [InlineData(13, SessionChoice.LogIn)]
    [InlineData(4, SessionChoice.Share)]
    [InlineData(0, SessionChoice.Share)]
    public async Task UnsupportedChoiceSendsNothing(uint commands, SessionChoice choice)
    {
        using var wire = new Exchange(Prompt(commands));
        await using var session = new RfbSession(new("localhost", "fixture")) { ChooseSession = (_, _) => Task.FromResult(choice) };
        await Assert.ThrowsAsync<SessionSelectionException>(() => session.Initialize(new(wire, null),
            new(new byte[16]), TestContext.Current.CancellationToken));
        Assert.Equal(Messages.ClientInit, wire.Sent.ToArray());
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(4, false)]
    public async Task RejectedRequestsNeverProceedOrPickADifferentSession(byte status, bool declined)
    {
        using var wire = new Exchange([.. Prompt(5), .. Result(status)]);
        await using var session = new RfbSession(new("localhost", "fixture")) { ChooseSession = (_, _) => Task.FromResult(SessionChoice.Share) };
        var error = await Assert.ThrowsAsync<SessionSelectionException>(() => session.Initialize(new(wire, null),
            new(new byte[16]), TestContext.Current.CancellationToken));
        Assert.Equal(declined, error.Declined);
        Assert.Null(session.SelectedSession);
        Assert.Equal(75, wire.Sent.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task BadLengthOrVersionCannotBeMistakenForApproval(int field)
    {
        byte[] input = [.. Prompt(5), .. Result()];
        input[(field < 2 ? 49 : 125) + (field % 2 == 0 ? 1 : 3)] = 2;
        using var wire = new Exchange(input);
        await using var session = new RfbSession(new("localhost", "fixture")) { ChooseSession = (_, _) => Task.FromResult(SessionChoice.Share) };
        await Assert.ThrowsAsync<InvalidDataException>(() => session.Initialize(new(wire, null),
            new(new byte[16]), TestContext.Current.CancellationToken));
        Assert.Equal(field < 2 ? 1 : 75, wire.Sent.Length);
    }
}
