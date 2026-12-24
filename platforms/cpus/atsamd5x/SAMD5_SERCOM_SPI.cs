using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.SPI
{
    // SERCOM in SPI master mode of the SAM D5x/E5x family (DS60001507, chapter 35), with one device.
    //
    // GPIO input 0: the device's chip select (active low), normally an ordinary PORT pin. While it is high the
    //   device sees nothing and reads return 0xFF (idle MISO with pull-up).
    // hideDeselection: the device is not told when chip select is released. Needed for Renode's SD card, which drops a
    //   pending response at that moment; embedded-sdmmc releases chip select between a command and its response, and
    //   real cards accept that.
    // GPIO outputs: 0..3 = the four interrupt lines of a SERCOM: DRE, TXC, RXC, and one for SSL/ERROR.
    //               4 = DMA request RX, 5 = DMA request TX.
    //
    // A character is exchanged the moment DATA is written: DRE is always set and the baud rate has no effect.
    // Not modelled: slave mode, 9-bit characters, hardware-controlled slave select (MSSEN; the bits are stored
    // only), PAC write protection.
    public class SAMD5_SERCOM_SPI : NullRegistrationPointPeripheralContainer<ISPIPeripheral>, IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral,
        IKnownSize, IGPIOReceiver, INumberedGPIOOutput
    {
        public SAMD5_SERCOM_SPI(IMachine machine, bool hideDeselection = false) : base(machine)
        {
            this.hideDeselection = hideDeselection;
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
            length = 0;
            leftInTransaction = 0;
            address = 0;
            debugControl = 0;
            interruptEnable = 0;
            interruptFlag = 0;
            status = 0;
            received.Clear();
            Update();
        }

        public void OnGPIO(int number, bool value)
        {
            if(number != 0)
            {
                this.Log(LogLevel.Warning, "GPIO input {0} out of range", number);
                return;
            }
            if(value && !deselected && !hideDeselection)
            {
                RegisteredPeripheral?.FinishTransmission();
            }
            deselected = value;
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

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        public long Size => 0x400;

        private static uint Merge(uint register, uint value, long offset, int width)
        {
            var shift = (int)(8 * offset);
            var mask = (width == 4 ? 0xFFFFFFFF : (1u << (8 * width)) - 1) << shift;
            return (register & ~mask) | ((value << shift) & mask);
        }

        private uint Read(long offset, int width)
        {
            uint value;
            var start = offset & ~3;
            switch(start)
            {
                case 0x00:
                    value = controlA;
                    break;
                case 0x04:
                    value = controlB;
                    break;
                case 0x08:
                    value = controlC;
                    break;
                case 0x0C:
                    value = baud;
                    break;
                case 0x14: // INTENCLR, INTENSET
                    value = interruptEnable | (interruptEnable << 16);
                    break;
                case 0x18: // INTFLAG, STATUS
                    value = CurrentFlags | (status << 16);
                    break;
                case 0x1C: // SYNCBUSY
                    value = 0;
                    break;
                case 0x20: // LENGTH
                    value = length << 16;
                    break;
                case 0x24:
                    value = address;
                    break;
                case 0x28:
                    return offset == start ? ReadData(width) : 0;
                case 0x30:
                    value = debugControl;
                    break;
                default:
                    this.LogUnhandledRead(offset);
                    return 0;
            }
            value >>= (int)(8 * (offset - start));
            return width == 4 ? value : value & ((1u << (8 * width)) - 1);
        }

        private void Write(long offset, uint value, int width)
        {
            var start = offset & ~3;
            var position = offset - start;
            switch(start)
            {
                case 0x00:
                    if(position == 0 && (value & 0x1) != 0)
                    {
                        Reset();
                        return;
                    }
                    var next = Merge(controlA, value, position, width);
                    // Everything but ENABLE is enable-protected
                    controlA = Enabled ? (controlA & ~EnableBit) | (next & EnableBit) : next;
                    if(Enabled && ((controlA >> 2) & 0x7) != 3)
                    {
                        this.Log(LogLevel.Warning, "CTRLA.MODE = {0} is not SPI master; this SERCOM is modelled as SPI master only", (controlA >> 2) & 0x7);
                    }
                    if(!Enabled)
                    {
                        received.Clear();
                    }
                    break;
                case 0x04:
                    controlB = Merge(controlB, value, position, width);
                    if(!ReceiverEnabled)
                    {
                        received.Clear();
                    }
                    break;
                case 0x08:
                    controlC = Merge(controlC, value, position, width);
                    break;
                case 0x0C:
                    baud = Merge(baud, value, position, width) & 0xFF;
                    break;
                case 0x14:
                    var enables = Merge(0, value, position, width);
                    interruptEnable &= ~(enables & 0xFF);
                    interruptEnable |= (enables >> 16) & AllFlags;
                    break;
                case 0x18:
                    // DRE and RXC follow the data register
                    var flags = Merge(0, value, position, width);
                    interruptFlag &= ~(flags & 0xFF);
                    status &= ~(flags >> 16);
                    break;
                case 0x1C:
                    break;
                case 0x20:
                    length = Merge(length << 16, value, position, width) >> 16;
                    leftInTransaction = 0;
                    break;
                case 0x24:
                    address = Merge(address, value, position, width);
                    break;
                case 0x28:
                    if(position == 0)
                    {
                        WriteData(value);
                    }
                    return;
                case 0x30:
                    debugControl = value & 0x1;
                    break;
                default:
                    this.LogUnhandledWrite(offset, value);
                    return;
            }
            Update();
        }

        private uint ReadData(int width)
        {
            var result = received.Count > 0 ? received.Dequeue() : 0;
            if(received.Count > 0)
            {
                // request the next transfer
                Connections[DmaReceive].Unset();
            }
            Update();
            return width == 4 ? result : result & ((1u << (8 * width)) - 1);
        }

        private void WriteData(uint value)
        {
            if(!Enabled)
            {
                this.Log(LogLevel.Warning, "Write to DATA while the SPI is disabled");
                return;
            }
            Connections[DmaTransmit].Unset();
            interruptFlag &= ~TransmitComplete;
            var characters = CharactersInWord();
            var reply = 0u;
            for(var i = 0; i < characters; i++)
            {
                var character = (byte)(value >> (8 * i));
                reply |= (uint)(deselected || RegisteredPeripheral == null ? (byte)0xFF : RegisteredPeripheral.Transmit(character)) << (8 * i);
            }
            if(ReceiverEnabled)
            {
                if(received.Count < ReceiveBufferSize)
                {
                    received.Enqueue(reply);
                    Connections[DmaReceive].Unset();
                }
                else
                {
                    status |= BufferOverflow;
                    interruptFlag |= ErrorFlag;
                }
            }
            interruptFlag |= TransmitComplete;
            Update();
        }

        // With CTRLC.DATA32B a word of DATA holds four characters. If LENGTH.LENEN is set too, a transaction has
        // LENGTH.LEN characters, and its last word holds only the rest: with LEN = 1 every word is one character.
        private int CharactersInWord()
        {
            if((controlC & (1u << 24)) == 0)
            {
                return 1;
            }
            if((length & LengthEnable) == 0 || (length & 0xFF) == 0)
            {
                return 4;
            }
            if(leftInTransaction == 0)
            {
                leftInTransaction = (int)(length & 0xFF);
            }
            var result = Math.Min(4, leftInTransaction);
            leftInTransaction -= result;
            return result;
        }

        private void Update()
        {
            var pending = CurrentFlags & interruptEnable;
            Connections[0].Set((pending & DataRegisterEmpty) != 0);
            Connections[1].Set((pending & TransmitComplete) != 0);
            Connections[2].Set((pending & ReceiveComplete) != 0);
            Connections[3].Set((pending & OtherFlags) != 0);
            // Reception first: a full-duplex transfer has to take the reply before it writes the next character
            Connections[DmaReceive].Set(received.Count > 0);
            Connections[DmaTransmit].Set(Enabled);
        }

        private uint CurrentFlags => interruptFlag | (Enabled ? DataRegisterEmpty : 0) | (received.Count > 0 ? ReceiveComplete : 0);

        private bool Enabled => (controlA & EnableBit) != 0;

        private bool ReceiverEnabled => (controlB & (1u << 17)) != 0;

        private uint controlA;
        private uint controlB;
        private uint controlC;
        private uint baud;
        private uint length;
        private uint address;
        private uint debugControl;
        private uint interruptEnable;
        // Without DRE and RXC
        private uint interruptFlag;
        private uint status;
        private bool deselected;
        private int leftInTransaction;

        private readonly bool hideDeselection;
        private readonly Queue<uint> received = new Queue<uint>();

        private const int NumberOfOutputs = 6;
        private const int DmaReceive = 4;
        private const int DmaTransmit = 5;
        private const int ReceiveBufferSize = 2;
        private const uint EnableBit = 0x2;
        private const uint LengthEnable = 1u << 8;
        private const uint BufferOverflow = 1u << 2;
        private const uint DataRegisterEmpty = 0x01;
        private const uint TransmitComplete = 0x02;
        private const uint ReceiveComplete = 0x04;
        private const uint ErrorFlag = 0x80;
        private const uint OtherFlags = 0x88;
        private const uint AllFlags = 0x8F;
    }
}
