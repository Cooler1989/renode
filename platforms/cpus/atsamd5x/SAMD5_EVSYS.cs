using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // Event system of the SAM D5x/E5x family (DS60001507, chapter 31).
    //
    // GPIO inputs: the number is the event generator (CHANNELn.EVGEN), e.g. 18 = EIC_EXTINT_0.
    // GPIO outputs: the number is the event user (index m of USERm), e.g. 46 = TC2_EVU.
    //
    // On the asynchronous path the user sees the level of the generator. On the synchronous and resynchronized
    // paths it gets a pulse for every edge that EDGSEL selects. Routing takes no time.
    //
    // USERm is at 0x120 + 4 * m. The datasheet says 0x120 + m; Microchip's device headers (CMSIS and the SVD file
    // behind the Rust PAC) have 32-bit registers, and firmware built on them works on the board.
    //
    // Not modelled: channel interrupts and overrun detection, priorities. Users are always ready, channels never busy.
    public class SAMD5_EVSYS : IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral, IKnownSize, IGPIOReceiver, INumberedGPIOOutput
    {
        public SAMD5_EVSYS()
        {
            Connections = new ReadOnlyDictionary<int, IGPIO>(
                Enumerable.Range(0, NumberOfUsers).ToDictionary(x => x, _ => (IGPIO)new GPIO()));
            Reset();
        }

        public void Reset()
        {
            // The generator levels are external to the block and survive a reset
            for(var i = 0; i < NumberOfChannels; i++)
            {
                channels[i] = i < NumberOfSynchronousChannels ? OnDemand : 0;
                interruptEnable[i] = 0;
            }
            for(var i = 0; i < NumberOfUsers; i++)
            {
                users[i] = 0;
            }
            priorityControl = 0;
            UpdateLevels();
        }

        public void OnGPIO(int number, bool value)
        {
            if(number <= 0 || number >= NumberOfGenerators)
            {
                this.Log(LogLevel.Warning, "Event generator {0} out of range", number);
                return;
            }
            if(generators[number] == value)
            {
                return;
            }
            generators[number] = value;
            for(var i = 0; i < NumberOfChannels; i++)
            {
                if(Generator(i) != number)
                {
                    continue;
                }
                if(IsAsynchronous(i))
                {
                    SetUsers(i, value);
                }
                else if((channels[i] & (value ? RisingEdge : FallingEdge)) != 0)
                {
                    PulseUsers(i);
                }
            }
        }

        public byte ReadByte(long offset)
        {
            return (byte)(ReadDoubleWord(offset & ~3) >> (int)(8 * (offset & 3)));
        }

        public ushort ReadWord(long offset)
        {
            return (ushort)(ReadDoubleWord(offset & ~3) >> (int)(8 * (offset & 3)));
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset >= ChannelsOffset && offset < UsersOffset)
            {
                var index = (offset - ChannelsOffset) / 8;
                if((offset & 4) == 0)
                {
                    return channels[index];
                }
                // CHINTENCLR, CHINTENSET, CHINTFLAG = 0, CHSTATUS.RDYUSR = 1
                return interruptEnable[index] | (interruptEnable[index] << 8) | (1u << 24);
            }
            if(offset >= UsersOffset && offset < UsersOffset + 4 * NumberOfUsers)
            {
                return users[(offset - UsersOffset) / 4];
            }
            switch((Registers)offset)
            {
                case Registers.Control:
                case Registers.SoftwareEvent:
                case Registers.InterruptPending:
                case Registers.InterruptStatus:
                case Registers.BusyChannels:
                    return 0;
                case Registers.PriorityControl:
                    return priorityControl;
                case Registers.ReadyUsers:
                    return 0xFFFFFFFF;
                default:
                    this.LogUnhandledRead(offset);
                    return 0;
            }
        }

        public void WriteByte(long offset, byte value)
        {
            var shift = (int)(8 * (offset & 3));
            WriteMasked(offset & ~3, (uint)value << shift, 0xFFu << shift);
        }

        public void WriteWord(long offset, ushort value)
        {
            var shift = (int)(8 * (offset & 3));
            WriteMasked(offset & ~3, (uint)value << shift, 0xFFFFu << shift);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            WriteMasked(offset, value, 0xFFFFFFFF);
        }

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        public long Size => 0x400;

        private void WriteMasked(long offset, uint value, uint mask)
        {
            value &= mask;
            if(offset >= ChannelsOffset && offset < UsersOffset)
            {
                var index = (int)((offset - ChannelsOffset) / 8);
                if((offset & 4) == 0)
                {
                    channels[index] = ((channels[index] & ~mask) | value) & 0xCF7F;
                    if(index >= NumberOfSynchronousChannels && Generator(index) != 0 && !IsAsynchronous(index))
                    {
                        this.Log(LogLevel.Warning, "Channel {0} supports the asynchronous path only", index);
                    }
                    UpdateLevels();
                    return;
                }
                interruptEnable[index] = (interruptEnable[index] & ~(value & 0x3)) | ((value >> 8) & 0x3);
                if(interruptEnable[index] != 0)
                {
                    this.Log(LogLevel.Warning, "Channel {0}: event system interrupts are not modelled", index);
                }
                return;
            }
            if(offset >= UsersOffset && offset < UsersOffset + 4 * NumberOfUsers)
            {
                var index = (int)((offset - UsersOffset) / 4);
                users[index] = ((users[index] & ~mask) | value) & 0x3F;
                UpdateLevels();
                return;
            }
            switch((Registers)offset)
            {
                case Registers.Control:
                    if((value & 0x1) != 0)
                    {
                        Reset();
                    }
                    break;
                case Registers.SoftwareEvent:
                    for(var i = 0; i < NumberOfChannels; i++)
                    {
                        if((value & (1u << i)) != 0)
                        {
                            PulseUsers(i);
                        }
                    }
                    break;
                case Registers.PriorityControl:
                    priorityControl = value & 0xFF;
                    break;
                case Registers.InterruptPending:
                    break;
                default:
                    this.LogUnhandledWrite(offset, value);
                    break;
            }
        }

        private void PulseUsers(int channel)
        {
            for(var i = 0; i < NumberOfUsers; i++)
            {
                if(users[i] == channel + 1)
                {
                    Connections[i].Blink();
                }
            }
        }

        private void SetUsers(int channel, bool value)
        {
            for(var i = 0; i < NumberOfUsers; i++)
            {
                if(users[i] == channel + 1)
                {
                    Connections[i].Set(value);
                }
            }
        }

        // After a change of the routing
        private void UpdateLevels()
        {
            for(var i = 0; i < NumberOfUsers; i++)
            {
                var channel = (int)users[i] - 1;
                Connections[i].Set(channel >= 0 && channel < NumberOfChannels && IsAsynchronous(channel) && generators[Generator(channel)]);
            }
        }

        private int Generator(int channel)
        {
            return (int)(channels[channel] & 0x7F);
        }

        private bool IsAsynchronous(int channel)
        {
            return ((channels[channel] >> 8) & 0x3) == 2;
        }

        private uint priorityControl;

        private readonly bool[] generators = new bool[NumberOfGenerators];
        private readonly uint[] channels = new uint[NumberOfChannels];
        private readonly uint[] interruptEnable = new uint[NumberOfChannels];
        private readonly uint[] users = new uint[NumberOfUsers];

        private const int NumberOfChannels = 32;
        private const int NumberOfSynchronousChannels = 12;
        private const int NumberOfGenerators = 0x80;
        private const int NumberOfUsers = 67;
        private const long ChannelsOffset = 0x20;
        private const long UsersOffset = 0x120;
        private const uint RisingEdge = 1u << 10;
        private const uint FallingEdge = 1u << 11;
        private const uint OnDemand = 1u << 15;

        private enum Registers : long
        {
            Control = 0x00,
            SoftwareEvent = 0x04,
            PriorityControl = 0x08,
            InterruptPending = 0x10,
            InterruptStatus = 0x14,
            BusyChannels = 0x18,
            ReadyUsers = 0x1C,
        }
    }
}
