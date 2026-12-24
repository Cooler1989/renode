//! Random commands for `swd.pio` and `jtag.pio`, run in `tools/pio-swd-sim` of embedded_gdb_server. Prints, as JSON, the assembled
//! programs, the words for the TX FIFO, the words that come back, and the pins after each instruction that changed them.
//! tests/platforms/pico_w_pio.robot runs the same on the emulated chip.
//!
//! The other side of the wire is a shift register that puts out its next bit at each falling edge of the clock.

use pio_swd_sim::{jtag::jtag_program, swd_program, PioSm};

/// What the other side sends: xorshift, as in RP2040_ShiftTester.
struct Pattern(u32);

impl Pattern {
    fn next(&mut self) -> bool {
        self.0 ^= self.0 << 13;
        self.0 ^= self.0 >> 17;
        self.0 ^= self.0 << 5;
        self.0 & 1 != 0
    }
}

struct Random(u64);

impl Random {
    fn next(&mut self) -> u32 {
        self.0 = self.0.wrapping_mul(6364136223846793005).wrapping_add(1442695040888963407);
        (self.0 >> 33) as u32
    }
}

fn run(jtag: bool, commands: usize) -> String {
    let program = if jtag { jtag_program() } else { swd_program() };
    let mut sm = PioSm::new(&program);
    sm.pins.jtag = jtag;
    if jtag {
        (sm.pins.swclk, sm.pins.tdi, sm.pins.tms) = (false, false, false);
    }
    let mut random = Random(if jtag { 2 } else { 1 });
    let mut words = Vec::new();
    for _ in 0..commands {
        let command = random.next() & 0x11F;
        words.push(command);
        if jtag || command & 0x100 != 0 {
            words.push(random.next() ^ random.next() << 16);
        }
    }

    let mut pattern = Pattern(0x1234_5678);
    let mut line = true; // pulled up until the first falling edge
    let (mut fed, mut answers, mut trace) = (0, Vec::new(), Vec::new());
    let mut last = String::new();
    loop {
        while sm.tx.len() < 4 && fed < words.len() {
            sm.tx.push_back(words[fed]);
            fed += 1;
        }
        let clock = sm.pins.swclk;
        sm.step(|p| if jtag || !p.swdio_oe { line } else { p.swdio_out });
        if clock && !sm.pins.swclk {
            line = pattern.next();
        }
        answers.extend(sm.rx.drain(..));
        let p = sm.pins;
        let bit = |b: bool| if b { '1' } else { '0' };
        let now: String = if jtag {
            [bit(p.swclk), bit(p.tms), bit(p.tdi)].iter().collect()
        } else {
            [bit(p.swclk), bit(if p.swdio_oe { p.swdio_out } else { line }), bit(p.swdio_oe)].iter().collect()
        };
        if now != last {
            trace.push(format!("\"{now}\""));
            last = now;
        }
        if fed == words.len() && sm.stalled_on_pull {
            break;
        }
    }
    let list = |v: &[u32]| v.iter().map(u32::to_string).collect::<Vec<_>>().join(",");
    format!(
        "{{\"code\":[{}],\"wrap_target\":{},\"wrap_source\":{},\"side_set\":{},\"tx\":[{}],\"rx\":[{}],\"trace\":[{}]}}",
        list(&program.code.iter().map(|c| u32::from(*c)).collect::<Vec<_>>()),
        program.wrap.target,
        program.wrap.source,
        program.side_set.bits(),
        list(&words),
        list(&answers),
        trace.join(",")
    )
}

fn main() {
    println!("{{\"swd\":{},\"jtag\":{}}}", run(false, 300), run(true, 150));
}
