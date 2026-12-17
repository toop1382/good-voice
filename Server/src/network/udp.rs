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

#[cfg(target_os = "linux")]
pub async fn run_udp_server(
    port: u16,
    _room_manager: Arc<RoomManager>,
    router: Arc<PacketRouter>,
    mut shutdown: watch::Receiver<bool>,
) -> std::io::Result<()> {
    use std::net::SocketAddrV4 as StdV4;
    use std::os::unix::io::AsRawFd;

    let bind_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, port));

    // Shared non-blocking Tokio socket for control ACKs and TCP/WS -> UDP sends
    let fb_sock = Socket::new(Domain::IPV4, Type::DGRAM, Some(Protocol::UDP))?;
    let _ = fb_sock.set_reuse_address(true);
    set_reuse_port(&fb_sock)?;
    let _ = fb_sock.set_send_buffer_size(8 * 1024 * 1024);
    fb_sock.set_nonblocking(true)?;
    fb_sock.bind(&bind_addr.into())?;
    let fallback_socket = Arc::new(UdpSocket::from_std(fb_sock.into())?);

    let num_workers = std::thread::available_parallelism()
        .map(|n| n.get().clamp(1, 8))
        .unwrap_or(1);

    println!(
        "[UDP] Listening on port {} ({} SO_REUSEPORT recvmmsg/sendmmsg workers)",
        port, num_workers
    );

    let mut joins = Vec::with_capacity(num_workers);
    for worker_id in 0..num_workers {
        let sock = Socket::new(Domain::IPV4, Type::DGRAM, Some(Protocol::UDP))?;
        let _ = sock.set_reuse_address(true);
        set_reuse_port(&sock)?;
        let _ = sock.set_recv_buffer_size(8 * 1024 * 1024);
        let _ = sock.set_send_buffer_size(8 * 1024 * 1024);
        sock.set_nonblocking(false)?;
        sock.bind(&bind_addr.into())?;

        let std_sock: std::net::UdpSocket = sock.into();
        let rt = Arc::clone(&router);
        let fb = Arc::clone(&fallback_socket);
        let sd = shutdown.clone();

        let handle = std::thread::Builder::new()
            .name(format!("udp-worker-{}", worker_id))
            .spawn(move || {
                let fd = std_sock.as_raw_fd();
                let mut send_batch = crate::room::UdpSendBatch::new_boxed();
                send_batch.init_ptrs();
                let mut bufs = vec![[0u8; MAX_PACKET_SIZE]; MAX_BATCH_READS];
                let mut addrs: [libc::sockaddr_in; MAX_BATCH_READS] =
                    unsafe { std::mem::zeroed() };
                let mut iovs: [libc::iovec; MAX_BATCH_READS] = unsafe { std::mem::zeroed() };
                let mut msgs: [libc::mmsghdr; MAX_BATCH_READS] = unsafe { std::mem::zeroed() };

                for i in 0..MAX_BATCH_READS {
                    iovs[i].iov_base = bufs[i].as_mut_ptr() as *mut libc::c_void;
                    iovs[i].iov_len = MAX_PACKET_SIZE;
                    msgs[i].msg_hdr.msg_name =
                        (&mut addrs[i] as *mut libc::sockaddr_in) as *mut libc::c_void;
                    msgs[i].msg_hdr.msg_namelen =
                        std::mem::size_of::<libc::sockaddr_in>() as libc::socklen_t;
                    msgs[i].msg_hdr.msg_iov = &mut iovs[i] as *mut libc::iovec;
                    msgs[i].msg_hdr.msg_iovlen = 1;
                }

                let addr_len = std::mem::size_of::<libc::sockaddr_in>() as libc::socklen_t;
                while !*sd.borrow() {
                    let mut ts = libc::timespec {
                        tv_sec: 0,
                        tv_nsec: 100_000_000, // 100ms timeout so shutdown is responsive
                    };
                    let n_msgs = unsafe {
                        libc::recvmmsg(
                            fd,
                            msgs.as_mut_ptr(),
                            MAX_BATCH_READS as libc::c_uint,
                            libc::MSG_WAITFORONE,
                            &mut ts,
                        )
                    };
                    if n_msgs <= 0 {
                        continue;
                    }
                    let count = n_msgs as usize;
                    let recv_ms = now_unix_ms();
                    for i in 0..count {
                        let pkt_len = msgs[i].msg_len as usize;
                        let a = &addrs[i];
                        let ip = Ipv4Addr::from(a.sin_addr.s_addr.to_ne_bytes());
                        let port_be = u16::from_be(a.sin_port);
                        let remote = SocketAddr::V4(StdV4::new(ip, port_be));
                        msgs[i].msg_hdr.msg_namelen = addr_len;
                        rt.route_udp_packet_fd(
                            &bufs[i][..pkt_len],
                            remote,
                            fd,
                            &mut send_batch,
                            &fb,
                            recv_ms,
                        );
                    }
                    send_batch.flush(fd);
                }
                drop(std_sock);
            })?;
        joins.push(handle);
    }

    while !*shutdown.borrow() {
        if shutdown.changed().await.is_err() {
            break;
        }
    }

    for j in joins {
        let _ = j.join();
    }
    println!("[UDP] Server stopped");
    Ok(())
}

#[cfg(target_os = "linux")]
fn set_reuse_port(sock: &Socket) -> std::io::Result<()> {
    use std::os::unix::io::AsRawFd;
    let optval: libc::c_int = 1;
    let ret = unsafe {
        libc::setsockopt(
            sock.as_raw_fd(),
            libc::SOL_SOCKET,
            libc::SO_REUSEPORT,
            (&optval as *const libc::c_int) as *const libc::c_void,
            std::mem::size_of::<libc::c_int>() as libc::socklen_t,
        )
    };
    if ret != 0 {
        return Err(std::io::Error::last_os_error());
    }
    Ok(())
}

#[cfg(not(target_os = "linux"))]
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
