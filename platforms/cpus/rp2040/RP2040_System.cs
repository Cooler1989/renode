using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // Chip identification: RP2040 B2.
    public class RP2040_SysInfo : RP2040_Peripheral
    {
        public RP2040_SysInfo(IMachine machine) : base(machine)
        {
        }

        public override void Reset()
        {
        }

        protected override uint Read(long register)
        {
            switch(register)
            {
            case 0x00:
                return 0x20002927; // CHIP_ID
            case 0x04:
                return 2; // PLATFORM: ASIC
            default:
                return Unhandled(register);
            }
        }

        protected override void Write(long register, uint value)
        {
            Unhandled(register, value);
        }
    }

    // Reset controller: a block whose bit is set is put into its reset state, and is ready once the bit is cleared.
    // Accesses to a block that is held in reset are not stopped, unlike on the chip.
    public class RP2040_Resets : RP2040_Peripheral
    {
        public RP2040_Resets(IMachine machine) : base(machine)
        {
            Reset();
        }

        // After a chip reset all blocks are in reset; they are reset by the machine
        public override void Reset()
        {
            held = All;
            watchdogSelect = 0;
        }

        protected override uint Read(long register)
        {
            switch(register)
            {
            case 0x0:
                return held;
            case 0x4:
                return watchdogSelect;
            case 0x8:
                return ~held & All;
            default:
                return Unhandled(register);
            }
        }

        protected override void Write(long register, uint value)
        {
            switch(register)
            {
            case 0x0:
                var entering = value & ~held & All;
                held = value & All;
                for(var bit = 0; bit < Blocks.Length; bit++)
                {
                    if((entering & (1u << bit)) != 0 && Blocks[bit] != 0)
                    {
                        this.Log(LogLevel.Noisy, "Reset of the block at 0x{0:X}", Blocks[bit]);
                        machine.SystemBus.WhatPeripheralIsAt(Blocks[bit])?.Reset();
                    }
                }
                break;
            case 0x4:
                watchdogSelect = value & All;
                break;
            default:
                Unhandled(register, value);
                break;
            }
        }

        private uint held;
        private uint watchdogSelect;

        private const uint All = 0x1FFFFFF;

        // By bit number; 0: JTAG, which is not modelled
        private static readonly ulong[] Blocks =
        {
            0x4004C000, 0x40030000, 0x50000000, 0x40044000, 0x40048000, 0x40014000, 0x40018000, 0, 0x4001C000, 0x40020000,
            0x50200000, 0x50300000, 0x40028000, 0x4002C000, 0x40050000, 0x4005C000, 0x4003C000, 0x40040000, 0x40004000,
            0x40000000, 0x4006C000, 0x40054000, 0x40034000, 0x40038000, 0x50110000,
        };
    }

    // Power-on state machine: holds core 1 in reset, and resets the SIO. The other blocks report ready, and forcing them off
    // does nothing.
    public class RP2040_PSM : RP2040_Peripheral
    {
        public RP2040_PSM(IMachine machine, ICPU core1 = null, IPeripheral sio = null) : base(machine)
        {
            this.core1 = core1;
            this.sio = sio;
        }

        public override void Reset()
        {
            forcedOn = 0;
            forcedOff = 0;
            WatchdogSelect = 0;
        }

        public uint WatchdogSelect { get; private set; }

        protected override uint Read(long register)
        {
            switch(register)
            {
            case 0x0:
                return forcedOn;
            case 0x4:
                return forcedOff;
            case 0x8:
                return WatchdogSelect;
            case 0xC:
                return All & ~forcedOff;
            default:
                return Unhandled(register);
            }
        }

        protected override void Write(long register, uint value)
        {
            switch(register)
            {
            case 0x0:
                forcedOn = value & All;
                break;
            case 0x4:
                var changed = (value ^ forcedOff) & All;
                forcedOff = value & All;
                if((changed & ~(Core1 | SIO)) != 0)
                {
                    this.Log(LogLevel.Warning, "Only core 1 and SIO can be forced off, not 0x{0:X}", changed & ~(Core1 | SIO));
                }
                if((changed & forcedOff & SIO) != 0)
                {
                    sio?.Reset();
                }
                if((changed & Core1) != 0 && core1 != null)
                {
                    HoldCore1((forcedOff & Core1) != 0);
                }
                break;
            case 0x8:
                WatchdogSelect = value & All;
                break;
            default:
                Unhandled(register, value);
                break;
            }
        }

        // Core 1 is changed when both cores stand still, at the end of the current time slice. The pause is an internal one, so
        // that GDB does not take it for a stop.
        private void HoldCore1(bool hold)
        {
            machine.LocalTimeSource.ExecuteInNearestSyncedState(_ =>
            {
                if(!hold)
                {
                    core1.IsHalted = false;
                    return;
                }
                using(machine.ObtainPausedState(true))
                {
                    core1.Reset();
                    core1.IsHalted = true;
                }
            });
        }

        private uint forcedOn;
        private uint forcedOff;

        private readonly ICPU core1;
        private readonly IPeripheral sio;

        private const uint All = 0x1FFFF;
        private const uint Core1 = 1u << 16;
        private const uint SIO = 1u << 14;
    }

    // Voltage regulator (always regulating) and the reason of the last chip reset. The reason survives watchdog resets.
    public class RP2040_VregAndChipReset : RP2040_Peripheral
    {
        public RP2040_VregAndChipReset(IMachine machine) : base(machine)
        {
            Reset();
        }

        public override void Reset()
        {
            regulator = 0xB1;
            brownOut = 0x91;
            restartFlag = 0;
            reason = PowerOn;
        }

        // For tests: the RUN pin was the last reason
        public void ResetByRunPin()
        {
            reason = RunPin;
        }

        protected override uint Read(long register)
        {
            switch(register)
            {
            case 0x0:
                return regulator | 0x1000;
            case 0x4:
                return brownOut;
            case 0x8:
                return reason | restartFlag;
            default:
                return Unhandled(register);
            }
        }

        protected override void Write(long register, uint value)
        {
            switch(register)
            {
            case 0x0:
                regulator = value & 0xF3;
                break;
            case 0x4:
                brownOut = value & 0xF1;
                break;
            case 0x8:
                restartFlag &= ~value;
                break;
            default:
                Unhandled(register, value);
                break;
            }
        }

        protected override uint WriteOneToClear(long register)
        {
            return register == 0x8 ? 1u << 24 : 0;
        }

        private uint regulator;
        private uint brownOut;
        private uint restartFlag;
        private uint reason;

        private const uint PowerOn = 1u << 8;
        private const uint RunPin = 1u << 16;
    }

    // Watchdog, and the 1 us tick that also drives the timer. A reset by it keeps the scratch registers, its reason, the RAM
    // and the flash. Whether the cores are reset depends on PSM.WDSEL, as on the chip; the choice of other blocks there and in
    // RESETS.WDSEL is not modelled: all of them are reset with the cores.
    public class RP2040_Watchdog : RP2040_Peripheral, IGPIOReceiver
    {
        public RP2040_Watchdog(IMachine machine, RP2040_Clocks clocks, RP2040_PSM psm, RP2040_VregAndChipReset chipReset) : base(machine)
        {
            this.clocks = clocks;
            this.psm = psm;
            this.chipReset = chipReset;
            // RP2040-E1: the counter goes down by 2 with each tick
            counter = new LimitTimer(machine.ClockSource, 2000000, this, "watchdog", limit: MaxLoad, direction: Direction.Descending,
                enabled: false, workMode: WorkMode.OneShot, eventEnabled: true);
            counter.LimitReached += () => ResetChip(TimerReason, "it was not fed");
            clocks.Changed += UpdateTick;
            Reset();
        }

        public override void Reset()
        {
            Array.Clear(scratch, 0, scratch.Length);
            reason = 0;
            Restart();
        }

        // Input 0: a core asks for a reset (AIRCR.SYSRESETREQ). Not checked against the chip: here it resets everything.
        public void OnGPIO(int number, bool value)
        {
            if(value)
            {
                RequestReset(0, "a core asked for it");
            }
        }

        // 0 while the tick is off
        public uint TickFrequency { get; private set; }

        // Number of resets by the watchdog since the start
        public int Resets { get; private set; }

        public event Action TickChanged;

        protected override uint Read(long register)
        {
            switch(register)
            {
            case 0x00:
                SyncTime();
                return control | (counter.Enabled ? Enable : 0) | (uint)counter.Value;
            case 0x04:
                return 0;
            case 0x08:
                return reason;
            case 0x2C:
                return tick | ((tick & TickEnable) != 0 ? 0x400u : 0);
            default:
                return register >= 0x0C && register < 0x2C ? scratch[(register - 0x0C) / 4] : Unhandled(register);
            }
        }

        protected override void Write(long register, uint value)
        {
            switch(register)
            {
            case 0x00:
                control = value & PauseBits;
                counter.Enabled = (value & Enable) != 0;
                if((value & Trigger) != 0)
                {
                    ResetChip(ForceReason, "the firmware asked for it");
                }
                break;
            case 0x04:
                SyncTime();
                counter.Value = value & MaxLoad;
                break;
            case 0x08:
                break;
            case 0x2C:
                tick = value & 0x3FF;
                UpdateTick();
                break;
            default:
                if(register >= 0x0C && register < 0x2C)
                {
                    scratch[(register - 0x0C) / 4] = value;
                    break;
                }
                Unhandled(register, value);
                break;
            }
        }

        private void Restart()
        {
            control = PauseBits;
            counter.Enabled = false;
            counter.Value = 0;
            tick = TickEnable;
            UpdateTick();
        }

        private void UpdateTick()
        {
            var cycles = tick & 0x1FF;
            var frequency = (tick & TickEnable) != 0 && cycles != 0 ? clocks.Reference / cycles : 0;
            if(frequency == TickFrequency)
            {
                return;
            }
            TickFrequency = frequency;
            if(frequency != 0)
            {
                counter.Frequency = 2UL * frequency;
            }
            TickChanged?.Invoke();
        }

        private void ResetChip(uint why, string text)
        {
            if((psm.WatchdogSelect & Cores) == 0)
            {
                this.Log(LogLevel.Warning, "Fired ({0}), but PSM.WDSEL selects no core: nothing is reset", text);
                reason = why;
                return;
            }
            RequestReset(why, text);
        }

        private void RequestReset(uint why, string text)
        {
            if(resetting)
            {
                return;
            }
            resetting = true;
            this.Log(LogLevel.Info, "Chip reset: {0}", text);
            machine.RequestResetInSafeState(() =>
            {
                Resets++;
                reason = why;
                resetting = false;
                Restart();
            }, new List<IPeripheral> { this, chipReset });
        }

        private uint control;
        private uint reason;
        private uint tick;
        private bool resetting;

        private readonly uint[] scratch = new uint[8];
        private readonly LimitTimer counter;
        private readonly RP2040_Clocks clocks;
        private readonly RP2040_PSM psm;
        private readonly RP2040_VregAndChipReset chipReset;

        private const uint MaxLoad = 0xFFFFFF;
        private const uint PauseBits = 0x07000000;
        private const uint Enable = 1u << 30;
        private const uint Trigger = 1u << 31;
        private const uint TickEnable = 1u << 9;
        private const uint TimerReason = 1;
        private const uint ForceReason = 2;
        private const uint Cores = 3u << 15;
    }

    // 64-bit microsecond timer with four alarms. It counts the watchdog's tick, so it stands still until that is set up.
    public class RP2040_Timer : RP2040_Peripheral, INumberedGPIOOutput
    {
        public RP2040_Timer(IMachine machine, RP2040_Watchdog watchdog) : base(machine)
        {
            this.watchdog = watchdog;
            counter = new LimitTimer(machine.ClockSource, 1000000, this, "counter", limit: ulong.MaxValue, direction: Direction.Ascending,
                enabled: false, workMode: WorkMode.Periodic);
            var connections = new Dictionary<int, IGPIO>();
            for(var i = 0; i < alarms.Length; i++)
            {
                var number = i;
                connections[i] = new GPIO();
                alarms[i] = new LimitTimer(machine.ClockSource, 1000000, this, $"alarm{i}", limit: 1UL << 32, direction: Direction.Ascending,
                    enabled: false, workMode: WorkMode.OneShot, eventEnabled: true);
                alarms[i].LimitReached += () =>
                {
                    armed &= ~(1u << number);
                    raw |= 1u << number;
                    UpdateInterrupts();
                };
            }
            Connections = connections;
            watchdog.TickChanged += UpdateClock;
            Reset();
        }

        public override void Reset()
        {
            counter.Value = 0;
            armed = 0;
            raw = 0;
            enabled = 0;
            forced = 0;
            paused = false;
            debugPause = 7;
            latchedHigh = 0;
            writtenLow = 0;
            Array.Clear(alarmTimes, 0, alarmTimes.Length);
            foreach(var alarm in alarms)
            {
                alarm.Enabled = false;
            }
            UpdateClock();
            UpdateInterrupts();
        }

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        // Microseconds since the last reset
        public ulong Now => counter.Value;

        protected override uint Read(long register)
        {
            switch(register)
            {
            case 0x08:
                return latchedHigh;
            case 0x0C:
                SyncTime();
                latchedHigh = (uint)(counter.Value >> 32);
                return (uint)counter.Value;
            case 0x10:
            case 0x14:
            case 0x18:
            case 0x1C:
                return alarmTimes[(register - 0x10) / 4];
            case 0x20:
                SyncTime();
                return armed;
            case 0x24:
                SyncTime();
                return (uint)(counter.Value >> 32);
            case 0x28:
                SyncTime();
                return (uint)counter.Value;
            case 0x2C:
                return debugPause;
            case 0x30:
                return paused ? 1u : 0;
            case 0x34:
                SyncTime();
                return raw;
            case 0x38:
                return enabled;
            case 0x3C:
                return forced;
            case 0x40:
                SyncTime();
                return (raw & enabled) | forced;
            default:
                return Unhandled(register);
            }
        }

        protected override void Write(long register, uint value)
        {
            switch(register)
            {
            case 0x00:
                SyncTime();
                counter.Value = ((ulong)value << 32) | writtenLow;
                break;
            case 0x04:
                writtenLow = value;
                break;
            case 0x10:
            case 0x14:
            case 0x18:
            case 0x1C:
                Arm((int)(register - 0x10) / 4, value);
                break;
            case 0x20:
                SyncTime();
                armed &= ~value;
                for(var i = 0; i < alarms.Length; i++)
                {
                    if((value & (1u << i)) != 0)
                    {
                        alarms[i].Enabled = false;
                    }
                }
                break;
            case 0x2C:
                debugPause = value & 6;
                break;
            case 0x30:
                paused = (value & 1) != 0;
                UpdateClock();
                break;
            case 0x34:
                raw &= ~value;
                UpdateInterrupts();
                break;
            case 0x38:
                enabled = value & 0xF;
                UpdateInterrupts();
                break;
            case 0x3C:
                forced = value & 0xF;
                UpdateInterrupts();
                break;
            default:
                Unhandled(register, value);
                break;
            }
        }

        protected override uint WriteOneToClear(long register)
        {
            return register == 0x20 || register == 0x34 ? 0xFu : 0;
        }

        // An alarm goes off when the lower 32 bits of the time are equal to it
        private void Arm(int number, uint time)
        {
            SyncTime();
            alarmTimes[number] = time;
            armed |= 1u << number;
            var alarm = alarms[number];
            alarm.Enabled = false;
            alarm.Limit = Math.Max(1, time - (uint)counter.Value);
            alarm.Value = 0;
            alarm.Enabled = Running;
        }

        private bool Running => watchdog.TickFrequency != 0 && !paused;

        private void UpdateClock()
        {
            if(watchdog.TickFrequency != 0)
            {
                counter.Frequency = watchdog.TickFrequency;
                foreach(var alarm in alarms)
                {
                    alarm.Frequency = watchdog.TickFrequency;
                }
            }
            counter.Enabled = Running;
            for(var i = 0; i < alarms.Length; i++)
            {
                alarms[i].Enabled = Running && (armed & (1u << i)) != 0;
            }
        }

        private void UpdateInterrupts()
        {
            var active = (raw & enabled) | forced;
            for(var i = 0; i < alarms.Length; i++)
            {
                Connections[i].Set((active & (1u << i)) != 0);
            }
        }

        private uint armed;
        private uint raw;
        private uint enabled;
        private uint forced;
        private bool paused;
        private uint debugPause;
        private uint latchedHigh;
        private uint writtenLow;

        private readonly uint[] alarmTimes = new uint[4];
        private readonly LimitTimer[] alarms = new LimitTimer[4];
        private readonly LimitTimer counter;
        private readonly RP2040_Watchdog watchdog;
    }
}
