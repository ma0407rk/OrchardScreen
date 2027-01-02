using System.Diagnostics;

namespace OrchardScreen.Client.Tests;

public class VideoRateFeedbackTests
{
    private static long Milliseconds(double value) => (long)Math.Round(value * Stopwatch.Frequency / 1000);

    [Fact]
    public void ReportEchoesFirstPacketOfFrameAcrossStripsAndTimestampWrap()
    {
        var feedback = new VideoRateFeedback(0x12345678);
        Assert.Null(feedback.Build(0));
        feedback.Packet(10, 0xffff_f000, 123, Milliseconds(1000), 500, true);
        feedback.Packet(11, 0xffff_f000, 50000, Milliseconds(1010), 500, true);
        feedback.Packet(10, 0x200, 124, Milliseconds(1192), 500, true); // 4608 ticks at 24 kHz
        feedback.Packet(11, 0xffff_f000, 49999, Milliseconds(1210), 500, true);
        feedback.Packet(11, 0x200, 50001, Milliseconds(1220), 500, true);
        var report = Assert.IsType<byte[]>(feedback.Build(Milliseconds(1250)));
        Assert.Equal(32, report.Length);
        Assert.Equal(0x80cc0007u, Wire.U32(report));
        Assert.Equal(0x12345678u, Wire.U32(report, 4));
        Assert.Equal("RCTL"u8.ToArray(), report[8..12]);
        Assert.Equal(0x85000004u, Wire.U32(report, 12));
        Assert.Equal(2, Wire.U16(report, 16)); // low-precision echoed RTP timestamp
        Assert.Equal(58, Wire.U16(report, 22)); // elapsed since the first packet carrying that timestamp
        Assert.Equal(1280, Wire.U16(report, 24)); // feedback send time in 1/1024 s
        Assert.Equal(0, Wire.U16(report, 26)); // no queue growth
        Assert.Equal(2, Wire.U16(report, 28)); // two packets before the echoed frame
        Assert.Equal(0, Wire.U16(report, 30)); // single-packet pictures provide no capacity sample
    }

    [Theory]
    [InlineData(0.1, 60000)] // 96 Mbps capped by the video profile
    [InlineData(1, 9600)]
    public void CapacityComesFromWireBytesBetweenPacketsAndSurvivesIdle(double spacingMs, int expectedKbps)
    {
        var feedback = new VideoRateFeedback(1);
        for (int i = 0; i < 6; i++)
            feedback.Packet(50, 400, (ulong)i, Milliseconds(200 + i * spacingMs), 1200, i == 5);
        Assert.InRange(Wire.U16(feedback.Build(Milliseconds(210))!, 30), expectedKbps - 8, expectedKbps + 1);
        feedback.Packet(50, 800, 6, Milliseconds(217), 160, true);
        Assert.InRange(Wire.U16(feedback.Build(Milliseconds(5000))!, 30), expectedKbps - 8, expectedKbps + 1);
        Assert.Equal(Milliseconds(200 + 5 * spacingMs), feedback.LastSampleTimestamp);
    }

    [Fact]
    public void DelayedFramesReportQueueGrowthEvenWhenPacketsArriveInFastBursts()
    {
        var feedback = new VideoRateFeedback(1);
        for (int frame = 0; frame < 2; frame++)
            for (int packet = 0; packet < 6; packet++)
                feedback.Packet(1, (uint)(24000 + frame * 480), (ulong)(frame * 6 + packet),
                    Milliseconds(1000 + frame * 80 + packet * 0.1), 1200, packet == 5);
        var report = feedback.Build(Milliseconds(1081))!;
        Assert.InRange(Wire.U16(report, 26), 490, 493); // 60 ms × 8192
        Assert.True(Wire.U16(report, 30) < 60000);

        // Four queued frames arrive in 8 ms, each as interleaved strips.
        for (int frame = 2; frame < 6; frame++)
            for (int i = 0; i < 8; i++)
                feedback.Packet((uint)(i % 2 + 1), (uint)(24000 + frame * 480),
                    (ulong)(12 + 1000 * (i % 2) + (frame - 2) * 4 + i / 2),
                    Milliseconds(1082 + (frame - 2) * 2 + i * 0.1), 1200, i >= 6);
        var drained = feedback.Build(Milliseconds(1110))!;
        Assert.Equal(0, Wire.U16(drained, 26));
        Assert.InRange(Wire.U16(drained, 30), 60000, 60001);
    }

    [Fact]
    public void SmallInterleavedPicturesRevealACapacityIncrease()
    {
        var feedback = new VideoRateFeedback(1);
        for (int frame = 0; frame < 40; frame++)
        {
            // Each strip shrinks below four packets after the sender backs off.
            int count = frame == 0 ? 16 : 8;
            for (int i = 0; i < count; i++)
                feedback.Packet((uint)(10 + i % 4), (uint)(frame * 960),
                    (ulong)(frame == 0 ? i / 4 : 4 + (frame - 1) * 2 + i / 4),
                    Milliseconds(100 + frame * 40 + i * (frame == 0 ? 1.5 : 0.4)), 1200, i >= count - 4);
        }
        Assert.InRange(feedback.RateKbps, 23000, 24000);
    }

    [Fact]
    public void ADelayedMarkerAloneDoesNotCutCapacityButASecondSlowTrainDoes()
    {
        var feedback = new VideoRateFeedback(1);
        void Train(int frame, double spacing)
        {
            for (int i = 0; i < 4; i++)
                feedback.Packet(1, (uint)(frame * 960), (ulong)(4 * frame + i),
                    Milliseconds(100 + 40 * frame + i * spacing), 1200, i == 3);
        }
        Train(0, 1);
        Train(1, 1);
        Train(2, 3);
        Assert.Equal(9600, feedback.RateKbps);
        Assert.Equal(0, Wire.U16(feedback.Build(Milliseconds(190))!, 30) & 1);
        Train(3, 3);
        Assert.Equal(3200, feedback.RateKbps);
        Train(40, 4); // Idle clears the sampling history.
        Assert.Equal(2400, feedback.RateKbps);
    }

    [Fact]
    public void OneBatchedCanvasCannotRaiseAllSubsequentShortTrainEstimates()
    {
        var feedback = new VideoRateFeedback(1);
        void Canvas(int frame, double spacing)
        {
            for (int i = 0; i < 8; i++)
                feedback.Packet((uint)(10 + i % 4), (uint)(frame * 960),
                    (ulong)(frame * 2 + i / 4), Milliseconds(100 + frame * 40 + i * spacing), 1200, i >= 4);
        }
        Canvas(0, 1.2);
        Canvas(1, 1.2);
        Canvas(2, 0.1);
        Canvas(3, 1.2);
        Assert.Equal(8000, feedback.RateKbps);
        Canvas(4, 2.4);
        Canvas(5, 2.4);
        Assert.Equal(4000, feedback.RateKbps);
    }

    [Fact]
    public void InterleavedStripsShareTheLinksBandwidth()
    {
        var feedback = new VideoRateFeedback(1);
        for (int i = 0; i < 8; i++)
            feedback.Packet((uint)(i % 2), 400, (ulong)(1000 * (i % 2) + i / 2),
                Milliseconds(200 + i), 1200, i >= 6);
        Assert.InRange(Wire.U16(feedback.Build(Milliseconds(215))!, 30), 9592, 9601);
    }

    [Fact]
    public void FirstFrameAfterSilenceReanchorsTimingIfTheSenderPausedItsClock()
    {
        var feedback = new VideoRateFeedback(2);
        for (int sample = 0; sample < 2; sample++)
            for (int i = 0; i < 6; i++)
                feedback.Packet(10, (uint)(400 + sample * 400), (ulong)(6 * sample + i),
                    Milliseconds(100 + sample * 3000 + i * 0.1), 1200, i == 5);
        var resumed = feedback.Build(Milliseconds(3120))!;
        Assert.Equal(0, Wire.U16(resumed, 26));
        Assert.InRange(Wire.U16(resumed, 30), 60000, 60001);
    }

    [Fact]
    public void SustainedFasterPacketDeliveryCanReachTheProfilesCeiling()
    {
        var feedback = new VideoRateFeedback(3);
        for (int frame = 0; frame < 100; frame++)
            for (int i = 0; i < 6; i++)
                feedback.Packet(10, (uint)(frame * 480), (ulong)(frame * 6 + i),
                    Milliseconds(100 + frame * 20 + i * (frame == 0 ? 1.0 : 0.1)), 1200, i == 5);
        Assert.Equal(60001, Wire.U16(feedback.Build(Milliseconds(2100))!, 30));
    }

    [Fact]
    public void SoftwareDecodeBackpressurePreservesFullRateWhenCalmAndThrottlesOnQueueing()
    {
        var feedback = new VideoRateFeedback(4);
        feedback.SetSoftwareDecode(true);
        for (int i = 0; i < 6; i++)
            feedback.Packet(10, 480, (ulong)i, Milliseconds(100 + i * 0.1), 1200, i == 5);

        // 软解正常耗时（<= 25 ms）时保持原版 60 Mbps 上限且不增加额外队列延迟，保障 4:4:4 清晰度。
        feedback.RecordSoftwareDecodeDelay(0.015, Milliseconds(115));
        var calm = feedback.Build(Milliseconds(118))!;
        Assert.Equal(0, Wire.U16(calm, 26));
        Assert.InRange(Wire.U16(calm, 30), 60000, 60001);

        // 软解排队升至 90 ms 时，平滑后超过 77 ms（超出 25 ms 阈值 52+ ms），上报排队延迟并压低至保底 8 Mbps，同时清除稳定位。
        feedback.RecordSoftwareDecodeDelay(0.090, Milliseconds(130));
        feedback.RecordSoftwareDecodeDelay(0.090, Milliseconds(140));
        feedback.RecordSoftwareDecodeDelay(0.090, Milliseconds(150));
        feedback.RecordSoftwareDecodeDelay(0.090, Milliseconds(160));
        feedback.RecordSoftwareDecodeDelay(0.090, Milliseconds(170));
        var throttled = feedback.Build(Milliseconds(175))!;
        Assert.True(Wire.U16(throttled, 26) > 450);
        Assert.Equal(8000, Wire.U16(throttled, 30)); // bit 0 = 0（非稳定态）

        // 画面静止超过 0.9 s 后背压自动衰减归零，恢复满速 60 Mbps 精修画质。
        var recovered = feedback.Build(Milliseconds(1200))!;
        Assert.Equal(0, Wire.U16(recovered, 26));
        Assert.InRange(Wire.U16(recovered, 30), 60000, 60001);

        // 切换回硬件解码（NVDEC）时始终保持原始 60 Mbps 行为。
        feedback.SetSoftwareDecode(false);
        var hardware = feedback.Build(Milliseconds(1210))!;
        Assert.Equal(0, Wire.U16(hardware, 26));
        Assert.InRange(Wire.U16(hardware, 30), 60000, 60001);
    }
}
