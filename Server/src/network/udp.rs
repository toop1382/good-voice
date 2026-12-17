use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4};
use std::sync::Arc;
use socket2::{Domain, Protocol, Socket, Type};
use tokio::net::UdpSocket;
use tokio::sync::watch;

use crate::protocol::now_unix_ms;
use crate::room::RoomManager;
use crate::router::PacketRouter;

const MAX_PACKET_SIZE: usize = 2048;
const MAX_BATCH_READS: usize = 64;

pub async fn run_udp_server(
    port: u16,
    _room_manager: Arc<RoomManager>,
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

    let mut buf = [0u8; MAX_PACKET_SIZE];

    loop {
        tokio::select! {
            res = socket.readable() => {
                if let Err(e) = res {
                    eprintln!("[UDP] Readable error: {}", e);
                    continue;
                }
                let recv_ms = now_unix_ms();
                for _ in 0..MAX_BATCH_READS {
                    match socket.try_recv_from(&mut buf) {
                        Ok((n, remote)) => {
                            router.route_udp_packet(&buf[..n], remote, &socket, recv_ms);
                        }
                        Err(ref e) if e.kind() == std::io::ErrorKind::WouldBlock => {
                            break;
                        }
                        Err(e) => {
                            eprintln!("[UDP] Recv error: {}", e);
                            break;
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
