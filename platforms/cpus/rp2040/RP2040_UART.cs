using System;
using System.Collections.Generic;

using Antmicro.Migrant;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.UART
{
    // UART (ARM PL011) with 32-byte FIFOs. Characters take as long as on the wire, so FIFO levels, the receive timeout and overruns
    // come out as on the chip.
    //
    // What is connected sends with WriteChar (or WriteString in the monitor). It normally uses the UART's own rate. With LineBaudRate
    // it has its own: the UART then samples the bits at its rate, and gets wrong characters and framing errors.
    //
    // The bits also show on the RX pin when the cores or the PIO read it, which is how a baud rate can be measured. They are worked
    // out when somebody looks: there are no pin interrupts for them. The TX pin only shows its idle level.
    //
    // Not modelled: flow control, modem lines, IrDA.
    public class RP2040_UART : RP2040_Peripheral, IUART
    {
        public RP2040_UART(IMachine machine, RP2040_Clocks clocks, RP2040_GPIO gpio, int txPin, int rxPin) : base(machine)
        {
            this.clocks = clocks;
            this.gpio = gpio;
            this.txPin = txPin;
            this.rxPin = rxPin;
            IRQ = new GPIO();
            time = new LimitTimer(machine.ClockSource, Nanoseconds, this, "time", direction: Direction.Ascending, enabled: true);
            transmitter = OneShot("transmitter", CharacterSent);
            line = OneShot("line", CharacterArrived);
            timeout = OneShot("receive timeout", () =>
            {
                if(received.Count > 0)
                {
                    raw |= ReceiveTimeout;
                    UpdateInterrupts();
                }
            });
            gpio.AddLivePin(rxPin, LineLevel);
            Reset();
        }

        // Resets the UART; what the other side is sending goes on
        public override void Reset()
        {
            lock(sync)
            {
                control = 0x300;
                lineControl = 0;
                integerDivider = 0;
                fractionalDivider = 0;
                levels = 0x12;
                mask = 0;
                raw = 0;
                status = 0;
                dmaControl = 0;
                lowPower = 0;
                overrun = false;
                received.Clear();
                toSend.Clear();
                shifting = null;
                transmitter.Enabled = false;
                timeout.Enabled = false;
                gpio.SetOutputs(RP2040_GPIO.UART, 1u << txPin, 1u << txPin);
                gpio.SetOutputEnables(RP2040_GPIO.UART, 1u << txPin, 1u << txPin);
                UpdateInterrupts();
            }
        }

        // From the other side of the line
        public void WriteChar(byte value)
        {
            lock(sync)
            {
                if(!connected)
                {
                    connected = true;
                    gpio.SetExternal(rxPin, true);
                }
                arriving.Enqueue(value);
                if(!lineBusy)
                {
                    StartFrame();
                }
            }
        }

        public void WriteString(string text)
        {
            foreach(var c in text)
            {
                WriteChar((byte)c);
            }
        }

        // Rate of what is connected; 0: the same as the UART's
        public uint LineBaudRate { get; set; }

        public uint BaudRate
        {
            get
            {
                var divider = 64UL * integerDivider + fractionalDivider;
                return divider == 0 ? 0 : (uint)(4UL * clocks.Peripheral / divider);
            }
        }

        public Bits StopBits => (lineControl & 8) != 0 ? Bits.Two : Bits.One;

        public Parity ParityBit => (lineControl & 2) == 0 ? Parity.None
            : (lineControl & 0x80) != 0 ? ((lineControl & 4) != 0 ? Parity.Forced0 : Parity.Forced1)
            : (lineControl & 4) != 0 ? Parity.Even : Parity.Odd;

        public ulong Overruns { get; private set; }

        public ulong FramingErrors { get; private set; }

        public GPIO IRQ { get; }

        [field: Transient]
        public event Action<byte> CharReceived;

        protected override uint Read(long register)
        {
            lock(sync)
            {
                switch(register)
                {
                case 0x00:
                    SyncTime();
                    return ReadData();
                case 0x04:
                    return status;
                case 0x18:
                    SyncTime();
                    return (shifting.HasValue ? 0x08u : 0) | (received.Count == 0 ? 0x10u : 0) | (toSend.Count >= Depth ? 0x20u : 0)
                        | (received.Count >= Depth ? 0x40u : 0) | (toSend.Count == 0 ? 0x80u : 0);
                case 0x20:
                    return lowPower;
                case 0x24:
                    return integerDivider;
                case 0x28:
                    return fractionalDivider;
                case 0x2C:
                    return lineControl;
                case 0x30:
                    return control;
                case 0x34:
                    return levels;
                case 0x38:
                    return mask;
                case 0x3C:
                    SyncTime();
                    return raw;
                case 0x40:
                    SyncTime();
                    return raw & mask;
                case 0x44:
                    return 0;
                case 0x48:
                    return dmaControl;
                default:
                    return register >= 0xFE0 ? Identification[(register - 0xFE0) / 4] : Unhandled(register);
                }
            }
        }

        protected override uint Peek(long register)
        {
            return register == 0 ? 0 : Read(register);
        }

        protected override uint WriteOneToClear(long register)
        {
            return register == 0x44 ? 0x7FFu : 0;
        }

        protected override void Write(long register, uint value)
        {
            lock(sync)
            {
                switch(register)
                {
                case 0x00:
                    SyncTime();
                    Send((byte)value);
                    break;
                case 0x04:
                    status = 0;
                    break;
                case 0x20:
                    lowPower = value & 0xFF;
                    break;
                case 0x24:
                    integerDivider = value & 0xFFFF;
                    break;
                case 0x28:
                    fractionalDivider = value & 0x3F;
                    break;
                case 0x2C:
                    lineControl = value & 0xFF;
                    gpio.SetOutputs(RP2040_GPIO.UART, 1u << txPin, (value & 1) != 0 ? 0 : 1u << txPin);
                    break;
                case 0x30:
                    if((value & 0xC006) != 0 && (control & 0xC006) == 0)
                    {
                        this.Log(LogLevel.Warning, "Flow control and IrDA are not modelled");
                    }
                    control = value & 0xFF87;
                    break;
                case 0x34:
                    levels = value & 0x3F;
                    UpdateReceiveLevel();
                    break;
                case 0x38:
                    mask = value & 0x7FF;
                    UpdateInterrupts();
                    break;
                case 0x44:
                    SyncTime();
                    raw &= ~value;
                    UpdateInterrupts();
                    break;
                case 0x48:
                    dmaControl = value & 7;
                    DmaChanged?.Invoke();
                    break;
                default:
                    Unhandled(register, value);
                    break;
                }
            }
        }

        // For the DMA controller: could it move something now?
        public bool TransmitRequest => (dmaControl & 2) != 0 && (control & 1) != 0 && toSend.Count < Depth;

        public bool ReceiveRequest => (dmaControl & 1) != 0 && received.Count > 0;

        public event Action DmaChanged;

        private uint ReadData()
        {
            if(received.Count == 0)
            {
                return 0;
            }
            var value = received.Dequeue();
            status = (value >> 8) & 0xF;
            if(received.Count == 0)
            {
                raw &= ~ReceiveTimeout;
                timeout.Enabled = false;
            }
            if(received.Count < ReceiveLevel)
            {
                raw &= ~ReceiveReady;
            }
            UpdateInterrupts();
            return value;
        }

        private void Send(byte value)
        {
            if((control & 0x101) != 0x101)
            {
                this.Log(LogLevel.Warning, "Character 0x{0:X2} written while the transmitter is off", value);
                return;
            }
            if(toSend.Count >= Depth)
            {
                this.Log(LogLevel.Warning, "Character 0x{0:X2} written to a full FIFO is lost", value);
                return;
            }
            toSend.Enqueue(value);
            if(toSend.Count > TransmitLevel)
            {
                raw &= ~TransmitReady;
            }
            if(!shifting.HasValue)
            {
                Shift();
            }
            UpdateInterrupts();
        }

        // The next character goes from the FIFO to the line. The interrupt comes when the FIFO passes its level, not while it is
        // below: drivers rely on that.
        private void Shift()
        {
            var before = toSend.Count;
            shifting = toSend.Dequeue();
            if(before > TransmitLevel && toSend.Count <= TransmitLevel)
            {
                raw |= TransmitReady;
            }
            Start(transmitter, FrameBits * BitTime);
            DmaChanged?.Invoke();
        }

        private void CharacterSent()
        {
            byte value;
            lock(sync)
            {
                value = shifting.Value;
                shifting = null;
                if(toSend.Count > 0)
                {
                    Shift();
                }
                UpdateInterrupts();
                if((control & 0x80) != 0)
                {
                    Receive(value, BaudRate);
                    return;
                }
            }
            if(!gpio.IsSelected(txPin, RP2040_GPIO.UART))
            {
                this.Log(LogLevel.Debug, "Character 0x{0:X2} sent, but GPIO{1} is not a UART pin", value, txPin);
                return;
            }
            CharReceived?.Invoke(value);
        }

        private void StartFrame()
        {
            lineBusy = true;
            current = arriving.Dequeue();
            var rate = LineBaudRate != 0 ? LineBaudRate : BaudRate != 0 ? BaudRate : 115200;
            lineRate = rate;
            lineStart = time.Value;
            Start(line, 10.0 * Nanoseconds / rate);
        }

        private void CharacterArrived()
        {
            lock(sync)
            {
                if((control & 0x80) == 0 && gpio.IsSelected(rxPin, RP2040_GPIO.UART))
                {
                    Receive(current, lineRate);
                }
                lineBusy = false;
                if(arriving.Count > 0)
                {
                    StartFrame();
                }
            }
        }

        // The level on the wire `position` bits after the falling edge of the start bit: 8 data bits, no parity, then idle
        private static bool WireLevel(byte value, double position)
        {
            var bit = (int)Math.Floor(position);
            return bit <= 0 ? false : bit > 8 || ((value >> (bit - 1)) & 1) != 0;
        }

        // Take a character from the line as the UART does, by a look at the middle of each of its own bits
        private void Receive(byte value, uint rate)
        {
            var baud = BaudRate;
            if((control & 0x201) != 0x201 || baud == 0)
            {
                this.Log(LogLevel.Debug, "Character 0x{0:X2} arrived while the receiver is off", value);
                return;
            }
            var ratio = (double)rate / baud;
            var dataBits = 5 + (int)((lineControl >> 5) & 3);
            uint character = 0;
            for(var i = 0; i < dataBits; i++)
            {
                character |= WireLevel(value, (i + 1.5) * ratio) ? 1u << i : 0;
            }
            var stop = dataBits + 1.5 + ((lineControl & 2) != 0 ? 1 : 0);
            uint flags = 0;
            if(!WireLevel(value, stop * ratio))
            {
                FramingErrors++;
                flags = character == 0 ? BreakError | FramingError : FramingError;
            }
            if(received.Count >= Depth)
            {
                Overruns++;
                overrun = true;
                raw |= OverrunError;
                UpdateInterrupts();
                return;
            }
            raw |= flags;
            // The overrun is reported with the first character after it
            received.Enqueue(character | (flags >> 7 << 8) | (overrun ? 0x800u : 0));
            overrun = false;
            Start(timeout, 32 * BitTime);
            UpdateReceiveLevel();
            DmaChanged?.Invoke();
        }

        private void UpdateReceiveLevel()
        {
            if(received.Count >= ReceiveLevel)
            {
                raw |= ReceiveReady;
            }
            UpdateInterrupts();
        }

        // For whoever reads the pin right now; null: nothing is being sent, the pin has its normal level
        private bool? LineLevel()
        {
            if(!lineBusy)
            {
                return null;
            }
            SyncTime();
            return lineBusy ? WireLevel(current, (time.Value - lineStart) * (double)lineRate / Nanoseconds) : (bool?)null;
        }

        private void UpdateInterrupts()
        {
            IRQ.Set((raw & mask) != 0);
        }

        private LimitTimer OneShot(string name, Action action)
        {
            var timer = new LimitTimer(machine.ClockSource, Nanoseconds, this, name, direction: Direction.Ascending, enabled: false,
                workMode: WorkMode.OneShot, eventEnabled: true);
            timer.LimitReached += action;
            return timer;
        }

        private static void Start(LimitTimer timer, double nanoseconds)
        {
            timer.Enabled = false;
            timer.Limit = (ulong)Math.Max(1, Math.Round(nanoseconds));
            timer.Value = 0;
            timer.Enabled = true;
        }

        // Nanoseconds
        private double BitTime => (double)Nanoseconds / Math.Max(BaudRate, 1);

        private int FrameBits => 1 + 5 + (int)((lineControl >> 5) & 3) + ((lineControl & 2) != 0 ? 1 : 0) + ((lineControl & 8) != 0 ? 2 : 1);

        private bool FifoEnabled => (lineControl & 0x10) != 0;

        private int Depth => FifoEnabled ? 32 : 1;

        private int ReceiveLevel => FifoEnabled ? Level((levels >> 3) & 7) : 1;

        private int TransmitLevel => FifoEnabled ? Level(levels & 7) : 0;

        // 1/8, 1/4, 1/2, 3/4, 7/8 of the FIFO
        private static int Level(uint code)
        {
            return new[] { 4, 8, 16, 24, 28, 28, 28, 28 }[code];
        }

        private uint control;
        private uint lineControl;
        private uint integerDivider;
        private uint fractionalDivider;
        private uint levels;
        private uint mask;
        private uint raw;
        private uint status;
        private uint dmaControl;
        private uint lowPower;
        private bool overrun;
        private bool connected;
        private bool lineBusy;
        private byte? shifting;
        private byte current;
        private uint lineRate;
        private ulong lineStart;

        private readonly int txPin;
        private readonly int rxPin;
        private readonly Queue<uint> received = new Queue<uint>();
        private readonly Queue<byte> toSend = new Queue<byte>();
        private readonly Queue<byte> arriving = new Queue<byte>();
        private readonly object sync = new object();
        private readonly LimitTimer time;
        private readonly LimitTimer transmitter;
        private readonly LimitTimer line;
        private readonly LimitTimer timeout;
        private readonly RP2040_Clocks clocks;
        private readonly RP2040_GPIO gpio;

        private const ulong Nanoseconds = 1000000000;
        private const uint ReceiveReady = 1 << 4;
        private const uint TransmitReady = 1 << 5;
        private const uint ReceiveTimeout = 1 << 6;
        private const uint FramingError = 1 << 7;
        private const uint BreakError = 1 << 9;
        private const uint OverrunError = 1 << 10;

        private static readonly byte[] Identification = { 0x11, 0x10, 0x34, 0x00, 0x0D, 0xF0, 0x05, 0xB1 };
    }
}
