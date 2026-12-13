using System;
using DLS.Description;

namespace DLS.Simulation
{
    // Time is supplied by the host. Only completed steps debit the budget.
    public sealed class TickBudget
    {
        public long Remaining { get; private set; }
        public double DroppedSeconds { get; private set; }
        public int WaitMs { get; private set; }
        double debt;
        SimulationPace previous;
        int rate;
        bool suspended = true;

        public void Request(long count) => Remaining = checked(Remaining + Math.Max(0, count));
        public void Suspend() => suspended = true;

        public int Poll(SimulationPace pace, int target, bool paused, double elapsed, int limit = 256)
        {
            target = Math.Max(1, target);
            if (previous != pace || rate != target || paused || suspended)
            {
                debt = elapsed = 0;
                previous = pace;
                rate = target;
                suspended = paused;
            }
            WaitMs = -1;
            if (paused) return 0;
            if (pace == SimulationPace.Deterministic) return (int)Math.Min(limit, Remaining);
            if (pace == SimulationPace.Unlimited) return limit;
            debt += elapsed * rate;
            double cap = Math.Max(1, rate * .1);
            if (debt > cap)
            {
                DroppedSeconds += (debt - cap) / rate;
                debt = cap;
            }
            if (debt < 1) WaitMs = (int)Math.Ceiling((1 - debt) * 1000 / rate);
            return Math.Min(limit, (int)debt);
        }

        public void Complete(int ticks)
        {
            if (previous == SimulationPace.RealTime) debt -= ticks;
            if (previous == SimulationPace.Deterministic) Remaining -= ticks;
        }
    }

    sealed class TickStats
    {
        readonly long[] counts = new long[30];
        readonly double[] busy = new double[30];
        long interval;
        public double Tps { get; private set; }
        public double Microseconds { get; private set; }

        public void Add(double now, int completed, double duration)
        {
            long slot = (long)(now * 20);
            if (slot != interval)
            {
                for (long i = Math.Max(interval+1, slot-29); i <= slot; i++)
                {
                    counts[i%30] = 0;
                    busy[i%30] = 0;
                }
                interval = slot;
                long ticks = 0;
                double seconds = 0;
                for (int i=0;i<30;i++) { ticks += counts[i]; seconds += busy[i]; }
                Tps = ticks / Math.Min(now, 1.45);
                Microseconds = ticks == 0 ? 0 : seconds * 1e6 / ticks;
            }
            counts[slot%30] += completed;
            busy[slot%30] += duration;
        }
    }
}
