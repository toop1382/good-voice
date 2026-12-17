use std::net::SocketAddr;
use std::sync::atomic::Ordering;
use std::sync::Arc;
use bytes::{BufMut, Bytes, BytesMut};
use tokio::net::UdpSocket;

use crate::channel::SendChannel;
use crate::protocol::{
    now_unix_ms, serialize_header, try_deserialize_header, VoicePacketHeader, HEADER_SIZE,
    MAX_PAYLOAD_SIZE, PKT_AUDIO, PKT_HANDSHAKE, PKT_HEARTBEAT, PKT_ROOM_JOIN,
};
use crate::room::RoomManager;
#[cfg(target_os = "linux")]
use crate::room::UdpSendBatch;

pub struct PacketRouter {
    room_manager: Arc<RoomManager>,
}

impl PacketRouter {
    pub fn new(room_manager: Arc<RoomManager>) -> Arc<Self> {
        Arc::new(Self { room_manager })
    }

    #[inline]
    pub fn route_packet(
        &self,
        packet: Bytes,
        sender_ep: SocketAddr,
        sender_channel: Arc<SendChannel>,
        server_recv_ms: i64,
    ) -> i32 {
        let len = packet.len();
        if len < HEADER_SIZE {
            return -1;
        }
        let Some(header) = try_deserialize_header(&packet) else {
            return -1;
        };

        let actual_payload = len - HEADER_SIZE;
        if header.payload_length < 0
            || (header.payload_length as usize) != actual_payload
            || (header.payload_length as usize) > MAX_PAYLOAD_SIZE
        {
            return -1;
        }

        match header.packet_type {
            PKT_HANDSHAKE => {
                self.handle_handshake(&header, &packet, sender_ep, sender_channel, server_recv_ms)
            }
            PKT_ROOM_JOIN => {
                self.handle_room_join(&header, &packet, sender_ep, &sender_channel);
                header.client_id
            }
            PKT_AUDIO => {
                self.handle_audio(&header, packet, sender_ep, server_recv_ms);
                header.client_id
            }
            PKT_HEARTBEAT => {
                self.handle_heartbeat(&header, sender_ep, &sender_channel);
                header.client_id
            }
            _ => -1,
        }
    }

    #[cfg(not(target_os = "linux"))]
    #[inline]
    pub fn route_udp_packet(
        &self,
        raw: &[u8],
        sender_ep: SocketAddr,
        socket: &Arc<UdpSocket>,
        server_recv_ms: i64,
    ) -> i32 {
        let len = raw.len();
        if len < HEADER_SIZE {
            return -1;
        }
        let Some(header) = try_deserialize_header(raw) else {
            return -1;
        };

        let actual_payload = len - HEADER_SIZE;
        if header.payload_length < 0
            || (header.payload_length as usize) != actual_payload
            || (header.payload_length as usize) > MAX_PAYLOAD_SIZE
        {
            return -1;
        }

        if header.packet_type == PKT_AUDIO {
            let client_id = header.client_id;
            let Some(session) = self.room_manager.get_session(client_id) else {
                return -1;
            };
            if !session.matches_endpoint(sender_ep) {
                return -1;
            }
            session.touch_at(server_recv_ms);

            let trusted_room_id = session.room_id.load(Ordering::Acquire);
            if trusted_room_id != 0 {
                if let Some(room) = self.room_manager.get_room(trusted_room_id) {
                    let echo = self.room_manager.echo_self.load(Ordering::Relaxed);
                    room.broadcast_slice_with_echo(raw, client_id, echo);
                }
            }
            return client_id;
        }

        let sender_channel = match self.room_manager.get_session_by_endpoint(&sender_ep) {
            Some(s) => s.get_channel(),
            None => SendChannel::udp(Arc::clone(socket), sender_ep),
        };

        match header.packet_type {
            PKT_HANDSHAKE => {
                self.handle_handshake(&header, raw, sender_ep, sender_channel, server_recv_ms)
            }
            PKT_ROOM_JOIN => {
                self.handle_room_join(&header, raw, sender_ep, &sender_channel);
                header.client_id
            }
            PKT_HEARTBEAT => {
                self.handle_heartbeat(&header, sender_ep, &sender_channel);
                header.client_id
            }
            _ => -1,
        }
    }

    #[cfg(target_os = "linux")]
    #[inline]
    pub fn route_udp_packet_fd(
        &self,
        raw: &[u8],
        sender_ep: SocketAddr,
        fd: std::os::unix::io::RawFd,
        batch: &mut UdpSendBatch,
        fallback_socket: &Arc<UdpSocket>,
        server_recv_ms: i64,
    ) -> i32 {
        let len = raw.len();
        if len < HEADER_SIZE {
            return -1;
        }
        let Some(header) = try_deserialize_header(raw) else {
            return -1;
        };

        let actual_payload = len - HEADER_SIZE;
        if header.payload_length < 0
            || (header.payload_length as usize) != actual_payload
            || (header.payload_length as usize) > MAX_PAYLOAD_SIZE
        {
            return -1;
        }

        if header.packet_type == PKT_AUDIO {
            let client_id = header.client_id;
            let Some(session) = self.room_manager.get_session(client_id) else {
                return -1;
            };
            if !session.matches_endpoint(sender_ep) {
                return -1;
            }
            session.touch_at(server_recv_ms);

            if let Some(room) = session.get_current_room() {
                let echo = self.room_manager.echo_self.load(Ordering::Relaxed);
                room.broadcast_udp_mmsg(fd, batch, raw, client_id, echo);
            }
            return client_id;
        }

        let sender_channel = match self.room_manager.get_session_by_endpoint(&sender_ep) {
            Some(s) => s.get_channel(),
            None => SendChannel::udp(Arc::clone(fallback_socket), sender_ep),
        };

        match header.packet_type {
            PKT_HANDSHAKE => {
                self.handle_handshake(&header, raw, sender_ep, sender_channel, server_recv_ms)
            }
            PKT_ROOM_JOIN => {
                self.handle_room_join(&header, raw, sender_ep, &sender_channel);
                header.client_id
            }
            PKT_HEARTBEAT => {
                self.handle_heartbeat(&header, sender_ep, &sender_channel);
                header.client_id
            }
            _ => -1,
        }
    }

    fn handle_handshake(
        &self,
        header: &VoicePacketHeader,
        packet: &[u8],
        sender_ep: SocketAddr,
        sender_channel: Arc<SendChannel>,
        server_recv_ms: i64,
    ) -> i32 {
        let client_id = if header.client_id == 0 {
            self.room_manager.generate_unique_client_id()
        } else {
            header.client_id
        };

        let proto = sender_channel.protocol();
        let session = self
            .room_manager
            .register_client(client_id, sender_ep, sender_channel.clone());

        if header.payload_length > 0 {
            let end = HEADER_SIZE + header.payload_length as usize;
            if packet.len() >= end {
                let meta = String::from_utf8_lossy(&packet[HEADER_SIZE..end]).into_owned();
                session.set_metadata(meta);
            }
        }

        let server_send_ms = now_unix_ms();
        let mut ack = BytesMut::with_capacity(HEADER_SIZE + 16);
        ack.resize(HEADER_SIZE, 0);
        let ack_header = VoicePacketHeader {
            packet_type: PKT_HANDSHAKE,
            room_id: 0,
            client_id,
            sequence_number: 0,
            send_timestamp: header.send_timestamp,
            payload_length: 16,
        };
        serialize_header(&ack_header, &mut ack[..HEADER_SIZE]);
        ack.put_i64_le(server_recv_ms);
        ack.put_i64_le(server_send_ms);

        sender_channel.send(ack.freeze());
        println!("[{}] Client {} handshake from {}", proto, client_id, sender_ep);
        client_id
    }

    fn handle_room_join(
        &self,
        header: &VoicePacketHeader,
        packet: &[u8],
        sender_ep: SocketAddr,
        sender_channel: &Arc<SendChannel>,
    ) {
        let client_id = header.client_id;
        let room_id = header.room_id;

        let Some(session) = self.room_manager.get_session(client_id) else {
            return;
        };
        if !session.matches_endpoint(sender_ep) {
            return;
        }
        session.touch();

        if header.payload_length > 0 {
            let end = HEADER_SIZE + header.payload_length as usize;
            if packet.len() >= end {
                let meta = String::from_utf8_lossy(&packet[HEADER_SIZE..end]).into_owned();
                session.set_metadata(meta);
            }
        }

        let (success, room_opt) = self.room_manager.join_room(client_id, room_id);

        let mut ack = BytesMut::with_capacity(HEADER_SIZE + 4);
        ack.resize(HEADER_SIZE, 0);
        let ack_header = VoicePacketHeader {
            packet_type: PKT_ROOM_JOIN,
            room_id,
            client_id,
            sequence_number: 0,
            send_timestamp: now_unix_ms(),
            payload_length: 4,
        };
        serialize_header(&ack_header, &mut ack[..HEADER_SIZE]);
        ack.put_i32_le(if success { 1 } else { 0 });
        sender_channel.send(ack.freeze());

        if success {
            if let Some(room) = room_opt {
                room.send_existing_users_to(&session);
                room.broadcast_user_joined(&session);
            }
        }
        println!(
            "[{}] Client {} joined room {} (success={})",
            sender_channel.protocol(),
            client_id,
            room_id,
            success
        );
    }

    #[inline]
    fn handle_audio(
        &self,
        header: &VoicePacketHeader,
        packet: Bytes,
        sender_ep: SocketAddr,
        server_recv_ms: i64,
    ) {
        let client_id = header.client_id;
        let Some(session) = self.room_manager.get_session(client_id) else {
            return;
        };
        if !session.matches_endpoint(sender_ep) {
            return;
        }
        session.touch_at(server_recv_ms);

        let trusted_room_id = session.room_id.load(Ordering::Acquire);
        if trusted_room_id != 0 {
            if let Some(room) = self.room_manager.get_room(trusted_room_id) {
                let echo = self.room_manager.echo_self.load(Ordering::Relaxed);
                room.broadcast_with_echo(packet, client_id, echo);
            }
        }
    }

    fn handle_heartbeat(
        &self,
        header: &VoicePacketHeader,
        sender_ep: SocketAddr,
        sender_channel: &Arc<SendChannel>,
    ) {
        let client_id = header.client_id;
        let Some(session) = self.room_manager.get_session(client_id) else {
            return;
        };
        if !session.matches_endpoint(sender_ep) {
            return;
        }
        session.touch();

        let mut ack = BytesMut::with_capacity(HEADER_SIZE);
        ack.resize(HEADER_SIZE, 0);
        let ack_header = VoicePacketHeader {
            packet_type: PKT_HEARTBEAT,
            room_id: header.room_id,
            client_id,
            sequence_number: 0,
            send_timestamp: header.send_timestamp,
            payload_length: 0,
        };
        serialize_header(&ack_header, &mut ack[..HEADER_SIZE]);
        sender_channel.send(ack.freeze());
    }
}
