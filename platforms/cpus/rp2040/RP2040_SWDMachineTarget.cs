using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // Another machine of the same emulation as the probe's target: a SAMD51 with a Cortex-M4. Memory accesses go to that machine's bus.
    // The debug registers of the core are worked out here, and become Renode's own halts, hooks and register accesses:
    //   DHCSR (halt, run, step), DCRSR/DCRDR (core registers), DEMCR (catch the reset or a hard fault), DFSR, FPB (6 breakpoints),
    //   and the chip's DSU with its identification, reset extension and ROM table.
    //
    // Both machines must run one after the other (`emulation SetGlobalSerialExecution true` after creating them): the target then
    // stands still while the probe accesses it, and sees a halt or a breakpoint before its next instruction.
    // What the target does is visible to the probe in its next time slice, 100 us later at most.
    //
    // Not modelled: watchpoints, chip erase through the DSU, lockup other than that of an erased chip, and BKPT instructions except at the return address of a function
    // that the debugger starts, which is how flash algorithms end. Any other BKPT is a hard fault, as without a debugger.
    public class RP2040_SWDMachineTarget : IPeripheral, ISWDTarget
    {
        // The probe was reset: that does not reach the target
        public void Reset()
        {
        }

        public void Connect(string machineName)
        {
            if(!EmulationManager.Instance.CurrentEmulation.TryGetMachineByName(machineName, out machine))
            {
                throw new RecoverableException($"There is no machine {machineName}");
            }
            bus = machine.SystemBus;
            cpu = bus.GetCPUs().OfType<CortexM>().FirstOrDefault() ?? throw new RecoverableException("The target has no Cortex-M");
            // As the chip: always from address 0, not from where Renode finds the first program
            cpu.InitVectorTableOffset = 0;
            machine.MachineReset += _ => AfterReset();
            CheckForProgram();
        }

        public uint DebugPortId => 0x2BA01477;

        public uint AccessPortId => 0x24770011;

        public uint DebugBase => 0x41003003;

        // For tests and the monitor
        public bool IsHalted => halted;

        public ulong Resets { get; private set; }

        public ulong Steps { get; private set; }

        public ulong BreakpointHits { get; private set; }

        public bool Read(uint address, int size, out uint value)
        {
            value = 0;
            if(machine == null)
            {
                return false;
            }
            if(IsOwnRegister(address))
            {
                var word = ReadOwn(address & ~3u);
                value = word >> (int)(8 * (address & 3));
                value &= size == 4 ? uint.MaxValue : (1u << (8 * size)) - 1;
                return true;
            }
            if(!IsMapped(address))
            {
                return false;
            }
            value = size == 1 ? bus.ReadByte(address) : size == 2 ? bus.ReadWord(address) : bus.ReadDoubleWord(address);
            return true;
        }

        public bool Write(uint address, int size, uint value)
        {
            if(machine == null)
            {
                return false;
            }
            if(IsOwnRegister(address))
            {
                WriteOwn(address, value);
                return true;
            }
            if(!IsMapped(address))
            {
                return false;
            }
            switch(size)
            {
            case 1:
                bus.WriteByte(address, (byte)value);
                break;
            case 2:
                bus.WriteWord(address, (ushort)value);
                break;
            default:
                bus.WriteDoubleWord(address, value);
                break;
            }
            return true;
        }

        public void SetReset(bool active, bool swclk)
        {
            if(machine == null)
            {
                return;
            }
            held = active;
            if(active)
            {
                resetExtension = false;
                machine.RequestReset();
            }
            else
            {
                // SAM D: released while SWCLK is low, the core stays in reset until a debugger lets it go
                resetExtension = !swclk;
            }
            UpdateHalt();
        }

        // ---- Debug registers

        private static bool IsOwnRegister(uint address)
        {
            return (address >= 0xE000EDF0 && address < 0xE000EE00) || (address & ~3u) == 0xE000ED30 || (address & ~3u) == 0xE000ED00
                || (address >= 0xE0002000 && address < 0xE0003000) || (address >= 0x41002000 && address < 0x41004000)
                || (address >= 0xE00FF000 && address < 0xE0100000) || (address >= 0xE000EFD0 && address < 0xE000F000);
        }

        private uint ReadOwn(uint address)
        {
            switch(address)
            {
            case 0xE000EDF0:
            {
                var value = control | 0x10000 | (halted ? 1u << 17 : 0) | (lockedUp ? 1u << 19 : 0) | (wasReset ? 1u << 25 : 0) | (retired || !halted ? 1u << 24 : 0);
                this.Log(LogLevel.Noisy, "DHCSR is 0x{0:X8}", value);
                wasReset = held;
                retired = false;
                return value;
            }
            case 0xE000EDF8:
                return data;
            case 0xE000EDFC:
                return catches;
            case 0xE000ED00:
                return 0x410FC241; // Renode's Cortex-M4 has the number of a Cortex-M7
            case 0xE000ED30:
                return faultStatus;
            case 0xE0002000:
                return 0x260u | (breakpointsEnabled ? 1u : 0); // 6 comparators for code, 2 for data
            case 0x41002000:
            case 0x41002100:
                // CTRL, STATUSA, STATUSB: a debugger is there, not protected
                return (resetExtension ? 0x200u : 0) | 0x20000;
            case 0x41002018:
            case 0x41002118:
                return 0x60060301; // SAMD51P19A
            case 0x41003000:
                return 0x9F0FC003;
            case 0x41003004:
                return 2;
            default:
                if(address >= 0xE0002008 && address < 0xE0002028)
                {
                    return comparators[(address - 0xE0002008) / 4];
                }
                return Identification.TryGetValue(address, out var id) ? id : 0;
            }
        }

        private void WriteOwn(uint address, uint value)
        {
            switch(address)
            {
            case 0xE000EDF0:
                if((value >> 16) == 0xA05F)
                {
                    WriteControl(value & 0x2F);
                }
                break;
            case 0xE000EDF4:
                AccessRegister((int)value & 0x7F, (value & 0x10000) != 0);
                break;
            case 0xE000EDF8:
                data = value;
                break;
            case 0xE000EDFC:
                catches = value & 0x010F07F1;
                UpdateHooks();
                break;
            case 0xE000ED30:
                faultStatus &= ~value;
                break;
            case 0xE0002000:
                if((value & 2) != 0)
                {
                    breakpointsEnabled = (value & 1) != 0;
                    UpdateHooks();
                }
                break;
            case 0x41002001:
            case 0x41002101:
                if((value & 2) != 0)
                {
                    resetExtension = false;
                    UpdateHalt();
                }
                break;
            default:
                if(address >= 0xE0002008 && address < 0xE0002028)
                {
                    comparators[(address - 0xE0002008) / 4] = value;
                    UpdateHooks();
                }
                else if(address == 0x41002000 && value != 0)
                {
                    this.Log(LogLevel.Warning, "Chip erase and the other functions of the DSU are not modelled");
                }
                break;
            }
        }

        // DEBUGEN, HALT, STEP, MASKINTS, SNAPSTALL
        private void WriteControl(uint value)
        {
            this.Log(LogLevel.Noisy, "DHCSR = 0x{0:X}, PC 0x{1:X8}, halted {2}", value, Register(CortexMRegisters.PC), halted);
            control = value;
            if((value & 1) == 0)
            {
                control &= ~0xFu;
                Run();
            }
            else if((value & 2) != 0)
            {
                Halt(Halted);
            }
            else if(halted)
            {
                if((value & 4) != 0)
                {
                    Step((value & 8) != 0);
                }
                else
                {
                    Run();
                }
            }
            UpdateHooks();
        }

        private void Halt(uint reason)
        {
            if(halted)
            {
                return;
            }
            this.Log(LogLevel.Noisy, "Halted, reason {0}, PC 0x{1:X8}", reason, Register(CortexMRegisters.PC));
            halted = true;
            control |= 2; // The core sets C_HALT itself, whatever has stopped it. Debuggers write it back with the next command.
            lockedUp = false;
            faultStatus |= reason;
            UpdateHalt();
        }

        private void Run()
        {
            if(!halted)
            {
                return;
            }
            StopStepping();
            if(LocksUp())
            {
                return;
            }
            // The end of a function that the debugger has started: BKPT at its return address
            returnHook = null;
            var back = cpu.LR.RawValue & ~1UL;
            if((control & 1) != 0 && back < 0xE0000000 && IsMapped((uint)back) && bus.ReadWord(back) >> 8 == 0xBE)
            {
                returnHook = (uint)back;
            }
            UpdateHooks();
            halted = false;
            UpdateHalt();
        }

        // One instruction. The core runs with blocks of one instruction, and halts at the beginning of the second.
        private void Step(bool maskInterrupts)
        {
            if(LocksUp())
            {
                return;
            }
            if(!stepping)
            {
                stepping = true;
                blockLength = cpu.MaximumBlockSize;
                cpu.MaximumBlockSize = 1;
                SetBlockHook(OnInstruction);
            }
            UpdateHooks();
            instructions = 0;
            if(maskInterrupts)
            {
                savedMask = Register(CortexMRegisters.PRIMASK);
                SetRegister(CortexMRegisters.PRIMASK, 1);
            }
            else
            {
                savedMask = null;
            }
            Steps++;
            halted = false;
            UpdateHalt();
        }

        // Let go where there is no code, the core of an erased chip is in lockup again at once
        private bool LocksUp()
        {
            // Until the debugger gives it an address
            if(!noProgram && IsMapped(Register(CortexMRegisters.PC) & ~1u))
            {
                return false;
            }
            halted = false;
            lockedUp = true;
            UpdateHalt();
            return true;
        }

        private void OnInstruction(ulong address, uint size)
        {
            if(!stepping || halted || ++instructions < 2)
            {
                return;
            }
            if(savedMask == 0 && Register(CortexMRegisters.PRIMASK) == 1)
            {
                SetRegister(CortexMRegisters.PRIMASK, 0);
            }
            savedMask = null;
            Halt(Halted);
        }

        private void StopStepping()
        {
            if(stepping)
            {
                stepping = false;
                SetBlockHook(null);
                cpu.MaximumBlockSize = blockLength;
            }
        }

        private void OnHook(ICpuSupportingGdb core, ulong address)
        {
            if((control & 1) == 0 || halted)
            {
                return;
            }
            if(address == faultHook)
            {
                Halt(VectorCatch);
                return;
            }
            BreakpointHits++;
            Halt(Breakpoint);
        }

        // Hooks where the core has to stop: breakpoints, the return address, the hard fault handler
        private void UpdateHooks()
        {
            var wanted = new HashSet<uint>();
            if((control & 1) != 0)
            {
                // A step from a breakpoint must get away from it: debuggers switch breakpoints off for that, as on the chip
                foreach(var comparator in breakpointsEnabled ? comparators.Take(6) : new uint[0])
                {
                    if((comparator & 1) != 0)
                    {
                        var address = comparator & 0x1FFFFFFC;
                        if((comparator & 0x40000000) != 0)
                        {
                            wanted.Add(address);
                        }
                        if((comparator & 0x80000000) != 0)
                        {
                            wanted.Add(address | 2);
                        }
                    }
                }
                if(returnHook.HasValue)
                {
                    wanted.Add(returnHook.Value);
                }
                faultHook = null;
                if((catches & CatchHardFault) != 0)
                {
                    faultHook = bus.ReadDoubleWord(cpu.VectorTableOffset + 12) & ~1u;
                    wanted.Add((uint)faultHook);
                }
            }
            foreach(var address in hooks.Except(wanted).ToList())
            {
                cpu.RemoveHook(address, OnHook);
                hooks.Remove(address);
            }
            foreach(var address in wanted.Except(hooks).ToList())
            {
                cpu.AddHook(address, OnHook);
                hooks.Add(address);
            }
        }

        private void AfterReset()
        {
            Resets++;
            wasReset = true;
            retired = false;
            returnHook = null;
            StopStepping();
            halted = false;
            if((control & 1) != 0 && ((catches & CatchReset) != 0 || (control & 2) != 0))
            {
                halted = true;
                control |= 2;
                faultStatus |= (catches & CatchReset) != 0 ? VectorCatch : Halted;
            }
            UpdateHooks();
            CheckForProgram();
            if(halted && !noProgram)
            {
                // Renode fetches these when the core begins to run, but a debugger wants to see them now
                SetRegister(CortexMRegisters.SP, bus.ReadDoubleWord(0));
                cpu.PC = bus.ReadDoubleWord(4);
            }
        }

        // With an erased flash the core of the chip is in lockup after the first two faults. A debugger can halt it, and then use it.
        private void CheckForProgram()
        {
            noProgram = bus.ReadDoubleWord(4) == uint.MaxValue;
            lockedUp = noProgram && !halted;
            UpdateHalt();
        }

        private void UpdateHalt()
        {
            var stop = halted || held || resetExtension || lockedUp;
            if(cpu.IsHalted == stop)
            {
                return;
            }
            cpu.IsHalted = stop;
            if(!stop)
            {
                retired = true;
                // A core that has slept in WFI goes on: the debugger may have given it something else to do
                (Private("TlibCleanWfiProcState") as Action)?.Invoke();
            }
        }

        // DCRSR: the numbers of the architecture
        private void AccessRegister(int number, bool write)
        {
            this.Log(LogLevel.Noisy, "{0} of core register {1}", write ? "Write" : "Read", number);
            if(number <= 12 || number == 14)
            {
                Access((CortexMRegisters)number, write);
            }
            else if(number == 13)
            {
                Access(CortexMRegisters.SP, write);
            }
            else if(number == 15)
            {
                if(write)
                {
                    noProgram = false;
                    cpu.PC = data | 1; // Not as a register: the core has to know that it need not look for its reset vector
                }
                else
                {
                    data = Register(CortexMRegisters.PC) & ~1u;
                }
            }
            else if(number == 16)
            {
                Access(CortexMRegisters.CPSR, write);
            }
            else if(number == 17 || number == 18)
            {
                Access(number == 17 ? CortexMRegisters.MSPCURR : CortexMRegisters.PSPCURR, write);
            }
            else if(number == 20)
            {
                var parts = new[] { CortexMRegisters.PRIMASK, CortexMRegisters.BasePri, CortexMRegisters.FAULTMASK, CortexMRegisters.Control };
                if(write)
                {
                    for(var i = 0; i < 4; i++)
                    {
                        SetRegister(parts[i], (data >> (8 * i)) & 0xFF);
                    }
                }
                else
                {
                    data = 0;
                    for(var i = 0; i < 4; i++)
                    {
                        data |= (Register(parts[i]) & 0xFF) << (8 * i);
                    }
                }
            }
            else if(number == 33)
            {
                Access(CortexMRegisters.FPSCR, write);
            }
            else if(number >= 64 && number < 96)
            {
                // Two single registers share a double one
                var index = (int)CortexMRegisters.D0 + (number - 64) / 2;
                var shift = 32 * (number & 1);
                var pair = cpu.GetRegister(index).RawValue;
                if(write)
                {
                    cpu.SetRegister(index, RegisterValue.Create((pair & ~(0xFFFFFFFFUL << shift)) | ((ulong)data << shift), 64));
                }
                else
                {
                    data = (uint)(pair >> shift);
                }
            }
            else
            {
                this.Log(LogLevel.Warning, "Core register {0} is not modelled", number);
                data = 0;
            }
        }

        private void Access(CortexMRegisters register, bool write)
        {
            if(write)
            {
                SetRegister(register, data);
            }
            else
            {
                data = Register(register);
            }
        }

        private uint Register(CortexMRegisters register)
        {
            return (uint)cpu.GetRegister((int)register).RawValue;
        }

        private void SetRegister(CortexMRegisters register, uint value)
        {
            cpu.SetRegister((int)register, RegisterValue.Create(value, 32));
        }

        private bool IsMapped(uint address)
        {
            return bus.WhatPeripheralIsAt(address) != null;
        }

        // SetHookAtBlockBegin and ClearTranslationCache of the core pause its machine. That cannot be done from here, in the middle of a
        // time slice, and is not needed: the target stands still. So the same without the pause.
        private void SetBlockHook(Action<ulong, uint> hook)
        {
            Field("blockBeginUserHook").SetValue(cpu, hook);
            typeof(TranslationCPU).GetMethod("UpdateBlockBeginHookPresent", Hidden)?.Invoke(cpu, null);
            (Private("TlibInvalidateTranslationCache") as Action)?.Invoke();
        }

        private object Private(string name)
        {
            return Field(name).GetValue(cpu);
        }

        private static FieldInfo Field(string name)
        {
            return typeof(TranslationCPU).GetField(name, Hidden) ?? throw new RecoverableException($"Renode's cores have no {name} any more");
        }

        private IMachine machine;
        private IBusController bus;
        private CortexM cpu;

        private bool halted;
        private bool noProgram;
        private bool lockedUp;
        private bool held;
        private bool resetExtension;
        private bool wasReset = true;
        private bool retired;
        private bool stepping;
        private int instructions;
        private uint? savedMask;
        private int blockLength;
        private uint control;
        private uint data;
        private uint catches;
        private uint faultStatus;
        private bool breakpointsEnabled;
        private uint? returnHook;
        private ulong? faultHook;

        private readonly uint[] comparators = new uint[8];
        private readonly HashSet<uint> hooks = new HashSet<uint>();

        private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        private const uint Halted = 1;
        private const uint Breakpoint = 2;
        private const uint VectorCatch = 8;
        private const uint CatchReset = 1;
        private const uint CatchHardFault = 1u << 10;

        // The chip's ROM table (DSU, from the datasheet), ARM's ROM table of the Cortex-M4 and the components in it
        private static readonly Dictionary<uint, uint> Identification = Components();

        private static Dictionary<uint, uint> Components()
        {
            var result = new Dictionary<uint, uint>
            {
                { 0xE00FF000, 0xFFF0F003 }, { 0xE00FF004, 0xFFF02003 }, { 0xE00FF008, 0xFFF03003 }, { 0xE00FF00C, 0xFFF01003 },
                { 0xE00FF010, 0xFFF41002 }, { 0xE00FF014, 0xFFF42002 }, { 0xE00FFFCC, 1 },
            };
            // At the end of each: peripheral ID 4, then 0 to 3, and the component ID with its class
            void Add(uint page, uint id4, uint id3210, uint kind)
            {
                result[page + 0xFD0] = id4;
                for(var i = 0; i < 4; i++)
                {
                    result[page + 0xFE0 + 4 * (uint)i] = (id3210 >> (8 * i)) & 0xFF;
                }
                result[page + 0xFF0] = 0x0D;
                result[page + 0xFF4] = kind << 4;
                result[page + 0xFF8] = 0x05;
                result[page + 0xFFC] = 0xB1;
            }
            Add(0x41003000, 0, 0x0009FCD0, 1);
            Add(0xE00FF000, 4, 0x000BB4C4, 1);
            Add(0xE000E000, 4, 0x000BB00C, 0xE);
            Add(0xE0002000, 4, 0x002BB003, 0xE);
            return result;
        }
    }
}
