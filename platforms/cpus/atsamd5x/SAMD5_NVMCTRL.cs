using System;
using System.Collections.Generic;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.MTD
{
    // NVMCTRL of the SAM D5x/E5x family (DS60001507, chapter 25) for the main address space of the flash.
    // Commands complete instantly. SmartEEPROM, the auxiliary pages, bank swapping, power reduction, the
    // security bit and ECC are not modelled: such commands are discarded with PROGE and DONE and a warning.
    //
    // For tests of bootloaders: CutPower cuts the power in the middle of a chosen erase or write.
    public class SAMD5_NVMCTRL : IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral, IKnownSize
    {
        public SAMD5_NVMCTRL(IMachine machine, IMemory flash, byte bootProtection = 0xF, uint regionLocks = 0xFFFFFFFF)
        {
            if(flash == null)
            {
                throw new ConstructionException("'flash' can't be null");
            }
            if(flash.Size % (RegionCount * BlockSize) != 0 || flash.Size > AuxiliaryBase)
            {
                throw new ConstructionException($"Size of 'flash' (0x{flash.Size:X}) has to be a multiple of {RegionCount} blocks of {BlockSize} bytes and fit below 0x{AuxiliaryBase:X}");
            }
            if(bootProtection > 0xF)
            {
                throw new ConstructionException($"'{nameof(bootProtection)}' is a 4-bit field, got {bootProtection}");
            }

            this.machine = machine;
            Flash = flash;
            flashSize = (uint)flash.Size;
            regionSize = flashSize / RegionCount;
            bootloaderProtection = bootProtection;
            regionLockFuses = regionLocks;
            erasedBlock = Enumerable.Repeat((byte)0xFF, BlockSize).ToArray();
            pageBuffer = new uint[WordsPerPage];
            pageBufferLoadData = new uint[2];

            Reset();
        }

        public void Reset()
        {
            controlA = ControlAResetValue;
            interruptEnable = 0;
            interruptFlags = 0;
            address = 0;
            debugControl = 0;
            seeConfiguration = 0;
            regionUnlocked = regionLockFuses;
            bootloaderProtectionDisabled = false;
            isPowerCut = false;
            ClearPageBuffer();
            pageBufferSection = 0;
            UpdateInterrupts();
        }

        public byte ReadByte(long offset)
        {
            return (byte)ReadRegisters(offset, 1);
        }

        public ushort ReadWord(long offset)
        {
            return (ushort)ReadRegisters(offset, 2);
        }

        public uint ReadDoubleWord(long offset)
        {
            return ReadRegisters(offset, 4);
        }

        public void WriteByte(long offset, byte value)
        {
            WriteRegisters(offset, 1, value);
        }

        public void WriteWord(long offset, ushort value)
        {
            WriteRegisters(offset, 2, value);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            WriteRegisters(offset, 4, value);
        }

        // AHB write of the CPU to the main address space; only 32-bit writes are accepted by the page buffer.
        public void WritePageBuffer(long offset, uint value)
        {
            var wordIndex = (int)(offset & (PageSize - 1)) >> 2;
            var section = wordIndex >> 1;

            // PBLDATA holds one 64-bit section, so moving to another section refills the other word with ones.
            if(section != pageBufferSection)
            {
                pageBufferLoadData[0] = ErasedWord;
                pageBufferLoadData[1] = ErasedWord;
                pageBufferSection = section;
            }
            pageBufferLoadData[wordIndex & 1] = value;
            pageBuffer[2 * section] = pageBufferLoadData[0];
            pageBuffer[2 * section + 1] = pageBufferLoadData[1];
            pageBufferLoaded = true;
            address = (uint)offset & AddressMask & ~3u;

            if((WriteMode == WriteModes.DoubleWord && (wordIndex & 1) == 1)
                || (WriteMode == WriteModes.QuadWord && (wordIndex & 3) == 3))
            {
                RunCommand(Command.WriteQuadWord);
            }
            else if(WriteMode == WriteModes.Page && wordIndex == WordsPerPage - 1)
            {
                RunCommand(Command.WritePage);
            }
        }

        public void RejectPageBufferWrite(long offset, int bits)
        {
            this.Log(LogLevel.Error, "{0}-bit write at 0x{1:X} ignored: the page buffer only accepts 32-bit writes (PAC error on hardware)", bits, offset);
        }

        // The power fails in the erase or write that follows `commands` others: with `half`, that one is left half done, otherwise
        // nothing of it. The machine then starts again, as after a reset: unlike after a real loss of power, the RAM keeps its
        // contents. Several of these are cut one after the other, each counted from the one before.
        public void CutPower(uint commands, bool half = false)
        {
            cuts.Enqueue(Tuple.Create(commands, half));
        }

        // Times that this has happened
        public uint PowerCuts { get; private set; }

        // Erases and writes since the machine was created
        public ulong Changes { get; private set; }

        public GPIO IRQ { get; } = new GPIO();

        public IMemory Flash { get; }

        public long Size => 0x100;

        private uint ReadRegisters(long offset, int bytes)
        {
            var result = 0u;
            for(var i = 0; i < bytes; i++)
            {
                var current = offset + i;
                var slotValue = ReadSlot(current & ~3L);
                result |= ((slotValue >> (int)(8 * (current & 3))) & 0xFF) << (8 * i);
            }
            return result;
        }

        private void WriteRegisters(long offset, int bytes, uint value)
        {
            var end = offset + bytes;
            for(var slot = offset & ~3L; slot < end; slot += 4)
            {
                var slotValue = 0u;
                var slotMask = 0u;
                for(var current = Math.Max(slot, offset); current < Math.Min(slot + 4, end); current++)
                {
                    var lane = (int)(current & 3);
                    slotValue |= ((value >> (int)(8 * (current - offset))) & 0xFF) << (8 * lane);
                    slotMask |= 0xFFu << (8 * lane);
                }
                WriteSlot(slot, slotValue, slotMask);
            }
        }

        // Registers are viewed as double words; reads have no side effects.
        private uint ReadSlot(long slot)
        {
            switch(slot)
            {
            case 0x00:
                return controlA;
            case 0x08:
                return Parameters;
            case 0x0C:
                // INTENCLR and INTENSET both read the current interrupt enables
                return interruptEnable | (interruptEnable << 16);
            case 0x10:
                return interruptFlags | (Status << 16);
            case 0x14:
                return address;
            case 0x18:
                return regionUnlocked;
            case 0x1C:
                return pageBufferLoadData[0];
            case 0x20:
                return pageBufferLoadData[1];
            case 0x28:
                return debugControl | ((uint)seeConfiguration << 16);
            default:
                // CTRLB is write-only, ECCERR and SEESTAT read as zero (no ECC errors, SmartEEPROM disabled)
                return 0;
            }
        }

        // Bytes of the slot that are not covered by `mask` keep their value (or have no effect for write-only and write-one-to-clear registers).
        private void WriteSlot(long slot, uint value, uint mask)
        {
            switch(slot)
            {
            case 0x00:
                controlA = Merge(controlA, value, mask) & ControlAWriteMask;
                break;
            case 0x04:
                if((mask & 0xFFFF) != 0)
                {
                    ExecuteCommand(value & 0xFFFF);
                }
                break;
            case 0x0C:
                interruptEnable &= ~(value & mask & InterruptMask);
                interruptEnable |= (value >> 16) & (mask >> 16) & InterruptMask;
                UpdateInterrupts();
                break;
            case 0x10:
                interruptFlags &= ~(value & mask & ClearableFlagsMask);
                UpdateInterrupts();
                break;
            case 0x14:
                address = Merge(address, value, mask) & AddressMask;
                break;
            case 0x28:
                var merged = Merge(debugControl | ((uint)seeConfiguration << 16), value, mask);
                debugControl = (byte)(merged & DebugControlMask);
                seeConfiguration = (byte)((merged >> 16) & SeeConfigurationMask);
                break;
            default:
                this.Log(LogLevel.Warning, "Write of 0x{0:X8} to read-only or reserved register at offset 0x{1:X}", value, slot);
                break;
            }
        }

        private void ExecuteCommand(uint ctrlb)
        {
            var key = (ctrlb >> 8) & 0xFF;
            var command = (Command)(ctrlb & 0x7F);
            if(key != CommandExecutionKey)
            {
                this.Log(LogLevel.Warning, "Command {0} written with invalid execution key 0x{1:X2}, ignoring", command, key);
                interruptFlags |= (uint)InterruptFlags.ProgrammingError;
                UpdateInterrupts();
                return;
            }
            RunCommand(command);
        }

        private void RunCommand(Command command)
        {
            this.Log(LogLevel.Debug, "Executing command {0} with ADDR 0x{1:X}", command, address);

            InterruptFlags result;
            switch(command)
            {
            case Command.PageBufferClear:
                ClearPageBuffer();
                result = InterruptFlags.None;
                break;
            case Command.SoftwareReset:
                Reset();
                result = InterruptFlags.None;
                break;
            case Command.SetBootloaderProtectionDisable:
                bootloaderProtectionDisabled = true;
                result = InterruptFlags.None;
                break;
            case Command.ClearBootloaderProtectionDisable:
                bootloaderProtectionDisabled = false;
                result = InterruptFlags.None;
                break;
            case Command.EraseBlock:
            case Command.WritePage:
            case Command.WriteQuadWord:
            case Command.LockRegion:
            case Command.UnlockRegion:
                result = ExecuteAddressedCommand(command);
                break;
            default:
                result = DiscardUnsupportedCommand(command);
                break;
            }

            // DONE is raised for every command that was accepted, including discarded ones
            interruptFlags |= (uint)(result | InterruptFlags.Done);
            UpdateInterrupts();
        }

        private InterruptFlags DiscardUnsupportedCommand(Command command)
        {
            if(Enum.IsDefined(typeof(Command), command))
            {
                this.Log(LogLevel.Warning, "Command {0} (0x{1:X2}) is not supported by this model, discarding it", command, (byte)command);
            }
            else
            {
                this.Log(LogLevel.Warning, "Invalid command 0x{0:X2}, discarding it", (byte)command);
            }
            return InterruptFlags.ProgrammingError;
        }

        private InterruptFlags ExecuteAddressedCommand(Command command)
        {
            if((interruptFlags & (uint)InterruptFlags.AddressError) != 0)
            {
                this.Log(LogLevel.Warning, "Command {0} discarded because INTFLAG.ADDRE is set", command);
                return InterruptFlags.ProgrammingError;
            }

            if(address >= AuxiliaryBase && address < AuxiliaryBase + AuxiliarySize)
            {
                this.Log(LogLevel.Warning, "Command {0} at auxiliary space address 0x{1:X} is not supported by this model, discarding it", command, address);
                return InterruptFlags.ProgrammingError;
            }
            if(address >= flashSize)
            {
                this.Log(LogLevel.Warning, "Command {0} at address 0x{1:X} outside the main address space (size 0x{2:X})", command, address, flashSize);
                return InterruptFlags.AddressError;
            }

            switch(command)
            {
            case Command.LockRegion:
                regionUnlocked &= ~(1u << (int)(address / regionSize));
                return InterruptFlags.None;
            case Command.UnlockRegion:
                regionUnlocked |= 1u << (int)(address / regionSize);
                return InterruptFlags.None;
            case Command.EraseBlock:
                var blockStart = address & ~(uint)(BlockSize - 1);
                var blockError = GetProtectionError(blockStart);
                if(blockError == InterruptFlags.None)
                {
                    Flash.WriteBytes(blockStart, erasedBlock, 0, Powered(BlockSize));
                }
                return blockError;
            case Command.WritePage:
                var pageStart = address & ~(uint)(PageSize - 1);
                var pageError = GetProtectionError(pageStart);
                if(pageError == InterruptFlags.None)
                {
                    ProgramFromPageBuffer(pageStart, PageSize);
                    ClearPageBuffer();
                }
                return pageError;
            default:
                var quadWordStart = address & ~(uint)(QuadWordSize - 1);
                var quadWordError = GetProtectionError(quadWordStart);
                if(quadWordError == InterruptFlags.None)
                {
                    ProgramFromPageBuffer(quadWordStart, QuadWordSize);
                    ClearPageBuffer();
                }
                return quadWordError;
            }
        }

        private InterruptFlags GetProtectionError(uint start)
        {
            if(!bootloaderProtectionDisabled && start < BootloaderSize)
            {
                this.Log(LogLevel.Warning, "Address 0x{0:X} is in the protected bootloader section (size 0x{1:X})", start, BootloaderSize);
                return InterruptFlags.LockError | InterruptFlags.ProgrammingError;
            }
            if((regionUnlocked & (1u << (int)(start / regionSize))) == 0)
            {
                this.Log(LogLevel.Warning, "Address 0x{0:X} is in locked region {1}", start, start / regionSize);
                return InterruptFlags.LockError | InterruptFlags.ProgrammingError;
            }
            return InterruptFlags.None;
        }

        // Flash cells can only be cleared, so the buffer (all ones where nothing was written) is ANDed into the flash.
        private void ProgramFromPageBuffer(uint start, int length)
        {
            var current = Flash.ReadBytes(start, length);
            var firstWord = (int)(start & (PageSize - 1)) >> 2;
            for(var i = 0; i < length; i++)
            {
                current[i] &= (byte)(pageBuffer[firstWord + (i >> 2)] >> (8 * (i & 3)));
            }
            Flash.WriteBytes(start, current, 0, Powered(length));
        }

        // How much of a change of so many bytes is made
        private int Powered(int length)
        {
            if(isPowerCut)
            {
                return 0;
            }
            Changes++;
            if(cuts.Count == 0 || changesSinceCut++ < cuts.Peek().Item1)
            {
                return length;
            }
            var half = cuts.Dequeue().Item2;
            changesSinceCut = 0;
            PowerCuts++;
            // What the CPU does until it is reset has no effect
            isPowerCut = true;
            this.Log(LogLevel.Info, "Power cut");
            machine.RequestReset();
            return half ? length / 2 : 0;
        }

        private void ClearPageBuffer()
        {
            for(var i = 0; i < pageBuffer.Length; i++)
            {
                pageBuffer[i] = ErasedWord;
            }
            pageBufferLoadData[0] = ErasedWord;
            pageBufferLoadData[1] = ErasedWord;
            pageBufferLoaded = false;
        }

        private void UpdateInterrupts()
        {
            // INTFLAG[7:0] share the NVMCTRL_0 line; the SmartEEPROM flags of NVMCTRL_1 are never raised
            IRQ.Set((interruptFlags & interruptEnable & NvmInterruptMask) != 0);
        }

        private static uint Merge(uint current, uint value, uint mask)
        {
            return (current & ~mask) | (value & mask);
        }

        private uint Parameters => (flashSize / PageSize) | (PageSizeCode << 16);

        private uint Status => StatusReady
            | StatusAFirst
            | (pageBufferLoaded ? StatusLoad : 0u)
            | (bootloaderProtectionDisabled ? StatusBootloaderProtectionDisable : 0u)
            | ((uint)bootloaderProtection << 8);

        private uint BootloaderSize => (uint)(0xF - bootloaderProtection) * 8192;

        private WriteModes WriteMode => (WriteModes)((controlA >> 4) & 0x3);

        private uint controlA;
        private uint interruptEnable;
        private uint interruptFlags;
        private uint address;
        private uint regionUnlocked;
        private byte debugControl;
        private byte seeConfiguration;
        private bool bootloaderProtectionDisabled;
        private bool pageBufferLoaded;
        private int pageBufferSection;

        private bool isPowerCut;
        private uint changesSinceCut;

        private readonly IMachine machine;
        private readonly Queue<Tuple<uint, bool>> cuts = new Queue<Tuple<uint, bool>>();
        private readonly uint flashSize;
        private readonly uint regionSize;
        private readonly byte bootloaderProtection;
        private readonly uint regionLockFuses;
        private readonly byte[] erasedBlock;
        private readonly uint[] pageBuffer;
        private readonly uint[] pageBufferLoadData;

        private const int PageSize = 512;
        private const int QuadWordSize = 16;
        private const int BlockSize = 8192;
        private const int RegionCount = 32;
        private const int WordsPerPage = PageSize / 4;
        private const uint PageSizeCode = 6;
        private const uint ErasedWord = 0xFFFFFFFF;
        private const uint CommandExecutionKey = 0xA5;
        private const uint ControlAResetValue = 0x0004;
        private const uint ControlAWriteMask = 0xFFFC;
        private const uint InterruptMask = 0x07FF;
        private const uint NvmInterruptMask = 0x00FF;
        private const uint ClearableFlagsMask = 0x07CF;
        private const uint AddressMask = 0x00FFFFFF;
        private const uint DebugControlMask = 0x03;
        private const uint SeeConfigurationMask = 0x03;
        private const uint AuxiliaryBase = 0x00800000;
        private const uint AuxiliarySize = 0x8000;
        private const uint StatusReady = 1u << 0;
        private const uint StatusLoad = 1u << 2;
        private const uint StatusAFirst = 1u << 4;
        private const uint StatusBootloaderProtectionDisable = 1u << 5;

        [Flags]
        private enum InterruptFlags : uint
        {
            None = 0,
            Done = 1 << 0,
            AddressError = 1 << 1,
            ProgrammingError = 1 << 2,
            LockError = 1 << 3,
        }

        private enum WriteModes
        {
            Manual,
            DoubleWord,
            QuadWord,
            Page,
        }

        private enum Command : byte
        {
            ErasePage = 0x00,
            EraseBlock = 0x01,
            WritePage = 0x03,
            WriteQuadWord = 0x04,
            SoftwareReset = 0x10,
            LockRegion = 0x11,
            UnlockRegion = 0x12,
            SetPowerReductionMode = 0x13,
            ClearPowerReductionMode = 0x14,
            PageBufferClear = 0x15,
            SetSecurityBit = 0x16,
            BankSwapAndReset = 0x17,
            ChipEraseLock = 0x18,
            ChipEraseUnlock = 0x19,
            SetBootloaderProtectionDisable = 0x1A,
            ClearBootloaderProtectionDisable = 0x1B,
            ActivateSmartEepromSector0 = 0x30,
            ActivateSmartEepromSector1 = 0x31,
            SmartEepromReallocate = 0x32,
            SmartEepromFlush = 0x33,
            LockSmartEeprom = 0x34,
            UnlockSmartEeprom = 0x35,
            LockSmartEepromRegisters = 0x36,
            UnlockSmartEepromRegisters = 0x37,
        }
    }

    // The main address space of the flash. CPU writes go to the page buffer of the NVMCTRL and never to the flash
    // cells; WriteBytes (used by the file loaders) programs the backing store directly like an external programmer.
    public class SAMD5_FlashArray : IExecutableIO
    {
        public SAMD5_FlashArray(SAMD5_NVMCTRL controller)
        {
            if(controller == null)
            {
                throw new ConstructionException("'controller' can't be null");
            }
            this.controller = controller;
        }

        public void Reset()
        {
        }

        public byte ReadByte(long offset)
        {
            return controller.Flash.ReadByte(offset);
        }

        public ushort ReadWord(long offset)
        {
            return controller.Flash.ReadWord(offset);
        }

        public uint ReadDoubleWord(long offset)
        {
            return controller.Flash.ReadDoubleWord(offset);
        }

        public ulong ReadQuadWord(long offset)
        {
            return controller.Flash.ReadQuadWord(offset);
        }

        public void WriteByte(long offset, byte value)
        {
            controller.RejectPageBufferWrite(offset, 8);
        }

        public void WriteWord(long offset, ushort value)
        {
            controller.RejectPageBufferWrite(offset, 16);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            controller.WritePageBuffer(offset, value);
        }

        public void WriteQuadWord(long offset, ulong value)
        {
            controller.WritePageBuffer(offset, (uint)value);
            controller.WritePageBuffer(offset + 4, (uint)(value >> 32));
        }

        public byte[] ReadBytes(long offset, int count, IPeripheral context = null)
        {
            return controller.Flash.ReadBytes(offset, count, context);
        }

        public void WriteBytes(long offset, byte[] array, int startingIndex, int count, IPeripheral context = null)
        {
            controller.Flash.WriteBytes(offset, array, startingIndex, count, context);
        }

        public long Size => controller.Flash.Size;

        private readonly SAMD5_NVMCTRL controller;
    }
}
