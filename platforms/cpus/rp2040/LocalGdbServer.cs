using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Sockets;
using Antmicro.Renode.Utilities;
using Antmicro.Renode.Utilities.GDB;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // machine StartLocalGdbServer 3333
    // Renode's GDB server listens on all network interfaces, and has no setting for that. This starts it, and moves it to 127.0.0.1
    // before anyone can use it. It reaches into private fields of Renode: if they are renamed, it stops the server and says so.
    public static class LocalGdbServer
    {
        public static void StartLocalGdbServer(this IMachine machine, int port, bool autostartEmulation = false)
        {
            machine.StartGdbServer(port, autostartEmulation);
            try
            {
                var stubs = (IDictionary)Get(machine, "gdbStubs");
                var terminal = ((GdbStub)stubs[port]).Terminal;
                terminal.Stop();
                var socket = SocketsManager.Instance.AcquireSocket(null, AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp,
                    new IPEndPoint(IPAddress.Loopback, port), listeningBacklog: 1, nameAppendix: "GDB");
                Field(terminal, "server").SetValue(terminal, socket);
                Field(terminal, "stopRequested").SetValue(terminal, false);
                var body = terminal.GetType().GetMethod("ListenerThreadBody", Private)
                    ?? throw new RecoverableException("no ListenerThreadBody");
                var thread = new Thread((ThreadStart)body.CreateDelegate(typeof(ThreadStart), terminal))
                {
                    IsBackground = true,
                    Name = "GDB server",
                };
                Field(terminal, "listenerThread").SetValue(terminal, thread);
                thread.Start();
            }
            catch(System.Exception e)
            {
                machine.StopGdbServer(port);
                throw new RecoverableException($"Could not bind the GDB server to 127.0.0.1: {e.Message}");
            }
        }

        private static object Get(object target, string name)
        {
            return Field(target, name).GetValue(target);
        }

        private static FieldInfo Field(object target, string name)
        {
            return target.GetType().GetField(name, Private) ?? throw new RecoverableException($"no field {name} in {target.GetType().Name}");
        }

        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    }
}
