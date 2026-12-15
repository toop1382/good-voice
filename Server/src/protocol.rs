use std::time::{SystemTime, UNIX_EPOCH};

pub const HEADER_SIZE: usize = 28;
pub const MAX_PAYLOAD_SIZE: usize = 1500;
pub const MAX_TCP_FRAME_SIZE: usize = 4096;

pub const PKT_HANDSHAKE: i32 = 1;
pub const PKT_ROOM_JOIN: i32 = 2;
pub const PKT_AUDIO: i32 = 3;
pub const PKT_HEARTBEAT: i32 = 4;
pub const PKT_USER_JOINED: i32 = 5;
pub const PKT_USER_LEFT: i32 = 6;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct VoicePacketHeader {
    pub packet_type: i32,
    pub room_id: i32,
    pub client_id: i32,
    pub sequence_number: u32,
    pub send_timestamp: i64,
    pub payload_length: i32,
}

#[inline]
pub fn try_deserialize_header(buf: &[u8]) -> Option<VoicePacketHeader> {
    if buf.len() < HEADER_SIZE {
        return None;
    }

    let packet_type = i32::from_le_bytes(buf[0..4].try_into().ok()?);
    let room_id = i32::from_le_bytes(buf[4..8].try_into().ok()?);
    let client_id = i32::from_le_bytes(buf[8..12].try_into().ok()?);
    let sequence_number = u32::from_le_bytes(buf[12..16].try_into().ok()?);
    let send_timestamp = i64::from_le_bytes(buf[16..24].try_into().ok()?);
    let payload_length = i32::from_le_bytes(buf[24..28].try_into().ok()?);

    Some(VoicePacketHeader {
        packet_type,
        room_id,
        client_id,
        sequence_number,
        send_timestamp,
        payload_length,
    })
}

#[inline]
pub fn serialize_header(header: &VoicePacketHeader, out: &mut [u8]) {
    debug_assert!(out.len() >= HEADER_SIZE);
    out[0..4].copy_from_slice(&header.packet_type.to_le_bytes());
    out[4..8].copy_from_slice(&header.room_id.to_le_bytes());
    out[8..12].copy_from_slice(&header.client_id.to_le_bytes());
    out[12..16].copy_from_slice(&header.sequence_number.to_le_bytes());
    out[16..24].copy_from_slice(&header.send_timestamp.to_le_bytes());
    out[24..28].copy_from_slice(&header.payload_length.to_le_bytes());
}

#[inline]
pub fn now_unix_ms() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn header_roundtrip() {
        let h = VoicePacketHeader {
            packet_type: PKT_AUDIO,
            room_id: 42,
            client_id: 100001,
            sequence_number: 987,
            send_timestamp: 1734290000123,
            payload_length: 120,
        };
        let mut buf = [0u8; HEADER_SIZE];
        serialize_header(&h, &mut buf);
        let decoded = try_deserialize_header(&buf).expect("valid header");
        assert_eq!(h, decoded);
    }

    #[test]
    fn short_buffer_returns_none() {
        assert!(try_deserialize_header(&[0u8; 27]).is_none());
    }
}
