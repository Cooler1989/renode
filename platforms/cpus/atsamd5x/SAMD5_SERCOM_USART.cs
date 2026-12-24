using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.UART
{
    // SERCOM in USART mode of the SAM D5x/E5x family (DS60001507, chapter 34).
    //
    // GPIO outputs: 0..3 = the four interrupt lines of a SERCOM: DRE, TXC, RXC, and one for RXS/CTSIC/RXBRK/ERROR.
    //               4 = DMA request RX, 5 = DMA request TX.
    //
    // By default characters take no time: one is sent the moment it is written, DRE is always set and the baud rate has no effect.
    // Received characters are queued. The real receiver holds two and then sets BUFOVF; senders in Renode (terminal
    // testers, the monitor, host sockets) do not keep the baud rate, so by default nothing is dropped. Set
    // ReceiveBufferSize to 2 to test overflow handling.
    //
    // With ClockFrequency, the clock that the firmware gives this SERCOM (the model does not follow GCLK), characters take as
    // long as on the wire in both directions, at the rate of BAUD. What is connected may send them all at once: they arrive one
    // after the other. Then ReceiveBufferSize 2 is as in the chip: a third character waits in the shift register, and is lost
    // when a fourth one begins. LineBaudRate is the rate of what is connected, if it has its own: if the firmware sets
    // another one (more than 4 % off), characters are damaged both ways, and those received have a framing error.
    //
    // Not modelled: 9-bit characters, synchronous mode, hardware handshaking, break and start-of-frame detection,
    // auto-baud, LIN, ISO 7816, the LENGTH counter (their register bits are stored only), PAC write protection.
    public class SAMD5_SERCOM_USART : UARTBase, IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral, IKnownSize, INumberedGPIOOutput
    {
        public SAMD5_SERCOM_USART(IMachine machine, int receiveBufferSize = 0) : base(machine)
        {
            ReceiveBufferSize = receiveBufferSize;
            transmitter = OneShot("transmitter", CharacterSent);
            line = OneShot("line", CharacterArrived);
            Connections = new ReadOnlyDictionary<int, IGPIO>(
                Enumerable.Range(0, NumberOfOutputs).ToDictionary(x => x, _ => (IGPIO)new GPIO()));
            Reset();
        }

        public override void Reset()
        {
            controlA = 0;
            controlB = 0;
            controlC = 0;
            baud = 0;
            receivePulseLength = 0;
            length = 0;
            debugControl = 0;
            interruptEnable = 0;
            interruptFlag = 0;
            status = 0;
            lock(sync)
            {
                transmitter.Enabled = false;
                line.Enabled = false;
                toSend.Clear();
                arriving.Clear();
                shifting = null;
                current = null;
                held = null;
            }
            base.Reset();
            Update();
        }

        public byte ReadByte(long offset)
        {
            return (byte)Read(offset, 1);
        }

        public ushort ReadWord(long offset)
        {
            return (ushort)Read(offset, 2);
        }

        public uint ReadDoubleWord(long offset)
        {
            return Read(offset, 4);
        }

        public void WriteByte(long offset, byte value)
        {
            Write(offset, value, 1);
        }

        public void WriteWord(long offset, ushort value)
        {
            Write(offset, value, 2);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            Write(offset, value, 4);
        }

        public override void WriteChar(byte value)
        {
            if(ClockFrequency != 0)
            {
                lock(sync)
                {
                    arriving.Enqueue(value);
                    if(!current.HasValue)
                    {
                        StartFrame();
                    }
                }
                return;
            }
            if(IsBufferFull)
            {
                ReportError(BufferOverflow);
                return;
            }
            base.WriteChar(value);
        }

        // In Hz. 0: characters take no time
        public ulong ClockFrequency { get; set; }

        // 0: the rate that the firmware sets
        public uint LineBaudRate { get; set; }

        // 0: no limit
        public int ReceiveBufferSize { get; set; }

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        public long Size => 0x400;

        public override Bits StopBits => (controlB & (1u << 6)) != 0 ? Bits.Two : Bits.One;

        // CTRLA.FORM = 1 (or 5) adds a parity bit, CTRLB.PMODE selects odd
        public override Parity ParityBit => ((controlA >> 24) & 0xF & ~0x4u) != 1 ? Parity.None
            : (controlB & (1u << 13)) != 0 ? Parity.Odd : Parity.Even;

        // Depends on the GCLK set-up, which is not modelled: 0 without ClockFrequency
        public override uint BaudRate
        {
            get
            {
                // CTRLA.SAMPR: 16x arithmetic, 16x fractional, 8x arithmetic, 8x fractional, 3x arithmetic
                var sampling = (controlA >> 13) & 0x7;
                var samples = sampling < 2 ? 16.0 : sampling < 4 ? 8.0 : 3.0;
                if(sampling == 1 || sampling == 3)
                {
                    var divider = (baud & 0x1FFF) + (baud >> 13) / 8.0;
                    return divider == 0 ? 0 : (uint)Math.Round(ClockFrequency / samples / divider);
                }
                return (uint)Math.Round(ClockFrequency / samples * (1 - baud / 65536.0));
            }
        }

        protected override void CharWritten()
        {
            // A pulse per character for the DMAC; the level stays up while there is unread data
            Connections[DmaReceive].Unset();
            Update();
        }

        protected override void QueueEmptied()
        {
            Update();
        }

        protected override bool IsReceiveEnabled => Enabled && (controlB & ReceiverEnable) != 0;

        private uint Read(long offset, int width)
        {
            if(offset >= DataOffset && offset < DataOffset + 4)
            {
                return ReadData(offset, width);
            }
            var result = 0u;
            for(var i = 0; i < width; i++)
            {
                result |= (uint)ReadRegisterByte(offset + i) << (8 * i);
            }
            return result;
        }

        private byte ReadRegisterByte(long offset)
        {
            if(offset < 0x04)
            {
                return Part(controlA, offset);
            }
            if(offset < 0x08)
            {
                return Part(controlB, offset - 0x04);
            }
            if(offset < 0x0C)
            {
                return Part(controlC, offset - 0x08);
            }
            switch(offset)
            {
                case 0x0C:
                case 0x0D:
                    return Part(baud, offset - 0x0C);
                case 0x0E:
                    return (byte)receivePulseLength;
                case 0x14: // INTENCLR
                case 0x16: // INTENSET
                    return (byte)interruptEnable;
                case 0x18: // INTFLAG
                    return (byte)CurrentFlags;
                case 0x1A: // STATUS
                case 0x1B:
                    return Part(status, offset - 0x1A);
                case 0x22:
                case 0x23:
                    return Part(length, offset - 0x22);
                case 0x30:
                    return (byte)debugControl;
                default:
                    // SYNCBUSY, RXERRCNT and reserved bytes
                    return 0;
            }
        }

        private uint ReadData(long offset, int width)
        {
            if(offset != DataOffset)
            {
                return 0;
            }
            // CTRLC.DATA32B = 2 or 3: a 32-bit read takes four characters
            var characters = width == 4 && (controlC & (2u << 24)) != 0 ? 4 : 1;
            var result = 0u;
            for(var i = 0; i < characters; i++)
            {
                if(!TryGetCharacter(out var character))
                {
                    if(i == 0)
                    {
                        this.Log(LogLevel.Warning, "Read of DATA, but nothing was received");
                    }
                    break;
                }
                result |= (uint)character << (8 * i);
            }
            byte? next = null;
            lock(sync)
            {
                if(held.HasValue && !IsBufferFull)
                {
                    next = held;
                    held = null;
                }
            }
            if(next.HasValue)
            {
                base.WriteChar(next.Value);
            }
            if(Count > 0)
            {
                // request the next transfer
                Connections[DmaReceive].Unset();
            }
            Update();
            return result;
        }

        private void Write(long offset, uint value, int width)
        {
            if(offset >= DataOffset && offset < DataOffset + 4)
            {
                WriteData(offset, value, width);
                return;
            }
            var wasEnabled = Enabled;
            for(var i = 0; i < width; i++)
            {
                if(!WriteRegisterByte(offset + i, (byte)(value >> (8 * i)), wasEnabled))
                {
                    // software reset
                    return;
                }
            }
            Update();
        }

        private bool WriteRegisterByte(long offset, byte value, bool wasEnabled)
        {
            if(offset < 0x04)
            {
                if(offset == 0 && (value & 0x1) != 0)
                {
                    Reset();
                    return false;
                }
                if(wasEnabled)
                {
                    // Everything but ENABLE is enable-protected
                    if(offset != 0)
                    {
                        return true;
                    }
                    value = (byte)((controlA & 0xFF & ~EnableBit) | (value & EnableBit));
                }
                controlA = Merge(controlA, value, offset);
                if(offset == 0 && Enabled && ((controlA >> 2) & 0x7) > 1)
                {
                    this.Log(LogLevel.Warning, "CTRLA.MODE = {0} is not a USART mode; this SERCOM is modelled as USART only", (controlA >> 2) & 0x7);
                }
                if(!Enabled)
                {
                    ClearReceiver();
                }
                return true;
            }
            if(offset < 0x08)
            {
                controlB = Merge(controlB, value, offset - 0x04);
                if((controlB & ReceiverEnable) == 0)
                {
                    ClearReceiver();
                }
                return true;
            }
            if(offset < 0x0C)
            {
                controlC = Merge(controlC, value, offset - 0x08);
                return true;
            }
            switch(offset)
            {
                case 0x0C:
                case 0x0D:
                    baud = Merge(baud, value, offset - 0x0C);
                    break;
                case 0x0E:
                    receivePulseLength = value;
                    break;
                case 0x14:
                    interruptEnable &= ~(uint)value;
                    break;
                case 0x16:
                    interruptEnable |= value & AllFlags;
                    break;
                case 0x18:
                    // DRE and RXC follow the data register
                    interruptFlag &= ~(uint)value;
                    break;
                case 0x1A:
                    status &= ~(uint)value;
                    break;
                case 0x22:
                case 0x23:
                    length = Merge(length, value, offset - 0x22);
                    break;
                case 0x30:
                    debugControl = (uint)value & 0x1;
                    break;
            }
            return true;
        }

        private void WriteData(long offset, uint value, int width)
        {
            if(offset != DataOffset)
            {
                return;
            }
            if(!Enabled || (controlB & TransmitterEnable) == 0)
            {
                this.Log(LogLevel.Warning, "Write to DATA while the transmitter is disabled");
                return;
            }
            // CTRLC.DATA32B = 1 or 3: a 32-bit write sends four characters. Otherwise the upper bytes are ignored
            var characters = width == 4 && (controlC & (1u << 24)) != 0 ? 4 : 1;
            Connections[DmaTransmit].Unset();
            interruptFlag &= ~TransmitComplete;
            if(ClockFrequency != 0)
            {
                SyncTime();
                lock(sync)
                {
                    if(toSend.Count > 0)
                    {
                        this.Log(LogLevel.Warning, "Write to DATA while it is not empty (DRE = 0): lost");
                        return;
                    }
                    for(var i = 0; i < characters; i++)
                    {
                        toSend.Enqueue((byte)(value >> (8 * i)));
                    }
                    if(!shifting.HasValue)
                    {
                        Shift();
                    }
                }
                Update();
                return;
            }
            for(var i = 0; i < characters; i++)
            {
                TransmitCharacter((byte)(value >> (8 * i)));
            }
            interruptFlag |= TransmitComplete;
            Update();
        }

        // The next character goes from DATA to the line
        private void Shift()
        {
            shifting = toSend.Dequeue();
            Start(transmitter, FrameBits * Nanoseconds / Math.Max(BaudRate, 1.0));
        }

        private void CharacterSent()
        {
            byte value;
            lock(sync)
            {
                value = shifting.Value;
                shifting = null;
                if(toSend.Count > 0)
                {
                    Shift();
                }
                else
                {
                    interruptFlag |= TransmitComplete;
                }
            }
            Update();
            TransmitCharacter(IsRateWrong ? Damaged(value) : value);
        }

        // The start bit of the next character arrives
        private void StartFrame()
        {
            if(held.HasValue)
            {
                held = null;
                ReportError(BufferOverflow);
            }
            current = arriving.Dequeue();
            Start(line, FrameBits * Nanoseconds / Math.Max(LineBaudRate != 0 ? LineBaudRate : BaudRate, 1.0));
        }

        private void CharacterArrived()
        {
            byte value;
            var isKept = false;
            lock(sync)
            {
                value = current.Value;
                current = null;
                if(IsRateWrong && IsReceiveEnabled)
                {
                    value = Damaged(value);
                    ReportError(FramingError);
                }
                if(IsReceiveEnabled && IsBufferFull)
                {
                    held = value;
                    isKept = true;
                }
            }
            if(!isKept)
            {
                base.WriteChar(value);
            }
            lock(sync)
            {
                if(arriving.Count > 0 && !current.HasValue)
                {
                    StartFrame();
                }
            }
        }

        private void ReportError(uint flag)
        {
            status |= flag;
            interruptFlag |= ErrorFlag;
            Update();
        }

        private void ClearReceiver()
        {
            lock(sync)
            {
                held = null;
            }
            ClearBuffer();
        }

        private LimitTimer OneShot(string name, Action action)
        {
            var timer = new LimitTimer(Machine.ClockSource, Nanoseconds, this, name, direction: Direction.Ascending, enabled: false,
                workMode: WorkMode.OneShot, eventEnabled: true);
            timer.LimitReached += action;
            return timer;
        }

        private static void Start(LimitTimer timer, double nanoseconds)
        {
            timer.Enabled = false;
            timer.Limit = (ulong)Math.Max(1, Math.Round(nanoseconds));
            timer.Value = 0;
            timer.Enabled = true;
        }

        // Timers otherwise start at the last synchronization point, which can be before the current instruction
        private void SyncTime()
        {
            if(Machine.SystemBus.TryGetCurrentCPU(out var cpu))
            {
                cpu.SyncTime();
            }
        }

        // What a receiver with another rate makes of it: anything but the same
        private static byte Damaged(byte value)
        {
            return (byte)((value << 1) ^ 0x5A);
        }

        private void Update()
        {
            var pending = CurrentFlags & interruptEnable;
            Connections[0].Set((pending & DataRegisterEmpty) != 0);
            Connections[1].Set((pending & TransmitComplete) != 0);
            Connections[2].Set((pending & ReceiveComplete) != 0);
            Connections[3].Set((pending & OtherFlags) != 0);
            Connections[DmaReceive].Set(Count > 0);
            Connections[DmaTransmit].Set(IsDataEmpty);
        }

        private static byte Part(uint register, long index)
        {
            return (byte)(register >> (int)(8 * index));
        }

        private static uint Merge(uint register, byte value, long index)
        {
            var shift = (int)(8 * index);
            return (register & ~(0xFFu << shift)) | ((uint)value << shift);
        }

        private uint CurrentFlags => interruptFlag
            | (IsDataEmpty ? DataRegisterEmpty : 0)
            | (Count > 0 ? ReceiveComplete : 0);

        private bool Enabled => (controlA & EnableBit) != 0;

        private bool IsDataEmpty => Enabled && (controlB & TransmitterEnable) != 0 && toSend.Count == 0;

        private bool IsBufferFull => ReceiveBufferSize > 0 && IsReceiveEnabled && Count >= ReceiveBufferSize;

        private bool IsRateWrong => LineBaudRate != 0 && Math.Abs((double)BaudRate - LineBaudRate) > 0.04 * LineBaudRate;

        // Start, data, parity and stop bits. CTRLB.CHSIZE: 0 = 8, 1 = 9 (sent as 8), 5 to 7
        private double FrameBits => 1 + ((controlB & 0x7) >= 5 ? controlB & 0x7 : 8) + (ParityBit == Parity.None ? 0 : 1) + (StopBits == Bits.Two ? 2 : 1);

        private uint controlA;
        private uint controlB;
        private uint controlC;
        private uint baud;
        private uint receivePulseLength;
        private uint length;
        private uint debugControl;
        private uint interruptEnable;
        // Without DRE and RXC
        private uint interruptFlag;
        private uint status;

        // With ClockFrequency: DATA and the shift register of the transmitter
        private readonly Queue<byte> toSend = new Queue<byte>();
        private byte? shifting;
        // Sent by what is connected, and not begun; the one on the line; and one that found the buffer full
        private readonly Queue<byte> arriving = new Queue<byte>();
        private byte? current;
        private byte? held;
        private readonly LimitTimer transmitter;
        private readonly LimitTimer line;
        private readonly object sync = new object();

        private const ulong Nanoseconds = 1000000000;
        private const int NumberOfOutputs = 6;
        private const int DmaReceive = 4;
        private const int DmaTransmit = 5;
        private const long DataOffset = 0x28;
        private const uint EnableBit = 0x2;
        private const uint TransmitterEnable = 1u << 16;
        private const uint ReceiverEnable = 1u << 17;
        private const uint FramingError = 1u << 1;
        private const uint BufferOverflow = 1u << 2;
        private const uint DataRegisterEmpty = 0x01;
        private const uint TransmitComplete = 0x02;
        private const uint ReceiveComplete = 0x04;
        private const uint ErrorFlag = 0x80;
        private const uint OtherFlags = 0xB8;
        private const uint AllFlags = 0xBF;
    }
}
