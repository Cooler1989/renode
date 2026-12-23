using System;
using System.Collections.Generic;
using System.Globalization;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // Register-file stub for SAM D5x blocks that are not modelled. Every byte reads back what was last
    // written (0 after reset). Presets, given as strings in the .repl, make firmware get past ready/sync
    // polling:
    //   fixedValues:  "offset=value/length,..."  bytes that always read as the value; writes are dropped
    //   resetValues:  "offset=value/length,..."  initial contents after reset
    //   selfClearing: "offset=mask,..."          bits (one byte) that read as 0 right after being written,
    //                                            e.g. CTRLA.SWRST = "0=0x01"
    // Numbers may be decimal or 0x-prefixed; "/length" defaults to 1 byte, values are little endian.
    // The first access to each offset is logged as a warning, so the log shows which registers of an
    // unmodelled block the firmware uses. Nothing ever raises an interrupt.
    public class SAMD5_Stub : IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral, IKnownSize
    {
        public SAMD5_Stub(long size = 0x400, string fixedValues = "", string resetValues = "", string selfClearing = "")
        {
            Size = size;
            fixedBytes = ParseValues(fixedValues, nameof(fixedValues));
            resetBytes = ParseValues(resetValues, nameof(resetValues));
            selfClearMasks = new Dictionary<long, byte>();
            foreach(var entry in Split(selfClearing))
            {
                var parts = entry.Split('=');
                if(parts.Length != 2)
                {
                    throw new ConstructionException($"Invalid {nameof(selfClearing)} entry '{entry}', expected offset=mask");
                }
                selfClearMasks[ParseNumber(parts[0])] = (byte)ParseNumber(parts[1]);
            }
            storage = new Dictionary<long, byte>();
            reported = new HashSet<long>();
            Reset();
        }

        public void Reset()
        {
            storage.Clear();
            foreach(var entry in resetBytes)
            {
                storage[entry.Key] = entry.Value;
            }
        }

        public byte ReadByte(long offset)
        {
            Report(offset, "read");
            return Get(offset);
        }

        public void WriteByte(long offset, byte value)
        {
            Report(offset, "write");
            Set(offset, value);
        }

        public ushort ReadWord(long offset)
        {
            Report(offset, "read");
            return (ushort)(Get(offset) | (Get(offset + 1) << 8));
        }

        public void WriteWord(long offset, ushort value)
        {
            Report(offset, "write");
            Set(offset, (byte)value);
            Set(offset + 1, (byte)(value >> 8));
        }

        public uint ReadDoubleWord(long offset)
        {
            Report(offset, "read");
            return (uint)(Get(offset) | (Get(offset + 1) << 8) | (Get(offset + 2) << 16) | (Get(offset + 3) << 24));
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            Report(offset, "write");
            for(var i = 0; i < 4; i++)
            {
                Set(offset + i, (byte)(value >> (8 * i)));
            }
        }

        public long Size { get; }

        private byte Get(long offset)
        {
            if(fixedBytes.TryGetValue(offset, out var fixedValue))
            {
                return fixedValue;
            }
            return storage.TryGetValue(offset, out var value) ? value : (byte)0;
        }

        private void Set(long offset, byte value)
        {
            if(fixedBytes.ContainsKey(offset))
            {
                return;
            }
            if(selfClearMasks.TryGetValue(offset, out var mask))
            {
                value = (byte)(value & ~mask);
            }
            storage[offset] = value;
        }

        private void Report(long offset, string access)
        {
            if(reported.Add(offset))
            {
                this.Log(LogLevel.Warning, "Not modelled: first {0} at offset 0x{1:X}", access, offset);
            }
        }

        private static IEnumerable<string> Split(string list)
        {
            foreach(var entry in (list ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = entry.Trim();
                if(trimmed.Length > 0)
                {
                    yield return trimmed;
                }
            }
        }

        private static Dictionary<long, byte> ParseValues(string list, string name)
        {
            var result = new Dictionary<long, byte>();
            foreach(var entry in Split(list))
            {
                var parts = entry.Split('=');
                if(parts.Length != 2)
                {
                    throw new ConstructionException($"Invalid {name} entry '{entry}', expected offset=value[/length]");
                }
                var offset = ParseNumber(parts[0]);
                var valueParts = parts[1].Split('/');
                var value = (ulong)ParseNumber(valueParts[0]);
                var length = valueParts.Length > 1 ? ParseNumber(valueParts[1]) : 1;
                for(var i = 0; i < length; i++)
                {
                    result[offset + i] = (byte)(value >> (8 * i));
                }
            }
            return result;
        }

        private static long ParseNumber(string text)
        {
            text = text.Trim();
            if(text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return long.Parse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
            return long.Parse(text, CultureInfo.InvariantCulture);
        }

        private readonly Dictionary<long, byte> fixedBytes;
        private readonly Dictionary<long, byte> resetBytes;
        private readonly Dictionary<long, byte> selfClearMasks;
        private readonly Dictionary<long, byte> storage;
        private readonly HashSet<long> reported;
    }
}
