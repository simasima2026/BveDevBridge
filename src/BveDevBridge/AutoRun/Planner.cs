using System;
using System.Collections.Generic;
using System.Linq;

namespace BveDevBridge.AutoRun
{
    internal sealed class RunOptions
    {
        public double MaxSpeed = double.PositiveInfinity;   // [m/s]
        public double Margin = 3 / 3.6;                     // stay this much below limits
        public double Deceleration = 1.6 / 3.6;             // planned braking for stations and limits [m/s2]
        public bool FollowAtc = true;                       // let the cab-signal plugin brake down to a lower signal
        public bool Punctual = true;                        // slow down to arrive on time instead of early
        public int ArriveEarly = 5000;                      // aim this long before the arrival time [ms]
        public double SignalGap = 20;                       // stop this far before a stop signal [m]
        public int LongestWait = 600000;                    // give up when a signal or the doors keep the train this long [ms]
        public double HandOver = 400;                       // replay: from here on the stop is driven by looking at distance and speed [m]

        /// <summary>Limits of 30 km/h and below leave no room for the full margin.</summary>
        public double Below(double limit) => double.IsInfinity(limit) ? limit : limit - Math.Min(Margin, limit * 0.07);
    }

    /// <summary>Speed and time over distance up to the next stop.</summary>
    internal sealed class RunPlan
    {
        public double From, Step, Cap;
        public double[] Speed;   // [m/s]
        public double[] Time;    // [s] since the start of the plan
        public double Duration;
        /// <summary>The highest speed of the plan. Cap can be far below it: then the train is meant to roll.</summary>
        public double Top => Speed.Max();
        public bool OnTime;      // false: even the fastest run would be late

        public double SpeedAt(double location)
        {
            int i = (int)Math.Round((location - From) / Step);
            return i < 0 || i >= Speed.Length ? double.NaN : Speed[i];
        }
    }

    /// <summary>
    /// Calculates the run to the next stop from the signals as they are now, speed limits, gradients and what the train can do,
    /// and picks the cruising speed with which it arrives on time.
    /// </summary>
    internal static class Planner
    {
        private const double GridStep = 20;

        public static RunPlan Build(Line line, VehicleModel train, RunOptions options, Func<int, double> sectionSpeed, double from, double speed, double to, double availableSeconds)
        {
            int n = Math.Max(2, (int)Math.Ceiling((to - from) / GridStep) + 1);
            double step = (to - from) / (n - 1);
            var ceiling = new double[n];  // must not be exceeded: braking for it is planned
            var signal = new double[n];   // cab signal: the plugin brakes after the train has entered
            int section = Line.LastAtOrBefore(line.Sections, from);
            for (int i = 0; i < n; i++)
            {
                double at = from + i * step;
                while (section + 1 < line.Sections.Length && line.Sections[section + 1] <= at) section++;
                double s = section < 0 ? double.PositiveInfinity : sectionSpeed(section);
                if (s <= 0) s = double.PositiveInfinity; // expected to have cleared by then; if not, the driver stops in front of it
                double hard = Math.Min(options.Below(line.LimitHere(at)), options.MaxSpeed);
                if (options.FollowAtc) signal[i] = options.Below(s);
                else { signal[i] = double.PositiveInfinity; hard = Math.Min(hard, options.Below(s)); }
                ceiling[i] = hard;
            }
            ceiling[n - 1] = 0;
            for (int i = n - 2; i >= 0; i--)
                ceiling[i] = Math.Min(ceiling[i], Math.Sqrt(ceiling[i + 1] * ceiling[i + 1] + 2 * options.Deceleration * step));

            var plan = new RunPlan { From = from, Step = step, Speed = new double[n], Time = new double[n] };
            double top = 0;
            for (int i = 0; i < n; i++) top = Math.Max(top, Math.Min(ceiling[i], signal[i]));
            if (double.IsInfinity(top)) top = 400 / 3.6;
            double fastest = Drive(plan, line, train, ceiling, signal, speed, top);
            plan.Cap = top;
            plan.OnTime = double.IsNaN(availableSeconds) || fastest <= availableSeconds;
            if (!double.IsNaN(availableSeconds) && fastest < availableSeconds && options.Punctual)
            {
                double low = Math.Min(top, 20 / 3.6), high = top;
                for (int k = 0; k < 14; k++)
                {
                    double middle = (low + high) / 2;
                    if (Drive(plan, line, train, ceiling, signal, speed, middle) > availableSeconds) low = middle; else high = middle;
                }
                Drive(plan, line, train, ceiling, signal, speed, high);
                plan.Cap = high;
            }
            return plan;
        }

        private static double Drive(RunPlan plan, Line line, VehicleModel train, double[] ceiling, double[] signal, double v, double cap)
        {
            double t = 0, step = plan.Step;
            double atcBrake = Math.Max(0.3, train.Brake(Math.Max(1, (int)Math.Round(train.BrakeNotches * 0.8))));
            for (int i = 0; i < plan.Speed.Length; i++)
            {
                plan.Speed[i] = v;
                plan.Time[i] = t;
                if (i == plan.Speed.Length - 1) break;
                double resist = train.Coast(v) + line.Slope(plan.From + i * step);
                double next;
                if (v > signal[i]) next = Math.Max(signal[i], Root(v * v - 2 * atcBrake * step));
                else
                {
                    double goal = Math.Min(cap, signal[i]);
                    next = v > goal ? Math.Max(goal, Root(v * v - 2 * Math.Max(0, resist) * step))
                                    : Math.Min(goal, Root(v * v + 2 * (train.Accel(v) - resist) * step));
                }
                next = Math.Min(next, ceiling[i + 1]);
                if (next < 0.5 && i + 2 < plan.Speed.Length) next = 0.5; // too steep for the model: go on slowly instead of forever
                t += 2 * step / Math.Max(0.3, v + next);
                v = next;
            }
            return plan.Duration = t;
        }

        private static double Root(double x) => x <= 0 ? 0 : Math.Sqrt(x);

        /// <summary>Where the plan changes between powering, holding, coasting and braking: the operating table to be written out.</summary>
        public static IEnumerable<object[]> Table(RunPlan plan, Line line, VehicleModel train, string stop, double startSeconds)
        {
            string before = null;
            for (int i = 0; i + 1 < plan.Speed.Length; i++)
            {
                double v = plan.Speed[i], a = (plan.Speed[i + 1] * plan.Speed[i + 1] - v * v) / 2 / plan.Step;
                double natural = -train.Coast(v) - line.Slope(plan.From + i * plan.Step);
                string action = a < natural - 0.08 ? "brake" : a > Math.Max(0.03, natural + 0.03) ? "power" : a > natural + 0.02 ? "hold" : "coast";
                if (action == before && i % 50 != 0) continue;
                before = action;
                yield return new object[] { stop, Math.Round(plan.From + i * plan.Step, 1), action, Math.Round(v * 3.6, 1), Math.Round(startSeconds + plan.Time[i], 1) };
            }
        }
    }
}
