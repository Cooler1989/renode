using System;
using System.Linq;
using System.Reflection;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // Boiler with burner, heating loop and hot water tank. Pure arithmetic: no clock, no OpenTherm.
    // Follows boiler_simulation_ot_lib line by line (doc/sim_model_reference.py, src/thermal.rs), whose burner start is fitted
    // to a gas meter log of the owner's boiler. Change the reference first, then this file, and compare the numbers.
    public class BoilerThermalModel
    {
        // Demand, burner phase and power. Safe to call with dt = 0
        public void Control(double dt)
        {
            var c = Parameters;
            DhwDemand = DhwEnabled && (DhwDemand ? Tank < DhwSetpoint : Tank <= DhwSetpoint - c.DhwOnBelow);
            ChDemand = ChEnabled && (ChDemand ? Flow < ChSetpoint + c.ChOffAbove : Flow <= ChSetpoint - c.ChOnBelow);
            if(AntiCycleLeft > 0)
            {
                AntiCycleLeft = Math.Max(0, AntiCycleLeft - dt * c.AntiCycleSpeedup);
            }

            var newMode = DhwDemand ? HeatMode.Dhw : ChDemand ? HeatMode.Ch : HeatMode.None;
            var modeChanged = newMode != Mode;
            Mode = newMode;
            var burnerWanted = newMode != HeatMode.None && Flow < c.MaxFlow;
            if(newMode == HeatMode.Ch && Phase == BurnerPhase.Off && AntiCycleLeft > 0)
            {
                burnerWanted = false; // anti-cycling: CH may not relight yet
            }

            var low = c.MinPower;
            var high = newMode == HeatMode.Dhw ? c.MaxPower : Clamp(c.ChPowerLimit, c.MinPower, c.MaxPower);
            var target = newMode == HeatMode.Dhw ? Math.Min(DhwSetpoint + c.DhwFlowOffset, c.DhwFlowMax) : ChSetpoint;
            var error = target - Flow;

            if(!burnerWanted)
            {
                if(Phase != BurnerPhase.Off)
                {
                    AntiCycleLeft = c.AntiCycle;
                }
                Phase = BurnerPhase.Off;
                Power = 0;
                phaseTime = 0;
            }
            else if(Phase == BurnerPhase.Off)
            {
                Phase = BurnerPhase.Start;
                phaseTime = 0;
                Power = StartPower(0);
                BurnerStarts++;
            }
            else if(Phase == BurnerPhase.Start)
            {
                phaseTime += dt;
                Power = StartPower(phaseTime);
                if(phaseTime >= c.StartHold)
                {
                    Phase = BurnerPhase.Modulating;
                    integral = Clamp(Power - c.PidKp * error, low, high);
                }
            }
            else if(modeChanged)
            {
                integral = Clamp(Power, low, high);
            }

            if(Phase == BurnerPhase.Modulating)
            {
                integral = Clamp(integral + c.PidKi * error * dt, low, high);
                var wanted = Clamp(c.PidKp * error + integral - c.PidKd * flowGradient, low, high);
                var slew = c.PowerSlew * dt;
                Power = Clamp(wanted, Power - slew, Power + slew);
            }
        }

        // One explicit Euler step of the three temperatures
        public void Heat(double dt)
        {
            var c = Parameters;
            var toHeating = 0.0;
            var toTank = 0.0;
            if(DhwDemand)
            {
                toTank = c.Coil * (Flow - Tank);
            }
            else if(ChEnabled)
            {
                // Modulating pump: faster with more burner output
                var boost = c.PumpBoost * Clamp(Divide(Power - c.MinPower, c.MaxPower - c.MinPower), 0, 1);
                toHeating = c.ChFlow * (1 + boost) * (Flow - Return);
            }
            var tapped = TapFlow / 60 * WaterHeat * (Tank - c.ColdWater);

            flowGradient = Divide(Power - toHeating - toTank - c.ExchangerLoss * (Flow - c.Room), c.ExchangerCapacity);
            var returnGradient = Divide((toHeating - c.Radiator * (Return - c.Room)) * c.ChSpeedup, c.SystemWater * WaterHeat);
            var tankGradient = Divide(toTank - tapped - c.TankLoss * c.DhwStandbySpeedup * (Tank - c.Room), c.TankCapacity);
            Flow += flowGradient * dt;
            Return += returnGradient * dt;
            Tank += tankGradient * dt;
        }

        public void Advance()
        {
            Control(Step);
            Heat(Step);
            if(Flame)
            {
                BurnerSeconds += Step;
                DhwBurnerSeconds += Mode == HeatMode.Dhw ? Step : 0;
            }
        }

        public double Flow { get; set; } = 18;

        public double Return { get; set; } = 18;

        public double Tank { get; set; } = 55;

        public bool ChEnabled { get; set; }

        public bool DhwEnabled { get; set; }

        public double ChSetpoint { get; set; } = 16;

        public double DhwSetpoint { get; set; } = 50;

        // Hot water drawn from the tank in litres per minute
        public double TapFlow { get; set; }

        public BurnerPhase Phase { get; private set; }

        public HeatMode Mode { get; private set; }

        public bool Flame => Phase != BurnerPhase.Off;

        // Burner output in W
        public double Power { get; private set; }

        public bool ChDemand { get; private set; }

        public bool DhwDemand { get; private set; }

        public uint BurnerStarts { get; private set; }

        public double BurnerSeconds { get; private set; }

        public double DhwBurnerSeconds { get; private set; }

        public double AntiCycleLeft { get; private set; }

        public int Modulation => (int)Clamp(Divide(Power * 100, Parameters.MaxPower) + 0.5, 0, 100);

        public ParameterSet Parameters { get; } = new ParameterSet();

        public const double Step = 0.25;

        private static double Clamp(double value, double low, double high)
        {
            return value < low ? low : value > high ? high : value;
        }

        // 0 if a parameter used as divisor is set to 0
        private static double Divide(double a, double b)
        {
            return b > 0 ? a / b : 0;
        }

        private double StartPower(double time)
        {
            // Fraction of the start power every 3 s, linear in between, the last value afterwards
            var position = time > 0 ? time / StartRampStep : 0;
            var index = (int)Math.Min(position, StartRamp.Length - 1);
            var fraction = index == StartRamp.Length - 1
                ? StartRamp[index]
                : StartRamp[index] + (StartRamp[index + 1] - StartRamp[index]) * (position - index);
            return Math.Min(Parameters.StartPower * fraction, Parameters.SoftStartPower);
        }

        private double phaseTime;
        private double integral;
        private double flowGradient;

        private const double StartRampStep = 3;
        private const double WaterHeat = 4186; // J per litre and K

        private static readonly double[] StartRamp = { 0.5, 0.7, 0.82, 1.0 };

        public enum BurnerPhase
        {
            Off,
            Start,
            Modulating,
        }

        public enum HeatMode
        {
            None,
            Ch,
            Dhw,
        }

        // Defaults of the reference. W, s, degrees Celsius, W/K, J/K
        public class ParameterSet
        {
            public void Set(string name, double value)
            {
                Find(name).SetValue(this, value);
            }

            public double Get(string name)
            {
                return (double)Find(name).GetValue(this);
            }

            public static string Names => string.Join(" ", typeof(ParameterSet).GetFields().Select(x => x.Name));

            public double Room = 20;
            public double ColdWater = 10;
            public double MinPower = 6000;
            public double MaxPower = 20000;
            // The owner's boiler is limited to the minimum while heating
            public double ChPowerLimit = 6000;
            // Peak of the measured start ramp, which ignores ChPowerLimit
            public double StartPower = 19800;
            public double StartHold = 15;
            // Cap of the start ramp; 8000 is the reference's soft start
            public double SoftStartPower = double.PositiveInfinity;
            public double PowerSlew = 800;
            // Pause after the burner went off before CH may light it again
            public double AntiCycle = 240;
            public double PidKp = 400;
            public double PidKi = 80;
            public double PidKd = 0;
            public double ChOnBelow = 6;
            public double ChOffAbove = 8;
            public double MaxFlow = 85;
            public double ExchangerCapacity = 3500;
            public double ExchangerLoss = 5;
            // Pump flow times heat capacity, about 600 l/h
            public double ChFlow = 700;
            public double PumpBoost = 0.15;
            // Heating loop as litres of water
            public double SystemWater = 215;
            public double Radiator = 140;
            public double TankCapacity = 209000;
            public double Coil = 1000;
            public double TankLoss = 1.5;
            public double DhwOnBelow = 5;
            public double DhwFlowOffset = 20;
            public double DhwFlowMax = 80;
            // Shortened waiting; 1 = real time
            public double ChSpeedup = 6;
            public double AntiCycleSpeedup = 6;
            public double DhwStandbySpeedup = 20;

            private static FieldInfo Find(string name)
            {
                return typeof(ParameterSet).GetField(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
                    ?? throw new ArgumentException($"No parameter '{name}'. There are: {Names}");
            }
        }
    }
}
