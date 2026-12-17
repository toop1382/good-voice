use std::collections::VecDeque;
use std::net::SocketAddr;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use bytes::Bytes;
#[cfg(not(target_os = "linux"))]
use tokio::net::UdpSocket;
use tokio::sync::Notify;

#[cfg(target_os = "linux")]
pub type UdpSender = Arc<std::net::UdpSocket>;
#[cfg(not(target_os = "linux"))]
pub type UdpSender = Arc<UdpSocket>;

#[cfg(target_os = "linux")]
#[inline]
fn send_udp_nonblocking(socket: &std::net::UdpSocket, data: &[u8], remote: SocketAddr) {
    use std::os::unix::io::AsRawFd;
    if let SocketAddr::V4(v4) = remote {
        let addr = libc::sockaddr_in {
            sin_family: libc::AF_INET as libc::sa_family_t,
            sin_port: v4.port().to_be(),
            sin_addr: libc::in_addr {
                s_addr: u32::from_ne_bytes(v4.ip().octets()),
            },
            sin_zero: [0; 8],
        };
        unsafe {
            libc::sendto(
                socket.as_raw_fd(),
                data.as_ptr() as *const libc::c_void,
                data.len(),
                libc::MSG_DONTWAIT,
                (&addr as *const libc::sockaddr_in) as *const libc::sockaddr,
                std::mem::size_of::<libc::sockaddr_in>() as libc::socklen_t,
            );
        }
    }
}

#[cfg(not(target_os = "linux"))]
#[inline]
fn send_udp_nonblocking(socket: &UdpSocket, data: &[u8], remote: SocketAddr) {
    let _ = socket.try_send_to(data, remote);
}

pub const MAX_SEND_QUEUE_LEN: usize = 12;

/// Bounded drop-oldest queue for TCP and WebSocket writers.
/// Prevents latency buildup on slow or weak client connections.
pub struct DropOldestQueue {
    queue: Mutex<VecDeque<Bytes>>,
    notify: Notify,
    close_notify: Notify,
    alive: AtomicBool,
}

impl DropOldestQueue {
    pub fn new() -> Arc<Self> {
        Arc::new(Self {
            queue: Mutex::new(VecDeque::with_capacity(MAX_SEND_QUEUE_LEN)),
            notify: Notify::new(),
            close_notify: Notify::new(),
            alive: AtomicBool::new(true),
        })
    }

    pub fn is_alive(&self) -> bool {
        self.alive.load(Ordering::Acquire)
    }

    pub fn push(&self, data: Bytes) {
        if !self.is_alive() {
            return;
        }
        {
            let mut q = self.queue.lock().unwrap();
            if q.len() >= MAX_SEND_QUEUE_LEN {
                q.pop_front();
            }
            q.push_back(data);
        }
        self.notify.notify_one();
    }

    #[allow(dead_code)]
    pub async fn pop_async(&self) -> Option<Bytes> {
        loop {
            {
                let mut q = self.queue.lock().unwrap();
                if let Some(item) = q.pop_front() {
                    return Some(item);
                }
                if !self.is_alive() {
                    return None;
                }
            }
            self.notify.notified().await;
        }
    }

    pub async fn drain_into(&self, out: &mut Vec<Bytes>) -> bool {
        out.clear();
        loop {
            {
                let mut q = self.queue.lock().unwrap();
                if !q.is_empty() {
                    out.extend(q.drain(..));
                    return true;
                }
                if !self.is_alive() {
                    return false;
                }
            }
            self.notify.notified().await;
        }
    }

    pub async fn closed(&self) {
        if !self.is_alive() {
            return;
        }
        let notified = self.close_notify.notified();
        if !self.is_alive() {
            return;
        }
        notified.await;
    }

    pub fn close(&self) {
        self.alive.store(false, Ordering::Release);
        {
            let mut q = self.queue.lock().unwrap();
            q.clear();
        }
        self.notify.notify_one();
        self.notify.notify_waiters();
        self.close_notify.notify_waiters();
    }
}

pub enum SendChannel {
    Udp {
        socket: UdpSender,
        remote: SocketAddr,
    },
    Tcp {
        queue: Arc<DropOldestQueue>,
    },
    WebSocket {
        queue: Arc<DropOldestQueue>,
    },
}

impl SendChannel {
    pub fn udp(socket: UdpSender, remote: SocketAddr) -> Arc<Self> {
        Arc::new(Self::Udp { socket, remote })
    }

    pub fn tcp(queue: Arc<DropOldestQueue>) -> Arc<Self> {
        Arc::new(Self::Tcp { queue })
    }

    pub fn websocket(queue: Arc<DropOldestQueue>) -> Arc<Self> {
        Arc::new(Self::WebSocket { queue })
    }

    pub fn protocol(&self) -> &'static str {
        match self {
            Self::Udp { .. } => "UDP",
            Self::Tcp { .. } => "TCP",
            Self::WebSocket { .. } => "WebSocket",
        }
    }

    pub fn is_alive(&self) -> bool {
        match self {
            Self::Udp { .. } => true,
            Self::Tcp { queue } | Self::WebSocket { queue } => queue.is_alive(),
        }
    }

    #[inline]
    pub fn send(&self, data: Bytes) {
        match self {
            Self::Udp { socket, remote } => {
                // Fire-and-forget for real-time UDP audio; drop on WouldBlock rather than spawning tasks
                send_udp_nonblocking(socket, &data, *remote);
            }
            Self::Tcp { queue } | Self::WebSocket { queue } => {
                queue.push(data);
            }
        }
    }

    #[cfg(not(target_os = "linux"))]
    #[inline]
    pub fn try_send_udp_slice(&self, data: &[u8]) -> bool {
        match self {
            Self::Udp { socket, remote } => {
                send_udp_nonblocking(socket, data, *remote);
                true
            }
            Self::Tcp { .. } | Self::WebSocket { .. } => false,
        }
    }

    pub fn close(&self) {
        match self {
            Self::Udp { .. } => {}
            Self::Tcp { queue } | Self::WebSocket { queue } => queue.close(),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn drop_oldest_queue_caps_at_max_len() {
        let q = DropOldestQueue::new();
        for i in 0..(MAX_SEND_QUEUE_LEN + 5) {
            q.push(Bytes::from(vec![i as u8]));
        }
        // Oldest 5 (0..5) should have been dropped; first popped should be 5
        let first = q.pop_async().await.unwrap();
        assert_eq!(first[0], 5);
        q.close();
    }
}
