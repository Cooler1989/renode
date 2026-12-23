using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Extensions;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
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
    // Not modelled: EVCTRL actions (stored only), CTRL.SAMPLING (stored only), DRVSTR, PAC protection.
    public class SAMD5_PORT : BaseGPIOPort, IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral, IProvidesRegisterCollection<ByteRegisterCollection>, IKnownSize
    {
        public SAMD5_PORT(IMachine machine) : base(machine, NumberOfPins)
        {
            RegistersCollection = new ByteRegisterCollection(this);
            pinIsOutput = new bool[NumberOfPins];
            inputEnabled = new bool[NumberOfPins];
            pullEnabled = new bool[NumberOfPins];
            muxEnabled = new bool[NumberOfPins];
            driveStrength = new bool[NumberOfPins];
            pinDriven = new bool[NumberOfPins];
            outputLatch = new bool[NumberOfPins];
            peripheralLevel = new bool[NumberOfPins];
            muxFunction = new byte[NumberOfPins];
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
            Array.Clear(outputLatch, 0, NumberOfPins);
            Array.Clear(pinIsOutput, 0, NumberOfPins);
            Array.Clear(inputEnabled, 0, NumberOfPins);
            Array.Clear(pullEnabled, 0, NumberOfPins);
            Array.Clear(muxEnabled, 0, NumberOfPins);
            Array.Clear(muxFunction, 0, NumberOfPins);
            // PINCFG reset value is 0x40 (DRVSTR = 1)
            for(var i = 0; i < NumberOfPins; i++)
            {
                driveStrength[i] = true;
            }
            control = 0;
            eventControl = 0;
        }

        public override void OnGPIO(int number, bool value)
        {
            if(number >= NumberOfPins && number < 2 * NumberOfPins)
            {
                peripheralLevel[number - NumberOfPins] = value;
                UpdatePad(number - NumberOfPins);
                return;
            }
            if(number < 0 || number >= NumberOfPins)
            {
                this.Log(LogLevel.Warning, "GPIO input {0} out of range", number);
                return;
            }
            pinDriven[number] = true;
            base.OnGPIO(number, value);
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
            if(offset == (long)Registers.WriteConfiguration)
            {
                return 0; // write-only
            }
            return this.ReadDoubleWordUsingByte(offset);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset == (long)Registers.WriteConfiguration)
            {
                WriteConfiguration(value);
                return;
            }
            this.WriteDoubleWordUsingByte(offset, value);
        }

        // For other models (TC, SERCOM, EIC): true when PINCFG.PMUXEN of the pin is set; function is PMUX (0 = A, 1 = B, ...).
        public bool IsPeripheralFunction(int pin, out int function)
        {
            function = muxFunction[pin];
            return muxEnabled[pin];
        }

        // Level IN reports for the pin, ignoring whether the input is sampled.
        public bool PinLevel(int pin)
        {
            if(pinIsOutput[pin] && !muxEnabled[pin])
            {
                return outputLatch[pin];
            }
            return pinDriven[pin] ? State[pin] : DrivenLevel(pin);
        }

        public ByteRegisterCollection RegistersCollection { get; }

        public long Size => 0x80;

        public const int NumberOfPins = 32;

        // Level the chip itself puts on the pad
        private bool DrivenLevel(int pin)
        {
            if(muxEnabled[pin] && muxFunction[pin] == FunctionE)
            {
                return peripheralLevel[pin];
            }
            if(pinIsOutput[pin] && !muxEnabled[pin])
            {
                return outputLatch[pin];
            }
            return pullEnabled[pin] && outputLatch[pin];
        }

        private void UpdatePad(int pin)
        {
            Connections[pin].Set(DrivenLevel(pin));
        }

        private void SetDirection(int pin, bool output)
        {
            pinIsOutput[pin] = output;
            UpdatePad(pin);
        }

        private void SetOutput(int pin, bool value)
        {
            outputLatch[pin] = value;
            UpdatePad(pin);
        }

        private bool IsSampled(int pin)
        {
            return inputEnabled[pin] || muxEnabled[pin];
        }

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
                    muxEnabled[pin] = pmuxEnable;
                    inputEnabled[pin] = inen;
                    pullEnabled[pin] = pullen;
                    driveStrength[pin] = drvstr;
                }
                if(writePmux)
                {
                    muxFunction[pin] = pmux;
                }
                UpdatePad(pin);
            });
        }

        private void DefineRegisters()
        {
            Registers.Direction.DefineMany(this, 4, (register, index) =>
            {
                register.WithFlags(0, 8, name: $"DIR[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: (j, _) => pinIsOutput[index * 8 + j],
                    writeCallback: (j, _, value) => SetDirection(index * 8 + j, value));
            });

            Registers.DirectionClear.DefineMany(this, 4, (register, index) =>
            {
                register.WithFlags(0, 8, name: $"DIRCLR[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: (j, _) => pinIsOutput[index * 8 + j],
                    writeCallback: (j, _, value) => { if(value) SetDirection(index * 8 + j, false); });
            });

            Registers.DirectionSet.DefineMany(this, 4, (register, index) =>
            {
                register.WithFlags(0, 8, name: $"DIRSET[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: (j, _) => pinIsOutput[index * 8 + j],
                    writeCallback: (j, _, value) => { if(value) SetDirection(index * 8 + j, true); });
            });

            Registers.DirectionToggle.DefineMany(this, 4, (register, index) =>
            {
                register.WithFlags(0, 8, name: $"DIRTGL[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: (j, _) => pinIsOutput[index * 8 + j],
                    writeCallback: (j, _, value) => { if(value) SetDirection(index * 8 + j, !pinIsOutput[index * 8 + j]); });
            });

            Registers.Output.DefineMany(this, 4, (register, index) =>
            {
                register.WithFlags(0, 8, name: $"OUT[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: (j, _) => outputLatch[index * 8 + j],
                    writeCallback: (j, _, value) => SetOutput(index * 8 + j, value));
            });

            Registers.OutputClear.DefineMany(this, 4, (register, index) =>
            {
                register.WithFlags(0, 8, name: $"OUTCLR[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: (j, _) => outputLatch[index * 8 + j],
                    writeCallback: (j, _, value) => { if(value) SetOutput(index * 8 + j, false); });
            });

            Registers.OutputSet.DefineMany(this, 4, (register, index) =>
            {
                register.WithFlags(0, 8, name: $"OUTSET[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: (j, _) => outputLatch[index * 8 + j],
                    writeCallback: (j, _, value) => { if(value) SetOutput(index * 8 + j, true); });
            });

            Registers.OutputToggle.DefineMany(this, 4, (register, index) =>
            {
                register.WithFlags(0, 8, name: $"OUTTGL[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: (j, _) => outputLatch[index * 8 + j],
                    writeCallback: (j, _, value) => { if(value) SetOutput(index * 8 + j, !outputLatch[index * 8 + j]); });
            });

            Registers.Input.DefineMany(this, 4, (register, index) =>
            {
                register.WithFlags(0, 8, FieldMode.Read, name: $"IN[{(index + 1) * 8 - 1}:{index * 8}]",
                    valueProviderCallback: (j, _) => IsSampled(index * 8 + j) && PinLevel(index * 8 + j));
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
                        writeCallback: (_, value) => muxFunction[2 * index] = (byte)value)
                    .WithValueField(4, 4, name: "PMUXO",
                        valueProviderCallback: _ => muxFunction[2 * index + 1],
                        writeCallback: (_, value) => muxFunction[2 * index + 1] = (byte)value)
                    .WithWriteCallback((_, __) => { UpdatePad(2 * index); UpdatePad(2 * index + 1); });
            });

            Registers.PinConfiguration.DefineMany(this, NumberOfPins, (register, index) =>
            {
                register
                    .WithFlag(0, name: "PMUXEN",
                        valueProviderCallback: _ => muxEnabled[index],
                        writeCallback: (_, value) => muxEnabled[index] = value)
                    .WithFlag(1, name: "INEN",
                        valueProviderCallback: _ => inputEnabled[index],
                        writeCallback: (_, value) => inputEnabled[index] = value)
                    .WithFlag(2, name: "PULLEN",
                        valueProviderCallback: _ => pullEnabled[index],
                        writeCallback: (_, value) => pullEnabled[index] = value)
                    .WithReservedBits(3, 3)
                    .WithFlag(6, name: "DRVSTR",
                        valueProviderCallback: _ => driveStrength[index],
                        writeCallback: (_, value) => driveStrength[index] = value)
                    .WithReservedBits(7, 1)
                    .WithWriteCallback((_, __) => UpdatePad(index));
            });
        }

        private uint control;
        private uint eventControl;

        private readonly bool[] pinIsOutput;
        private readonly bool[] inputEnabled;
        private readonly bool[] pullEnabled;
        private readonly bool[] muxEnabled;
        private readonly bool[] driveStrength;
        private readonly bool[] pinDriven;
        private readonly bool[] outputLatch;
        private readonly bool[] peripheralLevel;
        private readonly byte[] muxFunction;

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
