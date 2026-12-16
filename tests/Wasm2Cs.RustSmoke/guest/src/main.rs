// A Rust program (wasm32-wasip1) that scripts/rust-smoke.sh translates with wasm2cs: its output must
// equal the native build's. With "bench" it times each workload. std only, so it builds offline.
use std::collections::{BTreeMap, HashMap};
use std::fmt::Write;
use std::time::Instant;

struct Rng(u64);
impl Rng {
    fn next(&mut self) -> u64 {
        self.0 ^= self.0 << 13;
        self.0 ^= self.0 >> 7;
        self.0 ^= self.0 << 17;
        self.0
    }
}

fn sha256(data: &[u8]) -> [u8; 32] {
    const K: [u32; 64] = [
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
        0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
        0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
        0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
        0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
        0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
        0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
        0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
    ];
    let mut h: [u32; 8] = [
        0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19,
    ];
    let mut msg = data.to_vec();
    let bits = (data.len() as u64) * 8;
    msg.push(0x80);
    while msg.len() % 64 != 56 {
        msg.push(0);
    }
    msg.extend_from_slice(&bits.to_be_bytes());
    for chunk in msg.chunks(64) {
        let mut w = [0u32; 64];
        for i in 0..16 {
            w[i] = u32::from_be_bytes([chunk[4 * i], chunk[4 * i + 1], chunk[4 * i + 2], chunk[4 * i + 3]]);
        }
        for i in 16..64 {
            let s0 = w[i - 15].rotate_right(7) ^ w[i - 15].rotate_right(18) ^ (w[i - 15] >> 3);
            let s1 = w[i - 2].rotate_right(17) ^ w[i - 2].rotate_right(19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16].wrapping_add(s0).wrapping_add(w[i - 7]).wrapping_add(s1);
        }
        let [mut a, mut b, mut c, mut d, mut e, mut f, mut g, mut hh] = h;
        for i in 0..64 {
            let s1 = e.rotate_right(6) ^ e.rotate_right(11) ^ e.rotate_right(25);
            let ch = (e & f) ^ (!e & g);
            let t1 = hh.wrapping_add(s1).wrapping_add(ch).wrapping_add(K[i]).wrapping_add(w[i]);
            let s0 = a.rotate_right(2) ^ a.rotate_right(13) ^ a.rotate_right(22);
            let maj = (a & b) ^ (a & c) ^ (b & c);
            let t2 = s0.wrapping_add(maj);
            hh = g; g = f; f = e; e = d.wrapping_add(t1); d = c; c = b; b = a; a = t1.wrapping_add(t2);
        }
        for (x, y) in h.iter_mut().zip([a, b, c, d, e, f, g, hh]) {
            *x = x.wrapping_add(y);
        }
    }
    let mut out = [0u8; 32];
    for i in 0..8 {
        out[4 * i..4 * i + 4].copy_from_slice(&h[i].to_be_bytes());
    }
    out
}

fn hex(b: &[u8]) -> String {
    let mut s = String::new();
    for x in b {
        write!(s, "{:02x}", x).unwrap();
    }
    s
}

fn w_sha() -> String {
    let data: Vec<u8> = (0..4_000_000u32).map(|i| (i * 31 + 7) as u8).collect();
    hex(&sha256(&data))
}

fn w_sort() -> String {
    let mut r = Rng(88172645463325252);
    let mut v: Vec<u64> = (0..1_000_000).map(|_| r.next() % 1_000_000_007).collect();
    v.sort_unstable();
    let mut s: Vec<String> = (0..100_000).map(|_| format!("k{}", r.next() % 1000003)).collect();
    s.sort();
    format!("{} {} {} {}", v[0], v[v.len() / 2], s[0], s[s.len() - 1])
}

fn w_hashmap() -> String {
    let mut r = Rng(1234567);
    let mut m: HashMap<u64, u64> = HashMap::new();
    for _ in 0..1_000_000 {
        *m.entry(r.next() % 200_000).or_insert(0) += 1;
    }
    let mut words: HashMap<String, usize> = HashMap::new();
    for i in 0..200_000u64 {
        *words.entry(format!("w{}", (i * 7919) % 5003)).or_insert(0) += 1;
    }
    let sum: u64 = m.values().sum();
    format!("{} {} {}", m.len(), sum, words.len())
}

fn w_btree() -> String {
    let mut r = Rng(99);
    let mut m = BTreeMap::new();
    for i in 0..300_000u64 {
        m.insert(r.next() % 1_000_000, i);
    }
    let mut acc = 0u64;
    for (k, v) in m.range(1000..500_000) {
        acc = acc.wrapping_add(k ^ v);
    }
    format!("{} {}", m.len(), acc)
}

fn w_nbody() -> String {
    #[derive(Clone, Copy)]
    struct B { x: [f64; 3], v: [f64; 3], m: f64 }
    let mut bs = [
        B { x: [0.0; 3], v: [0.0; 3], m: 39.47 },
        B { x: [4.84, -1.16, -0.10], v: [0.606, 2.81, -0.02], m: 0.037 },
        B { x: [8.34, 4.12, -0.40], v: [-1.01, 1.82, 0.008], m: 0.011 },
        B { x: [12.89, -15.11, -0.22], v: [1.08, 0.868, -0.01], m: 0.0017 },
        B { x: [15.37, -25.91, 0.179], v: [0.979, 0.594, -0.034], m: 0.002 },
    ];
    let dt = 0.01;
    for _ in 0..400_000 {
        for i in 0..5 {
            for j in i + 1..5 {
                let d = [bs[i].x[0] - bs[j].x[0], bs[i].x[1] - bs[j].x[1], bs[i].x[2] - bs[j].x[2]];
                let d2 = d[0] * d[0] + d[1] * d[1] + d[2] * d[2];
                let mag = dt / (d2 * d2.sqrt());
                for k in 0..3 {
                    bs[i].v[k] -= d[k] * bs[j].m * mag;
                    bs[j].v[k] += d[k] * bs[i].m * mag;
                }
            }
        }
        for b in bs.iter_mut() {
            for k in 0..3 {
                b.x[k] += dt * b.v[k];
            }
        }
    }
    format!("{:.9} {:.9}", bs[1].x[0], bs[4].v[2])
}

fn w_text() -> String {
    let mut s = String::new();
    for i in 0..200_000 {
        write!(s, "{} {:.3} item-{:x};", i, i as f64 / 7.0, i * 31).unwrap();
    }
    let mut total = 0u64;
    let mut floats = 0f64;
    for part in s.split(';') {
        let mut it = part.split(' ');
        if let (Some(a), Some(b)) = (it.next(), it.next()) {
            total += a.parse::<u64>().unwrap_or(0);
            floats += b.parse::<f64>().unwrap_or(0.0);
        }
    }
    let up = s.to_uppercase();
    format!("{} {} {:.3} {}", s.len(), total, floats, up.matches("ITEM-1").count())
}

fn w_lz() -> String {
    // A small LZ77 compressor + decompressor (hash chains), like deflate's inner loops.
    let mut r = Rng(42);
    let words = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta"];
    let mut src = Vec::new();
    while src.len() < 3_000_000 {
        src.extend_from_slice(words[(r.next() % 8) as usize].as_bytes());
        src.push(if r.next() % 5 == 0 { b'\n' } else { b' ' });
    }
    let mut head = vec![u32::MAX; 1 << 15];
    let mut prev = vec![u32::MAX; src.len()];
    let mut out: Vec<u8> = Vec::new();
    let mut i = 0;
    while i < src.len() {
        let mut best = (0usize, 0usize);
        if i + 3 <= src.len() {
            let h = ((src[i] as usize) << 10 ^ (src[i + 1] as usize) << 5 ^ src[i + 2] as usize) & 0x7fff;
            let mut c = head[h];
            let mut n = 0;
            while c != u32::MAX && n < 32 {
                let c2 = c as usize;
                if i - c2 > 65535 { break; }
                let mut l = 0;
                while i + l < src.len() && l < 258 && src[c2 + l] == src[i + l] { l += 1; }
                if l > best.1 { best = (i - c2, l); }
                c = prev[c2];
                n += 1;
            }
            prev[i] = head[h];
            head[h] = i as u32;
        }
        if best.1 >= 4 {
            out.push(0xff);
            out.extend_from_slice(&(best.0 as u16).to_le_bytes());
            out.push((best.1 - 3) as u8);
            i += best.1;
        } else {
            if src[i] == 0xff { out.push(0xff); out.extend_from_slice(&[0, 0, 0]); }
            else { out.push(src[i]); }
            i += 1;
        }
    }
    let mut dec: Vec<u8> = Vec::with_capacity(src.len());
    let mut j = 0;
    while j < out.len() {
        if out[j] == 0xff {
            let d = u16::from_le_bytes([out[j + 1], out[j + 2]]) as usize;
            let l = out[j + 3] as usize + 3;
            if d == 0 { dec.push(0xff); } else {
                let s = dec.len() - d;
                for k in 0..l { let b = dec[s + k]; dec.push(b); }
            }
            j += 4;
        } else { dec.push(out[j]); j += 1; }
    }
    format!("{} {} {}", src.len(), out.len(), dec == src)
}

fn w_interp() -> String {
    // A bytecode interpreter loop (match dispatch), like a scripting VM.
    #[derive(Clone, Copy)]
    enum Op { Push(i64), Add, Mul, Dup, Swap, Jnz(usize), Dec, Pop, Halt }
    use Op::*;
    let prog = [Push(0), Push(3_000_000),
        // stack: acc n
        Dup, Dup, Mul,      // acc n n*n
        Swap,               // acc n*n n
        Push(0), Add,       // acc n*n n
        Swap,               // acc n n*n
        Pop,                // acc n
        Swap, Push(1), Add, Swap, // acc+1 n
        Dec, Dup, Jnz(2), Pop, Halt];
    let mut st: Vec<i64> = Vec::with_capacity(64);
    let mut pc = 0;
    let mut steps = 0u64;
    loop {
        steps += 1;
        match prog[pc] {
            Push(v) => st.push(v),
            Add => { let b = st.pop().unwrap(); let a = st.pop().unwrap(); st.push(a.wrapping_add(b)); }
            Mul => { let b = st.pop().unwrap(); let a = st.pop().unwrap(); st.push(a.wrapping_mul(b)); }
            Dup => { let a = *st.last().unwrap(); st.push(a); }
            Swap => { let n = st.len(); st.swap(n - 1, n - 2); }
            Jnz(t) => { if st.pop().unwrap() != 0 { pc = t; continue; } }
            Dec => { let a = st.pop().unwrap(); st.push(a - 1); }
            Pop => { st.pop(); }
            Halt => break,
        }
        pc += 1;
    }
    format!("{:?} {}", st, steps)
}

fn main() {
    let work: [(&str, fn() -> String); 8] = [
        ("sha256", w_sha), ("sort", w_sort), ("hashmap", w_hashmap), ("btree", w_btree),
        ("nbody", w_nbody), ("text", w_text), ("lz", w_lz), ("interp", w_interp),
    ];
    let bench = std::env::args().nth(1).as_deref() == Some("bench");
    for (name, f) in work {
        if !bench {
            println!("{:<10} {}", name, f());
            continue;
        }
        f();
        let mut best = f64::MAX;
        for _ in 0..5 {
            let t = Instant::now();
            f();
            best = best.min(t.elapsed().as_secs_f64() * 1000.0);
        }
        println!("{:<10} {:8.1} ms", name, best);
    }
}
