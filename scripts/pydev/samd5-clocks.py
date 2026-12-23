# Register file for SAMD5x MCLK/RSTC/OSCCTRL/OSC32KCTRL/SUPC/GCLK (0x40000800-0x40001FFF); reports every clock as ready.
if request.IsInit:
    base = 0x40000800
    mem = {}
    fixed = {}

    def preset(address, value, length):
        for i in range(length):
            fixed[address + i] = (value >> (8 * i)) & 0xFF

    preset(0x40000803, 0x01, 1)          # MCLK.INTFLAG.CKRDY
    preset(0x40000C00, 0x01, 1)          # RSTC.RCAUSE = POR
    preset(0x40001010, 0x00000D03, 4)    # OSCCTRL.STATUS: XOSCRDY0/1, DFLLRDY, DFLLLCKF, DFLLLCKC
    preset(0x4000102C, 0x00, 1)          # OSCCTRL.DFLLSYNC
    preset(0x40001040, 0x03, 1)          # OSCCTRL.DPLL[0].DPLLSTATUS: LOCK | CLKRDY
    preset(0x4000103C, 0x00, 1)          # OSCCTRL.DPLL[0].DPLLSYNCBUSY
    preset(0x40001054, 0x03, 1)          # OSCCTRL.DPLL[1].DPLLSTATUS: LOCK | CLKRDY
    preset(0x40001050, 0x00, 1)          # OSCCTRL.DPLL[1].DPLLSYNCBUSY
    preset(0x4000140C, 0x01, 4)          # OSC32KCTRL.STATUS.XOSC32KRDY
    preset(0x40001C00, 0x00, 1)          # GCLK.CTRLA.SWRST self-clears
    preset(0x40001C04, 0x00, 4)          # GCLK.SYNCBUSY
else:
    address = base + request.Offset
    if request.IsRead:
        value = 0
        for i in range(request.Length):
            a = address + i
            if a in fixed:
                b = fixed[a]
            else:
                b = mem.get(a, 0)
            value |= b << (8 * i)
        request.Value = value
    else:
        for i in range(request.Length):
            mem[address + i] = (request.Value >> (8 * i)) & 0xFF

self.NoisyLog("%s on SAMD5 CLOCKS at 0x%x, value 0x%x" % (str(request.Type), request.Offset, request.Value))
