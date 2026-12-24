using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // Reset controller of the SAM D5x/E5x family (DS60001507, chapter 16).
    //
    // GPIO input 0: system reset request (NVIC SYSRESETREQ), 1: watchdog reset request. A rising edge resets the
    // machine and RCAUSE tells the reason afterwards. RCAUSE = POR after the machine was created and EXT after
    // "machine Reset" in the monitor. SRAM and flash keep their contents over all of these.
    //
    // Not modelled: backup and hibernate exit (BKUPEXIT reads 0), brown-out resets.
    public class SAMD5_RSTC : IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral, IKnownSize, IGPIOReceiver
    {
        public SAMD5_RSTC(IMachine machine)
        {
            this.machine = machine;
            cause = PowerOnReset;
        }

        public void Reset()
        {
            cause = pendingCause != 0 ? pendingCause : ExternalReset;
            pendingCause = 0;
        }

        public void OnGPIO(int number, bool value)
        {
            if(number < 0 || number > 1)
            {
                this.Log(LogLevel.Warning, "Reset request {0} out of range", number);
                return;
            }
            if(!value || pendingCause != 0)
            {
                return;
            }
            pendingCause = number == 0 ? SystemReset : WatchdogReset;
            this.Log(LogLevel.Info, "{0} reset", number == 0 ? "System" : "Watchdog");
            machine.RequestReset();
        }

        public byte ReadByte(long offset)
        {
            return offset == 0 ? cause : (byte)0;
        }

        public ushort ReadWord(long offset)
        {
            return ReadByte(offset);
        }

        public uint ReadDoubleWord(long offset)
        {
            return ReadByte(offset);
        }

        public void WriteByte(long offset, byte value)
        {
            this.Log(LogLevel.Warning, "Write to the read-only register at 0x{0:X}", offset);
        }

        public void WriteWord(long offset, ushort value)
        {
            WriteByte(offset, (byte)value);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            WriteByte(offset, (byte)value);
        }

        public long Size => 0x400;

        private byte cause;
        private byte pendingCause;

        private readonly IMachine machine;

        private const byte PowerOnReset = 0x01;
        private const byte ExternalReset = 0x10;
        private const byte WatchdogReset = 0x20;
        private const byte SystemReset = 0x40;
    }
}
