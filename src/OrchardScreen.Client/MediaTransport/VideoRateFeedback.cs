using System.Diagnostics;

namespace OrchardScreen.Client;

/// <summary>Receiver feedback for one Apple screen stream. All its strips share a 24 kHz
/// frame clock and one feedback SSRC. Called only by the video receive thread.</summary>
internal sealed class VideoRateFeedback(uint senderSsrc)
{
    internal const int ClockRate = 24000;
    private const double MaximumKbps = 60000; // The mode-7 video profile we offer.
    // 软解模式背压参数：正常上限 10 Mbps，解码排队超过 12 ms 后按斜率平滑下压至最低 4 Mbps。
    private const double SoftDecodeCeilingKbps = 10000;
    private const double SoftDecodeFloorKbps = 4000;
    private const double SoftDecodeTargetDelayMs = 12;
    private const double SoftDecodeThrottleSlopeKbpsPerMs = 125;
    private const double SoftDecodeDecayDelaySeconds = 0.2;
    private readonly Dictionary<uint, PacketTrain> trains = [];
    private long received, wireTotal, echoArrived, echoPacketCount, lastArrival;
    private uint echoTimestamp;
    private double queueSeconds, deliveryFraction = 1, capacityKbps;
    private bool stable, sampled, softwareDecode;
    private double olderSample, previousSample, decodeDelaySeconds;
    private long decodeSampleTimestamp, lastBuildTimestamp;
    internal long? LastSampleTimestamp { get; private set; }

    internal int RateKbps => ComputeRateKbps(EffectiveDecodeExcessSeconds(EffectiveNow()));
    internal int QueueDelayUnits => ComputeQueueDelayUnits(EffectiveDecodeExcessSeconds(EffectiveNow()));

    internal void SetSoftwareDecode(bool enabled)
    {
        softwareDecode = enabled;
        if (!enabled)
        {
            decodeDelaySeconds = 0;
            decodeSampleTimestamp = 0;
        }
    }

    internal void RecordSoftwareDecodeDelay(double delaySeconds, long now)
    {
        if (!softwareDecode || delaySeconds < 0 || !double.IsFinite(delaySeconds)) return;
        if (decodeSampleTimestamp == 0 || now <= decodeSampleTimestamp ||
            (now - decodeSampleTimestamp) / (double)Stopwatch.Frequency >= 1.0)
        {
            decodeDelaySeconds = delaySeconds;
        }
        else
        {
            // 上升快速跟踪以防队列雪崩，下降平滑回落以减少码率震荡。
            double alpha = delaySeconds > decodeDelaySeconds ? 0.5 : 0.15;
            decodeDelaySeconds += alpha * (delaySeconds - decodeDelaySeconds);
        }
        decodeSampleTimestamp = now;
    }

    private long EffectiveNow() => lastBuildTimestamp > decodeSampleTimestamp ? lastBuildTimestamp : decodeSampleTimestamp;

    private double EffectiveDecodeExcessSeconds(long now)
    {
        if (!softwareDecode || decodeSampleTimestamp == 0 || decodeDelaySeconds <= 0) return 0;
        double current = decodeDelaySeconds;
        if (now > decodeSampleTimestamp)
        {
            double idleSeconds = (now - decodeSampleTimestamp) / (double)Stopwatch.Frequency;
            if (idleSeconds >= 1.2) current = 0;
            else if (idleSeconds > SoftDecodeDecayDelaySeconds)
                current *= Math.Pow(0.5, (idleSeconds - SoftDecodeDecayDelaySeconds) / SoftDecodeDecayDelaySeconds);
        }
        return Math.Max(0, current - SoftDecodeTargetDelayMs / 1000.0);
    }

    private int ComputeRateKbps(double decodeExcessSeconds)
    {
        double rate = capacityKbps * deliveryFraction;
        if (softwareDecode && rate > 0)
        {
            double cap = Math.Clamp(
                SoftDecodeCeilingKbps - decodeExcessSeconds * 1000.0 * SoftDecodeThrottleSlopeKbpsPerMs,
                SoftDecodeFloorKbps, SoftDecodeCeilingKbps);
            rate = Math.Min(rate, cap);
        }
        return (int)(rate / 8) * 8;
    }

    private int ComputeQueueDelayUnits(double decodeExcessSeconds) =>
        (int)Math.Min(ushort.MaxValue, Math.Round((queueSeconds + decodeExcessSeconds) * 8192));

    private sealed class PacketTrain
    {
        public uint Timestamp;
        public ulong LastIndex;
        public long Started, StartBytes, StartCount;
    }

    internal void Packet(uint source, uint timestamp, ulong index, long arrived, int wireBytes, bool marker)
    {
        // After a whole RR interval without RTP, timing no longer distinguishes a paused
        // screen clock from network delay. Keep capacity and reanchor to the new burst.
        bool freshClock = received == 0 || arrived - lastArrival >= Stopwatch.Frequency;
        lastArrival = arrived;
        int advance = unchecked((int)(timestamp - echoTimestamp));
        if (freshClock || advance > 0)
        {
            if (freshClock)
            {
                queueSeconds = 0;
                deliveryFraction = 1;
                olderSample = previousSample = 0;
                trains.Clear();
            }
            else
            {
                double sentInterval = advance / (double)ClockRate;
                double arrivalInterval = (arrived - echoArrived) / (double)Stopwatch.Frequency;
                queueSeconds = Math.Max(0, queueSeconds + arrivalInterval - sentInterval);
                // When more than a frame has queued, burst speed alone overstates what is
                // being delivered on time. Restore the full estimate when the queue drains.
                if (queueSeconds <= sentInterval) deliveryFraction = 1;
                else if (arrivalInterval > sentInterval)
                    deliveryFraction = Math.Min(deliveryFraction, sentInterval / arrivalInterval);
            }
            sampled = false;
            echoArrived = arrived;
            echoTimestamp = timestamp;
            echoPacketCount = received;
        }
        received++;
        wireTotal += wireBytes;
        if (timestamp != echoTimestamp) return; // A late strip still counts as a received packet.

        if (!trains.TryGetValue(source, out var train))
            trains.Add(source, train = new());
        if (train.StartCount > 0 && index <= train.LastIndex) return;
        if (train.StartCount == 0 || train.Timestamp != timestamp || index != train.LastIndex + 1)
        {
            train.Timestamp = timestamp;
            train.Started = arrived;
            train.StartCount = received;
            train.StartBytes = wireTotal; // First packet anchors time, exclude its bytes.
        }
        train.LastIndex = index;
        // After a rate cut, a strip can shrink to just two fragments. Count
        // interleaved packets toward the minimum span as well as the byte total.
        // Each canvas contributes at most one sample. A single coalesced burst
        // can otherwise look like four independent capacity increases.
        if (!marker || sampled || received - train.StartCount < 3 || arrived <= train.Started) return;
        sampled = true;

        // Count the wire bytes of interleaved strips, too: they share the same link.
        // A static screen or a single datagram offers no packet-spacing measurement.
        double seconds = (arrived - train.Started) / (double)Stopwatch.Frequency;
        double raw = Math.Min(MaximumKbps, (wireTotal - train.StartBytes) * 8.0 / (1000 * seconds));
        LastSampleTimestamp = arrived;
        // Median of three bounds a single compressed burst or delayed marker.
        double sample = olderSample == 0 ? raw
            : Math.Clamp(raw, Math.Min(olderSample, previousSample), Math.Max(olderSample, previousSample));
        (olderSample, previousSample) = (previousSample, raw);
        stable = capacityKbps > 0 && (int)(raw / 8) == (int)(capacityKbps / 8) &&
            (int)(sample / 8) == (int)(raw / 8);
        // Follow reductions immediately and increase gradually. Once within one
        // encodable rate step, finish the increase instead of rounding down forever.
        capacityKbps = capacityKbps == 0 || sample <= capacityKbps + 8
            ? sample : capacityKbps + (sample - capacityKbps) / 4;
    }

    internal byte[]? Build(long now)
    {
        if (received == 0) return null;
        lastBuildTimestamp = now;
        double decodeExcess = EffectiveDecodeExcessSeconds(now);
        var packet = new byte[32];
        Wire.Put32(packet, 0, 0x80cc0007); // RTCP APP, subtype zero, eight words.
        Wire.Put32(packet, 4, senderSsrc);
        "RCTL"u8.CopyTo(packet.AsSpan(8));
        Wire.Put32(packet, 12, 0x85000004); // Feedback-only video profile. Byte/audio counters stay zero.
        Wire.Put16(packet, 16, (int)(echoTimestamp >> 8) & 0xffff);
        double holdMs = (now - echoArrived) * 1000.0 / Stopwatch.Frequency;
        Wire.Put16(packet, 22, (int)Math.Clamp(holdMs, 0, ushort.MaxValue));
        Wire.Put16(packet, 24, (int)((long)(now * (1024.0 / Stopwatch.Frequency)) & 0xffff));
        Wire.Put16(packet, 26, ComputeQueueDelayUnits(decodeExcess));
        Wire.Put16(packet, 28, (int)(echoPacketCount & 0xfff)); // Per-source loss is reported by RR.
        int rate = ComputeRateKbps(decodeExcess);
        Wire.Put16(packet, 30, stable && deliveryFraction == 1 && decodeExcess == 0 && rate > 0 ? rate | 1 : rate);
        return packet;
    }
}
