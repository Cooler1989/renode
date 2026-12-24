using System;
using System.Collections.Generic;
using System.IO;

using Antmicro.Renode.Backends.Display;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.SPI;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.Video
{
    // ILI9341 TFT controller with a 240x320 panel on 4-wire SPI, 16 bits per pixel.
    //
    // GPIO input 0: D/CX (low = command), 1: RESX (active low).
    //
    // The picture is shown as the user of a Wio Terminal sees it, 320x240: the panel is mounted so that
    // MADCTL = MX | MY | MV (0xE8 with BGR; setRotation(3) in Arduino, LandscapeFlipped in Rust) is upright.
    //
    // Commands that set up voltages, gamma and timing are accepted and ignored. Not modelled: reading from the
    // display (always 0), 18-bit pixels, vertical scrolling, partial and idle mode.
    public class ILI9341 : AutoRepaintingVideo, ISPIPeripheral, IGPIOReceiver
    {
        public ILI9341(IMachine machine) : base(machine)
        {
            Reset();
            // little-endian RGB565 words
            Reconfigure(ViewWidth, ViewHeight, PixelFormat.RGB565);
        }

        public override void Reset()
        {
            // The frame memory keeps its contents
            command = 0;
            arguments.Clear();
            accessControl = 0;
            inverted = false;
            displayOn = false;
            sleeping = true;
            columnStart = 0;
            columnEnd = PanelWidth - 1;
            pageStart = 0;
            pageEnd = PanelHeight - 1;
            column = 0;
            page = 0;
            pixelHighByte = null;
        }

        public void OnGPIO(int number, bool value)
        {
            switch(number)
            {
                case 0:
                    isData = value;
                    break;
                case 1:
                    if(!value)
                    {
                        Reset();
                    }
                    inReset = !value;
                    break;
                default:
                    this.Log(LogLevel.Warning, "GPIO input {0} out of range", number);
                    break;
            }
        }

        public byte Transmit(byte data)
        {
            if(inReset)
            {
                return 0;
            }
            if(!isData)
            {
                StartCommand(data);
            }
            else if(command == MemoryWrite || command == MemoryWriteContinue)
            {
                if(pixelHighByte == null)
                {
                    pixelHighByte = data;
                }
                else
                {
                    WritePixel((ushort)((pixelHighByte.Value << 8) | data));
                    pixelHighByte = null;
                }
            }
            else
            {
                arguments.Add(data);
                HandleArguments();
            }
            return 0;
        }

        public void FinishTransmission()
        {
            // Commands and pixel data may be split over several chip select cycles
        }

        // Colour of a pixel in the upright view as RGB565; what is in the frame memory, even while the display is off
        public ushort GetPixel(int x, int y)
        {
            return view[y * ViewWidth + x];
        }

        public void SaveScreenshot(WriteFilePath file)
        {
            Repaint();
            using(var png = TakeScreenshot().ToPng())
            using(var output = File.Create(file))
            {
                png.CopyTo(output);
            }
        }

        public bool IsOn => displayOn && !sleeping;

        // Pixels written since the machine was created
        public ulong PixelsWritten { get; private set; }

        // Pixels that are not black
        public int LitPixels
        {
            get
            {
                var result = 0;
                foreach(var pixel in view)
                {
                    result += pixel != 0 ? 1 : 0;
                }
                return result;
            }
        }

        protected override void Repaint()
        {
            if(!IsOn)
            {
                Array.Clear(buffer, 0, buffer.Length);
                return;
            }
            var mask = (ushort)(inverted ? 0xFFFF : 0);
            for(var i = 0; i < view.Length; i++)
            {
                var pixel = view[i] ^ mask;
                buffer[2 * i] = (byte)pixel;
                buffer[2 * i + 1] = (byte)(pixel >> 8);
            }
        }

        private void StartCommand(byte data)
        {
            command = data;
            arguments.Clear();
            pixelHighByte = null;
            switch(command)
            {
                case 0x01: // SWRESET
                    Reset();
                    break;
                case 0x10: // SLPIN
                    sleeping = true;
                    break;
                case 0x11: // SLPOUT
                    sleeping = false;
                    break;
                case 0x20: // INVOFF
                    inverted = false;
                    break;
                case 0x21: // INVON
                    inverted = true;
                    break;
                case 0x28: // DISPOFF
                    displayOn = false;
                    break;
                case 0x29: // DISPON
                    displayOn = true;
                    break;
                case MemoryWrite:
                    column = columnStart;
                    page = pageStart;
                    break;
            }
        }

        private void HandleArguments()
        {
            switch(command)
            {
                case 0x2A when arguments.Count == 4: // CASET
                    columnStart = (arguments[0] << 8) | arguments[1];
                    columnEnd = (arguments[2] << 8) | arguments[3];
                    break;
                case 0x2B when arguments.Count == 4: // PASET
                    pageStart = (arguments[0] << 8) | arguments[1];
                    pageEnd = (arguments[2] << 8) | arguments[3];
                    break;
                case 0x36 when arguments.Count == 1: // MADCTL
                    accessControl = arguments[0];
                    break;
                case 0x3A when arguments.Count == 1: // COLMOD
                    if((arguments[0] & 0x7) != 0x5)
                    {
                        this.Log(LogLevel.Warning, "Only 16 bits per pixel are modelled (COLMOD = 0x{0:X})", arguments[0]);
                    }
                    break;
                case 0x37 when arguments.Count == 2: // VSCRSADD
                    if(arguments[0] != 0 || arguments[1] != 0)
                    {
                        this.Log(LogLevel.Warning, "Vertical scrolling is not modelled");
                    }
                    break;
            }
        }

        private void WritePixel(ushort pixel)
        {
            PixelsWritten++;
            if((accessControl & 0x08) == 0)
            {
                // The panel has its colour filter in BGR order: without the BGR bit red and blue are swapped
                pixel = (ushort)((pixel << 11) | (pixel & 0x07E0) | (pixel >> 11));
            }
            var exchanged = (accessControl & 0x20) != 0;
            var x = exchanged ? page : column;
            var y = exchanged ? column : page;
            if(x < PanelWidth && y < PanelHeight)
            {
                if((accessControl & 0x40) != 0)
                {
                    x = PanelWidth - 1 - x;
                }
                if((accessControl & 0x80) != 0)
                {
                    y = PanelHeight - 1 - y;
                }
                // panel coordinates -> upright view
                view[(PanelWidth - 1 - x) * ViewWidth + (PanelHeight - 1 - y)] = pixel;
            }

            if(column < columnEnd)
            {
                column++;
                return;
            }
            column = columnStart;
            page = page < pageEnd ? page + 1 : pageStart;
        }

        private byte command;
        private byte accessControl;
        private byte? pixelHighByte;
        private bool isData;
        private bool inReset;
        private bool inverted;
        private bool displayOn;
        private bool sleeping;
        private int columnStart;
        private int columnEnd;
        private int pageStart;
        private int pageEnd;
        private int column;
        private int page;

        private readonly List<byte> arguments = new List<byte>();
        private readonly ushort[] view = new ushort[ViewWidth * ViewHeight];

        private const int PanelWidth = 240;
        private const int PanelHeight = 320;
        private const int ViewWidth = PanelHeight;
        private const int ViewHeight = PanelWidth;
        private const byte MemoryWrite = 0x2C;
        private const byte MemoryWriteContinue = 0x3C;
    }
}
