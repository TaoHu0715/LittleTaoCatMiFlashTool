using RomExtractor.Services;

var checks = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    checks++;
    Console.WriteLine("PASS " + message);
}

var meter = new TransferRateMeter(1.5);
Check(meter.Update(0.0, 0) == 0, "initial sample has no speed");
Check(meter.Update(0.5, 5_000_000) == 10_000_000, "half-second delta reports bytes per second");
var afterSpike = meter.Update(1.0, 10_000_000);
Check(afterSpike == 10_000_000, "full-window speed averages a steady burst");
Check(meter.Update(1.5, 10_000_000) < afterSpike, "one stalled tick does not remove the entire prior window");
Check(meter.Update(3.5, 10_000_000) == 0, "sustained stall decays to zero after old samples expire");
Check(meter.Update(4.0, 9_000_000) == 0, "counter reset never produces a negative or spurious speed");

var resetMeter = new TransferRateMeter();
resetMeter.Update(1.0, 100);
resetMeter.Reset();
Check(resetMeter.Update(1.1, 200) == 0, "explicit reset discards the previous transfer sample");
Console.WriteLine($"ALL {checks} RATE METER CHECKS PASSED.");
