using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Extensions;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    // One PORT group (PA, PB, ...) of the SAM D5x/E5x family (DS60001507, chapter 32).
    // Based on the upstream SAMD21_GPIO model, with the SAM D5x register layout (EVCTRL at 0x2C, PMUX at 0x30).
    //
    // Inputs: GPIO inputs 0..31 are the external pin levels. IN reports a pin when its input is sampled:
    //   - PINCFG.INEN = 1 (datasheet), or
    //   - PINCFG.PMUXEN = 1. The datasheet only names INEN, but firmware that reads IN on EIC-muxed pins
    //     (rust_ot_wio buttons) works on the real board, so a pin used by a peripheral is sampled too.
    // An input that nothing ever drove (no OnGPIO call yet) reads its pull direction when PULLEN = 1 and
    // DIR = 0 (pull-up when OUT = 1), otherwise 0. An output pin reads back its OUT value.
    //
    // GPIO outputs 0..31 are the pad levels the chip drives: the peripheral output for a pin muxed to function E,
    // OUT for an output pin, the pull direction for an input with PULLEN, otherwise low.
    // GPIO inputs 32..63 take the peripheral outputs for function E (TC waveform outputs) of pins 0..31; other
    // peripheral functions do not reach the pad.
    //
    // The pins are kept as masks, and whole words to and from DIR.., OUT.. and IN take a short way: firmware that moves pins itself, as
    // a debug probe does for SWD, makes millions of these accesses. Everything else goes through the registers below.
    //
    // Models on the same machine can use Changed and SetExternal instead of GPIO lines (ISWDPins): Changed is called at once, in the
    // middle of the access.
    //
    // Not modelled: EVCTRL actions (stored only), CTRL.SAMPLING (stored only), DRVSTR, PAC protection.
    public class SAMD5_PORT : BaseGPIOPort, IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral, IProvidesRegisterCollection<ByteRegisterCollection>, ISWDPins, IKnownSize
    {
        public SAMD5_PORT(IMachine machine) : base(machine, NumberOfPins)
        {
            RegistersCollection = new ByteRegisterCollection(this);
            muxFunction = new byte[NumberOfPins];
            lines = new IGPIO[NumberOfPins];
            for(var pin = 0; pin < NumberOfPins; pin++)
            {
                lines[pin] = Connections[pin];
            }
            DefineRegisters();
            Reset();
        }

        public override void Reset()
        {
            // The levels others drive are external to the block and survive a reset
            var externalLevels = (bool[])State.Clone();
            base.Reset();
            Array.Copy(externalLevels, State, NumberOfPins);
            RegistersCollection.Reset();
            outputs = 0;
            directions = 0;
            inputEnables = 0;
            pullEnables = 0;
            muxEnables = 0;
            functionE = 0;
            Array.Clear(muxFunction, 0, NumberOfPins);
            // PINCFG reset value is 0x40 (DRVSTR = 1)
            driveStrengths = uint.MaxValue;
            control = 0;
            eventControl = 0;
            // The lines are all low now
            pads = 0;
            Update();
        }

        public override void OnGPIO(int number, bool value)
        {
            if(number >= NumberOfPins && number < 2 * NumberOfPins)
            {
                SetBit(ref peripheralLevels, number - NumberOfPins, value);
                Update();
                return;
            }
            if(number < 0 || number >= NumberOfPins)
            {
                this.Log(LogLevel.Warning, "GPIO input {0} out of range", number);
                return;
            }
            SetExternal(number, value);
        }

        // Drive a pin from outside, or let go of it (null)
        public void SetExternal(int pin, bool? value)
        {
            SetBit(ref externalDriven, pin, value.HasValue);
            SetBit(ref external, pin, value == true);
            State[pin] = value == true;
            Update();
        }

        // A pull-up on the board. The chip's own pull, if it has one, wins: which is stronger is not modelled.
        public void SetPullFromOutside(int pin)
        {
            SetBit(ref pullUpOutside, pin, true);
            Update();
        }

        public byte ReadByte(long offset)
        {
            return RegistersCollection.Read(offset);
        }

        public void WriteByte(long offset, byte value)
        {
            if(offset >= (long)Registers.WriteConfiguration && offset < (long)Registers.WriteConfiguration + 4)
            {
                // 8-bit or 16-bit writes to WRCONFIG have no effect
                this.Log(LogLevel.Warning, "Ignoring narrow write to WRCONFIG at 0x{0:X}", offset);
                return;
            }
            RegistersCollection.Write(offset, value);
        }

        public ushort ReadWord(long offset)
        {
            return (ushort)(ReadByte(offset) | (ReadByte(offset + 1) << 8));
        }

        public void WriteWord(long offset, ushort value)
        {
            WriteByte(offset, (byte)value);
            WriteByte(offset + 1, (byte)(value >> 8));
        }

        public uint ReadDoubleWord(long offset)
        {
            switch((Registers)offset)
            {
            case Registers.Direction:
            case Registers.DirectionClear:
            case Registers.DirectionSet:
            case Registers.DirectionToggle:
                return directions;
            case Registers.Output:
            case Registers.OutputClear:
            case Registers.OutputSet:
            case Registers.OutputToggle:
                return outputs;
            case Registers.Input:
                return Inputs;
            case Registers.WriteConfiguration:
                return 0; // write-only
            default:
                return this.ReadDoubleWordUsingByte(offset);
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            switch((Registers)offset)
            {
            case Registers.Direction:
                directions = value;
                break;
            case Registers.DirectionClear:
                directions &= ~value;
                break;
            case Registers.DirectionSet:
                directions |= value;
                break;
            case Registers.DirectionToggle:
                directions ^= value;
                break;
            case Registers.Output:
                outputs = value;
                break;
            case Registers.OutputClear:
                outputs &= ~value;
                break;
            case Registers.OutputSet:
                outputs |= value;
                break;
            case Registers.OutputToggle:
                outputs ^= value;
                break;
            case Registers.WriteConfiguration:
                WriteConfiguration(value);
                return;
            default:
                this.WriteDoubleWordUsingByte(offset, value);
                return;
            }
            Update();
        }

        // For other models (TC, SERCOM, EIC): true when PINCFG.PMUXEN of the pin is set; function is PMUX (0 = A, 1 = B, ...).
        public bool IsPeripheralFunction(int pin, out int function)
        {
            function = muxFunction[pin];
            return IsSet(muxEnables, pin);
        }

        // Level IN reports for the pin, ignoring whether the input is sampled.
        public bool PinLevel(int pin)
        {
            return IsSet(Levels, pin);
        }

        // Is the PORT driving the pin? Not asked for peripherals.
        public bool IsOutput(int pin)
        {
            return IsSet(directions & ~muxEnables, pin);
        }

        // What is on the pins, whoever drives them
        public uint Levels { get; private set; }

        public event Action<uint> Changed;

        public ByteRegisterCollection RegistersCollection { get; }

        public long Size => 0x80;

        public const int NumberOfPins = 32;

        // Work out the levels after anything has changed, and tell those whose pins it was
        private void Update()
        {
            var driven = directions & ~muxEnables;
            var peripheral = muxEnables & functionE;
            var pulled = pullEnables & ~driven & ~peripheral;
            // What the chip puts on the pads
            var now = (peripheral & peripheralLevels) | ((driven | pulled) & ~peripheral & outputs);
            var changed = now ^ pads;
            pads = now;
            while(changed != 0)
            {
                var pin = System.Numerics.BitOperations.TrailingZeroCount(changed);
                changed &= changed - 1;
                lines[pin].Set(IsSet(now, pin));
            }
            // What is on them. Against an output of the PORT nobody outside wins, against a peripheral's they do.
            var outside = externalDriven & ~driven;
            var levels = (outside & external) | (~outside & (now | (pullUpOutside & ~driven & ~peripheral & ~pullEnables)));
            changed = levels ^ Levels;
            Levels = levels;
            if(changed != 0)
            {
                Changed?.Invoke(changed);
            }
        }

        private static bool IsSet(uint mask, int pin)
        {
            return (mask & (1u << pin)) != 0;
        }

        private static void SetBit(ref uint mask, int pin, bool value)
        {
            mask = value ? mask | (1u << pin) : mask & ~(1u << pin);
        }

        private uint Inputs => (inputEnables | muxEnables) & Levels;

        private void WriteConfiguration(uint value)
        {
            var pinMask = value & 0xFFFF;
            var pmuxEnable = BitHelper.IsBitSet(value, 16);
            var inen = BitHelper.IsBitSet(value, 17);
            var pullen = BitHelper.IsBitSet(value, 18);
            var drvstr = BitHelper.IsBitSet(value, 22);
            var pmux = (byte)((value >> 24) & 0xF);
            var writePmux = BitHelper.IsBitSet(value, 28);
            var writePinConfig = BitHelper.IsBitSet(value, 30);
            var halfWordSelect = BitHelper.IsBitSet(value, 31);

            var mask = pinMask << (halfWordSelect ? 16 : 0);
            BitHelper.ForeachActiveBit(mask, pin =>
            {
                if(writePinConfig)
                {
                    SetBit(ref muxEnables, pin, pmuxEnable);
                    SetBit(ref inputEnables, pin, inen);
                    SetBit(ref pullEnables, pin, pullen);
                    SetBit(ref driveStrengths, pin, drvstr);
                }
                if(writePmux)
                {
                    SetFunction(pin, pmux);
                }
            });
            Update();
        }

        private void SetFunction(int pin, byte function)
        {
            muxFunction[pin] = function;
            SetBit(ref functionE, pin, function == FunctionE);
        }

        private byte PartOf(uint mask, int index)
        {
            return (byte)(mask >> (8 * index));
        }

        private void DefineRegisters()
        {
            Registers.Direction.DefineMany(this, 4, (register, index) =>
            {
                register.WithValueField(0, 8, name: $"DIR[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: _ => PartOf(directions, index),
                    writeCallback: (_, value) => { directions = (directions & ~(0xFFu << (8 * index))) | ((uint)value << (8 * index)); Update(); });
            });

            Registers.DirectionClear.DefineMany(this, 4, (register, index) =>
            {
                register.WithValueField(0, 8, name: $"DIRCLR[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: _ => PartOf(directions, index),
                    writeCallback: (_, value) => { directions &= ~((uint)value << (8 * index)); Update(); });
            });

            Registers.DirectionSet.DefineMany(this, 4, (register, index) =>
            {
                register.WithValueField(0, 8, name: $"DIRSET[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: _ => PartOf(directions, index),
                    writeCallback: (_, value) => { directions |= (uint)value << (8 * index); Update(); });
            });

            Registers.DirectionToggle.DefineMany(this, 4, (register, index) =>
            {
                register.WithValueField(0, 8, name: $"DIRTGL[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: _ => PartOf(directions, index),
                    writeCallback: (_, value) => { directions ^= (uint)value << (8 * index); Update(); });
            });

            Registers.Output.DefineMany(this, 4, (register, index) =>
            {
                register.WithValueField(0, 8, name: $"OUT[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: _ => PartOf(outputs, index),
                    writeCallback: (_, value) => { outputs = (outputs & ~(0xFFu << (8 * index))) | ((uint)value << (8 * index)); Update(); });
            });

            Registers.OutputClear.DefineMany(this, 4, (register, index) =>
            {
                register.WithValueField(0, 8, name: $"OUTCLR[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: _ => PartOf(outputs, index),
                    writeCallback: (_, value) => { outputs &= ~((uint)value << (8 * index)); Update(); });
            });

            Registers.OutputSet.DefineMany(this, 4, (register, index) =>
            {
                register.WithValueField(0, 8, name: $"OUTSET[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: _ => PartOf(outputs, index),
                    writeCallback: (_, value) => { outputs |= (uint)value << (8 * index); Update(); });
            });

            Registers.OutputToggle.DefineMany(this, 4, (register, index) =>
            {
                register.WithValueField(0, 8, name: $"OUTTGL[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: _ => PartOf(outputs, index),
                    writeCallback: (_, value) => { outputs ^= (uint)value << (8 * index); Update(); });
            });

            Registers.Input.DefineMany(this, 4, (register, index) =>
            {
                register.WithValueField(0, 8, FieldMode.Read, name: $"IN[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: _ => PartOf(Inputs, index));
            });

            Registers.Control.DefineMany(this, 4, (register, index) =>
            {
                register.WithValueField(0, 8, name: $"SAMPLING[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: _ => (control >> (8 * index)) & 0xFF,
                    writeCallback: (_, value) => control = (control & ~(0xFFu << (8 * index))) | ((uint)value << (8 * index)));
            });

            Registers.EventControl.DefineMany(this, 4, (register, index) =>
            {
                register.WithValueField(0, 8, name: $"EVCTRL[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: _ => (eventControl >> (8 * index)) & 0xFF,
                    writeCallback: (_, value) =>
                    {
                        eventControl = (eventControl & ~(0xFFu << (8 * index))) | ((uint)value << (8 * index));
                        if(value != 0)
                        {
                            this.Log(LogLevel.Warning, "EVCTRL event actions are not modelled (EVCTRL = 0x{0:X})", eventControl);
                        }
                    });
            });

            Registers.PeripheralMultiplexing.DefineMany(this, NumberOfPins / 2, (register, index) =>
            {
                register
                    .WithValueField(0, 4, name: "PMUXE",
                        valueProviderCallback: _ => muxFunction[2 * index],
                        writeCallback: (_, value) => SetFunction(2 * index, (byte)value))
                    .WithValueField(4, 4, name: "PMUXO",
                        valueProviderCallback: _ => muxFunction[2 * index + 1],
                        writeCallback: (_, value) => SetFunction(2 * index + 1, (byte)value))
                    .WithWriteCallback((_, __) => Update());
            });

            Registers.PinConfiguration.DefineMany(this, NumberOfPins, (register, index) =>
            {
                register
                    .WithFlag(0, name: "PMUXEN",
                        valueProviderCallback: _ => IsSet(muxEnables, index),
                        writeCallback: (_, value) => SetBit(ref muxEnables, index, value))
                    .WithFlag(1, name: "INEN",
                        valueProviderCallback: _ => IsSet(inputEnables, index),
                        writeCallback: (_, value) => SetBit(ref inputEnables, index, value))
                    .WithFlag(2, name: "PULLEN",
                        valueProviderCallback: _ => IsSet(pullEnables, index),
                        writeCallback: (_, value) => SetBit(ref pullEnables, index, value))
                    .WithReservedBits(3, 3)
                    .WithFlag(6, name: "DRVSTR",
                        valueProviderCallback: _ => IsSet(driveStrengths, index),
                        writeCallback: (_, value) => SetBit(ref driveStrengths, index, value))
                    .WithReservedBits(7, 1)
                    .WithWriteCallback((_, __) => Update());
            });
        }

        private uint control;
        private uint eventControl;

        // One bit for each pin
        private uint directions;
        private uint outputs;
        private uint inputEnables;
        private uint pullEnables;
        private uint muxEnables;
        private uint driveStrengths;
        private uint functionE;
        private uint peripheralLevels;
        private uint externalDriven;
        private uint external;
        private uint pullUpOutside;
        // What the chip puts on the pads
        private uint pads;

        private readonly byte[] muxFunction;
        private readonly IGPIO[] lines;

        private const int FunctionE = 4;

        private enum Registers
        {
            Direction = 0x00,
            DirectionClear = 0x04,
            DirectionSet = 0x08,
            DirectionToggle = 0x0C,
            Output = 0x10,
            OutputClear = 0x14,
            OutputSet = 0x18,
            OutputToggle = 0x1C,
            Input = 0x20,
            Control = 0x24,
            WriteConfiguration = 0x28,
            EventControl = 0x2C,
            PeripheralMultiplexing = 0x30,
            PinConfiguration = 0x40,
        }
    }
}
