use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4};
use std::sync::Arc;
use futures_util::{SinkExt, StreamExt};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::watch;
use tokio_tungstenite::tungstenite::Message;

use crate::channel::{DropOldestQueue, SendChannel, MAX_SEND_QUEUE_LEN};
use crate::protocol::now_unix_ms;
use crate::room::RoomManager;
use crate::router::PacketRouter;

pub async fn run_ws_server(
    port: u16,
    room_manager: Arc<RoomManager>,
    router: Arc<PacketRouter>,
    mut shutdown: watch::Receiver<bool>,
) -> std::io::Result<()> {
    let addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, port));
    let listener = TcpListener::bind(addr).await?;
    println!("[WS] Listening on ws://0.0.0.0:{}/voice/", port);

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
                            handle_ws_client(stream, remote, rm, rt, sd).await;
                        });
                    }
                    Err(e) => {
                        eprintln!("[WS] Accept error: {}", e);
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

    println!("[WS] Server stopped");
    Ok(())
}

async fn handle_ws_client(
    stream: TcpStream,
    remote: SocketAddr,
    room_manager: Arc<RoomManager>,
    router: Arc<PacketRouter>,
    mut shutdown: watch::Receiver<bool>,
) {
    let ws_stream = match tokio_tungstenite::accept_async(stream).await {
        Ok(ws) => ws,
        Err(e) => {
            eprintln!("[WS] Handshake failed from {}: {}", remote, e);
            return;
        }
    };
    println!("[WS] Client connected from {}", remote);

    let (mut ws_write, mut ws_read) = ws_stream.split();
    let queue = DropOldestQueue::new();
    let send_channel = SendChannel::websocket(Arc::clone(&queue));

    let writer_queue = Arc::clone(&queue);
    let writer_task = tokio::spawn(async move {
        let mut batch = Vec::with_capacity(MAX_SEND_QUEUE_LEN);
        while writer_queue.drain_into(&mut batch).await {
            let mut failed = false;
            for data in batch.drain(..) {
                if ws_write.feed(Message::Binary(data.to_vec())).await.is_err() {
                    failed = true;
                    break;
                }
            }
            if failed || ws_write.flush().await.is_err() {
                break;
            }
        }
        writer_queue.close();
    });

    let mut known_client_id: i32 = -1;

    loop {
        let msg_opt = tokio::select! {
            m = ws_read.next() => m,
            _ = queue.closed() => break,
            _ = shutdown.changed() => break,
        };

        let Some(msg_res) = msg_opt else { break };
        match msg_res {
            Ok(Message::Binary(data)) => {
                if data.is_empty() {
                    continue;
                }
                let recv_ms = now_unix_ms();
                let routed_id = router.route_packet(
                    bytes::Bytes::from(data),
                    remote,
                    Arc::clone(&send_channel),
                    recv_ms,
                );
                if known_client_id == -1 && routed_id > 0 {
                    known_client_id = routed_id;
                }
            }
            Ok(Message::Close(_)) | Err(_) => break,
            Ok(_) => {}
        }
    }

    if known_client_id != -1 {
        room_manager.unregister_if_channel(known_client_id, Some(&send_channel));
    }
    send_channel.close();
    writer_task.abort();
    println!("[WS] Client {} disconnected.", remote);
}
