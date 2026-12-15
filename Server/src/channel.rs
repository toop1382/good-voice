use std::collections::VecDeque;
use std::net::SocketAddr;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use bytes::Bytes;
use tokio::net::UdpSocket;
use tokio::sync::Notify;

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
        socket: Arc<UdpSocket>,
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
    pub fn udp(socket: Arc<UdpSocket>, remote: SocketAddr) -> Arc<Self> {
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
                // Fast non-blocking send; only spawn if kernel send buffer is momentarily full
                match socket.try_send_to(&data, *remote) {
                    Ok(_) => {}
                    Err(ref e) if e.kind() == std::io::ErrorKind::WouldBlock => {
                        let sock = Arc::clone(socket);
                        let addr = *remote;
                        tokio::spawn(async move {
                            let _ = sock.send_to(&data, addr).await;
                        });
                    }
                    Err(_) => {}
                }
            }
            Self::Tcp { queue } | Self::WebSocket { queue } => {
                queue.push(data);
            }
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
