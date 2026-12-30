using OrchardScreen.Client;
using OrchardScreen.Desktop.Display;
using OrchardScreen.Desktop.Rendering;

namespace OrchardScreen.Desktop.Tests;

public class ViewerViewModelTests
{
    [Fact]
    public void LockingFitsThePictureAndOneToOneUnlocksWithoutChangingTheMac()
    {
        var viewer = new ViewerViewModel(new(Scale: ScaleMode.Actual));
        Assert.Equal(WindowResizeMode.MatchMac, viewer.ResizeMode);
        viewer.SelectResize(WindowResizeMode.LockAspect);
        Assert.False(viewer.Match.Checked);
        Assert.Equal(WindowResizeMode.LockAspect, viewer.ResizeMode);
        Assert.Equal(ScaleMode.Fit, viewer.Scale);
        viewer.SelectScale(ScaleMode.Actual);
        Assert.Equal(WindowResizeMode.Free, viewer.ResizeMode);
        Assert.Equal(ScaleMode.Actual, viewer.Scale);
        viewer.SelectScale(ScaleMode.Fit);
        Assert.Equal(WindowResizeMode.Free, viewer.ResizeMode);
    }

    [Fact]
    public async Task FreeAndMatchingBothSupportOneToOneAcrossReconnects()
    {
        var viewer = new ViewerViewModel(new(Resolution: DesktopResolution.FullHd, LockWindowAspect: true));
        var desktop = new DesktopSize(1920, 1080, 1920, 1080);
        await using var first = new RfbSession(new("unused", "user"));
        await using var next = new RfbSession(new("unused", "user"));
        viewer.Attach(first, desktop, true, false, action => action(), TestContext.Current.CancellationToken);
        Assert.Equal(WindowResizeMode.LockAspect, viewer.ResizeMode);
        viewer.SelectResize(WindowResizeMode.MatchMac);
        viewer.SelectScale(ScaleMode.Actual);
        Assert.True(viewer.Match.Active);
        Assert.Equal(WindowResizeMode.MatchMac, viewer.ResizeMode);
        viewer.SelectResize(WindowResizeMode.Free);
        Assert.Equal(ScaleMode.Actual, viewer.Scale);
        Assert.False(viewer.Match.Checked);
        viewer.SelectResize(WindowResizeMode.MatchMac);
        viewer.Detach();
        viewer.Attach(next, desktop, true, false, action => action(), TestContext.Current.CancellationToken);
        Assert.Equal(ScaleMode.Actual, viewer.Scale);
        Assert.Equal(WindowResizeMode.MatchMac, viewer.ResizeMode);
        viewer.Detach();
    }

    [Fact]
    public async Task ExistingDisplayHidesMatchingWithoutLosingThePreferenceOnReconnect()
    {
        var viewer = new ViewerViewModel(new(Resolution: DesktopResolution.MatchWindow));
        var desktop = new DesktopSize(1920, 1080, 1920, 1080);
        await using var existing = new RfbSession(new("unused", "user", CreateDisplay: false));
        await using var next = new RfbSession(new("unused", "user"));
        viewer.Attach(existing, desktop, true, false, action => action(), TestContext.Current.CancellationToken);
        Assert.False(viewer.Match.Visible);
        Assert.False(viewer.WindowChanged(false));
        viewer.Detach();
        viewer.Attach(next, desktop, true, false, action => action(), TestContext.Current.CancellationToken);
        Assert.True(viewer.Match.Active);
        viewer.Detach();
    }

    [Fact]
    public async Task ExistingDisplayFitsTheViewerButKeepsTheFixedSizeForReconnect()
    {
        var ct = TestContext.Current.CancellationToken;
        var viewer = new ViewerViewModel(new(Resolution: DesktopResolution.FullHd));
        var desktop = new DesktopSize(1920, 1080, 1920, 1080);
        await using var existing = new RfbSession(new("unused", "user", CreateDisplay: false));
        // ServerInit, rekey and a 2560x1440 layout from the Mac.
        byte[] init = Convert.FromHexString("000200012018000100FF00FF00FF10080000000000000000");
        byte[] rekey = Convert.FromHexString("0000000100000000000000000000044F");
        using var peer = new RecordLayer(new byte[16]);
        peer.Install(new byte[36]);
        byte[] layout = Convert.FromHexString("00000001000000000000000000000451000A00050A0005A00A0005A0");
        using var stream = new InboundStream([.. init, .. rekey, .. new byte[36], .. peer.Encrypt(layout)]);
        await existing.Initialize(new(stream, null), new(new byte[16]), ct);
        (int, int)? fitted = null;
        viewer.FitRequested += (width, height) => fitted = (width, height);
        viewer.Attach(existing, desktop, true, false, action => action(), ct);
        await existing.ReadMessageAsync(ct);
        Assert.Equal((2560, 1440), fitted);
        viewer.Detach();
        Assert.Equal(desktop, viewer.Current);
    }

    private sealed class InboundStream(byte[] input) : MemoryStream(input)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    [Fact]
    public void LocalSelectionWhileMatchingIsUnavailableSurvivesRecovery()
    {
        var viewer = new ViewerViewModel(new());
        using var denied = new MediaSession(MediaState.Unavailable, MediaEndReason.NoPorts);
        using var available = new MediaSession(MediaState.Failed, MediaEndReason.ReceiveFailed);
        viewer.ObserveAvailability(denied);
        Assert.Equal(WindowResizeMode.Free, viewer.ResizeMode);
        viewer.SelectResize(WindowResizeMode.LockAspect);
        viewer.SelectResize(WindowResizeMode.MatchMac);
        viewer.ObserveAvailability(available);
        Assert.False(viewer.Match.Checked);
        Assert.Equal(WindowResizeMode.LockAspect, viewer.ResizeMode);
    }

    [Fact]
    public void MainDisplayCanChangeWindowShapeButNeverMatchesTheWindow()
    {
        var viewer = new ViewerViewModel(new(Scale: ScaleMode.Actual, Resolution: DesktopResolution.MacMainDisplay,
            LockWindowAspect: true));
        Assert.Equal(WindowResizeMode.Free, viewer.ResizeMode);
        viewer.SelectResize(WindowResizeMode.LockAspect);
        viewer.SelectResize(WindowResizeMode.MatchMac);
        Assert.False(viewer.Match.Checked);
        Assert.Equal(WindowResizeMode.LockAspect, viewer.ResizeMode);
        Assert.Equal(ScaleMode.Fit, viewer.Scale);
    }

    [Fact]
    public void RefusalDisablesMatchingWithoutDiscardingTheUsersChoice()
    {
        var viewer = new ViewerViewModel(new());
        List<string?> changes = [];
        viewer.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        int notices = 0;
        viewer.MatchRefused += () => notices++;
        using var denied = new MediaSession(MediaState.Unavailable, MediaEndReason.NoPorts);
        using var failed = new MediaSession(MediaState.Failed, MediaEndReason.ReceiveFailed);
        viewer.ObserveAvailability(denied);
        viewer.ObserveAvailability(denied);
        Assert.Equal(new MatchWindowState(true, false, true), viewer.Match);
        Assert.False(viewer.Match.Active);
        Assert.Equal(MatchWindowText.RefusedLabel, viewer.Match.Label);
        viewer.SelectMatch(false);
        viewer.ObserveAvailability(failed);
        Assert.True(viewer.Match.Active);
        Assert.Equal(1, notices);
        Assert.Equal([nameof(viewer.Match), nameof(viewer.Match)], changes);
        viewer.SelectMatch(false);
        viewer.ObserveAvailability(denied);
        Assert.Equal(1, notices);
    }

    [Fact]
    public async Task OnlyAnAttachedResizableWindowCanChangeTheMacsDisplay()
    {
        var viewer = new ViewerViewModel(new(Resolution: DesktopResolution.MacMainDisplay));
        viewer.SelectMatch(true);
        Assert.False(viewer.Match.Visible);
        var size = new DesktopSize(1280, 720, 1280, 720);
        await using var session = new RfbSession(new("unused", "user"));
        viewer.Attach(session, size, true, false, update => update(), TestContext.Current.CancellationToken);
        Assert.False(viewer.WindowChanged(false));
        viewer.SelectMatch(true);
        Assert.False(viewer.WindowChanged(true));
        Assert.True(viewer.WindowChanged(false));
        viewer.ResizeExpected += () => Assert.Fail("An unchanged or detached window cannot request a resize.");
        viewer.WindowSettled(size);
        viewer.Detach();
        Assert.False(viewer.WindowChanged(false));
        viewer.WindowSettled(new(800, 600, 800, 600));
        Assert.Equal(size, viewer.Current);
    }

    [Theory]
    [InlineData(MediaState.Unavailable, MediaEndReason.NoPorts, true)]
    [InlineData(MediaState.Failed, MediaEndReason.BindFailed, false)]
    [InlineData(MediaState.Failed, MediaEndReason.NegotiationTimeout, false)]
    public void OnlyAMacThatOffersNoPortsRefusedHighPerformanceMode(MediaState state, MediaEndReason reason, bool refused) =>
        Assert.Equal(refused, ViewerViewModel.Refused(new MediaSession(state, reason)));
}
