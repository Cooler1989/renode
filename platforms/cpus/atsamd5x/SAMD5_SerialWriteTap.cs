using System;
using System.Linq;

using Antmicro.Migrant;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Utilities;

using ELFSharp.ELF.Sections;

namespace Antmicro.Renode.Peripherals.UART
{
    // Debugging aid, NOT a hardware model. Hooks a firmware function of the form
    //     size_t write(this, const uint8_t *buffer, size_t size)
    // and emits the buffer as UART characters, so output the firmware sends to a peripheral that is not
    // modelled (the Arduino core's USB CDC `SerialUSB`) can be shown with showAnalyzer or checked with a
    // terminal tester. Registers are read on function entry (AAPCS: R0 = this, R1 = buffer, R2 = size).
    //
    //   usbSerialTap: UART.SAMD5_SerialWriteTap @ sysbus
    //       cpu: cpu0
    //   (after LoadELF) usbSerialTap AttachToSymbol $bin "_ZN7Serial_5writeEPKhj"
    public class SAMD5_SerialWriteTap : IUART
    {
        public SAMD5_SerialWriteTap(IMachine machine, ICpuSupportingGdb cpu)
        {
            this.machine = machine;
            this.cpu = cpu;
        }

        // Takes the linker (mangled) name and looks it up in the ELF itself: the symbols LoadELF gives to the
        // system bus are demangled without argument types, so overloads of write() cannot be told apart there.
        public void AttachToSymbol(ReadFilePath elfFile, string symbol, int bufferRegister = 1, int lengthRegister = 2)
        {
            using(var elf = ELFUtils.LoadELF(elfFile))
            {
                var entry = elf.Sections.OfType<SymbolTable<uint>>().SelectMany(x => x.Entries).FirstOrDefault(x => x.Name == symbol);
                if(entry == null)
                {
                    throw new RecoverableException($"No symbol '{symbol}' in {elfFile}");
                }
                AttachToAddress(entry.Value, bufferRegister, lengthRegister);
            }
        }

        public void AttachToAddress(ulong address, int bufferRegister = 1, int lengthRegister = 2)
        {
            // Thumb function symbols have bit 0 set
            address &= ~1UL;
            cpu.AddHook(address, (c, pc) =>
            {
                var buffer = c.GetRegister(bufferRegister).RawValue;
                var length = c.GetRegister(lengthRegister).RawValue;
                if(length > MaxLength)
                {
                    this.Log(LogLevel.Warning, "Write of {0} bytes truncated to {1}", length, MaxLength);
                    length = MaxLength;
                }
                var bytes = machine.SystemBus.ReadBytes(buffer, (int)length, context: c);
                foreach(var b in bytes)
                {
                    CharReceived?.Invoke(b);
                }
            });
            this.Log(LogLevel.Info, "Tapping writes at 0x{0:X}", address);
        }

        public void WriteChar(byte value)
        {
            // Input towards the firmware is not supported
        }

        public void Reset()
        {
        }

        public uint BaudRate => 115200;

        public Bits StopBits => Bits.One;

        public Parity ParityBit => Parity.None;

        [field: Transient]
        public event Action<byte> CharReceived;

        private readonly IMachine machine;
        private readonly ICpuSupportingGdb cpu;

        private const ulong MaxLength = 4096;
    }
}
