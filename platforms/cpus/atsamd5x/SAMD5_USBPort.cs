using System;
using System.Collections.Generic;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.USB;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities.Packets;

namespace Antmicro.Renode.Peripherals.USB
{
    // The USB socket of the board, with the host controller of the computer behind it: whole transfers here, the transactions of SAMD5_USB
    // there. It resets the bus when the device attaches, asks for the size of endpoint 0, keeps address and data toggles, divides
    // transfers into packets, and gives each its time on a full-speed bus. A packet that gets a NAK is sent again when the firmware has
    // made the bank ready.
    //
    // Two kinds of computers use it, one at a time:
    //
    // - Renode's own, like USB_UART, by IUSBDevice: `usb_uart Register sysbus.usbPort 0`. They cannot take a failure, so that is logged,
    //   and their callback never called. If the device detaches and comes back, USB_UART does not enumerate it again.
    //
    // - A script, by commands of the monitor. All data is in hex:
    //     Plug, Unplug      the cable
    //     BusReset          as computers do when a device does not answer: all transfers end, and it is asked again from the start
    //     Connected         the device is there, was reset, and can be asked
    //     Resets            how many bus resets there were
    //     Transfer endpoint "setup" "data" length ms
    //                       begins a transfer and returns its number, from 0 on. Endpoint 0 with the 8 bytes of a request; or data
    //                       for an OUT endpoint; or an IN endpoint, 0x81 to 0x87, and how much at most. A short packet ends it
    //     Result number     pending; ok and what came in; stall; silent: no answer at all, for example from an endpoint that is off;
    //                       timeout: only NAK for `ms` of the board's time; gone: no device, or it went away meanwhile
    //   What the requests SET_ADDRESS, SET_CONFIGURATION and CLEAR_FEATURE do to address and toggles is done here, too.
    public class SAMD5_USBPort : IUSBDevice
    {
        public SAMD5_USBPort(IMachine machine, SAMD5_USB usb)
        {
            this.machine = machine;
            this.usb = usb;
            pipes = Enumerable.Range(0, NumberOfEndpoints).Select(i => new Pipe(this, i)).ToArray();
            usb.AttachedChanged += AttachedChanged;
            usb.BankReady += BankReady;
        }

        public void Reset()
        {
            // The device does it: it detaches
        }

        public IUSBConnection ConnectUSB()
        {
            Plug();
            return new Connection(this);
        }

        public void Plug()
        {
            if(isPlugged)
            {
                return;
            }
            isPlugged = true;
            usb.Plug();
            if(usb.Attached)
            {
                Begin();
            }
        }

        public void Unplug()
        {
            isPlugged = false;
            Forget();
            usb.Unplug();
        }

        public void BusReset()
        {
            Forget();
            if(isPlugged && usb.Attached)
            {
                Begin();
            }
        }

        public int Transfer(int endpoint, string setup, string data, int length, int ms)
        {
            var number = 0;
            var transfer = new Job
            {
                Endpoint = endpoint & 0x7F,
                IsIn = (endpoint & 0x80) != 0,
                Setup = setup == "" ? null : Convert.FromHexString(setup),
                ToDevice = Convert.FromHexString(data),
                Length = length,
            };
            if(transfer.Setup != null)
            {
                if(transfer.Setup.Length != 8 || transfer.Endpoint != 0)
                {
                    throw new Antmicro.Renode.Exceptions.RecoverableException("A request has 8 bytes and goes to endpoint 0");
                }
                transfer.Length = transfer.Setup[6] | (transfer.Setup[7] << 8);
            }
            else if(transfer.Endpoint == 0 || transfer.Endpoint >= NumberOfEndpoints)
            {
                throw new Antmicro.Renode.Exceptions.RecoverableException("Endpoint 0 needs a request, and there are 7 others");
            }
            lock(sync)
            {
                number = results.Count;
                results.Add("pending");
            }
            transfer.Done = result =>
            {
                lock(sync)
                {
                    results[number] = result.ToString().ToLowerInvariant() + (result == Outcome.Ok ? " " + Convert.ToHexString(transfer.Received.ToArray()) : "");
                }
            };
            if(!Connected)
            {
                transfer.Done(Outcome.Gone);
                return number;
            }
            Submit(transfer);
            Schedule((ulong)ms * 1000, () => End(transfer, Outcome.Timeout));
            return number;
        }

        public string Result(int number)
        {
            lock(sync)
            {
                return number >= 0 && number < results.Count ? results[number].TrimEnd() : "no such transfer";
            }
        }

        // False until the bus was reset and the size of endpoint 0 is known
        public bool Connected { get; private set; }

        public uint Resets { get; private set; }

        public byte Address { get; private set; }

        private void AttachedChanged(bool isAttached)
        {
            Forget();
            if(isAttached && isPlugged)
            {
                Begin();
            }
        }

        private void Forget()
        {
            Job[] lost;
            lock(sync)
            {
                generation++;
                Connected = false;
                Address = 0;
                controlSize = 8;
                waiting.Clear();
                lost = queues.Values.SelectMany(x => x).ToArray();
                queues.Clear();
                foreach(var transfer in lost)
                {
                    transfer.IsDone = true;
                }
                foreach(var pipe in pipes)
                {
                    pipe.Forget();
                }
            }
            foreach(var transfer in lost)
            {
                transfer.Done(Outcome.Gone);
            }
        }

        private void Begin()
        {
            Schedule(ResetTime, () =>
            {
                usb.BusReset();
                Resets++;
                // Its first 8 bytes: the last one is the size of endpoint 0
                var descriptor = new Job { Setup = new byte[] { 0x80, 6, 0, 1, 0, 0, 8, 0 }, Length = 8 };
                descriptor.Done = result =>
                {
                    if(result != Outcome.Ok || descriptor.Received.Count < 8)
                    {
                        this.Log(LogLevel.Warning, "The device does not give its descriptor: {0}", result);
                        return;
                    }
                    controlSize = descriptor.Received[7];
                    Connected = true;
                    this.Log(LogLevel.Debug, "Connected, endpoint 0 has {0} bytes", controlSize);
                };
                Schedule(RecoveryTime, () => Submit(descriptor));
            });
        }

        // Transfers: one at a time for each endpoint and direction, control transfers use both of endpoint 0

        private void Submit(Job transfer)
        {
            lock(sync)
            {
                if(!queues.TryGetValue(transfer.Key, out var queue))
                {
                    queue = new Queue<Job>();
                    queues[transfer.Key] = queue;
                }
                queue.Enqueue(transfer);
                if(queue.Count > 1)
                {
                    return;
                }
            }
            Schedule(1, () => Start(transfer));
        }

        private void Start(Job transfer)
        {
            if(transfer.Setup != null)
            {
                SendSetup(transfer);
            }
            else if(transfer.IsIn)
            {
                Receive(transfer);
            }
            else
            {
                Send(transfer);
            }
        }

        private void End(Job transfer, Outcome result)
        {
            Job next = null;
            lock(sync)
            {
                if(transfer.IsDone)
                {
                    return;
                }
                transfer.IsDone = true;
                var queue = queues[transfer.Key];
                if(queue.Peek() == transfer)
                {
                    // Also what waits for a bank
                    foreach(var key in waiting.Where(x => x.Value.Transfer == transfer).Select(x => x.Key).ToArray())
                    {
                        waiting.Remove(key);
                    }
                    queue.Dequeue();
                    queue.TryPeek(out next);
                }
                else
                {
                    queues[transfer.Key] = new Queue<Job>(queue.Where(x => x != transfer));
                }
            }
            if(result == Outcome.Ok && transfer.Setup != null)
            {
                Follow(transfer);
            }
            transfer.Done(result);
            if(next != null)
            {
                Schedule(1, () => Start(next));
            }
        }

        // What a request that was accepted changes on this side
        private void Follow(Job transfer)
        {
            var setup = transfer.Setup;
            switch((setup[0] << 8) | setup[1])
            {
                case SetAddressRequest:
                    Address = setup[2];
                    break;
                case SetConfigurationRequest:
                    foreach(var pipe in pipes)
                    {
                        pipe.ToggleIn = pipe.ToggleOut = 0;
                    }
                    break;
                case ClearEndpointFeatureRequest:
                    var halted = pipes[setup[4] & 0x7];
                    if((setup[4] & 0x80) != 0)
                    {
                        halted.ToggleIn = 0;
                    }
                    else
                    {
                        halted.ToggleOut = 0;
                    }
                    break;
                case GetDescriptorRequest:
                    if(setup[3] == ConfigurationDescriptor)
                    {
                        ReadPacketSizes(transfer.Received);
                    }
                    break;
            }
        }

        private void ReadPacketSizes(List<byte> descriptors)
        {
            for(var i = 0; i + 6 < descriptors.Count && descriptors[i] != 0; i += descriptors[i])
            {
                if(descriptors[i + 1] != EndpointDescriptor)
                {
                    continue;
                }
                var pipe = pipes[descriptors[i + 2] & 0x7];
                var size = descriptors[i + 4] | (descriptors[i + 5] << 8);
                if((descriptors[i + 2] & 0x80) != 0)
                {
                    pipe.SizeIn = size;
                }
                else
                {
                    pipe.SizeOut = size;
                }
            }
        }

        // Control transfers

        private void SendSetup(Job transfer)
        {
            Transact(transfer, false, transfer.Setup.Length, () => usb.SetupTransaction(Address, 0, transfer.Setup), answer =>
            {
                if(answer != UsbAnswer.Ack)
                {
                    // As on a real bus: three times
                    if(++transfer.Attempts < 3)
                    {
                        Schedule(FrameTime, () => SendSetup(transfer));
                        return;
                    }
                    End(transfer, Outcome.Silent);
                    return;
                }
                // The data stage begins with DATA1, and the status stage is one
                pipes[0].ToggleIn = pipes[0].ToggleOut = 1;
                if((transfer.Setup[0] & 0x80) != 0 && transfer.Length != 0)
                {
                    Receive(transfer);
                }
                else if(transfer.ToDevice.Length != 0)
                {
                    Send(transfer);
                }
                else
                {
                    ReceiveStatus(transfer);
                }
            });
        }

        private void ReceiveStatus(Job transfer)
        {
            pipes[0].ToggleIn = 1;
            ReceivePacket(transfer, (answer, data) =>
            {
                if(answer == UsbAnswer.Ack && data.Length != 0)
                {
                    usb.Error("Request {0}: {1} bytes in the status stage", Convert.ToHexString(transfer.Setup), data.Length);
                }
                End(transfer, OutcomeOf(answer));
            });
        }

        private void SendStatus(Job transfer)
        {
            pipes[0].ToggleOut = 1;
            SendPacket(transfer, new byte[0], answer => End(transfer, OutcomeOf(answer)));
        }

        // Data, in a control transfer or without one

        private void Receive(Job transfer)
        {
            ReceivePacket(transfer, (answer, data) =>
            {
                if(answer != UsbAnswer.Ack)
                {
                    End(transfer, OutcomeOf(answer));
                    return;
                }
                transfer.Received.AddRange(data);
                if(data.Length == (transfer.Setup != null ? controlSize : pipes[transfer.Endpoint].SizeIn) && transfer.Received.Count < transfer.Length)
                {
                    Receive(transfer);
                }
                else if(transfer.Received.Count > transfer.Length)
                {
                    usb.Error("Endpoint {0} IN: {1} bytes, but only {2} were asked for", transfer.Endpoint, transfer.Received.Count, transfer.Length);
                    End(transfer, Outcome.Ok);
                }
                else if(transfer.Setup != null)
                {
                    SendStatus(transfer);
                }
                else
                {
                    End(transfer, Outcome.Ok);
                }
            });
        }

        private void Send(Job transfer)
        {
            var packet = transfer.ToDevice.Skip(transfer.Sent).Take(transfer.Setup != null ? controlSize : pipes[transfer.Endpoint].SizeOut).ToArray();
            SendPacket(transfer, packet, answer =>
            {
                if(answer != UsbAnswer.Ack)
                {
                    End(transfer, OutcomeOf(answer));
                    return;
                }
                transfer.Sent += packet.Length;
                if(transfer.Sent < transfer.ToDevice.Length)
                {
                    Send(transfer);
                }
                else if(transfer.Setup != null)
                {
                    ReceiveStatus(transfer);
                }
                else
                {
                    End(transfer, Outcome.Ok);
                }
            });
        }

        // Packets

        private void SendPacket(Job transfer, byte[] packet, Action<UsbAnswer> then)
        {
            var pipe = pipes[transfer.Endpoint];
            Transact(transfer, false, packet.Length, () =>
            {
                var answer = usb.OutTransaction(Address, transfer.Endpoint, pipe.ToggleOut, packet);
                if(answer == UsbAnswer.Ack)
                {
                    pipe.ToggleOut ^= 1;
                }
                return answer;
            }, then);
        }

        private void ReceivePacket(Job transfer, Action<UsbAnswer, byte[]> then)
        {
            var pipe = pipes[transfer.Endpoint];
            var data = new byte[0];
            Transact(transfer, true, 0, () =>
            {
                var answer = usb.InTransaction(Address, transfer.Endpoint, out var toggle, out data);
                if(answer == UsbAnswer.Ack)
                {
                    if(toggle != pipe.ToggleIn)
                    {
                        usb.Error("Endpoint {0} IN: the toggle is {1}, but expected is {2}", transfer.Endpoint, toggle, pipe.ToggleIn);
                    }
                    pipe.ToggleIn = toggle ^ 1;
                }
                return answer;
            }, answer => then(answer, data), () => data.Length);
        }

        // Until there is another answer than NAK, or the transfer has ended
        private void Transact(Job transfer, bool isIn, int length, Func<UsbAnswer> transaction, Action<UsbAnswer> then, Func<int> received = null)
        {
            var key = Tuple.Create(transfer.Endpoint, isIn);
            var attempt = new Attempt { Transfer = transfer };
            attempt.Run = () =>
            {
                TimeInterval wait;
                lock(sync)
                {
                    if(attempt.IsDone || transfer.IsDone)
                    {
                        return;
                    }
                    var now = machine.LocalTimeSource.ElapsedVirtualTime;
                    wait = busFreeAt > now ? busFreeAt - now : TimeInterval.Empty;
                    if(wait == TimeInterval.Empty)
                    {
                        // Before the transaction, so that no change after it is missed
                        waiting[key] = attempt;
                    }
                }
                if(wait != TimeInterval.Empty)
                {
                    Schedule((ulong)Math.Ceiling(wait.TotalMicroseconds) + 1, attempt.Run);
                    return;
                }
                var answer = transaction();
                var time = PacketTime(answer == UsbAnswer.Ack ? length + (received?.Invoke() ?? 0) : 0);
                lock(sync)
                {
                    busFreeAt = machine.LocalTimeSource.ElapsedVirtualTime + TimeInterval.FromMicroseconds(time);
                    if(answer == UsbAnswer.Nak)
                    {
                        return;
                    }
                    attempt.IsDone = true;
                    waiting.Remove(key);
                }
                Schedule(time, () =>
                {
                    if(!transfer.IsDone)
                    {
                        then(answer);
                    }
                });
            };
            attempt.Run();
        }

        private void BankReady(int endpoint, bool isIn)
        {
            Attempt attempt;
            lock(sync)
            {
                if(!waiting.Remove(Tuple.Create(endpoint, isIn), out attempt))
                {
                    return;
                }
            }
            // Not from within the register access
            Schedule(1, attempt.Run);
        }

        // Dropped if the device has gone in the meantime
        private void Schedule(ulong microseconds, Action action)
        {
            var begun = generation;
            machine.ScheduleAction(TimeInterval.FromMicroseconds(Math.Max(1, microseconds)), _ =>
            {
                if(begun == generation)
                {
                    action();
                }
            }, "USB");
        }

        private static Outcome OutcomeOf(UsbAnswer answer)
        {
            return answer == UsbAnswer.Ack ? Outcome.Ok : answer == UsbAnswer.Stall ? Outcome.Stall : Outcome.Silent;
        }

        // Token, data packet with PID and CRC, handshake, and the gaps between them: 19 packets of 64 bytes in a frame
        private static ulong PacketTime(int length)
        {
            return (ulong)Math.Ceiling((length + 13) * 8 / 12.0);
        }

        private bool isPlugged;
        // Changes when the device goes or comes
        private int generation;
        private int controlSize = 8;
        private TimeInterval busFreeAt;

        private readonly IMachine machine;
        private readonly SAMD5_USB usb;
        private readonly Pipe[] pipes;
        private readonly List<string> results = new List<string>();
        private readonly Dictionary<Tuple<int, bool>, Queue<Job>> queues = new Dictionary<Tuple<int, bool>, Queue<Job>>();
        // For a bank that is not ready
        private readonly Dictionary<Tuple<int, bool>, Attempt> waiting = new Dictionary<Tuple<int, bool>, Attempt>();
        private readonly object sync = new object();

        private const int NumberOfEndpoints = 8;
        // In microseconds: a bus reset, and what a device may take after it (USB 2.0, 7.1.7.5)
        private const ulong ResetTime = 10000;
        private const ulong RecoveryTime = 10000;
        private const ulong FrameTime = 1000;
        // bmRequestType and bRequest
        private const int ClearEndpointFeatureRequest = 0x0201;
        private const int SetAddressRequest = 0x0005;
        private const int SetConfigurationRequest = 0x0009;
        private const int GetDescriptorRequest = 0x8006;
        private const int ConfigurationDescriptor = 2;
        private const int EndpointDescriptor = 5;

        private enum Outcome
        {
            Ok,
            Stall,
            Silent,
            Timeout,
            Gone,
        }

        private class Attempt
        {
            public Action Run;
            public Job Transfer;
            public bool IsDone;
        }

        private class Job
        {
            public Tuple<int, bool> Key => Tuple.Create(Endpoint, IsIn);

            public int Endpoint;
            public bool IsIn;
            // Null if it is no control transfer
            public byte[] Setup;
            public byte[] ToDevice = new byte[0];
            public int Length;
            public Action<Outcome> Done;

            public int Attempts;
            public int Sent;
            public bool IsDone;
            public readonly List<byte> Received = new List<byte>();
        }

        // Not the port itself: Renode disposes of a machine's peripherals when there is no bus any more
        private class Connection : IUSBConnection
        {
            public Connection(SAMD5_USBPort port)
            {
                this.port = port;
            }

            public void Dispose()
            {
                port.Unplug();
            }

            // Null if there is no device yet: the computer tries again
            public IUSBPipeSetup ConnectEndpointSetup(byte endpoint)
            {
                return port.Connected && endpoint == 0 ? port.pipes[0] : null;
            }

            // Data is fetched from now on, and kept until it is read
            public IUSBPipeRead ConnectEndpointRead(byte endpoint)
            {
                if(!port.Connected || endpoint == 0 || endpoint >= NumberOfEndpoints)
                {
                    return null;
                }
                port.pipes[endpoint].StartReading();
                return port.pipes[endpoint];
            }

            public IUSBPipeWrite ConnectEndpointWrite(byte endpoint)
            {
                return port.Connected && endpoint != 0 && endpoint < NumberOfEndpoints ? port.pipes[endpoint] : null;
            }

            private readonly SAMD5_USBPort port;
        }

        // An endpoint, for the port its state, for Renode's computers what they read and write
        private class Pipe : IUSBPipeSetup
        {
            public Pipe(SAMD5_USBPort port, int number)
            {
                this.port = port;
                this.number = number;
            }

            public void SetupRead(SetupPacket packet, Action<byte[]> onRead)
            {
                Request(packet, null, onRead);
            }

            public void SetupWrite(SetupPacket packet, byte[] data, Action onDone)
            {
                Request(packet, data, _ => onDone());
            }

            public void SetupPacketWrite(SetupPacket packet)
            {
                port.Log(LogLevel.Error, "Single stages of a control transfer are not supported: use SetupRead or SetupWrite");
            }

            public void Write(byte[] data)
            {
                port.Submit(new Job
                {
                    Endpoint = number,
                    ToDevice = data,
                    Done = result => LogFailure("OUT", result),
                });
            }

            public bool TryRead(out byte[] data)
            {
                lock(fromDevice)
                {
                    return fromDevice.TryDequeue(out data);
                }
            }

            public void StartReading()
            {
                if(isReading)
                {
                    return;
                }
                isReading = true;
                ReadNext();
            }

            public void Forget()
            {
                ToggleIn = 0;
                ToggleOut = 0;
                SizeIn = 64;
                SizeOut = 64;
                isReading = false;
            }

            public event Action NewPacket;

            // Of the next packet
            public int ToggleIn { get; set; }

            public int ToggleOut { get; set; }

            // The largest packet
            public int SizeIn { get; set; } = 64;

            public int SizeOut { get; set; } = 64;

            private void Request(SetupPacket packet, byte[] data, Action<byte[]> done)
            {
                var transfer = new Job { Setup = Packet.Encode(packet), ToDevice = data ?? new byte[0], Length = packet.Count };
                transfer.Done = result =>
                {
                    if(result == Outcome.Ok)
                    {
                        done(transfer.Received.ToArray());
                    }
                    LogFailure(Convert.ToHexString(transfer.Setup), result);
                };
                port.Submit(transfer);
            }

            private void ReadNext()
            {
                var transfer = new Job { Endpoint = number, IsIn = true, Length = SizeIn };
                transfer.Done = result =>
                {
                    if(result != Outcome.Ok)
                    {
                        isReading = false;
                        LogFailure("IN", result);
                        return;
                    }
                    lock(fromDevice)
                    {
                        fromDevice.Enqueue(transfer.Received.ToArray());
                    }
                    NewPacket?.Invoke();
                    ReadNext();
                };
                port.Submit(transfer);
            }

            private void LogFailure(string what, Outcome result)
            {
                if(result != Outcome.Ok)
                {
                    port.Log(LogLevel.Warning, "Endpoint {0} {1}: {2}", number, what, result);
                }
            }

            private bool isReading;

            private readonly SAMD5_USBPort port;
            private readonly int number;
            private readonly Queue<byte[]> fromDevice = new Queue<byte[]>();
        }
    }
}
