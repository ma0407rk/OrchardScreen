using System.Globalization;
using OrchardScreen.Client;
using OrchardScreen.Client.Tests;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
if (args.Length is not (2 or 4) || args[0] is not ("dev" or "validation" or "stress" or "test"))
    throw new ArgumentException("Use dev|validation|stress|test output.csv [profile seed]");

Profile[] profiles = args[0] == "test" ?
[
    new("downstairs", 40, 4, 15, t => 27 - Math.Min(4, (int)t) * 5, 75, 11000, 16000,
        Jitter: 2300, FeedbackLoss: 0.06, Gain: 0.22),
    new("cross-traffic", 60, 4, 14, t => t % 1.2 < 0.23 ? 8 : 32, 85, 9000, 25000,
        Fifo: 9600, Loss: 0.00022, Gain: 0.17),
    new("coalesced", 60, 4, 5, t => 12 + 4 * Math.Sin(t * 3), 120, 23000, 27000,
        Batch: 3700, Jitter: 150, Gain: 0.25),
    new("split-path", 40, 4, 14, _ => 37, 60, 21000, 14000, Jitter: 1800,
        Tail: 0.005, Delay: 23000, Gain: 0),
    new("tunnel", 24, 1, 9, t => t is > 3 and < 4.5 ? 8 : 20, 180, 27000, 40000,
        Outage: t => t is > 3 and < 3.72, Loss: 0.00025, FeedbackLoss: 0.22, Gain: 0.16),
    new("mobile", 60, 4, 11, t => 13 + 6 * Math.Sin(t * 5.2) + 2 * Math.Cos(t * 2), 90, 21000, 46000,
        Fifo: 6400, Jitter: 600, Tail: 0.0009, Delay: 29000, FeedbackLoss: 0.1, Gain: 0.08),
    new("asymmetric", 30, 4, 12, _ => 23, 105, 19000, 145000, Loss: 0.00055,
        FeedbackLoss: 0.39, KeyScale: 3.3, Gain: 0),
    new("paced-wan", 40, 4, 8, _ => 18, 100, 36000, 27000, Pace: 0.66, Batch: 2800,
        Outage: t => t % 1.04 is > 0.73 and < 0.745, Gain: 0.1),
    new("ordered", 24, 4, 14, _ => 47, 100, 9000, 17000, Pace: 0.25, Fifo: 8000, Gain: 0.12),
    new("lossy", 60, 1, 10, _ => 25, 80, 10000, 12000, Loss: 0.0022,
        Tail: 0.001, Delay: 11000, KeyScale: 1.8),
    new("high-rtt", 30, 4, 7, _ => 17, 170, 72000, 165000, Loss: 0.00055,
        Fifo: 7500, KeyScale: 4.1, Gain: 0.13),
    new("hotspot", 50, 4, 12, t => t % 1.7 < 0.85 ? 19 : 13, 60, 8000, 23000,
        Jitter: 8000, Tail: 0.002, Delay: 15000, FeedbackLoss: 0.07, Gain: 0.4)
] : args[0] == "stress" ?
[
    new("commute", 60, 4, 16, t => 15 + 9 * Math.Cos(t * 2.7), 95, 23000, 45000,
        Jitter: 800, Tail: 0.003, Delay: 24000, FeedbackLoss: 0.12, Gain: 0.21),
    new("bonded", 50, 4, 12, _ => 31, 80, 34000, 17000, Tail: 0.012, Delay: 19000, Gain: 0),
    new("radio", 30, 1, 8, t => t % 2 < 1.3 ? 14 : 7, 110, 27000, 23000,
        Batch: 6000, Loss: 0.0006, Gain: 0.12),
    new("handover", 60, 4, 10, _ => 22, 100, 24000, 36000, Jitter: 3500,
        Outage: t => t % 2.9 is > 1.2 and < 1.53, FeedbackLoss: 0.35, Gain: 0),
    new("deep-queue", 30, 4, 14, t => t is > 1.45 and < 4.8 ? 5 : 27, 260, 30000, 75000,
        Jitter: 400, Gain: 0.32),
    new("return-loss", 50, 1, 9, _ => 16, 80, 13000, 82000, Loss: 0.001,
        FeedbackLoss: 0.53, Gain: 0, KeyScale: 2.2),
    new("competing", 50, 4, 13, t => t % 1.5 < 0.42 ? 6 : 23, 50, 12000, 19000,
        Jitter: 1600, Gain: 0.5),
    new("satellite", 30, 4, 7, _ => 18, 140, 84000, 125000, Tail: 0.002, Delay: 34000,
        Loss: 0.00035, Gain: 0.08),
    new("wide-burst", 30, 1, 19, _ => 52, 100, 6000, 10000, Tail: 0.002, Delay: 27000, Gain: 0),
    new("office", 50, 4, 15, _ => 43, 75, 7500, 9000, Jitter: 500, Gain: 0.28),
    new("paced-fifo", 50, 4, 8, t => t < 3 ? 20 : 28, 65, 18000, 14000, Pace: 0.72,
        Fifo: 14000, Gain: 0.15),
    new("bursts", 30, 4, 9, _ => 25, 85, 15000, 37000, Fifo: 8500,
        Outage: t => t % 0.79 is > 0.45 and < 0.456, FeedbackLoss: 0.18),
    new("long-idr", 30, 4, 8, _ => 14, 220, 61000, 115000, Loss: 0.0004,
        Gain: 0.15, KeyScale: 5.2)
] :
[
    new("lan", 60, 4, 12, _ => 50, 80, 2000, 2000),
    new("jitter", 60, 4, 12, _ => 32, 80, 8000, 8000, Jitter: 4500),
    new("reorder", 60, 4, 11, _ => 24, 70, 9000, 9000, Tail: 0.007, Delay: 17000),
    new("loss", 60, 4, 12, _ => 26, 70, 12000, 12000, Loss: 0.0008),
    new("blackout", 60, 4, 12, _ => 24, 70, 17000, 17000,
        Outage: t => t % 2.5 is > 1 and < 1.16, FeedbackLoss: 0.18),
    new("step", 60, 4, 12, t => t is > 2 and < 5 ? 6 : 24, 65, 10000, 10000),
    new("wifi", 60, 4, 12, _ => 16, 70, 15000, 15000, Jitter: 1500, Tail: 0.002,
        Delay: 15000, Loss: 0.00035, FeedbackLoss: 0.1),
    new("uplink", 30, 1, 8, _ => 13, 100, 20000, 20000, Loss: 0.0007, FeedbackLoss: 0.25),
    new("paced", 60, 4, 9, _ => 30, 70, 12000, 12000, Pace: 0.6, Fifo: 4000),
    new("distant", 30, 4, 8, _ => 15, 140, 57000, 97000, Loss: 0.00045,
        KeyScale: 4.5, FeedbackLoss: 0.08)
];

int firstSeed = args[0] switch { "dev" => 101, "stress" => 73001, "test" => 974101, _ => 1501 };
var runs = from p in profiles
           from seed in Enumerable.Range(firstSeed, args[0] == "dev" ? 8 : 24)
           where args.Length == 2 || (args[2] == p.Name && int.Parse(args[3]) == seed)
           select (p, seed);
var rows = runs.AsParallel().AsOrdered().WithDegreeOfParallelism(4)
    .Select(x => Play(x.p, x.seed, args.Length == 4)).ToArray();
if (rows.Length == 0) throw new ArgumentException("Unknown profile or seed");
File.WriteAllLines(args[1], [
    "profile,seed,timely,stale,useful,p95ms,maxGapMs,fir,keys,recoveries,ended,mbps,drops,late,expired,window,rateError,rateSamples",
    .. rows]);

static string Play(Profile p, int seed, bool trace)
{
    const int seconds = 8, wire = 1200, horizon = seconds * 1_000_000;
    int frames = seconds * p.Fps;
    var random = new Random(Mix(seed));
    // Vary the path and motion by run. Re-seed each frame so an extra IDR cannot
    // shift the network random sequence for the remainder of a comparison.
    double scale = 0.85 + 0.30 * random.NextDouble();
    double phase = random.NextDouble() * 6.28;
    double offset = random.NextDouble() * 0.45;
    double Time(int us) => us / 1e6 + offset;
    int Capacity(int us) => (int)(p.Mbps(Time(us)) * scale * 125000);
    int fifo = 0;
    int? Arrival(int us)
    {
        if (p.Outage?.Invoke(Time(us)) == true) return null;
        if (p.Batch > 0) us = (us + p.Batch - 1) / p.Batch * p.Batch;
        if (p.Fifo > 0)
            us = fifo = Math.Max(fifo, us + (int)(p.Fifo * (1 + Math.Sin(97 * Time(us))) / 2));
        return us;
    }
    using var link = new VideoTestLink { MaxQueueUs = p.QueueMs * 1000, CapacityAt = Capacity, PathArrival = Arrival };
    link.Pictures.RequireInitialCanvas();
    int Capture(int frame) => frame * 1_000_000 / p.Fps;
    var sequences = new ushort[p.Strips];
    var sizes = new int[frames];
    var budget = new int[frames];
    var delays = new List<int>();
    int last = 0, stale = 0, freshUntil = 150000, longest = 0, timely = 0, useful = 0;
    int current = -1, generation = -1, mask = 0, lastComplete = -1;
    void Trace(int us, string message)
    {
        if (trace) Console.Error.WriteLine($"{us / 1000.0,9:F2} {message}");
    }
    void AdvanceAge(int time)
    {
        stale += Math.Max(0, time - Math.Max(last, freshUntil));
        longest = Math.Max(longest, time - last);
        last = time;
    }
    link.OnPicture = (us, unit) =>
    {
        int frame = unit.Don / p.Strips;
        if (generation != unit.Generation || current != frame)
        {
            (generation, current, mask) = (unit.Generation, frame, 0);
        }
        mask |= 1 << unit.Strip;
        if (mask != (1 << p.Strips) - 1) return;
        Assert.True(frame > lastComplete);
        lastComplete = frame;
        link.Pictures.ConfirmCanvas(generation);
        AdvanceAge(Math.Min(horizon, us));
        freshUntil = Capture(frame) + 150000;
        int delay = us - Capture(frame);
        delays.Add(delay);
        if (delay <= 120000)
        {
            timely++;
            useful += Math.Min(sizes[frame], budget[frame]);
        }
        if (trace) Trace(us, $"canvas {frame} gen={generation} delay={delay / 1000.0:F1}");
    };

    var requests = new Queue<int>();
    int rateIndex = 0, keys = 0, packets = 0;
    double target = p.Demand, error = 0;
    int samples = 0;
    // Shared reverse-path fades in 10 ms slots, independent of the number of requests.
    bool FeedbackLost(int us) => new Random(Mix(seed ^ (us / 10000 * 7919))).NextDouble() < p.FeedbackLoss;
    link.OnRefresh = us =>
    {
        bool lost = FeedbackLost(us);
        if (!lost) requests.Enqueue(us + p.ReverseUs);
        if (trace) Trace(us, lost ? "FIR lost" : "FIR");
    };

    for (int f = 0; f < frames; f++)
    {
        int now = Capture(f);
        budget[f] = Math.Max(p.Strips, (int)Math.Round(p.Demand * 1e6 / (8 * wire * p.Fps)
            * (1 + 0.24 * Math.Sin(phase + f * 0.13))));
        if (link.EndReason != null) continue; // Still charge for all missed frames.
        link.AdvanceTo(now, tickAtEnd: false);
        if (link.EndReason != null) continue;
        while (rateIndex < link.RateReports.Count && link.RateReports[rateIndex].Time + p.ReverseUs <= now)
        {
            var (at, kbps) = link.RateReports[rateIndex++];
            if (kbps == 0) continue;
            double measured = kbps / 1000.0;
            double actual = Capacity(at) / 125000.0;
            error += Math.Abs(measured - actual) / actual;
            samples++;
            if (FeedbackLost(at)) continue;
            target += p.Gain * (Math.Clamp(measured * 0.78, 2, p.Demand) - target);
            if (trace) Trace(now, $"RCTL {measured:F2} link={actual:F2} target={target:F2}");
        }
        bool key = f == 0;
        while (requests.TryPeek(out int due) && due <= now)
        {
            requests.Dequeue();
            key = true;
        }
        int count = Math.Max(p.Strips, (int)Math.Round(budget[f] * target / p.Demand));
        sizes[f] = count;
        if (key)
        {
            keys++;
            count = (int)Math.Ceiling(count * p.KeyScale);
            if (trace) Trace(now, $"IDR {f} packets={count}");
        }
        packets += count;
        var noise = new Random(Mix(unchecked(seed * 100003 + f)));
        for (int i = 0; i < count; i++)
        {
            int strip = i % p.Strips;
            bool first = i < p.Strips, final = i + p.Strips >= count;
            int type = key ? 20 : 1;
            var payload = new byte[wire - 22];
            payload[1] = 1;
            if (first && final)
            {
                payload[0] = (byte)(type << 1);
                Wire.Put16(payload, 2, f * p.Strips + strip);
            }
            else
            {
                payload[0] = 0x62;
                payload[2] = (byte)(type | (first ? 128 : 0) | (final ? 64 : 0));
                Wire.Put16(payload, 3, f * p.Strips + strip);
            }
            int extra = noise.Next(p.Jitter + 1);
            if (noise.NextDouble() < p.Tail) extra += noise.Next(p.Delay / 2, p.Delay + 1);
            bool erase = noise.NextDouble() < p.Loss;
            // Establish all SSRCs before impairing the reference chain.
            int send = now + (int)(p.Pace * i / count * 1e6 / p.Fps);
            link.Send(send, ++sequences[strip], payload, final, p.ForwardUs + (f == 0 ? 0 : extra),
                (uint)(20 + strip), (uint)(f * 24000 / p.Fps), f != 0 && erase);
        }
    }
    link.AdvanceTo(horizon + 120000);
    AdvanceAge(horizon);
    delays.Sort();
    double p95 = delays.Count == 0 ? double.NaN : delays[(int)Math.Ceiling(delays.Count * 0.95) - 1] / 1000.0;
    var r = link.Pictures;
    return string.Join(',', p.Name, seed, 100.0 * timely / frames, 100.0 * stale / horizon,
        100.0 * useful / budget.Sum(), p95, longest / 1000.0, link.Refreshes.Count, keys, r.RecoveryAttempts,
        link.EndReason == null ? 0 : 1, packets * wire * 8.0 / horizon, link.Dropped, r.LatePackets,
        r.GapTimeouts, r.WindowSkips, samples == 0 ? double.NaN : 100 * error / samples, samples);
}

// Mix adjacent identifiers before seeding Random. Its first draws for consecutive
// integer seeds otherwise put impairments at nearly periodic positions.
static int Mix(int id)
{
    uint x = (uint)id;
    x = (x ^ (x >> 16)) * 0x7feb352d;
    x = (x ^ (x >> 15)) * 0x846ca68b;
    return (int)(x ^ (x >> 16));
}

internal sealed record Profile(string Name, int Fps, int Strips, double Demand, Func<double, double> Mbps,
    int QueueMs, int ForwardUs, int ReverseUs, int Jitter = 0, double Tail = 0, int Delay = 0,
    double Loss = 0, Func<double, bool>? Outage = null, double FeedbackLoss = 0, double Gain = 0.35,
    double KeyScale = 2.8, int Batch = 0, int Fifo = 0, double Pace = 0);
