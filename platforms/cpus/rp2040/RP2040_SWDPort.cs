using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.GPIOPort;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // What is behind the memory access port of a debug target. Sizes are 1, 2 or 4 bytes, addresses are aligned.
    // False: the target answers with a bus error.
    public interface ISWDTarget
    {
        bool Read(uint address, int size, out uint value);

        bool Write(uint address, int size, uint value);

        // nRESET, true: held in reset. swclk: the level of the clock line at that moment.
        void SetReset(bool held, bool swclk);

        uint DebugPortId { get; }

        uint AccessPortId { get; }

        uint DebugBase { get; }
    }

    // The SWD side of a target, on the pins of the probe: a serial wire debug port (ADIv5.2) with one memory access port.
    //
    // The pins are those of any chip whose model has ISWDPins; the name is from the first one. It sits in the probe's machine because it has to answer within half a clock: it is called for each edge that the PIO program
    // makes. It takes the data line's level at rising edges and changes it right after them, as targets do.
    //
    // As on a chip: after a line reset only a read of DPIDR is answered; a wrong request makes it silent until the next line
    // reset; reads of the access port are posted; errors are sticky, and give FAULT until ABORT clears them.
    // Not modelled: JTAG, multi-drop, overrun detection, pushed compare and verify.
    public class RP2040_SWDPort : IPeripheral
    {
        public RP2040_SWDPort(ISWDPins gpio, ISWDTarget target, int clockPin = 2, int dataPin = 3, int resetPin = 6)
        {
            this.gpio = gpio;
            this.target = target;
            this.dataPin = dataPin;
            clock = 1u << clockPin;
            data = 1u << dataPin;
            reset = 1u << resetPin;
            gpio.Changed += OnPinsChanged;
            // The board's own pull-up on nRESET
            gpio.SetPullFromOutside(resetPin);
            Reset();
        }

        // The probe was reset, not the target: it stays as it is, but lets go of the line
        public void Reset()
        {
            Drive(null);
            phase = Phase.Silent;
        }

        // The target's power was off
        public void PowerCycle()
        {
            control = 0;
            select = 0;
            buffer = 0;
            csw = 0x03000042;
            tar = 0;
            needsId = true;
            Reset();
        }

        // Answer the next accesses to the access port with WAIT or FAULT
        public uint InjectWait { get; set; }

        public uint InjectFault { get; set; }

        // Accesses that were answered with OK, WAIT, FAULT; requests that could not be understood; line resets
        public ulong Accepted { get; private set; }

        public ulong Waits { get; private set; }

        public ulong Faults { get; private set; }

        public ulong ProtocolErrors { get; private set; }

        public ulong LineResets { get; private set; }

        private void OnPinsChanged(uint pins)
        {
            if((pins & reset) != 0)
            {
                target.SetReset((gpio.Levels & reset) == 0, (gpio.Levels & clock) != 0);
            }
            if((pins & clock) != 0 && (gpio.Levels & clock) != 0)
            {
                OnClock((gpio.Levels & data) != 0, gpio.IsOutput(dataPin));
            }
        }

        private void OnClock(bool line, bool hostDrives)
        {
            ones = line && hostDrives ? ones + 1 : 0;
            if(ones >= 50)
            {
                if(phase != Phase.LineReset)
                {
                    LineResets++;
                    needsId = true;
                    Drive(null);
                    phase = Phase.LineReset;
                }
                return;
            }
            switch(phase)
            {
            case Phase.Silent:
                break;
            case Phase.LineReset:
                if(!line)
                {
                    phase = Phase.Request;
                    position = 0;
                }
                break;
            case Phase.Request:
                if(position == 0 && !line)
                {
                    break; // Idle
                }
                shift = position == 0 ? 0 : shift;
                shift |= line ? 1u << position : 0;
                if(++position == 8)
                {
                    TakeRequest(shift);
                }
                break;
            case Phase.Turnaround:
                Answer();
                Send(ack, 3, Phase.AfterAck);
                break;
            case Phase.Sending:
                if(position < length)
                {
                    Drive(((shift >> position) & 1) != 0);
                    position++;
                }
                else
                {
                    AfterSending();
                }
                break;
            case Phase.TurnaroundToWrite:
                phase = Phase.Receiving;
                position = 0;
                shift = 0;
                break;
            case Phase.TurnaroundToIdle:
                phase = Phase.Request;
                position = 0;
                break;
            case Phase.Receiving:
                if(position < 32)
                {
                    shift |= line ? 1u << position : 0;
                    position++;
                    break;
                }
                phase = Phase.Request;
                position = 0;
                if(line != Parity(shift))
                {
                    control |= WriteDataError;
                    break;
                }
                Write(shift);
                break;
            }
        }

        // Start (1), access port, read, address bits 2 and 3, parity, stop (0), park (1); lowest bit first
        private void TakeRequest(uint request)
        {
            accessPort = (request & 2) != 0;
            read = (request & 4) != 0;
            address = ((request >> 3) & 3) << 2;
            var valid = (request & 0xC1) == 0x81 && Parity((request >> 1) & 0xF) == ((request & 0x20) != 0);
            if(!valid || (needsId && (accessPort || !read || address != 0)))
            {
                // Every debugger sends these, and they are no requests: the beginning of a line reset, and the switch from JTAG to
                // SWD (0xE79E after 50 ones)
                ProtocolErrors += request == 0xFF || (needsId && request == JtagToSwd) ? 0 : 1UL;
                phase = Phase.Silent;
                return;
            }
            phase = Phase.Turnaround;
        }

        private void Answer()
        {
            if(accessPort && InjectWait > 0)
            {
                InjectWait--;
                Waits++;
                ack = Wait;
                return;
            }
            if(accessPort && InjectFault > 0)
            {
                InjectFault--;
                control |= StickyError;
            }
            // With a sticky error, only DPIDR, CTRL/STAT and ABORT are answered. CTRL/STAT must work, or nobody could find out.
            var allowed = !accessPort && (address == 0 || (address == 4 && read));
            if(!allowed && (control & (StickyError | WriteDataError)) != 0)
            {
                Faults++;
                ack = Fault;
                return;
            }
            if(accessPort && (control & PowerUpRequests) != PowerUpRequests)
            {
                control |= StickyError;
                Faults++;
                ack = Fault;
                return;
            }
            Accepted++;
            ack = Ok;
            if(read)
            {
                answer = accessPort ? ReadAccessPort() : ReadDebugPort();
            }
        }

        private void AfterSending()
        {
            switch(next)
            {
            case Phase.AfterAck:
                if(ack == Ok && read)
                {
                    Send(answer, 32, Phase.AfterData);
                    break;
                }
                Drive(null);
                phase = ack == Ok ? Phase.TurnaroundToWrite : Phase.TurnaroundToIdle;
                break;
            case Phase.AfterData:
                Send(Parity(answer) ? 1u : 0, 1, Phase.AfterParity);
                break;
            case Phase.AfterParity:
                Drive(null);
                phase = Phase.TurnaroundToIdle;
                break;
            }
        }

        // The first bit goes out now, each further one after the next rising edge
        private void Send(uint value, int count, Phase then)
        {
            shift = value;
            length = count;
            next = then;
            position = 1;
            phase = Phase.Sending;
            Drive((value & 1) != 0);
        }

        private void Drive(bool? level)
        {
            gpio.SetExternal(dataPin, level);
        }

        private uint ReadDebugPort()
        {
            switch(address)
            {
            case 0x0:
                needsId = false;
                return target.DebugPortId;
            case 0x4:
                // Bank 0; the power-up acknowledges follow their requests
                return (select & 0xF) == 0 ? control | ((control & PowerUpRequests) << 1) : 0;
            case 0xC:
                return buffer;
            default:
                return 0; // RESEND
            }
        }

        // Returns the result of the access before, and starts this one
        private uint ReadAccessPort()
        {
            var previous = buffer;
            if((select >> 24) != 0)
            {
                buffer = 0;
                return previous;
            }
            var register = (select & 0xF0) | address;
            switch(register)
            {
            case 0x00:
                buffer = csw;
                break;
            case 0x04:
                buffer = tar;
                break;
            case 0x0C:
                buffer = ReadData();
                break;
            case 0x10:
            case 0x14:
            case 0x18:
            case 0x1C:
                buffer = Access((tar & ~0xFu) | (register & 0xC), 4, null);
                break;
            case 0xF8:
                buffer = target.DebugBase;
                break;
            case 0xFC:
                buffer = target.AccessPortId;
                break;
            default:
                buffer = 0;
                break;
            }
            return previous;
        }

        private void Write(uint value)
        {
            if(!accessPort)
            {
                switch(address)
                {
                case 0x0: // ABORT
                    control &= ~(((value & 4) != 0 ? StickyError : 0) | ((value & 8) != 0 ? WriteDataError : 0)
                        | ((value & 0x10) != 0 ? 1u << 1 : 0) | ((value & 2) != 0 ? 1u << 4 : 0));
                    break;
                case 0x4:
                    if((select & 0xF) == 0)
                    {
                        control = (control & StatusBits) | (value & 0x50FFFF0D);
                    }
                    break;
                case 0x8:
                    select = value;
                    break;
                }
                return;
            }
            if((select >> 24) != 0)
            {
                return;
            }
            var register = (select & 0xF0) | address;
            switch(register)
            {
            case 0x00:
                csw = (value & ~0xC0u) | 0x40;
                break;
            case 0x04:
                tar = value;
                break;
            case 0x0C:
                WriteData(value);
                break;
            case 0x10:
            case 0x14:
            case 0x18:
            case 0x1C:
                Access((tar & ~0xFu) | (register & 0xC), 4, value);
                break;
            }
        }

        private uint ReadData()
        {
            uint result = 0;
            for(var done = 0; done < TransferBytes; done += Size)
            {
                // Bytes and halfwords come in their own lane of the word
                var lane = (int)(tar & 3) * 8;
                result |= Access(tar, Size, null) << (Size == 4 ? 0 : lane);
                Increment();
            }
            return result;
        }

        private void WriteData(uint value)
        {
            for(var done = 0; done < TransferBytes; done += Size)
            {
                var lane = (int)(tar & 3) * 8;
                Access(tar, Size, Size == 4 ? value : (value >> lane) & (Size == 1 ? 0xFFu : 0xFFFF));
                Increment();
            }
        }

        private uint Access(uint where, int size, uint? value)
        {
            where &= ~(uint)(size - 1);
            uint result = 0;
            if(value.HasValue ? !target.Write(where, size, value.Value) : !target.Read(where, size, out result))
            {
                control |= StickyError;
                return 0;
            }
            return result;
        }

        // Only the lowest 10 bits count up
        private void Increment()
        {
            if((csw & 0x30) != 0)
            {
                tar = (tar & ~0x3FFu) | ((tar + (uint)Size) & 0x3FF);
            }
        }

        private int Size => (csw & 7) == 0 ? 1 : (csw & 7) == 1 ? 2 : 4;

        // Packed transfers move a word in smaller pieces
        private int TransferBytes => (csw & 0x30) == 0x20 ? 4 : Size;

        private static bool Parity(uint value)
        {
            return (System.Numerics.BitOperations.PopCount(value) & 1) != 0;
        }

        private Phase phase;
        private Phase next;
        private int ones;
        private int position;
        private int length;
        private uint shift;
        private uint ack;
        private uint answer;
        private bool needsId = true;
        private bool accessPort;
        private bool read;
        private uint address;
        private uint control;
        private uint select;
        private uint buffer;
        private uint csw = 0x03000042;
        private uint tar;

        private readonly uint clock;
        private readonly uint data;
        private readonly uint reset;
        private readonly int dataPin;
        private readonly ISWDPins gpio;
        private readonly ISWDTarget target;

        private const uint JtagToSwd = 0xCF;
        private const uint Ok = 1;
        private const uint Wait = 2;
        private const uint Fault = 4;
        private const uint StickyError = 1 << 5;
        private const uint WriteDataError = 1 << 7;
        private const uint StatusBits = 0xB2;
        private const uint PowerUpRequests = 0x50000000;

        private enum Phase
        {
            Silent,
            LineReset,
            Request,
            Turnaround,
            Sending,
            AfterAck,
            AfterData,
            AfterParity,
            TurnaroundToWrite,
            TurnaroundToIdle,
            Receiving,
        }
    }

    // A target without a processor: memory, and the registers by which debuggers tell a SAMD51P19A (Wio Terminal).
    public class RP2040_SWDDummyTarget : IPeripheral, ISWDTarget
    {
        public RP2040_SWDDummyTarget()
        {
            Array.Fill(flash, (byte)0xFF);
        }

        // The probe was reset: that does not reach the target
        public void Reset()
        {
        }

        public bool Read(uint address, int size, out uint value)
        {
            value = 0;
            switch(address & ~3u)
            {
            case 0xE000ED00:
                value = 0x410FC241;
                break;
            case 0x41002018:
                value = 0x60060301;
                break;
            case 0x41002100: // DSU: STATUSA is its second byte
                value = resetExtension ? 0x200u : 0;
                break;
            case 0xE000EDF0:
                value = (halted ? 0x20003u : debug ? 1u : 0) | 0x10000 | (wasReset ? 1u << 25 : 0);
                wasReset = held; // Cleared by reading
                break;
            default:
                var memory = Find(address, out var offset);
                if(memory == null)
                {
                    return false;
                }
                for(var i = 0; i < size; i++)
                {
                    value |= (uint)memory[offset + i] << (8 * i);
                }
                return true;
            }
            value >>= (int)(address & 3) * 8;
            value &= size == 4 ? uint.MaxValue : (1u << (8 * size)) - 1;
            return true;
        }

        public bool Write(uint address, int size, uint value)
        {
            if(address == 0xE000EDF0)
            {
                if((value >> 16) == 0xA05F)
                {
                    debug = (value & 1) != 0;
                    halted = debug && (value & 2) != 0;
                }
                return true;
            }
            if(address == 0x41002101)
            {
                resetExtension &= (value & 2) == 0;
                return true;
            }
            var memory = Find(address, out var offset);
            if(memory != ram)
            {
                return memory != null; // The flash needs its controller
            }
            for(var i = 0; i < size; i++)
            {
                ram[offset + i] = (byte)(value >> (8 * i));
            }
            return true;
        }

        public void SetReset(bool active, bool swclk)
        {
            held = active;
            wasReset = true;
            if(active)
            {
                Resets++;
                halted = false;
            }
            else
            {
                // SAM D: released while SWCLK is low, the core stays in reset until a debugger lets it go
                resetExtension = !swclk;
            }
        }

        public ulong Resets { get; private set; }

        public uint DebugPortId => 0x2BA01477;

        public uint AccessPortId => 0x24770011;

        public uint DebugBase => 0x41003003;

        private byte[] Find(uint address, out int offset)
        {
            if(address < flash.Length)
            {
                offset = (int)address;
                return flash;
            }
            offset = (int)(address - 0x20000000);
            return address >= 0x20000000 && offset < ram.Length ? ram : null;
        }

        private bool held;
        private bool wasReset = true;
        private bool halted;
        private bool debug;
        private bool resetExtension;

        private readonly byte[] flash = new byte[0x80000];
        private readonly byte[] ram = new byte[0x30000];
    }
}
