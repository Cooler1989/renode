using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.IRQControllers;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // Crystal oscillator: stable as soon as it is enabled.
    public class RP2040_XOSC : RP2040_Peripheral
    {
        public RP2040_XOSC(IMachine machine, uint frequency = 12000000) : base(machine)
        {
            Frequency = frequency;
            Reset();
        }

        public override void Reset()
        {
            control = 0;
            startup = 0;
            Changed?.Invoke();
        }

        public bool Enabled => (control >> 12) == 0xFAB;

        public uint Frequency { get; }

        public event Action Changed;

        protected override uint Read(long register)
        {
            switch(register)
            {
            case 0x00:
                return control;
            case 0x04:
                return Enabled ? 0x80001000u : 0;
            case 0x08:
                return 0x77616B65; // DORMANT: "wake"
            case 0x0C:
                return startup;
            case 0x1C:
                return 0; // COUNT: has run down
            default:
                return Unhandled(register);
            }
        }

        protected override void Write(long register, uint value)
        {
            switch(register)
            {
            case 0x00:
                control = value & 0xFFFFFF;
                Changed?.Invoke();
                break;
            case 0x04:
                break;
            case 0x0C:
                startup = value;
                break;
            default:
                Unhandled(register, value);
                break;
            }
        }

        private uint control;
        private uint startup;
    }

    // Ring oscillator. Its frequency is a nominal one: on the chip it differs from part to part.
    public class RP2040_ROSC : RP2040_Peripheral
    {
        public RP2040_ROSC(IMachine machine) : base(machine)
        {
            Reset();
        }

        public override void Reset()
        {
            control = 0xAA0;
            divider = 16;
            freqA = 0;
            freqB = 0;
            phase = 8;
            Changed?.Invoke();
        }

        // Random bits differ at each start, as on the chip. A seed other than 0 makes them repeatable.
        public int Seed
        {
            set => random = value == 0 ? new Random() : new Random(value);
        }

        public bool Enabled => (control >> 12) != 0xD1E;

        public uint Frequency => (uint)(NominalFrequency * 16UL / divider);

        public event Action Changed;

        protected override uint Read(long register)
        {
            switch(register)
            {
            case 0x00:
                return control;
            case 0x04:
                return freqA;
            case 0x08:
                return freqB;
            case 0x0C:
                return 0x77616B65;
            case 0x10:
                return 0xAA0 + (divider & 0x1F);
            case 0x14:
                return phase;
            case 0x18:
                return Enabled ? 0x80011000u : 0;
            case 0x1C:
                return (uint)random.Next(2);
            case 0x20:
                return 0;
            default:
                return Unhandled(register);
            }
        }

        protected override uint Peek(long register)
        {
            return register == 0x1C ? 0 : Read(register);
        }

        protected override void Write(long register, uint value)
        {
            switch(register)
            {
            case 0x00:
                control = value & 0xFFFFFF;
                break;
            case 0x04:
                freqA = value & 0x7777; // The password reads as 0
                break;
            case 0x08:
                freqB = value & 0x7777;
                break;
            case 0x10:
                // 0xaa0 + divider, 0 means 32; any other value is taken as 32
                divider = value > 0xAA0 && value < 0xAC0 ? value - 0xAA0 : 32;
                break;
            case 0x14:
                phase = value & 0xF;
                break;
            case 0x18:
                break;
            default:
                Unhandled(register, value);
                return;
            }
            Changed?.Invoke();
        }

        private uint control;
        private uint divider;
        private uint freqA;
        private uint freqB;
        private uint phase;
        private Random random = new Random();

        private const uint NominalFrequency = 6500000;
    }

    // PLL: locks at once when it is powered and has a feedback divider.
    public class RP2040_PLL : RP2040_Peripheral
    {
        public RP2040_PLL(IMachine machine, RP2040_XOSC xosc) : base(machine)
        {
            this.xosc = xosc;
            Reset();
        }

        public override void Reset()
        {
            control = 1;
            power = 0x2D;
            feedback = 0;
            postDividers = 0x77000;
            Changed?.Invoke();
        }

        public bool Locked => xosc.Enabled && (power & 0x21) == 0 && feedback != 0;

        // 0 while it does not run
        public uint Frequency
        {
            get
            {
                var reference = xosc.Frequency / Math.Max(control & 0x3F, 1);
                if((control & 0x100) != 0)
                {
                    return reference;
                }
                var divider = Math.Max((postDividers >> 16) & 7, 1) * Math.Max((postDividers >> 12) & 7, 1);
                return Locked && (power & 8) == 0 ? (uint)((ulong)reference * feedback / divider) : 0;
            }
        }

        public event Action Changed;

        protected override uint Read(long register)
        {
            switch(register)
            {
            case 0x0:
                return control | (Locked ? 0x80000000 : 0);
            case 0x4:
                return power;
            case 0x8:
                return feedback;
            case 0xC:
                return postDividers;
            default:
                return Unhandled(register);
            }
        }

        protected override void Write(long register, uint value)
        {
            switch(register)
            {
            case 0x0:
                control = value & 0x13F;
                break;
            case 0x4:
                power = value & 0x2D;
                break;
            case 0x8:
                feedback = value & 0xFFF;
                break;
            case 0xC:
                postDividers = value & 0x77000;
                break;
            default:
                Unhandled(register, value);
                return;
            }
            Changed?.Invoke();
        }

        private uint control;
        private uint power;
        private uint feedback;
        private uint postDividers;

        private readonly RP2040_XOSC xosc;
    }

    // Clock generators: sources and dividers give frequencies, which other models ask for. Switching is immediate.
    // Not modelled: clock outputs and inputs on pins, resus, and what happens to a block whose clock is off.
    public class RP2040_Clocks : RP2040_Peripheral
    {
        public RP2040_Clocks(IMachine machine, RP2040_XOSC xosc, RP2040_ROSC rosc, RP2040_PLL pllSys, RP2040_PLL pllUsb,
            NVIC nvic0 = null, NVIC nvic1 = null) : base(machine)
        {
            this.xosc = xosc;
            this.rosc = rosc;
            this.pllSys = pllSys;
            this.pllUsb = pllUsb;
            this.nvic0 = nvic0;
            this.nvic1 = nvic1;
            IRQ = new GPIO();
            Reset();
            xosc.Changed += Update;
            rosc.Changed += Update;
            pllSys.Changed += Update;
            pllUsb.Changed += Update;
        }

        public override void Reset()
        {
            Array.Clear(registers, 0, registers.Length);
            foreach(var divider in new[] { 0x04, 0x10, 0x1C, 0x28, 0x34, 0x40, 0x4C, 0x58, 0x64, 0x70 })
            {
                registers[divider / 4] = 0x100;
            }
            registers[0x78 / 4] = 0xFF;
            registers[0x88 / 4] = 0x1FFFFFF;
            registers[0x8C / 4] = 1;
            registers[0x90 / 4] = 8;
            registers[0xA0 / 4] = 0xFFFFFFFF;
            registers[0xA4 / 4] = 0x7FFF;
            registers[0xA8 / 4] = 0xFFFFFFFF;
            registers[0xAC / 4] = 0x7FFF;
            Update();
        }

        // Frequencies in Hz; 0 for a clock that does not run
        public uint Reference { get; private set; }

        public uint System { get; private set; }

        public uint Peripheral => Enabled(0x48) ? Divide(PeripheralSource(), 0x4C) : 0;

        public uint USB => Enabled(0x54) ? Divide(CommonSource(0x54), 0x58) : 0;

        public uint ADC => Enabled(0x60) ? Divide(CommonSource(0x60), 0x64) : 0;

        public uint RTC => Enabled(0x6C) ? Divide(CommonSource(0x6C), 0x70) : 0;

        public GPIO IRQ { get; }

        // The system or the reference clock has another frequency
        public event Action Changed;

        protected override uint Read(long register)
        {
            switch(register)
            {
            case 0x08:
            case 0x14:
            case 0x20:
            case 0x2C:
            case 0x50:
            case 0x5C:
            case 0x68:
            case 0x74:
                return 1; // Clocks without a glitchless multiplexer
            case 0x38:
                return 1u << (int)(registers[0x30 / 4] & 3);
            case 0x44:
                return 1u << (int)(registers[0x3C / 4] & 1);
            case 0x7C:
                return 0;
            case 0x98:
                return registers[0x94 / 4] == 0 ? 0 : 0x11u; // DONE, PASS
            case 0x9C:
                return (uint)((ulong)Measured(registers[0x94 / 4]) * 32 / 1000);
            case 0xB0:
                return registers[0xA0 / 4];
            case 0xB4:
                return registers[0xA4 / 4];
            case 0xB8:
            case 0xC4:
                return 0;
            default:
                return register < 0xC8 ? registers[register / 4] : Unhandled(register);
            }
        }

        protected override void Write(long register, uint value)
        {
            if(register >= 0xC8)
            {
                Unhandled(register, value);
                return;
            }
            registers[register / 4] = value;
            if(register >= 0x30 && register < 0x48)
            {
                Update();
            }
        }

        private void Update()
        {
            var reference = Divide(ReferenceSource(), 0x34, 3);
            var system = (registers[0x3C / 4] & 1) == 0 ? reference : SystemAuxiliary();
            system = Divide(system, 0x40);
            if(reference == Reference && system == System)
            {
                return;
            }
            Reference = reference;
            System = system;
            this.Log(LogLevel.Debug, "clk_ref {0} Hz, clk_sys {1} Hz", reference, system);
            if(system != 0)
            {
                foreach(var nvic in new[] { nvic0, nvic1 })
                {
                    if(nvic != null)
                    {
                        nvic.Frequency = system;
                    }
                }
            }
            Changed?.Invoke();
        }

        private uint ReferenceSource()
        {
            switch(registers[0x30 / 4] & 3)
            {
            case 0:
                return RingOscillator;
            case 1:
                return ((registers[0x30 / 4] >> 5) & 3) == 0 ? pllUsb.Frequency : NoSource("clk_ref");
            case 2:
                return Crystal;
            default:
                return 0;
            }
        }

        private uint SystemAuxiliary()
        {
            switch((registers[0x3C / 4] >> 5) & 7)
            {
            case 0:
                return pllSys.Frequency;
            case 1:
                return pllUsb.Frequency;
            case 2:
                return RingOscillator;
            case 3:
                return Crystal;
            default:
                return NoSource("clk_sys");
            }
        }

        private uint PeripheralSource()
        {
            switch((registers[0x48 / 4] >> 5) & 7)
            {
            case 0:
                return System;
            case 1:
                return pllSys.Frequency;
            case 2:
                return pllUsb.Frequency;
            case 3:
                return RingOscillator;
            case 4:
                return Crystal;
            default:
                return NoSource("clk_peri");
            }
        }

        // USB, ADC, RTC
        private uint CommonSource(int control)
        {
            switch((registers[control / 4] >> 5) & 7)
            {
            case 0:
                return pllUsb.Frequency;
            case 1:
                return pllSys.Frequency;
            case 2:
                return RingOscillator;
            case 3:
                return Crystal;
            default:
                return NoSource("a clock");
            }
        }

        private uint NoSource(string clock)
        {
            this.Log(LogLevel.Warning, "The source of {0} is a pin or invalid, which is not modelled", clock);
            return 0;
        }

        private uint Measured(uint source)
        {
            switch(source)
            {
            case 1:
                return pllSys.Frequency;
            case 2:
                return pllUsb.Frequency;
            case 3:
            case 4:
                return RingOscillator;
            case 5:
                return Crystal;
            case 8:
                return Reference;
            case 9:
                return System;
            case 10:
                return Peripheral;
            case 11:
                return USB;
            case 12:
                return ADC;
            case 13:
                return RTC;
            default:
                return 0;
            }
        }

        private bool Enabled(int control)
        {
            return (registers[control / 4] & 0x800) != 0;
        }

        private uint Divide(uint frequency, int divider, uint integerMask = 0xFFFFFF)
        {
            // Integer part in bits 8 and up, fraction below. 0 means the largest divider.
            ulong value = registers[divider / 4];
            var integer = (value >> 8) & integerMask;
            if(integer == 0)
            {
                integer = (ulong)integerMask + 1;
            }
            return (uint)(((ulong)frequency << 8) / ((integer << 8) | (value & 0xFF)));
        }

        private uint RingOscillator => rosc.Enabled ? rosc.Frequency : 0;

        private uint Crystal => xosc.Enabled ? xosc.Frequency : 0;

        private readonly uint[] registers = new uint[0xC8 / 4];
        private readonly RP2040_XOSC xosc;
        private readonly RP2040_ROSC rosc;
        private readonly RP2040_PLL pllSys;
        private readonly RP2040_PLL pllUsb;
        private readonly NVIC nvic0;
        private readonly NVIC nvic1;
    }
}
