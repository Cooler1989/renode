using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.IRQControllers
{
    // External Interrupt Controller of the SAM D5x/E5x family (DS60001507, chapter 23).
    //
    // GPIO inputs 0..15: level of the pad routed to EXTINT0..15. The pad-to-line routing is fixed in the .repl;
    //   PORT.PMUX is not consulted.
    // GPIO outputs 0..15: interrupt lines EXTINT0..15.
    // GPIO outputs 16..31: event outputs of EXTINT0..15 (EVSYS generators EIC_EXTINT_n). With a level sense the
    //   output follows the detection condition, with an edge sense it is a pulse per detected edge.
    //
    // Detection is immediate: the EIC clock, the majority vote filter and the debouncer add no delay and
    // reject no glitches (FILTEN, ASYNCH, DEBOUNCEN and DPRESCALER are stored only).
    // Not modelled: NMI, PAC write protection.
    public class SAMD5_EIC : IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral, IKnownSize, IGPIOReceiver, INumberedGPIOOutput
    {
        public SAMD5_EIC()
        {
            Connections = new ReadOnlyDictionary<int, IGPIO>(
                Enumerable.Range(0, 2 * NumberOfLines).ToDictionary(x => x, _ => (IGPIO)new GPIO()));
            Reset();
        }

        public void Reset()
        {
            // The pad levels are external to the block and survive a reset
            enabled = false;
            clockSelect = false;
            nmiControl = 0;
            eventControl = 0;
            interruptEnable = 0;
            interruptFlag = 0;
            asynchronous = 0;
            configuration[0] = 0;
            configuration[1] = 0;
            debouncerEnable = 0;
            debouncePrescaler = 0;
            Update();
        }

        public void OnGPIO(int number, bool value)
        {
            if(number < 0 || number >= NumberOfLines)
            {
                this.Log(LogLevel.Warning, "EXTINT input {0} out of range", number);
                return;
            }
            var mask = 1u << number;
            if(((pins & mask) != 0) == value)
            {
                return;
            }
            pins ^= mask;
            if(!enabled)
            {
                return;
            }

            var sense = GetSense(number);
            if(sense == Sense.Both || sense == (value ? Sense.Rise : Sense.Fall))
            {
                interruptFlag |= mask;
                if((eventControl & mask) != 0)
                {
                    Connections[NumberOfLines + number].Blink();
                }
            }
            Update();
        }

        public uint ReadDoubleWord(long offset)
        {
            switch((Registers)offset)
            {
                case Registers.ControlA:
                    // NMICTRL is bits 15:8, NMIFLAG bits 31:16
                    return (enabled ? 0x2u : 0) | (clockSelect ? 0x10u : 0) | (nmiControl << 8);
                case Registers.SynchronizationBusy:
                    return 0;
                case Registers.EventControl:
                    return eventControl;
                case Registers.InterruptEnableClear:
                case Registers.InterruptEnableSet:
                    return interruptEnable;
                case Registers.InterruptFlag:
                    return interruptFlag;
                case Registers.Asynchronous:
                    return asynchronous;
                case Registers.Configuration0:
                    return configuration[0];
                case Registers.Configuration1:
                    return configuration[1];
                case Registers.DebouncerEnable:
                    return debouncerEnable;
                case Registers.DebouncePrescaler:
                    return debouncePrescaler;
                case Registers.PinState:
                    return pins;
                default:
                    this.LogUnhandledRead(offset);
                    return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            WriteMasked(offset, value, 0xFFFFFFFF);
        }

        public ushort ReadWord(long offset)
        {
            return (ushort)(ReadDoubleWord(offset & ~3) >> (int)(8 * (offset & 3)));
        }

        public void WriteWord(long offset, ushort value)
        {
            var shift = (int)(8 * (offset & 3));
            WriteMasked(offset & ~3, (uint)value << shift, 0xFFFFu << shift);
        }

        public byte ReadByte(long offset)
        {
            return (byte)(ReadDoubleWord(offset & ~3) >> (int)(8 * (offset & 3)));
        }

        public void WriteByte(long offset, byte value)
        {
            var shift = (int)(8 * (offset & 3));
            WriteMasked(offset & ~3, (uint)value << shift, 0xFFu << shift);
        }

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        public long Size => 0x400;

        private void WriteMasked(long offset, uint value, uint mask)
        {
            value &= mask;
            switch((Registers)offset)
            {
                case Registers.ControlA:
                    WriteControl(value, mask);
                    break;
                case Registers.EventControl:
                    WriteProtected(ref eventControl, value, mask & LinesMask, "EVCTRL");
                    break;
                case Registers.InterruptEnableClear:
                    interruptEnable &= ~value;
                    break;
                case Registers.InterruptEnableSet:
                    interruptEnable |= value & LinesMask;
                    break;
                case Registers.InterruptFlag:
                    interruptFlag &= ~value;
                    break;
                case Registers.Asynchronous:
                    WriteProtected(ref asynchronous, value, mask & LinesMask, "ASYNCH");
                    break;
                case Registers.Configuration0:
                    WriteProtected(ref configuration[0], value, mask, "CONFIG0");
                    break;
                case Registers.Configuration1:
                    WriteProtected(ref configuration[1], value, mask, "CONFIG1");
                    break;
                case Registers.DebouncerEnable:
                    WriteProtected(ref debouncerEnable, value, mask & LinesMask, "DEBOUNCEN");
                    break;
                case Registers.DebouncePrescaler:
                    WriteProtected(ref debouncePrescaler, value, mask & 0x100FF, "DPRESCALER");
                    break;
                default:
                    this.LogUnhandledWrite(offset, value);
                    return;
            }
            Update();
        }

        private void WriteControl(uint value, uint mask)
        {
            if((mask & 0xFF) != 0)
            {
                if((value & 0x1) != 0)
                {
                    Reset();
                    return;
                }
                if(!enabled)
                {
                    clockSelect = (value & 0x10) != 0;
                }
                enabled = (value & 0x2) != 0;
            }
            if((mask & 0xFF00) != 0)
            {
                nmiControl = (value >> 8) & 0x1F;
                if((nmiControl & 0x7) != 0)
                {
                    this.Log(LogLevel.Warning, "NMI detection is not modelled (NMICTRL = 0x{0:X})", nmiControl);
                }
            }
        }

        private void WriteProtected(ref uint register, uint value, uint mask, string name)
        {
            if(enabled)
            {
                this.Log(LogLevel.Warning, "Ignoring write to enable-protected {0} while the EIC is enabled", name);
                return;
            }
            register = (register & ~mask) | (value & mask);
        }

        private Sense GetSense(int line)
        {
            return (Sense)((configuration[line / 8] >> (4 * (line % 8))) & 0x7);
        }

        private void Update()
        {
            for(var i = 0; i < NumberOfLines; i++)
            {
                var mask = 1u << i;
                var level = (pins & mask) != 0;
                var sense = GetSense(i);
                var conditionMet = enabled && ((sense == Sense.High && level) || (sense == Sense.Low && !level));
                if(conditionMet)
                {
                    // a level-sensitive flag is set again at once while the level holds
                    interruptFlag |= mask;
                }
                Connections[NumberOfLines + i].Set(conditionMet && (eventControl & mask) != 0);
                Connections[i].Set((interruptFlag & interruptEnable & mask) != 0);
            }
        }

        private bool enabled;
        private bool clockSelect;
        private uint nmiControl;
        private uint eventControl;
        private uint interruptEnable;
        private uint interruptFlag;
        private uint asynchronous;
        private uint debouncerEnable;
        private uint debouncePrescaler;
        private uint pins;

        private readonly uint[] configuration = new uint[2];

        private const int NumberOfLines = 16;
        private const uint LinesMask = 0xFFFF;

        private enum Sense
        {
            None = 0,
            Rise = 1,
            Fall = 2,
            Both = 3,
            High = 4,
            Low = 5,
        }

        private enum Registers : long
        {
            ControlA = 0x00,
            SynchronizationBusy = 0x04,
            EventControl = 0x08,
            InterruptEnableClear = 0x0C,
            InterruptEnableSet = 0x10,
            InterruptFlag = 0x14,
            Asynchronous = 0x18,
            Configuration0 = 0x1C,
            Configuration1 = 0x20,
            DebouncerEnable = 0x30,
            DebouncePrescaler = 0x34,
            PinState = 0x38,
        }
    }
}
