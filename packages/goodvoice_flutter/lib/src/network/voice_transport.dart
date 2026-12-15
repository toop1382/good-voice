import 'dart:async';
import 'dart:typed_data';

enum VoiceProtocol { udp, tcp, webSocket }

int defaultPortForProtocol(VoiceProtocol protocol) {
  switch (protocol) {
    case VoiceProtocol.udp:
      return 50005;
    case VoiceProtocol.tcp:
      return 50006;
    case VoiceProtocol.webSocket:
      return 50007;
  }
}

class AudioPacketEvent {
  final int senderId;
  final Uint8List opusData;
  final int sequenceNumber;
  final int sendTimestamp;

  const AudioPacketEvent({
    required this.senderId,
    required this.opusData,
    required this.sequenceNumber,
    required this.sendTimestamp,
  });
}

class UserJoinedEvent {
  final int clientId;
  final String metadata;

  const UserJoinedEvent({required this.clientId, required this.metadata});
}

abstract class VoiceTransport {
  String get protocolName;
  bool get isConnected;
  bool get allowSelfEcho;
  set allowSelfEcho(bool value);
  int get clientId;
  int get roomId;

  Stream<AudioPacketEvent> get onAudioReceived;
  Stream<double> get onHandshakeAck;
  Stream<bool> get onRoomJoinAck;
  Stream<void> get onDisconnected;
  Stream<double> get onHeartbeatAck;
  Stream<UserJoinedEvent> get onUserJoined;
  Stream<int> get onUserLeft;

  Future<bool> connect({String metadata = ''});
  void joinRoom(int roomId, {String metadata = ''});
  void sendAudio(Uint8List opusData);
  void sendHeartbeat();
  Future<void> disconnect();
  Future<void> dispose();
}
