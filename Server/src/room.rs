use std::net::SocketAddr;
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicI64, AtomicU64, Ordering};
use std::sync::{Arc, Mutex, RwLock};
use std::time::Duration;
use arc_swap::{ArcSwap, ArcSwapOption};
use bytes::{BufMut, Bytes, BytesMut};
use dashmap::DashMap;
use rustc_hash::FxHashMap;
use tokio::sync::watch;

use crate::channel::SendChannel;
use crate::protocol::{
    now_unix_ms, serialize_header, VoicePacketHeader, HEADER_SIZE, PKT_USER_JOINED, PKT_USER_LEFT,
};

#[inline]
fn pack_ipv4(ep: SocketAddr) -> u64 {
    match ep {
        SocketAddr::V4(v4) => ((u32::from(*v4.ip()) as u64) << 16) | (v4.port() as u64),
        SocketAddr::V6(_) => 0,
    }
}

pub struct ClientSession {
    pub client_id: i32,
    pub endpoint: RwLock<SocketAddr>,
    pub endpoint_v4: AtomicU64,
    pub room_id: AtomicI32,
    pub current_room: ArcSwapOption<VoiceRoom>,
    pub last_activity_ms: AtomicI64,
    pub send_channel: RwLock<Arc<SendChannel>>,
    pub metadata: RwLock<String>,
    pub op_lock: Mutex<()>,
}

impl ClientSession {
    pub fn new(client_id: i32, endpoint: SocketAddr, channel: Arc<SendChannel>) -> Self {
        Self {
            client_id,
            endpoint: RwLock::new(endpoint),
            endpoint_v4: AtomicU64::new(pack_ipv4(endpoint)),
            room_id: AtomicI32::new(0),
            current_room: ArcSwapOption::empty(),
            last_activity_ms: AtomicI64::new(now_unix_ms()),
            send_channel: RwLock::new(channel),
            metadata: RwLock::new(String::new()),
            op_lock: Mutex::new(()),
        }
    }

    #[allow(dead_code)]
    #[inline]
    pub fn get_current_room(&self) -> Option<Arc<VoiceRoom>> {
        self.current_room.load_full()
    }

    pub fn get_endpoint(&self) -> SocketAddr {
        *self.endpoint.read().unwrap()
    }

    #[inline]
    pub fn matches_endpoint(&self, ep: SocketAddr) -> bool {
        let packed = self.endpoint_v4.load(Ordering::Relaxed);
        if packed != 0 {
            return packed == pack_ipv4(ep);
        }
        *self.endpoint.read().unwrap() == ep
    }

    pub fn get_channel(&self) -> Arc<SendChannel> {
        Arc::clone(&self.send_channel.read().unwrap())
    }

    pub fn get_metadata(&self) -> String {
        self.metadata.read().unwrap().clone()
    }

    pub fn set_metadata(&self, meta: String) {
        *self.metadata.write().unwrap() = meta;
    }

    #[inline]
    pub fn touch_at(&self, now_ms: i64) {
        let prev = self.last_activity_ms.load(Ordering::Relaxed);
        if now_ms.wrapping_sub(prev) >= 500 {
            self.last_activity_ms.store(now_ms, Ordering::Relaxed);
        }
    }

    pub fn touch(&self) {
        self.touch_at(now_unix_ms());
    }
}

#[cfg(target_os = "linux")]
pub const SEND_BATCH_CAP: usize = 256;

#[cfg(target_os = "linux")]
pub struct UdpSendBatch {
    addrs: [libc::sockaddr_in; SEND_BATCH_CAP],
    iovs: [libc::iovec; SEND_BATCH_CAP],
    msgs: [libc::mmsghdr; SEND_BATCH_CAP],
    len: usize,
}

#[cfg(target_os = "linux")]
impl UdpSendBatch {
    pub fn new_boxed() -> Box<Self> {
        // Safety: zeroed C structs are valid; pointers are wired by init_ptrs() on the boxed instance.
        unsafe { Box::new(std::mem::zeroed()) }
    }

    pub fn init_ptrs(&mut self) {
        let addr_len = std::mem::size_of::<libc::sockaddr_in>() as libc::socklen_t;
        for i in 0..SEND_BATCH_CAP {
            self.msgs[i].msg_hdr.msg_name =
                (&mut self.addrs[i] as *mut libc::sockaddr_in) as *mut libc::c_void;
            self.msgs[i].msg_hdr.msg_namelen = addr_len;
            self.msgs[i].msg_hdr.msg_iov = &mut self.iovs[i] as *mut libc::iovec;
            self.msgs[i].msg_hdr.msg_iovlen = 1;
        }
    }

    #[inline]
    pub fn push(&mut self, fd: std::os::unix::io::RawFd, addr: libc::sockaddr_in, raw: &[u8]) {
        let idx = self.len;
        self.addrs[idx] = addr;
        self.iovs[idx].iov_base = raw.as_ptr() as *mut libc::c_void;
        self.iovs[idx].iov_len = raw.len();
        self.len = idx + 1;
        if self.len == SEND_BATCH_CAP {
            self.flush(fd);
        }
    }

    #[inline]
    pub fn flush(&mut self, fd: std::os::unix::io::RawFd) {
        if self.len > 0 {
            unsafe {
                libc::sendmmsg(
                    fd,
                    self.msgs.as_mut_ptr(),
                    self.len as libc::c_uint,
                    libc::MSG_DONTWAIT,
                );
            }
            self.len = 0;
        }
    }
}

pub struct RoomTargets {
    pub all: Vec<(i32, Arc<SendChannel>)>,
    #[cfg(target_os = "linux")]
    pub udp_v4: Vec<(i32, libc::sockaddr_in)>,
    pub streams: Vec<(i32, Arc<SendChannel>)>,
}

impl RoomTargets {
    fn empty() -> Self {
        Self {
            all: Vec::new(),
            #[cfg(target_os = "linux")]
            udp_v4: Vec::new(),
            streams: Vec::new(),
        }
    }
}

pub struct VoiceRoom {
    pub room_id: i32,
    pub clients: DashMap<i32, Arc<ClientSession>>,
    targets: ArcSwap<RoomTargets>,
}

impl VoiceRoom {
    pub fn new(room_id: i32) -> Self {
        Self {
            room_id,
            clients: DashMap::new(),
            targets: ArcSwap::from_pointee(RoomTargets::empty()),
        }
    }

    pub fn rebuild_targets(&self) {
        let len = self.clients.len();
        let mut all = Vec::with_capacity(len);
        #[cfg(target_os = "linux")]
        let mut udp_v4 = Vec::with_capacity(len);
        let mut streams = Vec::new();
        for entry in self.clients.iter() {
            let client = entry.value();
            let ch = client.get_channel();
            match ch.as_ref() {
                SendChannel::Udp { remote, .. } => {
                    #[cfg(target_os = "linux")]
                    if let SocketAddr::V4(v4) = *remote {
                        let addr = libc::sockaddr_in {
                            sin_family: libc::AF_INET as libc::sa_family_t,
                            sin_port: v4.port().to_be(),
                            sin_addr: libc::in_addr {
                                s_addr: u32::from_ne_bytes(v4.ip().octets()),
                            },
                            sin_zero: [0; 8],
                        };
                        udp_v4.push((client.client_id, addr));
                    }
                    #[cfg(not(target_os = "linux"))]
                    let _ = remote;
                }
                SendChannel::Tcp { .. } | SendChannel::WebSocket { .. } => {
                    streams.push((client.client_id, Arc::clone(&ch)));
                }
            }
            all.push((client.client_id, ch));
        }
        self.targets.store(Arc::new(RoomTargets {
            all,
            #[cfg(target_os = "linux")]
            udp_v4,
            streams,
        }));
    }

    pub fn client_count(&self) -> usize {
        self.clients.len()
    }

    #[inline]
    pub fn broadcast(&self, packet: Bytes, sender_client_id: i32) {
        self.broadcast_with_echo(packet, sender_client_id, false);
    }

    #[inline]
    pub fn broadcast_with_echo(&self, packet: Bytes, sender_client_id: i32, echo_self: bool) {
        let targets = self.targets.load();
        for (cid, ch) in targets.all.iter() {
            if !echo_self && *cid == sender_client_id {
                continue;
            }
            if ch.is_alive() {
                ch.send(packet.clone());
            }
        }
    }

    #[cfg(not(target_os = "linux"))]
    #[inline]
    pub fn broadcast_slice_with_echo(&self, raw: &[u8], sender_client_id: i32, echo_self: bool) {
        let targets = self.targets.load();
        let mut shared_bytes: Option<Bytes> = None;
        for (cid, ch) in targets.all.iter() {
            if !echo_self && *cid == sender_client_id {
                continue;
            }
            if ch.try_send_udp_slice(raw) {
                continue;
            }
            if ch.is_alive() {
                let pkt = shared_bytes.get_or_insert_with(|| Bytes::copy_from_slice(raw));
                ch.send(pkt.clone());
            }
        }
    }

    #[cfg(target_os = "linux")]
    #[inline]
    pub fn broadcast_udp_mmsg(
        &self,
        fd: std::os::unix::io::RawFd,
        batch: &mut UdpSendBatch,
        raw: &[u8],
        sender_client_id: i32,
        echo_self: bool,
    ) {
        let targets = self.targets.load();
        for &(cid, addr) in targets.udp_v4.iter() {
            if !echo_self && cid == sender_client_id {
                continue;
            }
            batch.push(fd, addr, raw);
        }

        if !targets.streams.is_empty() {
            let mut shared_bytes: Option<Bytes> = None;
            for (cid, ch) in targets.streams.iter() {
                if !echo_self && *cid == sender_client_id {
                    continue;
                }
                if ch.is_alive() {
                    let pkt = shared_bytes.get_or_insert_with(|| Bytes::copy_from_slice(raw));
                    ch.send(pkt.clone());
                }
            }
        }
    }

    pub fn broadcast_user_joined(&self, joined: &ClientSession) {
        let meta = joined.get_metadata();
        let meta_bytes = meta.as_bytes();
        let mut buf = BytesMut::with_capacity(HEADER_SIZE + meta_bytes.len());
        buf.resize(HEADER_SIZE, 0);

        let header = VoicePacketHeader {
            packet_type: PKT_USER_JOINED,
            room_id: self.room_id,
            client_id: joined.client_id,
            sequence_number: 0,
            send_timestamp: now_unix_ms(),
            payload_length: meta_bytes.len() as i32,
        };
        serialize_header(&header, &mut buf[..HEADER_SIZE]);
        buf.put_slice(meta_bytes);
        self.broadcast(buf.freeze(), joined.client_id);
    }

    pub fn broadcast_user_left(&self, client_id: i32) {
        let mut buf = BytesMut::with_capacity(HEADER_SIZE);
        buf.resize(HEADER_SIZE, 0);
        let header = VoicePacketHeader {
            packet_type: PKT_USER_LEFT,
            room_id: self.room_id,
            client_id,
            sequence_number: 0,
            send_timestamp: now_unix_ms(),
            payload_length: 0,
        };
        serialize_header(&header, &mut buf[..HEADER_SIZE]);
        self.broadcast(buf.freeze(), client_id);
    }

    pub fn send_existing_users_to(&self, new_client: &ClientSession) {
        let ch = new_client.get_channel();
        if !ch.is_alive() {
            return;
        }
        let now = now_unix_ms();
        for entry in self.clients.iter() {
            let existing = entry.value();
            if existing.client_id == new_client.client_id {
                continue;
            }
            let meta = existing.get_metadata();
            let meta_bytes = meta.as_bytes();
            let mut buf = BytesMut::with_capacity(HEADER_SIZE + meta_bytes.len());
            buf.resize(HEADER_SIZE, 0);
            let header = VoicePacketHeader {
                packet_type: PKT_USER_JOINED,
                room_id: self.room_id,
                client_id: existing.client_id,
                sequence_number: 0,
                send_timestamp: now,
                payload_length: meta_bytes.len() as i32,
            };
            serialize_header(&header, &mut buf[..HEADER_SIZE]);
            buf.put_slice(meta_bytes);
            ch.send(buf.freeze());
        }
    }
}

pub struct RoomManager {
    pub rooms: DashMap<i32, Arc<VoiceRoom>>,
    pub sessions: DashMap<i32, Arc<ClientSession>>,
    pub sessions_rcu: ArcSwap<FxHashMap<i32, Arc<ClientSession>>>,
    pub endpoint_sessions: DashMap<SocketAddr, Arc<ClientSession>>,
    pub echo_self: AtomicBool,
    next_client_id: AtomicI32,
    rcu_write_lock: Mutex<()>,
}

impl RoomManager {
    pub fn new() -> Arc<Self> {
        Arc::new(Self {
            rooms: DashMap::new(),
            sessions: DashMap::new(),
            sessions_rcu: ArcSwap::from_pointee(FxHashMap::default()),
            endpoint_sessions: DashMap::new(),
            echo_self: AtomicBool::new(false),
            next_client_id: AtomicI32::new(100_000),
            rcu_write_lock: Mutex::new(()),
        })
    }

    pub fn rebuild_sessions_rcu(&self) {
        let _guard = self.rcu_write_lock.lock().unwrap();
        let mut map = FxHashMap::with_capacity_and_hasher(self.sessions.len(), Default::default());
        for entry in self.sessions.iter() {
            map.insert(*entry.key(), Arc::clone(entry.value()));
        }
        self.sessions_rcu.store(Arc::new(map));
    }

    pub fn generate_unique_client_id(&self) -> i32 {
        loop {
            let id = self.next_client_id.fetch_add(1, Ordering::Relaxed) + 1;
            if id > 0 && !self.sessions.contains_key(&id) {
                return id;
            }
        }
    }

    pub fn get_or_create_room(&self, room_id: i32) -> Arc<VoiceRoom> {
        self.rooms
            .entry(room_id)
            .or_insert_with(|| Arc::new(VoiceRoom::new(room_id)))
            .value()
            .clone()
    }

    pub fn get_room(&self, room_id: i32) -> Option<Arc<VoiceRoom>> {
        self.rooms.get(&room_id).map(|r| Arc::clone(r.value()))
    }

    pub fn get_session(&self, client_id: i32) -> Option<Arc<ClientSession>> {
        self.sessions.get(&client_id).map(|s| Arc::clone(s.value()))
    }

    pub fn get_session_by_endpoint(&self, ep: &SocketAddr) -> Option<Arc<ClientSession>> {
        self.endpoint_sessions.get(ep).map(|s| Arc::clone(s.value()))
    }

    pub fn register_client(
        &self,
        client_id: i32,
        endpoint: SocketAddr,
        channel: Arc<SendChannel>,
    ) -> Arc<ClientSession> {
        if let Some(existing) = self.get_session(client_id) {
            let mut channel_changed = false;
            {
                let _guard = existing.op_lock.lock().unwrap();
                let old_ep = existing.get_endpoint();
                if old_ep != endpoint {
                    *existing.endpoint.write().unwrap() = endpoint;
                    existing.endpoint_v4.store(pack_ipv4(endpoint), Ordering::Relaxed);
                    self.endpoint_sessions
                        .remove_if(&old_ep, |_, s| Arc::ptr_eq(s, &existing));
                    self.endpoint_sessions.insert(endpoint, Arc::clone(&existing));
                }
                let mut ch_guard = existing.send_channel.write().unwrap();
                if !Arc::ptr_eq(&ch_guard, &channel) {
                    ch_guard.close();
                    *ch_guard = channel;
                    channel_changed = true;
                }
                existing.touch();
            }
            if channel_changed {
                let rid = existing.room_id.load(Ordering::Acquire);
                if rid != 0 {
                    if let Some(room) = self.get_room(rid) {
                        room.rebuild_targets();
                    }
                }
            }
            return existing;
        }

        let session = Arc::new(ClientSession::new(client_id, endpoint, channel.clone()));
        match self.sessions.entry(client_id) {
            dashmap::mapref::entry::Entry::Occupied(entry) => {
                drop(entry);
                return self.register_client(client_id, endpoint, channel);
            }
            dashmap::mapref::entry::Entry::Vacant(entry) => {
                entry.insert(Arc::clone(&session));
            }
        }
        self.endpoint_sessions.insert(endpoint, Arc::clone(&session));
        self.rebuild_sessions_rcu();
        session
    }

    pub fn join_room(&self, client_id: i32, room_id: i32) -> (bool, Option<Arc<VoiceRoom>>) {
        let Some(session) = self.get_session(client_id) else {
            return (false, None);
        };
        let _guard = session.op_lock.lock().unwrap();

        if session.room_id.load(Ordering::Acquire) != 0 {
            self.leave_room_locked(&session);
        }

        if room_id == 0 {
            return (true, None);
        }

        let room = self.get_or_create_room(room_id);
        room.clients.insert(client_id, Arc::clone(&session));
        room.rebuild_targets();
        session.current_room.store(Some(Arc::clone(&room)));
        session.room_id.store(room_id, Ordering::Release);
        (true, Some(room))
    }

    fn leave_room_locked(&self, session: &ClientSession) -> bool {
        let current_room_id = session.room_id.load(Ordering::Acquire);
        session.current_room.store(None);
        if current_room_id == 0 {
            return false;
        }
        if let Some(room) = self.get_room(current_room_id) {
            room.clients.remove(&session.client_id);
            room.rebuild_targets();
            room.broadcast_user_left(session.client_id);
            session.room_id.store(0, Ordering::Release);
            if room.client_count() == 0 {
                self.rooms
                    .remove_if(&current_room_id, |_, r| r.client_count() == 0);
            }
            return true;
        }
        session.room_id.store(0, Ordering::Release);
        false
    }

    pub fn unregister_if_inactive(&self, client_id: i32, now_ms: i64, threshold_ms: i64) {
        let Some(session) = self.get_session(client_id) else {
            return;
        };
        let last = session.last_activity_ms.load(Ordering::Acquire);
        if now_ms - last <= threshold_ms {
            return;
        }

        let _guard = session.op_lock.lock().unwrap();
        let last = session.last_activity_ms.load(Ordering::Acquire);
        if now_ms - last <= threshold_ms {
            return;
        }

        if let Some((_, removed)) = self.sessions.remove(&client_id) {
            self.rebuild_sessions_rcu();
            self.leave_room_locked(&removed);
            let ep = removed.get_endpoint();
            self.endpoint_sessions
                .remove_if(&ep, |_, s| Arc::ptr_eq(s, &removed));
            removed.get_channel().close();
        }
    }

    pub fn unregister_if_channel(
        &self,
        client_id: i32,
        expected: Option<&Arc<SendChannel>>,
    ) {
        let Some(session) = self.get_session(client_id) else {
            return;
        };
        if let Some(exp) = expected {
            if !Arc::ptr_eq(&session.get_channel(), exp) {
                return;
            }
        }

        let _guard = session.op_lock.lock().unwrap();
        if let Some(exp) = expected {
            if !Arc::ptr_eq(&session.get_channel(), exp) {
                return;
            }
        }

        if let Some((_, removed)) = self.sessions.remove(&client_id) {
            self.rebuild_sessions_rcu();
            self.leave_room_locked(&removed);
            let ep = removed.get_endpoint();
            self.endpoint_sessions
                .remove_if(&ep, |_, s| Arc::ptr_eq(s, &removed));
            removed.get_channel().close();
        }
    }
}

pub fn spawn_pruning_task(
    room_manager: Arc<RoomManager>,
    mut shutdown: watch::Receiver<bool>,
) -> tokio::task::JoinHandle<()> {
    tokio::spawn(async move {
        let mut interval = tokio::time::interval(Duration::from_secs(2));
        let threshold_ms: i64 = 10_000;
        loop {
            tokio::select! {
                _ = interval.tick() => {
                    let now = now_unix_ms();
                    let stale_ids: Vec<i32> = room_manager
                        .sessions
                        .iter()
                        .filter_map(|entry| {
                            let s = entry.value();
                            let elapsed = now - s.last_activity_ms.load(Ordering::Acquire);
                            if elapsed > threshold_ms {
                                println!(
                                    "[Prune] Client {} inactive for {:.1}s. Pruning session.",
                                    s.client_id,
                                    elapsed as f64 / 1000.0
                                );
                                Some(s.client_id)
                            } else {
                                None
                            }
                        })
                        .collect();

                    for id in stale_ids {
                        room_manager.unregister_if_inactive(id, now, threshold_ms);
                    }
                }
                _ = shutdown.changed() => {
                    if *shutdown.borrow() {
                        break;
                    }
                }
            }
        }
    })
}
