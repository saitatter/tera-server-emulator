// SPDX-License-Identifier: AGPL-3.0-only
pub type Key = [u8; 128];

fn sha0(data: &[u8]) -> [u32; 5] {
    let mut state: [u32; 5] = [0x67452301, 0xefcdab89, 0x98badcfe, 0x10325476, 0xc3d2e1f0];
    let mut blocks = data.chunks_exact(64);
    for block in &mut blocks {
        compress(&mut state, block);
    }
    let rest = blocks.remainder();
    let mut tail = [0; 128];
    let length = if rest.len() < 56 { 64 } else { 128 };
    tail[..rest.len()].copy_from_slice(rest);
    tail[rest.len()] = 0x80;
    tail[length - 8..length].copy_from_slice(&(data.len() as u64 * 8).to_be_bytes());
    for block in tail[..length].chunks_exact(64) {
        compress(&mut state, block);
    }
    state
}

fn compress(state: &mut [u32; 5], block: &[u8]) {
    let mut words = [0; 80];
    for (word, bytes) in words.iter_mut().zip(block.chunks_exact(4)) {
        *word = u32::from_be_bytes(bytes.try_into().unwrap());
    }
    for i in 16..80 {
        words[i] = words[i - 3] ^ words[i - 8] ^ words[i - 14] ^ words[i - 16];
    }
    let [mut a, mut b, mut c, mut d, mut e] = *state;
    for (i, word) in words.into_iter().enumerate() {
        let (f, k) = match i {
            0..20 => ((b & c) | (!b & d), 0x5a827999),
            20..40 => (b ^ c ^ d, 0x6ed9eba1),
            40..60 => ((b & c) | (b & d) | (c & d), 0x8f1bbcdc),
            _ => (b ^ c ^ d, 0xca62c1d6),
        };
        let next = a
            .rotate_left(5)
            .wrapping_add(f)
            .wrapping_add(e)
            .wrapping_add(k)
            .wrapping_add(word);
        [a, b, c, d, e] = [next, a, b.rotate_left(30), c, d];
    }
    for (word, delta) in state.iter_mut().zip([a, b, c, d, e]) {
        *word = word.wrapping_add(delta);
    }
}

struct Register {
    words: Box<[u32]>,
    first: usize,
    second: usize,
    sum: u32,
    carry: bool,
}

impl Register {
    fn new(bytes: &[u8], second: usize) -> Self {
        Self {
            words: bytes
                .chunks_exact(4)
                .map(|w| u32::from_le_bytes(w.try_into().unwrap()))
                .collect(),
            first: 0,
            second,
            sum: 0,
            carry: false,
        }
    }

    fn step(&mut self) {
        (self.sum, self.carry) = self.words[self.first].overflowing_add(self.words[self.second]);
        self.first = (self.first + 1) % self.words.len();
        self.second = (self.second + 1) % self.words.len();
    }
}

pub struct Pike {
    registers: [Register; 3],
    pending: std::array::IntoIter<u8, 4>,
}

impl Pike {
    pub fn new(key: &Key) -> Self {
        let mut expanded: [u8; 680] = std::array::from_fn(|i| key[i % 128]);
        expanded[0] = 128;
        for offset in (0..680).step_by(20) {
            for (i, word) in sha0(&expanded).into_iter().enumerate() {
                let start = offset + i * 4;
                expanded[start..start + 4].copy_from_slice(&word.to_le_bytes());
            }
        }
        let mut pending = [0; 4].into_iter();
        pending.by_ref().count();
        Self {
            registers: [
                Register::new(&expanded[..220], 31),
                Register::new(&expanded[220..448], 50),
                Register::new(&expanded[448..], 39),
            ],
            pending,
        }
    }

    pub fn apply(&mut self, data: &mut [u8]) {
        for byte in data {
            if self.pending.len() == 0 {
                let majority = self.registers.iter().filter(|r| r.carry).count() >= 2;
                let mut word = 0;
                for r in &mut self.registers {
                    if r.carry == majority {
                        r.step();
                    }
                    word ^= r.sum;
                }
                self.pending = word.to_le_bytes().into_iter();
            }
            *byte ^= self.pending.next().unwrap();
        }
    }
}

pub struct Session {
    pub outbound: Pike,
    pub inbound: Pike,
}

impl Session {
    pub fn server(client1: &Key, client2: &Key, server1: &Key, server2: &Key) -> Self {
        let key = std::array::from_fn(|i| {
            server1[(i + 128 - 67) % 128] ^ client1[i] ^ client2[(i + 29) % 128]
        });
        let mut inbound = Pike::new(&key);
        let mut reply = *server2;
        reply.rotate_right(41);
        inbound.apply(&mut reply);
        Self {
            inbound,
            outbound: Pike::new(&reply),
        }
    }

    pub fn client(client1: &Key, client2: &Key, server1: &Key, server2: &Key) -> Self {
        let Self { inbound, outbound } = Self::server(client1, client2, server1, server2);
        Self {
            outbound: inbound,
            inbound: outbound,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sha_vectors() {
        assert_eq!(
            sha0(b"abc"),
            [0x0164b8a9, 0x14cd2a5e, 0x74c4f7ff, 0x082c4d97, 0xf1edf880]
        );
        assert_eq!(
            sha0(b"abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq"),
            [0xd2516ee1, 0xacfa5baf, 0x33dfc1c4, 0x71e43844, 0x9ef134c8]
        );
    }

    #[test]
    fn pike_golden_stream() {
        let mut p = Pike::new(&[0x12; 128]);
        let mut data = [0xce; 64];
        data[32..].fill(0);
        for fragment in data.chunks_mut(3) {
            p.apply(fragment);
        }
        let hex: String = data.iter().map(|b| format!("{b:02X}")).collect();
        assert_eq!(
            hex,
            concat!(
                "1B429BB891E2A631190550A609D2A815DDB58D0866CE2D7BB3894246C4C26D0D",
                "1EB1321C0CB111044A7264336DC9521C8C18BBE6B5AF4EE227CCE206990D60EF"
            )
        );
    }
}
