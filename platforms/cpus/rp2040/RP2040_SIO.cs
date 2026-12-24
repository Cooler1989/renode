using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.GPIOPort;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // Single-cycle IO: core number, GPIO, the FIFOs between the cores, spinlocks and dividers. Each core sees its own side.
    // Not modelled: the interpolators.
    public class RP2040_SIO : RP2040_Peripheral
    {
        public RP2040_SIO(IMachine machine, RP2040_GPIO gpio, RP2040_GPIO gpioQspi) : base(machine)
        {
            banks = new[] { gpio, gpioQspi };
            IRQ0 = new GPIO();
            IRQ1 = new GPIO();
            for(var i = 0; i < 2; i++)
            {
                cores[i] = new Core();
            }
            Reset();
        }

        public override void Reset()
        {
            locks = 0;
            foreach(var core in cores)
            {
                core.Reset();
            }
            for(var bank = 0; bank < 2; bank++)
            {
                SetOutputs(bank, 0);
                SetEnables(bank, 0);
            }
            UpdateInterrupts();
        }

        public GPIO IRQ0 { get; }

        public GPIO IRQ1 { get; }

        // No aliases here
        public override long Size => 0x1000;

        protected override uint Read(long register)
        {
            switch(register)
            {
            case 0x00:
                return (uint)Current;
            case 0x04:
                return banks[0].ReadInputs();
            case 0x08:
                return banks[1].Inputs;
            case 0x10:
            case 0x30:
                return outputs[register == 0x10 ? 0 : 1];
            case 0x20:
                return enables[0];
            case 0x40:
                return enables[1];
            case 0x50:
            {
                var core = cores[Current];
                return (core.Inbox.Count > 0 ? 1u : 0) | (cores[1 - Current].Inbox.Count < FifoDepth ? 2u : 0)
                    | (core.Overflow ? 4u : 0) | (core.Underflow ? 8u : 0);
            }
            case 0x58:
            {
                var core = cores[Current];
                if(core.Inbox.Count == 0)
                {
                    core.Underflow = true;
                    UpdateInterrupts();
                    return 0;
                }
                var value = core.Inbox.Dequeue();
                UpdateInterrupts();
                return value;
            }
            case 0x5C:
                return locks;
            case 0x60:
            case 0x68:
                return cores[Current].Dividend;
            case 0x64:
            case 0x6C:
                return cores[Current].Divisor;
            case 0x70:
                cores[Current].Dirty = false;
                return cores[Current].Quotient;
            case 0x74:
                return cores[Current].Remainder;
            case 0x78:
                return 1u | (cores[Current].Dirty ? 2u : 0);
            default:
                if(register >= 0x100 && register < 0x180)
                {
                    // Reading takes the lock if it is free. It does not matter which core has it: not even its owner gets
                    // it twice.
                    var bit = 1u << (int)((register - 0x100) / 4);
                    if((locks & bit) != 0)
                    {
                        return 0;
                    }
                    locks |= bit;
                    return bit;
                }
                return Unhandled(register);
            }
        }

        protected override void Write(long register, uint value)
        {
            switch(register)
            {
            case 0x10:
            case 0x14:
            case 0x18:
            case 0x1C:
                SetOutputs(0, Combine(outputs[0], register, value));
                break;
            case 0x20:
            case 0x24:
            case 0x28:
            case 0x2C:
                SetEnables(0, Combine(enables[0], register, value));
                break;
            case 0x30:
            case 0x34:
            case 0x38:
            case 0x3C:
                SetOutputs(1, Combine(outputs[1], register, value));
                break;
            case 0x40:
            case 0x44:
            case 0x48:
            case 0x4C:
                SetEnables(1, Combine(enables[1], register, value));
                break;
            case 0x50:
                // Any write clears both flags, also of 0. The SVD says "write 1 to clear", but the boot ROM of core 1 always leaves
                // ROE set, and embassy-rp's interrupt handler, which works on the chip, writes 0.
                cores[Current].Overflow = false;
                cores[Current].Underflow = false;
                UpdateInterrupts();
                break;
            case 0x54:
            {
                var other = cores[1 - Current];
                if(other.Inbox.Count < FifoDepth)
                {
                    other.Inbox.Enqueue(value);
                }
                else
                {
                    cores[Current].Overflow = true;
                }
                UpdateInterrupts();
                break;
            }
            case 0x60:
            case 0x68:
                cores[Current].Dividend = value;
                cores[Current].Divide(register == 0x68);
                break;
            case 0x64:
            case 0x6C:
                cores[Current].Divisor = value;
                cores[Current].Divide(register == 0x6C);
                break;
            case 0x70:
                cores[Current].Quotient = value;
                cores[Current].Dirty = true;
                break;
            case 0x74:
                cores[Current].Remainder = value;
                cores[Current].Dirty = true;
                break;
            default:
                if(register >= 0x100 && register < 0x180)
                {
                    locks &= ~(1u << (int)((register - 0x100) / 4));
                    break;
                }
                Unhandled(register, value);
                break;
            }
        }

        // The register, and its set, clear and xor versions behind it
        private static uint Combine(uint old, long register, uint value)
        {
            switch(register & 0xC)
            {
            case 0x4:
                return old | value;
            case 0x8:
                return old & ~value;
            case 0xC:
                return old ^ value;
            default:
                return value;
            }
        }

        private void SetOutputs(int bank, uint value)
        {
            outputs[bank] = value & Pins(bank);
            banks[bank].SetOutputs(RP2040_GPIO.SIO, Pins(bank), outputs[bank]);
        }

        private void SetEnables(int bank, uint value)
        {
            enables[bank] = value & Pins(bank);
            banks[bank].SetOutputEnables(RP2040_GPIO.SIO, Pins(bank), enables[bank]);
        }

        private uint Pins(int bank)
        {
            return (1u << banks[bank].NumberOfPins) - 1;
        }

        private void UpdateInterrupts()
        {
            SetLine(IRQ0, ref line0, cores[0].Interrupt);
            SetLine(IRQ1, ref line1, cores[1].Interrupt);
        }

        // Accesses from the monitor count as core 0
        private int Current => machine.SystemBus.TryGetCurrentCPU(out var cpu) ? (machine.SystemBus.GetCPUSlot(cpu) == 1 ? 1 : 0) : 0;

        private bool line0;
        private bool line1;
        private uint locks;

        private readonly uint[] outputs = new uint[2];
        private readonly uint[] enables = new uint[2];
        private readonly Core[] cores = new Core[2];
        private readonly RP2040_GPIO[] banks;

        private const int FifoDepth = 8;

        private class Core
        {
            public void Reset()
            {
                Inbox.Clear();
                Overflow = false;
                Underflow = false;
                Dividend = 0;
                Divisor = 0;
                Quotient = 0;
                Remainder = 0;
                Dirty = false;
            }

            public void Divide(bool signed)
            {
                Dirty = true;
                if(Divisor == 0)
                {
                    // Datasheet 2.3.1.5: the quotient is all ones, or +1 for a negative signed dividend
                    Quotient = signed && (int)Dividend < 0 ? 1 : uint.MaxValue;
                    Remainder = Dividend;
                }
                else if(signed)
                {
                    Quotient = (uint)((long)(int)Dividend / (int)Divisor);
                    Remainder = (uint)((long)(int)Dividend % (int)Divisor);
                }
                else
                {
                    Quotient = Dividend / Divisor;
                    Remainder = Dividend % Divisor;
                }
            }

            public bool Interrupt => Inbox.Count > 0 || Overflow || Underflow;

            public uint Dividend;
            public uint Divisor;
            public uint Quotient;
            public uint Remainder;
            public bool Dirty;
            public bool Overflow;
            public bool Underflow;
            public readonly Queue<uint> Inbox = new Queue<uint>();
        }
    }
}
