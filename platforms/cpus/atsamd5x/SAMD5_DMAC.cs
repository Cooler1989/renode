using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.DMA
{
    // DMA controller of the SAM D5x/E5x family (DS60001507, chapter 22).
    //
    // GPIO inputs: the number is the trigger source (CHCTRLA.TRIGSRC). A rising edge is one transfer request; an
    //   input that is already high when a channel is enabled requests at once (SERCOM TX: data register empty).
    // GPIO outputs: 0..3 = interrupt lines of channels 0..3, 4 = common line of channels 4..31.
    //
    // A transfer takes no emulated time and runs to the end of the requested burst, block or transaction before
    // anything else happens. Requests that arrive meanwhile (a transfer can trigger the next one) are kept pending,
    // one per channel; pending channels are served by priority level, then lowest number first.
    //
    // CHINTFLAG.TCMPL is set after a block with block action INT or BOTH, and after the last block of a transaction
    // whatever its block action is. The flag's description names only the block action, but atsamd-hal and
    // Adafruit_ZeroDMA wait for the flag with BLOCKACT = NOACT and work on the board.
    //
    // Not modelled: CRC, event inputs and outputs, round-robin arbitration, FIFO threshold and quality of service
    // (stored only), PAC write protection.
    public class SAMD5_DMAC : IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral, IKnownSize, IGPIOReceiver, INumberedGPIOOutput
    {
        public SAMD5_DMAC(IMachine machine)
        {
            sysbus = machine.SystemBus;
            Connections = new ReadOnlyDictionary<int, IGPIO>(
                Enumerable.Range(0, NumberOfInterrupts).ToDictionary(x => x, _ => (IGPIO)new GPIO()));
            channels = Enumerable.Range(0, NumberOfChannels).Select(x => new Channel(x)).ToArray();
            Reset();
        }

        public void Reset()
        {
            enabled = false;
            levelEnable = 0;
            crcControl = 0;
            crcChecksum = 0;
            debugControl = 0;
            active = 0;
            priorityControl = 0;
            interruptPendingId = 0;
            baseAddress = 0;
            writeBackAddress = 0;
            foreach(var channel in channels)
            {
                channel.Reset();
            }
            UpdateInterrupts();
        }

        public void OnGPIO(int number, bool value)
        {
            if(number <= 0 || number >= NumberOfTriggers)
            {
                this.Log(LogLevel.Warning, "Trigger source {0} out of range", number);
                return;
            }
            var rising = value && !triggerLevels[number];
            triggerLevels[number] = value;
            if(!rising)
            {
                return;
            }
            var requested = false;
            foreach(var channel in channels)
            {
                if(channel.Enabled && channel.TriggerSource == number)
                {
                    channel.Pending = true;
                    requested = true;
                }
            }
            if(requested)
            {
                ServeRequests();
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
            if(TryGetChannel(offset, out var channel, out var register))
            {
                return ReadChannel(channel, register);
            }
            switch((Registers)offset)
            {
                case Registers.Control:
                    return (enabled ? 0x2u : 0) | (levelEnable << 8) | (crcControl << 16);
                case Registers.CrcDataInput:
                    return 0;
                case Registers.CrcChecksum:
                    return crcChecksum;
                case Registers.CrcStatus:
                    return debugControl << 8;
                case Registers.SoftwareTriggerControl:
                case Registers.PendingChannels:
                    return Mask(x => x.Pending);
                case Registers.PriorityControl:
                    return priorityControl;
                case Registers.InterruptPending:
                    return GetInterruptPending();
                case Registers.InterruptStatus:
                    return Mask(x => x.HasInterrupt);
                case Registers.BusyChannels:
                    return Mask(x => x.Busy);
                case Registers.Active:
                    // The last channel that ran and how many beats of its block are left. A transfer takes no time: ABUSY is 0
                    return active;
                case Registers.BaseAddress:
                    return baseAddress;
                case Registers.WriteBackAddress:
                    return writeBackAddress;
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

        private static uint Merge(uint current, uint value, uint mask)
        {
            return (current & ~mask) | (value & mask);
        }

        private bool TryGetChannel(long offset, out Channel channel, out long register)
        {
            channel = null;
            register = 0;
            if(offset < ChannelsOffset || offset >= ChannelsOffset + NumberOfChannels * ChannelSize)
            {
                return false;
            }
            channel = channels[(offset - ChannelsOffset) / ChannelSize];
            register = (offset - ChannelsOffset) % ChannelSize;
            return true;
        }

        private uint ReadChannel(Channel channel, long register)
        {
            switch(register)
            {
                case 0x0: // CHCTRLA
                    return channel.ControlA | (channel.Enabled ? ChannelEnable : 0);
                case 0x4: // CHCTRLB (reads as 0: commands execute at once), CHPRILVL, CHEVCTRL
                    return (channel.PriorityLevel << 8) | (channel.EventControl << 16);
                case 0xC: // CHINTENCLR, CHINTENSET, CHINTFLAG, CHSTATUS
                    return channel.InterruptEnable | (channel.InterruptEnable << 8) | (channel.InterruptFlag << 16) | (channel.Status << 24);
                default:
                    this.LogUnhandledRead(ChannelsOffset + channel.Id * ChannelSize + register);
                    return 0;
            }
        }

        private void WriteMasked(long offset, uint value, uint mask)
        {
            value &= mask;
            if(TryGetChannel(offset, out var channel, out var register))
            {
                WriteChannel(channel, register, value, mask);
                UpdateInterrupts();
                return;
            }
            switch((Registers)offset)
            {
                case Registers.Control:
                    if((value & 0x1) != 0)
                    {
                        Reset();
                        return;
                    }
                    if((mask & 0xFF) != 0)
                    {
                        enabled = (value & 0x2) != 0;
                    }
                    if((mask & 0xFF00) != 0)
                    {
                        levelEnable = (value >> 8) & 0xF;
                    }
                    if((mask & 0xFFFF0000) != 0)
                    {
                        crcControl = Merge(crcControl, value >> 16, mask >> 16);
                        if(((crcControl >> 8) & 0x3F) != 0)
                        {
                            this.Log(LogLevel.Warning, "The CRC engine is not modelled (CRCCTRL = 0x{0:X})", crcControl);
                        }
                    }
                    ServeRequests();
                    break;
                case Registers.CrcDataInput:
                    break;
                case Registers.CrcChecksum:
                    crcChecksum = Merge(crcChecksum, value, mask);
                    break;
                case Registers.CrcStatus:
                    debugControl = Merge(debugControl, value >> 8, mask >> 8) & 0x1;
                    break;
                case Registers.SoftwareTriggerControl:
                    foreach(var triggered in channels.Where(x => (value & (1u << x.Id)) != 0 && x.Enabled))
                    {
                        triggered.Pending = true;
                    }
                    ServeRequests();
                    break;
                case Registers.PriorityControl:
                    priorityControl = Merge(priorityControl, value, mask);
                    break;
                case Registers.InterruptPending:
                    if((mask & 0xFF) != 0)
                    {
                        interruptPendingId = (int)(value & 0x1F);
                    }
                    channels[interruptPendingId].InterruptFlag &= ~((value >> 8) & AllFlags);
                    break;
                case Registers.BaseAddress:
                    baseAddress = Merge(baseAddress, value, mask);
                    break;
                case Registers.WriteBackAddress:
                    writeBackAddress = Merge(writeBackAddress, value, mask);
                    break;
                default:
                    this.LogUnhandledWrite(offset, value);
                    break;
            }
            UpdateInterrupts();
        }

        private void WriteChannel(Channel channel, long register, uint value, uint mask)
        {
            switch(register)
            {
                case 0x0: // CHCTRLA
                    if((value & 0x1) != 0)
                    {
                        channel.Reset();
                        break;
                    }
                    var enable = (mask & ChannelEnable) != 0 ? (value & ChannelEnable) != 0 : channel.Enabled;
                    // TRIGACT is not enable-protected; TRIGSRC may be written together with ENABLE = 0
                    var writable = channel.Enabled && enable ? 0x00300000u : 0x3F307F40u;
                    channel.ControlA = Merge(channel.ControlA, value, mask & writable);
                    if(enable && !channel.Enabled)
                    {
                        channel.Enabled = true;
                        channel.FetchFirst = true;
                        channel.Pending = channel.TriggerSource < NumberOfTriggers && triggerLevels[channel.TriggerSource];
                        ServeRequests();
                    }
                    else if(!enable)
                    {
                        channel.Disable();
                    }
                    break;
                case 0x4: // CHCTRLB, CHPRILVL, CHEVCTRL
                    if((mask & 0xFF00) != 0)
                    {
                        channel.PriorityLevel = (value >> 8) & 0x3;
                    }
                    if((mask & 0xFF0000) != 0)
                    {
                        channel.EventControl = (value >> 16) & 0xF7;
                        if((channel.EventControl & 0xC0) != 0)
                        {
                            this.Log(LogLevel.Warning, "Channel {0}: events are not modelled (CHEVCTRL = 0x{1:X})", channel.Id, channel.EventControl);
                        }
                    }
                    if((mask & 0xFF) != 0)
                    {
                        ExecuteCommand(channel, value & 0x3);
                    }
                    break;
                case 0xC: // CHINTENCLR, CHINTENSET, CHINTFLAG, CHSTATUS
                    channel.InterruptEnable &= ~(value & AllFlags);
                    channel.InterruptEnable |= (value >> 8) & AllFlags;
                    channel.InterruptFlag &= ~((value >> 16) & AllFlags);
                    break;
                default:
                    this.LogUnhandledWrite(ChannelsOffset + channel.Id * ChannelSize + register, value);
                    break;
            }
        }

        private void ExecuteCommand(Channel channel, uint command)
        {
            switch(command)
            {
                case 1: // SUSPEND
                    channel.Suspended = true;
                    channel.InterruptFlag |= SuspendFlag;
                    break;
                case 2: // RESUME
                    channel.Suspended = false;
                    channel.FetchError = false;
                    ServeRequests();
                    break;
            }
        }

        private void ServeRequests()
        {
            if(serving)
            {
                // called from a bus access of a running transfer: the loop below picks the request up
                return;
            }
            serving = true;
            try
            {
                while(enabled)
                {
                    var next = channels.Where(x => x.Enabled && x.Pending && !x.Suspended && ((levelEnable >> (int)x.PriorityLevel) & 1) != 0)
                        .OrderByDescending(x => x.PriorityLevel).ThenBy(x => x.Id).FirstOrDefault();
                    if(next == null)
                    {
                        break;
                    }
                    next.Pending = false;
                    next.Busy = true;
                    Transfer(next);
                    next.Busy = false;
                    UpdateInterrupts();
                }
            }
            finally
            {
                serving = false;
            }
        }

        // Executes one trigger action
        private void Transfer(Channel channel)
        {
            var blocks = 0;
            do
            {
                if(!channel.BlockActive && !FetchDescriptor(channel))
                {
                    return;
                }
                var beats = channel.Remaining;
                if(channel.Action == TriggerAction.Burst)
                {
                    beats = Math.Min(beats, channel.BurstLength);
                }
                for(var i = 0u; i < beats; i++)
                {
                    TransferBeat(channel);
                    if(!channel.Enabled)
                    {
                        // The transfer wrote to the channel's own registers
                        return;
                    }
                }
                if(channel.Remaining == 0)
                {
                    FinishBlock(channel);
                }
                WriteBack(channel);
            }
            while(channel.Action == TriggerAction.Transaction && channel.Enabled && !channel.Suspended && ++blocks < MaxBlocksPerTrigger);
            if(blocks == MaxBlocksPerTrigger)
            {
                this.Log(LogLevel.Error, "Channel {0}: stopped an endless transaction (circular descriptors with TRIGACT = TRANSACTION)", channel.Id);
                channel.Disable();
            }
        }

        private bool FetchDescriptor(Channel channel)
        {
            var address = channel.FetchFirst ? baseAddress + (uint)channel.Id * DescriptorSize : channel.NextDescriptor;
            channel.FetchFirst = false;
            channel.BlockControl = sysbus.ReadWord(address);
            channel.Remaining = sysbus.ReadWord(address + 2);
            channel.Source = sysbus.ReadDoubleWord(address + 4);
            channel.Destination = sysbus.ReadDoubleWord(address + 8);
            channel.NextDescriptor = sysbus.ReadDoubleWord(address + 12);
            if((channel.BlockControl & DescriptorValid) == 0 || channel.Remaining == 0 || channel.BeatSizeCode > 2)
            {
                this.Log(LogLevel.Warning, "Channel {0}: invalid descriptor at 0x{1:X} (BTCTRL = 0x{2:X}, BTCNT = {3})",
                    channel.Id, address, channel.BlockControl, channel.Remaining);
                channel.FetchError = true;
                channel.Suspended = true;
                channel.InterruptFlag |= SuspendFlag | ErrorFlag;
                // RESUME reads the same descriptor again
                channel.NextDescriptor = address;
                return false;
            }
            channel.BlockActive = true;
            return true;
        }

        private void TransferBeat(Channel channel)
        {
            var size = 1u << (int)channel.BeatSizeCode;
            var step = size << (int)((channel.BlockControl >> 13) & 0x7);
            var stepOnSource = (channel.BlockControl & (1u << 12)) != 0;
            // An incrementing address in the descriptor is the end of the block
            var source = channel.Source;
            if((channel.BlockControl & (1u << 10)) != 0)
            {
                source -= channel.Remaining * (stepOnSource ? step : size);
            }
            var destination = channel.Destination;
            if((channel.BlockControl & (1u << 11)) != 0)
            {
                destination -= channel.Remaining * (stepOnSource ? size : step);
            }
            channel.Remaining--;
            switch(size)
            {
                case 1:
                    sysbus.WriteByte(destination, sysbus.ReadByte(source));
                    break;
                case 2:
                    sysbus.WriteWord(destination, sysbus.ReadWord(source));
                    break;
                default:
                    sysbus.WriteDoubleWord(destination, sysbus.ReadDoubleWord(source));
                    break;
            }
        }

        private void FinishBlock(Channel channel)
        {
            var action = (channel.BlockControl >> 3) & 0x3;
            channel.BlockActive = false;
            channel.BlockControl &= ~DescriptorValid;
            var isLast = channel.NextDescriptor == 0;
            if((action & 0x1) != 0 || isLast)
            {
                channel.InterruptFlag |= CompleteFlag;
            }
            if((action & 0x2) != 0)
            {
                channel.Suspended = true;
                channel.InterruptFlag |= SuspendFlag;
            }
            if(isLast)
            {
                channel.Enabled = false;
                channel.Pending = false;
            }
        }

        private void WriteBack(Channel channel)
        {
            var address = writeBackAddress + (uint)channel.Id * DescriptorSize;
            sysbus.WriteWord(address, (ushort)channel.BlockControl);
            sysbus.WriteWord(address + 2, (ushort)channel.Remaining);
            sysbus.WriteDoubleWord(address + 4, channel.Source);
            sysbus.WriteDoubleWord(address + 8, channel.Destination);
            sysbus.WriteDoubleWord(address + 12, channel.NextDescriptor);
            active = ((uint)channel.Id << 8) | (channel.Remaining << 16);
        }

        private uint GetInterruptPending()
        {
            var channel = channels.FirstOrDefault(x => x.HasInterrupt);
            if(channel == null)
            {
                return 0;
            }
            return (uint)channel.Id | (channel.InterruptFlag << 8) | (channel.FetchError ? 1u << 13 : 0)
                | (channel.Busy ? 1u << 14 : 0) | (channel.Pending ? 1u << 15 : 0);
        }

        private uint Mask(Func<Channel, bool> predicate)
        {
            return channels.Where(predicate).Aggregate(0u, (mask, x) => mask | (1u << x.Id));
        }

        private void UpdateInterrupts()
        {
            for(var i = 0; i < NumberOfInterrupts - 1; i++)
            {
                Connections[i].Set(channels[i].HasInterrupt);
            }
            Connections[NumberOfInterrupts - 1].Set(channels.Skip(NumberOfInterrupts - 1).Any(x => x.HasInterrupt));
        }

        private bool enabled;
        private bool serving;
        private uint levelEnable;
        private uint crcControl;
        private uint crcChecksum;
        private uint debugControl;
        private uint active;
        private uint priorityControl;
        private int interruptPendingId;
        private uint baseAddress;
        private uint writeBackAddress;

        private readonly bool[] triggerLevels = new bool[NumberOfTriggers];
        private readonly Channel[] channels;
        private readonly IBusController sysbus;

        private const int NumberOfChannels = 32;
        private const int NumberOfInterrupts = 5;
        private const int NumberOfTriggers = 0x55;
        private const long ChannelsOffset = 0x40;
        private const long ChannelSize = 0x10;
        private const uint DescriptorSize = 0x10;
        private const int MaxBlocksPerTrigger = 65536;
        private const uint DescriptorValid = 0x1;
        private const uint ChannelEnable = 0x2;
        private const uint ErrorFlag = 0x1;
        private const uint CompleteFlag = 0x2;
        private const uint SuspendFlag = 0x4;
        private const uint AllFlags = 0x7;

        private class Channel
        {
            public Channel(int id)
            {
                Id = id;
            }

            public void Reset()
            {
                ControlA = 0;
                PriorityLevel = 0;
                EventControl = 0;
                InterruptEnable = 0;
                InterruptFlag = 0;
                Disable();
            }

            public void Disable()
            {
                Enabled = false;
                Pending = false;
                Suspended = false;
                FetchError = false;
                BlockActive = false;
            }

            public int Id { get; }

            public bool HasInterrupt => (InterruptFlag & InterruptEnable) != 0;

            public uint Status => (Pending ? 0x1u : 0) | (Busy ? 0x2u : 0) | (FetchError ? 0x4u : 0);

            public uint TriggerSource => (ControlA >> 8) & 0x7F;

            public TriggerAction Action => (TriggerAction)((ControlA >> 20) & 0x3);

            public uint BurstLength => ((ControlA >> 24) & 0xF) + 1;

            public uint BeatSizeCode => (BlockControl >> 8) & 0x3;

            // CHCTRLA without ENABLE
            public uint ControlA;
            public uint PriorityLevel;
            public uint EventControl;
            public uint InterruptEnable;
            public uint InterruptFlag;
            public bool Enabled;
            public bool Pending;
            public bool Busy;
            public bool Suspended;
            public bool FetchError;
            // The next block starts with the descriptor at BASEADDR
            public bool FetchFirst;
            // The fields below hold a block that is not finished
            public bool BlockActive;
            public uint BlockControl;
            public uint Remaining;
            public uint Source;
            public uint Destination;
            public uint NextDescriptor;
        }

        private enum TriggerAction
        {
            Block = 0,
            Reserved = 1,
            Burst = 2,
            Transaction = 3,
        }

        private enum Registers : long
        {
            Control = 0x00, // CTRL, CRCCTRL
            CrcDataInput = 0x04,
            CrcChecksum = 0x08,
            CrcStatus = 0x0C, // CRCSTATUS, DBGCTRL
            SoftwareTriggerControl = 0x10,
            PriorityControl = 0x14,
            InterruptPending = 0x20,
            InterruptStatus = 0x24,
            BusyChannels = 0x28,
            PendingChannels = 0x2C,
            Active = 0x30,
            BaseAddress = 0x34,
            WriteBackAddress = 0x38,
        }
    }
}
