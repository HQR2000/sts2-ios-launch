// dotnet run --project tests/Perf --artifacts-path build/tests
using System;
using System.Collections.Generic;
using Frame = PortInteractionPerf.Frame;

static void Check(bool ok, string description)
{
	if (!ok) throw new Exception(description);
}

var perf = new PortInteractionPerf();
var lines = new List<string>();
double now = 0;
void Next(int target, double dt) => perf.Record(target, new Frame(now += dt, dt, 3, 4, 0, 0, 0, 0, false, false, 0, 0));

Next(120, 8);
Next(120, 500); // no input
perf.Contact(true);
Next(120, 8);
Next(120, 12.5); // exactly 1.5x
perf.Drag();
perf.Drag();
perf.Record(120, new Frame(now += 21, 21, 3, 4, 2, 1, 0, 3.5, false, true, 1, 2.5));
Next(120, 13);
Next(60, 200); // changed target
Next(60, 21);
perf.Contact(false);
Next(60, 30);
perf.Flush(now, lines.Add);
Check(lines.Count == 2, "one line per active target");
string fast = lines.Find(s => s.Contains("target=120Hz")) ?? "";
Check(fast.Contains("frames=4 p95=21.0ms p99=21.0ms >1.5x=2 >2x=1 down=1 up=0 drag=2"), "120 Hz budget");
Check(fast.Contains("logic=3.0ms render=4.0ms other=14.0ms gc=2/1/0 gcPause=3.5ms paced=0 overflow=1 " +
	"pipelines+=1 metal+=2.5ms fingers=1 events=0/0/2"), "worst frame retains its own counters");
Check(lines.Exists(s => s.Contains("target=60Hz frames=2 p95=30.0ms p99=30.0ms >1.5x=1 >2x=0")), "60 Hz budget");

lines.Clear();
Next(60, 1001); // stall began in the tail of the touch, across a summary boundary
Next(60, 1002); // outside the interaction
perf.Flush(now, lines.Add);
Check(lines.Count == 1 && lines[0].Contains("frames=1 p95=1001.0ms"), "one-second tail");

lines.Clear();
perf.Contact(true);
perf.ResetInput(); // focus lost without a background frame
Next(60, 18000);
Next(60, 17);
perf.Contact(true);
Next(0, 100); // inactive or benchmark
Next(30, 5000);
Next(30, 33);
perf.Flush(now, lines.Add);
Check(lines.Count == 0, "inactive frames, suspended intervals and stale touches excluded");

perf.Contact(true);
for (int i = 1; i <= 100; ++i) Next(30, i);
perf.Flush(now, lines.Add);
Check(lines.Count == 1 && lines[0].Contains("target=30Hz frames=100 p95=96.0ms p99=100.0ms >1.5x=50 >2x=34"),
	"percentiles agree with the existing summary and use the 30 Hz budget");
long before = GC.GetAllocatedBytesForCurrentThread();
for (int i = 0; i < 1800; ++i)
{
	perf.Drag();
	Next(120, 8);
}
Check(GC.GetAllocatedBytesForCurrentThread() == before, "no steady-state allocations during dragging");
Console.WriteLine("Interaction performance tests passed.");
