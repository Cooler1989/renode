using System;
using System.IO;
using System.Text;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // Reads the firmware's RTT log as a debug probe does: it looks for SEGGER's control block in RAM and empties the first up
    // channel every millisecond. The bytes go to a file (or named pipe) as they are; for defmt, decode them with
    //   defmt-print -e firmware.elf < log.rtt
    public class RP2040_RTT : IPeripheral
    {
        public RP2040_RTT(IMachine machine, MappedMemory memory, uint memoryAddress = 0x20000000)
        {
            this.memory = memory;
            this.memoryAddress = memoryAddress;
            poll = new LimitTimer(machine.ClockSource, 1000, this, "poll", limit: 1, direction: Direction.Ascending, enabled: false,
                workMode: WorkMode.Periodic, eventEnabled: true);
            poll.LimitReached += Poll;
        }

        // The machine was reset; RAM keeps its contents, and the firmware sets the block up again
        public void Reset()
        {
            block = -1;
            pollsToSearch = 0;
            poll.Enabled = output != null;
        }

        // The file is emptied first
        public void CreateFileBackend(string path)
        {
            output?.Dispose();
            output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            poll.Enabled = true;
        }

        public ulong BytesRead { get; private set; }

        private void Poll()
        {
            if(block < 0 || !IsBlock(block))
            {
                if(pollsToSearch-- > 0)
                {
                    return;
                }
                pollsToSearch = SearchInterval;
                block = Search();
                if(block < 0)
                {
                    return;
                }
                this.Log(LogLevel.Debug, "RTT control block at 0x{0:X8}", memoryAddress + block);
            }
            // Up channel 0, behind the ID and the two channel counts: name, buffer, size, write and read position, flags
            var channel = block + 24;
            var buffer = (long)memory.ReadDoubleWord(channel + 4) - memoryAddress;
            var size = memory.ReadDoubleWord(channel + 8);
            var write = memory.ReadDoubleWord(channel + 12);
            var read = memory.ReadDoubleWord(channel + 16);
            if(write == read || buffer < 0 || size == 0 || buffer + size > memory.Size || write >= size || read >= size)
            {
                return; // Empty, or not set up yet
            }
            if(write < read)
            {
                Copy(buffer + read, size - read);
                read = 0;
            }
            Copy(buffer + read, write - read);
            memory.WriteDoubleWord(channel + 16, write);
            output.Flush();
        }

        private void Copy(long offset, uint count)
        {
            if(count > 0)
            {
                output.Write(memory.ReadBytes(offset, (int)count), 0, (int)count);
                BytesRead += count;
            }
        }

        private long Search()
        {
            var contents = memory.ReadBytes(0, (int)memory.Size);
            for(var offset = 0; offset + 48 <= contents.Length; offset += 4)
            {
                if(contents[offset] == Id[0] && contents.AsSpan(offset, Id.Length).SequenceEqual(Id))
                {
                    return offset;
                }
            }
            return -1;
        }

        private bool IsBlock(long offset)
        {
            return memory.ReadBytes(offset, Id.Length).AsSpan().SequenceEqual(Id);
        }

        private long block = -1;
        private int pollsToSearch;
        private FileStream output;

        private readonly LimitTimer poll;
        private readonly MappedMemory memory;
        private readonly uint memoryAddress;

        private const int SearchInterval = 10;
        private static readonly byte[] Id = Encoding.ASCII.GetBytes("SEGGER RTT\0\0\0\0\0\0");
    }
}
