using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    // Watchdog timer of the SAM D5x/E5x family (DS60001507, chapter 20), clocked at 1.024 kHz.
    //
    // IRQ: early warning. ResetRequest: rises when the watchdog bites, connected to the reset controller.
    // Normal and window mode. A wrong CLEAR key, or a clear in the closed window, resets at once.
    //
    // The registers start at 0 instead of the values of the NVM User Row, which is not modelled: the watchdog is off
    // after every reset, also when CTRLA.ALWAYSON was set. Not modelled: PAC write protection.
    public class SAMD5_WDT : IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral, IKnownSize
    {
        public SAMD5_WDT(IMachine machine)
        {
            IRQ = new GPIO();
            ResetRequest = new GPIO();
            timeout = new LimitTimer(machine.ClockSource, ClockFrequency, this, "timeout", 8, Direction.Ascending,
                workMode: WorkMode.OneShot, eventEnabled: true);
            timeout.LimitReached += () => RequestReset("not cleared in time");
            earlyWarning = new LimitTimer(machine.ClockSource, ClockFrequency, this, "early warning", 8, Direction.Ascending,
                workMode: WorkMode.OneShot, eventEnabled: true);
            earlyWarning.LimitReached += () =>
            {
                interruptFlag = true;
                UpdateInterrupt();
            };
            Reset();
        }

        public void Reset()
        {
            timeout.Enabled = false;
            earlyWarning.Enabled = false;
            control = 0;
            configuration = 0;
            earlyWarningControl = 0;
            interruptEnable = false;
            interruptFlag = false;
            ResetRequest.Unset();
            UpdateInterrupt();
        }

        public byte ReadByte(long offset)
        {
            switch(offset)
            {
                case 0x00:
                    return control;
                case 0x01:
                    return configuration;
                case 0x02:
                    return earlyWarningControl;
                case 0x04:
                case 0x05:
                    return (byte)(interruptEnable ? 1 : 0);
                case 0x06:
                    return (byte)(interruptFlag ? 1 : 0);
                default:
                    // SYNCBUSY, write-only CLEAR, reserved
                    return 0;
            }
        }

        public void WriteByte(long offset, byte value)
        {
            switch(offset)
            {
                case 0x00:
                    WriteControl(value);
                    break;
                case 0x01:
                    if(CheckWritable("CONFIG"))
                    {
                        configuration = value;
                    }
                    break;
                case 0x02:
                    if(CheckWritable("EWCTRL"))
                    {
                        earlyWarningControl = (byte)(value & 0xF);
                    }
                    break;
                case 0x04:
                    interruptEnable &= (value & 1) == 0;
                    break;
                case 0x05:
                    interruptEnable |= (value & 1) != 0;
                    break;
                case 0x06:
                    interruptFlag &= (value & 1) == 0;
                    break;
                case 0x0C:
                    Clear(value);
                    break;
            }
            UpdateInterrupt();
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
            return ReadWord(offset) | ((uint)ReadWord(offset + 2) << 16);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            WriteWord(offset, (ushort)value);
            WriteWord(offset + 2, (ushort)(value >> 16));
        }

        public GPIO IRQ { get; }

        public GPIO ResetRequest { get; }

        public long Size => 0x400;

        private static ulong Cycles(int code, int maximum)
        {
            // Reserved codes behave like the longest period
            return 8UL << Math.Min(code, maximum);
        }

        private void WriteControl(byte value)
        {
            if((control & AlwaysOn) != 0)
            {
                this.Log(LogLevel.Warning, "Ignoring write to CTRLA: ALWAYSON is set");
                return;
            }
            var wasRunning = Running;
            if(!wasRunning)
            {
                control = (byte)((control & ~WindowEnable) | (value & WindowEnable));
            }
            control = (byte)((control & WindowEnable) | (value & (AlwaysOn | EnableBit)));
            if(Running && !wasRunning)
            {
                Restart();
            }
            else if(!Running)
            {
                timeout.Enabled = false;
                earlyWarning.Enabled = false;
            }
        }

        private void Clear(byte key)
        {
            if(!Running)
            {
                return;
            }
            if(key != ClearKey)
            {
                RequestReset($"wrong key 0x{key:X} written to CLEAR");
                return;
            }
            if((control & WindowEnable) != 0 && timeout.Value < ClosedWindow)
            {
                RequestReset("cleared in the closed window");
                return;
            }
            Restart();
        }

        private void Restart()
        {
            timeout.Value = 0;
            timeout.Limit = ((control & WindowEnable) != 0 ? ClosedWindow : 0) + Cycles(configuration & 0xF, 0xB);
            timeout.Enabled = true;
            earlyWarning.Value = 0;
            // In window mode the early warning marks the start of the open window
            earlyWarning.Limit = (control & WindowEnable) != 0 ? ClosedWindow : Cycles(earlyWarningControl, 0xA);
            earlyWarning.Enabled = true;
        }

        private void RequestReset(string reason)
        {
            this.Log(LogLevel.Warning, "Watchdog reset: {0}", reason);
            ResetRequest.Set();
        }

        private void UpdateInterrupt()
        {
            IRQ.Set(interruptFlag && interruptEnable);
        }

        private bool CheckWritable(string name)
        {
            if(Running)
            {
                this.Log(LogLevel.Warning, "Ignoring write to {0} while the watchdog is enabled", name);
            }
            return !Running;
        }

        private bool Running => (control & (EnableBit | AlwaysOn)) != 0;

        private ulong ClosedWindow => Cycles(configuration >> 4, 0xB);

        private byte control;
        private byte configuration;
        private byte earlyWarningControl;
        private bool interruptEnable;
        private bool interruptFlag;

        private readonly LimitTimer timeout;
        private readonly LimitTimer earlyWarning;

        private const ulong ClockFrequency = 1024;
        private const byte ClearKey = 0xA5;
        private const byte EnableBit = 0x02;
        private const byte WindowEnable = 0x04;
        private const byte AlwaysOn = 0x80;
    }
}
