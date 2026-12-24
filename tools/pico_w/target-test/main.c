// A program for the emulated target (SAMD51P19A), to be flashed, run and debugged through the emulated probe: it counts, and writes a
// line to RTT and to Serial1 now and then. No start-up code but this.
#include <stdint.h>

#define REG(address) (*(volatile uint32_t *)(address))

extern uint32_t _stack, _data, _data_end, _data_load, _bss, _bss_end;

static char buffer[512];
struct {
    char id[16];
    int32_t up, down;
    const char *name;
    char *data;
    uint32_t size;
    volatile uint32_t write, read;
    uint32_t flags;
} _SEGGER_RTT = {"SEGGER RTT", 1, 0, "Terminal", buffer, sizeof buffer, 0, 0, 0};

volatile uint32_t counter;
volatile float third = 1.0f / 3;

static void put(char c)
{
    uint32_t next = (_SEGGER_RTT.write + 1) % sizeof buffer;
    if (next != _SEGGER_RTT.read) {
        buffer[_SEGGER_RTT.write] = c;
        _SEGGER_RTT.write = next;
    }
}

static void print(const char *text)
{
    while (*text)
        put(*text++);
}

static void print_number(uint32_t n)
{
    if (n >= 10)
        print_number(n / 10);
    put('0' + n % 10);
}

// For breakpoints: the argument is in r0
__attribute__((noinline)) uint32_t tick(uint32_t n)
{
    counter = n;
    return n * 3 + 1;
}

int main(void)
{
    uint32_t sum = 0;
    print("target: started\n");
    for (uint32_t n = 1;; n++) {
        sum += tick(n);
        print("target: tick ");
        print_number(n);
        print("\n");
        for (volatile uint32_t i = 0; i < 200000; i++)
            ;
    }
}

void reset(void)
{
    uint32_t *from = &_data_load;
    for (uint32_t *to = &_data; to < &_data_end;)
        *to++ = *from++;
    for (uint32_t *to = &_bss; to < &_bss_end;)
        *to++ = 0;
    REG(0xE000ED88) |= 0xF << 20; // FPU on
    main();
}

void fault(void)
{
    for (;;)
        ;
}

__attribute__((section(".vectors"), used)) static const void *const vectors[16] = {
    &_stack, reset, fault, fault, fault, fault, fault, 0, 0, 0, 0, fault, fault, 0, fault, fault,
};
