using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Time;
using Antmicro.Renode.Peripherals.Timers;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // The other end of an OpenTherm bus, at the level of the MCU pins (OpenTherm 2.2, chapters 3 and 4).
    // Not a model of a particular device and not part of the board: it stands for the adapter plus a boiler
    // (answers requests) or a room thermostat (sends requests).
    //
    // GPIO input 0:  the firmware's TX pin.    GPIO output 0: the firmware's RX pin.
    // InputIdleHigh / OutputIdleHigh: level of the pin while the bus is idle; adapters differ and most invert.
    //
    // Simulate = true lets a boiler heat (BoilerThermalModel.cs, include it first): it takes CH/DHW enable from the status
    // exchange and the setpoints from IDs 1 and 56, and provides the slave status, IDs 17, 19, 25, 26, 28, 116, 120 and 123.
    // Otherwise the values stay as they are set.
    //
    // Frame: start bit 1, 32 bits MSB first, stop bit 1; Manchester coded with 1 ms per bit, a 1 is active -> idle.
    public class OpenThermPeer : IPeripheral, IGPIOReceiver, INumberedGPIOOutput
    {
        public OpenThermPeer(IMachine machine, bool isThermostat = false, bool inputIdleHigh = true, bool outputIdleHigh = false)
        {
            this.machine = machine;
            IsThermostat = isThermostat;
            InputIdleHigh = inputIdleHigh;
            this.outputIdleHigh = outputIdleHigh;
            Connections = new ReadOnlyDictionary<int, IGPIO>(new Dictionary<int, IGPIO> { { 0, new GPIO() } });

            // Time since the last mid-bit edge; the limit ends a frame that stopped
            receiveTimer = new LimitTimer(machine.ClockSource, 1000000, this, "receive", ReceiveTimeout, Direction.Ascending,
                workMode: WorkMode.OneShot, eventEnabled: true);
            receiveTimer.LimitReached += OnReceiveTimeout;
            transmitTimer = new LimitTimer(machine.ClockSource, 1000000, this, "transmit", HalfBit, Direction.Ascending,
                eventEnabled: true);
            transmitTimer.LimitReached += TransmitHalfBit;
            delayTimer = new LimitTimer(machine.ClockSource, 1000, this, "delay", 1, Direction.Ascending,
                workMode: WorkMode.OneShot, eventEnabled: true);
            delayTimer.LimitReached += OnDelayPassed;

            simulationTimer = new LimitTimer(machine.ClockSource, 1000, this, "simulation", (ulong)(BoilerThermalModel.Step * 1000),
                Direction.Ascending, eventEnabled: true);
            simulationTimer.LimitReached += AdvanceSimulation;

            // Boiler data; a request for any other ID is answered with UNKNOWN-DATAID
            values = new Dictionary<int, ushort>
            {
                { 0, 0x0000 },   // status: the low byte is the slave status
                { 3, 0x0100 },   // slave configuration: DHW present
                { 5, 0x0000 },   // no fault
                { 17, 0x0000 },  // relative modulation level
                { 18, 0x0180 },  // CH water pressure 1.5 bar
                { 25, 0x2A80 },  // boiler water temperature 42.5
                { 26, 0x3000 },  // DHW temperature 48.0
                { 28, 0x2340 },  // return water temperature 35.25
                { 48, 0x3C28 },  // DHW setpoint bounds 60 / 40
                { 49, 0x501E },  // CH setpoint bounds 80 / 30
                { 56, 0x3200 },  // DHW setpoint 50.0
                { 57, 0x5000 },  // max CH setpoint 80.0
            };
            // Thermostat requests, sent in turn: status with CH enabled, CH setpoint 45.0, boiler temperature
            requests = new List<uint> { MakeFrame(0, 0, 0x0100), MakeFrame(1, 1, 0x2D00), MakeFrame(0, 25, 0) };
            Reset();
        }

        // A reset of the machine is one of the firmware's board: the boiler stays as warm as it is
        public void Reset()
        {
            receiveTimer.Enabled = false;
            transmitTimer.Enabled = false;
            delayTimer.Enabled = false;
            receiving = false;
            waitingForAnswer = false;
            transmitted = null;
            Drive(false);
            if(IsThermostat)
            {
                StartDelay(RequestInterval);
            }
        }

        public void OnGPIO(int number, bool value)
        {
            var active = value != InputIdleHigh;
            if(!idleSeen)
            {
                // Before the firmware drives its pin the level means nothing
                idleSeen = !active;
                return;
            }
            if(active == lineActive)
            {
                return;
            }
            lineActive = active;
            if(!receiving)
            {
                if(active)
                {
                    // Start bit: its mid-bit edge comes half a bit from now
                    receiving = true;
                    receivedBits = 0;
                    received = 0;
                    receiveTimer.Limit = ReceiveTimeout;
                    receiveTimer.Value = HalfBit;
                    receiveTimer.Enabled = true;
                }
                return;
            }

            var sinceMidBit = receiveTimer.Value;
            if(sinceMidBit < MinimumMidBitGap)
            {
                // edge between two bits
                return;
            }
            receiveTimer.Value = 0;
            if(receivedBits > 0)
            {
                ShortestBit = Math.Min(ShortestBit, sinceMidBit);
                LongestBit = Math.Max(LongestBit, sinceMidBit);
            }
            var bit = active ? 0u : 1u;
            receivedBits++;
            if(receivedBits == 1 && bit == 0)
            {
                FailFrame("start bit is 0");
                return;
            }
            if(receivedBits > 1 && receivedBits < FrameBits)
            {
                received = (received << 1) | bit;
            }
            if(receivedBits == FrameBits)
            {
                receiveTimer.Enabled = false;
                receiving = false;
                if(bit == 0)
                {
                    FailFrame("stop bit is 0");
                    return;
                }
                HandleFrame(received);
            }
        }

        // Boiler: value returned for a data ID
        // While it simulates, IDs 25 and 26 set the temperature from which it goes on
        public void SetValue(int id, ushort value)
        {
            values[id] = value;
            if(id == 25)
            {
                boiler.Flow = boiler.Return = FromF88(value);
            }
            else if(id == 26)
            {
                boiler.Tank = FromF88(value);
            }
        }

        // Last value the firmware wrote to the ID, or the preset
        public ushort GetValue(int id)
        {
            if(!values.TryGetValue(id, out var value))
            {
                throw new RecoverableException($"No value for data ID {id}");
            }
            return value;
        }

        // Boiler: answer UNKNOWN-DATAID from now on
        public void RemoveValue(int id)
        {
            values.Remove(id);
        }

        // Parameter of the simulation, see ParameterSet in BoilerThermalModel.cs
        public void SetParameter(string name, double value)
        {
            AccessParameter(() =>
            {
                boiler.Parameters.Set(name, value);
                return value;
            });
        }

        public double GetParameter(string name)
        {
            return AccessParameter(() => boiler.Parameters.Get(name));
        }

        // The defaults shorten waiting: the heating loop and the pause between burns 6 times, cooling of the tank 20 times
        public void UseRealTimes()
        {
            SetParameter("ChSpeedup", 1);
            SetParameter("AntiCycleSpeedup", 1);
            SetParameter("DhwStandbySpeedup", 1);
        }

        // Thermostat: replaces the list of requests by this one. Message type 0 = READ-DATA, 1 = WRITE-DATA
        public void SetRequest(uint messageType, uint id, uint value)
        {
            requests.Clear();
            AddRequest(messageType, id, value);
        }

        public void AddRequest(uint messageType, uint id, uint value)
        {
            requests.Add(MakeFrame(messageType, id, value));
        }

        public void ResetStatistics()
        {
            FramesReceived = 0;
            FramesSent = 0;
            FrameErrors = 0;
            Glitches = 0;
            AnswerTimeouts = 0;
            ShortestBit = ulong.MaxValue;
            LongestBit = 0;
            LongestPause = 0;
            lastFrameAt = null;
        }

        // Writes a line for each request to a file, at once: virtual time in ms, time of the host in ms since 1970, request and
        // answer in hexadecimal; "-" if there was no answer. A reset of the machine does not end it
        public void RecordFrames(string path)
        {
            record?.Dispose();
            record = new StreamWriter(path) { AutoFlush = true };
        }

        public bool Simulate
        {
            get => simulationTimer.Enabled;
            set
            {
                if(value && IsThermostat)
                {
                    throw new RecoverableException("Only a boiler can simulate heating");
                }
                if(value && !Simulate)
                {
                    foreach(var id in SimulatedIds)
                    {
                        values.TryAdd(id, 0);
                    }
                    PublishSimulation();
                }
                simulationTimer.Enabled = value;
            }
        }

        // CH setpoint until the firmware writes ID 1
        public double InternalSetpoint
        {
            get => internalSetpoint;
            set
            {
                internalSetpoint = value;
                if(!values.ContainsKey(1))
                {
                    boiler.ChSetpoint = value;
                }
            }
        }

        // When the slave status has "CH mode": false = while the burner heats the CH loop, as in the reference;
        // true = as soon as the master enables CH, except during DHW
        public bool ChModeFollowsEnable { get; set; }

        // Hot water drawn from the tank in litres per minute
        public double TapFlow
        {
            get => boiler.TapFlow;
            set => boiler.TapFlow = value;
        }

        public bool Flame => boiler.Flame;

        public string BurnerPhase => boiler.Phase.ToString();

        // What the burner heats: None, Ch or Dhw
        public string Heating => boiler.Mode.ToString();

        // W
        public double BurnerPower => boiler.Power;

        public uint BurnerStarts => boiler.BurnerStarts;

        public double FlowTemperature => boiler.Flow;

        public double ReturnTemperature => boiler.Return;

        public double TankTemperature => boiler.Tank;

        public bool IsThermostat { get; }

        public bool InputIdleHigh { get; set; }

        public bool OutputIdleHigh
        {
            get => outputIdleHigh;
            set
            {
                outputIdleHigh = value;
                Drive(driving);
            }
        }

        // Boiler: time from the end of a request to the answer (20..800 ms allowed)
        public ulong AnswerDelay { get; set; } = 50;

        // Thermostat: pause between an answer (or a timeout) and the next request in ms
        public ulong RequestInterval { get; set; } = 900;

        // Error injection: the number of following requests to ignore, and of frames to send with wrong parity
        public int IgnoreRequests { get; set; }

        public int CorruptFrames { get; set; }

        public uint FramesReceived { get; private set; }

        // Milliseconds between two received frames, the most since ResetStatistics
        public ulong LongestPause { get; private set; }

        public uint FramesSent { get; private set; }

        // Received frames with a bad start or stop bit, parity or length
        public uint FrameErrors { get; private set; }

        // Active pulses too short to be a start bit
        public uint Glitches { get; private set; }

        public uint AnswerTimeouts { get; private set; }

        // Data IDs in the order they were received (last 64)
        public string LastIds => string.Join(" ", lastIds);

        public uint LastFrame { get; private set; }

        // Extremes of the received bit length in us; the specification allows 900..1150
        public ulong ShortestBit { get; private set; } = ulong.MaxValue;

        public ulong LongestBit { get; private set; }

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        private static double FromF88(ushort value)
        {
            return (short)value / 256.0;
        }

        // Reported with a resolution of 0.1, like the reference of the model does
        private static ushort ToF88(double value)
        {
            return (ushort)(short)Math.Round(Math.Round(value, 1) * 256);
        }

        private static uint MakeFrame(uint messageType, uint id, uint value)
        {
            var frame = ((messageType & 0x7) << 28) | ((id & 0xFF) << 16) | (value & 0xFFFF);
            return HasEvenParity(frame) ? frame : frame | (1u << 31);
        }

        private static bool HasEvenParity(uint frame)
        {
            var ones = 0;
            for(; frame != 0; frame &= frame - 1)
            {
                ones++;
            }
            return (ones & 1) == 0;
        }

        private static double AccessParameter(Func<double> access)
        {
            try
            {
                return access();
            }
            catch(ArgumentException e)
            {
                throw new RecoverableException(e.Message);
            }
        }

        private void AdvanceSimulation()
        {
            var flame = boiler.Flame;
            boiler.Advance();
            PublishSimulation();
            if(flame != boiler.Flame)
            {
                this.Log(LogLevel.Info, "Burner {0}, flow {1:F1}, setpoint {2:F1}, tank {3:F1}",
                    boiler.Flame ? $"on for {boiler.Mode}" : "off", boiler.Flow, boiler.ChSetpoint, boiler.Tank);
            }
        }

        private void PublishSimulation()
        {
            // Slave status: bit 1 CH mode, 2 DHW mode, 3 flame. The fault bits stay as they were set
            var chMode = boiler.Mode == BoilerThermalModel.HeatMode.Ch
                || (ChModeFollowsEnable && boiler.ChEnabled && boiler.Mode != BoilerThermalModel.HeatMode.Dhw);
            var status = (chMode ? 2 : 0) | (boiler.Mode == BoilerThermalModel.HeatMode.Dhw ? 4 : 0)
                | (boiler.Flame ? 8 : 0);
            values.TryGetValue(0, out var oldStatus);
            Publish(0, (ushort)((oldStatus & ~0xE) | status));
            Publish(17, ToF88(boiler.Modulation));
            Publish(19, ToF88(boiler.TapFlow));
            Publish(25, ToF88(boiler.Flow));
            Publish(26, ToF88(boiler.Tank));
            Publish(28, ToF88(boiler.Return));
            Publish(116, (ushort)boiler.BurnerStarts);
            Publish(120, (ushort)(boiler.BurnerSeconds / 3600));
            Publish(123, (ushort)(boiler.DhwBurnerSeconds / 3600));
        }

        // An ID taken away with RemoveValue stays unknown
        private void Publish(int id, ushort value)
        {
            if(values.ContainsKey(id))
            {
                values[id] = value;
            }
        }

        private void OnReceiveTimeout()
        {
            if(receivedBits == 0 && !lineActive)
            {
                // Shorter than half a bit: not the start of a frame. Real receivers filter it out
                receiving = false;
                Glitches++;
                this.Log(LogLevel.Debug, "Glitch on the line");
                return;
            }
            FailFrame($"stopped after {receivedBits} bits");
        }

        private void FailFrame(string reason)
        {
            receiveTimer.Enabled = false;
            receiving = false;
            FrameErrors++;
            this.Log(LogLevel.Warning, "Bad frame: {0}", reason);
        }

        private void HandleFrame(uint frame)
        {
            if(!HasEvenParity(frame))
            {
                FailFrame($"wrong parity in 0x{frame:X8}");
                return;
            }
            FramesReceived++;
            var at = machine.ElapsedVirtualTime.TimeElapsed.TotalMilliseconds;
            if(lastFrameAt.HasValue)
            {
                LongestPause = Math.Max(LongestPause, (ulong)(at - lastFrameAt.Value));
            }
            lastFrameAt = at;
            LastFrame = frame;
            var type = (frame >> 28) & 0x7;
            var id = (int)((frame >> 16) & 0xFF);
            var value = (ushort)frame;
            lastIds.Enqueue(id);
            if(lastIds.Count > 64)
            {
                lastIds.Dequeue();
            }
            this.Log(LogLevel.Debug, "Received {0} ID {1} value 0x{2:X4}", MessageTypes[type], id, value);

            if(IsThermostat)
            {
                if(!waitingForAnswer || type < 4)
                {
                    this.Log(LogLevel.Warning, "Unexpected frame 0x{0:X8}", frame);
                    return;
                }
                waitingForAnswer = false;
                StartDelay(RequestInterval);
                return;
            }

            if(type >= 4)
            {
                this.Log(LogLevel.Warning, "Not a request: 0x{0:X8}", frame);
                return;
            }
            if(IgnoreRequests > 0)
            {
                IgnoreRequests--;
                Record(at, frame, "-");
                return;
            }
            answer = Answer(type, id, value);
            Record(at, frame, $"{answer:X8}");
            StartDelay(AnswerDelay);
        }

        private uint Answer(uint type, int id, ushort value)
        {
            const uint ReadAck = 4, WriteAck = 5, DataInvalid = 6, UnknownId = 7;
            var known = values.TryGetValue(id, out var stored);
            if(type == 2)
            {
                return MakeFrame(DataInvalid, (uint)id, value);
            }
            if(type == 1)
            {
                if(!known && id != 1 && id != 2 && id != 14 && id != 16 && id != 24)
                {
                    return MakeFrame(UnknownId, (uint)id, value);
                }
                values[id] = value;
                if(id == 1)
                {
                    boiler.ChSetpoint = FromF88(value);
                }
                else if(id == 56)
                {
                    boiler.DhwSetpoint = FromF88(value);
                }
                return MakeFrame(WriteAck, (uint)id, value);
            }
            if(!known)
            {
                return MakeFrame(UnknownId, (uint)id, value);
            }
            if(id == 0)
            {
                boiler.ChEnabled = (value & 0x100) != 0;
                boiler.DhwEnabled = (value & 0x200) != 0;
            }
            // The status exchange returns the master's byte with the slave's
            return MakeFrame(ReadAck, (uint)id, id == 0 ? (uint)((value & 0xFF00) | (stored & 0xFF)) : stored);
        }

        private void Record(double at, uint request, string reply)
        {
            record?.WriteLine(FormattableString.Invariant($"{at:F0} {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} {request:X8} {reply}"));
        }

        private void StartDelay(ulong milliseconds)
        {
            delayTimer.Value = 0;
            delayTimer.Limit = Math.Max(1, milliseconds);
            delayTimer.Enabled = true;
        }

        private void OnDelayPassed()
        {
            if(!IsThermostat)
            {
                Transmit(answer);
                return;
            }
            if(waitingForAnswer)
            {
                AnswerTimeouts++;
                this.Log(LogLevel.Warning, "No answer to the request");
            }
            waitingForAnswer = true;
            Transmit(requests[nextRequest++ % requests.Count]);
            // The request takes 34 ms, an answer comes within 800 ms and takes 34 ms again
            StartDelay(AnswerTimeout);
        }

        private void Transmit(uint frame)
        {
            if(CorruptFrames > 0)
            {
                CorruptFrames--;
                frame ^= 1u << 31;
            }
            this.Log(LogLevel.Debug, "Sending {0} ID {1} value 0x{2:X4}", MessageTypes[(frame >> 28) & 0x7], (frame >> 16) & 0xFF, frame & 0xFFFF);
            var bits = new List<bool> { true };
            bits.AddRange(Enumerable.Range(0, 32).Select(x => ((frame >> (31 - x)) & 1) != 0));
            bits.Add(true);
            // 1 = active then idle, 0 = idle then active
            transmitted = bits.SelectMany(x => new[] { x, !x }).ToArray();
            position = 0;
            FramesSent++;
            Drive(transmitted[0]);
            transmitTimer.Value = 0;
            transmitTimer.Enabled = true;
        }

        private void TransmitHalfBit()
        {
            position++;
            if(position < transmitted.Length)
            {
                Drive(transmitted[position]);
                return;
            }
            transmitTimer.Enabled = false;
            Drive(false);
        }

        private void Drive(bool active)
        {
            driving = active;
            Connections[0].Set(active != outputIdleHigh);
        }

        private double internalSetpoint = 16;
        private bool outputIdleHigh;
        private bool driving;
        private bool lineActive;
        private bool idleSeen;
        private bool receiving;
        private int receivedBits;
        private uint received;
        private uint answer;
        private bool waitingForAnswer;
        private int nextRequest;
        private bool[] transmitted;
        private int position;

        private readonly BoilerThermalModel boiler = new BoilerThermalModel();
        private readonly LimitTimer simulationTimer;
        private readonly Dictionary<int, ushort> values;
        private readonly List<uint> requests;
        private readonly IMachine machine;
        private double? lastFrameAt;
        private StreamWriter record;
        private readonly Queue<int> lastIds = new Queue<int>();
        private readonly LimitTimer receiveTimer;
        private readonly LimitTimer transmitTimer;
        private readonly LimitTimer delayTimer;

        private const int FrameBits = 34;
        private const ulong HalfBit = 500;
        private const ulong MinimumMidBitGap = 750;
        private const ulong ReceiveTimeout = 1300;
        private const ulong AnswerTimeout = 900;

        private static readonly int[] SimulatedIds = { 0, 17, 19, 25, 26, 28, 116, 120, 123 };

        private static readonly string[] MessageTypes =
        {
            "READ-DATA", "WRITE-DATA", "INVALID-DATA", "reserved", "READ-ACK", "WRITE-ACK", "DATA-INVALID", "UNKNOWN-DATAID"
        };
    }
}
