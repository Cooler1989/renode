using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.MTD
{
    // The flash interface (SSI) with the board's flash chip behind it, a W25Q16JV.
    //
    // Commands sent through the SSI reach the chip: the boot ROM's erase and program functions, the second-stage loader and
    // drivers work unchanged. Reading code and data through the XIP window goes straight to the memory, which always works here:
    // on the chip it does not while the SSI is set up for commands or the flash is busy.
    //
    // Transfers take no time. Erasing and programming take the typical times of the W25Q16JV, unless Timing is switched off.
    // Not modelled: DMA requests, interrupts, dual and quad transfers other than the one that starts XIP.
    public class RP2040_SSI : RP2040_Peripheral, IDisposable
    {
        public RP2040_SSI(IMachine machine, RP2040_GPIO gpio, MappedMemory flash, string uniqueId = "E6616407E3000001") : base(machine)
        {
            this.gpio = gpio;
            this.flash = flash;
            UniqueId = uniqueId;
            flash.SetRange(0, flash.Size, 0xFF);
            busy = new LimitTimer(machine.ClockSource, 1000000, this, "flash busy", limit: uint.MaxValue, direction: Direction.Ascending,
                enabled: false, workMode: WorkMode.OneShot, eventEnabled: true);
            gpio.Changed += pins =>
            {
                if((pins & ChipSelect) != 0)
                {
                    SelectChanged((gpio.Levels & ChipSelect) == 0);
                }
            };
            Reset();
        }

        // Resets the interface. The flash chip has no reset; a command that has started is finished.
        public override void Reset()
        {
            Array.Clear(registers, 0, registers.Length);
            registers[0xF4 / 4] = 0x03000000;
            Disable();
            gpio.SetOutputs(RP2040_GPIO.FlashInterface, 0x3F, ChipSelect);
            gpio.SetOutputEnables(RP2040_GPIO.FlashInterface, 0x3F, ChipSelect);
        }

        // 16 hex digits; what command 0x4B answers
        public string UniqueId
        {
            get => BitConverter.ToString(uniqueId).Replace("-", "");
            set
            {
                if(value.Length != 16 || !ulong.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var number))
                {
                    throw new ConstructionException($"The unique ID must have 16 hex digits, not '{value}'");
                }
                for(var i = 0; i < 8; i++)
                {
                    uniqueId[i] = (byte)(number >> (56 - 8 * i));
                }
            }
        }

        // The flash is written to this file when the machine goes away, and at `Save`
        public void SaveTo(string path)
        {
            savePath = path;
        }

        public void Save()
        {
            if(savePath == null)
            {
                return;
            }
            // Via a second file: the old contents stay if this is interrupted
            var temporary = savePath + ".new";
            File.WriteAllBytes(temporary, flash.ReadBytes(0, (int)flash.Size));
            File.Move(temporary, savePath, overwrite: true);
        }

        public void Dispose()
        {
            Save();
            savePath = null;
        }

        // Erase and program times as on the chip
        public bool Timing { get; set; } = true;

        public ulong ErasedSectors { get; private set; }

        public ulong ProgrammedPages { get; private set; }

        // No aliases
        public override long Size => 0x1000;

        protected override uint Read(long register)
        {
            switch(register)
            {
            case 0x20:
                return 0;
            case 0x24:
                Settle();
                return (uint)received.Count;
            case 0x28:
                Settle();
                return 0x06u | (received.Count > 0 ? 0x08u : 0) | (received.Count >= FifoDepth ? 0x10u : 0);
            case 0x2C:
            case 0x4C:
            case 0x50:
            case 0x54:
                return registers[register / 4];
            case 0x30:
            case 0x34:
            case 0x38:
            case 0x3C:
            case 0x40:
            case 0x44:
            case 0x48:
                return 0;
            case 0x58:
                return 0x51535049;
            case 0x5C:
                return 0x3430312A;
            default:
                if(register >= 0x60 && register < 0xF0)
                {
                    Settle();
                    return received.Count > 0 ? received.Dequeue() : 0;
                }
                return register < 0x100 ? registers[register / 4] : Unhandled(register);
            }
        }

        protected override void Write(long register, uint value)
        {
            if(register >= 0x60 && register < 0xF0)
            {
                Send(value);
                return;
            }
            if(register >= 0x100)
            {
                Unhandled(register, value);
                return;
            }
            registers[register / 4] = value;
            if(register == 0x08 && (value & 1) == 0)
            {
                Settle();
                Disable();
            }
            else if(register == 0x4C && value != 0)
            {
                Unhandled(register, value);
            }
        }

        private void Send(uint value)
        {
            if((registers[0x08 / 4] & 1) == 0)
            {
                return;
            }
            SetSelect(true);
            if(QuadOrDual)
            {
                // The only use: the second-stage loader's first read, which puts the chip into continuous read mode
                pendingReceive = true;
                return;
            }
            switch(TransferMode)
            {
            case 0:
                received.Enqueue(Exchange(value));
                break;
            case 1:
                Exchange(value);
                break;
            case 2:
                pendingReceive = true;
                break;
            case 3:
                Exchange(value);
                pendingReceive = true;
                break;
            }
        }

        // The firmware looks at the result: whatever has been sent is over by now
        private void Settle()
        {
            if(pendingReceive)
            {
                pendingReceive = false;
                var frames = (registers[0x04 / 4] & 0xFFFF) + 1;
                for(var i = 0; i < frames; i++)
                {
                    received.Enqueue(QuadOrDual ? 0 : Exchange(0));
                }
            }
            SetSelect(false);
        }

        private void Disable()
        {
            pendingReceive = false;
            received.Clear();
            SetSelect(false);
        }

        private uint Exchange(uint value)
        {
            var bits = (int)((registers[0] >> 16) & 0x1F) + 1;
            uint result = 0;
            for(var shift = (bits - 1) / 8 * 8; shift >= 0; shift -= 8)
            {
                result = (result << 8) | Transfer((byte)(value >> shift));
            }
            return result;
        }

        private void SetSelect(bool active)
        {
            gpio.SetOutputs(RP2040_GPIO.FlashInterface, ChipSelect, active && (registers[0x10 / 4] & 1) != 0 ? 0 : ChipSelect);
        }

        private bool QuadOrDual => ((registers[0] >> 21) & 3) != 0;

        private uint TransferMode => (registers[0] >> 8) & 3;

        // From here on: the flash chip

        private void SelectChanged(bool active)
        {
            selected = active;
            if(!active)
            {
                Execute();
            }
            input.Clear();
        }

        private byte Transfer(byte value)
        {
            if(!selected)
            {
                return 0xFF;
            }
            var position = input.Count;
            input.Add(value);
            if(position == 0)
            {
                return 0xFF;
            }
            SyncTime();
            if(busy.Enabled && input[0] != 0x05 && input[0] != 0x35 && input[0] != 0x15)
            {
                return 0xFF;
            }
            switch(input[0])
            {
            case 0x05:
                if(busy.Enabled)
                {
                    SkipWaiting();
                }
                return (byte)((busy.Enabled ? 1 : 0) | (writeEnabled ? 2 : 0) | status1);
            case 0x35:
                return status2;
            case 0x15:
                return status3;
            case 0x9F:
                return JedecId[(position - 1) % 3];
            case 0x90:
                return position < 4 ? (byte)0xFF : position % 2 == 0 ? JedecId[0] : (byte)0x14;
            case 0x4B:
                return position < 5 ? (byte)0xFF : uniqueId[(position - 5) % 8];
            case 0x03:
                return position < 4 ? (byte)0xFF : flash.ReadByte((Address + position - 4) % flash.Size);
            case 0x0B:
                return position < 5 ? (byte)0xFF : flash.ReadByte((Address + position - 5) % flash.Size);
            default:
                return 0xFF;
            }
        }

        // A core that asks whether the flash is ready does nothing else until it is. It gets the time of its wait at once: the time
        // passes for everybody as before, but the thousands of questions in it need not be worked out.
        private void SkipWaiting()
        {
            if(skipped || !machine.SystemBus.TryGetCurrentCPU(out var cpu) || !(cpu is BaseCPU core))
            {
                return;
            }
            skipped = true;
            core.SkipTime(TimeInterval.FromMicroseconds(busy.Limit - busy.Value));
        }

        // Commands that write take effect when the chip select goes up
        private void Execute()
        {
            if(input.Count == 0)
            {
                return;
            }
            SyncTime();
            if(busy.Enabled)
            {
                if(input[0] != 0x05 && input[0] != 0x35 && input[0] != 0x15)
                {
                    this.Log(LogLevel.Warning, "Flash command 0x{0:X2} while busy: ignored", input[0]);
                }
                return;
            }
            switch(input[0])
            {
            case 0x06:
                writeEnabled = true;
                break;
            case 0x04:
                writeEnabled = false;
                break;
            case 0x01:
                if(CanWrite(2))
                {
                    status1 = (byte)(input[1] & 0xFC);
                    status2 = input.Count > 2 ? input[2] : status2;
                    Start(10000);
                }
                break;
            case 0x31:
                if(CanWrite(2))
                {
                    status2 = input[1];
                    Start(10000);
                }
                break;
            case 0x11:
                if(CanWrite(2))
                {
                    status3 = input[1];
                    Start(10000);
                }
                break;
            case 0x02:
                if(CanWrite(5))
                {
                    Program();
                    Start(400);
                }
                break;
            case 0x20:
                Erase(4096, 45000);
                break;
            case 0x52:
                Erase(32768, 120000);
                break;
            case 0xD8:
                Erase(65536, 150000);
                break;
            case 0x60:
            case 0xC7:
                if(CanWrite(1))
                {
                    flash.SetRange(0, flash.Size, 0xFF);
                    ErasedSectors += (ulong)flash.Size / 4096;
                    Start(5000000);
                }
                break;
            case 0x00:
            case 0x03:
            case 0x05:
            case 0x0B:
            case 0x15:
            case 0x35:
            case 0x4B:
            case 0x66:
            case 0x90:
            case 0x99:
            case 0x9F:
            case 0xAB:
            case 0xB9:
            case 0xFF:
                break;
            default:
                this.Log(LogLevel.Warning, "Flash command 0x{0:X2} is not modelled", input[0]);
                break;
            }
        }

        private void Erase(uint size, uint microseconds)
        {
            if(!CanWrite(4))
            {
                return;
            }
            var start = Address / size * size;
            this.Log(LogLevel.Debug, "Erasing {0} KB at 0x{1:X}", size / 1024, start);
            flash.SetRange(start, size, 0xFF);
            ErasedSectors += size / 4096;
            Start(microseconds);
        }

        // Bits only go from 1 to 0. Data beyond the end of the page goes to its start, and of more than 256 bytes the last count.
        private void Program()
        {
            var page = Address / 256 * 256;
            var data = flash.ReadBytes(page, 256);
            var patch = new byte[256];
            Array.Fill(patch, (byte)0xFF);
            for(var i = 4; i < input.Count; i++)
            {
                patch[(Address + i - 4) % 256] = input[i];
            }
            for(var i = 0; i < 256; i++)
            {
                data[i] &= patch[i];
            }
            this.Log(LogLevel.Noisy, "Programming {0} bytes at 0x{1:X}", input.Count - 4, Address);
            flash.WriteBytes(page, data, 0, 256);
            ProgrammedPages++;
        }

        private bool CanWrite(int length)
        {
            if(!writeEnabled || input.Count < length)
            {
                this.Log(LogLevel.Warning, "Flash command 0x{0:X2} ignored: {1}", input[0], writeEnabled ? "it is too short" : "writing is not enabled");
                return false;
            }
            return true;
        }

        private void Start(uint microseconds)
        {
            writeEnabled = false;
            if(!Timing)
            {
                return;
            }
            skipped = false;
            busy.Limit = microseconds;
            busy.Value = 0;
            busy.Enabled = true;
        }

        private uint Address => (uint)(((input[1] << 16) | (input[2] << 8) | input[3]) % flash.Size);

        private string savePath;
        private bool skipped;
        private bool pendingReceive;
        private bool selected;
        private bool writeEnabled;
        private byte status1;
        private byte status2 = 0x02; // Quad mode is on in this version of the chip
        private byte status3;

        private readonly uint[] registers = new uint[0x100 / 4];
        private readonly Queue<uint> received = new Queue<uint>();
        private readonly List<byte> input = new List<byte>();
        private readonly byte[] uniqueId = new byte[8];
        private readonly LimitTimer busy;
        private readonly MappedMemory flash;
        private readonly RP2040_GPIO gpio;

        private const uint ChipSelect = 1u << 1;
        private const int FifoDepth = 16;

        private static readonly byte[] JedecId = { 0xEF, 0x40, 0x15 };
    }

    // Control of the XIP cache. There is no cache here, so it is always flushed; streaming is not modelled.
    public class RP2040_XIPControl : RP2040_Peripheral
    {
        public RP2040_XIPControl(IMachine machine) : base(machine)
        {
            Reset();
        }

        public override void Reset()
        {
            control = 3;
        }

        protected override uint Read(long register)
        {
            switch(register)
            {
            case 0x00:
                return control;
            case 0x04:
                return 0;
            case 0x08:
                return 3; // FIFO empty, flushed
            case 0x0C:
            case 0x10:
            case 0x14:
            case 0x18:
                return 0;
            default:
                return Unhandled(register);
            }
        }

        protected override void Write(long register, uint value)
        {
            switch(register)
            {
            case 0x00:
                control = value & 0xB;
                break;
            case 0x04:
            case 0x0C:
            case 0x10:
                break;
            case 0x18:
                if(value != 0)
                {
                    Unhandled(register, value);
                }
                break;
            default:
                Unhandled(register, value);
                break;
            }
        }

        private uint control;
    }
}
