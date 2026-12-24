using System;

using Antmicro.Renode.Peripherals;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // The pins of a probe as something connected to them sees them: what the SWD target (RP2040_SWDPort) needs of a pin model.
    // The RP2040's GPIO and a PORT group of the SAM D5x have it.
    public interface ISWDPins : IPeripheral
    {
        // Called with the pins whose level has changed, at once and in the middle of the access that caused it. May set pins itself.
        event Action<uint> Changed;

        // What is on the pins, whoever drives them
        uint Levels { get; }

        // Is the chip driving the pin?
        bool IsOutput(int pin);

        // Drive a pin from outside, or let go of it (null)
        void SetExternal(int pin, bool? value);

        // A pull-up on the board, which is always there
        void SetPullFromOutside(int pin);
    }
}
