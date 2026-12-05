// SPDX-License-Identifier: AGPL-3.0-only
#![allow(non_snake_case)]
use std::{hint::black_box, time::Instant};
use tera_database::Store;
use tera_protocol::{packets::*, wire::Packet};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::{TcpListener, TcpStream},
    sync::Barrier,
};

fn measure(name: &str, count: usize, mut run: impl FnMut()) {
    for _ in 0..count.min(1000) {
        run();
    }
    for _ in 0..5 {
        let start = Instant::now();
        for _ in 0..count {
            run();
        }
        println!("{name},1,{count},{},0,0,0", start.elapsed().as_secs_f64());
    }
}

fn codec<P: Packet>(name: &str, packet: P, count: usize) {
    let bytes = packet.encode().unwrap();
    assert_eq!(P::decode(&bytes).unwrap().encode().unwrap(), bytes);
    measure(&format!("{name}_encode"), count, || {
        black_box(black_box(&packet).encode().unwrap());
    });
    measure(&format!("{name}_decode"), count, || {
        black_box(P::decode(black_box(&bytes)).unwrap());
    });
}

async fn read_frame(stream: &mut TcpStream, frame: &mut Vec<u8>) {
    let mut header = [0; 4];
    stream.read_exact(&mut header).await.unwrap();
    let size = usize::from(u16::from_le_bytes([header[0], header[1]]));
    assert!((4..=65535).contains(&size));
    frame.resize(size, 0);
    frame[..4].copy_from_slice(&header);
    stream.read_exact(&mut frame[4..]).await.unwrap();
}

async fn network(clients: usize, count: usize) {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let address = listener.local_addr().unwrap();
    let server = tokio::spawn(async move {
        let mut tasks = Vec::new();
        for _ in 0..clients {
            let (mut socket, _) = listener.accept().await.unwrap();
            socket.set_nodelay(true).unwrap();
            tasks.push(tokio::spawn(async move {
                let mut bytes = Vec::with_capacity(128);
                let mut reply = Vec::with_capacity(128);
                for _ in 0..count + 100 {
                    read_frame(&mut socket, &mut bytes).await;
                    let packet = C_WHISPER::decode(&bytes).unwrap();
                    packet.encode_into(&mut reply).unwrap();
                    socket.write_all(&reply).await.unwrap();
                }
            }));
        }
        for task in tasks {
            task.await.unwrap();
        }
    });
    let gate = std::sync::Arc::new(Barrier::new(clients + 1));
    let mut tasks = Vec::new();
    for _ in 0..clients {
        let gate = gate.clone();
        tasks.push(tokio::spawn(async move {
            let mut socket = TcpStream::connect(address).await.unwrap();
            socket.set_nodelay(true).unwrap();
            let packet = C_WHISPER {
                Target: "Player".into(),
                Message: "Benchmark packet".into(),
            }
            .encode()
            .unwrap();
            let mut reply = Vec::with_capacity(128);
            for _ in 0..100 {
                socket.write_all(&packet).await.unwrap();
                read_frame(&mut socket, &mut reply).await;
                assert_eq!(reply, packet);
            }
            gate.wait().await;
            let mut latencies = Vec::with_capacity(count);
            for _ in 0..count {
                let start = Instant::now();
                socket.write_all(&packet).await.unwrap();
                read_frame(&mut socket, &mut reply).await;
                latencies.push(start.elapsed().as_secs_f64() * 1e6);
                assert_eq!(reply, packet);
            }
            latencies
        }));
    }
    gate.wait().await;
    let start = Instant::now();
    let mut latencies = Vec::new();
    for task in tasks {
        latencies.extend(task.await.unwrap());
    }
    let elapsed = start.elapsed().as_secs_f64();
    server.await.unwrap();
    latencies.sort_by(f64::total_cmp);
    let percentile = |p: usize| latencies[(latencies.len() * p).div_ceil(100) - 1];
    println!(
        "tcp_whisper,{clients},{},{elapsed},{},{},{}",
        clients * count,
        percentile(50),
        percentile(95),
        percentile(99)
    );
}

#[tokio::main]
async fn main() {
    codec("social", C_SOCIAL { Emote: 42, Unk: 0 }, 200_000);
    codec(
        "whisper",
        C_WHISPER {
            Target: "Player".into(),
            Message: "Benchmark packet".into(),
        },
        200_000,
    );
    codec(
        "friends",
        S_FRIEND_LIST {
            Friends: (0..32)
                .map(|i| FriendEntry {
                    Id: i,
                    Name: format!("Player{i}"),
                    ..Default::default()
                })
                .collect(),
            ..Default::default()
        },
        10_000,
    );
    let temp = tempfile::tempdir().unwrap();
    let db = Store::open(&temp.path().join("bench.sqlite")).unwrap();
    assert!(
        db.create(
            "bench",
            &C_CREATE_USER {
                Name: "Bench".into(),
                ..Default::default()
            }
        )
        .unwrap()
    );
    let id = db.list("bench").unwrap()[0].Id;
    let mut n = 0;
    measure("sqlite_location", 1000, || {
        n += 1;
        db.save_location(id, 1, [n as f32, 2.0, 3.0], 4).unwrap();
    });
    for clients in [1, 16, 64, 256] {
        network(clients, 500).await;
    }
}
