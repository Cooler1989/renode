using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Peripherals.UART;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // What a target sends on its UART (8N1) to the egs probe, from a file. For the tests of the probe.
    //
    // GPIO output 0: the level of the line, idle high. Connect it to the pin and to its EXTINT.
    //
    // SendCharacters: the whole file at once to the UART's model, which has it arrive at its LineBaudRate. No levels.
    // SendSignal:     bit by bit, for a firmware that times the line. Each character is given to the UART's model after its stop bit,
    //                 but only while the pin is the UART's: a pin has one peripheral function at a time. What the UART's model
    //                 then does with it (its rate, one more character time) is its own.
    //
    // Not modelled: slow edges, noise, a rate that drifts.
    public class TargetUART : IPeripheral, INumberedGPIOOutput
    {
        public TargetUART(IMachine machine, SAMD5_SERCOM_USART uart, SAMD5_PORT gpio, int pin, int function)
        {
            this.uart = uart;
            this.gpio = gpio;
            this.pin = pin;
            this.function = function;
            var line = new GPIO();
            Connections = new ReadOnlyDictionary<int, IGPIO>(new Dictionary<int, IGPIO> { { 0, line } });
            timer = new LimitTimer(machine.ClockSource, Nanoseconds, this, "bit", 1, Direction.Ascending, workMode: WorkMode.OneShot,
                eventEnabled: true);
            timer.LimitReached += NextBit;
            starter = new LimitTimer(machine.ClockSource, Nanoseconds, this, "start", 1, Direction.Ascending, workMode: WorkMode.OneShot,
                eventEnabled: true);
            starter.LimitReached += Begin;
            line.Set(true);
        }

        public void Reset()
        {
            // Not part of the board: its reset does not change what the target does
        }

        public void SendCharacters(ReadFilePath file)
        {
            characters = File.ReadAllBytes(file);
            Start();
        }

        // Over and over, until Stop
        public void SendSignal(ReadFilePath file, uint baudRate)
        {
            if(baudRate == 0)
            {
                throw new RecoverableException("The rate must not be 0");
            }
            data = File.ReadAllBytes(file);
            if(data.Length == 0)
            {
                throw new RecoverableException("The file is empty");
            }
            baud = baudRate;
            bit = 0;
            passed = 0;
            Start();
        }

        public void Stop()
        {
            timer.Enabled = false;
            data = null;
            Connections[0].Set(true);
        }

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        // Characters that the UART did not get, as its pin was something else's
        public ulong Missed { get; private set; }

        // Not from the monitor's thread: the board can be running, and the UART's model and its timers would wait for each other
        private void Start()
        {
            starter.Value = 0;
            starter.Enabled = true;
        }

        private void Begin()
        {
            if(characters != null)
            {
                foreach(var value in characters)
                {
                    uart.WriteChar(value);
                }
                characters = null;
                return;
            }
            NextBit();
        }

        private void NextBit()
        {
            if(data == null)
            {
                return;
            }
            if(bit != 0 && bit % FrameBits == 0)
            {
                Deliver(data[(bit / FrameBits - 1) % (ulong)data.Length]);
            }
            var level = Level(bit);
            Connections[0].Set(level);

            // To the next change, or the end of the character: each stop costs time on the PC
            do
            {
                bit++;
            }
            while(bit % FrameBits != 0 && Level(bit) == level);
            // From the start, so that rounding does not add up
            var next = (ulong)((decimal)bit * Nanoseconds / baud);
            timer.Enabled = false;
            timer.Limit = Math.Max(1, next - passed);
            timer.Value = 0;
            timer.Enabled = true;
            passed = next;
        }

        // Start bit, eight data bits from the lowest, stop bit
        private bool Level(ulong number)
        {
            var value = data[number / FrameBits % (ulong)data.Length];
            var inFrame = (int)(number % FrameBits);
            return inFrame == FrameBits - 1 || (inFrame != 0 && ((value >> (inFrame - 1)) & 1) != 0);
        }

        private void Deliver(byte value)
        {
            if(gpio.IsPeripheralFunction(pin, out var now) && now == function)
            {
                uart.WriteChar(value);
            }
            else
            {
                Missed++;
            }
        }

        private byte[] characters;
        private byte[] data;
        private uint baud;
        // Since the start: bits, and nanoseconds
        private ulong bit;
        private ulong passed;
        private readonly SAMD5_SERCOM_USART uart;
        private readonly SAMD5_PORT gpio;
        private readonly int pin;
        private readonly int function;
        private readonly LimitTimer timer;
        private readonly LimitTimer starter;

        private const ulong Nanoseconds = 1000000000;
        private const int FrameBits = 10;
    }
}
