using System;
using System.Collections.Generic;
using System.Linq;
using BveDevBridge.AutoRun;

/// <summary>
/// A train, its doors, the signals and a cab-signal device, just good enough to drive on. The numbers of the train differ on
/// purpose from what the driver assumes, and nothing here reads the driver's model.
/// </summary>
internal sealed class SimulatedTrain
{
    public readonly Line Line;
    public readonly int PowerNotches = 10, BrakeNotches = 8, Holding = 1;
    public double FullBrake = 0.75, StartAccel = 0.46, ConstantPowerFrom = 70 / 3.6, Resistance = 1.0, Lag = 0.5;
    /// <summary>Below this speed the electric brake gives way to the air brake, which first has to fill its cylinders. 0 = no such change.</summary>
    public double AirBelow, AirFillSeconds = 3.4;
    /// <summary>The part of the brake that is air all the time: cars without motors.</summary>
    public double AirPart;
    public double AirLetsGo = 0.3;
    private double air;
    public bool Atc = true;
    public Func<int, double, int> SignalAt = (section, seconds) => 7;  // section, time -> signal index
    public double[] SpeedOf = { 0, 30, 70, 110, 160, 210, 240, 260 };

    public double Location, Speed, Force;
    public int Time, Power, Brake;
    public bool DoorsOpen;
    public int Station;            // next station that is not finished
    public int AtcBrake;           // what the device adds
    public bool Emergency;
    public double LargestExcess, HardestBrake;
    private int stoppedAt, atcStep;
    private bool confirmed, opened, moving;
    private int lastIndex = -1;

    public SimulatedTrain(Line line) => Line = line;

    public int Section => Line.LastAtOrBefore(Line.Sections, Location);

    /// <summary>The departure signal of a station stays at stop until the departure time.</summary>
    public int Signal(int section)
    {
        if (section < 0) return SpeedOf.Length - 1;
        if (section >= Line.Sections.Length) return 0;
        foreach (Stop s in Line.Stops)
            if (!s.Pass && s.Departure >= 0 && Time < s.Departure && section > 0 && Line.Sections[section] > s.Max && Line.Sections[section - 1] <= s.Max) return 0;
        return SignalAt(section, Time / 1000.0);
    }

    public double AtcLimit => Atc ? SpeedOf[Signal(Section)] / 3.6 : double.NaN;

    public TrainState State => new TrainState
    {
        Time = Time, Location = Location, Speed = Speed, Power = Power, Brake = Brake, SystemBrake = Math.Max(Brake, AtcBrake), DoorsClosed = !DoorsOpen,
        NextStation = Station, AtcLimit = AtcLimit, Emergency = Emergency, AirShare = AirBelow > 0 ? air / FullBrake : 0,
    };

    public void Step(int ms, in Command c)
    {
        Time += ms;
        double dt = ms / 1000.0;
        Power = c.Power; Brake = c.Brake;
        if (Atc) Device(c.Confirm);
        int brake = Math.Max(Brake, AtcBrake);
        int power = brake > 0 || AtcBrake > 0 ? 0 : Power;

        double pull = StartAccel * power / PowerNotches * Math.Min(1, ConstantPowerFrom / Math.Max(0.1, Speed));
        double push = Emergency ? 1.1 : FullBrake * brake / BrakeNotches;
        if (AirBelow > 0 && !Emergency)
        {
            double electric = Speed > AirBelow ? push * (1 - AirPart) : 0; // BVE switches it off all at once
            air += Math.Max(-dt * AirLetsGo * Math.Sqrt(Math.Max(0.001, air) * FullBrake), Math.Min(dt / AirFillSeconds * FullBrake, push - electric - air));
            push = electric + air;
        }
        double wanted = pull - push;
        Force += (wanted - Force) * Math.Min(1, dt / Lag);
        double kmh = Speed * 3.6;
        double resist = 9.80665 / 1000 * Resistance * (1.3 + 0.02 * kmh + 0.00012 * kmh * kmh) + Line.Slope(Location);
        double a = Force - resist;
        if (Speed <= 0 && a <= 0 || Speed <= 0 && brake > 0) { Speed = 0; if (brake > 0) Force = Math.Min(Force, 0); }
        else
        {
            double before = Speed;
            Speed = Math.Max(0, Speed + a * dt);
            Location += (before + Speed) / 2 * dt;
            if (brake > 0 && Force < 0) HardestBrake = Math.Max(HardestBrake, -Force);
        }
        LargestExcess = Math.Max(LargestExcess, Speed - Line.LimitHere(Location));
        Doors();
    }

    private void Device(bool confirm)
    {
        int index = Signal(Section);
        double limit = SpeedOf[index] / 3.6;
        if (index != lastIndex) { confirmed = false; lastIndex = index; }
        if (index == 0) { Emergency = Speed > 0; AtcBrake = BrakeNotches + 1; return; }
        Emergency = false;
        if (confirm && Speed <= limit) confirmed = true;
        bool brake = Speed > limit || index == 1 && !confirmed && AtcBrake > 0 && Speed > 0;
        if (index == 1 && Speed > limit) confirmed = false;
        if (!brake) { AtcBrake = 0; atcStep = Time; return; }
        if (AtcBrake > BrakeNotches) AtcBrake = 2;
        if (AtcBrake == 0) { AtcBrake = 2; atcStep = Time; }
        else if (AtcBrake < BrakeNotches && Time - atcStep >= 1000) { AtcBrake++; atcStep = Time; }
    }

    private void Doors()
    {
        if (Speed > 0) { moving = true; stoppedAt = Time; }
        Stop here = Line.Stops.FirstOrDefault(s => s.Index == Station);
        if (here == null) return;
        if (here.Pass) { if (Location > here.Location) Station++; return; }
        if (Speed > 0) { if (DoorsOpen) throw new Exception("moved with open doors"); return; }
        if (moving && Time - stoppedAt > 1500 && !opened && Location >= here.Min && Location <= here.Max) { DoorsOpen = here.HasDoors; opened = true; moving = false; }
        if (DoorsOpen && Time >= here.Departure - 4000 && Time - stoppedAt > 15000) DoorsOpen = false;
        if (opened && !DoorsOpen && Time > here.Departure) { Station = here.Index + 1; opened = false; }
    }

    /// <summary>Starts at the platform of the first station with the doors open.</summary>
    public void StandAt(int station, int before)
    {
        Stop s = Line.Stops[station];
        Station = station; Location = s.Location; Speed = 0; Time = s.Departure - before; DoorsOpen = true; opened = true; Brake = 5; stoppedAt = Time;
    }
}
