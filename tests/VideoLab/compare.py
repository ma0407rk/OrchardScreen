"""Run the same VideoTestLink driver against isolated copies of the receiver."""
import argparse
import csv
import math
from pathlib import Path
import random
import shutil
import statistics
import subprocess
import tarfile
import tempfile

LAB = Path(__file__).resolve().parent
ROOT = LAB.parents[1]
BASE = "5c5c5c567ae1f0a22ac8c10e82ebcd90627622df"
CLIENT = Path("src/OrchardScreen.Client")
VIDEO = ROOT / CLIENT / "MediaTransport"


def replace(path, old, new):
    text = path.read_text()
    if text.count(old) != 1:
        raise ValueError(f"Unexpected receiver source in {path}")
    path.write_text(text.replace(old, new))


def run(name, split, destination):
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp)
        if name == "full":
            client = ROOT / CLIENT
        else:
            archive = root / "client.tar"
            subprocess.run(["git", "archive", "-o", archive, BASE, CLIENT], cwd=ROOT, check=True)
            with tarfile.open(archive) as files:
                files.extractall(root, filter="data")
            client = root / CLIENT
            video = client / "MediaTransport"
            # Vary the wait on the original receiver, then add stages in isolation.
            if name.startswith("fixed"):
                replace(video / "RtpPacketOrder.cs", "Stopwatch.Frequency / 100;",
                        f"Stopwatch.Frequency * {int(name[5:])} / 1000;")
            if name in ("adaptive", "recovery", "full20"):
                shutil.copy(VIDEO / "RtpPacketOrder.cs", video)
                if name == "adaptive":
                    replace(video / "HevcVideoReceiver.cs", "RtpPacketOrder packets = new();",
                            "RtpPacketOrder packets = new(adaptive: true);")
                else:
                    for file in ("HevcVideoReceiver.cs", "HevcDepacketizer.cs"):
                        shutil.copy(VIDEO / file, video)
                if name == "full20":
                    shutil.copy(VIDEO / "VideoRateFeedback.cs", video)
                    replace(video / "RtpPacketOrder.cs", "(RecentlyReordered(packet.Arrived) ? 2 : 1)", "2")
        subprocess.run(["dotnet", "build", LAB, "-c", "Release", "-v:q", "-t:Rebuild",
                        f"-p:ClientDir={client}"], check=True)
        subprocess.run(["dotnet", LAB / "bin/Release/net11.0/VideoLab.dll", split, destination], check=True)


def load(path):
    with path.open() as f:
        rows = list(csv.DictReader(f))
    data = {(r["profile"], int(r["seed"])): {k: float(v) for k, v in r.items() if k != "profile"} for r in rows}
    if len(data) != len(rows) or not rows:
        raise ValueError(f"Empty or duplicate results in {path}")
    return data


def summary(name, data):
    cells = []
    for field in FIELDS:
        values = [row[field] for row in data.values() if math.isfinite(row[field])]
        if field == "ended":
            cells.append(f"{int(sum(values)):9}")
        else:
            cells.append(f"{statistics.fmean(values) if values else math.nan:9.2f}")
    print(f"{name:21}", *cells)


def paired(baseline, candidate):
    # The same seed controls multiple profiles. Keep that whole block together.
    seeds = sorted({seed for _, seed in baseline})
    for field in ("timely", "stale", "useful"):
        delta = {k: candidate[k][field] - row[field] for k, row in baseline.items()}
        by_seed = [statistics.fmean(d for (_, s), d in delta.items() if s == seed) for seed in seeds]
        rng = random.Random(42)
        draws = sorted(statistics.fmean(rng.choices(by_seed, k=len(seeds))) for _ in range(10000))
        up = sum(d > 0 for d in delta.values())
        down = sum(d < 0 for d in delta.values())
        print(f"{field}: {statistics.fmean(by_seed):+.2f} pp [{draws[250]:+.2f}, {draws[9749]:+.2f}]"
              f"  higher/tied/lower {up}/{len(delta) - up - down}/{down}")


FIELDS = "timely stale useful p95ms maxGapMs fir ended mbps drops rateError".split()
if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("split", choices=["dev", "validation", "stress", "test"])
    parser.add_argument("directory", type=Path)
    parser.add_argument("--stages", action="store_true", help="Include wait, recovery and fixed-wait controls")
    parser.add_argument("--read", action="store_true", help="Summarize existing CSV files only")
    args = parser.parse_args()
    variants = ["base", "fixed20", "full"]
    if args.stages:
        variants = ["base", "fixed4", "fixed20", "fixed30", "adaptive", "recovery", "full20", "full"]
    out = args.directory.resolve()
    out.mkdir(parents=True, exist_ok=True)
    results = {}
    for name in variants:
        path = out / f"{args.split}-{name}.csv"
        if not args.read:
            run(name, args.split, path)
        results[name] = load(path)
        if results[name].keys() != results["base"].keys():
            raise ValueError(f"Unpaired runs in {path}")
    print(f"{'receiver':21}", *(f"{field:>9}" for field in FIELDS))
    for name in variants:
        summary(name, results[name])
    for profile in sorted({p for p, _ in results["base"]}):
        for name in ("base", "full"):
            summary(f"{profile}/{name}", {k: v for k, v in results[name].items() if k[0] == profile})
    for reference in ("base", "fixed20"):
        print(f"Full minus {reference}")
        paired(results[reference], results["full"])
