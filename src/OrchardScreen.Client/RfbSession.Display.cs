using System.Diagnostics;

namespace OrchardScreen.Client;

public sealed partial class RfbSession
{
    private volatile DisplayLayout? displayLayout;
    private readonly DisplayLayout requestedLayout = new(options.LogicalWidth, options.LogicalHeight,
        options.RenderWidth ?? options.LogicalWidth, options.RenderHeight ?? options.LogicalHeight, uint.MaxValue, 0, []);
    public DisplayLayout DesktopLayout => displayLayout ?? requestedLayout;
    public event Action<DisplayLayout>? LayoutChanged;
    public DisplayLayout? Layout => displayLayout;
    private bool LayoutReplyPending => initialLayoutPending || layoutRequests.Any(request => request.ResizeTime.HasValue);
    public bool DisplayRequestPending { get { lock (lifetime) return fallbackDisplayReady is not null || LayoutReplyPending; } }

    // The Mac owns the display for both session choices. Replacing the display
    // of a separate login can leave HEVC negotiated but producing no pictures.
    internal bool UsesVirtualDisplay => options.CreateDisplay && SelectedSession is null;

    private Messages.Mode InitialMode => new(options.RenderWidth ?? options.LogicalWidth,
        options.RenderHeight ?? options.LogicalHeight, options.LogicalWidth, options.LogicalHeight);

    private byte[] DisplayConfiguration(Messages.Mode mode) => options.DynamicResolution
        ? Messages.DynamicDisplayConfiguration(mode, Probe.Rotations)
        : Messages.DisplayConfiguration(mode);

    private byte[] CurrentDisplayConfiguration()
    {
        var region = VideoRegion(DesktopLayout);
        return layoutRequests.LastOrDefault(r => r.Configuration != null)?.Configuration
            ?? DisplayConfiguration(new(region.Pixels.Width, region.Pixels.Height, region.LogicalWidth, region.LogicalHeight));
    }

    // On macOS 27.2.1 an independent login can change the layout from 0x11
    // to 0x01 without a UserSessionChanged message. Only full layouts establish
    // the transition. Compact updates inherit records but carry no flags.
    private bool loginWindowSeen;

    private async ValueTask SwitchSession(CancellationToken ct, bool fromLayout = false)
    {
        if (UsesVirtualDisplay)
        {
            await RestoreVirtualDisplay(ct);
            return;
        }

        // The new agent owns the display IDs and may reuse the exact same geometry.
        // Keep RFB running until its layout arrives, then offer video on its ports.
        MediaSession? previous;
        lock (lifetime)
        {
            if (disposed) return;
            if (loginPorts is { } ports)
            {
                announcedPorts = ports;
                loginPorts = null;
            }
            // A status can precede the login window's first video offer.
            // Only the full desktop layout ends the login window.
            if (fromLayout)
            {
                loginWindowSeen = false;
                if (restartMediaOnLayout) return;
            }
            CancelLayoutRequests();
            ReleaseFallbackDisplay();
            initialLayoutPending = false;
            selectedDisplayId = null;
            videoTarget = null;
            // A second switch can supersede the first agent's ports before
            // its layout or resize reply has arrived. The stream is already stopped.
            if (restartMediaOnLayout)
            {
                awaitingSwitchAnnouncement = true;
                return;
            }
            previous = media;
            if (previous is null || previous.State is not (MediaState.Active or MediaState.Negotiating) &&
                !previous.IsTransientFailure) return;
            awaitingSwitchAnnouncement = restartMediaOnLayout = true;
            // ReadLayout will request a full frame with the new geometry.
            if (fromLayout) framebufferResume ??= WithdrawMedia(previous, rearm: false);
        }
        previous.Stop("The Mac changed sessions.");
        await ResumeFramebuffer(previous).WaitAsync(ct);
        if (retrySettled is { } retry) await retry.Task.WaitAsync(ct);
    }

    // Screen Sharing reconfigures the virtual display on the new agent even at the same size.
    // Its 0x451 reply then drives a fresh media offer through the normal resize path.
    private ValueTask RestoreVirtualDisplay(CancellationToken ct)
    {
        lock (lifetime)
        {
            if (disposed || media is not { } stream) return default;
            // The old agent may close its UDP port or miss the fallback configuration before the switch.
            if (stream.State is not (MediaState.Active or MediaState.Negotiating) &&
                !stream.IsTransientFailure && PendingDisplayRequest() is null) return default;
            var configuration = CurrentDisplayConfiguration();
            var selection = layoutRequests.LastOrDefault(r => r.Configuration == null);

            // The old agent may never answer. Reissue the latest size and any outstanding display selection.
            CancelLayoutRequests();
            initialLayoutPending = false;
            awaitingSwitchAnnouncement = true;
            var resize = SendResize(configuration, ct, restoringSession: true);
            return selection == null ? resize : SentBoth(resize, SetDisplay(selection.DisplayId, ct));
        }
    }

    /// <summary>Sends a dynamic display descriptor. LayoutChanged supplies the geometry accepted by the Mac.</summary>
    public async ValueTask SetDisplaySizeAsync(int renderWidth, int renderHeight, int logicalWidth, int logicalHeight,
        CancellationToken ct = default)
    {
        EnsureReady();
        if (!UsesVirtualDisplay) return;
        var mode = new Messages.Mode(renderWidth, renderHeight, logicalWidth, logicalHeight);
        var message = Messages.DynamicDisplayConfiguration(mode, Probe.Rotations);
        ct.ThrowIfCancellationRequested();
        while (true)
        {
            Task? settling;
            ValueTask sending = default;
            lock (lifetime)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                settling = retrySettled?.Task ?? fallbackDisplayReady?.Task;
                if (settling == null) sending = SendResize(message, ct);
            }
            if (settling == null)
            {
                await sending.ConfigureAwait(false);
                return;
            }
            await settling.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    // 0x451 carries no request ID. Enqueue 0x0d and 0x1d under the same lock as their writes.
    private sealed record LayoutRequest(byte[]? Configuration = null, bool RestoringSession = false, uint? DisplayId = null,
        TaskCompletionSource<DisplayLayout>? Confirmation = null)
    {
        internal long? ResizeTime { get; } = Configuration is null ? null : Stopwatch.GetTimestamp();
    }
    private readonly LinkedList<LayoutRequest> layoutRequests = [];
    private readonly Dictionary<uint, Rectangle> lastDisplayBounds = [];
    private bool probeCombined;
    private uint? selectedDisplayId; // Wire origin; DesktopLayout.SelectedDisplayId follows the server's reply.

    private void CancelLayoutRequests()
    {
        foreach (var request in layoutRequests) request.Confirmation?.TrySetCanceled();
        layoutRequests.Clear();
    }

    private ValueTask SendResize(byte[] configuration, CancellationToken ct, bool restoringSession = false)
    {
        // Even a same-size 0x1d stops the Mac's UDP sender until the next 0x1c.
        mediaOffered = false;
        ReleaseFallbackDisplay();
        var reply = layoutRequests.AddLast(new LayoutRequest(configuration, restoringSession));
        return SendLayoutRequest(reply, io.Send("SetDisplayConfiguration", configuration, ct));
    }

    private async ValueTask SendLayoutRequest(LinkedListNode<LayoutRequest> request, ValueTask write)
    {
        try { await write.ConfigureAwait(false); }
        catch
        {
            lock (lifetime)
                if (request.List != null) layoutRequests.Remove(request);
            MediaOrDisplaySettled?.Invoke();
            throw;
        }
    }

    internal ValueTask SelectDisplayAsync(bool combine, uint displayId, CancellationToken ct,
        TaskCompletionSource<DisplayLayout>? confirmation = null)
    {
        EnsureReady();
        lock (lifetime)
        {
            probeCombined = combine;
            return SetDisplay(combine ? null : displayId, ct, confirmation);
        }
    }

    // The transport writer sees both operations under lifetime, in the old and then the new coordinate system.
    private ValueTask SetDisplay(uint? id, CancellationToken ct, TaskCompletionSource<DisplayLayout>? confirmation = null)
    {
        ct.ThrowIfCancellationRequested();
        var release = id.HasValue && heldGlobal is { } held ? ReleaseGlobal(held.Point, held, CancellationToken.None) : default;
        selectedDisplayId = id;
        var reply = layoutRequests.AddLast(new LayoutRequest(DisplayId: id, Confirmation: confirmation));
        var select = SendLayoutRequest(reply, io.Send("SetDisplay", Messages.SetDisplay(!id.HasValue, id ?? 0), CancellationToken.None));
        return SentBoth(release, select);
    }

    private static async ValueTask SentBoth(ValueTask first, ValueTask second)
    {
        try { await first.ConfigureAwait(false); }
        finally { await second.ConfigureAwait(false); }
    }

    private long? PendingDisplayRequest()
    {
        lock (lifetime) return layoutRequests.LastOrDefault(request => request.ResizeTime.HasValue)?.ResizeTime;
    }

    private async ValueTask<bool> ReadLayout(Rectangle area, CancellationToken ct)
    {
        // A resize or selection sent while this rectangle is being read belongs to a later reply.
        bool initialLayout;
        LinkedListNode<LayoutRequest>? reply;
        lock (lifetime)
        {
            initialLayout = initialLayoutPending;
            reply = initialLayout ? null : layoutRequests.First;
        }
        var layout = Metadata.Layout(await Blob16(ct), area);
        // A layout without usable geometry still rearms and settles requests below.
        bool adopted = layout is { Width: > 0, Height: > 0, LogicalWidth: > 0, LogicalHeight: > 0 };
        // Check the records from this message before inheriting previous display IDs.
        // The desktop can be locked or on the console. Only the login-window bit matters.
        if (SelectedSession == SessionChoice.LogIn && options.Media && adopted && layout.Displays.Count > 0)
        {
            if ((layout.Flags & 0x10) != 0) loginWindowSeen = true;
            else if (loginWindowSeen)
            {
                await SwitchSession(ct, fromLayout: true);
                reply = null;
            }
        }
        bool replaced = false;
        if (adopted)
        {
            uint? previousDisplay;
            ValueTask selecting = default;
            lock (lifetime)
            {
                previousDisplay = displayLayout?.SelectedDisplayId;
                if (layout.Displays.Count == 0 && displayLayout is { } previous)
                    layout = layout with { Displays = previous.Displays };
                foreach (var display in layout.Displays) lastDisplayBounds[display.Id] = display.GlobalBounds;
                if (layout.Find(selectedDisplayId) == null) selectedDisplayId = null;

                uint? reportedId = previousDisplay;
                if (reply?.Value is { ResizeTime: null } selection)
                {
                    if (layout.ReportsSelectionSize(selection.DisplayId)) reportedId = selection.DisplayId;
                    else reply = null;
                }
                displayLayout = layout = layout with { SelectedDisplayId = layout.Find(reportedId)?.Id };
                if (heldGlobal is { } held && layout.DisplayAt(held.Point) == null)
                    selecting = ReleaseGlobal(held.Point, held, ct);
                // ServerInit has no display IDs. The first 0x451 completes RFB-only setup.
                if (!options.Media || pixelsBeforeMedia || media is { State: MediaState.Unavailable or MediaState.Failed })
                    selecting = SentBoth(selecting, SelectFramebufferDisplay(ct));
            }
            await selecting;
            // An answer that arrived before the first layout is bound to its display now.
            if (media is { State: MediaState.Negotiating or MediaState.Active } &&
                videoTarget is { DisplayId: null, Canvas: { } answerCanvas } target &&
                layout.PresentedRegion(answerCanvas) is { DisplayId: not null } confirmed)
            {
                videoTarget = target with { DisplayId = confirmed.DisplayId };
                OfferedRegion = confirmed;
            }
            if (media is { State: MediaState.Negotiating } starting)
                starting.SetCanvasSize(VideoRegion(layout).PixelSize);
            if (Framebuffer.Width != layout.Width || Framebuffer.Height != layout.Height || previousDisplay != layout.SelectedDisplayId)
            {
                framebuffer = new(layout.Width, layout.Height);
                replaced = true;
            }
        }
        Report($"Display layout logical={layout.LogicalWidth}x{layout.LogicalHeight} framebuffer={layout.Width}x{layout.Height}" +
            string.Concat(layout.Displays.Select(display => $" [id={display.Id} global={display.GlobalBounds} scaled={display.ScaledBounds} flags=0x{display.Flags:x}]")));
        if (!adopted && reply?.Value is { ResizeTime: null }) reply = null;
        await RearmFramebuffer(ct);
        // An offer still being negotiated during a switch belongs to the previous agent.
        if (reply?.Value is { Configuration: not null } resize &&
            (media is { State: MediaState.Active } || resize.RestoringSession && media is { State: MediaState.Negotiating }))
            reofferRequested = true;
        await ReofferIfChanged(ct);
        bool restart;
        lock (lifetime)
        {
            if (initialLayout) initialLayoutPending = false;
            if (reply?.List != null) layoutRequests.Remove(reply);
            restart = restartMediaOnLayout && adopted && !LayoutReplyPending;
        }
        if (restart) await RetryMediaAsync(ct, afterSwitch: true);
        reply?.Value.Confirmation?.TrySetResult(layout);
        if (adopted) LayoutChanged?.Invoke(layout);
        MediaOrDisplaySettled?.Invoke();
        return replaced;
    }
}
