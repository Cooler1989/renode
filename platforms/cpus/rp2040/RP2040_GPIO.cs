using System;
using System.Collections.Generic;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Miscellaneous;

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    // The pins of one bank with its IO_BANK0 or IO_QSPI registers; the pad registers are in RP2040_Pads.
    //
    // Each pin has a level, worked out from everything that acts on it:
    //   1. the chip, if the output is enabled: the peripheral chosen with FUNCSEL, through the overrides;
    //   2. else what is connected from outside (SetExternal, or a signal line of the platform);
    //   3. else the pulls; a floating pin keeps its level.
    // A peripheral sets its outputs and output enables at any time (SetOutputs, SetOutputEnables), whether it is selected or not,
    // as on the chip. So open-drain pins and a data line that changes direction work.
    //
    // Models on the same machine use Changed: it is called at once, in the middle of the access that caused the change, and may
    // set pins itself. Connections (signal lines of the platform) carry the level, too.
    //
    // Not modelled: drive strength, slew rate, delays, input synchronisers, wake-up from dormant mode.
    public class RP2040_GPIO : RP2040_Peripheral, INumberedGPIOOutput, IGPIOReceiver, IPeripheralContainer<IPeripheral, NumberRegistrationPoint<int>>,
        ISWDPins
    {
        public RP2040_GPIO(IMachine machine, int numberOfPins = 30) : base(machine)
        {
            NumberOfPins = numberOfPins;
            allPins = (1u << numberOfPins) - 1;
            interruptRegisters = (numberOfPins + 7) / 8;
            controls = new uint[numberOfPins];
            pads = new uint[numberOfPins];
            for(var core = 0; core < Cores; core++)
            {
                interruptEnable[core] = new uint[interruptRegisters];
                interruptForce[core] = new uint[interruptRegisters];
            }
            dormantWake = new uint[2 * interruptRegisters];
            Connections = Enumerable.Range(0, numberOfPins).ToDictionary(x => x, x => (IGPIO)new GPIO());
            receivers = Connections.OrderBy(x => x.Key).Select(x => x.Value.Endpoints).ToArray();
            IRQ0 = new GPIO();
            IRQ1 = new GPIO();
            Reset();
        }

        public override void Reset()
        {
            for(var pin = 0; pin < NumberOfPins; pin++)
            {
                controls[pin] = NoFunction;
            }
            for(var core = 0; core < Cores; core++)
            {
                Array.Clear(interruptEnable[core], 0, interruptRegisters);
                Array.Clear(interruptForce[core], 0, interruptRegisters);
            }
            Array.Clear(dormantWake, 0, dormantWake.Length);
            anyInterrupt = false;
            UpdateMasks();
            Evaluate();
            edgeLow = 0;
            edgeHigh = 0;
            UpdateInterrupts();
        }

        // A signal line of the platform, or `gpio OnGPIO 5 true` in the monitor
        public void OnGPIO(int number, bool value)
        {
            SetExternal(number, value);
        }

        // Drive a pin from outside, or let go of it (null)
        public void SetExternal(int pin, bool? value)
        {
            if(pin < 0 || pin >= NumberOfPins)
            {
                this.Log(LogLevel.Error, "There is no pin {0}", pin);
                return;
            }
            var bit = 1u << pin;
            var driven = value.HasValue ? externalDriven | bit : externalDriven & ~bit;
            var levels = value == true ? external | bit : external & ~bit;
            if(driven == externalDriven && levels == external)
            {
                return;
            }
            externalDriven = driven;
            external = levels;
            Evaluate();
        }

        // A pull-up on the board: works like the chip's own, and is always there
        public void SetPullFromOutside(int pin)
        {
            pullUpOutside |= 1u << pin;
            Evaluate();
        }

        // For the monitor
        public void Release(int pin)
        {
            SetExternal(pin, null);
        }

        public bool GetLevel(int pin)
        {
            return (Levels & (1u << pin)) != 0;
        }

        // Is the chip driving the pin?
        public bool IsOutput(int pin)
        {
            return (OutputEnables & (1u << pin)) != 0;
        }

        // From a peripheral, by its FUNCSEL number: the pins in mask get new output levels or output enables
        public void SetOutputs(int function, uint mask, uint values)
        {
            var updated = (outputs[function] & ~mask) | (values & mask);
            var relevant = (updated ^ outputs[function]) & functionPins[function];
            outputs[function] = updated;
            if(relevant != 0)
            {
                Evaluate();
            }
        }

        public void SetOutputEnables(int function, uint mask, uint values)
        {
            var updated = (enables[function] & ~mask) | (values & mask);
            var relevant = (updated ^ enables[function]) & functionPins[function];
            enables[function] = updated;
            if(relevant != 0)
            {
                Evaluate();
            }
        }

        public uint GetOutputs(int function)
        {
            return outputs[function];
        }

        public uint GetOutputEnables(int function)
        {
            return enables[function];
        }

        public void SetPad(int pin, uint value)
        {
            pads[pin] = value;
            UpdateMasks();
            Evaluate();
        }

        public bool IsSelected(int pin, int function)
        {
            return (functionPins[function] & (1u << pin)) != 0;
        }

        // What is on the pins
        public uint Levels { get; private set; }

        // What the peripherals and the cores see
        public uint Inputs => ToInputs(Levels);

        // The same, but exact for pins whose level is only worked out when somebody looks: for reads by a core or a PIO
        public uint ReadInputs()
        {
            var levels = Levels;
            foreach(var pin in livePins)
            {
                var level = pin.Item2();
                if(level.HasValue)
                {
                    levels = level.Value ? levels | pin.Item1 : levels & ~pin.Item1;
                }
            }
            return ToInputs(levels);
        }

        // `level` gives the present level of a pin, or null if it is the normal one
        public void AddLivePin(int pin, Func<bool?> level)
        {
            livePins.Add(Tuple.Create(1u << pin, level));
        }

        public uint OutputEnables { get; private set; }

        public int NumberOfPins { get; }

        // Called with the pins that have changed
        public event Action<uint> Changed;

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        public GPIO IRQ0 { get; }

        public GPIO IRQ1 { get; }

        public void Register(IPeripheral peripheral, NumberRegistrationPoint<int> registrationPoint)
        {
            machine.RegisterAsAChildOf(this, peripheral, registrationPoint);
            children.Add(Tuple.Create(peripheral, registrationPoint));
        }

        public void Unregister(IPeripheral peripheral)
        {
            children.RemoveAll(x => x.Item1 == peripheral);
            machine.UnregisterAsAChildOf(this, peripheral);
        }

        public IEnumerable<NumberRegistrationPoint<int>> GetRegistrationPoints(IPeripheral peripheral)
        {
            return children.Where(x => x.Item1 == peripheral).Select(x => x.Item2);
        }

        public IEnumerable<IRegistered<IPeripheral, NumberRegistrationPoint<int>>> Children =>
            children.Select(x => new Registered<IPeripheral, NumberRegistrationPoint<int>>(x.Item1, x.Item2));

        protected override uint Read(long register)
        {
            if(register < NumberOfPins * 8)
            {
                var pin = (int)(register / 8);
                return (register & 4) != 0 ? controls[pin] : Status(pin);
            }
            var index = (int)(register - NumberOfPins * 8) / 4;
            var part = index % interruptRegisters;
            switch(index / interruptRegisters)
            {
            case 0:
                return RawInterrupts(part);
            case 1:
            case 4:
                return interruptEnable[index / interruptRegisters / 4][part];
            case 2:
            case 5:
                return interruptForce[index / interruptRegisters / 4][part];
            case 3:
                return InterruptStatus(0, part);
            case 6:
                return InterruptStatus(1, part);
            case 7:
            case 8:
                return dormantWake[index - 7 * interruptRegisters];
            case 9:
                return 0;
            default:
                return Unhandled(register);
            }
        }

        protected override void Write(long register, uint value)
        {
            if(register < NumberOfPins * 8)
            {
                if((register & 4) != 0)
                {
                    controls[register / 8] = value & 0x3003331F;
                    UpdateMasks();
                    Evaluate();
                    UpdateInterrupts();
                }
                return;
            }
            var index = (int)(register - NumberOfPins * 8) / 4;
            var part = index % interruptRegisters;
            switch(index / interruptRegisters)
            {
            case 0:
                for(var i = 0; i < 8; i++)
                {
                    var bits = value >> (4 * i);
                    var pin = 1u << (8 * part + i);
                    edgeLow &= (bits & 4) != 0 ? ~pin : ~0u;
                    edgeHigh &= (bits & 8) != 0 ? ~pin : ~0u;
                }
                break;
            case 1:
            case 4:
                interruptEnable[index / interruptRegisters / 4][part] = value;
                break;
            case 2:
            case 5:
                interruptForce[index / interruptRegisters / 4][part] = value;
                break;
            case 3:
            case 6:
            case 9:
                return;
            case 7:
            case 8:
                dormantWake[index - 7 * interruptRegisters] = value;
                return;
            default:
                Unhandled(register, value);
                return;
            }
            anyInterrupt = interruptEnable.Concat(interruptForce).Any(core => core.Any(x => x != 0));
            UpdateInterrupts();
        }

        protected override uint WriteOneToClear(long register)
        {
            return register >= NumberOfPins * 8 && register < NumberOfPins * 8 + 4 * interruptRegisters ? 0xCCCCCCCC : 0;
        }

        // Masks with one bit per pin from the control and pad registers
        private void UpdateMasks()
        {
            Array.Clear(functionPins, 0, functionPins.Length);
            outputInvert = outputLow = outputHigh = 0;
            enableInvert = enableLow = enableHigh = 0;
            inputInvert = inputLow = inputHigh = 0;
            inputEnable = outputDisable = pullUp = pullDown = 0;
            for(var pin = 0; pin < NumberOfPins; pin++)
            {
                var bit = 1u << pin;
                var control = controls[pin];
                functionPins[control & 0x1F] |= bit;
                AddOverride((control >> 8) & 3, bit, ref outputInvert, ref outputLow, ref outputHigh);
                AddOverride((control >> 12) & 3, bit, ref enableInvert, ref enableLow, ref enableHigh);
                AddOverride((control >> 16) & 3, bit, ref inputInvert, ref inputLow, ref inputHigh);
                pullDown |= (pads[pin] & 0x04) != 0 ? bit : 0;
                pullUp |= (pads[pin] & 0x08) != 0 ? bit : 0;
                inputEnable |= (pads[pin] & 0x40) != 0 ? bit : 0;
                outputDisable |= (pads[pin] & 0x80) != 0 ? bit : 0;
            }
            ListFunctions();
        }

        private uint ToInputs(uint levels)
        {
            return ((((levels & inputEnable) ^ inputInvert) & ~inputLow) | inputHigh) & allPins;
        }

        private void ListFunctions()
        {
            usedFunctions = 0;
            for(var function = 0; function < SelectableFunctions; function++)
            {
                if(functionPins[function] != 0)
                {
                    functionList[usedFunctions++] = function;
                }
            }
        }

        private static void AddOverride(uint kind, uint bit, ref uint invert, ref uint low, ref uint high)
        {
            invert |= kind == 1 ? bit : 0;
            low |= kind == 2 ? bit : 0;
            high |= kind == 3 ? bit : 0;
        }

        private void Evaluate()
        {
            // A model that is told about a change may cause the next one. That one is handled here, after everyone has heard
            // of the first.
            again = true;
            if(evaluating)
            {
                return;
            }
            evaluating = true;
            try
            {
                for(var round = 0; again; round++)
                {
                    if(round == MaxRounds)
                    {
                        this.Log(LogLevel.Error, "The pins do not settle: 0x{0:X8}", Levels);
                        again = false;
                        return;
                    }
                    again = false;
                    EvaluateOnce();
                }
            }
            finally
            {
                evaluating = false;
            }
        }

        private void EvaluateOnce()
        {
            uint output = 0;
            uint enable = 0;
            for(var i = 0; i < usedFunctions; i++)
            {
                var function = functionList[i];
                output |= outputs[function] & functionPins[function];
                enable |= enables[function] & functionPins[function];
            }
            output = ((output ^ outputInvert) & ~outputLow) | outputHigh;
            enable = (((enable ^ enableInvert) & ~enableLow) | enableHigh) & ~outputDisable & allPins;
            OutputEnables = enable;

            // Both pulls on: the chip keeps the level. A pull-up on the board is stronger than the pull-down in the chip.
            var pulled = pullUp ^ pullDown;
            var idle = (pulled & pullUp) | (~pulled & Levels) | pullUpOutside;
            var undriven = (externalDriven & external) | (~externalDriven & idle);
            var levels = ((enable & output) | (~enable & undriven)) & allPins;

            var conflict = enable & externalDriven & (output ^ external);
            if((conflict & ~reportedConflicts) != 0)
            {
                reportedConflicts |= conflict;
                this.Log(LogLevel.Debug, "Pins driven against each other by the chip and from outside: 0x{0:X8}", conflict);
            }

            var changed = levels ^ Levels;
            if(changed == 0)
            {
                return;
            }
            Levels = levels;
            edgeHigh |= changed & levels;
            edgeLow |= changed & ~levels;
            if(anyInterrupt)
            {
                UpdateInterrupts();
            }
            Changed?.Invoke(changed);
            // Renode's signal lines are slow, and there are millions of changes: only for pins that have something connected
            for(var rest = changed; rest != 0; rest &= rest - 1)
            {
                var pin = System.Numerics.BitOperations.TrailingZeroCount(rest);
                if(receivers[pin].Count > 0)
                {
                    Connections[pin].Set((levels & (1u << pin)) != 0);
                }
            }
        }

        private uint Status(int pin)
        {
            var bit = 1u << pin;
            var function = controls[pin] & 0x1F;
            var output = (outputs[function] & bit) != 0;
            var toPad = (outputHigh & bit) != 0 || ((outputLow & bit) == 0 && output != ((outputInvert & bit) != 0));
            var raw = (RawInterrupts(pin / 8) >> (4 * (pin % 8))) & 0xF;
            var enabled = (InterruptStatus(0, pin / 8) >> (4 * (pin % 8))) & 0xF;
            return (output ? 1u << 8 : 0) | (toPad ? 1u << 9 : 0)
                | ((enables[function] & bit) != 0 ? 1u << 12 : 0) | ((OutputEnables & bit) != 0 ? 1u << 13 : 0)
                | ((Levels & bit) != 0 ? 1u << 17 : 0) | ((Inputs & bit) != 0 ? 1u << 19 : 0)
                | (raw != 0 ? 1u << 24 : 0) | (enabled != 0 ? 1u << 26 : 0);
        }

        // Four bits per pin: level low, level high, edge low, edge high
        private uint RawInterrupts(int part)
        {
            var inputs = Inputs;
            uint result = 0;
            for(var i = 0; i < 8 && 8 * part + i < NumberOfPins; i++)
            {
                var pin = 8 * part + i;
                var bits = ((inputs >> pin) & 1) != 0 ? 2u : 1u;
                bits |= ((edgeLow >> pin) & 1) << 2;
                bits |= ((edgeHigh >> pin) & 1) << 3;
                result |= bits << (4 * i);
            }
            return result;
        }

        private uint InterruptStatus(int core, int part)
        {
            return (RawInterrupts(part) & interruptEnable[core][part]) | interruptForce[core][part];
        }

        private void UpdateInterrupts()
        {
            IRQ0.Set(anyInterrupt && Enumerable.Range(0, interruptRegisters).Any(part => InterruptStatus(0, part) != 0));
            IRQ1.Set(anyInterrupt && Enumerable.Range(0, interruptRegisters).Any(part => InterruptStatus(1, part) != 0));
        }

        private uint external;
        private uint externalDriven;
        private uint edgeLow;
        private uint edgeHigh;
        private bool anyInterrupt;
        private bool evaluating;
        private bool again;
        private uint reportedConflicts;

        private uint outputInvert;
        private uint outputLow;
        private uint outputHigh;
        private uint enableInvert;
        private uint enableLow;
        private uint enableHigh;
        private uint inputInvert;
        private uint inputLow;
        private uint inputHigh;
        private uint inputEnable;
        private uint outputDisable;
        private uint pullUp;
        private uint pullUpOutside;
        private uint pullDown;

        private readonly List<Tuple<uint, Func<bool?>>> livePins = new List<Tuple<uint, Func<bool?>>>();
        private readonly uint allPins;
        private readonly int interruptRegisters;
        private readonly uint[] controls;
        private readonly uint[] pads;
        private int usedFunctions;

        private readonly int[] functionList = new int[SelectableFunctions];
        private readonly IList<GPIOEndpoint>[] receivers;
        private readonly uint[] functionPins = new uint[32];
        private readonly uint[] outputs = new uint[32];
        private readonly uint[] enables = new uint[32];
        private readonly uint[][] interruptEnable = new uint[Cores][];
        private readonly uint[][] interruptForce = new uint[Cores][];
        private readonly uint[] dormantWake;
        private readonly List<Tuple<IPeripheral, NumberRegistrationPoint<int>>> children =
            new List<Tuple<IPeripheral, NumberRegistrationPoint<int>>>();

        private const int Cores = 2;
        private const int SelectableFunctions = 10;
        private const uint NoFunction = 0x1F;
        private const int MaxRounds = 1000;

        // FUNCSEL numbers of bank 0. In the QSPI bank, 0 is the flash interface.
        public const int FlashInterface = 0;
        public const int SPI = 1;
        public const int UART = 2;
        public const int I2C = 3;
        public const int PWM = 4;
        public const int SIO = 5;
        public const int PIO0 = 6;
        public const int PIO1 = 7;
    }

    // PADS_BANK0 or PADS_QSPI: pulls, input enable and output disable act on the pins, the rest is only stored.
    public class RP2040_Pads : RP2040_Peripheral
    {
        public RP2040_Pads(IMachine machine, RP2040_GPIO gpio, bool qspi = false) : base(machine)
        {
            this.gpio = gpio;
            this.qspi = qspi;
            registers = new uint[gpio.NumberOfPins + (qspi ? 1 : 3)];
            Reset();
        }

        public override void Reset()
        {
            registers[0] = 0;
            for(var i = 1; i < registers.Length; i++)
            {
                Write(4 * i, qspi ? (i == 1 ? 0x56u : i == 6 ? 0x5Au : 0x52u) : i == 31 ? 0xDAu : i == 32 ? 0x5Au : 0x56u);
            }
        }

        protected override uint Read(long register)
        {
            return register / 4 < registers.Length ? registers[register / 4] : Unhandled(register);
        }

        protected override void Write(long register, uint value)
        {
            var index = (int)(register / 4);
            if(index >= registers.Length)
            {
                Unhandled(register, value);
                return;
            }
            registers[index] = value & 0xFF;
            if(index > 0 && index <= gpio.NumberOfPins)
            {
                // The QSPI pads are in another order than its pins: SCLK, SD0-3, SS against SCLK, SS, SD0-3
                gpio.SetPad(!qspi || index == 1 ? index - 1 : index == 6 ? 1 : index, value & 0xFF);
            }
        }

        private readonly RP2040_GPIO gpio;
        private readonly bool qspi;
        private readonly uint[] registers;
    }
}
