using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;

using Antmicro.Migrant;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Peripherals.UART;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Wireless
{
    // The RTL8720DN Wi-Fi coprocessor of the Wio Terminal with Seeed's eRPC firmware, as seen on its UART.
    // Written from the Rust host side (crate seeed-erpc: codec.rs, ids.rs, *_rpcs.rs); it is not a model of the chip.
    //
    // GPIO input 0: CHIP_EN (RTL8720D_CHIP_PU). While it is low the chip is off and forgets everything.
    //
    // Frame: length (u16), CRC-16 of the message (u16), message = version 1 | service | request | type (u32), sequence (u32),
    // arguments or results; little endian.
    //
    // Answered: system version and ack, Wi-Fi on/off, MAC, scan, connect, disconnect, TCP/IP adapter, DHCP client and IP
    // information, and the lwIP socket calls of a TCP or UDP client. There is no radio: access points are entries of a list,
    // "connected" is a state.
    //
    // Sockets are sockets of the host, on the loopback interface only: whatever address the firmware asks for, the traffic
    // goes to 127.0.0.1, and UDP sockets are bound to 127.0.0.1. Nothing reaches the network, however the firmware is
    // configured. MapPort sends a port to another one of the host. The host answers in its own time, not in virtual time.
    public class RTL8720_ERPC : IUART, IGPIOReceiver, IDisposable
    {
        public RTL8720_ERPC(IMachine machine)
        {
            // Replies are sent from a timer, not from within the write of the request
            replyTimer = new LimitTimer(machine.ClockSource, 1000, this, "reply", 1, Direction.Ascending,
                workMode: WorkMode.OneShot, eventEnabled: true);
            replyTimer.LimitReached += SendReplies;
            scanTimer = new LimitTimer(machine.ClockSource, 1000, this, "scan", 300, Direction.Ascending,
                workMode: WorkMode.OneShot, eventEnabled: true);
            scanTimer.LimitReached += () => scanning = false;
            AddAccessPoint("RENODE-AP", "renode-password", 6, -48);
            AddAccessPoint("RENODE-OPEN", "", 36, -71);
            Reset();
        }

        public void Reset()
        {
            powered = false;
            PowerDown();
        }

        public void Dispose()
        {
            CloseSockets();
        }

        public void OnGPIO(int number, bool value)
        {
            if(number != 0)
            {
                this.Log(LogLevel.Warning, "GPIO input {0} out of range", number);
                return;
            }
            powered = value;
            if(!value)
            {
                PowerDown();
            }
        }

        public void WriteChar(byte value)
        {
            if(!powered)
            {
                return;
            }
            receiveBuffer.Add(value);
            if(receiveBuffer.Count < FrameHeaderSize)
            {
                return;
            }
            var length = receiveBuffer[0] | (receiveBuffer[1] << 8);
            if(receiveBuffer.Count < FrameHeaderSize + length)
            {
                return;
            }
            var crc = receiveBuffer[2] | (receiveBuffer[3] << 8);
            var message = receiveBuffer.Skip(FrameHeaderSize).ToArray();
            receiveBuffer.Clear();
            if(length < MessageHeaderSize || crc != Crc16(message))
            {
                BadFrames++;
                this.Log(LogLevel.Warning, "Bad frame: length {0}, CRC 0x{1:X4}, expected 0x{2:X4}", length, crc, Crc16(message));
                return;
            }
            HandleMessage(message);
        }

        // An empty password makes an open network
        public void AddAccessPoint(string ssid, string password, uint channel, int signal)
        {
            if(Encoding.UTF8.GetByteCount(ssid) > 32)
            {
                throw new RecoverableException("An SSID has at most 32 bytes");
            }
            accessPoints.Add(new AccessPoint { Ssid = ssid, Password = password, Channel = channel, Signal = (short)signal });
        }

        public void ClearAccessPoints()
        {
            accessPoints.Clear();
        }

        // The access point goes away, as seen by the station
        public void DropConnection()
        {
            connectedTo = null;
            hasAddress = false;
            CloseSockets();
        }

        // The firmware's connections and datagrams to this port go to another port of the host
        public void MapPort(ushort port, ushort hostPort)
        {
            if(hostPort == 0)
            {
                throw new RecoverableException("The port of the host cannot be 0");
            }
            portMap[port] = hostPort;
        }

        public string FirmwareVersion { get; set; } = "2.1.3";

        public string ConnectedTo => connectedTo ?? "";

        public bool HasAddress => hasAddress;

        public int OpenSockets => sockets.Count;

        public ulong BytesSent { get; private set; }

        public ulong BytesReceived { get; private set; }

        public uint RequestsHandled { get; private set; }

        public uint BadFrames { get; private set; }

        public uint BaudRate => 614400;

        public Bits StopBits => Bits.One;

        public Parity ParityBit => Parity.None;

        [field: Transient]
        public event Action<byte> CharReceived;

        private static ushort Crc16(byte[] data)
        {
            var crc = 0xEF4Au;
            foreach(var b in data)
            {
                crc ^= (uint)b << 8;
                for(var i = 0; i < 8; i++)
                {
                    crc = (crc & 0x8000) != 0 ? (crc << 1) ^ 0x1021 : crc << 1;
                }
            }
            return (ushort)crc;
        }

        private void PowerDown()
        {
            receiveBuffer.Clear();
            replies.Clear();
            replyTimer.Enabled = false;
            scanTimer.Enabled = false;
            scanning = false;
            scanned = false;
            wifiOn = false;
            DropConnection();
        }

        private void HandleMessage(byte[] message)
        {
            var type = message[0];
            var request = message[1];
            var service = (Service)message[2];
            if(type != Invocation)
            {
                this.Log(LogLevel.Debug, "Message of type {0} for {1}/{2}", type, service, request);
                return;
            }
            RequestsHandled++;
            var arguments = new Reader(message.Skip(MessageHeaderSize).ToArray());
            byte[] results;
            try
            {
                results = Execute(service, request, arguments);
            }
            catch(IndexOutOfRangeException)
            {
                this.Log(LogLevel.Warning, "{0} request {1}: arguments are too short", service, request);
                return;
            }
            if(results == null)
            {
                this.Log(LogLevel.Warning, "{0} request {1} is not modelled, no reply", service, request);
                return;
            }
            var reply = new List<byte> { Reply, request, (byte)service, message[3] };
            reply.AddRange(message.Skip(4).Take(4));
            reply.AddRange(results);
            replies.Enqueue(reply.ToArray());
            replyTimer.Enabled = true;
        }

        private byte[] Execute(Service service, byte request, Reader arguments)
        {
            switch(service)
            {
                case Service.System:
                    switch(request)
                    {
                        case 1: // version
                            var version = Encoding.ASCII.GetBytes(FirmwareVersion);
                            return BitConverter.GetBytes(version.Length).Concat(version).ToArray();
                        case 2: // ack
                            return new byte[0];
                    }
                    break;
                case Service.Wifi:
                    return ExecuteWifi(request, arguments);
                case Service.TcpIp:
                    return ExecuteTcpIp(request);
                case Service.LwIp:
                    return ExecuteLwIp(request, arguments);
            }
            return null;
        }

        private byte[] ExecuteWifi(byte request, Reader arguments)
        {
            switch(request)
            {
                case 1: // connect
                    return Result(Connect(arguments));
                case 3: // disconnect
                    DropConnection();
                    return Result(0);
                case 4: // is connected to AP: 0 = yes
                    return Result(connectedTo != null ? 0 : -1);
                case 8: // MAC address as text with terminating zero, status
                    return Encoding.ASCII.GetBytes("02:52:4E:44:45:01\0").Concat(Result(0)).ToArray();
                case 27: // on
                    // 1 = was already running
                    var status = wifiOn ? 1 : 0;
                    wifiOn = true;
                    return Result(status);
                case 28: // off
                    wifiOn = false;
                    DropConnection();
                    return Result(0);
                case 64: // start of a scan
                    if(!wifiOn)
                    {
                        return Result(-1);
                    }
                    scanning = true;
                    scanned = true;
                    scanTimer.Value = 0;
                    scanTimer.Enabled = true;
                    return Result(0);
                case 65: // is scanning
                    return new byte[] { (byte)(scanning ? 1 : 0) };
                case 66: // records of the scan
                    return GetScanRecords(arguments.ReadUInt16());
                case 67: // number of access points found
                    return BitConverter.GetBytes((ushort)Found.Count());
            }
            return null;
        }

        private int Connect(Reader arguments)
        {
            var ssid = arguments.ReadString();
            // nullable: 1 = no password
            var password = arguments.ReadByte() == 0 ? arguments.ReadString() : "";
            DropConnection();
            var accessPoint = accessPoints.FirstOrDefault(x => x.Ssid == ssid);
            if(!wifiOn || accessPoint == null || accessPoint.Password != password)
            {
                this.Log(LogLevel.Info, "Connection to '{0}' refused: {1}", ssid,
                    !wifiOn ? "Wi-Fi is off" : accessPoint == null ? "no such access point" : "wrong password");
                return -1;
            }
            connectedTo = ssid;
            this.Log(LogLevel.Info, "Connected to '{0}'", ssid);
            return 0;
        }

        private byte[] ExecuteTcpIp(byte request)
        {
            switch(request)
            {
                case 1: // adapter init
                    return Result(0);
                case 7: // address, netmask, gateway
                    var information = hasAddress
                        ? new byte[] { 192, 168, 77, 2, 255, 255, 255, 0 }.Concat(Gateway.GetAddressBytes()).ToArray()
                        : new byte[12];
                    return BitConverter.GetBytes(information.Length).Concat(information).Concat(Result(0)).ToArray();
                case 13: // DHCP client start
                    hasAddress = connectedTo != null;
                    return Result(hasAddress ? 0 : -1);
                case 14: // DHCP client stop
                    hasAddress = false;
                    CloseSockets();
                    return Result(0);
            }
            return null;
        }

        private byte[] ExecuteLwIp(byte request, Reader arguments)
        {
            switch(request)
            {
                case 18: // socket
                    return Result(OpenSocket(arguments.ReadInt32(), arguments.ReadInt32()));
                case 2: // bind
                    return Result(WithSocket(arguments, socket => Bind(socket, arguments)));
                case 7: // setsockopt: the options have no equivalent worth passing on
                    return Result(WithSocket(arguments, socket => 0));
                case 8: // close
                    return Result(CloseSocket(arguments.ReadInt32()));
                case 9: // connect
                    return Result(WithSocket(arguments, socket => ConnectSocket(socket, arguments)));
                case 12: // recv
                    return Receive(arguments, false);
                case 14: // recvfrom
                    return Receive(arguments, true);
                case 15: // send
                    return Result(WithSocket(arguments, socket =>
                    {
                        var data = arguments.ReadBinary();
                        return CountSent(socket.Host.Send(data));
                    }));
                case 17: // sendto
                    return Result(WithSocket(arguments, socket => SendTo(socket, arguments)));
                case 23: // fcntl: the sockets never block
                    return Result(WithSocket(arguments, socket => 0));
            }
            this.Log(LogLevel.Warning, "Socket call {0} is not modelled, answering -1", request);
            return Result(-1);
        }

        private int OpenSocket(int domain, int type)
        {
            if(!hasAddress || domain != AfInet || (type != SockStream && type != SockDgram))
            {
                this.Log(LogLevel.Warning, "Socket refused: domain {0}, type {1}, {2}", domain, type,
                    hasAddress ? "not supported" : "no address yet");
                return -1;
            }
            Socket host;
            if(type == SockStream)
            {
                host = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            }
            else
            {
                host = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            }
            host.Blocking = false;
            var descriptor = 0;
            while(sockets.ContainsKey(descriptor))
            {
                descriptor++;
            }
            sockets.Add(descriptor, new GuestSocket { Host = host, IsStream = type == SockStream });
            return descriptor;
        }

        private int CloseSocket(int descriptor)
        {
            if(!sockets.TryGetValue(descriptor, out var socket))
            {
                return -1;
            }
            sockets.Remove(descriptor);
            socket.Host.Close();
            return 0;
        }

        private void CloseSockets()
        {
            foreach(var socket in sockets.Values)
            {
                socket.Host.Close();
            }
            sockets.Clear();
        }

        // The first argument is the socket. A failure is -1, as from lwIP.
        private int WithSocket(Reader arguments, Func<GuestSocket, int> action)
        {
            var descriptor = arguments.ReadInt32();
            if(!sockets.TryGetValue(descriptor, out var socket))
            {
                this.Log(LogLevel.Debug, "Socket {0} is not open", descriptor);
                return -1;
            }
            try
            {
                return action(socket);
            }
            catch(SocketException e)
            {
                this.Log(e.SocketErrorCode == SocketError.WouldBlock ? LogLevel.Noisy : LogLevel.Info,
                    "Socket {0}: {1}", descriptor, e.SocketErrorCode);
                return -1;
            }
        }

        private int Bind(GuestSocket socket, Reader arguments)
        {
            var port = arguments.ReadAddress().Port;
            socket.Host.Bind(new IPEndPoint(IPAddress.Loopback, port));
            return 0;
        }

        private int ConnectSocket(GuestSocket socket, Reader arguments)
        {
            var guest = arguments.ReadAddress();
            var host = ToHost(guest);
            // A loopback connection succeeds or fails at once, so the emulation can wait for it
            socket.Host.Blocking = true;
            try
            {
                socket.Host.Connect(host);
            }
            finally
            {
                socket.Host.Blocking = false;
            }
            this.Log(LogLevel.Info, "Connected to {0}, asked for {1}", host, guest);
            return 0;
        }

        private int SendTo(GuestSocket socket, Reader arguments)
        {
            var data = arguments.ReadBinary();
            arguments.ReadInt32(); // flags
            var guest = arguments.ReadAddress();
            var host = ToHost(guest);
            // An answer has to come from the address the firmware sent to
            socket.Peers[host.Port] = guest;
            return CountSent(socket.Host.SendTo(data, host));
        }

        private byte[] Receive(Reader arguments, bool withAddress)
        {
            var data = new byte[0];
            var from = new IPEndPoint(IPAddress.Any, 0);
            var result = WithSocket(arguments, socket =>
            {
                var buffer = new byte[Math.Min(arguments.ReadUInt32(), MaximumReceiveSize)];
                int count;
                if(socket.IsStream)
                {
                    count = socket.Host.Receive(buffer);
                }
                else
                {
                    if(!socket.Host.IsBound)
                    {
                        return -1;
                    }
                    EndPoint sender = new IPEndPoint(IPAddress.Any, 0);
                    try
                    {
                        count = socket.Host.ReceiveFrom(buffer, ref sender);
                    }
                    catch(SocketException e) when(e.SocketErrorCode == SocketError.MessageSize)
                    {
                        // The rest of a longer datagram is lost, as with lwIP
                        count = buffer.Length;
                    }
                    var hostPort = ((IPEndPoint)sender).Port;
                    from = socket.Peers.TryGetValue(hostPort, out var guest) ? guest : new IPEndPoint(Gateway, hostPort);
                }
                data = buffer.Take(count).ToArray();
                BytesReceived += (ulong)count;
                return count;
            });
            IEnumerable<byte> reply = BitConverter.GetBytes(data.Length).Concat(data);
            if(withAddress)
            {
                var address = new byte[] { SockAddrSize, AfInet, (byte)(from.Port >> 8), (byte)from.Port }
                    .Concat(from.Address.GetAddressBytes()).Concat(new byte[8]).ToArray();
                reply = reply.Concat(BitConverter.GetBytes(address.Length)).Concat(address).Concat(BitConverter.GetBytes(address.Length));
            }
            return reply.Concat(Result(result)).ToArray();
        }

        private int CountSent(int count)
        {
            BytesSent += (ulong)count;
            return count;
        }

        // The only place that makes an address of the host: always loopback
        private IPEndPoint ToHost(IPEndPoint guest)
        {
            return new IPEndPoint(IPAddress.Loopback, portMap.TryGetValue((ushort)guest.Port, out var port) ? port : guest.Port);
        }

        // The host asks for a fixed number of records and expects exactly that many
        private byte[] GetScanRecords(int count)
        {
            var records = new List<byte>();
            var found = Found.ToArray();
            for(var i = 0; i < count; i++)
            {
                if(i >= found.Length)
                {
                    records.AddRange(new byte[ScanRecordSize]);
                    continue;
                }
                var ssid = Encoding.UTF8.GetBytes(found[i].Ssid);
                records.Add((byte)ssid.Length);
                records.AddRange(ssid);
                records.AddRange(new byte[33 - ssid.Length]);
                records.AddRange(new byte[] { 0x02, 0x52, 0x4E, 0x44, 0x41, (byte)(i + 1) });
                records.AddRange(BitConverter.GetBytes(found[i].Signal));
                records.AddRange(BitConverter.GetBytes(0u)); // infrastructure network
                records.AddRange(BitConverter.GetBytes(found[i].Password.Length > 0 ? Wpa2AesPsk : 0));
                records.AddRange(BitConverter.GetBytes(6u)); // no WPS
                records.AddRange(BitConverter.GetBytes(found[i].Channel));
                records.AddRange(BitConverter.GetBytes(found[i].Channel > 14 ? 0u : 1u)); // 0 = 5 GHz, 1 = 2.4 GHz
            }
            return BitConverter.GetBytes(records.Count).Concat(records).Concat(Result(0)).ToArray();
        }

        private void SendReplies()
        {
            while(replies.Count > 0)
            {
                var message = replies.Dequeue();
                var frame = BitConverter.GetBytes((ushort)message.Length).Concat(BitConverter.GetBytes(Crc16(message))).Concat(message);
                foreach(var b in frame)
                {
                    CharReceived?.Invoke(b);
                }
            }
        }

        private static byte[] Result(int value)
        {
            return BitConverter.GetBytes(value);
        }

        private IEnumerable<AccessPoint> Found => scanned && !scanning ? accessPoints : Enumerable.Empty<AccessPoint>();

        private bool powered;
        private bool wifiOn;
        private bool scanning;
        private bool scanned;
        private bool hasAddress;
        private string connectedTo;

        private readonly List<byte> receiveBuffer = new List<byte>();
        private readonly Queue<byte[]> replies = new Queue<byte[]>();
        private readonly List<AccessPoint> accessPoints = new List<AccessPoint>();
        [Transient]
        private readonly Dictionary<int, GuestSocket> sockets = new Dictionary<int, GuestSocket>();
        private readonly Dictionary<ushort, ushort> portMap = new Dictionary<ushort, ushort>();
        private readonly LimitTimer replyTimer;
        private readonly LimitTimer scanTimer;

        private const int FrameHeaderSize = 4;
        private const int MessageHeaderSize = 8;
        private const int ScanRecordSize = 62;
        private const byte Invocation = 0;
        private const byte Reply = 2;
        private const uint Wpa2AesPsk = 0x00400004;
        private const int AfInet = 2;
        private const int SockStream = 1;
        private const int SockDgram = 2;
        private const byte SockAddrSize = 16;
        // The reply has to fit the 16-bit length of a frame; the firmware asks for much less
        private const uint MaximumReceiveSize = 1460;

        private static readonly IPAddress Gateway = new IPAddress(new byte[] { 192, 168, 77, 1 });

        private class AccessPoint
        {
            public string Ssid;
            public string Password;
            public uint Channel;
            public short Signal;
        }

        private class GuestSocket
        {
            public Socket Host;
            public bool IsStream;
            // port of the host -> address the firmware used
            public readonly Dictionary<int, IPEndPoint> Peers = new Dictionary<int, IPEndPoint>();
        }

        private class Reader
        {
            public Reader(byte[] data)
            {
                this.data = data;
            }

            public byte ReadByte()
            {
                return data[position++];
            }

            public ushort ReadUInt16()
            {
                return (ushort)(ReadByte() | (ReadByte() << 8));
            }

            public uint ReadUInt32()
            {
                return ReadUInt16() | ((uint)ReadUInt16() << 16);
            }

            public int ReadInt32()
            {
                return (int)ReadUInt32();
            }

            public byte[] ReadBinary()
            {
                var length = ReadUInt32();
                if(length > data.Length - position)
                {
                    throw new IndexOutOfRangeException();
                }
                var result = data.Skip(position).Take((int)length).ToArray();
                position += (int)length;
                return result;
            }

            public string ReadString()
            {
                return Encoding.UTF8.GetString(ReadBinary());
            }

            // sockaddr_in: size, family, port and address, big endian
            public IPEndPoint ReadAddress()
            {
                var address = ReadBinary();
                if(address.Length < 8)
                {
                    throw new IndexOutOfRangeException();
                }
                return new IPEndPoint(new IPAddress(address.Skip(4).Take(4).ToArray()), (address[2] << 8) | address[3]);
            }

            private int position;

            private readonly byte[] data;
        }

        private enum Service : byte
        {
            System = 1,
            Wifi = 14,
            TcpIp = 15,
            LwIp = 16,
        }
    }
}
