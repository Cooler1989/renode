using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // Base of all RP2040 models: 32-bit registers behind the bus fabric's atomic aliases (datasheet 2.1.2).
    // Every block is registered with its aliases, so its size on the bus is 0x4000:
    //   +0x0000 normal access, +0x1000 XOR, +0x2000 set bits, +0x3000 clear bits. Reads are the same everywhere.
    // Narrow writes: the bus replicates a byte or halfword over all 32 bits, and the register takes all of them (2.1.4).
    public abstract class RP2040_Peripheral : IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral, IKnownSize
    {
        protected RP2040_Peripheral(IMachine machine)
        {
            this.machine = machine;
        }

        public abstract void Reset();

        public uint ReadDoubleWord(long offset)
        {
            return Read(offset & 0xFFC);
        }

        public ushort ReadWord(long offset)
        {
            return (ushort)(Read(offset & 0xFFC) >> (int)(8 * (offset & 2)));
        }

        public byte ReadByte(long offset)
        {
            return (byte)(Read(offset & 0xFFC) >> (int)(8 * (offset & 3)));
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            var register = offset & 0xFFC;
            var alias = (offset >> 12) & 3;
            if(alias == 0)
            {
                Write(register, value);
                return;
            }
            // Bits that are cleared by writing 1 are cleared through any alias: the Pico SDK acknowledges interrupts
            // through the "clear" alias
            var clearedByOne = WriteOneToClear(register);
            var old = Peek(register);
            var changed = alias == 1 ? old ^ value : alias == 2 ? old | value : old & ~value;
            Write(register, (changed & ~clearedByOne) | (value & clearedByOne));
        }

        public void WriteWord(long offset, ushort value)
        {
            WriteDoubleWord(offset & ~3L, value * 0x10001u);
        }

        public void WriteByte(long offset, byte value)
        {
            WriteDoubleWord(offset & ~3L, value * 0x1010101u);
        }

        public virtual long Size => 0x4000;

        protected abstract uint Read(long register);

        protected abstract void Write(long register, uint value);

        // The register without side effects of reading it
        protected virtual uint Peek(long register)
        {
            return Read(register);
        }

        protected virtual uint WriteOneToClear(long register)
        {
            return 0;
        }

        // For registers that are not modelled: logged once each, reads give 0
        protected uint Unhandled(long register, uint? written = null)
        {
            if(reported.Add(written.HasValue ? register : register | 1))
            {
                this.Log(LogLevel.Warning, "Not modelled: {0} at offset 0x{1:X}{2}", written.HasValue ? "write" : "read", register,
                    written.HasValue ? $", value 0x{written.Value:X}" : "");
            }
            return 0;
        }

        // Registers and timers read by a core must include the time since its last synchronisation
        protected void SyncTime()
        {
            if(machine.SystemBus.TryGetCurrentCPU(out var cpu))
            {
                cpu.SyncTime();
            }
        }

        // Renode's signal lines take a lock even if nothing changes. These are updated after every access.
        protected static void SetLine(GPIO line, ref bool state, bool value)
        {
            if(state != value)
            {
                state = value;
                line.Set(value);
            }
        }

        protected readonly IMachine machine;

        private readonly HashSet<long> reported = new HashSet<long>();
    }

    // Registers without function, for blocks that are not modelled: they read back what was written.
    // resetValues: "offset=value,...". The first access to each register is logged, unless quiet.
    public class RP2040_Stub : RP2040_Peripheral
    {
        public RP2040_Stub(IMachine machine, string resetValues = "", bool quiet = false) : base(machine)
        {
            this.quiet = quiet;
            foreach(var entry in resetValues.Split(new[] { ',' }, System.StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = entry.Split('=');
                initial[Number(parts[0])] = (uint)Number(parts[1]);
            }
            Reset();
        }

        public override void Reset()
        {
            registers.Clear();
            foreach(var entry in initial)
            {
                registers[entry.Key] = entry.Value;
            }
        }

        protected override uint Read(long register)
        {
            if(!quiet)
            {
                Unhandled(register);
            }
            return Peek(register);
        }

        protected override uint Peek(long register)
        {
            return registers.TryGetValue(register, out var value) ? value : 0;
        }

        protected override void Write(long register, uint value)
        {
            if(!quiet)
            {
                Unhandled(register, value);
            }
            registers[register] = value;
        }

        private static long Number(string text)
        {
            text = text.Trim();
            return text.StartsWith("0x") ? System.Convert.ToInt64(text.Substring(2), 16) : long.Parse(text);
        }

        private readonly bool quiet;
        private readonly Dictionary<long, uint> initial = new Dictionary<long, uint>();
        private readonly Dictionary<long, uint> registers = new Dictionary<long, uint>();
    }
}
