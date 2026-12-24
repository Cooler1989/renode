using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

using Antmicro.Migrant;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Network;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Network
{
    // The Pico W's Wi-Fi chip, as its driver sees it: the gSPI bus on GP24 (data), GP25 (select) and GP29 (clock), its power switch on
    // GP23, and the behaviour of Broadcom's firmware in it. Written from the driver `cyw43` 0.7.0 (runner.rs, control.rs, structs.rs)
    // and not compared with the chip.
    //
    // There is no radio, and the firmware that the driver loads is only checked for being there, not run. An access point is an entry in
    // a list: joining compares name and password, and gives the driver the events of a success or a failure. Once it has joined, plain
    // Ethernet frames go to and come from whatever this network interface is connected to, normally a switch.
    //
    // Not modelled: Bluetooth, access point mode, scans (they find nothing), power saving, and any time a radio would take apart from
    // the constants below.
    public class CYW43439 : IPeripheral, IMACInterface, IDisposable
    {
        public CYW43439(IMachine machine, RP2040_GPIO gpio, string macAddress = "28:CD:C1:00:00:01", int powerPin = 23, int dataPin = 24,
            int selectPin = 25, int clockPin = 29)
        {
            this.machine = machine;
            this.gpio = gpio;
            this.dataPin = dataPin;
            power = 1u << powerPin;
            data = 1u << dataPin;
            select = 1u << selectPin;
            clock = 1u << clockPin;
            MAC = new MACAddress(ulong.Parse(macAddress.Replace(":", ""), System.Globalization.NumberStyles.HexNumber));
            LED = new GPIO();
            time = new LimitTimer(machine.ClockSource, 1000000, this, "time", direction: Direction.Ascending, enabled: true);
            next = new LimitTimer(machine.ClockSource, 1000000, this, "next", limit: uint.MaxValue, direction: Direction.Ascending,
                enabled: false, workMode: WorkMode.OneShot, eventEnabled: true);
            next.LimitReached += RunDue;
            gpio.Changed += OnPinsChanged;
            SwitchOff();
        }

        // The RP2040 was reset. That reaches the chip through its power switch, which goes off with the pin.
        public void Reset()
        {
            SwitchOff();
        }

        public MACAddress MAC { get; set; }

        // GPIO 0 of the chip
        public GPIO LED { get; }

        [field: Transient]
        public event Action<EthernetFrame> FrameReady;

        // A network in range. An empty password means an open one. Known ones are replaced.
        public void AddAccessPoint(string name, string password = "", int rssi = -50)
        {
            networks[name] = new AccessPoint { Name = name, Password = password, Rssi = rssi };
        }

        public void RemoveAccessPoint(string name)
        {
            networks.Remove(name);
            if(joined?.Name == name)
            {
                LoseLink();
            }
        }

        // Every network the driver asks for is there, with the right password
        public bool AcceptAll { get; set; }

        // False: no network can be received. A connection is lost at once.
        public bool InRange
        {
            get => inRange;
            set
            {
                inRange = value;
                if(!value && joined != null)
                {
                    LoseLink();
                }
            }
        }

        // The firmware in the chip stops: no answers, no events, no frames. Only switching the power off ends it.
        public bool Hung { get; set; }

        // Signal strength in dBm; 0: that of the access point
        public int Rssi { get; set; }

        public bool IsRunning => running;

        public string JoinedNetwork => joined?.Name ?? "";

        public ulong FramesSent { get; private set; }

        public ulong FramesReceived { get; private set; }

        public ulong FramesDropped { get; private set; }

        // Times the power was switched on
        public ulong PowerCycles { get; private set; }

        // Record all frames in both directions, for Wireshark or tcpdump
        public void CaptureTo(string path)
        {
            capture?.Dispose();
            capture = new BinaryWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite));
            capture.Write(0xA1B2C3D4);
            capture.Write(0x00040002);
            capture.Write(0UL);
            capture.Write(65535);
            capture.Write(1); // Ethernet
            capture.Flush();
        }

        public void Dispose()
        {
            capture?.Dispose();
            capture = null;
        }

        // From the network
        public void ReceiveFrame(EthernetFrame frame)
        {
            frame.StripCRC();
            var bytes = frame.Bytes;
            var forUs = (bytes[0] & 1) != 0 ? IsWantedGroup(bytes) : bytes.Take(6).SequenceEqual(MAC.Bytes);
            // The chip never hands the station its own broadcasts back
            if(joined == null || Hung || !forUs || bytes.Skip(6).Take(6).SequenceEqual(MAC.Bytes))
            {
                return;
            }
            if(bytes.Length > 1514 || toHost.Count >= MaxQueued)
            {
                FramesDropped++;
                this.Log(LogLevel.Debug, "Frame of {0} bytes dropped, {1} are waiting", bytes.Length, toHost.Count);
                return;
            }
            FramesReceived++;
            Record(bytes);
            Queue(DataChannel, new byte[] { 0x20, 0, 0, 0 }.Concat(bytes).ToArray());
        }

        // ---- Pins and bus

        private void OnPinsChanged(uint pins)
        {
            if((pins & power) != 0)
            {
                if((gpio.Levels & power) != 0)
                {
                    SwitchOn();
                }
                else
                {
                    SwitchOff();
                }
            }
            if(!powered)
            {
                return;
            }
            if((pins & select) != 0)
            {
                selected = (gpio.Levels & select) == 0;
                bits = 0;
                shift = 0;
                command = null;
                answer = null;
                DriveData();
            }
            if((pins & clock) == 0 || !selected)
            {
                return;
            }
            if((gpio.Levels & clock) != 0)
            {
                if(answer == null)
                {
                    shift = (shift << 1) | ((gpio.Levels & data) != 0 ? 1u : 0);
                    if(++bits == 32)
                    {
                        bits = 0;
                        TakeWord(shift);
                    }
                }
            }
            else if(answer != null)
            {
                // The next bit after each falling edge, highest first
                var word = answerPosition / 32;
                var level = word < answer.Length && ((answer[word] >> (31 - answerPosition % 32)) & 1) != 0;
                answerPosition++;
                gpio.SetExternal(dataPin, level);
            }
        }

        // While the chip is not selected, the data line tells the host that something is waiting
        private void DriveData()
        {
            gpio.SetExternal(dataPin, !powered ? (bool?)null : selected ? null : (Interrupts & interruptEnable) != 0);
        }

        private void TakeWord(uint word)
        {
            word = wideWords ? word : Swap(word);
            if(command == null)
            {
                command = word;
                writing = (word >> 31) != 0;
                function = (word >> 28) & 3;
                address = (word >> 11) & 0x1FFFF;
                length = (int)(word & 0x7FF);
                received.Clear();
                if(!writing)
                {
                    Answer(Read());
                }
                else if(length == 0)
                {
                    Answer(null);
                }
                return;
            }
            received.AddRange(BitConverter.GetBytes(word));
            if(received.Count >= length)
            {
                received.RemoveRange(length, received.Count - length);
                Write();
                Answer(null);
            }
        }

        // After the data, or in place of it, the chip sends its status
        private void Answer(byte[] bytes)
        {
            var words = new List<uint>();
            if(bytes != null)
            {
                if(function == Backplane)
                {
                    words.Add(0); // Response delay: 4 bytes, as the driver sets it
                }
                for(var i = 0; i < bytes.Length; i += 4)
                {
                    uint word = 0;
                    for(var j = 0; j < 4 && i + j < bytes.Length; j++)
                    {
                        word |= (uint)bytes[i + j] << (8 * j);
                    }
                    words.Add(word);
                }
            }
            words.Add((busControl >> 16 & 1) != 0 ? Status : 0);
            answer = wideWords ? words.ToArray() : words.Select(Swap).ToArray();
            answerPosition = 0;
            // The answer to the command that switches the word length still comes in the old one
            wideWords = (busControl & 1) != 0;
        }

        private static uint Swap(uint word)
        {
            return (word << 16) | (word >> 16);
        }

        private byte[] Read()
        {
            switch(function)
            {
            case Bus:
                return Enumerable.Range((int)address, length).Select(ReadBus).ToArray();
            case Backplane:
                if(address >= 0x10000)
                {
                    return Enumerable.Range((int)address, length).Select(x => ReadBridge((uint)x)).ToArray();
                }
                return Enumerable.Range(0, length).Select(x => ReadChip(window + (address & 0x7FFF) + (uint)x)).ToArray();
            case Wlan:
            {
                if(toHost.Count == 0)
                {
                    pendingErrors |= 1; // Data unavailable
                    return new byte[length];
                }
                var frame = toHost.Dequeue();
                Array.Resize(ref frame, length);
                return frame;
            }
            default:
                this.Log(LogLevel.Warning, "Bluetooth is not modelled");
                return new byte[length];
            }
        }

        private void Write()
        {
            switch(function)
            {
            case Bus:
                for(var i = 0; i < length; i++)
                {
                    WriteBus((int)address + i, received[i]);
                }
                break;
            case Backplane:
                for(var i = 0; i < length; i++)
                {
                    if(address >= 0x10000)
                    {
                        WriteBridge(address + (uint)i, received[i]);
                    }
                    else
                    {
                        WriteChip(window + (address & 0x7FFF) + (uint)i, received[i]);
                    }
                }
                break;
            case Wlan:
                TakeFrame(received.ToArray());
                break;
            default:
                this.Log(LogLevel.Warning, "Bluetooth is not modelled");
                break;
            }
        }

        private byte ReadBus(int register)
        {
            uint value;
            switch(register & ~3)
            {
            case 0x00:
                value = busControl;
                break;
            case 0x04:
                value = Interrupts | (interruptEnable << 16);
                break;
            case 0x08:
                value = Status;
                break;
            case 0x14:
                value = 0xFEEDBEAD;
                break;
            case 0x18:
                value = scratch;
                break;
            case 0x1C:
                value = responseDelays;
                break;
            default:
                this.Log(LogLevel.Debug, "Bus register 0x{0:X} is not modelled", register);
                value = 0;
                break;
            }
            return (byte)(value >> (8 * (register & 3)));
        }

        private void WriteBus(int register, byte value)
        {
            var lane = 8 * (register & 3);
            uint Merge(uint old) => (old & ~(0xFFu << lane)) | ((uint)value << lane);
            switch(register & ~3)
            {
            case 0x00:
                busControl = Merge(busControl);
                break;
            case 0x04:
                if(lane < 16)
                {
                    pendingErrors &= ~((uint)value << lane);
                }
                else
                {
                    interruptEnable = Merge(interruptEnable << 16) >> 16;
                }
                break;
            case 0x18:
                scratch = Merge(scratch);
                break;
            case 0x1C:
                responseDelays = Merge(responseDelays);
                break;
            default:
                this.Log(LogLevel.Debug, "Bus register 0x{0:X} is not modelled", register);
                break;
            }
        }

        // Registers of the bridge between the bus and the chip's inside
        private byte ReadBridge(uint register)
        {
            if(register == ClockControl)
            {
                // Low-power clock available at once, the fast one when the firmware runs
                return (byte)((bridge[register - 0x10000] & 0x3F) | 0x40 | (running ? 0x80 : 0));
            }
            return register < 0x10000 + bridge.Length ? bridge[register - 0x10000] : (byte)0;
        }

        private void WriteBridge(uint register, byte value)
        {
            if(register < 0x10000 + bridge.Length)
            {
                bridge[register - 0x10000] = value;
            }
            window = ((uint)bridge[0xA] << 8 | (uint)bridge[0xB] << 16 | (uint)bridge[0xC] << 24) & ~0x7FFFu;
        }

        // The chip's inside: its RAM, and what the driver touches of the rest
        private byte ReadChip(uint where)
        {
            if(where < ram.Length)
            {
                return ram[where];
            }
            if(where == 0x18000000 || where == 0x18000001)
            {
                return (byte)(43439 >> (int)(8 * (where & 1)));
            }
            return registers.TryGetValue(where, out var value) ? value : (byte)0;
        }

        private void WriteChip(uint where, byte value)
        {
            if(where < ram.Length)
            {
                ram[where] = value;
                return;
            }
            registers[where] = value;
            if(where == WlanCore + 0x408 || where == WlanCore + 0x800)
            {
                var runs = (ReadChip(WlanCore + 0x408) & 3) == 1 && (ReadChip(WlanCore + 0x800) & 1) == 0;
                if(runs && !running)
                {
                    StartFirmware();
                }
                else if(!runs)
                {
                    running = false;
                }
            }
        }

        private uint Interrupts => pendingErrors | (toHost.Count > 0 ? 0x20u : 0);

        private uint Status => (running ? 0x20u : 0) | (toHost.Count > 0 ? 0x100u | (uint)toHost.Peek().Length << 9 : 0);

        private void SwitchOn()
        {
            PowerCycles++;
            powered = true;
            selected = (gpio.Levels & select) == 0;
            // The cores wait in reset for their firmware
            registers[WlanCore + 0x800] = 1;
            DriveData();
        }

        private void SwitchOff()
        {
            powered = false;
            running = false;
            Hung = false;
            wideWords = false;
            selected = false;
            command = null;
            answer = null;
            busControl = 0;
            interruptEnable = 0;
            pendingErrors = 0;
            scratch = 0;
            responseDelays = 0;
            window = 0;
            joined = null;
            joinAttempt++;
            credit = 0;
            sequence = 0;
            Array.Clear(bridge, 0, bridge.Length);
            Array.Clear(ram, 0, ram.Length);
            registers.Clear();
            variables.Clear();
            settings.Clear();
            toHost.Clear();
            due.Clear();
            next.Enabled = false;
            LED.Unset();
            DriveData();
        }

        // ---- Firmware

        private void StartFirmware()
        {
            // At the end of the RAM: the length of the NVRAM settings in words, and its complement
            var token = BitConverter.ToUInt32(ram, ram.Length - 4);
            if((token & 0xFFFF) != (~token >> 16) || (token & 0xFFFF) == 0 || ram.Take(64).All(x => x == 0))
            {
                this.Log(LogLevel.Error, "The Wi-Fi core was started without firmware or NVRAM: it does not run");
                return;
            }
            this.Log(LogLevel.Debug, "The Wi-Fi core runs");
            running = true;
        }

        // From the driver: SDPCM header, then a command or an Ethernet frame
        private void TakeFrame(byte[] frame)
        {
            if(!running || Hung)
            {
                return;
            }
            var size = frame.Length >= 12 ? BitConverter.ToUInt16(frame, 0) : 0;
            if(size < 12 || size > frame.Length || (size ^ BitConverter.ToUInt16(frame, 2)) != 0xFFFF)
            {
                this.Log(LogLevel.Warning, "Frame with a bad header, {0} bytes", frame.Length);
                return;
            }
            sequence = frame[4];
            var body = frame.Skip(frame[7]).Take(size - frame[7]).ToArray();
            switch(frame[5] & 0xF)
            {
            case ControlChannel:
                After(CommandTime, () => RunCommand(body));
                break;
            case DataChannel:
                SendFrame(body);
                break;
            default:
                this.Log(LogLevel.Warning, "Frame on the unknown channel {0}", frame[5] & 0xF);
                break;
            }
            // The driver may only send so many frames until it hears from the chip again
            if((byte)(credit - sequence) < Credits / 2)
            {
                After(CommandTime, () =>
                {
                    if((byte)(credit - sequence) < Credits / 2)
                    {
                        Queue(DataChannel, new byte[0]);
                    }
                });
            }
        }

        private void SendFrame(byte[] body)
        {
            var start = body.Length >= 4 ? 4 + 4 * body[3] : int.MaxValue;
            if(joined == null || body.Length < start + 14)
            {
                FramesDropped++;
                return;
            }
            // Shorter ones are filled up, as on any Ethernet; without checksum
            var bytes = body.Skip(start).ToArray();
            Array.Resize(ref bytes, Math.Max(bytes.Length, 60));
            if(!EthernetFrame.TryCreateEthernetFrame(bytes, false, out var frame))
            {
                FramesDropped++;
                return;
            }
            FramesSent++;
            Record(bytes);
            FrameReady?.Invoke(frame);
        }

        private void Record(byte[] bytes)
        {
            if(capture == null)
            {
                return;
            }
            var now = time.Value;
            capture.Write((uint)(now / 1000000));
            capture.Write((uint)(now % 1000000));
            capture.Write(bytes.Length);
            capture.Write(bytes.Length);
            capture.Write(bytes);
            capture.Flush();
        }

        // A header and the payload, for the driver to fetch
        private void Queue(int channel, byte[] payload)
        {
            credit = (byte)(sequence + 1 + Credits);
            var size = 12 + payload.Length;
            var frame = new byte[size];
            BitConverter.GetBytes((ushort)size).CopyTo(frame, 0);
            BitConverter.GetBytes((ushort)~size).CopyTo(frame, 2);
            frame[4] = toHostSequence++;
            frame[5] = (byte)channel;
            frame[7] = 12;
            frame[9] = credit;
            payload.CopyTo(frame, 12);
            toHost.Enqueue(frame);
            if(!selected)
            {
                DriveData();
            }
        }

        // Command header: command, length, flags (2: set), id, status
        private void RunCommand(byte[] body)
        {
            if(body.Length < 16)
            {
                this.Log(LogLevel.Warning, "Command of {0} bytes is too short", body.Length);
                return;
            }
            var number = BitConverter.ToUInt32(body, 0);
            var isSet = (body[8] & 2) != 0;
            var argument = body.Skip(16).Take((int)BitConverter.ToUInt32(body, 4)).ToArray();
            var result = new byte[argument.Length];
            var status = Success;
            switch(number)
            {
            case GetVariable:
            case SetVariable:
            {
                var end = Array.IndexOf(argument, (byte)0);
                var name = Encoding.ASCII.GetString(argument, 0, end < 0 ? argument.Length : end);
                var value = argument.Skip(name.Length + 1).ToArray();
                status = number == SetVariable ? Set(name, value) : Get(name, result);
                break;
            }
            case SetSsid:
                Join(argument);
                break;
            case Disassociate:
                if(joined != null)
                {
                    LoseLink();
                }
                break;
            case GetRssi:
                Fill(result, BitConverter.GetBytes(joined == null ? 0 : Rssi != 0 ? Rssi : joined.Rssi));
                break;
            case GetBssid:
                Fill(result, AccessPointAddress);
                status = joined == null ? NotAssociated : Success;
                break;
            case SetPassphrase:
                // Length, flags, text
                passphrase = Text(argument, 4);
                break;
            default:
                if(isSet)
                {
                    settings[number] = argument;
                }
                else if(settings.TryGetValue(number, out var stored))
                {
                    Fill(result, stored);
                }
                else
                {
                    this.Log(LogLevel.Warning, "Command {0} is not modelled", number);
                    status = Unsupported;
                }
                break;
            }
            var header = body.Take(16).ToArray();
            BitConverter.GetBytes(isSet ? 0 : result.Length).CopyTo(header, 4);
            BitConverter.GetBytes(status).CopyTo(header, 12);
            Queue(ControlChannel, isSet ? header : header.Concat(result).ToArray());
        }

        private int Set(string name, byte[] value)
        {
            switch(name)
            {
            case "gpioout":
                // Which pins, and their levels
                if((BitConverter.ToUInt32(value, 0) & 1) != 0)
                {
                    LED.Set((BitConverter.ToUInt32(value, 4) & 1) != 0);
                }
                break;
            case "sae_password":
                passphrase = Text(value, 2);
                break;
            case "escan":
                After(ScanTime, () => SendEvent(ScanEvent, Success));
                break;
            default:
                if(!KnownVariables.Contains(name))
                {
                    this.Log(LogLevel.Warning, "Variable {0} is not known: the chip may refuse it", name);
                }
                break;
            }
            variables[name] = value;
            return Success;
        }

        private int Get(string name, byte[] result)
        {
            switch(name)
            {
            case "cur_etheraddr":
                Fill(result, MAC.Bytes);
                return Success;
            case "clmload_status":
                Array.Clear(result, 0, result.Length);
                return variables.ContainsKey("clmload") ? Success : 1;
            default:
                if(variables.TryGetValue(name, out var value))
                {
                    Fill(result, value);
                    return Success;
                }
                if(KnownVariables.Contains(name))
                {
                    return Success;
                }
                this.Log(LogLevel.Warning, "Variable {0} is not modelled", name);
                return Unsupported;
            }
        }

        private void Join(byte[] argument)
        {
            var name = Text(argument, 4, (int)BitConverter.ToUInt32(argument, 0));
            var secure = settings.TryGetValue(SetSecurity, out var security) && BitConverter.ToUInt32(security, 0) != 0;
            joined = null;
            var attempt = ++joinAttempt;

            void Step(uint delay, Action action)
            {
                After(delay, () =>
                {
                    if(attempt == joinAttempt)
                    {
                        action();
                    }
                });
            }

            Step(ScanTime, () =>
            {
                if(AcceptAll && !networks.ContainsKey(name))
                {
                    AddAccessPoint(name, secure ? passphrase : "");
                }
                if(!inRange || !networks.TryGetValue(name, out var network))
                {
                    this.Log(LogLevel.Info, "Network \"{0}\" not found", name);
                    SendEvent(SetSsidEvent, NoNetworks);
                    return;
                }
                if(secure != (network.Password != ""))
                {
                    this.Log(LogLevel.Info, "Network \"{0}\" is {1}, the driver wants the opposite", name, secure ? "open" : "secured");
                    SendEvent(SetSsidEvent, Failed);
                    return;
                }
                SendEvent(AuthEvent, Success);
                SendEvent(AssociationEvent, Success);
                SendEvent(LinkEvent, Success, flags: 1);
                SendEvent(JoinEvent, Success);
                if(!secure)
                {
                    joined = network;
                    SendEvent(SetSsidEvent, Success);
                    this.Log(LogLevel.Info, "Joined \"{0}\"", name);
                    return;
                }
                Step(HandshakeTime, () =>
                {
                    if(passphrase != network.Password)
                    {
                        this.Log(LogLevel.Info, "Network \"{0}\": wrong password", name);
                        SendEvent(KeyEvent, 8, reason: 15);
                        return;
                    }
                    joined = network;
                    SendEvent(KeyEvent, Unsolicited);
                    SendEvent(SetSsidEvent, Success);
                    this.Log(LogLevel.Info, "Joined \"{0}\"", name);
                });
            });
        }

        private void LoseLink()
        {
            this.Log(LogLevel.Info, "The link to \"{0}\" is lost", joined.Name);
            joined = null;
            joinAttempt++;
            SendEvent(LinkEvent, Success, reason: 1);
        }

        // As an Ethernet frame of Broadcom's own type; numbers in it are big-endian
        private void SendEvent(uint type, int status, uint reason = 0, ushort flags = 0)
        {
            if(!running || Hung)
            {
                return;
            }
            if(variables.TryGetValue("bsscfg:event_msgs", out var mask) && mask.Length >= 4 + type / 8 + 1
                && ((mask[4 + type / 8] >> (int)(type % 8)) & 1) == 0)
            {
                return;
            }
            var bytes = new List<byte> { 0x20, 0, 0, 0 };
            void Number(uint value, int size)
            {
                for(var i = size - 1; i >= 0; i--)
                {
                    bytes.Add((byte)(value >> (8 * i)));
                }
            }
            bytes.AddRange(MAC.Bytes);
            bytes.AddRange(MAC.Bytes);
            Number(0x886C, 2);
            Number(0x8001, 2);
            Number(58, 2);
            bytes.Add(0);
            bytes.AddRange(new byte[] { 0x00, 0x10, 0x18 });
            Number(1, 2);
            Number(2, 2);
            Number(flags, 2);
            Number(type, 4);
            Number((uint)status, 4);
            Number(reason, 4);
            Number(0, 4);
            Number(0, 4);
            bytes.AddRange(AccessPointAddress);
            bytes.AddRange(Encoding.ASCII.GetBytes("wl0".PadRight(16, '\0')));
            Number(0, 2);
            Queue(EventChannel, bytes.ToArray());
        }

        private bool IsWantedGroup(byte[] frame)
        {
            if(frame.Take(6).All(x => x == 0xFF))
            {
                return true;
            }
            // Count, then the addresses
            if(!variables.TryGetValue("mcast_list", out var list) || list.Length < 4)
            {
                return false;
            }
            var count = (int)BitConverter.ToUInt32(list, 0);
            return Enumerable.Range(0, count).Any(i => list.Skip(4 + 6 * i).Take(6).SequenceEqual(frame.Take(6)));
        }

        private static string Text(byte[] source, int start, int? length = null)
        {
            var size = Math.Min(length ?? BitConverter.ToUInt16(source, 0), source.Length - start);
            return Encoding.UTF8.GetString(source, start, size);
        }

        private static void Fill(byte[] target, byte[] source)
        {
            Array.Copy(source, target, Math.Min(source.Length, target.Length));
        }

        // Later, in microseconds of virtual time. Forgotten when the power goes off.
        private void After(uint microseconds, Action action)
        {
            due.Add(Tuple.Create(time.Value + microseconds, action));
            Plan();
        }

        private void Plan()
        {
            next.Enabled = false;
            if(due.Count == 0)
            {
                return;
            }
            var first = due.Min(x => x.Item1);
            next.Limit = first > time.Value ? first - time.Value : 1;
            next.Value = 0;
            next.Enabled = true;
        }

        private void RunDue()
        {
            var now = time.Value;
            var ready = due.Where(x => x.Item1 <= now).ToList();
            due.RemoveAll(x => x.Item1 <= now);
            foreach(var entry in ready)
            {
                if(running && !Hung)
                {
                    entry.Item2();
                }
            }
            Plan();
        }

        private BinaryWriter capture;
        private bool powered;
        private bool selected;
        private bool running;
        private bool inRange = true;

        private uint shift;
        private int bits;
        private uint? command;
        private bool writing;
        private uint function;
        private uint address;
        private int length;
        private uint[] answer;
        private int answerPosition;

        private bool wideWords;
        private uint busControl;
        private uint interruptEnable;
        private uint pendingErrors;
        private uint scratch;
        private uint responseDelays;
        private uint window;

        private byte sequence;
        private byte toHostSequence;
        private byte credit;
        private string passphrase = "";
        private AccessPoint joined;
        private int joinAttempt;

        private readonly uint power;
        private readonly uint data;
        private readonly uint select;
        private readonly uint clock;
        private readonly int dataPin;
        private readonly IMachine machine;
        private readonly RP2040_GPIO gpio;
        private readonly LimitTimer time;
        private readonly LimitTimer next;
        private readonly byte[] ram = new byte[512 * 1024];
        private readonly byte[] bridge = new byte[0x20];
        private readonly List<byte> received = new List<byte>();
        private readonly Dictionary<uint, byte> registers = new Dictionary<uint, byte>();
        private readonly Dictionary<string, byte[]> variables = new Dictionary<string, byte[]>();
        private readonly Dictionary<uint, byte[]> settings = new Dictionary<uint, byte[]>();
        private readonly Dictionary<string, AccessPoint> networks = new Dictionary<string, AccessPoint>();
        private readonly Queue<byte[]> toHost = new Queue<byte[]>();
        private readonly List<Tuple<ulong, Action>> due = new List<Tuple<ulong, Action>>();

        private const uint Bus = 0;
        private const uint Backplane = 1;
        private const uint Wlan = 2;
        private const uint ClockControl = 0x1000E;
        private const uint WlanCore = 0x18103000;

        private const int ControlChannel = 0;
        private const int EventChannel = 1;
        private const int DataChannel = 2;
        private const byte Credits = 16;
        private const int MaxQueued = 64;

        // Microseconds
        private const uint CommandTime = 100;
        private const uint ScanTime = 500000;
        private const uint HandshakeTime = 200000;

        private const uint GetBssid = 23;
        private const uint SetSsid = 26;
        private const uint Disassociate = 52;
        private const uint GetRssi = 127;
        private const uint SetSecurity = 134;
        private const uint GetVariable = 262;
        private const uint SetVariable = 263;
        private const uint SetPassphrase = 268;

        private const uint SetSsidEvent = 0;
        private const uint JoinEvent = 1;
        private const uint AuthEvent = 3;
        private const uint AssociationEvent = 7;
        private const uint LinkEvent = 16;
        private const uint KeyEvent = 46;
        private const uint ScanEvent = 69;

        private const int Success = 0;
        private const int Failed = 1;
        private const int NoNetworks = 3;
        private const int Unsolicited = 6;
        private const int NotAssociated = -17;
        private const int Unsupported = -23;

        private static readonly byte[] AccessPointAddress = { 0x02, 0x00, 0x00, 0x52, 0x4E, 0x01 };

        private static readonly HashSet<string> KnownVariables = new HashSet<string>
        {
            "clmload", "bus:txglom", "apsta", "country", "ampdu_ba_wsize", "ampdu_mpdu", "bsscfg:event_msgs", "bsscfg:sup_wpa",
            "bsscfg:sup_wpa2_eapver", "bsscfg:sup_wpa_tmo", "mfp", "mcast_list", "pm2_sleep_ret", "bcn_li_bcn", "bcn_li_dtim",
            "assoc_listen",
        };

        private class AccessPoint
        {
            public string Name;
            public string Password;
            public int Rssi;
        }
    }
}
