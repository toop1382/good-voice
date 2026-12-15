import 'dart:typed_data';

abstract final class PacketType {
  static const int handshake = 1;
  static const int roomJoin = 2;
  static const int audio = 3;
  static const int heartbeat = 4;
  static const int userJoined = 5;
  static const int userLeft = 6;
}

class VoicePacketHeader {
  static const int headerSize = 28;
  static const int maxPayloadSize = 1500;

  final int packetType;
  final int roomId;
  final int clientId;
  final int sequenceNumber;
  final int sendTimestamp;
  final int payloadLength;

  const VoicePacketHeader({
    required this.packetType,
    required this.roomId,
    required this.clientId,
    required this.sequenceNumber,
    required this.sendTimestamp,
    required this.payloadLength,
  });

  @override
  bool operator ==(Object other) =>
      other is VoicePacketHeader &&
      other.packetType == packetType &&
      other.roomId == roomId &&
      other.clientId == clientId &&
      other.sequenceNumber == sequenceNumber &&
      other.sendTimestamp == sendTimestamp &&
      other.payloadLength == payloadLength;

  @override
  int get hashCode => Object.hash(
        packetType,
        roomId,
        clientId,
        sequenceNumber,
        sendTimestamp,
        payloadLength,
      );
}

int nowUnixMs() => DateTime.now().toUtc().millisecondsSinceEpoch;

VoicePacketHeader? tryDeserializeHeader(Uint8List buffer) {
  if (buffer.length < VoicePacketHeader.headerSize) {
    return null;
  }
  final bd = ByteData.sublistView(buffer, 0, VoicePacketHeader.headerSize);
  return VoicePacketHeader(
    packetType: bd.getInt32(0, Endian.little),
    roomId: bd.getInt32(4, Endian.little),
    clientId: bd.getInt32(8, Endian.little),
    sequenceNumber: bd.getUint32(12, Endian.little),
    sendTimestamp: bd.getInt64(16, Endian.little),
    payloadLength: bd.getInt32(24, Endian.little),
  );
}

void serializeHeader(VoicePacketHeader header, ByteData target, [int offset = 0]) {
  target.setInt32(offset + 0, header.packetType, Endian.little);
  target.setInt32(offset + 4, header.roomId, Endian.little);
  target.setInt32(offset + 8, header.clientId, Endian.little);
  target.setUint32(offset + 12, header.sequenceNumber, Endian.little);
  target.setInt64(offset + 16, header.sendTimestamp, Endian.little);
  target.setInt32(offset + 24, header.payloadLength, Endian.little);
}

Uint8List buildPacket({
  required int packetType,
  required int roomId,
  required int clientId,
  required int sequenceNumber,
  required int sendTimestamp,
  Uint8List? payload,
}) {
  final payloadLen = payload?.length ?? 0;
  final out = Uint8List(VoicePacketHeader.headerSize + payloadLen);
  final bd = ByteData.sublistView(out);
  serializeHeader(
    VoicePacketHeader(
      packetType: packetType,
      roomId: roomId,
      clientId: clientId,
      sequenceNumber: sequenceNumber,
      sendTimestamp: sendTimestamp,
      payloadLength: payloadLen,
    ),
    bd,
  );
  if (payloadLen > 0 && payload != null) {
    out.setRange(VoicePacketHeader.headerSize, out.length, payload);
  }
  return out;
}
