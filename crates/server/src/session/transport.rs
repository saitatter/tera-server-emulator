// SPDX-License-Identifier: AGPL-3.0-only
use std::io;
use tera_crypto::Session;
use tera_protocol::{OpcodeMap, field_u16, invalid};
use tokio::{
    io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt},
    net::TcpStream,
};
pub(super) async fn accept_keys(stream: &mut TcpStream) -> io::Result<Session> {
    stream.write_all(&1u32.to_le_bytes()).await?;
    let mut clients = [[0u8; 128]; 2];
    let mut servers = [[0u8; 128]; 2];
    for (client, server) in clients.iter_mut().zip(&mut servers) {
        stream.read_exact(client).await?;
        getrandom::fill(server).map_err(|e| io::Error::other(e.to_string()))?;
        stream.write_all(server).await?;
    }
    Ok(Session::server(
        &clients[0],
        &clients[1],
        &servers[0],
        &servers[1],
    ))
}

#[cfg(test)]
pub(crate) async fn read_frame(
    stream: &mut (impl AsyncRead + Unpin),
    cipher: &mut tera_crypto::Pike,
) -> io::Result<Vec<u8>> {
    let mut bytes = Vec::new();
    read_frame_into(stream, cipher, &mut bytes).await?;
    Ok(bytes)
}

pub(super) async fn read_frame_into(
    stream: &mut (impl AsyncRead + Unpin),
    cipher: &mut tera_crypto::Pike,
    bytes: &mut Vec<u8>,
) -> io::Result<()> {
    let mut header = [0; 4];
    stream.read_exact(&mut header).await?;
    cipher.apply(&mut header);
    let length = usize::from(field_u16(&header, 0)?);
    if length < 4 {
        return Err(invalid());
    }
    bytes.resize(length, 0);
    bytes[..4].copy_from_slice(&header);
    stream.read_exact(&mut bytes[4..]).await?;
    cipher.apply(&mut bytes[4..]);
    Ok(())
}

pub(super) async fn send_frame(
    stream: &mut (impl AsyncWrite + Unpin),
    cipher: &mut tera_crypto::Pike,
    opcodes: &OpcodeMap,
    mut frame: Vec<u8>,
) -> io::Result<()> {
    let code = opcodes
        .outgoing(field_u16(&frame, 2)?)
        .ok_or_else(invalid)?;
    frame[2..4].copy_from_slice(&code.to_le_bytes());
    cipher.apply(&mut frame);
    stream.write_all(&frame).await
}
