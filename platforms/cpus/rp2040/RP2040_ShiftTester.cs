using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.GPIOPort;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // For tests of PIO programs: the other side of a serial line. At each falling edge of the clock it puts the next bit of a
    // pseudo-random sequence on the data pin (xorshift, as in tools/pico_w/pio-reference).
    public class RP2040_ShiftTester : IPeripheral
    {
        public RP2040_ShiftTester(RP2040_GPIO gpio, int clockPin, int dataPin)
        {
            this.gpio = gpio;
            this.dataPin = dataPin;
            clock = 1u << clockPin;
            gpio.Changed += pins =>
            {
                if(state != 0 && (pins & clock) != 0 && (gpio.Levels & clock) == 0)
                {
                    state ^= state << 13;
                    state ^= state >> 17;
                    state ^= state << 5;
                    gpio.SetExternal(dataPin, (state & 1) != 0);
                }
            };
        }

        public void Reset()
        {
            state = 0;
        }

        public void Start(uint seed)
        {
            state = seed;
        }

        private uint state;

        private readonly uint clock;
        private readonly int dataPin;
        private readonly RP2040_GPIO gpio;
    }
}
