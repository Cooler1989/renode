using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.USB
{
    // USB controller of the SAM D5x/E5x family in device mode, full speed (DS60001507, chapter 38).
    //
    // GPIO outputs: the four interrupt lines. 0 = all that is not on the others, 1 = SOF, 2 = TRCPT0, 3 = TRCPT1.
    //
    // The bus side is what a computer does on the wire, one transaction at a time: SetupTransaction, OutTransaction and
    // InTransaction, with address, endpoint and data toggle, answered by ACK, NAK, STALL or not at all. They take no time here:
    // the computer's model has to space them. After a NAK it need not ask again and again: BankReady tells when it is worth it, so
    // TRFAIL is set less often than on a real bus. BankReady and AttachedChanged come from within a register access, so
    // the computer must not begin a transaction in them, but schedule it. Setup, Out and In are the same for the monitor.
    //
    // Nothing is plugged in at first (Plug, Unplug). BusReset is the end of a reset; frames are counted from then on.
    //
    // What firmware does wrong is counted in Errors, with the last one as text in LastError. So is a packet that no driver
    // that works would provoke, like one with a wrong toggle.
    //
    // Different from the datasheet: it says that a sent packet is added to MULTI_PACKET_SIZE (38.6.2.10). For a transfer of one packet
    // the model leaves the field alone. The Arduino core never clears it for bulk endpoints, and works on real boards, where
    // otherwise each packet but the first would be empty.
    //
    // Not modelled, with a warning if used: host mode, low speed, isochronous endpoints, two banks for one direction, LPM, remote
    // wake-up, NREPLY. PADCAL and QOSCTRL are stored only. SYNCBUSY is always 0. RAMACER is never set. A suspend that the computer asks for is not there;
    // the device sees one when nothing is plugged in, or before the first reset.
    public class SAMD5_USB : IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral, IKnownSize, INumberedGPIOOutput
    {
        public SAMD5_USB(IMachine machine)
        {
            this.machine = machine;
            sysbus = machine.SystemBus;
            Connections = new ReadOnlyDictionary<int, IGPIO>(Enumerable.Range(0, 4).ToDictionary(x => x, _ => (IGPIO)new GPIO()));
            endpoints = Enumerable.Range(0, NumberOfEndpoints).Select(_ => new Endpoint()).ToArray();
            frames = new LimitTimer(machine.ClockSource, Microseconds, this, "frames", limit: NumberOfFrames * FrameLength,
                direction: Direction.Ascending, enabled: false, workMode: WorkMode.Periodic, eventEnabled: false);
            startOfFrame = OneShot("start of frame", StartOfFrame);
            idle = OneShot("idle", Idle);
            Reset();
        }

        public void Reset()
        {
            lock(sync)
            {
                controlA = 0;
                controlB = Detach;
                qualityOfService = 0x0F;
                address = 0;
                interruptEnable = 0;
                interruptFlag = 0;
                descriptors = 0;
                padCalibration = 0;
                foreach(var endpoint in endpoints)
                {
                    endpoint.Reset();
                }
            }
            UpdateAttachment();
            UpdateInterrupts();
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

        // The cable

        public void Plug()
        {
            Plugged = true;
            UpdateAttachment();
        }

        public void Unplug()
        {
            Plugged = false;
            UpdateAttachment();
        }

        // The end of a bus reset by the computer
        public void BusReset()
        {
            if(!Plugged || !Attached)
            {
                this.Log(LogLevel.Warning, "Bus reset, but {0}", Plugged ? "the device is not attached" : "nothing is plugged in");
                return;
            }
            lock(sync)
            {
                if(suspended)
                {
                    interruptFlag |= WakeUp;
                }
                suspended = false;
                running = true;
                address = 0;
                interruptFlag |= EndOfReset;
                interruptFlag &= ~Sof;
                for(var i = 0; i < NumberOfEndpoints; i++)
                {
                    if(i != 0)
                    {
                        endpoints[i].Configuration = 0;
                    }
                    endpoints[i].ClearWhenOff();
                }
                frames.Value = 0;
                frames.Enabled = true;
                seenFrame = 0;
                idle.Enabled = false;
            }
            this.Log(LogLevel.Debug, "Bus reset");
            ScheduleStartOfFrame();
            UpdateInterrupts();
        }

        // Transactions

        public UsbAnswer SetupTransaction(byte deviceAddress, int number, byte[] data)
        {
            var answer = UsbAnswer.None;
            lock(sync)
            {
                if(TryGetEndpoint("SETUP", deviceAddress, number, out var endpoint) && endpoint.TypeOut == TypeControl)
                {
                    if((endpoint.Flags & ReceivedSetup) != 0)
                    {
                        Error("SETUP on endpoint {0} while RXSTP is still set: ignored", number);
                    }
                    else if(TryStore(number, 0, data, out _))
                    {
                        SetCounts(number, 0, (uint)data.Length, null);
                        endpoint.Status = (endpoint.Status & ~(Bank1Ready | StallRequest0 | StallRequest1)) | Bank0Ready | CurrentBank | ToggleIn | ToggleOut;
                        endpoint.Flags |= ReceivedSetup;
                        endpoint.Sending = false;
                        answer = UsbAnswer.Ack;
                    }
                }
            }
            UpdateInterrupts();
            return answer;
        }

        public UsbAnswer OutTransaction(byte deviceAddress, int number, int toggle, byte[] data)
        {
            UsbAnswer answer;
            lock(sync)
            {
                answer = Receive(deviceAddress, number, toggle, data);
            }
            UpdateInterrupts();
            return answer;
        }

        // The answer ACK comes with data: the computer has received and acknowledged it
        public UsbAnswer InTransaction(byte deviceAddress, int number, out int toggle, out byte[] data)
        {
            UsbAnswer answer;
            lock(sync)
            {
                answer = Send(deviceAddress, number, out toggle, out data);
            }
            UpdateInterrupts();
            return answer;
        }

        // For the monitor: data in hex

        public string Setup(byte deviceAddress, int number, string data)
        {
            return Name(SetupTransaction(deviceAddress, number, FromHex(data)));
        }

        public string Out(byte deviceAddress, int number, int toggle, string data)
        {
            return Name(OutTransaction(deviceAddress, number, toggle, FromHex(data)));
        }

        public string In(byte deviceAddress, int number)
        {
            var answer = InTransaction(deviceAddress, number, out var toggle, out var data);
            return answer == UsbAnswer.Ack ? string.Join(" ", new[] { $"DATA{toggle}" }.Concat(data.Select(x => x.ToString("X2")))) : Name(answer);
        }

        // For the computer's model, too
        public void Error(string message, params object[] arguments)
        {
            Errors++;
            LastError = string.Format(message, arguments);
            this.Log(LogLevel.Warning, "{0}", LastError);
        }

        // The pull-up is on, whether something is plugged in or not
        public event Action<bool> AttachedChanged;

        // Endpoint, and true for IN: a transaction that got a NAK would get another answer now
        public event Action<int, bool> BankReady;

        public bool Attached => (controlA & (Enable | HostMode)) == Enable && (controlB & Detach) == 0;

        public bool Plugged { get; private set; }

        public uint Errors { get; private set; }

        public string LastError { get; private set; } = "";

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        public long Size => 0x400;

        private UsbAnswer Receive(byte deviceAddress, int number, int toggle, byte[] data)
        {
            if(!TryGetEndpoint("OUT", deviceAddress, number, out var endpoint) || !IsUsable(endpoint.TypeOut))
            {
                return UsbAnswer.None;
            }
            if((endpoint.Status & StallRequest0) != 0)
            {
                endpoint.Flags |= Stall0;
                return UsbAnswer.Stall;
            }
            if(toggle != ((endpoint.Status & ToggleOut) != 0 ? 1 : 0))
            {
                Error("Endpoint {0} OUT: the toggle is {1}, but expected is {2}: packet dropped", number, toggle, 1 - toggle);
                return UsbAnswer.Ack;
            }
            if((endpoint.Status & Bank0Ready) != 0 || (controlB & GlobalNak) != 0)
            {
                endpoint.Flags |= TransferFail0;
                sysbus.WriteByte(Descriptor(number, 0) + StatusBank, (byte)(sysbus.ReadByte(Descriptor(number, 0) + StatusBank) | ErrorFlow));
                return UsbAnswer.Nak;
            }

            GetCounts(number, 0, out var count, out var expected, out var size, out _);
            var isMultiple = expected != 0;
            if(!isMultiple && count != 0 && data.Length != 0)
            {
                Error("Endpoint {0} OUT: BYTE_COUNT was not 0 when the bank was released", number);
            }
            if(!isMultiple)
            {
                count = 0;
            }
            if(!TryStore(number, count, data, out var stored))
            {
                return UsbAnswer.None;
            }
            count += stored;
            SetCounts(number, 0, count, null);
            endpoint.Status ^= ToggleOut;
            if(!isMultiple || stored < size || count >= expected)
            {
                endpoint.Status |= Bank0Ready;
                endpoint.Flags |= TransferComplete0;
            }
            return UsbAnswer.Ack;
        }

        private UsbAnswer Send(byte deviceAddress, int number, out int toggle, out byte[] data)
        {
            toggle = 0;
            data = new byte[0];
            if(!TryGetEndpoint("IN", deviceAddress, number, out var endpoint) || !IsUsable(endpoint.TypeIn))
            {
                return UsbAnswer.None;
            }
            if((endpoint.Status & StallRequest1) != 0)
            {
                endpoint.Flags |= Stall1;
                return UsbAnswer.Stall;
            }
            if((endpoint.Status & Bank1Ready) == 0 || (controlB & GlobalNak) != 0)
            {
                endpoint.Flags |= TransferFail1;
                return UsbAnswer.Nak;
            }

            GetCounts(number, 1, out var count, out var sent, out var size, out var hasEmptyPacket);
            // An empty packet goes out whatever the field says: the Arduino core does not clear it for the status stage
            if(!endpoint.Sending && sent != 0 && count != 0)
            {
                Error("Endpoint {0} IN: MULTI_PACKET_SIZE was {1}, not 0, at the start of a transfer", number, sent);
            }
            var left = count > sent ? count - sent : 0;
            var length = Math.Min(left, size);
            if(length != 0)
            {
                var buffer = sysbus.ReadDoubleWord(Descriptor(number, 1));
                if(!IsBufferValid(number, "IN", buffer, sent + length))
                {
                    return UsbAnswer.None;
                }
                data = sysbus.ReadBytes(buffer + sent, (int)length);
            }
            toggle = (endpoint.Status & ToggleIn) != 0 ? 1 : 0;
            endpoint.Status ^= ToggleIn;
            var isLast = length < size || (left == size && !hasEmptyPacket);
            // See above: a transfer of one packet leaves MULTI_PACKET_SIZE alone
            if(endpoint.Sending || !isLast)
            {
                SetCounts(number, 1, count, sent + length);
            }
            endpoint.Sending = !isLast;
            if(isLast)
            {
                endpoint.Status &= ~Bank1Ready;
                endpoint.Flags |= TransferComplete1;
            }
            return UsbAnswer.Ack;
        }

        private bool TryGetEndpoint(string token, byte deviceAddress, int number, out Endpoint endpoint)
        {
            endpoint = null;
            if(!running)
            {
                return false;
            }
            var own = (address & AddressEnable) != 0 ? address & 0x7F : 0;
            if(deviceAddress != own)
            {
                Error("{0} on endpoint {1} for address {2}, but the device's address is {3}", token, number, deviceAddress, own);
                return false;
            }
            if(number < 0 || number >= NumberOfEndpoints)
            {
                return false;
            }
            endpoint = endpoints[number];
            return true;
        }

        private static bool IsUsable(uint type)
        {
            return type == TypeControl || type == TypeBulk || type == TypeInterrupt;
        }

        // Into bank 0, with as much of the CRC as there is room for in the packet
        private bool TryStore(int number, uint position, byte[] data, out uint stored)
        {
            GetCounts(number, 0, out _, out _, out var size, out _);
            stored = Math.Min((uint)data.Length, size);
            var buffer = sysbus.ReadDoubleWord(Descriptor(number, 0));
            if(!IsBufferValid(number, "OUT", buffer, position + size))
            {
                return false;
            }
            if(stored < data.Length)
            {
                this.Log(LogLevel.Warning, "Endpoint {0} OUT: a packet of {1} bytes, but the endpoint takes {2}", number, data.Length, size);
            }
            var crc = Crc(data);
            var written = data.Concat(new[] { (byte)crc, (byte)(crc >> 8) }).Take((int)Math.Min(size, stored + 2)).ToArray();
            sysbus.WriteBytes(written, buffer + position);
            return true;
        }

        private bool IsBufferValid(int number, string direction, uint buffer, uint length)
        {
            if((buffer & 3) != 0)
            {
                Error("Endpoint {0} {1}: buffer 0x{2:X} is not aligned to 4 bytes", number, direction, buffer);
                return false;
            }
            if(sysbus.FindMemory(buffer) == null || sysbus.FindMemory(buffer + Math.Max(length, 1) - 1) == null)
            {
                Error("Endpoint {0} {1}: buffer 0x{2:X} is not in RAM", number, direction, buffer);
                return false;
            }
            return true;
        }

        private static ushort Crc(byte[] data)
        {
            var crc = 0xFFFFu;
            foreach(var value in data)
            {
                crc ^= value;
                for(var i = 0; i < 8; i++)
                {
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1;
                }
            }
            return (ushort)~crc;
        }

        private ulong Descriptor(int number, int bank)
        {
            return descriptors + (ulong)(number * 0x20 + bank * 0x10);
        }

        private void GetCounts(int number, int bank, out uint count, out uint multiple, out uint size, out bool hasEmptyPacket)
        {
            var value = sysbus.ReadDoubleWord(Descriptor(number, bank) + PacketSize);
            count = value & 0x3FFF;
            multiple = (value >> 14) & 0x3FFF;
            var code = (value >> 28) & 0x7;
            size = code == 7 ? 1023 : 8u << (int)code;
            hasEmptyPacket = (value & 0x80000000) != 0;
        }

        private void SetCounts(int number, int bank, uint count, uint? multiple)
        {
            var position = Descriptor(number, bank) + PacketSize;
            var value = (sysbus.ReadDoubleWord(position) & ~0x3FFFu) | (count & 0x3FFF);
            if(multiple.HasValue)
            {
                value = (value & ~(0x3FFFu << 14)) | ((multiple.Value & 0x3FFF) << 14);
            }
            sysbus.WriteDoubleWord(position, value);
        }

        private uint Read(long offset, int width)
        {
            var result = 0u;
            if(offset < 0x1E && offset + width > 0x10)
            {
                UpdateFrame();
            }
            lock(sync)
            {
                for(var i = 0; i < width; i++)
                {
                    result |= (uint)ReadRegisterByte(offset + i) << (8 * i);
                }
            }
            return result;
        }

        private byte ReadRegisterByte(long offset)
        {
            if(offset >= EndpointsStart && offset < EndpointsStart + NumberOfEndpoints * EndpointLength)
            {
                var endpoint = endpoints[(offset - EndpointsStart) / EndpointLength];
                switch((offset - EndpointsStart) % EndpointLength)
                {
                    case 0x0:
                        return (byte)endpoint.Configuration;
                    case 0x6:
                        return (byte)endpoint.Status;
                    case 0x7:
                        return (byte)endpoint.Flags;
                    case 0x8: // EPINTENCLR
                    case 0x9: // EPINTENSET
                        return (byte)endpoint.Enabled;
                    default:
                        // EPSTATUSCLR and EPSTATUSSET can only be written. The Arduino core changes them with
                        // read-modify-write, so they have to read as 0
                        return 0;
                }
            }
            switch(offset)
            {
                case 0x00:
                    return (byte)controlA;
                case 0x03:
                    return (byte)qualityOfService;
                case 0x08:
                case 0x09:
                    return Part(controlB, offset - 0x08);
                case 0x0A:
                    return (byte)address;
                case 0x0C: // STATUS: full speed, line state J
                    return 0x40;
                case 0x0D: // FSMSTATUS: OFF, SUSPEND, ON
                    return (byte)(!Attached ? 0x01 : suspended ? 0x04 : 0x02);
                case 0x10: // FNUM
                case 0x11:
                    return Part(seenFrame << 3, offset - 0x10);
                case 0x14: // INTENCLR
                case 0x15:
                    return Part(interruptEnable, offset - 0x14);
                case 0x18: // INTENSET
                case 0x19:
                    return Part(interruptEnable, offset - 0x18);
                case 0x1C:
                case 0x1D:
                    return Part(interruptFlag, offset - 0x1C);
                case 0x20:
                    return (byte)Enumerable.Range(0, NumberOfEndpoints).Sum(i => endpoints[i].Pending != 0 ? 1 << i : 0);
                case 0x24:
                case 0x25:
                case 0x26:
                case 0x27:
                    return Part(descriptors, offset - 0x24);
                case 0x28:
                case 0x29:
                    return Part(padCalibration, offset - 0x28);
                default:
                    // SYNCBUSY and reserved bytes
                    return 0;
            }
        }

        private void Write(long offset, uint value, int width)
        {
            var ready = new List<Tuple<int, bool>>();
            if(offset < 0x1E && offset + width > 0x1C)
            {
                UpdateFrame();
            }
            lock(sync)
            {
                for(var i = 0; i < width; i++)
                {
                    var part = (byte)(value >> (8 * i));
                    if(offset + i == 0 && (part & SoftwareReset) != 0)
                    {
                        ready = null;
                        break;
                    }
                    WriteRegisterByte(offset + i, part, ready);
                }
            }
            if(ready == null)
            {
                Reset();
                return;
            }
            if(offset < 0x0A)
            {
                UpdateAttachment();
            }
            if(offset >= 0x14 && offset < 0x1E)
            {
                ScheduleStartOfFrame();
            }
            UpdateInterrupts();
            foreach(var bank in ready)
            {
                this.Log(LogLevel.Debug, "Endpoint {0} {1}: ready", bank.Item1, bank.Item2 ? "IN" : "OUT");
                BankReady?.Invoke(bank.Item1, bank.Item2);
            }
        }

        private void WriteRegisterByte(long offset, byte value, List<Tuple<int, bool>> ready)
        {
            if(offset >= EndpointsStart && offset < EndpointsStart + NumberOfEndpoints * EndpointLength)
            {
                var number = (int)((offset - EndpointsStart) / EndpointLength);
                WriteEndpoint(number, endpoints[number], (offset - EndpointsStart) % EndpointLength, value, ready);
                return;
            }
            switch(offset)
            {
                case 0x00:
                    controlA = value & (Enable | RunInStandby | HostMode);
                    WarnIf((value & HostMode) != 0, "host mode");
                    break;
                case 0x03:
                    qualityOfService = value & 0x0Fu;
                    break;
                case 0x08:
                    WarnIf((value & 0x02) != 0, "remote wake-up (CTRLB.UPRSM)");
                    WarnIf((value & 0x0C) != 0, "low speed (CTRLB.SPDCONF)");
                    WarnIf((value & 0x10) != 0, "CTRLB.NREPLY");
                    controlB = Merge(controlB, (byte)(value & 0x0D), 0);
                    break;
                case 0x09:
                    WarnIf((value & 0x0C) != 0, "link power management (CTRLB.LPMHDSK)");
                    controlB = Merge(controlB, (byte)(value & 0x0E), 1);
                    if((value & 0x02) == 0)
                    {
                        AddAllReady(ready);
                    }
                    break;
                case 0x0A:
                    address = value;
                    break;
                case 0x14:
                case 0x15:
                    interruptEnable &= ~((uint)value << (int)(8 * (offset - 0x14)));
                    break;
                case 0x18:
                case 0x19:
                    interruptEnable |= ((uint)value << (int)(8 * (offset - 0x18))) & AllInterrupts;
                    break;
                case 0x1C:
                case 0x1D:
                    interruptFlag &= ~((uint)value << (int)(8 * (offset - 0x1C)));
                    break;
                case 0x24:
                case 0x25:
                case 0x26:
                case 0x27:
                    descriptors = Merge(descriptors, value, offset - 0x24) & ~3u;
                    break;
                case 0x28:
                case 0x29:
                    padCalibration = Merge(padCalibration, value, offset - 0x28);
                    break;
            }
        }

        private void WriteEndpoint(int number, Endpoint endpoint, long offset, byte value, List<Tuple<int, bool>> ready)
        {
            switch(offset)
            {
                case 0x0:
                    endpoint.Configuration = value & 0x77u;
                    WarnIf(endpoint.TypeOut == TypeIsochronous || endpoint.TypeIn == TypeIsochronous, "isochronous endpoints");
                    WarnIf(endpoint.TypeOut >= TypeDualBank || endpoint.TypeIn >= TypeDualBank, "two banks for one direction");
                    if(endpoint.Configuration == 0)
                    {
                        endpoint.ClearWhenOff();
                    }
                    break;
                case 0x4:
                    endpoint.Status &= ~(uint)value;
                    if((value & Bank1Ready) != 0)
                    {
                        endpoint.Sending = false;
                    }
                    if((value & Bank0Ready) != 0)
                    {
                        ready.Add(Tuple.Create(number, false));
                    }
                    break;
                case 0x5:
                    endpoint.Status |= value & AllStatus;
                    if((value & (Bank1Ready | StallRequest1)) != 0)
                    {
                        ready.Add(Tuple.Create(number, true));
                    }
                    if((value & StallRequest0) != 0)
                    {
                        ready.Add(Tuple.Create(number, false));
                    }
                    break;
                case 0x7:
                    endpoint.Flags &= ~(uint)value;
                    break;
                case 0x8:
                    endpoint.Enabled &= ~(uint)value;
                    break;
                case 0x9:
                    if(value != 0 && endpoint.Configuration == 0)
                    {
                        // The register is cleared while the endpoint is off (38.8.3.7 of an older datasheet, 38.6.2.2)
                        Error("Endpoint {0}: write to EPINTENSET has no effect, the endpoint is off", number);
                        break;
                    }
                    endpoint.Enabled |= value & AllEndpointInterrupts;
                    break;
            }
        }

        private void AddAllReady(List<Tuple<int, bool>> ready)
        {
            for(var i = 0; i < NumberOfEndpoints; i++)
            {
                if(endpoints[i].Configuration != 0)
                {
                    ready.Add(Tuple.Create(i, false));
                    ready.Add(Tuple.Create(i, true));
                }
            }
        }

        // After a change of the cable, ENABLE or DETACH
        private void UpdateAttachment()
        {
            var isAttached = Attached;
            var hasChanged = false;
            lock(sync)
            {
                hasChanged = isAttached != wasAttached;
                wasAttached = isAttached;
                if(!isAttached || !Plugged)
                {
                    running = false;
                    frames.Enabled = false;
                    startOfFrame.Enabled = false;
                }
                if(!isAttached)
                {
                    suspended = false;
                    idle.Enabled = false;
                }
                else if(!running && !suspended && !idle.Enabled)
                {
                    Start(idle, SuspendAfter);
                }
            }
            if(hasChanged)
            {
                this.Log(LogLevel.Debug, isAttached ? "Attached" : "Detached");
                AttachedChanged?.Invoke(isAttached);
            }
        }

        // Nothing on the bus for 3 ms
        private void Idle()
        {
            lock(sync)
            {
                if(running || !Attached)
                {
                    return;
                }
                suspended = true;
                interruptFlag |= Suspend;
            }
            UpdateInterrupts();
        }

        // Frames are counted by the clock. Only with the interrupt enabled does each one do something
        private void UpdateFrame()
        {
            if(!running)
            {
                return;
            }
            SyncTime();
            lock(sync)
            {
                var frame = (uint)(frames.Value / FrameLength);
                if(frame != seenFrame)
                {
                    seenFrame = frame;
                    interruptFlag |= Sof;
                }
            }
        }

        private void ScheduleStartOfFrame()
        {
            if(!running || (interruptEnable & Sof) == 0)
            {
                startOfFrame.Enabled = false;
                return;
            }
            if(!startOfFrame.Enabled)
            {
                SyncTime();
                Start(startOfFrame, FrameLength - frames.Value % FrameLength);
            }
        }

        private void StartOfFrame()
        {
            lock(sync)
            {
                if(!running)
                {
                    return;
                }
                // The timers may be one tick apart
                seenFrame = (uint)((frames.Value + FrameLength / 2) / FrameLength % NumberOfFrames);
                interruptFlag |= Sof;
                Start(startOfFrame, FrameLength + FrameLength / 2 - (frames.Value + FrameLength / 2) % FrameLength);
            }
            UpdateInterrupts();
        }

        private void UpdateInterrupts()
        {
            uint device, banks;
            lock(sync)
            {
                device = interruptFlag & interruptEnable;
                banks = endpoints.Aggregate(0u, (pending, endpoint) => pending | endpoint.Pending);
            }
            Connections[0].Set((device & ~Sof) != 0 || (banks & ~(TransferComplete0 | TransferComplete1)) != 0);
            Connections[1].Set((device & Sof) != 0);
            Connections[2].Set((banks & TransferComplete0) != 0);
            Connections[3].Set((banks & TransferComplete1) != 0);
        }

        // Timers otherwise start at the last synchronization point, which can be before the current instruction
        private void SyncTime()
        {
            if(sysbus.TryGetCurrentCPU(out var cpu))
            {
                cpu.SyncTime();
            }
        }

        private LimitTimer OneShot(string name, Action action)
        {
            var timer = new LimitTimer(machine.ClockSource, Microseconds, this, name, direction: Direction.Ascending, enabled: false,
                workMode: WorkMode.OneShot, eventEnabled: true);
            timer.LimitReached += action;
            return timer;
        }

        private static void Start(LimitTimer timer, ulong microseconds)
        {
            timer.Enabled = false;
            timer.Limit = Math.Max(1, microseconds);
            timer.Value = 0;
            timer.Enabled = true;
        }

        private void WarnIf(bool condition, string what)
        {
            if(condition && reported.Add(what))
            {
                this.Log(LogLevel.Warning, "Not modelled: {0}", what);
            }
        }

        private static byte[] FromHex(string text)
        {
            return text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).SelectMany(Convert.FromHexString).ToArray();
        }

        private static string Name(UsbAnswer answer)
        {
            return answer == UsbAnswer.None ? "none" : answer.ToString().ToUpperInvariant();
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

        private uint controlA;
        private uint controlB;
        private uint qualityOfService;
        private uint address;
        private uint interruptEnable;
        private uint interruptFlag;
        private uint descriptors;
        private uint padCalibration;
        // The computer has reset the bus and sends frames
        private bool running;
        private bool suspended;
        private bool wasAttached;
        // FNUM
        private uint seenFrame;

        private readonly IMachine machine;
        private readonly IBusController sysbus;
        private readonly Endpoint[] endpoints;
        // Microseconds since the bus reset
        private readonly LimitTimer frames;
        private readonly LimitTimer startOfFrame;
        private readonly LimitTimer idle;
        private readonly HashSet<string> reported = new HashSet<string>();
        private readonly object sync = new object();

        private const int NumberOfEndpoints = 8;
        private const long EndpointsStart = 0x100;
        private const long EndpointLength = 0x20;
        private const ulong Microseconds = 1000000;
        private const ulong FrameLength = 1000;
        private const ulong NumberOfFrames = 2048;
        private const ulong SuspendAfter = 3000;

        // CTRLA
        private const uint SoftwareReset = 1u << 0;
        private const uint Enable = 1u << 1;
        private const uint RunInStandby = 1u << 2;
        private const uint HostMode = 1u << 7;
        // CTRLB
        private const uint Detach = 1u << 0;
        private const uint GlobalNak = 1u << 9;
        // DADD
        private const uint AddressEnable = 1u << 7;
        // INTFLAG
        private const uint Suspend = 1u << 0;
        private const uint Sof = 1u << 2;
        private const uint EndOfReset = 1u << 3;
        private const uint WakeUp = 1u << 4;
        private const uint AllInterrupts = 0x3FD;
        // EPCFG
        private const uint TypeControl = 1;
        private const uint TypeIsochronous = 2;
        private const uint TypeBulk = 3;
        private const uint TypeInterrupt = 4;
        private const uint TypeDualBank = 5;
        // EPSTATUS
        private const uint ToggleOut = 1u << 0;
        private const uint ToggleIn = 1u << 1;
        private const uint CurrentBank = 1u << 2;
        private const uint StallRequest0 = 1u << 4;
        private const uint StallRequest1 = 1u << 5;
        private const uint Bank0Ready = 1u << 6;
        private const uint Bank1Ready = 1u << 7;
        private const uint AllStatus = 0xF7;
        // EPINTFLAG
        private const uint TransferComplete0 = 1u << 0;
        private const uint TransferComplete1 = 1u << 1;
        private const uint TransferFail0 = 1u << 2;
        private const uint TransferFail1 = 1u << 3;
        private const uint ReceivedSetup = 1u << 4;
        private const uint Stall0 = 1u << 5;
        private const uint Stall1 = 1u << 6;
        private const uint AllEndpointInterrupts = 0x7F;
        // Descriptor of a bank: ADDR at 0, PCKSIZE, STATUS_BK
        private const ulong PacketSize = 0x4;
        private const ulong StatusBank = 0xA;
        private const byte ErrorFlow = 0x2;

        private class Endpoint
        {
            public void Reset()
            {
                Configuration = 0;
                Status = 0;
                Flags = 0;
                Enabled = 0;
                Sending = false;
            }

            // By a bus reset, and when both directions are off (38.6.2.2, 38.6.2.4). The toggles and the ready bits are not in these lists
            public void ClearWhenOff()
            {
                Status &= ~(StallRequest0 | StallRequest1);
                Flags = 0;
                Enabled = 0;
            }

            public uint TypeOut => Configuration & 0x7;

            public uint TypeIn => (Configuration >> 4) & 0x7;

            public uint Pending => Flags & Enabled;

            public uint Configuration;
            public uint Status;
            public uint Flags;
            public uint Enabled;
            // Between two packets of one IN transfer
            public bool Sending;
        }
    }

    public enum UsbAnswer
    {
        None,
        Ack,
        Nak,
        Stall,
    }
}
