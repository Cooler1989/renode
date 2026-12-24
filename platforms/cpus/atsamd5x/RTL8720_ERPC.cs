using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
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
    // Answered: system version and ack, Wi-Fi on/off, MAC, scan, connect, disconnect, signal strength, last error, TCP/IP
    // adapter, DHCP client, host name and IP information, and the lwIP socket calls of TCP and UDP clients and servers. There is
    // no radio: access points are entries of a list, "connected" is a state.
    //
    // One call at a time, in the order of arrival, as Seeed's server does it. **A call that waits keeps all others waiting:**
    // accept, recv, recvfrom and send on a socket that is not set to non-blocking. A failed call answers -1; errno tells why.
    //
    // A call takes ReplyTime, and ReplyTimePerByte for each byte of its answer. The defaults suit a UART that takes no time.
    // platforms/boards/wio_terminal_wifi_timing.repl has the values measured on a board.
    //
    // Sockets are sockets of the host, on the loopback interface only: whatever address the firmware asks for, the traffic
    // goes to 127.0.0.1. Nothing reaches the network, however the firmware is configured. MapPort sends a port to another one of
    // the host. Sockets that the firmware binds are on ListenAddress, also a loopback address, at the same port or that of
    // MapListenPort. Who connects from 127.0.0.N is 192.168.77.N for the firmware. The host answers in its own time, not in
    // virtual time.
    //
    // Or on a network of its own, in a container without any other: UseInterface. Then addresses and ports are not changed, sockets
    // are on that interface, and its address comes from a real DHCP client.
    //
    // Faults: Hung (no answers until CHIP_EN goes low), DamageReplies, ResetConnections, DropConnection.
    public class RTL8720_ERPC : IUART, IGPIOReceiver, IDisposable
    {
        public RTL8720_ERPC(IMachine machine)
        {
            // Replies are sent from a timer, not from within the write of the request
            replyTimer = new LimitTimer(machine.ClockSource, 1000000000, this, "reply", 1, Direction.Ascending,
                enabled: false, workMode: WorkMode.OneShot, eventEnabled: true);
            replyTimer.LimitReached += ReplyTimerExpired;
            scanTimer = new LimitTimer(machine.ClockSource, 1000, this, "scan", 300, Direction.Ascending,
                workMode: WorkMode.OneShot, eventEnabled: true);
            scanTimer.LimitReached += () =>
            {
                lock(sync)
                {
                    scanning = false;
                }
            };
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
            lock(sync)
            {
                powered = value;
                if(!value)
                {
                    PowerDown();
                }
            }
        }

        public void WriteChar(byte value)
        {
            lock(sync)
            {
                Accept(value);
            }
        }

        private void Accept(byte value)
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
            lock(sync)
            {
                connectedTo = null;
                StopDhcp();
                CloseSockets();
            }
        }

        // All TCP connections end with a reset, for both sides. Listening sockets stay
        public void ResetConnections()
        {
            lock(sync)
            {
                foreach(var socket in sockets.Values.Where(x => x.IsConnected))
                {
                    socket.IsReset = true;
                    socket.Host.LingerState = new LingerOption(true, 0);
                    socket.Host.Close();
                }
            }
        }

        // The next replies arrive with a wrong bit
        public void DamageReplies(uint count)
        {
            repliesToDamage = count;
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

        // A socket that the firmware binds to this port gets another port of the host; 0: a free one, see HostPort
        public void MapListenPort(ushort port, ushort hostPort)
        {
            listenPortMap[port] = hostPort;
        }

        // Where on the host the firmware's port is now, 0 if nothing is bound to it
        public int HostPort(ushort port)
        {
            lock(sync)
            {
                var socket = sockets.Values.FirstOrDefault(x => x.BoundPort == port && !x.IsConnected && !x.IsReset);
                return socket == null ? 0 : ((IPEndPoint)socket.Host.LocalEndPoint).Port;
            }
        }

        // For the sockets that the firmware binds. Several machines can have the same ports on 127.0.0.2, 127.0.0.3, ...
        public string ListenAddress
        {
            get => listenAddress.ToString();
            set
            {
                if(!IPAddress.TryParse(value, out var address) || address.AddressFamily != AddressFamily.InterNetwork || !IPAddress.IsLoopback(address))
                {
                    throw new RecoverableException("Only addresses of the loopback interface, 127.x.x.x: the emulated firmware stays on this machine");
                }
                listenAddress = address;
            }
        }

        // The radio is this interface, whose other end is the network it joins. `dhcpClient`: a program that is run as
        // `dhcpClient INTERFACE start NAME`, which ends with 0 when the interface has an address and then keeps it, and as
        // `dhcpClient INTERFACE stop`, which takes it away.
        //
        // Only in a container, and only where there is no interface but this one: on a computer the firmware would be in its network.
        public void UseInterface(string name, string dhcpClient)
        {
            var others = NetworkInterface.GetAllNetworkInterfaces().Select(x => x.Name).Where(x => x != name && x != "lo").ToArray();
            if(!File.Exists("/.dockerenv") || others.Length > 0 || FindInterface(name) == null)
            {
                throw new RecoverableException($"Only in a container where {name} is the only network interface: the emulated firmware stays there");
            }
            lock(sync)
            {
                this.dhcpClient = dhcpClient;
                interfaceName = name;
            }
        }

        // Microseconds from the last byte of a request to the first of its reply
        public uint ReplyTime { get; set; } = 1000;

        // Nanoseconds, in addition
        public uint ReplyTimePerByte { get; set; }

        // It takes requests, but does not answer. Ends when CHIP_EN goes low
        public bool Hung { get; set; }

        // The name that the firmware gave for DHCP
        public string HostName => hostName;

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
            requests.Clear();
            current = null;
            reply = null;
            Hung = false;
            repliesToDamage = 0;
            hostName = "";
            lastConnectError = 0;
            error = 0;
            replyTimer.Enabled = false;
            scanTimer.Enabled = false;
            scanning = false;
            scanned = false;
            wifiOn = false;
            DropConnection();
        }

        private void HandleMessage(byte[] message)
        {
            if(message[0] != Invocation)
            {
                this.Log(LogLevel.Debug, "Message of type {0} for {1}/{2}", message[0], (Service)message[2], message[1]);
                return;
            }
            RequestsHandled++;
            requests.Enqueue(message);
            if(current == null)
            {
                StartNextRequest();
            }
        }

        private void StartNextRequest()
        {
            current = null;
            if(requests.Count > 0)
            {
                current = requests.Dequeue();
                waited = 0;
                alreadySent = 0;
                StartReplyTimer(ReplyTime * 1000UL);
            }
        }

        private void StartReplyTimer(ulong nanoseconds)
        {
            replyTimer.Enabled = false;
            replyTimer.Limit = Math.Max(nanoseconds, 1);
            replyTimer.Value = 0;
            replyTimer.Enabled = true;
        }

        private void ReplyTimerExpired()
        {
            byte[] frame;
            lock(sync)
            {
                if(Hung || current == null)
                {
                    // It stays as it is until the power goes
                    return;
                }
                if(reply == null)
                {
                    if(!TryExecuteCurrent(out reply))
                    {
                        waited++;
                        StartReplyTimer(Millisecond);
                        return;
                    }
                    if(reply == null)
                    {
                        StartNextRequest();
                        return;
                    }
                    if(ReplyTimePerByte != 0)
                    {
                        StartReplyTimer((ulong)(FrameHeaderSize + reply.Length) * ReplyTimePerByte);
                        return;
                    }
                }
                frame = BitConverter.GetBytes((ushort)reply.Length).Concat(BitConverter.GetBytes(Crc16(reply))).Concat(reply).ToArray();
                if(repliesToDamage > 0)
                {
                    repliesToDamage--;
                    frame[frame.Length - 1] ^= 0x10;
                }
                reply = null;
                StartNextRequest();
            }
            foreach(var b in frame)
            {
                CharReceived?.Invoke(b);
            }
        }

        // False: the call waits. No reply: the call is not known, or damaged
        private bool TryExecuteCurrent(out byte[] message)
        {
            message = null;
            var request = current[1];
            var service = (Service)current[2];
            byte[] results;
            try
            {
                results = Execute(service, request, new Reader(current.Skip(MessageHeaderSize).ToArray()));
            }
            catch(IndexOutOfRangeException)
            {
                this.Log(LogLevel.Warning, "{0} request {1}: arguments are too short", service, request);
                return true;
            }
            if(results == Waiting)
            {
                return false;
            }
            if(results == null)
            {
                this.Log(LogLevel.Warning, "{0} request {1} is not modelled, no reply", service, request);
                return true;
            }
            message = new byte[] { Reply, request, (byte)service, current[3] }.Concat(current.Skip(4).Take(4)).Concat(results).ToArray();
            return true;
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
                    return ExecuteTcpIp(request, arguments);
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
                case 19: // signal strength of the access point, status
                    var joined = accessPoints.FirstOrDefault(x => x.Ssid == connectedTo);
                    return BitConverter.GetBytes((int)(joined?.Signal ?? 0)).Concat(Result(joined != null ? 0 : -1)).ToArray();
                case 27: // on
                    // 1 = was already running
                    var status = wifiOn ? 1 : 0;
                    wifiOn = true;
                    return Result(status);
                case 28: // off
                    wifiOn = false;
                    DropConnection();
                    return Result(0);
                case 49: // why the last connection failed
                    return Result(lastConnectError);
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
            lastConnectError = accessPoint == null ? NoSuchNetwork : accessPoint.Password != password ? WrongPassword : 0;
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

        private byte[] ExecuteTcpIp(byte request, Reader arguments)
        {
            switch(request)
            {
                case 1: // adapter init
                    return Result(0);
                case 7: // address, netmask, gateway
                    var information = !hasAddress ? new byte[12] : interfaceName != null ? GetInterfaceAddress()
                        : new byte[] { 192, 168, 77, 2, 255, 255, 255, 0 }.Concat(Gateway.GetAddressBytes()).ToArray();
                    return BitConverter.GetBytes(information.Length).Concat(information).Concat(Result(0)).ToArray();
                case 13: // DHCP client start
                    if(interfaceName != null && connectedTo != null)
                    {
                        dhcpStart = dhcpStart ?? RunDhcpClient("start", hostName);
                        if(!dhcpStart.HasExited)
                        {
                            return Waiting;
                        }
                        hasAddress = dhcpStart.ExitCode == 0;
                        dhcpStart = null;
                    }
                    else
                    {
                        hasAddress = connectedTo != null;
                    }
                    return Result(hasAddress ? 0 : -1);
                case 14: // DHCP client stop
                    StopDhcp();
                    CloseSockets();
                    return Result(0);
                case 15: // set the host name
                    arguments.ReadUInt32(); // interface
                    hostName = arguments.ReadString();
                    return Result(0);
                case 16: // the host name
                    var name = Encoding.UTF8.GetBytes(hostName);
                    return BitConverter.GetBytes(name.Length).Concat(name).Concat(Result(0)).ToArray();
            }
            return null;
        }

        private void StopDhcp()
        {
            hasAddress = false;
            if(interfaceName != null)
            {
                dhcpStart = null;
                if(!RunDhcpClient("stop").WaitForExit(5000))
                {
                    this.Log(LogLevel.Error, "{0} stop does not end", dhcpClient);
                }
            }
        }

        private Process RunDhcpClient(params string[] arguments)
        {
            var start = new ProcessStartInfo(dhcpClient) { UseShellExecute = false };
            foreach(var argument in arguments.Prepend(interfaceName))
            {
                start.ArgumentList.Add(argument);
            }
            return Process.Start(start);
        }

        private static NetworkInterface FindInterface(string name)
        {
            return NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(x => x.Name == name);
        }

        // Address, netmask, gateway. The DHCP client can change them at any time, or take them away
        private byte[] GetInterfaceAddress()
        {
            var properties = FindInterface(interfaceName)?.GetIPProperties();
            var address = properties?.UnicastAddresses.FirstOrDefault(x => x.Address.AddressFamily == AddressFamily.InterNetwork);
            if(address == null)
            {
                return new byte[12];
            }
            var gateway = properties.GatewayAddresses.Select(x => x.Address).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork);
            return address.Address.GetAddressBytes().Concat(address.IPv4Mask.GetAddressBytes()).Concat((gateway ?? IPAddress.Any).GetAddressBytes()).ToArray();
        }

        private byte[] ExecuteLwIp(byte request, Reader arguments)
        {
            switch(request)
            {
                case 1: // accept. The address of the caller does not come back: getpeername has it
                    var accepted = WithSocket(arguments, AcceptConnection);
                    return accepted == null ? Waiting : BitConverter.GetBytes((uint)SockAddrSize).Concat(Result(accepted.Value)).ToArray();
                case 2: // bind
                    return Result(WithSocket(arguments, socket => Bind(socket, arguments)).Value);
                case 3: // shutdown: 0 = no more receiving, 1 = no more sending, 2 = both
                    return Result(WithSocket(arguments, socket =>
                    {
                        socket.Host.Shutdown((SocketShutdown)Math.Min(arguments.ReadUInt32(), 2));
                        return 0;
                    }).Value);
                case 4: // getpeername
                    return Address(arguments, socket => ToGuest(socket.Host.RemoteEndPoint as IPEndPoint ?? throw new SocketException((int)SocketError.NotConnected)));
                case 5: // getsockname
                    return Address(arguments, socket => new IPEndPoint(interfaceName == null ? Station : new IPAddress(GetInterfaceAddress().Take(4).ToArray()), socket.BoundPort));
                case 7: // setsockopt
                    return Result(WithSocket(arguments, socket => SetOption(socket, arguments)).Value);
                case 8: // close
                    return Result(CloseSocket(arguments.ReadInt32()));
                case 10: // listen
                    return Result(WithSocket(arguments, socket =>
                    {
                        socket.Host.Listen(arguments.ReadInt32());
                        this.Log(LogLevel.Info, "Port {0} is at {1}", socket.BoundPort, socket.Host.LocalEndPoint);
                        return 0;
                    }).Value);
                case 11: // bytes that can be read
                    return Result(WithSocket(arguments, socket => socket.Host.Available).Value);
                case 9: // connect
                    return Result(WithSocket(arguments, socket => ConnectSocket(socket, arguments)).Value);
                case 12: // recv
                    return Receive(arguments, false);
                case 14: // recvfrom
                    return Receive(arguments, true);
                case 15: // send
                    var sent = WithSocket(arguments, socket => Send(socket, arguments));
                    return sent == null ? Waiting : Result(sent.Value);
                case 17: // sendto
                    return Result(WithSocket(arguments, socket => SendTo(socket, arguments)).Value);
                case 18: // socket
                    return Result(OpenSocket(arguments.ReadInt32(), arguments.ReadInt32()));
                case 23: // fcntl
                    return Result(WithSocket(arguments, socket => ControlSocket(socket, arguments)).Value);
                case 24: // errno
                    return Result(error);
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
            return AddSocket(new GuestSocket { Host = host, IsStream = type == SockStream });
        }

        private int AddSocket(GuestSocket socket)
        {
            socket.Host.Blocking = false;
            var descriptor = 0;
            while(sockets.ContainsKey(descriptor))
            {
                descriptor++;
            }
            sockets.Add(descriptor, socket);
            return descriptor;
        }

        private int CloseSocket(int descriptor)
        {
            if(!sockets.TryGetValue(descriptor, out var socket))
            {
                error = BadDescriptor;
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

        // The first argument is the socket. A failure is -1, as from lwIP. Nothing (null), only from actions that can wait: not yet.
        private int? WithSocket(Reader arguments, Func<GuestSocket, int?> action)
        {
            var descriptor = arguments.ReadInt32();
            if(!sockets.TryGetValue(descriptor, out var socket))
            {
                this.Log(LogLevel.Debug, "Socket {0} is not open", descriptor);
                error = BadDescriptor;
                return -1;
            }
            if(socket.IsReset)
            {
                error = ConnectionReset;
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
                error = Errors.TryGetValue(e.SocketErrorCode, out var number) ? number : InputOutputError;
                return -1;
            }
        }

        // An action that has to wait for the host. `timeout` in milliseconds of virtual time, 0 = none
        private int? OrWait(bool canWait, uint timeout, Func<int> action)
        {
            try
            {
                return action();
            }
            catch(SocketException e) when(e.SocketErrorCode == SocketError.WouldBlock && canWait && (timeout == 0 || waited < timeout))
            {
                return null;
            }
        }

        private int? Bind(GuestSocket socket, Reader arguments)
        {
            var port = arguments.ReadAddress().Port;
            if(interfaceName != null)
            {
                // Whatever address it has, now and later
                socket.Host.Bind(new IPEndPoint(IPAddress.Any, port));
                socket.BoundPort = ((IPEndPoint)socket.Host.LocalEndPoint).Port;
                return 0;
            }
            socket.Host.Bind(new IPEndPoint(listenAddress, listenPortMap.TryGetValue((ushort)port, out var hostPort) ? hostPort : port));
            // 0: any port, and the host has chosen it
            socket.BoundPort = port != 0 ? port : ((IPEndPoint)socket.Host.LocalEndPoint).Port;
            return 0;
        }

        private int? AcceptConnection(GuestSocket listener)
        {
            return OrWait(!listener.IsNonBlocking, 0, () =>
            {
                var host = listener.Host.Accept();
                host.NoDelay = true;
                // As with lwIP, it is blocking, whatever the listening socket is
                var descriptor = AddSocket(new GuestSocket { Host = host, IsStream = true, IsConnected = true, BoundPort = listener.BoundPort });
                this.Log(LogLevel.Info, "Port {0}: {1} is connected as socket {2}", listener.BoundPort, host.RemoteEndPoint, descriptor);
                return descriptor;
            });
        }

        private int? Send(GuestSocket socket, Reader arguments)
        {
            var data = arguments.ReadBinary();
            var canWait = !socket.IsNonBlocking && (arguments.ReadInt32() & DontWait) == 0;
            return OrWait(canWait, 0, () =>
            {
                do
                {
                    alreadySent += CountSent(socket.Host.Send(data, alreadySent, data.Length - alreadySent, SocketFlags.None));
                }
                while(canWait && alreadySent < data.Length);
                return alreadySent;
            });
        }

        private int? ControlSocket(GuestSocket socket, Reader arguments)
        {
            switch(arguments.ReadInt32())
            {
                case GetFlags:
                    return socket.IsNonBlocking ? NonBlocking : 0;
                case SetFlags:
                    socket.IsNonBlocking = (arguments.ReadInt32() & NonBlocking) != 0;
                    return 0;
            }
            error = InvalidArgument;
            return -1;
        }

        // Keep-alive goes to the host's socket, where `ss -o` shows it. The other options have no equivalent worth passing on.
        private int? SetOption(GuestSocket socket, Reader arguments)
        {
            var level = arguments.ReadInt32();
            var option = arguments.ReadInt32();
            var value = arguments.ReadBinary();
            if(value.Length < 4 || !socket.IsStream)
            {
                return 0;
            }
            var number = BitConverter.ToInt32(value, 0);
            if(level == SocketLevel && option == KeepAlive)
            {
                socket.Host.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, number);
            }
            else if(level == TcpLevel)
            {
                switch(option)
                {
                    case KeepAliveIdleMilliseconds:
                        socket.Host.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, Math.Max(1, number / 1000));
                        break;
                    case KeepAliveIdle:
                        socket.Host.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, number);
                        break;
                    case KeepAliveInterval:
                        socket.Host.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, number);
                        break;
                    case KeepAliveCount:
                        socket.Host.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, number);
                        break;
                }
            }
            return 0;
        }

        // Answer with an address: the address, its length, status
        private byte[] Address(Reader arguments, Func<GuestSocket, IPEndPoint> get)
        {
            var address = new IPEndPoint(IPAddress.Any, 0);
            var result = WithSocket(arguments, socket =>
            {
                address = get(socket);
                return 0;
            });
            return BitConverter.GetBytes((uint)SockAddrSize).Concat(ToBytes(address)).Concat(BitConverter.GetBytes((uint)SockAddrSize)).Concat(Result(result.Value)).ToArray();
        }

        private static byte[] ToBytes(IPEndPoint address)
        {
            return new byte[] { SockAddrSize, AfInet, (byte)(address.Port >> 8), (byte)address.Port }
                .Concat(address.Address.GetAddressBytes()).Concat(new byte[8]).ToArray();
        }

        private int? ConnectSocket(GuestSocket socket, Reader arguments)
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
            socket.IsConnected = true;
            this.Log(LogLevel.Info, "Connected to {0}, asked for {1}", host, guest);
            return 0;
        }

        private int? SendTo(GuestSocket socket, Reader arguments)
        {
            var data = arguments.ReadBinary();
            arguments.ReadInt32(); // flags
            var guest = arguments.ReadAddress();
            if(interfaceName != null)
            {
                return CountSent(socket.Host.SendTo(data, guest));
            }
            if(!socket.Callers.TryGetValue(guest, out var host))
            {
                host = ToHost(guest);
                // An answer has to come from the address the firmware sent to
                socket.Peers[host.Port] = guest;
            }
            return CountSent(socket.Host.SendTo(data, host));
        }

        private byte[] Receive(Reader arguments, bool withAddress)
        {
            var data = new byte[0];
            var from = new IPEndPoint(IPAddress.Any, 0);
            var result = WithSocket(arguments, socket =>
            {
                var buffer = new byte[Math.Min(arguments.ReadUInt32(), MaximumReceiveSize)];
                var canWait = !socket.IsNonBlocking && (arguments.ReadInt32() & DontWait) == 0;
                if(withAddress)
                {
                    arguments.ReadUInt32(); // size of the address
                }
                var timeout = arguments.ReadUInt32();
                int count;
                if(socket.IsStream)
                {
                    var received = OrWait(canWait, timeout, () => socket.Host.Receive(buffer));
                    if(received == null)
                    {
                        return null;
                    }
                    count = received.Value;
                }
                else
                {
                    if(!socket.Host.IsBound)
                    {
                        error = InvalidArgument;
                        return -1;
                    }
                    EndPoint sender = new IPEndPoint(IPAddress.Any, 0);
                    try
                    {
                        var received = OrWait(canWait, timeout, () => socket.Host.ReceiveFrom(buffer, ref sender));
                        if(received == null)
                        {
                            return null;
                        }
                        count = received.Value;
                    }
                    catch(SocketException e) when(e.SocketErrorCode == SocketError.MessageSize)
                    {
                        // The rest of a longer datagram is lost, as with lwIP
                        count = buffer.Length;
                    }
                    var caller = (IPEndPoint)sender;
                    if(interfaceName != null)
                    {
                        from = caller;
                    }
                    else if(!socket.Peers.TryGetValue(caller.Port, out from))
                    {
                        // Somebody the firmware has not written to. Its answer goes back there, whatever MapPort says
                        from = ToGuest(caller);
                        socket.Callers[from] = caller;
                    }
                }
                data = buffer.Take(count).ToArray();
                BytesReceived += (ulong)count;
                return count;
            });
            if(result == null)
            {
                return Waiting;
            }
            IEnumerable<byte> reply = BitConverter.GetBytes(data.Length).Concat(data);
            if(withAddress)
            {
                var address = ToBytes(from);
                reply = reply.Concat(BitConverter.GetBytes(address.Length)).Concat(address).Concat(BitConverter.GetBytes(address.Length));
            }
            return reply.Concat(Result(result.Value)).ToArray();
        }

        private int CountSent(int count)
        {
            BytesSent += (ulong)count;
            return count;
        }

        // 127.0.0.1 is the gateway. Others are in the firmware's network, so that it can tell them apart
        private IPEndPoint ToGuest(IPEndPoint host)
        {
            if(interfaceName != null)
            {
                return host;
            }
            var address = Gateway.GetAddressBytes();
            address[3] = host.Address.GetAddressBytes()[3];
            return new IPEndPoint(new IPAddress(address), host.Port);
        }

        // Makes an address of the host for what the firmware sends: always loopback. The other one is ListenAddress
        private IPEndPoint ToHost(IPEndPoint guest)
        {
            if(interfaceName != null)
            {
                return guest;
            }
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
        // Requests that have to wait, the one that is worked on, and its answer
        private readonly Queue<byte[]> requests = new Queue<byte[]>();
        private byte[] current;
        private byte[] reply;
        // Of the current request: milliseconds, and bytes
        private uint waited;
        private int alreadySent;
        private uint repliesToDamage;
        private string hostName = "";
        private int lastConnectError;
        // errno of the last call that failed
        private int error;
        // Not null: see UseInterface
        private string interfaceName;
        private string dhcpClient;
        [Transient]
        private Process dhcpStart;
        private IPAddress listenAddress = IPAddress.Loopback;
        private readonly List<AccessPoint> accessPoints = new List<AccessPoint>();
        [Transient]
        private readonly Dictionary<int, GuestSocket> sockets = new Dictionary<int, GuestSocket>();
        private readonly Dictionary<ushort, ushort> portMap = new Dictionary<ushort, ushort>();
        private readonly Dictionary<ushort, ushort> listenPortMap = new Dictionary<ushort, ushort>();
        private readonly LimitTimer replyTimer;
        private readonly LimitTimer scanTimer;
        // The monitor, the CPU's thread
        private readonly object sync = new object();

        private const ulong Millisecond = 1000000;
        private const int NoSuchNetwork = 1;
        private const int WrongPassword = 3;
        private const int DontWait = 0x08;
        private const int GetFlags = 3;
        private const int SetFlags = 4;
        private const int NonBlocking = 1;
        private const int SocketLevel = 0xFFF;
        private const int KeepAlive = 8;
        private const int TcpLevel = 6;
        private const int KeepAliveIdleMilliseconds = 2;
        private const int KeepAliveIdle = 3;
        private const int KeepAliveInterval = 4;
        private const int KeepAliveCount = 5;
        // errno, from lwIP's errno.h
        private const int InputOutputError = 5;
        private const int BadDescriptor = 9;
        private const int InvalidArgument = 22;
        private const int ConnectionReset = 104;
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

        // Instead of an answer: the call has to wait
        private static readonly byte[] Waiting = new byte[0];

        private static readonly IPAddress Gateway = new IPAddress(new byte[] { 192, 168, 77, 1 });
        private static readonly IPAddress Station = new IPAddress(new byte[] { 192, 168, 77, 2 });

        private static readonly Dictionary<SocketError, int> Errors = new Dictionary<SocketError, int>
        {
            { SocketError.WouldBlock, 11 },
            { SocketError.InvalidArgument, InvalidArgument },
            { SocketError.Shutdown, 32 },
            { SocketError.AddressAlreadyInUse, 98 },
            { SocketError.ConnectionAborted, 103 },
            { SocketError.ConnectionReset, ConnectionReset },
            { SocketError.NotConnected, 107 },
            { SocketError.TimedOut, 110 },
            { SocketError.ConnectionRefused, 111 },
        };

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
            public bool IsConnected;
            public bool IsNonBlocking;
            // By ResetConnections: Host is closed
            public bool IsReset;
            // As the firmware knows it, 0 = not bound
            public int BoundPort;
            // port of the host -> address the firmware used
            public readonly Dictionary<int, IPEndPoint> Peers = new Dictionary<int, IPEndPoint>();
            // address the firmware sees -> who sent a datagram without being asked
            public readonly Dictionary<IPEndPoint, IPEndPoint> Callers = new Dictionary<IPEndPoint, IPEndPoint>();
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
