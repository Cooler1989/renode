using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    // Timer/Counter of the SAM D5x/E5x family (DS60001507, chapter 48), in 8, 16 and 32-bit mode.
    //
    // GPIO inputs:   0 = event input (EVSYS user TCn_EVU), 1 = WO[0] pad, 2 = WO[1] pad (capture on pin)
    // GPIO outputs:  0 = interrupt
    //                1 = DMA request OVF, 2 = DMA request MC0, 3 = DMA request MC1 (a pulse per request)
    //                4 = WO[0], 5 = WO[1] after DRVCTRL inversion; the PORT decides whether they reach the pad
    //
    // Behaviour that needed a decision:
    //   - WO[0] in MFRQ toggles on every update (section 48.6.2.6.1); the summary table says "on match", which
    //     is one tick earlier.
    //   - The STOP command drives both outputs low regardless of INVENx. The datasheet says "all waveforms are
    //     cleared"; that this ignores INVENx was measured on a Wio Terminal by the rust_ot_wio project.
    //   - While CCBUFVx is set, SYNCBUSY.CCx reads 1 and writes to CCx and CCBUFx are dropped (section 48.6.2.7).
    //     PER and PERBUF behave the same. Not for a capture channel: the C++ firmware writes CCBUF0 of one while the
    //     timer is stopped and waits for SYNCBUSY.CC0 = 0, which works on the board.
    //   - COUNT reads return the live value, READSYNC is accepted and not required.
    //
    // Not modelled: counting events (EVACT = COUNT), minimum/maximum capture, WO[0] in MPWM, event outputs,
    // the client half of a 32-bit pair (accesses to TCn+1 are not blocked), PAC write protection.
    // Synchronization takes no time. The prescaled clock is rounded down to whole hertz.
    public class SAMD5_TC : IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral, IKnownSize, IGPIOReceiver, INumberedGPIOOutput
    {
        public SAMD5_TC(IMachine machine, ulong frequency = 120000000)
        {
            this.machine = machine;
            this.frequency = frequency;
            Connections = new ReadOnlyDictionary<int, IGPIO>(
                Enumerable.Range(0, NumberOfOutputs).ToDictionary(x => x, _ => (IGPIO)new GPIO()));
            // Counts the ticks since startCount was valid and fires at the next overflow or compare match
            ticker = new LimitTimer(machine.ClockSource, frequency, this, "counter", limit: MaxTicks,
                direction: Direction.Ascending, workMode: WorkMode.OneShot, eventEnabled: true);
            ticker.LimitReached += OnNextEvent;
            Reset();
        }

        public void Reset()
        {
            // The input levels are external to the block and survive a reset
            ticker.Enabled = false;
            controlA = 0;
            controlB = 0;
            eventControl = 0;
            interruptEnable = 0;
            interruptFlag = 0;
            waveform = Waveform.NormalFrequency;
            invert = 0;
            debugControl = 0;
            running = false;
            stoppedByCommand = false;
            startCount = 0;
            period = 0xFF;
            periodBuffer = 0xFF;
            periodBufferValid = false;
            for(var i = 0; i < NumberOfChannels; i++)
            {
                compare[i] = 0;
                compareBuffer[i] = 0;
                compareBufferValid[i] = false;
                output[i] = false;
            }
            UpdateOutputs();
            UpdateInterrupt();
        }

        public void OnGPIO(int number, bool value)
        {
            if(number < 0 || number > NumberOfChannels)
            {
                this.Log(LogLevel.Warning, "GPIO input {0} out of range", number);
                return;
            }
            if(inputs[number] == value)
            {
                return;
            }
            inputs[number] = value;
            if(!Enabled)
            {
                return;
            }
            if(number == 0)
            {
                if((eventControl & EventInputEnable) != 0)
                {
                    HandleEvent(value ^ ((eventControl & EventInputInvert) != 0));
                }
                return;
            }

            var channel = number - 1;
            var active = value ^ ((invert & (1u << channel)) != 0);
            if(active && IsCapture(channel) && CapturesOnPin(channel) && Action <= EventAction.TimeStamp)
            {
                Capture(channel, Count);
            }
        }

        public byte ReadByte(long offset)
        {
            return (byte)Read(offset, 1);
        }

        public ushort ReadWord(long offset)
        {
            return (ushort)Read(offset, 2);
        }

        public uint ReadDoubleWord(long offset)
        {
            return Read(offset, 4);
        }

        public void WriteByte(long offset, byte value)
        {
            Write(offset, value, 1);
        }

        public void WriteWord(long offset, ushort value)
        {
            Write(offset, value, 2);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            Write(offset, value, 4);
        }

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        public long Size => 0x400;

        // Live counter value
        public uint Count
        {
            get
            {
                if(!running)
                {
                    return startCount;
                }
                var elapsed = ticker.Value;
                return CountAfter(elapsed);
            }
        }

        // The register map depends on CTRLA.MODE: finds the register that holds the byte at the offset
        private bool TryDecode(long offset, out Register register, out int index, out int firstByte, out int width)
        {
            index = 0;
            firstByte = 0;
            width = 1;
            register = Register.ControlA;
            if(offset < 0x04)
            {
                width = 4;
                return true;
            }
            switch(offset)
            {
                case 0x04: register = Register.ControlBClear; firstByte = 0x04; return true;
                case 0x05: register = Register.ControlBSet; firstByte = 0x05; return true;
                case 0x06:
                case 0x07: register = Register.EventControl; firstByte = 0x06; width = 2; return true;
                case 0x08: register = Register.InterruptEnableClear; firstByte = 0x08; return true;
                case 0x09: register = Register.InterruptEnableSet; firstByte = 0x09; return true;
                case 0x0A: register = Register.InterruptFlag; firstByte = 0x0A; return true;
                case 0x0B: register = Register.Status; firstByte = 0x0B; return true;
                case 0x0C: register = Register.Wave; firstByte = 0x0C; return true;
                case 0x0D: register = Register.DriverControl; firstByte = 0x0D; return true;
                case 0x0F: register = Register.DebugControl; firstByte = 0x0F; return true;
            }
            if(offset >= 0x10 && offset < 0x14)
            {
                register = Register.SynchronizationBusy;
                firstByte = 0x10;
                width = 4;
                return true;
            }

            var size = CounterWidth / 8;
            width = size;
            if(offset >= 0x14 && offset < 0x14 + size)
            {
                register = Register.Count;
                firstByte = 0x14;
                return true;
            }
            if(size == 1 && (offset == 0x1B || offset == 0x2F))
            {
                register = offset == 0x1B ? Register.Period : Register.PeriodBuffer;
                firstByte = (int)offset;
                return true;
            }
            if(offset >= 0x1C && offset < 0x1C + 2 * size)
            {
                register = Register.Compare;
                index = (int)(offset - 0x1C) / size;
                firstByte = 0x1C + index * size;
                return true;
            }
            if(offset >= 0x30 && offset < 0x30 + 2 * size)
            {
                register = Register.CompareBuffer;
                index = (int)(offset - 0x30) / size;
                firstByte = 0x30 + index * size;
                return true;
            }
            return false;
        }

        private uint Read(long offset, int length)
        {
            var result = 0u;
            for(var position = 0; position < length;)
            {
                if(!TryDecode(offset + position, out var register, out var index, out var firstByte, out var width))
                {
                    // Reserved bytes next to a register (e.g. a 32-bit read of CC1 in 16-bit mode) read as 0
                    if(position == 0)
                    {
                        this.LogUnhandledRead(offset);
                    }
                    position++;
                    continue;
                }
                var skipped = (int)(offset + position - firstByte);
                var value = ReadRegister(register, index) >> (8 * skipped);
                var count = Math.Min(width - skipped, length - position);
                if(count < 4)
                {
                    value &= (1u << (8 * count)) - 1;
                }
                result |= value << (8 * position);
                position += count;
            }
            return result;
        }

        private void Write(long offset, uint value, int length)
        {
            for(var position = 0; position < length;)
            {
                if(!TryDecode(offset + position, out var register, out var index, out var firstByte, out var width))
                {
                    if(position == 0)
                    {
                        this.LogUnhandledWrite(offset, value);
                    }
                    position++;
                    continue;
                }
                var skipped = (int)(offset + position - firstByte);
                var count = Math.Min(width - skipped, length - position);
                var mask = count == 4 ? 0xFFFFFFFF : (1u << (8 * count)) - 1;
                WriteRegister(register, index, ((value >> (8 * position)) & mask) << (8 * skipped), mask << (8 * skipped));
                position += count;
            }
        }

        private uint ReadRegister(Register register, int index)
        {
            switch(register)
            {
                case Register.ControlA:
                    return controlA;
                case Register.ControlBClear:
                case Register.ControlBSet:
                    return controlB;
                case Register.EventControl:
                    return eventControl;
                case Register.InterruptEnableClear:
                case Register.InterruptEnableSet:
                    return interruptEnable;
                case Register.InterruptFlag:
                    return interruptFlag;
                case Register.Status:
                    return (running ? 0u : 1u) | (periodBufferValid ? 1u << 3 : 0)
                        | (compareBufferValid[0] ? 1u << 4 : 0) | (compareBufferValid[1] ? 1u << 5 : 0);
                case Register.Wave:
                    return (uint)waveform;
                case Register.DriverControl:
                    return invert;
                case Register.DebugControl:
                    return debugControl;
                case Register.SynchronizationBusy:
                    return (periodBufferValid ? 1u << 5 : 0)
                        | (compareBufferValid[0] ? 1u << 6 : 0) | (compareBufferValid[1] ? 1u << 7 : 0);
                case Register.Count:
                    SyncTime();
                    return Count;
                case Register.Period:
                    return period;
                case Register.PeriodBuffer:
                    return periodBuffer;
                case Register.Compare:
                    var value = compare[index];
                    if(IsCapture(index))
                    {
                        // Reading a captured value releases the channel for the next capture
                        interruptFlag &= ~MatchFlag(index);
                        UpdateInterrupt();
                    }
                    return value;
                case Register.CompareBuffer:
                    return compareBuffer[index];
                default:
                    return 0;
            }
        }

        private void WriteRegister(Register register, int index, uint value, uint mask)
        {
            switch(register)
            {
                case Register.ControlA:
                    WriteControlA(value, mask);
                    break;
                case Register.ControlBClear:
                    SyncTime();
                    ChangeCounting(() => controlB &= ~(value & 0x7));
                    break;
                case Register.ControlBSet:
                    SyncTime();
                    if((value & 0x7) != 0)
                    {
                        ChangeCounting(() => controlB |= value & 0x7);
                    }
                    ExecuteCommand((Command)(value >> 5));
                    break;
                case Register.EventControl:
                    if(CheckDisabled("EVCTRL"))
                    {
                        eventControl = Merge(eventControl, value, mask) & 0x3137;
                        if(Action == EventAction.Count)
                        {
                            this.Log(LogLevel.Warning, "Counting events (EVCTRL.EVACT = COUNT) is not modelled");
                        }
                    }
                    break;
                case Register.InterruptEnableClear:
                    interruptEnable &= ~value;
                    UpdateInterrupt();
                    break;
                case Register.InterruptEnableSet:
                    interruptEnable |= value & InterruptMask;
                    UpdateInterrupt();
                    break;
                case Register.InterruptFlag:
                    interruptFlag &= ~value;
                    UpdateInterrupt();
                    break;
                case Register.Status:
                    // The buffer valid flags can only be cleared while updates are locked
                    if((controlB & LockUpdate) != 0)
                    {
                        periodBufferValid &= (value & (1u << 3)) == 0;
                        compareBufferValid[0] &= (value & (1u << 4)) == 0;
                        compareBufferValid[1] &= (value & (1u << 5)) == 0;
                    }
                    break;
                case Register.Wave:
                    if(CheckDisabled("WAVE"))
                    {
                        waveform = (Waveform)(value & 0x3);
                    }
                    break;
                case Register.DriverControl:
                    if(CheckDisabled("DRVCTRL"))
                    {
                        invert = value & 0x3;
                        UpdateOutputs();
                    }
                    break;
                case Register.DebugControl:
                    debugControl = value & 0x1;
                    break;
                case Register.SynchronizationBusy:
                    break;
                case Register.Count:
                    SyncTime();
                    var count = Merge(Count, value, mask) & MaxCount;
                    ChangeCounting(() => startCount = count);
                    break;
                case Register.Period:
                    if(CheckBufferFree(periodBufferValid, "PER"))
                    {
                        SyncTime();
                        ChangeCounting(() => period = value);
                    }
                    break;
                case Register.PeriodBuffer:
                    if(CheckBufferFree(periodBufferValid, "PERBUF"))
                    {
                        periodBuffer = value;
                        periodBufferValid = true;
                    }
                    break;
                case Register.Compare:
                    if(CheckBufferFree(compareBufferValid[index], $"CC{index}"))
                    {
                        SyncTime();
                        ChangeCounting(() => compare[index] = Merge(compare[index], value, mask));
                    }
                    break;
                case Register.CompareBuffer:
                    if(CheckBufferFree(compareBufferValid[index], $"CCBUF{index}"))
                    {
                        compareBuffer[index] = Merge(compareBuffer[index], value, mask);
                        // The buffer of a capture channel is filled by captures; a write leaves nothing to transfer
                        compareBufferValid[index] = !IsCapture(index);
                    }
                    break;
            }
        }

        private void WriteControlA(uint value, uint mask)
        {
            SyncTime();
            if((value & SoftwareReset) != 0)
            {
                var debug = debugControl; // the only register that SWRST keeps
                Reset();
                debugControl = debug;
                return;
            }
            var next = Merge(controlA, value, mask) & 0x33330FFE;
            if(Enabled)
            {
                // Everything but ENABLE is enable-protected
                next = (controlA & ~EnableBit) | (next & EnableBit);
            }
            var wasEnabled = Enabled;
            controlA = next;
            if(Mode > 2)
            {
                this.Log(LogLevel.Warning, "Reserved CTRLA.MODE, using 16-bit mode");
            }
            if((controlA & 0x1B000000) != 0)
            {
                this.Log(LogLevel.Warning, "Minimum/maximum capture (CTRLA.CAPTMODE) is not modelled");
            }

            if(!wasEnabled && Enabled)
            {
                stoppedByCommand = false;
                startCount &= MaxCount;
                ticker.Frequency = frequency / Prescalers[(controlA >> 8) & 0x7];
                output[0] = false;
                output[1] = false;
                // With these actions the counter waits for the first event
                var waits = (eventControl & EventInputEnable) != 0 && (Action == EventAction.Retrigger || Action == EventAction.Start);
                if(waits)
                {
                    UpdateOutputs();
                }
                else
                {
                    Start();
                }
            }
            else if(wasEnabled && !Enabled)
            {
                Halt(Count);
                stoppedByCommand = false;
                output[0] = false;
                output[1] = false;
                UpdateOutputs();
            }
        }

        private void ExecuteCommand(Command command)
        {
            switch(command)
            {
                case Command.None:
                case Command.ReadSync:
                    break;
                case Command.Retrigger:
                    if(Enabled)
                    {
                        Retrigger();
                    }
                    break;
                case Command.Stop:
                    Halt(CountingDown ? Top : 0);
                    stoppedByCommand = Enabled;
                    UpdateOutputs();
                    break;
                case Command.Update:
                    ChangeCounting(() => CopyBuffers(force: true));
                    break;
                default:
                    this.Log(LogLevel.Warning, "Reserved command {0}", command);
                    break;
            }
        }

        private void HandleEvent(bool active)
        {
            switch(Action)
            {
                case EventAction.PeriodInChannel0:
                case EventAction.PeriodInChannel1:
                    var periodChannel = Action == EventAction.PeriodInChannel0 ? 0 : 1;
                    var count = Count;
                    if(active)
                    {
                        RestartFromZero();
                        CaptureIfEnabled(periodChannel, count);
                    }
                    else
                    {
                        CaptureIfEnabled(1 - periodChannel, count);
                    }
                    return;
                case EventAction.PulseWidth:
                    var width = Count;
                    if(active)
                    {
                        Start();
                    }
                    else
                    {
                        Halt(0);
                        CaptureIfEnabled(0, width);
                        CaptureIfEnabled(1, width);
                    }
                    return;
            }

            // The other actions use the active edge only
            if(!active)
            {
                return;
            }
            var stamp = Count;
            if(Action == EventAction.Retrigger)
            {
                Retrigger();
            }
            else if(Action == EventAction.Start && !running)
            {
                Start();
            }
            for(var i = 0; i < NumberOfChannels; i++)
            {
                if(!CapturesOnPin(i))
                {
                    CaptureIfEnabled(i, stamp);
                }
            }
        }

        private void CaptureIfEnabled(int channel, uint value)
        {
            if(IsCapture(channel))
            {
                Capture(channel, value);
            }
        }

        private void Capture(int channel, uint value)
        {
            if((interruptFlag & MatchFlag(channel)) != 0)
            {
                // The previous value was not read yet: the new one is lost
                interruptFlag |= ErrorFlag;
                UpdateInterrupt();
                return;
            }
            compare[channel] = value;
            interruptFlag |= MatchFlag(channel);
            // The interrupt comes first: the DMA read of CCx clears the flag again, but the NVIC has latched it by then
            UpdateInterrupt();
            Connections[DmaMatch0 + channel].Blink();
        }

        private void Retrigger()
        {
            if(!running)
            {
                Start();
                return;
            }
            RestartFromZero();
            Connections[DmaOverflow].Blink();
        }

        private void RestartFromZero()
        {
            Halt(CountingDown ? Top : 0);
            Start();
        }

        private void Start()
        {
            stoppedByCommand = false;
            ticker.Value = 0;
            running = true;
            ScheduleNextEvent();
            UpdateWaveformLevel();
            UpdateOutputs();
        }

        // Stops counting; the counter holds the given value
        private void Halt(uint count)
        {
            ticker.Enabled = false;
            running = false;
            startCount = count;
        }

        // Applies a change of anything the next event depends on, without losing the current position
        private void ChangeCounting(Action change)
        {
            if(!running)
            {
                change();
                return;
            }
            // Keeps the fraction of the current tick: only the integer part of the timer's value is moved to startCount
            startCount = Count;
            ticker.Value = 0;
            change();
            ScheduleNextEvent();
            UpdateWaveformLevel();
            UpdateOutputs();
        }

        private uint CountAfter(ulong ticks)
        {
            if(!CountingDown)
            {
                return (uint)((startCount + ticks) & MaxCount);
            }
            return (uint)((startCount + (ulong)MaxCount + 1 - (ticks % ((ulong)MaxCount + 1))) & MaxCount);
        }

        // Ticks from startCount to the next overflow or underflow. A counter beyond TOP wraps at its maximum.
        private ulong TicksToUpdate => CountingDown ? (ulong)startCount + 1 : (startCount <= Top ? (ulong)Top : MaxCount) - startCount + 1;

        private void ScheduleNextEvent()
        {
            var ticks = TicksToUpdate;
            for(var i = 0; i < NumberOfChannels; i++)
            {
                if(TryGetTicksToMatch(i, out var toMatch) && toMatch < ticks)
                {
                    ticks = toMatch;
                }
            }
            ticker.Limit = ticks;
            ticker.Enabled = true;
        }

        // A match in this counter cycle, not counting the current value
        private bool TryGetTicksToMatch(int channel, out ulong ticks)
        {
            ticks = 0;
            if(IsCapture(channel))
            {
                return false;
            }
            var value = compare[channel] & MaxCount;
            if(CountingDown ? value < startCount : value > startCount)
            {
                ticks = CountingDown ? startCount - value : value - startCount;
                // In up-counting mode a value above TOP is never reached
                return CountingDown || value <= Top || startCount > Top;
            }
            return false;
        }

        private void OnNextEvent()
        {
            if(!running)
            {
                return;
            }
            var ticks = ticker.Limit;
            var isUpdate = ticks == TicksToUpdate;
            var matched = 0u;
            if(isUpdate)
            {
                CopyBuffers(force: false);
                startCount = CountingDown ? Top : 0;
            }
            else
            {
                startCount = CountAfter(ticks);
            }
            for(var i = 0; i < NumberOfChannels; i++)
            {
                if(!IsCapture(i) && (compare[i] & MaxCount) == startCount)
                {
                    matched |= 1u << i;
                }
            }

            if(isUpdate && (controlB & OneShot) != 0)
            {
                running = false;
                output[0] = false;
                output[1] = false;
            }
            else
            {
                ScheduleNextEvent();
                ToggleOutputs(isUpdate, matched);
            }
            UpdateOutputs();

            if(isUpdate)
            {
                interruptFlag |= OverflowFlag;
            }
            for(var i = 0; i < NumberOfChannels; i++)
            {
                if((matched & (1u << i)) != 0)
                {
                    interruptFlag |= MatchFlag(i);
                }
            }
            UpdateInterrupt();

            if(isUpdate)
            {
                Connections[DmaOverflow].Blink();
            }
            for(var i = 0; i < NumberOfChannels; i++)
            {
                if((matched & (1u << i)) != 0)
                {
                    Connections[DmaMatch0 + i].Blink();
                }
            }
        }

        private void CopyBuffers(bool force)
        {
            if(!force && (controlB & LockUpdate) != 0)
            {
                return;
            }
            if(periodBufferValid)
            {
                period = periodBuffer;
                periodBufferValid = false;
            }
            for(var i = 0; i < NumberOfChannels; i++)
            {
                if(compareBufferValid[i] && !IsCapture(i))
                {
                    compare[i] = compareBuffer[i];
                    compareBufferValid[i] = false;
                }
            }
        }

        // Frequency modes: the outputs toggle on events
        private void ToggleOutputs(bool isUpdate, uint matched)
        {
            switch(waveform)
            {
                case Waveform.NormalFrequency:
                    output[0] ^= (matched & 1) != 0;
                    output[1] ^= (matched & 2) != 0;
                    break;
                case Waveform.MatchFrequency:
                    output[0] ^= isUpdate;
                    output[1] ^= (matched & 2) != 0;
                    break;
                default:
                    UpdateWaveformLevel();
                    break;
            }
        }

        // PWM modes: the level follows from the counter position
        private void UpdateWaveformLevel()
        {
            if(!running || waveform < Waveform.NormalPwm)
            {
                return;
            }
            for(var i = waveform == Waveform.MatchPwm ? 1 : 0; i < NumberOfChannels; i++)
            {
                var value = compare[i] & MaxCount;
                var count = Count;
                output[i] = CountingDown ? count <= value : count < value;
            }
        }

        private void UpdateOutputs()
        {
            for(var i = 0; i < NumberOfChannels; i++)
            {
                var inverted = (invert & (1u << i)) != 0;
                Connections[WaveformOutput0 + i].Set(!stoppedByCommand && !IsCapture(i) && (output[i] ^ inverted));
            }
        }

        private void UpdateInterrupt()
        {
            Connections[Interrupt].Set((interruptFlag & interruptEnable) != 0);
        }

        private bool CheckDisabled(string name)
        {
            if(Enabled)
            {
                this.Log(LogLevel.Warning, "Ignoring write to enable-protected {0} while the TC is enabled", name);
            }
            return !Enabled;
        }

        private bool CheckBufferFree(bool bufferValid, string name)
        {
            if(bufferValid)
            {
                this.Log(LogLevel.Warning, "Ignoring write to {0}: its buffer still holds a value that was not used", name);
            }
            return !bufferValid;
        }

        private void SyncTime()
        {
            if(running && machine.SystemBus.TryGetCurrentCPU(out var cpu))
            {
                cpu.SyncTime();
            }
        }

        private bool IsCapture(int channel)
        {
            return (controlA & (1u << (16 + channel))) != 0;
        }

        private bool CapturesOnPin(int channel)
        {
            return (controlA & (1u << (20 + channel))) != 0;
        }

        private static uint MatchFlag(int channel)
        {
            return 1u << (4 + channel);
        }

        private static uint Merge(uint current, uint value, uint mask)
        {
            return (current & ~mask) | (value & mask);
        }

        private bool Enabled => (controlA & EnableBit) != 0;

        private bool CountingDown => (controlB & 0x1) != 0;

        private uint Mode => (controlA >> 2) & 0x3;

        private int CounterWidth => Mode == 1 ? 8 : (Mode == 2 ? 32 : 16);

        private uint MaxCount => Mode == 1 ? 0xFFu : (Mode == 2 ? 0xFFFFFFFFu : 0xFFFFu);

        private uint Top
        {
            get
            {
                if(waveform == Waveform.MatchFrequency || waveform == Waveform.MatchPwm)
                {
                    return compare[0] & MaxCount;
                }
                return Mode == 1 ? period : MaxCount;
            }
        }

        private EventAction Action => (EventAction)(eventControl & 0x7);

        private uint controlA;
        private uint controlB;
        private uint eventControl;
        private uint interruptEnable;
        private uint interruptFlag;
        private uint invert;
        private uint debugControl;
        private uint period;
        private uint periodBuffer;
        private bool periodBufferValid;
        private Waveform waveform;
        // Counter value when the ticker was at 0; the counter value itself while stopped
        private uint startCount;
        private bool running;
        private bool stoppedByCommand;

        private readonly uint[] compare = new uint[NumberOfChannels];
        private readonly uint[] compareBuffer = new uint[NumberOfChannels];
        private readonly bool[] compareBufferValid = new bool[NumberOfChannels];
        private readonly bool[] output = new bool[NumberOfChannels];
        private readonly bool[] inputs = new bool[NumberOfChannels + 1];
        private readonly LimitTimer ticker;
        private readonly IMachine machine;
        private readonly ulong frequency;

        private static readonly ulong[] Prescalers = { 1, 2, 4, 8, 16, 64, 256, 1024 };

        private const int NumberOfChannels = 2;
        private const int NumberOfOutputs = 6;
        private const int Interrupt = 0;
        private const int DmaOverflow = 1;
        private const int DmaMatch0 = 2;
        private const int WaveformOutput0 = 4;
        private const ulong MaxTicks = 1UL << 33;

        private const uint SoftwareReset = 0x1;
        private const uint EnableBit = 0x2;
        private const uint LockUpdate = 0x2;
        private const uint OneShot = 0x4;
        private const uint EventInputInvert = 1u << 4;
        private const uint EventInputEnable = 1u << 5;
        private const uint OverflowFlag = 0x1;
        private const uint ErrorFlag = 0x2;
        private const uint InterruptMask = 0x33;

        private enum Register
        {
            ControlA,
            ControlBClear,
            ControlBSet,
            EventControl,
            InterruptEnableClear,
            InterruptEnableSet,
            InterruptFlag,
            Status,
            Wave,
            DriverControl,
            DebugControl,
            SynchronizationBusy,
            Count,
            Period,
            PeriodBuffer,
            Compare,
            CompareBuffer,
        }

        private enum Command
        {
            None = 0,
            Retrigger = 1,
            Stop = 2,
            Update = 3,
            ReadSync = 4,
        }

        private enum Waveform
        {
            NormalFrequency = 0,
            MatchFrequency = 1,
            NormalPwm = 2,
            MatchPwm = 3,
        }

        private enum EventAction
        {
            Off = 0,
            Retrigger = 1,
            Count = 2,
            Start = 3,
            TimeStamp = 4,
            PeriodInChannel0 = 5,
            PeriodInChannel1 = 6,
            PulseWidth = 7,
        }
    }
}
