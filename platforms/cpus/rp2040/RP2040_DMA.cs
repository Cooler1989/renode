using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.UART;

namespace Antmicro.Renode.Peripherals.DMA
{
    // DMA controller with 12 channels. A channel moves data as long as its request is there, and that takes no time.
    // Requests come from the PIOs and UARTs, or are permanent. Not modelled: the other requests, pacing timers, the sniffer,
    // bus errors, priorities.
    public class RP2040_DMA : RP2040_Peripheral
    {
        public RP2040_DMA(IMachine machine, RP2040_PIO pio0, RP2040_PIO pio1, RP2040_UART uart0, RP2040_UART uart1) : base(machine)
        {
            pios = new[] { pio0, pio1 };
            uarts = new[] { uart0, uart1 };
            IRQ0 = new GPIO();
            IRQ1 = new GPIO();
            for(var i = 0; i < Count; i++)
            {
                channels[i] = new Channel { Number = i };
            }
            pio0.RequestsChanged += Service;
            pio1.RequestsChanged += Service;
            uart0.DmaChanged += Service;
            uart1.DmaChanged += Service;
            Reset();
        }

        public override void Reset()
        {
            foreach(var channel in channels)
            {
                channel.ReadAddress = 0;
                channel.WriteAddress = 0;
                channel.Reload = 0;
                channel.Remaining = 0;
                channel.Control = (uint)channel.Number << 11; // Chained to itself: no chaining
                channel.Busy = false;
            }
            raw = 0;
            Array.Clear(enabled, 0, 2);
            Array.Clear(forced, 0, 2);
            busy = 0;
            UpdateInterrupts();
        }

        public GPIO IRQ0 { get; }

        public GPIO IRQ1 { get; }

        // Items moved since the start
        public ulong Transfers { get; private set; }

        protected override uint Read(long register)
        {
            if(register < Count * 0x40)
            {
                var channel = channels[register / 0x40];
                switch(Layout[(register % 0x40) / 4])
                {
                case Field.Read:
                    return channel.ReadAddress;
                case Field.Write:
                    return channel.WriteAddress;
                case Field.Count:
                    return channel.Remaining;
                default:
                    return channel.Control | (channel.Busy ? 1u << 24 : 0);
                }
            }
            switch(register)
            {
            case 0x400:
            case 0x410:
                return raw;
            case 0x404:
            case 0x414:
                return enabled[register == 0x404 ? 0 : 1];
            case 0x408:
            case 0x418:
                return forced[register == 0x408 ? 0 : 1];
            case 0x40C:
                return (raw & enabled[0]) | forced[0];
            case 0x41C:
                return (raw & enabled[1]) | forced[1];
            case 0x440:
            case 0x444:
                return 0;
            case 0x448:
                return Count;
            default:
                return Unhandled(register);
            }
        }

        protected override uint WriteOneToClear(long register)
        {
            return register == 0x400 || register == 0x410 || register == 0x40C || register == 0x41C ? 0xFFFFu : 0;
        }

        protected override void Write(long register, uint value)
        {
            if(register < Count * 0x40)
            {
                WriteChannel(channels[register / 0x40], (int)(register % 0x40) / 4, value);
                return;
            }
            switch(register)
            {
            case 0x400:
            case 0x410:
            case 0x40C:
            case 0x41C:
                raw &= ~value;
                break;
            case 0x404:
            case 0x414:
                enabled[register == 0x404 ? 0 : 1] = value & 0xFFF;
                break;
            case 0x408:
            case 0x418:
                forced[register == 0x408 ? 0 : 1] = value & 0xFFF;
                break;
            case 0x430:
                foreach(var channel in channels)
                {
                    if((value & (1u << channel.Number)) != 0)
                    {
                        Trigger(channel);
                    }
                }
                Service();
                return;
            case 0x444:
                foreach(var channel in channels)
                {
                    if((value & (1u << channel.Number)) != 0)
                    {
                        SetBusy(channel, false);
                    }
                }
                return;
            default:
                Unhandled(register, value);
                return;
            }
            UpdateInterrupts();
        }

        private void WriteChannel(Channel channel, int index, uint value)
        {
            switch(Layout[index])
            {
            case Field.Read:
                channel.ReadAddress = value;
                break;
            case Field.Write:
                channel.WriteAddress = value;
                break;
            case Field.Count:
                channel.Reload = value;
                if(!channel.Busy)
                {
                    channel.Remaining = value;
                }
                break;
            default:
                if((value & (1u << 23)) != 0)
                {
                    this.Log(LogLevel.Warning, "Channel {0}: the sniffer is not modelled", channel.Number);
                }
                channel.Control = value & 0xFFFFFF;
                break;
            }
            if(index % 4 != 3)
            {
                Service(); // A paused channel may go on
                return;
            }
            if(value == 0 && index != 3)
            {
                // A null trigger ends a chain; quiet channels report it
                if((channel.Control & Quiet) != 0)
                {
                    raw |= 1u << channel.Number;
                    UpdateInterrupts();
                }
                return;
            }
            Trigger(channel);
            Service();
        }

        private void Trigger(Channel channel)
        {
            if((channel.Control & Enable) == 0 || channel.Busy)
            {
                return;
            }
            channel.Remaining = channel.Reload;
            SetBusy(channel, true);
            if(channel.Remaining == 0)
            {
                Finish(channel);
            }
        }

        private void SetBusy(Channel channel, bool value)
        {
            channel.Busy = value;
            busy = value ? busy | (1u << channel.Number) : busy & ~(1u << channel.Number);
        }

        // Moves whatever can be moved. The transfers themselves change the requests.
        private void Service()
        {
            if(busy == 0)
            {
                return;
            }
            again = true;
            if(servicing)
            {
                return;
            }
            servicing = true;
            try
            {
                while(again)
                {
                    again = false;
                    foreach(var channel in channels)
                    {
                        while(channel.Busy && (channel.Control & Enable) != 0 && IsRequested(channel))
                        {
                            Move(channel);
                            if(--channel.Remaining == 0)
                            {
                                Finish(channel);
                                again = true;
                            }
                        }
                    }
                }
            }
            finally
            {
                servicing = false;
            }
        }

        private bool IsRequested(Channel channel)
        {
            var request = (int)(channel.Control >> 15) & 0x3F;
            if(request < 16)
            {
                return pios[request / 8].GetRequest(request % 8);
            }
            switch(request)
            {
            case 20:
            case 22:
                return uarts[(request - 20) / 2].TransmitRequest;
            case 21:
            case 23:
                return uarts[(request - 21) / 2].ReceiveRequest;
            case 63:
                return true;
            default:
                if(reported != request)
                {
                    reported = request;
                    this.Log(LogLevel.Warning, "Channel {0} waits for request {1}, which is not modelled", channel.Number, request);
                }
                return false;
            }
        }

        private void Move(Channel channel)
        {
            var bus = machine.SystemBus;
            var size = 1u << (int)((channel.Control >> 2) & 3);
            uint value;
            switch(size)
            {
            case 1:
                value = bus.ReadByte(channel.ReadAddress, this);
                bus.WriteByte(channel.WriteAddress, (byte)value, this);
                break;
            case 2:
                value = bus.ReadWord(channel.ReadAddress, this);
                if((channel.Control & Swap) != 0)
                {
                    value = ((value & 0xFF) << 8) | (value >> 8);
                }
                bus.WriteWord(channel.WriteAddress, (ushort)value, this);
                break;
            default:
                value = bus.ReadDoubleWord(channel.ReadAddress, this);
                if((channel.Control & Swap) != 0)
                {
                    value = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(value);
                }
                bus.WriteDoubleWord(channel.WriteAddress, value, this);
                break;
            }
            Transfers++;
            var ring = (int)(channel.Control >> 6) & 0xF;
            var ringOnWrite = (channel.Control & (1u << 10)) != 0;
            if((channel.Control & 0x10) != 0)
            {
                channel.ReadAddress = Advance(channel.ReadAddress, size, ringOnWrite ? 0 : ring);
            }
            if((channel.Control & 0x20) != 0)
            {
                channel.WriteAddress = Advance(channel.WriteAddress, size, ringOnWrite ? ring : 0);
            }
        }

        private static uint Advance(uint address, uint size, int ring)
        {
            var mask = ring == 0 ? uint.MaxValue : (1u << ring) - 1;
            return (address & ~mask) | ((address + size) & mask);
        }

        private void Finish(Channel channel)
        {
            SetBusy(channel, false);
            if((channel.Control & Quiet) == 0)
            {
                raw |= 1u << channel.Number;
            }
            var next = (int)(channel.Control >> 11) & 0xF;
            if(next != channel.Number && next < Count)
            {
                Trigger(channels[next]);
            }
            UpdateInterrupts();
        }

        private void UpdateInterrupts()
        {
            SetLine(IRQ0, ref line0, ((raw & enabled[0]) | forced[0]) != 0);
            SetLine(IRQ1, ref line1, ((raw & enabled[1]) | forced[1]) != 0);
        }

        private bool line0;
        private bool line1;
        private uint raw;
        private uint busy;
        private bool servicing;
        private bool again;
        private int reported = -1;

        private readonly uint[] enabled = new uint[2];
        private readonly uint[] forced = new uint[2];
        private readonly Channel[] channels = new Channel[Count];
        private readonly RP2040_PIO[] pios;
        private readonly RP2040_UART[] uarts;

        private const int Count = 12;
        private const uint Enable = 1;
        private const uint Quiet = 1u << 21;
        private const uint Swap = 1u << 22;

        private enum Field
        {
            Read,
            Write,
            Count,
            Control,
        }

        // The four views of a channel's registers. Writing the last one of a view starts the channel.
        private static readonly Field[] Layout =
        {
            Field.Read, Field.Write, Field.Count, Field.Control,
            Field.Control, Field.Read, Field.Write, Field.Count,
            Field.Control, Field.Count, Field.Read, Field.Write,
            Field.Control, Field.Write, Field.Count, Field.Read,
        };

        private class Channel
        {
            public int Number;
            public uint ReadAddress;
            public uint WriteAddress;
            public uint Reload;
            public uint Remaining;
            public uint Control;
            public bool Busy;
        }
    }
}
