using System.Diagnostics;
using OrchardScreen.Client;
using OrchardScreen.Desktop.FileTransfer;

namespace OrchardScreen.Desktop.Input;

// One consumer keeps keys, button transitions, scroll events and moves in order.
internal sealed class InputSender
{
    // 4 ms 合并窗口（约 250 Hz 上限）：首包零等待，仅对 500-1000 Hz 高频连续移动合并发送。
    private static readonly long MoveCoalesceTicks = Stopwatch.Frequency / 250;
    private readonly RfbSession session;
    private readonly FileTransfers? transfers;
    private readonly Func<PresentationRegion> presentedRegion;
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public InputQueue Queue { get; }

    public InputSender(RfbSession session, Func<PresentationRegion> presentedRegion, FileTransfers? transfers = null)
    {
        this.session = session;
        this.transfers = transfers;
        this.presentedRegion = presentedRegion;
        Queue = new();
        // 专用输入发送线程在 Windows 上提升为 AboveNormal，避免高负载软解时输入事件在 ThreadPool 排队。
        var worker = new Thread(Send) { Name = "OrchardScreen input", IsBackground = true };
        if (OperatingSystem.IsWindows()) worker.Priority = ThreadPriority.AboveNormal;
        worker.Start();
    }

    private void Send()
    {
        long lastMoveSent = 0;
        InputMessage? lastSentMove = null;
        try
        {
            while (true)
            {
                var m = Queue.Next().AsTask().GetAwaiter().GetResult();
                if (m.Kind == InputKind.End) return;
                if (InputQueue.CanCoalesce(m))
                {
                    if (lastMoveSent != 0)
                        Queue.CoalesceMove(ref m, lastMoveSent + MoveCoalesceTicks);
                    if (m.Kind == InputKind.Move && lastSentMove == m) continue;
                }
                else
                {
                    lastMoveSent = 0;
                    lastSentMove = null;
                }

                if (m.Kind == InputKind.Key) session.SendKeyAsync(m.Symbol, m.Down).AsTask().GetAwaiter().GetResult();
                else if (m.Kind == InputKind.DragCancel) session.SendDragCancelAsync(m.DragId).AsTask().GetAwaiter().GetResult();
                else if (m.Global is { } point)
                {
                    try { SendGlobal(m, point).AsTask().GetAwaiter().GetResult(); }
                    // A global message can outlive the combined coordinates it requires.
                    catch (InvalidOperationException error) when (error is not ObjectDisposedException) { continue; }
                    if (InputQueue.CanCoalesce(m))
                    {
                        lastMoveSent = Stopwatch.GetTimestamp();
                        lastSentMove = m.Kind == InputKind.Move ? m : null;
                    }
                }
                // A plain move from a superseded picture is dropped. Button, wheel and drag events still go out
                // where the user aimed in the picture they saw, so a press already sent always gets its release.
                else if (m.Kind == InputKind.DragMove && m.DragId != 0)
                {
                    bool writable = m.Region.LogicalWidth > 0;
                    if (writable) SendPointer(m).AsTask().GetAwaiter().GetResult();
                    transfers?.OnRelease(m.DragId, written: writable);
                }
                else if (m.Region.LogicalWidth <= 0 || m.Kind == InputKind.Move && m.Region != presentedRegion()) continue;
                else if (m.Kind == InputKind.DragEnter)
                {
                    // Too many names for one pasteboard: the drag doesn't start, and the drop times out as not accepted.
                    try { session.SendDragEnterAsync(m.DragId, m.Items).AsTask().GetAwaiter().GetResult(); }
                    catch (ArgumentException) { }
                }
                else
                {
                    SendPointer(m).AsTask().GetAwaiter().GetResult();
                    if (InputQueue.CanCoalesce(m))
                    {
                        lastMoveSent = Stopwatch.GetTimestamp();
                        lastSentMove = m.Kind == InputKind.Move ? m : null;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.Sockets.SocketException)
        {
            // The session read loop owns disconnect reporting.
        }
        finally
        {
            transfers?.Detach();
            finished.TrySetResult();
        }
    }

    private ValueTask SendGlobal(InputMessage m, GlobalPoint point) => m.Kind switch
    {
        InputKind.Wheel => session.SendGlobalScrollAsync(point, m.Buttons, m.Scroll.X, m.Scroll.Y, m.Scroll.Unit, m.RefreshDragPosition),
        InputKind.DragMove => session.SendGlobalDragPointerAsync(point, m.Buttons),
        _ => session.SendGlobalPointerAsync(point, m.Buttons)
    };

    private ValueTask SendPointer(InputMessage m)
    {
        if (m.Kind == InputKind.DragMove) return session.SendDragPointerAsync(m.X, m.Y, m.Buttons, region: m.Region);
        if (m.Kind == InputKind.Wheel)
            return session.SendScrollAsync(m.X, m.Y, m.Buttons, m.Scroll.X, m.Scroll.Y, m.Scroll.Unit, m.RefreshDragPosition, region: m.Region);
        return session.SendPointerAsync(m.X, m.Y, m.Buttons, region: m.Region);
    }

    /// <summary>Ends the queue after the messages already added. The task completes once they are written.</summary>
    public Task Close()
    {
        Queue.Add(new(InputKind.End, 0, 0, 0, 0, false));
        return finished.Task;
    }
}
