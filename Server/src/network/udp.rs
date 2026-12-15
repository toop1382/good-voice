use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4};
use std::sync::Arc;
use bytes::BytesMut;
use socket2::{Domain, Protocol, Socket, Type};
use tokio::net::UdpSocket;
use tokio::sync::watch;

use crate::channel::SendChannel;
use crate::protocol::now_unix_ms;
use crate::room::RoomManager;
use crate::router::PacketRouter;

const MAX_PACKET_SIZE: usize = 2048;

pub async fn run_udp_server(
    port: u16,
    room_manager: Arc<RoomManager>,
    router: Arc<PacketRouter>,
    mut shutdown: watch::Receiver<bool>,
) -> std::io::Result<()> {
    let sock = Socket::new(Domain::IPV4, Type::DGRAM, Some(Protocol::UDP))?;
    let _ = sock.set_recv_buffer_size(8 * 1024 * 1024);
    let _ = sock.set_send_buffer_size(8 * 1024 * 1024);
    sock.set_nonblocking(true)?;

    let bind_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, port));
    sock.bind(&bind_addr.into())?;

    let std_sock: std::net::UdpSocket = sock.into();
    let socket = Arc::new(UdpSocket::from_std(std_sock)?);
    println!("[UDP] Listening on port {}", port);

    let mut scratch = BytesMut::with_capacity(MAX_PACKET_SIZE * 16);

    loop {
        if scratch.capacity() < MAX_PACKET_SIZE {
            scratch.reserve(MAX_PACKET_SIZE * 16);
        }
        scratch.resize(MAX_PACKET_SIZE, 0);

        tokio::select! {
            res = socket.recv_from(&mut scratch[..MAX_PACKET_SIZE]) => {
                match res {
                    Ok((n, remote)) => {
                        let recv_ms = now_unix_ms();
                        let pkt = scratch.split_to(n).freeze();
                        let channel = match room_manager.get_session_by_endpoint(&remote) {
                            Some(s) => s.get_channel(),
                            None => SendChannel::udp(Arc::clone(&socket), remote),
                        };
                        router.route_packet(pkt, remote, channel, recv_ms);
                    }
                    Err(e) => {
                        if e.kind() != std::io::ErrorKind::WouldBlock {
                            eprintln!("[UDP] Recv error: {}", e);
                        }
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

    println!("[UDP] Server stopped");
    Ok(())
}
