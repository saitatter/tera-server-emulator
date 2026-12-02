// SPDX-License-Identifier: AGPL-3.0-only
pub type Key = [u8; 128];

fn sha0(data: &[u8]) -> [u32; 5] {
    let mut state: [u32; 5] = [0x67452301, 0xefcdab89, 0x98badcfe, 0x10325476, 0xc3d2e1f0];
    let (blocks, rest) = data.as_chunks::<64>();
    for block in blocks {
        compress(&mut state, block);
    }
    let mut tail = [0; 128];
    let length = if rest.len() < 56 { 64 } else { 128 };
    tail[..rest.len()].copy_from_slice(rest);
    tail[rest.len()] = 0x80;
    tail[length - 8..length].copy_from_slice(&(data.len() as u64 * 8).to_be_bytes());
    for block in tail[..length].as_chunks::<64>().0 {
        compress(&mut state, block);
    }
    state
}

fn compress(state: &mut [u32; 5], block: &[u8; 64]) {
    let mut words = [0; 80];
    for (word, bytes) in words.iter_mut().zip(block.as_chunks::<4>().0) {
        *word = u32::from_be_bytes(*bytes);
    }
    for i in 16..80 {
        words[i] = words[i - 3] ^ words[i - 8] ^ words[i - 14] ^ words[i - 16];
    }
    let [mut a, mut b, mut c, mut d, mut e] = *state;
    // Each phase has a constant Boolean function and round constant.
    // Keeping them separate removes the per-round phase dispatch.
    macro_rules! rounds {
        ($range:expr, $k:expr, $f:expr) => {
            for &word in &words[$range] {
                let next = a
                    .rotate_left(5)
                    .wrapping_add($f)
                    .wrapping_add(e)
                    .wrapping_add($k)
                    .wrapping_add(word);
                [a, b, c, d, e] = [next, a, b.rotate_left(30), c, d];
            }
        };
    }
    rounds!(0..20, 0x5a827999, d ^ (b & (c ^ d)));
    rounds!(20..40, 0x6ed9eba1, b ^ c ^ d);
    rounds!(40..60, 0x8f1bbcdc, (b & c) | (d & (b | c)));
    rounds!(60..80, 0xca62c1d6, b ^ c ^ d);
    for (word, delta) in state.iter_mut().zip([a, b, c, d, e]) {
        *word = word.wrapping_add(delta);
    }
}

struct Register<const N: usize> {
    // Register contents never change; precompute the sum and carry for
    // each pair of positions, which advance together around the ring.
    sums: [u32; N],
    carries: [bool; N],
    position: usize,
    sum: u32,
    carry: bool,
}

impl<const N: usize> Register<N> {
    fn new(bytes: &[u8], second: usize) -> Self {
        let words: [u32; N] = std::array::from_fn(|i| {
            u32::from_le_bytes(bytes[i * 4..i * 4 + 4].try_into().unwrap())
        });
        let pairs: [(u32, bool); N] =
            std::array::from_fn(|i| words[i].overflowing_add(words[(i + second) % N]));
        Self {
            sums: pairs.map(|(sum, _)| sum),
            carries: pairs.map(|(_, carry)| carry),
            position: 0,
            sum: 0,
            carry: false,
        }
    }

    #[inline]
    fn step(&mut self, advance: bool) {
        let position = self.position;
        // A non-advancing register retains its previous output and position.
        self.sum = if advance {
            self.sums[position]
        } else {
            self.sum
        };
        self.carry = if advance {
            self.carries[position]
        } else {
            self.carry
        };
        let next = position + usize::from(advance);
        self.position = if next == N { 0 } else { next };
    }
}

pub struct Pike {
    r0: Register<55>,
    r1: Register<57>,
    r2: Register<58>,
    pending: u32,
    remaining: u8,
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
        Self {
            r0: Register::new(&expanded[..220], 31),
            r1: Register::new(&expanded[220..448], 50),
            r2: Register::new(&expanded[448..], 39),
            pending: 0,
            remaining: 0,
        }
    }

    #[inline]
    fn next_word(&mut self) -> u32 {
        let (a, b, c) = (self.r0.carry, self.r1.carry, self.r2.carry);
        let majority = (a & b) | (c & (a | b));
        self.r0.step(a == majority);
        self.r1.step(b == majority);
        self.r2.step(c == majority);
        self.r0.sum ^ self.r1.sum ^ self.r2.sum
    }

    pub fn apply(&mut self, data: &mut [u8]) {
        let prefix = data.len().min(usize::from(self.remaining));
        let (head, rest) = data.split_at_mut(prefix);
        for byte in head {
            *byte ^= self.pending as u8;
            self.pending >>= 8;
            self.remaining -= 1;
        }
        let (words, tail) = rest.as_chunks_mut::<4>();
        let (groups, rest) = words.as_chunks_mut::<4>();
        for [a, b, c, d] in groups {
            *a = (u32::from_le_bytes(*a) ^ self.next_word()).to_le_bytes();
            *b = (u32::from_le_bytes(*b) ^ self.next_word()).to_le_bytes();
            *c = (u32::from_le_bytes(*c) ^ self.next_word()).to_le_bytes();
            *d = (u32::from_le_bytes(*d) ^ self.next_word()).to_le_bytes();
        }
        for word in rest {
            *word = (u32::from_le_bytes(*word) ^ self.next_word()).to_le_bytes();
        }
        if !tail.is_empty() {
            self.pending = self.next_word();
            self.remaining = 4;
            for byte in tail {
                *byte ^= self.pending as u8;
                self.pending >>= 8;
                self.remaining -= 1;
            }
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
    fn pike_fragmentation_matches_contiguous_stream() {
        let key = std::array::from_fn(|i| i as u8);
        let input: Vec<u8> = (0..4099).map(|i| (i * 17) as u8).collect();
        let mut expected = input.clone();
        Pike::new(&key).apply(&mut expected);
        for size in 1..=65 {
            let mut actual = input.clone();
            let mut cipher = Pike::new(&key);
            for chunk in actual.chunks_mut(size) {
                cipher.apply(&mut []);
                cipher.apply(chunk);
            }
            assert_eq!(actual, expected, "fragment size {size}");
            let mut decrypt = Pike::new(&key);
            decrypt.apply(&mut actual);
            assert_eq!(actual, input);
        }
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
