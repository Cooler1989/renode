# SERCOM used as SPI or I2C master: every transfer completes at once, written data is dropped and reads return 0.
if request.IsInit:
    mem = {}
    fixed = {}

    def preset(offset, value, length):
        for i in range(length):
            fixed[offset + i] = (value >> (8 * i)) & 0xFF

    preset(0x18, 0x07, 1)    # INTFLAG: DRE/MB, TXC/SB and RXC always set
    preset(0x1A, 0x10, 2)    # STATUS.BUSSTATE = IDLE (I2C master)
    preset(0x1C, 0x00, 4)    # SYNCBUSY
    preset(0x28, 0x00, 4)    # DATA
else:
    offset = request.Offset
    if request.IsRead:
        value = 0
        for i in range(request.Length):
            a = offset + i
            if a in fixed:
                b = fixed[a]
            else:
                b = mem.get(a, 0)
            if a == 0:
                b &= 0xFE    # CTRLA.SWRST self-clears
            value |= b << (8 * i)
        request.Value = value
    else:
        for i in range(request.Length):
            mem[offset + i] = (request.Value >> (8 * i)) & 0xFF

self.NoisyLog("%s on SAMD5 SERCOM SINK at 0x%x, value 0x%x" % (str(request.Type), request.Offset, request.Value))
