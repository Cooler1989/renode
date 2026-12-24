using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // Programmable IO: the four state machines run their real programs, all nine instructions, one instruction at a time.
    //
    // They do not run with the clock, but as far as they can whenever something happens: a FIFO or register is accessed, a pin or
    // an interrupt flag changes. They stop when all of them wait for something. To the cores and the DMA, a transfer is therefore
    // over in no time, whatever the clock divider says. Among themselves the state machines keep their order in time, with dividers
    // and delays.
    // A program that never waits would run forever. After Burst instructions it is slowed down to its real speed.
    //
    // The pins move with every instruction, so what is connected to them (see RP2040_GPIO.Changed) sees each clock edge. An
    // instruction that reads pins sees them as they were before its own side-set: on the chip the input is two clocks old.
    //
    // Not modelled: OUT_STICKY, INLINE_OUT_EN, the input synchronisers.
    public class RP2040_PIO : RP2040_Peripheral
    {
        public RP2040_PIO(IMachine machine, RP2040_GPIO gpio, RP2040_Clocks clocks, int number) : base(machine)
        {
            this.gpio = gpio;
            this.clocks = clocks;
            function = number == 0 ? RP2040_GPIO.PIO0 : RP2040_GPIO.PIO1;
            IRQ0 = new GPIO();
            IRQ1 = new GPIO();
            for(var i = 0; i < Count; i++)
            {
                machines[i] = new StateMachine { Number = i };
            }
            pacer = new LimitTimer(machine.ClockSource, PacerFrequency, this, "pacer", limit: 1, direction: Direction.Ascending,
                enabled: false, workMode: WorkMode.Periodic, eventEnabled: true);
            pacer.LimitReached += () =>
            {
                limit += clocks.System / PacerFrequency * 256UL;
                Run();
            };
            gpio.Changed += _ =>
            {
                if(waitingForPins)
                {
                    activity++;
                    Run();
                }
            };
            Reset();
        }

        public override void Reset()
        {
            Array.Clear(memory, 0, memory.Length);
            foreach(var sm in machines)
            {
                sm.Reset();
            }
            flags = 0;
            stalls = 0;
            syncBypass = 0;
            Array.Clear(enabledInterrupts, 0, 2);
            Array.Clear(forcedInterrupts, 0, 2);
            waitingForPins = false;
            paced = false;
            pacer.Enabled = false;
            gpio.SetOutputEnables(function, uint.MaxValue, 0);
            gpio.SetOutputs(function, uint.MaxValue, 0);
            UpdateInterrupts();
        }

        public GPIO IRQ0 { get; }

        public GPIO IRQ1 { get; }

        // Instructions executed since the start
        public ulong Instructions { get; private set; }

        // Requests to the DMA controller: 0-3 room in the TX FIFOs, 4-7 data in the RX FIFOs
        public bool GetRequest(int request)
        {
            var sm = machines[request & 3];
            return request < 4 ? sm.Tx.Count < sm.TxDepth : sm.Rx.Count > 0;
        }

        public event Action RequestsChanged;

        // For tests: one line for each change of the pins in mask, as "SM instruction address, levels, output enables"
        public void TracePins(string path, uint mask)
        {
            trace?.Dispose();
            trace = new System.IO.StreamWriter(path) { AutoFlush = true };
            traceMask = mask;
            traced = ulong.MaxValue;
        }

        protected override uint Read(long register)
        {
            if(register >= 0xC8 && register < 0x128)
            {
                return ReadMachine(machines[(register - 0xC8) / 0x18], (register - 0xC8) % 0x18);
            }
            switch(register)
            {
            case 0x00:
                return Collect(sm => sm.Enabled, 0);
            case 0x04:
                return Collect(sm => sm.Rx.Count >= sm.RxDepth, 0) | Collect(sm => sm.Rx.Count == 0, 8)
                    | Collect(sm => sm.Tx.Count >= sm.TxDepth, 16) | Collect(sm => sm.Tx.Count == 0, 24);
            case 0x08:
                // A state machine that is still waiting sets its flag again at once
                return stalls | Collect(sm => sm.Waiting == Wait.Tx, 24) | Collect(sm => sm.Waiting == Wait.Rx, 0);
            case 0x0C:
            {
                uint result = 0;
                foreach(var sm in machines)
                {
                    result |= (uint)(Math.Min(sm.Tx.Count, 15) | (Math.Min(sm.Rx.Count, 15) << 4)) << (8 * sm.Number);
                }
                return result;
            }
            case 0x20:
            case 0x24:
            case 0x28:
            case 0x2C:
            {
                var sm = machines[(register - 0x20) / 4];
                if(sm.Rx.Count == 0)
                {
                    stalls |= 1u << (8 + sm.Number);
                    return 0;
                }
                var value = sm.Rx.Dequeue();
                Touch();
                return value;
            }
            case 0x30:
                return flags;
            case 0x38:
                return syncBypass;
            case 0x3C:
                return gpio.GetOutputs(function);
            case 0x40:
                return gpio.GetOutputEnables(function);
            case 0x44:
                return (32u << 16) | ((uint)Count << 8) | 4;
            case 0x128:
                return RawInterrupts();
            case 0x12C:
            case 0x138:
                return enabledInterrupts[register == 0x12C ? 0 : 1];
            case 0x130:
            case 0x13C:
                return forcedInterrupts[register == 0x130 ? 0 : 1];
            case 0x134:
                return InterruptStatus(0);
            case 0x140:
                return InterruptStatus(1);
            default:
                return Unhandled(register);
            }
        }

        protected override uint Peek(long register)
        {
            return register >= 0x10 && register < 0x30 ? 0 : Read(register);
        }

        protected override uint WriteOneToClear(long register)
        {
            return register == 0x08 ? 0x0F0F0F0F : register == 0x30 ? 0xFFu : 0;
        }

        protected override void Write(long register, uint value)
        {
            if(register >= 0x48 && register < 0xC8)
            {
                memory[(register - 0x48) / 4] = (ushort)value;
                return;
            }
            if(register >= 0xC8 && register < 0x128)
            {
                WriteMachine(machines[(register - 0xC8) / 0x18], (register - 0xC8) % 0x18, value);
                return;
            }
            switch(register)
            {
            case 0x00:
                foreach(var sm in machines)
                {
                    if((value & (0x10u << sm.Number)) != 0)
                    {
                        sm.Restart();
                    }
                    if((value & (0x100u << sm.Number)) != 0)
                    {
                        sm.Time = Now;
                    }
                    var enable = (value & (1u << sm.Number)) != 0;
                    if(enable && !sm.Enabled)
                    {
                        sm.Time = Math.Max(sm.Time, Now);
                    }
                    sm.Enabled = enable;
                }
                Touch();
                break;
            case 0x08:
                stalls &= ~value;
                break;
            case 0x10:
            case 0x14:
            case 0x18:
            case 0x1C:
            {
                var sm = machines[(register - 0x10) / 4];
                if(sm.Tx.Count >= sm.TxDepth)
                {
                    stalls |= 1u << (16 + sm.Number);
                    break;
                }
                sm.Tx.Enqueue(value);
                Touch();
                break;
            }
            case 0x30:
                flags &= ~value;
                Touch();
                break;
            case 0x34:
                flags |= value & 0xFF;
                Touch();
                break;
            case 0x38:
                syncBypass = value;
                break;
            case 0x12C:
            case 0x138:
                enabledInterrupts[register == 0x12C ? 0 : 1] = value & 0xFFF;
                UpdateInterrupts();
                break;
            case 0x130:
            case 0x13C:
                forcedInterrupts[register == 0x130 ? 0 : 1] = value & 0xFFF;
                UpdateInterrupts();
                break;
            default:
                Unhandled(register, value);
                break;
            }
        }

        private uint ReadMachine(StateMachine sm, long register)
        {
            switch(register)
            {
            case 0x00:
                return sm.ClockDivider;
            case 0x04:
                return sm.ExecControl | (sm.Forced.HasValue ? 1u << 31 : 0);
            case 0x08:
                return sm.ShiftControl;
            case 0x0C:
                return sm.PC;
            case 0x10:
                return sm.Forced ?? memory[sm.PC];
            default:
                return sm.PinControl;
            }
        }

        private void WriteMachine(StateMachine sm, long register, uint value)
        {
            switch(register)
            {
            case 0x00:
                sm.ClockDivider = value & 0xFFFFFF00;
                break;
            case 0x04:
                if((value & 0x60000) != 0)
                {
                    this.Log(LogLevel.Warning, "OUT_STICKY and INLINE_OUT_EN are not modelled");
                }
                sm.ExecControl = value & 0x7FFFFF9F;
                break;
            case 0x08:
                if(((value ^ sm.ShiftControl) & 0xC0000000) != 0)
                {
                    sm.Tx.Clear();
                    sm.Rx.Clear();
                }
                sm.ShiftControl = value & 0xFFFF0000;
                break;
            case 0x0C:
                return;
            case 0x10:
                sm.Forced = (ushort)value;
                break;
            default:
                sm.PinControl = value;
                break;
            }
            Touch();
        }

        // Something has changed that a state machine may have waited for
        private void Touch()
        {
            activity++;
            fifosTouched = true;
            Run();
        }

        private void Run()
        {
            again = true;
            if(running)
            {
                return;
            }
            running = true;
            try
            {
                var budget = Burst;
                while(again)
                {
                    again = false;
                    for(var sm = Next(); sm != null; sm = Next())
                    {
                        Execute(sm);
                        if(!paced && --budget == 0)
                        {
                            // Ahead of its time by the burst; from now on with the clock
                            this.Log(LogLevel.Debug, "State machine {0} runs without waiting: slowed down to its real speed", sm.Number);
                            paced = true;
                            limit = sm.Time;
                            pacer.Enabled = true;
                        }
                        if(fifosTouched && RequestsChanged != null)
                        {
                            // The DMA controller may fill or empty the FIFOs in the middle of a program
                            fifosTouched = false;
                            RequestsChanged();
                        }
                    }
                    if(fifosTouched)
                    {
                        fifosTouched = false;
                        RequestsChanged?.Invoke();
                    }
                }
                if(paced && !AnyRunnable())
                {
                    paced = false;
                    pacer.Enabled = false;
                }
                waitingForPins = false;
                foreach(var sm in machines)
                {
                    waitingForPins |= sm.Waiting == Wait.Pin;
                }
            }
            finally
            {
                running = false;
            }
            UpdateInterrupts();
        }

        private bool IsRunnable(StateMachine sm)
        {
            return (sm.Enabled || sm.Forced.HasValue) && (sm.Waiting == Wait.Nothing || sm.WaitingSince != activity);
        }

        private bool AnyRunnable()
        {
            foreach(var sm in machines)
            {
                if(IsRunnable(sm))
                {
                    return true;
                }
            }
            return false;
        }

        // The state machine whose turn it is
        private StateMachine Next()
        {
            StateMachine first = null;
            foreach(var sm in machines)
            {
                if(IsRunnable(sm) && (first == null || sm.Time < first.Time))
                {
                    first = sm;
                }
            }
            return first != null && paced && first.Time >= limit ? null : first;
        }

        private void Execute(StateMachine sm)
        {
            var forced = sm.Forced.HasValue;
            var instruction = sm.Forced ?? memory[sm.PC];
            sm.Forced = null;
            var wasWaiting = sm.Waiting != Wait.Nothing;
            if(wasWaiting)
            {
                sm.Time = Math.Max(sm.Time, Now);
            }
            Now = Math.Max(Now, sm.Time);
            sm.Waiting = Wait.Nothing;
            sm.Jumped = false;

            // Bits 8 to 12: side-set above, delay below
            var field = (instruction >> 8) & 0x1F;
            var sideBits = (int)(sm.PinControl >> 29);
            var delay = field & ((1 << (5 - sideBits)) - 1);
            var side = field >> (5 - sideBits);

            var wait = Operate(sm, instruction);
            if(sideBits > 0)
            {
                var pins = sideBits;
                var active = true;
                if((sm.ExecControl & (1u << 30)) != 0)
                {
                    pins--;
                    active = (side >> pins) != 0;
                    side &= (1 << pins) - 1;
                }
                if(active)
                {
                    WritePins((sm.ExecControl & (1u << 29)) != 0, (int)(sm.PinControl >> 10) & 0x1F, pins, (uint)side);
                }
            }
            if(trace != null)
            {
                Trace(sm);
            }
            if(wait != Wait.Nothing)
            {
                sm.Waiting = wait;
                sm.WaitingSince = activity;
                if(forced)
                {
                    sm.Forced = instruction;
                }
                stalls |= wait == Wait.Tx ? 1u << (24 + sm.Number) : wait == Wait.Rx ? 1u << sm.Number : 0;
                return;
            }
            Instructions++;
            if(!forced && !sm.Jumped)
            {
                sm.PC = sm.PC == ((sm.ExecControl >> 12) & 0x1F) ? (sm.ExecControl >> 7) & 0x1F : (sm.PC + 1) & 0x1F;
            }
            sm.Time += (ulong)(forced ? 1 : 1 + delay) * Divider(sm);
        }

        // Runs the instruction, or returns what it waits for, without having done anything
        private Wait Operate(StateMachine sm, ushort instruction)
        {
            var operand = (instruction >> 5) & 7;
            var low = (uint)instruction & 0x1F;
            var count = low == 0 ? 32 : (int)low;
            switch(instruction >> 13)
            {
            case 0: // JMP
                if(Condition(sm, operand))
                {
                    sm.Jump(low);
                }
                return Wait.Nothing;

            case 1: // WAIT
            {
                var wanted = (instruction & 0x80) != 0;
                switch(operand & 3)
                {
                case 0:
                    return ((gpio.ReadInputs() >> (int)low) & 1) != 0 == wanted ? Wait.Nothing : Wait.Pin;
                case 1:
                    return (InputPins(sm) >> (int)low & 1) != 0 == wanted ? Wait.Nothing : Wait.Pin;
                case 2:
                    var flag = 1u << Flag(sm, low);
                    if((flags & flag) != 0 != wanted)
                    {
                        return Wait.Flag;
                    }
                    if(wanted)
                    {
                        flags &= ~flag;
                        activity++;
                    }
                    return Wait.Nothing;
                default:
                    return Wait.Nothing;
                }
            }

            case 2: // IN
            {
                var push = (sm.ShiftControl & (1u << 16)) != 0 && sm.InputCount + count >= sm.PushThreshold;
                if(push && sm.Rx.Count >= sm.RxDepth)
                {
                    return Wait.Rx;
                }
                var data = operand == 0 ? InputPins(sm) : operand == 1 ? sm.X : operand == 2 ? sm.Y : operand == 6 ? sm.Input
                    : operand == 7 ? sm.Output : 0;
                data &= Mask(count);
                if(count == 32)
                {
                    sm.Input = data;
                }
                else if((sm.ShiftControl & (1u << 18)) != 0)
                {
                    sm.Input = (sm.Input >> count) | (data << (32 - count));
                }
                else
                {
                    sm.Input = (sm.Input << count) | data;
                }
                sm.InputCount = Math.Min(32, sm.InputCount + count);
                if(push)
                {
                    Push(sm);
                }
                return Wait.Nothing;
            }

            case 3: // OUT
            {
                var pull = (sm.ShiftControl & (1u << 17)) != 0;
                if(pull && sm.OutputCount >= sm.PullThreshold && !Pull(sm))
                {
                    return Wait.Tx;
                }
                uint data;
                if((sm.ShiftControl & (1u << 19)) != 0)
                {
                    data = sm.Output & Mask(count);
                    sm.Output = count == 32 ? 0 : sm.Output >> count;
                }
                else
                {
                    data = count == 32 ? sm.Output : sm.Output >> (32 - count);
                    sm.Output = count == 32 ? 0 : sm.Output << count;
                }
                sm.OutputCount = Math.Min(32, sm.OutputCount + count);
                switch(operand)
                {
                case 0:
                case 4:
                    WritePins(operand == 4, (int)sm.PinControl & 0x1F, (int)(sm.PinControl >> 20) & 0x3F, data);
                    break;
                case 1:
                    sm.X = data;
                    break;
                case 2:
                    sm.Y = data;
                    break;
                case 5:
                    sm.Jump(data & 0x1F);
                    break;
                case 6:
                    sm.Input = data;
                    sm.InputCount = count;
                    break;
                case 7:
                    sm.Forced = (ushort)data;
                    AdvanceBeforeForced(sm);
                    break;
                }
                if(pull && sm.OutputCount >= sm.PullThreshold)
                {
                    Pull(sm); // In the background
                }
                return Wait.Nothing;
            }

            case 4:
            {
                var conditional = (instruction & 0x40) != 0;
                var block = (instruction & 0x20) != 0;
                if((instruction & 0x80) == 0) // PUSH
                {
                    if(conditional && sm.InputCount < sm.PushThreshold)
                    {
                        return Wait.Nothing;
                    }
                    if(sm.Rx.Count >= sm.RxDepth)
                    {
                        if(block)
                        {
                            return Wait.Rx;
                        }
                        stalls |= 1u << sm.Number;
                        sm.Input = 0;
                        sm.InputCount = 0;
                        return Wait.Nothing;
                    }
                    Push(sm);
                    return Wait.Nothing;
                }
                // PULL. With autopull it does nothing while the shift register is full.
                if((conditional && sm.OutputCount < sm.PullThreshold) || ((sm.ShiftControl & (1u << 17)) != 0 && sm.OutputCount == 0))
                {
                    return Wait.Nothing;
                }
                if(!Pull(sm))
                {
                    if(block)
                    {
                        return Wait.Tx;
                    }
                    sm.Output = sm.X;
                    sm.OutputCount = 0;
                }
                return Wait.Nothing;
            }

            case 5: // MOV
            {
                uint data;
                switch(low & 7)
                {
                case 0:
                    data = InputPins(sm);
                    break;
                case 1:
                    data = sm.X;
                    break;
                case 2:
                    data = sm.Y;
                    break;
                case 5:
                    var level = (sm.ExecControl & 0x10) != 0 ? sm.Rx.Count : sm.Tx.Count;
                    data = level < (sm.ExecControl & 0xF) ? uint.MaxValue : 0;
                    break;
                case 6:
                    data = sm.Input;
                    break;
                case 7:
                    data = sm.Output;
                    break;
                default:
                    data = 0;
                    break;
                }
                switch(low >> 3)
                {
                case 1:
                    data = ~data;
                    break;
                case 2:
                    data = Reverse(data);
                    break;
                }
                switch(operand)
                {
                case 0:
                    WritePins(false, (int)sm.PinControl & 0x1F, (int)(sm.PinControl >> 20) & 0x3F, data);
                    break;
                case 1:
                    sm.X = data;
                    break;
                case 2:
                    sm.Y = data;
                    break;
                case 4:
                    sm.Forced = (ushort)data;
                    AdvanceBeforeForced(sm);
                    break;
                case 5:
                    sm.Jump(data & 0x1F);
                    break;
                case 6:
                    sm.Input = data;
                    sm.InputCount = 0;
                    break;
                case 7:
                    sm.Output = data;
                    sm.OutputCount = 0;
                    break;
                }
                return Wait.Nothing;
            }

            case 6: // IRQ
            {
                var flag = 1u << Flag(sm, low);
                if((instruction & 0x40) != 0)
                {
                    flags &= ~flag;
                    activity++;
                    return Wait.Nothing;
                }
                if(!sm.WaitingForFlag)
                {
                    flags |= flag;
                    activity++;
                    if((instruction & 0x20) == 0)
                    {
                        return Wait.Nothing;
                    }
                    sm.WaitingForFlag = true;
                }
                if((flags & flag) != 0)
                {
                    return Wait.Flag;
                }
                sm.WaitingForFlag = false;
                return Wait.Nothing;
            }

            default: // SET
                switch(operand)
                {
                case 0:
                case 4:
                    WritePins(operand == 4, (int)(sm.PinControl >> 5) & 0x1F, (int)(sm.PinControl >> 26) & 7, low);
                    break;
                case 1:
                    sm.X = low;
                    break;
                case 2:
                    sm.Y = low;
                    break;
                }
                return Wait.Nothing;
            }
        }

        // OUT EXEC and MOV EXEC: the program goes on behind them after the instruction they start
        private void AdvanceBeforeForced(StateMachine sm)
        {
            sm.PC = sm.PC == ((sm.ExecControl >> 12) & 0x1F) ? (sm.ExecControl >> 7) & 0x1F : (sm.PC + 1) & 0x1F;
            sm.Jumped = true;
        }

        private bool Condition(StateMachine sm, int condition)
        {
            switch(condition)
            {
            case 0:
                return true;
            case 1:
                return sm.X == 0;
            case 2:
                return sm.X-- != 0;
            case 3:
                return sm.Y == 0;
            case 4:
                return sm.Y-- != 0;
            case 5:
                return sm.X != sm.Y;
            case 6:
                return ((gpio.ReadInputs() >> (int)((sm.ExecControl >> 24) & 0x1F)) & 1) != 0;
            default:
                return sm.OutputCount < sm.PullThreshold;
            }
        }

        private static int Flag(StateMachine sm, uint index)
        {
            return (index & 0x10) != 0 ? (int)((index & 4) | ((index + sm.Number) & 3)) : (int)(index & 7);
        }

        private void Push(StateMachine sm)
        {
            sm.Rx.Enqueue(sm.Input);
            sm.Input = 0;
            sm.InputCount = 0;
            fifosTouched = true;
        }

        private bool Pull(StateMachine sm)
        {
            if(sm.Tx.Count == 0)
            {
                return false;
            }
            sm.Output = sm.Tx.Dequeue();
            sm.OutputCount = 0;
            fifosTouched = true;
            return true;
        }

        // Pin numbers wrap around after 31
        private uint InputPins(StateMachine sm)
        {
            return System.Numerics.BitOperations.RotateRight(gpio.ReadInputs(), (int)(sm.PinControl >> 15) & 0x1F);
        }

        private void WritePins(bool directions, int first, int count, uint value)
        {
            var mask = System.Numerics.BitOperations.RotateLeft(count == 0 ? 0 : Mask(count), first);
            value = System.Numerics.BitOperations.RotateLeft(value, first);
            if(directions)
            {
                gpio.SetOutputEnables(function, mask, value);
            }
            else
            {
                gpio.SetOutputs(function, mask, value);
            }
        }

        private void Trace(StateMachine sm)
        {
            var state = ((ulong)(gpio.GetOutputEnables(function) & traceMask) << 32) | (gpio.Levels & traceMask);
            if(state != traced)
            {
                traced = state;
                trace.WriteLine("{0} {1} {2:x8} {3:x8}", sm.Number, sm.PC, (uint)state, (uint)(state >> 32));
            }
        }

        private static uint Mask(int count)
        {
            return count >= 32 ? uint.MaxValue : (1u << count) - 1;
        }

        private static uint Reverse(uint value)
        {
            uint result = 0;
            for(var i = 0; i < 32; i++)
            {
                result = (result << 1) | ((value >> i) & 1);
            }
            return result;
        }

        // In 1/256 of a system clock
        private static ulong Divider(StateMachine sm)
        {
            var divider = sm.ClockDivider >> 8;
            return (divider >> 8) == 0 ? 65536UL * 256 : divider;
        }

        private uint Collect(Func<StateMachine, bool> condition, int shift)
        {
            uint result = 0;
            foreach(var sm in machines)
            {
                result |= condition(sm) ? 1u << (shift + sm.Number) : 0;
            }
            return result;
        }

        private uint RawInterrupts()
        {
            uint result = (flags & 0xF) << 8;
            foreach(var sm in machines)
            {
                result |= sm.Rx.Count > 0 ? 1u << sm.Number : 0;
                result |= sm.Tx.Count < sm.TxDepth ? 0x10u << sm.Number : 0;
            }
            return result;
        }

        private uint InterruptStatus(int line)
        {
            return (RawInterrupts() & enabledInterrupts[line]) | forcedInterrupts[line];
        }

        private void UpdateInterrupts()
        {
            SetLine(IRQ0, ref line0, InterruptStatus(0) != 0);
            SetLine(IRQ1, ref line1, InterruptStatus(1) != 0);
        }

        // Of the state machine that ran last, in 1/256 of a system clock
        private ulong Now { get; set; }

        private bool line0;
        private bool line1;
        private uint flags;
        private uint stalls;
        private uint syncBypass;
        private ulong activity;
        private bool running;
        private bool again;
        private bool fifosTouched;
        private bool waitingForPins;
        private bool paced;
        private ulong limit;
        private System.IO.StreamWriter trace;
        private uint traceMask;
        private ulong traced;

        private readonly ushort[] memory = new ushort[32];
        private readonly StateMachine[] machines = new StateMachine[Count];
        private readonly uint[] enabledInterrupts = new uint[2];
        private readonly uint[] forcedInterrupts = new uint[2];
        private readonly int function;
        private readonly LimitTimer pacer;
        private readonly RP2040_GPIO gpio;
        private readonly RP2040_Clocks clocks;

        private const int Count = 4;
        private const int Burst = 200000;
        private const uint PacerFrequency = 10000;

        private enum Wait
        {
            Nothing,
            Tx,
            Rx,
            Pin,
            Flag,
        }

        private class StateMachine
        {
            public void Reset()
            {
                Enabled = false;
                ClockDivider = 0x10000;
                ExecControl = 0x1F000;
                ShiftControl = 0xC0000;
                PinControl = 0x14000000;
                PC = 0;
                X = 0;
                Y = 0;
                Output = 0;
                Time = 0;
                Tx.Clear();
                Rx.Clear();
                Restart();
            }

            // SM_RESTART: not the program counter, X, Y and the FIFOs
            public void Restart()
            {
                Input = 0;
                InputCount = 0;
                OutputCount = 32; // Empty
                Forced = null;
                Waiting = Wait.Nothing;
                WaitingForFlag = false;
            }

            public void Jump(uint address)
            {
                PC = address;
                Jumped = true;
            }

            public int TxDepth => (ShiftControl & (1u << 30)) != 0 ? 8 : (ShiftControl & (1u << 31)) != 0 ? 0 : 4;

            public int RxDepth => (ShiftControl & (1u << 31)) != 0 ? 8 : (ShiftControl & (1u << 30)) != 0 ? 0 : 4;

            public int PullThreshold => (ShiftControl >> 25 & 0x1F) == 0 ? 32 : (int)(ShiftControl >> 25 & 0x1F);

            public int PushThreshold => (ShiftControl >> 20 & 0x1F) == 0 ? 32 : (int)(ShiftControl >> 20 & 0x1F);

            public int Number;
            public bool Enabled;
            public uint ClockDivider;
            public uint ExecControl;
            public uint ShiftControl;
            public uint PinControl;
            public uint PC;
            public uint X;
            public uint Y;
            public uint Input;
            public int InputCount;
            public uint Output;
            public int OutputCount; // Bits shifted out
            public ushort? Forced; // From the INSTR register, OUT EXEC or MOV EXEC
            public bool Jumped;
            public bool WaitingForFlag;
            public Wait Waiting;
            public ulong WaitingSince;
            public ulong Time;
            public readonly Queue<uint> Tx = new Queue<uint>();
            public readonly Queue<uint> Rx = new Queue<uint>();
        }
    }
}
