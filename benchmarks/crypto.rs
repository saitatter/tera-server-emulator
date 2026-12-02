// SPDX-License-Identifier: AGPL-3.0-only
#[path = "../crates/crypto/src/lib.rs"]
mod crypto;

use std::{hint::black_box, time::Instant};

fn measure(name: &str, size: usize, count: usize, mut run: impl FnMut()) {
    for _ in 0..count.min(2000) {
        run();
    }
    for _ in 0..7 {
        let start = Instant::now();
        for _ in 0..count {
            run();
        }
        println!("{name},{size},{count},{}", start.elapsed().as_secs_f64());
    }
}

fn main() {
    let key = [0x12; 128];
    let mut golden = [0xce; 64];
    golden[32..].fill(0);
    crypto::Pike::new(&key).apply(&mut golden);
    assert_eq!(&golden[..4], &[0x1b, 0x42, 0x9b, 0xb8]);
    measure("pike_init", 0, 1000, || {
        black_box(crypto::Pike::new(black_box(&key)));
    });
    for size in [64, 256, 1500, 16384, 1048576] {
        let mut cipher = crypto::Pike::new(&key);
        let mut data = vec![0xce; size];
        measure("pike_apply", size, (32 * 1024 * 1024 / size).max(32), || {
            cipher.apply(black_box(&mut data));
            black_box(&data);
        });
    }
}
