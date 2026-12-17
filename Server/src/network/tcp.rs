use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4};
use std::sync::Arc;
use bytes::{BufMut, BytesMut};
use tokio::io::{AsyncReadExt, AsyncWriteExt, BufReader};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::watch;

use crate::channel::{DropOldestQueue, SendChannel, MAX_SEND_QUEUE_LEN};
use crate::protocol::{now_unix_ms, MAX_TCP_FRAME_SIZE};
use crate::room::RoomManager;
use crate::router::PacketRouter;

pub async fn run_tcp_server(
    port: u16,
    room_manager: Arc<RoomManager>,
    router: Arc<PacketRouter>,
    mut shutdown: watch::Receiver<bool>,
) -> std::io::Result<()> {
    let addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, port));
    let listener = TcpListener::bind(addr).await?;
    println!("[TCP] Listening on port {}", port);

    loop {
        tokio::select! {
            accept_res = listener.accept() => {
                match accept_res {
                    Ok((stream, remote)) => {
                        let _ = stream.set_nodelay(true);
                        let rm = Arc::clone(&room_manager);
                        let rt = Arc::clone(&router);
                        let sd = shutdown.clone();
                        tokio::spawn(async move {
                            handle_tcp_client(stream, remote, rm, rt, sd).await;
                        });
                    }
                    Err(e) => {
                        eprintln!("[TCP] Accept error: {}", e);
                    }
                }
            }
            _ = shutdown.changed() => {
                if *shutdown.borrow() {
                    break;
                }
            }
        }
    }

    println!("[TCP] Server stopped");
    Ok(())
}

async fn handle_tcp_client(
    stream: TcpStream,
    remote: SocketAddr,
    room_manager: Arc<RoomManager>,
    router: Arc<PacketRouter>,
    mut shutdown: watch::Receiver<bool>,
) {
    println!("[TCP] Client connected from {}", remote);
    let (reader, mut writer) = stream.into_split();
    let mut reader = BufReader::with_capacity(16 * 1024, reader);
    let queue = DropOldestQueue::new();
    let send_channel = SendChannel::tcp(Arc::clone(&queue));

    let writer_queue = Arc::clone(&queue);
    let writer_task = tokio::spawn(async move {
        let mut batch = Vec::with_capacity(MAX_SEND_QUEUE_LEN);
        let mut out_buf = BytesMut::with_capacity(MAX_TCP_FRAME_SIZE * 4);
        while writer_queue.drain_into(&mut batch).await {
            out_buf.clear();
            for data in batch.drain(..) {
                out_buf.put_u32_le(data.len() as u32);
                out_buf.extend_from_slice(&data);
            }
            if writer.write_all(&out_buf).await.is_err() {
                break;
            }
        }
        writer_queue.close();
    });

    let mut known_client_id: i32 = -1;
    let mut len_buf = [0u8; 4];
    let mut body = BytesMut::with_capacity(MAX_TCP_FRAME_SIZE * 4);

    loop {
        if !queue.is_alive() {
            break;
        }

        let read_len_res = tokio::select! {
            r = reader.read_exact(&mut len_buf) => r,
            _ = queue.closed() => break,
            _ = shutdown.changed() => break,
        };
        if read_len_res.is_err() {
            break;
        }

        let msg_len = u32::from_le_bytes(len_buf) as usize;
        if msg_len == 0 || msg_len > MAX_TCP_FRAME_SIZE {
            println!("[TCP] Invalid frame length {} from {}. Closing.", msg_len, remote);
            break;
        }

        if body.capacity() < msg_len {
            body.reserve(MAX_TCP_FRAME_SIZE * 4);
        }
        body.resize(msg_len, 0);
        let read_body_res = tokio::select! {
            r = reader.read_exact(&mut body[..msg_len]) => r,
            _ = queue.closed() => break,
            _ = shutdown.changed() => break,
        };
        if read_body_res.is_err() {
            break;
        }

        let recv_ms = now_unix_ms();
        let pkt = body.split_to(msg_len).freeze();
        let routed_id = router.route_packet(pkt, remote, Arc::clone(&send_channel), recv_ms);
        if known_client_id == -1 && routed_id > 0 {
            known_client_id = routed_id;
        }
    }

    if known_client_id != -1 {
        room_manager.unregister_if_channel(known_client_id, Some(&send_channel));
    }
    send_channel.close();
    writer_task.abort();
    println!("[TCP] Client {} disconnected.", remote);
}
