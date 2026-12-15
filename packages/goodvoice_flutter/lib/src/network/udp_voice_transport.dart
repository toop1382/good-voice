import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import '../protocol/voice_packet.dart';
import 'voice_transport.dart';

class UdpVoiceTransport implements VoiceTransport {
  final String host;
  final int port;
  @override
  int clientId;
  @override
  int roomId = 0;
  @override
  bool allowSelfEcho = false;

  @override
  String get protocolName => 'UDP';
  @override
  bool get isConnected => _isConnected;

  bool _isConnected = false;
  RawDatagramSocket? _socket;
  InternetAddress? _serverAddress;
  StreamSubscription<RawSocketEvent>? _sub;
  Completer<bool>? _handshakeCompleter;
  int _audioSeq = 0;
  int _lastHandshakeMs = 0;
  bool _disposed = false;

  final _audioCtrl = StreamController<AudioPacketEvent>.broadcast();
  final _handshakeCtrl = StreamController<double>.broadcast();
  final _roomJoinCtrl = StreamController<bool>.broadcast();
  final _disconnectCtrl = StreamController<void>.broadcast();
  final _heartbeatCtrl = StreamController<double>.broadcast();
  final _userJoinedCtrl = StreamController<UserJoinedEvent>.broadcast();
  final _userLeftCtrl = StreamController<int>.broadcast();

  UdpVoiceTransport({
    required this.host,
    required this.port,
    this.clientId = 0,
  });

  @override
  Stream<AudioPacketEvent> get onAudioReceived => _audioCtrl.stream;
  @override
  Stream<double> get onHandshakeAck => _handshakeCtrl.stream;
  @override
  Stream<bool> get onRoomJoinAck => _roomJoinCtrl.stream;
  @override
  Stream<void> get onDisconnected => _disconnectCtrl.stream;
  @override
  Stream<double> get onHeartbeatAck => _heartbeatCtrl.stream;
  @override
  Stream<UserJoinedEvent> get onUserJoined => _userJoinedCtrl.stream;
  @override
  Stream<int> get onUserLeft => _userLeftCtrl.stream;

  @override
  Future<bool> connect({String metadata = ''}) async {
    if (_disposed) return false;
    try {
      final addrs = await InternetAddress.lookup(host);
      if (addrs.isEmpty) return false;
      _serverAddress = addrs.firstWhere(
        (a) => a.type == InternetAddressType.IPv4,
        orElse: () => addrs.first,
      );

      final bindAddr = _serverAddress!.type == InternetAddressType.IPv6
          ? InternetAddress.anyIPv6
          : InternetAddress.anyIPv4;
      _socket = await RawDatagramSocket.bind(bindAddr, 0);
      _handshakeCompleter = Completer<bool>();

      _sub = _socket!.listen(
        (event) {
          if (event == RawSocketEvent.read) {
            Datagram? dg;
            while ((dg = _socket?.receive()) != null) {
              _parsePacket(dg!.data);
            }
          } else if (event == RawSocketEvent.closed) {
            _handleClosed();
          }
        },
        onError: (_) {},
        onDone: _handleClosed,
      );

      final metaBytes = Uint8List.fromList(utf8.encode(metadata));
      const totalTimeoutMs = 5000;
      const retryMs = 500;
      var elapsed = 0;

      while (elapsed < totalTimeoutMs && !_handshakeCompleter!.isCompleted && !_disposed) {
        _sendHandshake(metaBytes);
        await Future.any([
          _handshakeCompleter!.future,
          Future<void>.delayed(const Duration(milliseconds: retryMs)),
        ]);
        elapsed += retryMs;
      }

      if (!_handshakeCompleter!.isCompleted || _disposed) {
        await disconnect();
        return false;
      }

      _isConnected = true;
      return true;
    } catch (_) {
      await disconnect();
      return false;
    }
  }

  void _sendHandshake(Uint8List metaBytes) {
    _lastHandshakeMs = nowUnixMs();
    final pkt = buildPacket(
      packetType: PacketType.handshake,
      roomId: 0,
      clientId: clientId,
      sequenceNumber: 0,
      sendTimestamp: _lastHandshakeMs,
      payload: metaBytes,
    );
    _trySend(pkt);
  }

  @override
  void joinRoom(int roomId, {String metadata = ''}) {
    this.roomId = roomId;
    var metaBytes = Uint8List.fromList(utf8.encode(metadata));
    if (metaBytes.length > VoicePacketHeader.maxPayloadSize) {
      metaBytes = metaBytes.sublist(0, VoicePacketHeader.maxPayloadSize);
    }
    final pkt = buildPacket(
      packetType: PacketType.roomJoin,
      roomId: roomId,
      clientId: clientId,
      sequenceNumber: 0,
      sendTimestamp: nowUnixMs(),
      payload: metaBytes,
    );
    _trySend(pkt);
  }

  @override
  void sendAudio(Uint8List opusData) {
    if (!_isConnected || opusData.length > VoicePacketHeader.maxPayloadSize) return;
    _audioSeq = (_audioSeq + 1) & 0xFFFFFFFF;
    final pkt = buildPacket(
      packetType: PacketType.audio,
      roomId: roomId,
      clientId: clientId,
      sequenceNumber: _audioSeq,
      sendTimestamp: nowUnixMs(),
      payload: opusData,
    );
    _trySend(pkt);
  }

  @override
  void sendHeartbeat() {
    if (!_isConnected) return;
    final pkt = buildPacket(
      packetType: PacketType.heartbeat,
      roomId: roomId,
      clientId: clientId,
      sequenceNumber: 0,
      sendTimestamp: nowUnixMs(),
    );
    _trySend(pkt);
  }

  void _trySend(Uint8List data) {
    final sock = _socket;
    final addr = _serverAddress;
    if (sock == null || addr == null) return;
    try {
      sock.send(data, addr, port);
    } catch (_) {}
  }

  void _parsePacket(Uint8List buf) {
    final header = tryDeserializeHeader(buf);
    if (header == null) return;
    if (header.payloadLength < 0 ||
        VoicePacketHeader.headerSize + header.payloadLength > buf.length) {
      return;
    }

    switch (header.packetType) {
      case PacketType.handshake:
        clientId = header.clientId;
        if (_handshakeCompleter != null && !_handshakeCompleter!.isCompleted) {
          _handshakeCompleter!.complete(true);
        }
        final rtt = (nowUnixMs() - _lastHandshakeMs).toDouble();
        if (!_handshakeCtrl.isClosed) _handshakeCtrl.add(rtt);
        break;
      case PacketType.roomJoin:
        var ok = false;
        if (header.payloadLength >= 4) {
          final bd = ByteData.sublistView(buf, VoicePacketHeader.headerSize, VoicePacketHeader.headerSize + 4);
          ok = bd.getInt32(0, Endian.little) == 1;
        }
        if (!_roomJoinCtrl.isClosed) _roomJoinCtrl.add(ok);
        break;
      case PacketType.audio:
        if (header.payloadLength > 0 && (allowSelfEcho || header.clientId != clientId)) {
          final payload = Uint8List.fromList(
            buf.sublist(VoicePacketHeader.headerSize, VoicePacketHeader.headerSize + header.payloadLength),
          );
          if (!_audioCtrl.isClosed) {
            _audioCtrl.add(AudioPacketEvent(
              senderId: header.clientId,
              opusData: payload,
              sequenceNumber: header.sequenceNumber,
              sendTimestamp: header.sendTimestamp,
            ));
          }
        }
        break;
      case PacketType.heartbeat:
        final rtt = (nowUnixMs() - header.sendTimestamp).toDouble();
        if (!_heartbeatCtrl.isClosed) _heartbeatCtrl.add(rtt);
        break;
      case PacketType.userJoined:
        final meta = utf8.decode(
          buf.sublist(VoicePacketHeader.headerSize, VoicePacketHeader.headerSize + header.payloadLength),
          allowMalformed: true,
        );
        if (!_userJoinedCtrl.isClosed) {
          _userJoinedCtrl.add(UserJoinedEvent(clientId: header.clientId, metadata: meta));
        }
        break;
      case PacketType.userLeft:
        if (!_userLeftCtrl.isClosed) _userLeftCtrl.add(header.clientId);
        break;
    }
  }

  void _handleClosed() {
    final wasConnected = _isConnected;
    _isConnected = false;
    if (wasConnected && !_disconnectCtrl.isClosed) {
      _disconnectCtrl.add(null);
    }
  }

  @override
  Future<void> disconnect() async {
    final wasConnected = _isConnected;
    _isConnected = false;
    await _sub?.cancel();
    _sub = null;
    _socket?.close();
    _socket = null;
    if (wasConnected && !_disconnectCtrl.isClosed) {
      _disconnectCtrl.add(null);
    }
  }

  @override
  Future<void> dispose() async {
    _disposed = true;
    await disconnect();
    await _audioCtrl.close();
    await _handshakeCtrl.close();
    await _roomJoinCtrl.close();
    await _disconnectCtrl.close();
    await _heartbeatCtrl.close();
    await _userJoinedCtrl.close();
    await _userLeftCtrl.close();
  }
}
