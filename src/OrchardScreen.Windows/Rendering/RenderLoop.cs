using System.Diagnostics;
using System.Runtime.InteropServices;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Diagnostics;
using OrchardScreen.Desktop.Rendering;
using SharpGen.Runtime;
using Vortice.DXGI;
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace OrchardScreen.Windows.Rendering;

internal sealed class RenderLoop : IDisposable
{
    private readonly Lock inbox = new(), binding = new();
    private List<DirtyBatch> pending = [];
    private readonly AutoResetEvent changed = new(false);
    private readonly ManualResetEvent stop = new(false);
    private readonly Thread thread;
    private readonly RfbSession session;
    private readonly MetricsRecorder? metrics;
    private readonly Action notifyBinding, notifySourceSize;
    private readonly Action<Exception> reportFailure;
    private nint published;
    private bool bound;
    private Viewport presentedView;
    private bool pictureReady;
    private MediaSession? presentedVideo;
    // False while a resize transition draws the old picture: it no longer matches the Mac's coordinates.
    private bool interactive = true;
    internal bool ShowingVideo { get { lock (binding) return bound && presentedVideo is { State: MediaState.Active } && presentedVideo == session.Media; } }
    private bool closed, presentRequested;
    private int width, height, layout, dimensions;
    private DisplayLayout desktop;
    // The render thread disposes retired feeds after it finishes using its current snapshot.
    private VideoFeed? feed;
    private List<VideoFeed>? endedFeeds;
    private MediaSession? video;
    private Action<MediaState>? stateChanged;
    private Framebuffer? completeFramebuffer;
    private FrameSourceSelection sources; // guarded by inbox, snapshotted with pending
    private SurfaceSize surface;
    private ScaleMode mode;
    private double panX, panY;
    private readonly ResizeTransition transition = new();
    private TaskCompletionSource<CapturedPicture?>? pictureRequest; // guarded by inbox

    public RenderLoop(RfbSession session, MetricsRecorder? metrics, Action notifyBinding, Action notifySourceSize, Action<Exception> reportFailure)
    {
        this.session = session;
        this.metrics = metrics;
        this.reportFailure = reportFailure;
        this.notifyBinding = notifyBinding;
        this.notifySourceSize = notifySourceSize;
        thread = new Thread(Run) { Name = "OrchardScreen D3D11", IsBackground = true, Priority = ThreadPriority.AboveNormal };
        lock (inbox)
        {
            session.FrameUpdated += Frame;
            session.LayoutChanged += Layout;
            var framebuffer = session.Framebuffer;
            (width, height) = (framebuffer.Width, framebuffer.Height);
            desktop = session.DesktopLayout;
        }
        session.MediaStarted += Media;
        thread.Start();
        if (session.Media is { } media) Media(media);
    }

    public void SetSurface(SurfaceSize size, ScaleMode scale, double x, double y)
    {
        lock (inbox)
        {
            if (closed || (surface, mode, panX, panY) == (size, scale, x, y)) return;
            (surface, mode, panX, panY) = (size, scale, x, y);
            SignalRenderLocked();
        }
    }

    /// <summary>Match window is about to change the Mac's resolution: keep the picture for a resize transition.</summary>
    public void ExpectResize(bool animate)
    {
        transition.Expect(Stopwatch.GetTimestamp(), animate);
        lock (inbox) if (!closed) SignalRenderLocked();
    }

    /// <summary>A card-sized copy of the next fully drawn picture. Null when the loop closes first.</summary>
    public async Task<CapturedPicture?> CapturePictureAsync(CancellationToken timeout)
    {
        var request = new TaskCompletionSource<CapturedPicture?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = timeout.Register(() => request.TrySetResult(null));
        lock (inbox)
        {
            if (closed) return null;
            pictureRequest?.TrySetResult(null);
            pictureRequest = request;
            SignalRenderLocked();
        }
        return await request.Task.ConfigureAwait(false);
    }

    private TaskCompletionSource<CapturedPicture?>? TakePictureRequest()
    {
        lock (inbox)
        {
            var request = pictureRequest;
            pictureRequest = null;
            return request;
        }
    }

    private void Layout(DisplayLayout next)
    {
        lock (inbox)
        {
            if (closed) return;
            if ((width, height) != (next.Width, next.Height) || desktop.FramebufferRegion.DisplayId != next.FramebufferRegion.DisplayId)
            {
                dimensions++;
                completeFramebuffer = null;
                foreach (var batch in pending) batch.Dispose();
                pending.Clear();
            }
            (width, height) = (next.Width, next.Height);
            desktop = next;
            layout++;
            SignalRenderLocked();
        }
    }

    // Raised on the session reader. Video shows once the canvas holds every strip.
    private void Media(MediaSession media)
    {
        lock (inbox)
        {
            if (closed || media != session.Media || media == video) return;
            EndVideo();
            if (media.State is MediaState.Unavailable or MediaState.Failed) return;
            video = media;
            var framebuffer = session.Framebuffer;
            sources = new(framebuffer);
            feed = new VideoFeed(media, (framebuffer.Width, framebuffer.Height), SignalRender, metrics,
                staged: () => changed.Set());
            stateChanged = state => VideoStateChanged(media, state);
            media.StateChanged += stateChanged;
            SignalRenderLocked();
            // A failure raised before the subscription was missed.
            if (media.State == MediaState.Failed) EndVideo();
        }
    }

    private void SignalRender()
    {
        lock (inbox)
            if (!closed) SignalRenderLocked();
    }

    private void SignalRenderLocked()
    {
        presentRequested = true;
        changed.Set();
    }

    // Raised on whichever thread stopped media, possibly the render thread itself.
    private void VideoStateChanged(MediaSession source, MediaState state)
    {
        if (state != MediaState.Failed) return;
        lock (inbox)
        {
            if (!closed && video == source) EndVideo();
        }
    }

    private void EndVideo()
    {
        if (video is null) return;
        video.StateChanged -= stateChanged;
        (endedFeeds ??= []).Add(feed!);
        feed = null;
        video = null;
        stateChanged = null;
        SignalRenderLocked();
    }

    private void Frame(FrameUpdate update)
    {
        var fb = update.Framebuffer;
        var batch = DirtyBatch.Copy(fb.Bgra.Span, fb.Width, update.Regions);
        lock (inbox)
        {
            if (closed || (width, height) != (fb.Width, fb.Height)) batch.Dispose();
            else
            {
                sources = video is { State: not MediaState.Failed } ? new(fb) : sources.FramebufferUpdated(fb, fb.IsComplete);
                completeFramebuffer = fb.IsComplete ? fb : null;
                pending.Add(batch);
                SignalRenderLocked();
            }
        }
    }

    // Native binding must run on the panel's UI thread. A queued notification
    // borrows only the currently published chain, never a stale COM pointer.
    public void BindOnUI(Action<nint> bind)
    {
        lock (binding)
        {
            bind(published);
            bound = published != 0;
        }
    }

    public (Viewport View, bool Ready) PresentedView
    {
        get { lock (binding) return bound ? (presentedView, pictureReady) : default; }
    }

    public Viewport InputView
    {
        get
        {
            // During a display change the Mac can move the presented display before the next Present.
            lock (binding)
            {
                var layout = session.DesktopLayout;
                bool maps = presentedVideo == null ? layout.StillMaps(presentedView.Region) : layout.StillMapsVideo(presentedView.Region);
                return bound && interactive && maps ? presentedView : default;
            }
        }
    }

    // Only the render thread writes the snapshot. Pointer events can read a new transform
    // immediately, including while the UI is processing a resize or a scrollbar change.
    private void PublishView(Viewport next, MediaSession? source = null, bool takesInput = true, bool ready = false)
    {
        lock (binding)
        {
            interactive = takesInput;
            if (presentedView == next && presentedVideo == source && pictureReady == ready) return;
            pictureReady = ready;
            presentedView = next;
            presentedVideo = source;
        }
        notifySourceSize();
    }

    private void Publish(nint chain)
    {
        if (chain == 0) PublishView(default);
        lock (binding)
        {
            published = chain;
            bound = false;
        }
        notifyBinding();
    }

    private readonly record struct FrameSnapshot(
        List<DirtyBatch> Batches, Framebuffer? CompleteFramebuffer, FrameSourceSelection Sources, VideoFeed? Feed, List<VideoFeed>? Ended,
        SurfaceSize Surface, int Width, int Height, DisplayLayout Desktop,
        ScaleMode Scale, double PanX, double PanY, int Layout, int Dimensions, bool PresentRequested);

    private FrameSnapshot? TakeFrame()
    {
        lock (inbox)
        {
            if (closed) return null;
            var frame = new FrameSnapshot(pending, completeFramebuffer, sources, feed, endedFeeds,
                surface, width, height, desktop, mode, panX, panY, layout, dimensions, presentRequested);
            pending = [];
            endedFeeds = null;
            presentRequested = false;
            return frame;
        }
    }

    private void Run()
    {
        // 会话期间提升 Windows 计时器精度至 1 ms，避免局部条带释放与网络轮询超时被默认 15.6 ms 滴答放大。
        bool highResolutionTimer = timeBeginPeriod(1) == 0;
        try
        {
            using var graphics = new GraphicsState(this);
            while (graphics.RenderNextFrame()) { }
        }
        catch (Exception ex)
        {
            lock (inbox)
            {
                closed = true;
                pictureRequest?.TrySetResult(null);
                pictureRequest = null;
            }
            reportFailure(ex);
        }
        finally
        {
            if (highResolutionTimer) _ = timeEndPeriod(1);
        }
    }

    // Lives on the render thread across DXGI wakes.
    private sealed class GraphicsState(RenderLoop owner) : IDisposable
    {
        private FrameRenderer? gpu;
        private CompositionTarget? target;
        private CpuFrameSource? source;
        private VideoCanvas? canvas;
        private readonly PictureSnapshot snapshot = new();
        private readonly PictureReadback readback = new();
        // Whether the framebuffer texture has received pixels since its size last changed.
        private bool sourceFresh;
        private PresentationRegion? videoRegion; // Where the presented video canvas sits on the Mac.
        private int sourceDimensions = -1, sourceLayout = -1;
        private readonly List<Rectangle> dirty = [];
        // Arrival of each strip's latest upload since the last presentation, indexed by strip; zero when none.
        private long[] stripArrivals = [];
        private long[] stagedArrivals = [];
        private readonly WaitHandle[] work = [owner.stop, owner.changed];
        private WaitHandle[]? display;
        private bool needsPresent, hasPermit, holdLastPresent;

        public bool RenderNextFrame()
        {
            FrameSnapshot? snapshot = null;
            bool consumedVideo = false;
            try
            {
                if (!WaitForWork()) return false;
                snapshot = owner.TakeFrame();
                if (snapshot is not { } frame) return false;
                if (frame.Ended is { } ended) foreach (var retired in ended) retired.Dispose();
                RememberPatches(frame);
                if (frame.Surface.Width <= 0 || frame.Surface.Height <= 0 || frame.Width <= 0 || frame.Height <= 0)
                {
                    owner.PublishView(default);
                    source!.Dispose(); // retain shadow while the panel has no drawable area
                    dirty.Clear();
                    needsPresent = false;
                    return true;
                }

                PrepareTarget(frame.Surface);
                bool committedVideo = false, stagedVideo = false;
                if (frame.Feed?.Take() is { } decoded)
                {
                    consumedVideo = true;
                    committedVideo = UploadVideo(frame.Feed, decoded);
                }
                if (frame.Feed is not null && canvas is { Complete: true } && canvas.Media == frame.Feed.Media &&
                    frame.Feed.TakeStaged(canvas.Generation) is { } staged)
                {
                    consumedVideo = true;
                    stagedVideo = StageVideo(staged);
                }
                if (committedVideo || frame.PresentRequested || needsPresent || dirty.Count > 0 ||
                    frame.Ended is { Count: > 0 } || !stagedVideo)
                    PresentIfReady(frame);
            }
            catch (SharpGenException ex) when (gpu is not null && IsDeviceLost(gpu, ex))
            {
                ReleaseDevice(reset: true, consumedVideo, snapshot?.Feed?.Media);
                holdLastPresent = hasPermit = needsPresent = false;
                dirty.Clear();
                owner.SignalRender();
            }
            finally
            {
                if (snapshot is { } frame) foreach (var batch in frame.Batches) batch.Dispose();
            }
            return true;
        }

        private bool WaitForWork()
        {
            // Present submits the copy; the short timeout polls it even on an idle desktop.
            while (true)
            {
                if (readback.Pending) readback.Poll(gpu!);
                if (needsPresent && hasPermit) return true;
                int timeout = readback.Pending ? 16 : needsPresent ? 500 : Timeout.Infinite;
                int signal = WaitHandle.WaitAny(needsPresent ? display! : work, timeout);
                if (signal == WaitHandle.WaitTimeout)
                {
                    if (!readback.Pending) gpu!.Device.DeviceRemovedReason.CheckError();
                    continue;
                }
                if (needsPresent) hasPermit = signal == 1;
                return signal != 0;
            }
        }

        private void RememberPatches(FrameSnapshot frame)
        {
            if (canvas is not null &&
                (frame.Feed is not null && canvas.Media != frame.Feed.Media ||
                    frame.Sources.SelectVideoCanvas(frame.Feed is not null, canvas.Complete) == VideoCanvasUse.Discard))
            {
                canvas.Dispose();
                canvas = null;
                Array.Clear(stripArrivals);
                Array.Clear(stagedArrivals);
            }
            if (sourceDimensions != frame.Dimensions)
            {
                source?.Dispose();
                source = new(frame.Width, frame.Height);
                dirty.Clear();
                sourceDimensions = frame.Dimensions;
                sourceFresh = false;
            }
            foreach (var batch in frame.Batches)
            {
                sourceFresh = true;
                source!.Remember(batch);
                foreach (var patch in batch.Patches) dirty.Add(patch.Area);
            }
        }

        private void PrepareTarget(SurfaceSize size)
        {
            if (gpu is null)
            {
                gpu = new FrameRenderer(DriverType.Hardware, preferNvdecAdapter: owner.session.MediaRequested);
                if (owner.metrics is not null)
                {
                    using var device = gpu.Device.QueryInterface<IDXGIDevice>();
                    using var adapter = device.GetAdapter();
                    owner.metrics.SetGpuAdapter(adapter.Description.Description);
                }
            }
            if (target is null)
            {
                target = new CompositionTarget(gpu, size);
                display = [owner.stop, target.Ready, owner.changed];
                owner.Publish(target.Chain.NativePointer);
            }
            else target.Resize(gpu, size);
        }

        private bool UploadVideo(VideoFeed frames, DecodedStripBatch decoded)
        {
            try
            {
                bool replacing = canvas is null || canvas.Generation != decoded.Generation || canvas.Media != frames.Media;
                if (replacing) Array.Clear(stagedArrivals);
                if (!VideoCanvas.Upload(gpu!, decoded, ref canvas,
                    reason => frames.RequestSoftwareFallback(decoded.Generation, reason), frames.Media))
                {
                    frames.Media.Stop("The decoded strips do not cover the video canvas.", MediaEndReason.PictureSizeChanged);
                    return false;
                }
                holdLastPresent = false;
                if (decoded.CommitStaged && owner.metrics is not null)
                {
                    if (stagedArrivals.Length > stripArrivals.Length) Array.Resize(ref stripArrivals, stagedArrivals.Length);
                    for (int i = 0; i < stagedArrivals.Length; i++)
                        if (stagedArrivals[i] != 0) stripArrivals[i] = stagedArrivals[i];
                }
                Array.Clear(stagedArrivals);
                RecordArrivals(decoded.Pictures, decoded.CanvasHeight, ref stripArrivals);
                return true;
            }
            catch (VideoUploadException)
            {
                // The host copy also failed. Hold the old presentation until the software generation arrives.
                holdLastPresent = canvas is not null;
                Array.Clear(stripArrivals);
                Array.Clear(stagedArrivals);
                return false;
            }
            finally { foreach (var strip in decoded.Pictures) strip.Picture.Dispose(); }
        }

        private bool StageVideo(DecodedStripBatch staged)
        {
            try
            {
                if (canvas is null || !canvas.Stage(gpu!, staged)) return false;
                RecordArrivals(staged.Pictures, staged.CanvasHeight, ref stagedArrivals);
                return true;
            }
            finally { foreach (var strip in staged.Pictures) strip.Picture.Dispose(); }
        }

        private void RecordArrivals(List<StripPicture> pictures, int canvasHeight, ref long[] destination)
        {
            if (owner.metrics is null) return;
            foreach (var strip in pictures)
            {
                if (strip.Strip * (long)strip.Picture.Height < canvasHeight)
                {
                    if (strip.Strip >= destination.Length) Array.Resize(ref destination, strip.Strip + 1);
                    destination[strip.Strip] = strip.Arrived;
                }
            }
        }

        private void PresentIfReady(FrameSnapshot frame)
        {
            if (holdLastPresent && frame.Sources.SelectVideoCanvas(frame.Feed is not null, complete: true) == VideoCanvasUse.Present)
            {
                needsPresent = false;
                return;
            }
            holdLastPresent = false;
            needsPresent = true;
            if (!hasPermit) hasPermit = target!.Ready.WaitOne(0);
            if (!hasPermit) return;
            lock (owner.inbox)
            {
                if (frame.Layout != owner.layout || owner.closed) return;
            }

            UploadPatches(frame);
            var presentedCanvas = frame.Sources.SelectVideoCanvas(frame.Feed is not null, canvas is { Complete: true }) == VideoCanvasUse.Present
                ? canvas : null;
            (int Width, int Height)? videoSize = presentedCanvas is null ? null : (presentedCanvas.Width, presentedCanvas.Height);
            PresentationRegion region = frame.Desktop.FramebufferRegion;
            if (videoSize is { } shown)
            {
                region = FrameSourceSelection.CanvasRegion(owner.session.PresentedVideoRegion(frame.Desktop, shown),
                    shown, videoRegion, receivingVideo: frame.Feed != null);
            }
            videoRegion = videoSize.HasValue ? region : null;
            var shape = videoSize ?? (frame.Width, frame.Height);
            var view = Viewport.Create(frame.Surface, region, frame.Scale, frame.PanX, frame.PanY, shape);
            // While video is coming, a framebuffer of the new size is only a blank stand-in.
            bool ready = presentedCanvas is not null || frame.Feed is null && sourceFresh;
            var step = owner.transition.Next(Stopwatch.GetTimestamp(), shape, ready, view, frame.Scale);
            if (!owner.transition.HasSnapshot) snapshot.Dispose();
            if (snapshot.View is null) step = step with { Stage = TransitionStage.None };
            DrawFrame(step, presentedCanvas, view);
            // Completeness belongs to the batch we just drew. A later update may already be in the inbox.
            if (step.Stage == TransitionStage.None && ready && !readback.Pending &&
                (presentedCanvas is not null || frame.CompleteFramebuffer is { IsComplete: true } complete &&
                    complete == owner.session.Framebuffer) && owner.TakePictureRequest() is { } request)
                readback.Begin(gpu!, request, () => target!.Chain.GetBuffer<ID3D11Texture2D>(0), PictureRect.Of(view));
            if (step.Capture)
            {
                using var back = target!.Chain.GetBuffer<ID3D11Texture2D>(0);
                if (snapshot.Capture(gpu!, back, step.Rect) is { } copied) owner.transition.Captured(shape, copied);
            }

            long startPresent = owner.metrics is null ? 0 : Stopwatch.GetTimestamp();
            // 正常画面用 syncInterval=0 配合 FlipDiscard 实现 Mailbox 替换，避免错过 VBlank 边缘被锁死一整帧；
            // 仅在窗口缩放过渡动画时保持 syncInterval=1 按刷新率节拍推进。
            target!.Chain.Present(step.Animating ? 1u : 0u, PresentFlags.None).CheckError();
            owner.PublishView(view, presentedCanvas?.Media, takesInput: step.Stage == TransitionStage.None,
                ready: ready && step.Stage == TransitionStage.None);
            if (step.Stage != TransitionStage.Hold)
            {
                owner.metrics?.RecordFramePresented(videoSize, region, stripArrivals, startPresent,
                    presentedCanvas?.Media, presentedCanvas?.Generation ?? 0, ready);
                if (presentedCanvas is not null) Array.Clear(stripArrivals);
            }
            hasPermit = false;
            // A transition depends on the time, so it presents every refresh until it ends.
            needsPresent = step.Animating;
        }

        private void DrawFrame(TransitionFrame step, VideoCanvas? presentedCanvas, Viewport view)
        {
            var output = target!.Target;
            if (step.Stage == TransitionStage.None)
            {
                if (presentedCanvas is not null) gpu!.DrawYuv(output, presentedCanvas, view);
                else gpu!.Draw(output, source!.View!, view);
                return;
            }
            gpu!.Clear(output);
            gpu.DrawPicture(output, snapshot.View!, snapshot.Width, snapshot.Height, step.Rect, 1);
            if (step.Stage == TransitionStage.Hold) return;
            if (presentedCanvas is not null) gpu.DrawPicture(output, presentedCanvas, step.Rect, step.Opacity);
            else gpu.DrawPicture(output, source!.View!, view.SourceWidth, view.SourceHeight, step.Rect, step.Opacity);
        }

        private void UploadPatches(FrameSnapshot frame)
        {
            if (source!.View is null || sourceLayout != frame.Layout)
            {
                source.Bind(gpu!);
                sourceLayout = frame.Layout;
                dirty.Clear();
            }
            else if (dirty.Count > 0)
            {
                DirtyRegion.Coalesce(dirty);
                source.Upload(gpu!, CollectionsMarshal.AsSpan(dirty));
                dirty.Clear();
            }
        }

        private void ReleaseDevice(bool reset, bool consumedVideo, MediaSession? rendering = null)
        {
            readback.Dispose();
            owner.Publish(0);
            target?.Dispose();
            target = null;
            display = null;
            snapshot.Dispose();
            source?.Dispose();
            if (reset)
            {
                var affected = rendering ?? canvas?.Media;
                ReleaseVideoOnDeviceReset(ref canvas, consumedVideo, (message, reason) => affected?.Stop(message, reason));
            }
            else canvas?.Dispose();
            Array.Clear(stripArrivals);
            Array.Clear(stagedArrivals);
            gpu?.Dispose();
            gpu = null;
        }

        public void Dispose() => ReleaseDevice(reset: false, consumedVideo: false);
    }

    internal static void ReleaseVideoOnDeviceReset(ref VideoCanvas? canvas, bool consumedVideo, Action<string, MediaEndReason> stopVideo)
    {
        if (canvas is null && !consumedVideo) return;
        // Release CUDA registrations while the D3D device is still alive. The Mac sends
        // only dirty strips, so the new graphics device needs a full replacement frame.
        canvas?.Dispose();
        canvas = null;
        stopVideo("The graphics device was reset.", MediaEndReason.GraphicsDeviceReset);
    }

    internal static bool IsDeviceLost(FrameRenderer gpu, Exception error) =>
        error is SharpGenException ex && ((uint)ex.ResultCode.Code is 0x887A0005 or 0x887A0006 or 0x887A0007 or 0x887A0020 ||
            gpu.Device.DeviceRemovedReason.Failure);

    public void Dispose()
    {
        session.FrameUpdated -= Frame;
        session.LayoutChanged -= Layout;
        session.MediaStarted -= Media;
        lock (inbox)
        {
            closed = true;
            pictureRequest?.TrySetResult(null);
            pictureRequest = null;
            foreach (var batch in pending) batch.Dispose();
            pending.Clear();
            stop.Set();
        }
        thread.Join();
        if (video is not null) video.StateChanged -= stateChanged;
        feed?.Dispose();
        if (endedFeeds is not null) foreach (var retired in endedFeeds) retired.Dispose();
        changed.Dispose();
        stop.Dispose();
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint period);
}
