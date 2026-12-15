use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4};
use std::sync::Arc;
use bytes::BytesMut;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::watch;

use crate::channel::{DropOldestQueue, SendChannel};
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
    let (mut reader, mut writer) = stream.into_split();
    let queue = DropOldestQueue::new();
    let send_channel = SendChannel::tcp(Arc::clone(&queue));

    let writer_queue = Arc::clone(&queue);
    let writer_task = tokio::spawn(async move {
        let mut len_buf = [0u8; 4];
        while let Some(data) = writer_queue.pop_async().await {
            len_buf.copy_from_slice(&(data.len() as u32).to_le_bytes());
            if writer.write_all(&len_buf).await.is_err() {
                break;
            }
            if writer.write_all(&data).await.is_err() {
                break;
            }
        }
        writer_queue.close();
    });

    let mut known_client_id: i32 = -1;
    let mut len_buf = [0u8; 4];
    let mut body = BytesMut::with_capacity(MAX_TCP_FRAME_SIZE);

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
