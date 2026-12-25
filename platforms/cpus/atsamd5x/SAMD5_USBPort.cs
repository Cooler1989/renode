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
    // The USB socket of the board for Renode's own computers, like USB_UART: from their interface (IUSBDevice, whole transfers) to
    // the transactions of SAMD5_USB. It is the computer's host controller: it resets the bus when the device attaches, asks for the
    // size of endpoint 0, keeps address and data toggles, divides transfers into packets, and gives each its time on a full-speed bus.
    //
    // A packet that gets a NAK is sent again when the firmware has made the bank ready; nothing is lost. A transfer that the device stalls
    // is logged, and its callback never called, because the computers in Renode cannot take a failure.
    //
    // Data from the device is fetched as soon as an endpoint is connected, and kept until it is read.
    //
    // If the device detaches and comes back, the bus is reset, but USB_UART does not enumerate it again.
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
            isConnected = true;
            usb.Plug();
            if(usb.Attached)
            {
                Begin();
            }
            return new Connection(this);
        }

        public byte Address { get; private set; }

        private void AttachedChanged(bool isAttached)
        {
            Forget();
            if(isAttached && isConnected)
            {
                Begin();
            }
        }

        private void Forget()
        {
            lock(sync)
            {
                generation++;
                isReady = false;
                Address = 0;
                controlSize = 8;
                waiting.Clear();
                transfers.Clear();
                foreach(var pipe in pipes)
                {
                    pipe.Forget();
                }
            }
        }

        private void Begin()
        {
            Schedule(ResetTime, () =>
            {
                usb.BusReset();
                // Its first 8 bytes: the last one is the size of endpoint 0
                Schedule(RecoveryTime, () => Control(new byte[] { 0x80, 6, 0, 1, 0, 0, 8, 0 }, null, descriptor =>
                {
                    controlSize = descriptor[7];
                    isReady = true;
                    this.Log(LogLevel.Debug, "Connected, endpoint 0 has {0} bytes", controlSize);
                }));
            });
        }

        // Control transfers, one after the other

        private void Control(byte[] setup, byte[] toDevice, Action<byte[]> done)
        {
            var transfer = new Transfer { Setup = setup, ToDevice = toDevice ?? new byte[0], Done = done };
            lock(sync)
            {
                transfers.Enqueue(transfer);
                if(transfers.Count > 1)
                {
                    return;
                }
            }
            Schedule(1, () => SendSetup(transfer));
        }

        private void SendSetup(Transfer transfer)
        {
            Transact(0, false, () => usb.SetupTransaction(Address, 0, transfer.Setup), transfer.Setup.Length, answer =>
            {
                if(answer != UsbAnswer.Ack)
                {
                    // As on a real bus: three times
                    if(++transfer.Attempts < 3)
                    {
                        Schedule(FrameTime, () => SendSetup(transfer));
                        return;
                    }
                    Fail(transfer, answer);
                }
                else if((transfer.Setup[0] & 0x80) != 0 && transfer.Length != 0)
                {
                    ReceiveData(transfer);
                }
                else
                {
                    SendData(transfer, 0);
                }
            });
        }

        private void ReceiveData(Transfer transfer)
        {
            Receive(0, transfer, (answer, data) =>
            {
                if(answer != UsbAnswer.Ack)
                {
                    Fail(transfer, answer);
                    return;
                }
                transfer.Received.AddRange(data);
                if(data.Length == controlSize && transfer.Received.Count < transfer.Length)
                {
                    ReceiveData(transfer);
                    return;
                }
                Transact(0, false, () => usb.OutTransaction(Address, 0, 1, new byte[0]), 0, status => Finish(transfer, status));
            });
        }

        private void SendData(Transfer transfer, int position)
        {
            if(position >= transfer.ToDevice.Length)
            {
                transfer.Toggle = 1;
                Receive(0, transfer, (answer, data) => Finish(transfer, answer));
                return;
            }
            var packet = transfer.ToDevice.Skip(position).Take(controlSize).ToArray();
            Transact(0, false, () => usb.OutTransaction(Address, 0, transfer.Toggle, packet), packet.Length, answer =>
            {
                if(answer != UsbAnswer.Ack)
                {
                    Fail(transfer, answer);
                    return;
                }
                transfer.Toggle ^= 1;
                SendData(transfer, position + packet.Length);
            });
        }

        private void Finish(Transfer transfer, UsbAnswer status)
        {
            if(status != UsbAnswer.Ack)
            {
                Fail(transfer, status);
                return;
            }
            var received = transfer.Received.ToArray();
            switch(transfer.Request)
            {
                case SetAddressRequest:
                    Address = transfer.Setup[2];
                    break;
                case SetConfigurationRequest:
                    foreach(var pipe in pipes)
                    {
                        pipe.ResetToggles();
                    }
                    break;
                case GetDescriptorRequest:
                    if(transfer.Setup[3] == ConfigurationDescriptor)
                    {
                        ReadPacketSizes(received);
                    }
                    break;
            }
            Next();
            transfer.Done(received);
        }

        private void Fail(Transfer transfer, UsbAnswer answer)
        {
            this.Log(LogLevel.Warning, "Request {0}: {1}", BitConverter.ToString(transfer.Setup), answer == UsbAnswer.None ? "no answer" : "refused (STALL)");
            Next();
        }

        private void Next()
        {
            Transfer transfer;
            lock(sync)
            {
                if(transfers.Count > 0)
                {
                    transfers.Dequeue();
                }
                if(transfers.Count == 0)
                {
                    return;
                }
                transfer = transfers.Peek();
            }
            Schedule(1, () => SendSetup(transfer));
        }

        private void ReadPacketSizes(byte[] descriptors)
        {
            for(var i = 0; i + 6 < descriptors.Length && descriptors[i] != 0; i += descriptors[i])
            {
                if(descriptors[i + 1] == EndpointDescriptor && (descriptors[i + 2] & 0x80) == 0)
                {
                    pipes[descriptors[i + 2] & 0x7].PacketSize = descriptors[i + 4] | (descriptors[i + 5] << 8);
                }
            }
        }

        // Transactions

        // `holder` has the toggle that the packet should have
        private void Receive(int endpoint, IToggle holder, Action<UsbAnswer, byte[]> then)
        {
            var data = new byte[0];
            Transact(endpoint, true, () =>
            {
                var answer = usb.InTransaction(Address, endpoint, out var found, out data);
                if(answer == UsbAnswer.Ack)
                {
                    if(found != holder.ToggleIn)
                    {
                        usb.Error("Endpoint {0} IN: the toggle is {1}, but expected is {2}", endpoint, found, holder.ToggleIn);
                    }
                    holder.ToggleIn = found ^ 1;
                }
                return answer;
            }, 0, answer => then(answer, data), () => data.Length);
        }

        // Until there is another answer than NAK
        private void Transact(int endpoint, bool isIn, Func<UsbAnswer> transaction, int length, Action<UsbAnswer> then, Func<int> received = null)
        {
            var attempt = new Attempt();
            Action run = null;
            run = () =>
            {
                TimeInterval wait;
                lock(sync)
                {
                    if(attempt.IsDone)
                    {
                        return;
                    }
                    var now = machine.LocalTimeSource.ElapsedVirtualTime;
                    wait = busFreeAt > now ? busFreeAt - now : TimeInterval.Empty;
                    if(wait == TimeInterval.Empty)
                    {
                        // Before the transaction, so that no change after it is missed
                        attempt.Again = run;
                        waiting[Tuple.Create(endpoint, isIn)] = attempt;
                    }
                }
                if(wait != TimeInterval.Empty)
                {
                    Schedule((ulong)Math.Ceiling(wait.TotalMicroseconds) + 1, run);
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
                    waiting.Remove(Tuple.Create(endpoint, isIn));
                }
                Schedule(time, () => then(answer));
            };
            run();
        }

        private void BankReady(int endpoint, bool isIn)
        {
            Attempt attempt;
            lock(sync)
            {
                if(!waiting.TryGetValue(Tuple.Create(endpoint, isIn), out attempt))
                {
                    return;
                }
                waiting.Remove(Tuple.Create(endpoint, isIn));
            }
            // Not from within the register access
            Schedule(1, attempt.Again);
        }

        // Dropped if the device has gone in the meantime
        private void Schedule(ulong microseconds, Action action)
        {
            var begun = generation;
            machine.ScheduleAction(TimeInterval.FromMicroseconds(microseconds), _ =>
            {
                if(begun == generation)
                {
                    action();
                }
            }, "USB");
        }

        // Token, data packet with PID and CRC, handshake, and the gaps between them: 19 packets of 64 bytes in a frame
        private static ulong PacketTime(int length)
        {
            return (ulong)Math.Ceiling((length + 13) * 8 / 12.0);
        }

        private bool isConnected;
        private bool isReady;
        // Changes when the device goes or comes
        private int generation;
        private int controlSize = 8;
        private TimeInterval busFreeAt;

        private readonly IMachine machine;
        private readonly SAMD5_USB usb;
        private readonly Pipe[] pipes;
        private readonly Queue<Transfer> transfers = new Queue<Transfer>();
        private readonly Dictionary<Tuple<int, bool>, Attempt> waiting = new Dictionary<Tuple<int, bool>, Attempt>();
        private readonly object sync = new object();

        private const int NumberOfEndpoints = 8;
        // In microseconds: a bus reset, and what a device may take after it (USB 2.0, 7.1.7.5)
        private const ulong ResetTime = 10000;
        private const ulong RecoveryTime = 10000;
        private const ulong FrameTime = 1000;
        // bmRequestType and bRequest
        private const int SetAddressRequest = 0x0005;
        private const int SetConfigurationRequest = 0x0009;
        private const int GetDescriptorRequest = 0x8006;
        private const int ConfigurationDescriptor = 2;
        private const int EndpointDescriptor = 5;

        private interface IToggle
        {
            int ToggleIn { get; set; }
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
                port.isConnected = false;
                port.Forget();
                port.usb.Unplug();
            }

            // Null until the bus was reset and the size of endpoint 0 is known: the computer tries again
            public IUSBPipeSetup ConnectEndpointSetup(byte endpoint)
            {
                return port.isReady && endpoint == 0 ? port.pipes[0] : null;
            }

            public IUSBPipeRead ConnectEndpointRead(byte endpoint)
            {
                if(!port.isReady || endpoint == 0 || endpoint >= NumberOfEndpoints)
                {
                    return null;
                }
                port.pipes[endpoint].StartReading();
                return port.pipes[endpoint];
            }

            public IUSBPipeWrite ConnectEndpointWrite(byte endpoint)
            {
                return port.isReady && endpoint != 0 && endpoint < NumberOfEndpoints ? port.pipes[endpoint] : null;
            }

            private readonly SAMD5_USBPort port;
        }

        private class Attempt
        {
            public Action Again;
            public bool IsDone;
        }

        private class Transfer : IToggle
        {
            public int ToggleIn { get { return Toggle; } set { Toggle = value; } }

            public int Length => Setup[6] | (Setup[7] << 8);

            public int Request => (Setup[0] << 8) | Setup[1];

            public byte[] Setup;
            public byte[] ToDevice;
            public Action<byte[]> Done;
            public int Attempts;
            // The data stage begins with DATA1
            public int Toggle = 1;
            public readonly List<byte> Received = new List<byte>();
        }

        private class Pipe : IUSBPipeSetup, IToggle
        {
            public Pipe(SAMD5_USBPort port, int number)
            {
                this.port = port;
                this.number = number;
            }

            public void SetupRead(SetupPacket packet, Action<byte[]> onRead)
            {
                port.Control(Packet.Encode(packet), null, onRead);
            }

            public void SetupWrite(SetupPacket packet, byte[] data, Action onDone)
            {
                port.Control(Packet.Encode(packet), data, _ => onDone());
            }

            public void SetupPacketWrite(SetupPacket packet)
            {
                port.Log(LogLevel.Error, "Single stages of a control transfer are not supported: use SetupRead or SetupWrite");
            }

            public void Write(byte[] data)
            {
                lock(toDevice)
                {
                    var position = 0;
                    do
                    {
                        toDevice.Enqueue(data.Skip(position).Take(PacketSize).ToArray());
                        position += PacketSize;
                    }
                    while(position < data.Length);
                    if(isWriting)
                    {
                        return;
                    }
                    isWriting = true;
                }
                port.Schedule(1, WriteNext);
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
                port.Schedule(1, ReadNext);
            }

            public void ResetToggles()
            {
                ToggleIn = 0;
                toggleOut = 0;
            }

            public void Forget()
            {
                ResetToggles();
                isReading = false;
                isWriting = false;
                PacketSize = 64;
                lock(toDevice)
                {
                    toDevice.Clear();
                }
            }

            public event Action NewPacket;

            public int ToggleIn { get; set; }

            public int PacketSize { get; set; } = 64;

            private void ReadNext()
            {
                port.Receive(number, this, (answer, data) =>
                {
                    if(answer != UsbAnswer.Ack)
                    {
                        isReading = false;
                        port.Log(LogLevel.Warning, "Endpoint {0} IN: {1}", number, answer == UsbAnswer.None ? "no answer" : "STALL");
                        return;
                    }
                    lock(fromDevice)
                    {
                        fromDevice.Enqueue(data);
                    }
                    NewPacket?.Invoke();
                    ReadNext();
                });
            }

            private void WriteNext()
            {
                byte[] packet;
                lock(toDevice)
                {
                    if(!toDevice.TryPeek(out packet))
                    {
                        isWriting = false;
                        return;
                    }
                }
                port.Transact(number, false, () => port.usb.OutTransaction(port.Address, number, toggleOut, packet), packet.Length, answer =>
                {
                    lock(toDevice)
                    {
                        toDevice.TryDequeue(out _);
                    }
                    if(answer == UsbAnswer.Ack)
                    {
                        toggleOut ^= 1;
                    }
                    else
                    {
                        port.Log(LogLevel.Warning, "Endpoint {0} OUT: {1}, {2} bytes lost", number, answer == UsbAnswer.None ? "no answer" : "STALL", packet.Length);
                    }
                    WriteNext();
                });
            }

            private int toggleOut;
            private bool isReading;
            private bool isWriting;

            private readonly SAMD5_USBPort port;
            private readonly int number;
            private readonly Queue<byte[]> toDevice = new Queue<byte[]>();
            private readonly Queue<byte[]> fromDevice = new Queue<byte[]>();
        }
    }
}
