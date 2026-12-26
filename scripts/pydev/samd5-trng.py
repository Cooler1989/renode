# SAMD5x TRNG (0x42002800): INTFLAG.DATARDY is always set, each read of DATA gives another random number.
if request.IsInit:
    import System
    generator = System.Random()
    registers = {}
elif request.IsRead:
    if request.Offset == 0x20:
        request.Value = (generator.Next(0x10000) << 16) | generator.Next(0x10000)
    elif request.Offset == 0x0A:
        request.Value = 0x01
    else:
        request.Value = registers.get(request.Offset, 0)
elif request.IsWrite:
    registers[request.Offset] = request.Value
